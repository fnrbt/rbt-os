/// GKA: gfx9 compiled-kernel package, version 1 (gpu/docs/gka.md). Track AG.
/// The AMD sibling of GKP (gpu/docs/gkp.md): everything a driver needs to
/// dispatch one compute kernel through the MEC (SET_SH_REG + DISPATCH_DIRECT)
/// without gpu/ at runtime.  NativeAOT-safe.
module Gpu.Amd.AmdPackage

open System

[<Literal>]
let Magic = 0x31414B47u          // "GKA1"
[<Literal>]
let Version = 1u
[<Literal>]
let HeaderBytes = 128
/// ISA alignment: COMPUTE_PGM_LO holds address >> 8.
[<Literal>]
let IsaAlign = 256

// header dword indices
[<Literal>]
let H_MAGIC = 0
[<Literal>]
let H_VERSION = 1
[<Literal>]
let H_HEADER_BYTES = 2
[<Literal>]
let H_TOTAL_BYTES = 3
[<Literal>]
let H_DEVICE_ID = 4
[<Literal>]
let H_GFX_VERSION = 5
[<Literal>]
let H_WAVE_SIZE = 6
[<Literal>]
let H_VGPR_COUNT = 7
[<Literal>]
let H_LOCAL_X = 8
[<Literal>]
let H_LOCAL_Y = 9
[<Literal>]
let H_LOCAL_Z = 10
[<Literal>]
let H_WAVES_PER_GROUP = 11
[<Literal>]
let H_LDS_BYTES = 12
[<Literal>]
let H_SCRATCH_BYTES = 13
[<Literal>]
let H_FLAGS = 14
[<Literal>]
let H_SGPR_COUNT = 15
[<Literal>]
let H_USER_SGPRS = 16
[<Literal>]
let H_ISA_OFFSET = 17
[<Literal>]
let H_ISA_BYTES = 18
[<Literal>]
let H_BINDING_COUNT = 19
[<Literal>]
let H_KERNARG_BYTES = 20
[<Literal>]
let H_RSRC1 = 21
[<Literal>]
let H_RSRC2 = 22
[<Literal>]
let H_RSRC3 = 23
[<Literal>]
let H_NAME_OFFSET = 24
[<Literal>]
let H_NAME_BYTES = 25
[<Literal>]
let H_CODE_BYTES = 26
[<Literal>]
let H_CHECKSUM = 29

type Package = {
    Name: string
    DeviceId: int
    GfxVersion: int
    VgprCount: int
    SgprCount: int
    Local: int * int * int
    LdsBytes: int
    ScratchBytes: int
    Flags: int
    UserSgprs: int
    BindingCount: int
    Rsrc1: uint32
    Rsrc2: uint32
    Rsrc3: uint32
    /// Kernel machine code (CodeBytes long); the package pads it with s_endpgm.
    Code: byte[]
}

let fnv1a (bytes: byte[]) =
    let mutable h = 0x811C9DC5u
    for b in bytes do
        h <- (h ^^^ uint32 b) * 0x01000193u
    h

let private s_endpgm = 0xBF810000u

let write (p: Package) : byte[] =
    let name = Text.Encoding.UTF8.GetBytes p.Name
    let nameOff = HeaderBytes
    let isaOff = ((nameOff + name.Length + IsaAlign - 1) / IsaAlign) * IsaAlign
    // pad code to a 256-byte multiple (plus at least 64 bytes) with s_endpgm, so
    // instruction prefetch past the end reads defined code
    let isaBytes = ((p.Code.Length + 64 + IsaAlign - 1) / IsaAlign) * IsaAlign
    let total = isaOff + isaBytes
    let buf = Array.zeroCreate<byte> total
    let put (dw: int) (v: uint32) = BitConverter.TryWriteBytes(Span<byte>(buf, 4 * dw, 4), v) |> ignore
    let (lx, ly, lz) = p.Local
    put H_MAGIC Magic
    put H_VERSION Version
    put H_HEADER_BYTES (uint32 HeaderBytes)
    put H_TOTAL_BYTES (uint32 total)
    put H_DEVICE_ID (uint32 p.DeviceId)
    put H_GFX_VERSION (uint32 p.GfxVersion)
    put H_WAVE_SIZE 64u
    put H_VGPR_COUNT (uint32 p.VgprCount)
    put H_LOCAL_X (uint32 lx)
    put H_LOCAL_Y (uint32 ly)
    put H_LOCAL_Z (uint32 lz)
    put H_WAVES_PER_GROUP (uint32 ((lx * ly * lz + 63) / 64))
    put H_LDS_BYTES (uint32 p.LdsBytes)
    put H_SCRATCH_BYTES (uint32 p.ScratchBytes)
    put H_FLAGS (uint32 p.Flags)
    put H_SGPR_COUNT (uint32 p.SgprCount)
    put H_USER_SGPRS (uint32 p.UserSgprs)
    put H_ISA_OFFSET (uint32 isaOff)
    put H_ISA_BYTES (uint32 isaBytes)
    put H_BINDING_COUNT (uint32 p.BindingCount)
    put H_KERNARG_BYTES (uint32 (16 * p.BindingCount))
    put H_RSRC1 p.Rsrc1
    put H_RSRC2 p.Rsrc2
    put H_RSRC3 p.Rsrc3
    put H_NAME_OFFSET (uint32 nameOff)
    put H_NAME_BYTES (uint32 name.Length)
    put H_CODE_BYTES (uint32 p.Code.Length)
    Buffer.BlockCopy(name, 0, buf, nameOff, name.Length)
    Buffer.BlockCopy(p.Code, 0, buf, isaOff, p.Code.Length)
    let mutable o = isaOff + ((p.Code.Length + 3) / 4) * 4
    while o < total do
        BitConverter.TryWriteBytes(Span<byte>(buf, o, 4), s_endpgm) |> ignore
        o <- o + 4
    put H_CHECKSUM (fnv1a buf)
    buf

let read (buf: byte[]) : Result<Package, string> =
    let dw (i: int) = BitConverter.ToUInt32(buf, 4 * i)
    if buf.Length < HeaderBytes then Error "short package"
    elif dw H_MAGIC <> Magic then Error "bad magic"
    elif dw H_VERSION <> Version then Error "bad version"
    elif int (dw H_TOTAL_BYTES) <> buf.Length then Error "total bytes mismatch"
    else
    let copy = Array.copy buf
    BitConverter.TryWriteBytes(Span<byte>(copy, 4 * H_CHECKSUM, 4), 0u) |> ignore
    if fnv1a copy <> dw H_CHECKSUM then Error "checksum mismatch"
    else
    let isaOff = int (dw H_ISA_OFFSET)
    let codeBytes = int (dw H_CODE_BYTES)
    let nameOff = int (dw H_NAME_OFFSET)
    let nameBytes = int (dw H_NAME_BYTES)
    if isaOff % IsaAlign <> 0 || isaOff + int (dw H_ISA_BYTES) > buf.Length || codeBytes > int (dw H_ISA_BYTES)
       || nameOff + nameBytes > isaOff then Error "bad offsets"
    else
    Ok { Name = Text.Encoding.UTF8.GetString(buf, nameOff, nameBytes)
         DeviceId = int (dw H_DEVICE_ID); GfxVersion = int (dw H_GFX_VERSION)
         VgprCount = int (dw H_VGPR_COUNT); SgprCount = int (dw H_SGPR_COUNT)
         Local = (int (dw H_LOCAL_X), int (dw H_LOCAL_Y), int (dw H_LOCAL_Z))
         LdsBytes = int (dw H_LDS_BYTES); ScratchBytes = int (dw H_SCRATCH_BYTES); Flags = int (dw H_FLAGS)
         UserSgprs = int (dw H_USER_SGPRS); BindingCount = int (dw H_BINDING_COUNT)
         Rsrc1 = dw H_RSRC1; Rsrc2 = dw H_RSRC2; Rsrc3 = dw H_RSRC3
         Code = Array.sub buf isaOff codeBytes }

/// A raw-buffer V# (gfx9 SQ_BUF_RSRC_WORD0..3): base, num_records bytes,
/// stride 0, DST_SEL XYZW, NUM_FORMAT FLOAT, DATA_FORMAT 32.
let vsharp (baseVa: uint64) (bytes: uint32) : uint32[] =
    [| uint32 baseVa; uint32 (baseVa >>> 32) &&& 0xFFFFu; bytes; 0x00027FACu |]

/// Build the dispatch for a package: kernarg at `kernargVa`, program at
/// `isaVa` (256-byte aligned), `groups` workgroups.
let dispatch (p: Package) (isaVa: uint64) (kernargVa: uint64) (groups: int * int * int) : AmdEmu9.Dispatch =
    let (lx, ly, lz) = p.Local
    let (gx, gy, gz) = groups
    let ud = Array.zeroCreate<uint32> 16
    ud.[0] <- uint32 kernargVa
    ud.[1] <- uint32 (kernargVa >>> 32)
    { AmdEmu9.defaultDispatch with
        Gen = AmdIsa.Gen.Gfx9; PgmAddr = isaVa; Rsrc1 = p.Rsrc1; Rsrc2 = p.Rsrc2; UserData = ud
        NumThreadX = lx; NumThreadY = ly; NumThreadZ = lz; DimX = gx; DimY = gy; DimZ = gz }
