/// Raw FXC/D3D9 shaders assume D3D clip space, where +Y is up. The devices use a
/// positive-height viewport with +Y down, so vertex positions are negated in Y.
/// RGIR shaders already follow the device convention and never come through here.
module DirectDxbc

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
    uint32 bytes.[offset]
    ||| (uint32 bytes.[offset + 1] <<< 8)
    ||| (uint32 bytes.[offset + 2] <<< 16)
    ||| (uint32 bytes.[offset + 3] <<< 24)

/// Raw D3D9 bytecode starts with a little-endian version token: vs_2_0, vs_2_x,
/// vs_3_0, ps_2_0, ps_2_x or ps_3_0.
let private isD3D9 (bytes: byte[]) : bool =
    not (isNull bytes)
    && bytes.Length >= 4
    && match word bytes 0 with
       | 0xFFFE0200u
       | 0xFFFE0201u
       | 0xFFFE0300u
       | 0xFFFF0200u
       | 0xFFFF0201u
       | 0xFFFF0300u -> true
       | _ -> false

/// Normalize Crysis D3D9 bytecode before handing to strict D3D9Reader:
///  1. Strip bit 22 (_centroid) on DCL destination tokens (pure no-op on 1-sample non-MSAA).
///  2. Promote non-fog ps_2_0 shaders that use ps_2_x registers (r12..r31 or def c32..c223)
///     to ps_2_x (0xFFFF0201u).
let private normalizeD3D9 (allowPromotePs2x: bool) (bytes: byte[]) : byte[] =
    if isNull bytes || bytes.Length < 8 || (bytes.Length &&& 3) <> 0 then bytes
    else
        let ver = word bytes 0
        let isPs20 = allowPromotePs2x && ver = 0xFFFF0200u
        let words = bytes.Length / 4
        let mutable needCopy = false
        let mutable promotePs2x = false
        let mutable i = 1
        while i < words do
            let tok = word bytes (i * 4)
            let op = tok &&& 0xFFFFu
            if op = 0xFFFFu then
                i <- words
            elif op = 0xFFFEu then
                let commentWords = int ((tok >>> 16) &&& 0x7FFFu)
                i <- i + 1 + commentWords
            else
                let len =
                    let explicit = int ((tok >>> 24) &&& 0xFu)
                    if explicit > 0 then explicit
                    elif op = 0x001Fu then 2
                    elif op = 0x0051u then 5
                    else 0
                if op = 0x001Fu && i + 2 < words then
                    let dst = word bytes ((i + 2) * 4)
                    if (dst &&& (1u <<< 22)) <> 0u then needCopy <- true
                elif isPs20 && op = 0x0051u && i + 1 < words then
                    let dst = word bytes ((i + 1) * 4)
                    let regNum = dst &&& 0x7FFu
                    if regNum >= 32u then
                        promotePs2x <- true
                        needCopy <- true
                if isPs20 && len > 0 then
                    let mutable k = 1
                    while k <= len && i + k < words do
                        let param = word bytes ((i + k) * 4)
                        if (param &&& 0x80000000u) <> 0u then
                            let regType = ((param >>> 28) &&& 0x7u) ||| ((param >>> 8) &&& 0x18u)
                            let regNum = param &&& 0x7FFu
                            if regType = 0u && regNum >= 12u then
                                promotePs2x <- true
                                needCopy <- true
                        k <- k + 1
                i <- i + 1 + len
        if not needCopy then bytes
        else
            let copy = Array.copy bytes
            let writeWord idx (v: uint32) =
                let off = idx * 4
                copy.[off] <- byte v
                copy.[off + 1] <- byte (v >>> 8)
                copy.[off + 2] <- byte (v >>> 16)
                copy.[off + 3] <- byte (v >>> 24)
            if promotePs2x then writeWord 0 0xFFFF0201u
            let mutable j = 1
            while j < words do
                let tok = word copy (j * 4)
                let op = tok &&& 0xFFFFu
                if op = 0xFFFFu then
                    j <- words
                elif op = 0xFFFEu then
                    let commentWords = int ((tok >>> 16) &&& 0x7FFFu)
                    j <- j + 1 + commentWords
                else
                    let len =
                        let explicit = int ((tok >>> 24) &&& 0xFu)
                        if explicit > 0 then explicit
                        elif op = 0x001Fu then 2
                        elif op = 0x0051u then 5
                        else 0
                    if op = 0x001Fu && j + 2 < words then
                        let dst = word copy ((j + 2) * 4)
                        if (dst &&& (1u <<< 22)) <> 0u then
                            writeWord (j + 2) (dst &&& ~~~(1u <<< 22))
                    j <- j + 1 + len
            copy

/// "RD9A" as a little-endian uint32. The private prefix is this magic, ALPHAFUNC
/// (D3DCMPFUNC, 1..8) and ALPHAREF (0..255), followed by either:
///   - raw ps_2_0/ps_3_0 tokens at byte 12, or
///   - one fog selector ("FOG0".."FOG5") at byte 12, then raw ps_2_0 tokens at byte 16, or
///   - "FOG3" at byte 12, then raw vs_2_0/vs_3_0 tokens at byte 16. This vertex form
///     requires exactly ALPHAFUNC ALWAYS (8) and ALPHAREF 0, and has no alpha test.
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

let private isFogVertex (bytes: byte[]) : bool =
    bytes.Length >= AlphaTestBytes + 8
    && word bytes 4 = 8u
    && word bytes 8 = 0u
    && word bytes AlphaTestBytes = LinearFogSelector
    && match word bytes (AlphaTestBytes + 4) with
       | 0xFFFE0200u
       | 0xFFFE0201u
       | 0xFFFE0300u -> true
       | _ -> false

let private decodePrefixed (bytes: byte[]) : Result<Kernel, string> =
    if bytes.Length < AlphaTestBytes + 4 then Error "RD9A: truncated alpha test prefix"
    elif isFogVertex bytes then
        let offset = AlphaTestBytes + 4
        Gpu.D3D9Reader.decodeFogVertex (normalizeD3D9 false (Array.sub bytes offset (bytes.Length - offset)))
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
                    else Gpu.D3D9Reader.decodeWithFog source (normalizeD3D9 false (shaderAt offset))
                | None when first = 0xFFFF0200u || first = 0xFFFF0201u || first = 0xFFFF0300u ->
                    Gpu.D3D9Reader.decodeBytes (normalizeD3D9 true (shaderAt AlphaTestBytes))
                | None -> Error "RD9A: expected ps_2_0, ps_2_x, ps_3_0 or a fog selector"
        match decoded with
        | Error e -> Error e
        | Ok kernel ->
            if not (kernel.Outputs |> List.exists (fun o -> o.Index = 0 && o.Ty = Vec(F32, 4))) then
                Error "RD9A: pixel shader does not write color 0"
            elif func = 8u then Ok kernel // ALWAYS
            else
                let tested = testAlpha func reference kernel
                match Validate.kernel tested with
                | Ok () -> Ok tested
                | Error e -> Error e

/// Decodes a DXBC container or raw D3D9 bytecode, optionally with an RD9A alpha
/// test and fog prefix, for direct Rbt.Gpu sessions.
let decode (bytes: byte[]) : Result<Kernel, string> =
    let decoded =
        if hasAlphaTest bytes then decodePrefixed bytes
        elif isD3D9 bytes then Gpu.D3D9Reader.decodeBytes (normalizeD3D9 true bytes)
        else Gpu.DxbcReader.decodeBytes bytes
    match decoded with
    | Ok kernel when kernel.Stage = Stage.Vertex ->
        let flipped = flipPosition kernel
        match Validate.kernel flipped with
        | Ok () -> Ok flipped
        | Error e -> Error e
    | result -> result
