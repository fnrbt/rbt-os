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
/// (D3DCMPFUNC, 1..8) and ALPHAREF (0..255), followed by raw ps_2_0/ps_3_0 tokens.
[<Literal>]
let private AlphaTestMagic = 0x41394452u

[<Literal>]
let private AlphaTestBytes = 12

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

let private decodeAlphaTest (bytes: byte[]) : Result<Kernel, string> =
    if bytes.Length < AlphaTestBytes + 4 then Error "RD9A: truncated alpha test prefix"
    else
        let func = word bytes 4
        let reference = word bytes 8
        let version = word bytes AlphaTestBytes
        if func < 1u || func > 8u then Error "RD9A: invalid alpha function"
        elif reference > 255u then Error "RD9A: invalid alpha reference"
        elif version <> 0xFFFF0200u && version <> 0xFFFF0300u then Error "RD9A: expected ps_2_0 or ps_3_0"
        else
            match Gpu.D3D9Reader.decodeBytes (Array.sub bytes AlphaTestBytes (bytes.Length - AlphaTestBytes)) with
            | Error e -> Error e
            | Ok kernel ->
                if not (kernel.Outputs |> List.exists (fun o -> o.Index = 0 && o.Ty = Vec(F32, 4))) then
                    Error "RD9A: pixel shader does not write color 0"
                elif func = 8u then Ok kernel // ALWAYS
                else
                    let tested = testAlpha func reference kernel
                    Validate.kernel tested |> Result.map (fun () -> tested)

/// Decodes a DXBC container or raw D3D9 bytecode, optionally with an RD9A alpha
/// test prefix, for the worker's devices. Other pixel and compute shaders are
/// returned exactly as the reader produced them.
let decode (bytes: byte[]) : Result<Kernel, string> =
    if hasAlphaTest bytes then decodeAlphaTest bytes
    else
        let decoded =
            if isD3D9 bytes then Gpu.D3D9Reader.decodeBytes bytes
            else Gpu.DxbcReader.decodeBytes bytes
        match decoded with
        | Ok kernel when kernel.Stage = Stage.Vertex ->
            let flipped = flipPosition kernel
            Validate.kernel flipped |> Result.map (fun () -> flipped)
        | result -> result
