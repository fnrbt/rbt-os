/// Raw FXC shaders assume D3D clip space, where +Y is up. The devices use a
/// positive-height viewport with +Y down, so vertex positions are negated in Y.
/// RGIR shaders already follow the device convention and never come through here.
module Dxbc

open Gpu.Ir

let private flipPosition (kernel: Kernel) : Kernel =
    let mutable nextId = kernel.NextId
    let fresh () =
        let id = nextId
        nextId <- nextId + 1
        id
    // A shader stores its position once per return, possibly in nested blocks.
    let rec block (source: Block) : Block =
        { Instrs = source.Instrs |> List.collect instr }
    and instr (source: Instr) : Instr list =
        match source with
        | Instr.StoreBuiltin(Builtin.Position, position) ->
            let y = fresh ()
            let negated = fresh ()
            let flipped = fresh ()
            [ Instr.Extract(y, Scalar F32, position, 1)
              Instr.Un(negated, Scalar F32, UnOp.Neg, y)
              Instr.Insert(flipped, Vec(F32, 4), position, 1, negated)
              Instr.StoreBuiltin(Builtin.Position, flipped) ]
        | Instr.If(condition, yes, no) ->
            let yes = block yes
            let no = block no
            [ Instr.If(condition, yes, no) ]
        | Instr.Loop body -> [ Instr.Loop(block body) ]
        | other -> [ other ]
    let body = block kernel.Body
    { kernel with Body = body; NextId = nextId }

let private word (bytes: byte[]) (offset: int) : uint32 =
    System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(System.ReadOnlySpan<byte>(bytes, offset, 4))

/// Raw D3D9 bytecode starts with a little-endian version token: vs_2_0, vs_3_0,
/// ps_2_0 or ps_3_0. Must match the tokens Render.Codec routes to decode.
let private isD3D9 (bytes: byte[]) : bool =
    not (isNull bytes)
    && bytes.Length >= 4
    && match word bytes 0 with
       | 0xFFFE0200u
       | 0xFFFE0300u
       | 0xFFFF0200u
       | 0xFFFF0300u -> true
       | _ -> false

/// "RD9A" as a little-endian uint32. The private prefix is this magic, ALPHAFUNC
/// (D3DCMPFUNC, 1..8) and ALPHAREF (0..255), followed by either:
///   - raw ps_2_0/ps_3_0 tokens at byte 12, or
///   - one fog selector ("FOG0".."FOG5") at byte 12, then raw ps_2_0 tokens at byte 16, or
///   - "FOG3" at byte 12, then raw vs_2_0/vs_3_0 tokens at byte 16. This vertex form
///     requires exactly ALPHAFUNC ALWAYS (8) and ALPHAREF 0, and has no alpha test.
/// FOG3, FOG4 and FOG5 select linear, exp and exp2 pixel fog. Fog without an alpha
/// test uses ALPHAFUNC ALWAYS (8). A selector is never valid outside this prefix.
/// The fog color defaults to c32.rgb, which the producer and the reader manage; the
/// worker binds no constants for it.
[<Literal>]
let private AlphaTestMagic = 0x41394452u

[<Literal>]
let private AlphaTestBytes = 12

[<Literal>]
let private LinearFogSelector = 0x33474F46u // "FOG3"

let private fogSource (selector: uint32) : Gpu.D3D9Reader.PixelFog option =
    match selector with
    | 0x30474F46u -> Some Gpu.D3D9Reader.PixelFog.Zero // "FOG0"
    | 0x31474F46u -> Some Gpu.D3D9Reader.PixelFog.SpecularAlpha // "FOG1"
    | 0x32474F46u -> Some Gpu.D3D9Reader.PixelFog.VertexFog // "FOG2"
    | LinearFogSelector -> Some Gpu.D3D9Reader.PixelFog.Linear
    | 0x34474F46u -> Some Gpu.D3D9Reader.PixelFog.Exp // "FOG4"
    | 0x35474F46u -> Some Gpu.D3D9Reader.PixelFog.Exp2 // "FOG5"
    | _ -> None

let private hasAlphaTest (bytes: byte[]) : bool =
    not (isNull bytes) && bytes.Length >= 4 && word bytes 0 = AlphaTestMagic

/// Discards the pixel before color 0 is stored unless its alpha passes the test.
/// The reader stores each output once, at the end of the top-level block, after
/// all derivatives and its own postponed texkill.
let private testAlpha (func: uint32) (reference: uint32) (kernel: Kernel) : Kernel =
    let id = kernel.NextId
    let discard condition = Instr.If(condition, { Instrs = [ Instr.Discard ] }, { Instrs = [] })
    let test color =
        if func = 1u then
            [ Instr.Const(id, Scalar Bool, CBool true)
              discard id ]
        else
            let compare op =
                [ Instr.Extract(id, Scalar F32, color, 3)
                  Instr.Const(id + 1, Scalar F32, CF32(float32 reference / 255f))
                  Instr.Bin(id + 2, Scalar Bool, op, id, id + 1) ]
            // Negate the ordered comparison rather than reversing it, so that a NaN
            // alpha fails. NOTEQUAL is the exception: a NaN passes, and BinOp.Ne is
            // ordered on some backends, so discard on equality instead.
            let failing op =
                compare op @ [ Instr.Un(id + 3, Scalar Bool, UnOp.Not, id + 2); discard (id + 3) ]
            match func with
            | 2u -> failing BinOp.Lt
            | 3u -> failing BinOp.Eq
            | 4u -> failing BinOp.Le
            | 5u -> failing BinOp.Gt
            | 6u -> compare BinOp.Eq @ [ discard (id + 2) ]
            | _ -> failing BinOp.Ge
    let body =
        [ for instr in kernel.Body.Instrs do
            match instr with
            | Instr.StoreOutput(0, color) -> yield! test color
            | _ -> ()
            yield instr ]
    { kernel with Body = { Instrs = body }; NextId = id + 4 }

/// Whether the prefix is the canonical vertex form: ALWAYS, reference 0, "FOG3",
/// then a vs_2_0 or vs_3_0 version token.
let private isFogVertex (bytes: byte[]) : bool =
    bytes.Length >= AlphaTestBytes + 8
    && word bytes 4 = 8u
    && word bytes 8 = 0u
    && word bytes AlphaTestBytes = LinearFogSelector
    && match word bytes (AlphaTestBytes + 4) with
       | 0xFFFE0200u
       | 0xFFFE0300u -> true
       | _ -> false

let private decodePrefixed (bytes: byte[]) : Result<Kernel, string> =
    if bytes.Length < AlphaTestBytes + 4 then Error "RD9A: truncated alpha test prefix"
    elif isFogVertex bytes then
        let offset = AlphaTestBytes + 4
        Gpu.D3D9Reader.decodeFogVertex (Array.sub bytes offset (bytes.Length - offset))
    else
        let func = word bytes 4
        let reference = word bytes 8
        let first = word bytes AlphaTestBytes
        let shaderAt offset = Array.sub bytes offset (bytes.Length - offset)
        let decoded =
            if func < 1u || func > 8u then Error "RD9A: invalid alpha function"
            elif reference > 255u then Error "RD9A: invalid alpha reference"
            else
                match fogSource first with
                | Some source ->
                    let offset = AlphaTestBytes + 4
                    if bytes.Length < offset + 4 then Error "RD9A: truncated fog shader"
                    elif word bytes offset <> 0xFFFF0200u then Error "RD9A: fog requires ps_2_0"
                    else Gpu.D3D9Reader.decodeWithFog source (shaderAt offset)
                | None when first = 0xFFFF0200u || first = 0xFFFF0300u ->
                    Gpu.D3D9Reader.decodeBytes (shaderAt AlphaTestBytes)
                | None -> Error "RD9A: expected ps_2_0, ps_3_0 or a fog selector"
        match decoded with
        | Error e -> Error e
        | Ok kernel ->
            if not (kernel.Outputs |> List.exists (fun o -> o.Index = 0 && o.Ty = Vec(F32, 4))) then
                Error "RD9A: pixel shader does not write color 0"
            elif func = 8u then Ok kernel // ALWAYS
            else
                let tested = testAlpha func reference kernel
                Validate.kernel tested |> Result.map (fun () -> tested)

/// Decodes a DXBC container or raw D3D9 bytecode, optionally with an RD9A alpha
/// test and fog prefix, for the worker's devices. Other pixel and compute shaders are
/// returned exactly as the reader produced them.
let decode (bytes: byte[]) : Result<Kernel, string> =
    let decoded =
        if hasAlphaTest bytes then decodePrefixed bytes
        elif isD3D9 bytes then Gpu.D3D9Reader.decodeBytes bytes
        else Gpu.DxbcReader.decodeBytes bytes
    match decoded with
    | Ok kernel when kernel.Stage = Stage.Vertex ->
        let flipped = flipPosition kernel
        Validate.kernel flipped |> Result.map (fun () -> flipped)
    | result -> result
