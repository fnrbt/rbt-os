/// GKP: Gen12 compiled-kernel package, version 1.
///
/// A self-contained binary a GPU driver loads without ../gpu at runtime:
/// the kernel's Gen12 ISA plus everything the dispatcher needs to program
/// MEDIA_VFE_STATE, MEDIA_CURBE_LOAD, INTERFACE_DESCRIPTOR_DATA, the binding
/// table and GPGPU_WALKER. Specified in docs/gkp.md; `Gpu pack` writes
/// packages and the F#/C format headers (generated from `fields` below, so
/// the three stay in step).
///
/// All values are little-endian u32. Offsets are bytes from the start of the
/// package. The ISA is 64-byte aligned (kernel start pointers are).
module Gpu.Intel.Gen12Package

open System
open System.Text

[<Literal>]
let Magic = 0x31504B47u            // "GKP1"
[<Literal>]
let Version = 1u
[<Literal>]
let HeaderBytes = 128
[<Literal>]
let BindingBytes = 32
[<Literal>]
let CurbeEntryBytes = 16
[<Literal>]
let IddBytes = 32

/// Header dword indices (name, index, meaning). The single source for the
/// generated F# and C headers and for docs/gkp.md.
let fields : (string * int * string) list =
    [ "MAGIC", 0, "0x31504B47 (\"GKP1\")"
      "VERSION", 1, "format version: 1 = Gfx12.0 (GPGPU_WALKER + CURBE), 2 = Gfx12.5 (COMPUTE_WALKER, no CURBE: the thread index is r0.2[7:0]); a reader rejects others"
      "HEADER_BYTES", 2, "header size in bytes (128)"
      "TOTAL_BYTES", 3, "package size in bytes"
      "DEVICE_ID", 4, "PCI device the code was compiled for (0x4680: any Gfx12.0 / Xe-LP; 0x56A5: any Gfx12.5 / DG2)"
      "GFX_VERSION", 5, "graphics IP version x100 (1200 in version 1, 1250 in version 2)"
      "SIMD", 6, "dispatch width: 8, 16 or 32"
      "GRF_COUNT", 7, "GRFs per thread (128 on Gfx12.0)"
      "LOCAL_X", 8, "thread-group size X"
      "LOCAL_Y", 9, "thread-group size Y"
      "LOCAL_Z", 10, "thread-group size Z"
      "THREADS_PER_GROUP", 11, "EU threads per group = ceil(X*Y*Z / SIMD)"
      "SLM_BYTES", 12, "shared local memory per group, rounded to the allocation size (0 or 1K..64K, power of two)"
      "SCRATCH_BYTES", 13, "scratch per thread, rounded to the allocation size (0 or 1K << n)"
      "FLAGS", 14, "bit0 barrier, bit1 SLM, bit2 scratch, bit3 atomics, bit4 images"
      "CROSS_THREAD_REGS", 15, "cross-thread CURBE GRFs (IDD dw7 Cross-Thread Constant Data Read Length)"
      "PER_THREAD_REGS", 16, "per-thread CURBE GRFs (IDD dw5 Constant URB Entry Read Length)"
      "ISA_OFFSET", 17, "offset of the ISA (64-byte aligned)"
      "ISA_BYTES", 18, "ISA size in bytes (multiple of 16)"
      "BINDING_OFFSET", 19, "offset of the binding table layout (BINDING_COUNT entries of 32 bytes)"
      "BINDING_COUNT", 20, "number of binding entries"
      "CURBE_OFFSET", 21, "offset of the CURBE layout (CURBE_COUNT entries of 16 bytes)"
      "CURBE_COUNT", 22, "number of CURBE entries"
      "IDD_OFFSET", 23, "offset of the INTERFACE_DESCRIPTOR_DATA template (8 dwords)"
      "NAME_OFFSET", 24, "offset of the kernel name (UTF-8, not NUL-terminated)"
      "NAME_BYTES", 25, "kernel name length in bytes"
      "WALKER_SIMD", 26, "GPGPU_WALKER dw4[31:30] SIMD Size: 0 SIMD8, 1 SIMD16, 2 SIMD32"
      "RIGHT_MASK", 27, "GPGPU_WALKER Right Execution Mask (enabled channels of a group's last thread)"
      "VFE_SCRATCH_ENC", 28, "MEDIA_VFE_STATE dw1[3:0] Per Thread Scratch Space (scratch = 1K << enc; 0 if no scratch)"
      "CHECKSUM", 29, "FNV-1a 32 of the whole package computed with this dword = 0"
      "XEHP_DISPATCH", 30, "version 2 (Gfx12.5) COMPUTE_WALKER payload: [2:0] Emit Local (0 none, 1 X, 3 XY, 7 XYZ), [5:3] Walk Order, [6] Emit Inline Parameter; 0 in version 1"
      "RESERVED31", 31, "0" ]

let private idx name = fields |> List.find (fun (n, _, _) -> n = name) |> fun (_, i, _) -> i

/// Binding kinds.
type BindingKind =
    | Buffer = 1    // RENDER_SURFACE_STATE SURFTYPE_BUFFER, RAW format, untyped messages
    | Image = 2     // SURFTYPE_2D, typed messages, SURFACE_FORMAT = Format
    | Slm = 3       // BTI 254: no surface state
    | Scratch = 4   // BTI 253 stateless: no surface state; MEDIA_VFE_STATE scratch

/// Element types.
type ElemType =
    | None = 0
    | U32 = 1
    | I32 = 2
    | F32 = 3

/// Binding table entry (32 bytes): bti, kind, IR binding (0xFFFFFFFF = none),
/// element type, components, surface format, access (1 read, 2 write,
/// 4 atomic), reserved.
type Binding = {
    Bti: int
    Kind: BindingKind
    IrBinding: int
    Elem: ElemType
    Components: int
    /// SURFACE_FORMAT for images; 0x1FF (RAW) for buffers; 0 otherwise.
    Format: int
    Access: int
}

let mkBinding bti kind irBinding elem components format access : Binding =
    { Bti = bti; Kind = kind; IrBinding = irBinding; Elem = elem; Components = components; Format = format; Access = access }

/// CURBE kinds.
type CurbeKind =
    | ThreadIndex = 1   // u32: the thread's index within its group (0..THREADS_PER_GROUP-1)

/// CURBE entry (16 bytes): region (0 cross-thread, 1 per-thread), byte
/// offset within that region's block, kind, bytes.
type CurbeEntry = { PerThread: bool; ByteOffset: int; Kind: CurbeKind; Bytes: int }

type Package = {
    Name: string
    DeviceId: int
    GfxVersion: int
    Simd: int
    GrfCount: int
    LocalSize: int * int * int
    /// Requested sizes; the package stores the allocation-rounded values.
    SlmBytes: int
    ScratchBytes: int
    UsesBarrier: bool
    UsesAtomics: bool
    CrossThreadRegs: int
    PerThreadRegs: int
    Isa: byte[]
    Bindings: Binding list
    Curbe: CurbeEntry list
}

let threadsPerGroup (p: Package) =
    let (x, y, z) = p.LocalSize
    (x * y * z + p.Simd - 1) / p.Simd

/// SLM allocation: 0, or the power of two >= max(1K, bytes) (max 64K).
let slmAlloc (bytes: int) =
    if bytes <= 0 then 0
    else
        let mutable s = 1024
        while s < bytes do s <- s * 2
        if s > 65536 then failwithf "SLM %d bytes exceeds 64K" bytes
        s

/// IDD dw6[20:16] Shared Local Memory Size: 0 none, n = 1K << (n-1).
let slmEncoding (bytes: int) =
    let a = slmAlloc bytes
    if a = 0 then 0 else Numerics.BitOperations.Log2(uint32 a) - 9

/// MEDIA_VFE_STATE Per Thread Scratch Space: scratch = 1K << n (n <= 11).
let scratchEncoding (bytes: int) =
    if bytes <= 0 then 0
    else
        let mutable n = 0
        while (1024 <<< n) < bytes do n <- n + 1
        if n > 11 then failwithf "scratch %d bytes per thread exceeds 2MB" bytes
        n

let scratchAlloc (bytes: int) = if bytes <= 0 then 0 else 1024 <<< scratchEncoding bytes

/// Right Execution Mask: channels of the last thread of a group.
let rightMask (p: Package) =
    let (x, y, z) = p.LocalSize
    let rem = x * y * z - (threadsPerGroup p - 1) * p.Simd
    if rem >= 32 then 0xFFFFFFFFu else (1u <<< rem) - 1u

/// INTERFACE_DESCRIPTOR_DATA template. The loader fills the Kernel Start
/// Pointer (dw0[31:6], dw1[15:0]; relative to Instruction Base Address) and
/// ORs the Binding Table Pointer into dw4[15:5] (relative to Surface State
/// Base Address); everything else is final.
///
/// Version 2 (Gfx12.5) uses the Gfx12.5 INTERFACE_DESCRIPTOR_DATA that sits
/// inside COMPUTE_WALKER: dw5 = threads [9:0], SLM size [20:16], Number Of
/// Barriers [30:28] (1 when the kernel uses a barrier, as iris/anv set it);
/// no CURBE lengths. Thread Group Dispatch Size and Preferred SLM
/// Allocation Size are left 0 for the driver.
let iddTemplate (p: Package) : uint32[] =
    let btCount =
        p.Bindings
        |> List.filter (fun b -> b.Kind = BindingKind.Buffer || b.Kind = BindingKind.Image)
        |> List.fold (fun m b -> max m (b.Bti + 1)) 0
    if p.GfxVersion >= 1250 then
        [| 0u; 0u; 0u; 0u
           uint32 (min 31 btCount)
           (if p.UsesBarrier then 1u <<< 28 else 0u)
           ||| (uint32 (slmEncoding p.SlmBytes) <<< 16)
           ||| uint32 (threadsPerGroup p)
           0u; 0u |]
    else
    [| 0u
       0u
       0u                                                        // single program flow 0, IEEE float mode
       0u                                                        // no samplers
       uint32 (min 31 btCount)                                   // Binding Table Entry Count (prefetch hint)
       uint32 p.PerThreadRegs <<< 16                             // Constant URB Entry Read Length; read offset 0
       (if p.UsesBarrier then 1u <<< 21 else 0u)
       ||| (uint32 (slmEncoding p.SlmBytes) <<< 16)
       ||| uint32 (threadsPerGroup p)                            // rounding mode RTNE
       uint32 p.CrossThreadRegs |]

let fnv1a (data: byte[]) =
    let mutable h = 2166136261u
    for b in data do
        h <- (h ^^^ uint32 b) * 16777619u
    h

let private align (n: int) (a: int) = (n + a - 1) / a * a

/// Serialise a package.
let write (p: Package) : byte[] =
    if p.Isa.Length % 16 <> 0 then failwith "ISA size must be a multiple of 16"
    let name = Encoding.UTF8.GetBytes p.Name
    let bindOff = HeaderBytes
    let curbeOff = bindOff + BindingBytes * p.Bindings.Length
    let iddOff = curbeOff + CurbeEntryBytes * p.Curbe.Length
    let nameOff = iddOff + IddBytes
    let isaOff = align (nameOff + name.Length) 64
    let total = isaOff + p.Isa.Length
    let buf = Array.zeroCreate<byte> total
    let put (off: int) (v: uint32) = BitConverter.TryWriteBytes(Span<byte>(buf, off, 4), v) |> ignore
    let h name (v: uint32) = put (4 * idx name) v
    let (x, y, z) = p.LocalSize
    h "MAGIC" Magic
    let xehp = p.GfxVersion >= 1250
    if xehp && (p.PerThreadRegs <> 0 || not p.Curbe.IsEmpty || p.ScratchBytes > 0) then
        failwith "a Gfx12.5 package has no CURBE and no scratch"
    h "VERSION" (if xehp then 2u else Version)
    h "HEADER_BYTES" (uint32 HeaderBytes)
    h "TOTAL_BYTES" (uint32 total)
    h "DEVICE_ID" (uint32 p.DeviceId)
    h "GFX_VERSION" (uint32 p.GfxVersion)
    h "SIMD" (uint32 p.Simd)
    h "GRF_COUNT" (uint32 p.GrfCount)
    h "LOCAL_X" (uint32 x)
    h "LOCAL_Y" (uint32 y)
    h "LOCAL_Z" (uint32 z)
    h "THREADS_PER_GROUP" (uint32 (threadsPerGroup p))
    h "SLM_BYTES" (uint32 (slmAlloc p.SlmBytes))
    h "SCRATCH_BYTES" (uint32 (scratchAlloc p.ScratchBytes))
    let hasImages = p.Bindings |> List.exists (fun b -> b.Kind = BindingKind.Image)
    h "FLAGS" ((if p.UsesBarrier then 1u else 0u) ||| (if p.SlmBytes > 0 then 2u else 0u)
               ||| (if p.ScratchBytes > 0 then 4u else 0u) ||| (if p.UsesAtomics then 8u else 0u)
               ||| (if hasImages then 16u else 0u))
    h "CROSS_THREAD_REGS" (uint32 p.CrossThreadRegs)
    h "PER_THREAD_REGS" (uint32 p.PerThreadRegs)
    h "ISA_OFFSET" (uint32 isaOff)
    h "ISA_BYTES" (uint32 p.Isa.Length)
    h "BINDING_OFFSET" (uint32 bindOff)
    h "BINDING_COUNT" (uint32 p.Bindings.Length)
    h "CURBE_OFFSET" (uint32 curbeOff)
    h "CURBE_COUNT" (uint32 p.Curbe.Length)
    h "IDD_OFFSET" (uint32 iddOff)
    h "NAME_OFFSET" (uint32 nameOff)
    h "NAME_BYTES" (uint32 name.Length)
    h "WALKER_SIMD" (match p.Simd with 8 -> 0u | 16 -> 1u | 32 -> 2u | s -> failwithf "bad SIMD %d" s)
    h "RIGHT_MASK" (rightMask p)
    h "VFE_SCRATCH_ENC" (uint32 (scratchEncoding p.ScratchBytes))
    // version 2: no hardware local IDs (the kernel derives them from r0.2),
    // linear walk order, inline parameter emitted (Mesa's layout)
    h "XEHP_DISPATCH" (if xehp then 1u <<< 6 else 0u)
    p.Bindings |> List.iteri (fun i b ->
        let o = bindOff + BindingBytes * i
        put o (uint32 b.Bti)
        put (o + 4) (uint32 b.Kind)
        put (o + 8) (uint32 b.IrBinding)
        put (o + 12) (uint32 b.Elem)
        put (o + 16) (uint32 b.Components)
        put (o + 20) (uint32 b.Format)
        put (o + 24) (uint32 b.Access))
    p.Curbe |> List.iteri (fun i c ->
        let o = curbeOff + CurbeEntryBytes * i
        put o (if c.PerThread then 1u else 0u)
        put (o + 4) (uint32 c.ByteOffset)
        put (o + 8) (uint32 c.Kind)
        put (o + 12) (uint32 c.Bytes))
    iddTemplate p |> Array.iteri (fun i v -> put (iddOff + 4 * i) v)
    Array.blit name 0 buf nameOff name.Length
    Array.blit p.Isa 0 buf isaOff p.Isa.Length
    h "CHECKSUM" (fnv1a buf)
    buf

/// Parse and validate a package (the checks a driver should make).
let read (buf: byte[]) : Result<Package, string> =
    let get (off: int) = if off + 4 <= buf.Length then BitConverter.ToUInt32(buf, off) else 0u
    let h name = get (4 * idx name)
    if buf.Length < HeaderBytes then Error "too short"
    elif h "MAGIC" <> Magic then Error "bad magic"
    elif h "VERSION" <> 1u && h "VERSION" <> 2u then Error (sprintf "unsupported version %d" (h "VERSION"))
    elif (h "VERSION" = 2u) <> (h "GFX_VERSION" >= 1250u) then Error "version / GFX_VERSION mismatch"
    elif int (h "TOTAL_BYTES") <> buf.Length then Error "size mismatch"
    else
        let copy = Array.copy buf
        BitConverter.TryWriteBytes(Span<byte>(copy, 4 * idx "CHECKSUM", 4), 0u) |> ignore
        let inRange off len = off >= 0 && len >= 0 && off + len <= buf.Length
        let isaOff, isaLen = int (h "ISA_OFFSET"), int (h "ISA_BYTES")
        let bOff, bN = int (h "BINDING_OFFSET"), int (h "BINDING_COUNT")
        let cOff, cN = int (h "CURBE_OFFSET"), int (h "CURBE_COUNT")
        let nOff, nLen = int (h "NAME_OFFSET"), int (h "NAME_BYTES")
        if fnv1a copy <> h "CHECKSUM" then Error "checksum mismatch"
        elif not (inRange isaOff isaLen && isaOff % 64 = 0 && isaLen % 16 = 0) then Error "bad ISA range"
        elif not (inRange bOff (bN * BindingBytes) && inRange cOff (cN * CurbeEntryBytes) && inRange nOff nLen
                  && inRange (int (h "IDD_OFFSET")) IddBytes) then Error "bad table range"
        else
            let simd = int (h "SIMD")
            let bindings =
                [ for i in 0 .. bN - 1 ->
                    let o = bOff + BindingBytes * i
                    { Bti = int (get o); Kind = enum<BindingKind> (int (get (o + 4))); IrBinding = int (get (o + 8))
                      Elem = enum<ElemType> (int (get (o + 12))); Components = int (get (o + 16))
                      Format = int (get (o + 20)); Access = int (get (o + 24)) } ]
            let curbe =
                [ for i in 0 .. cN - 1 ->
                    let o = cOff + CurbeEntryBytes * i
                    { PerThread = get o = 1u; ByteOffset = int (get (o + 4))
                      Kind = enum<CurbeKind> (int (get (o + 8))); Bytes = int (get (o + 12)) } ]
            let flags = h "FLAGS"
            Ok { Name = Encoding.UTF8.GetString(buf, nOff, nLen)
                 DeviceId = int (h "DEVICE_ID"); GfxVersion = int (h "GFX_VERSION")
                 Simd = simd; GrfCount = int (h "GRF_COUNT")
                 LocalSize = (int (h "LOCAL_X"), int (h "LOCAL_Y"), int (h "LOCAL_Z"))
                 SlmBytes = int (h "SLM_BYTES"); ScratchBytes = int (h "SCRATCH_BYTES")
                 UsesBarrier = flags &&& 1u <> 0u; UsesAtomics = flags &&& 8u <> 0u
                 CrossThreadRegs = int (h "CROSS_THREAD_REGS"); PerThreadRegs = int (h "PER_THREAD_REGS")
                 Isa = Array.sub buf isaOff isaLen; Bindings = bindings; Curbe = curbe }

// --- generated format headers ---------------------------------------------------

let private bindingFields = [ "BTI", 0; "KIND", 4; "IR_BINDING", 8; "ELEM", 12; "COMPONENTS", 16; "FORMAT", 20; "ACCESS", 24 ]
let private curbeFields = [ "REGION", 0; "OFFSET", 4; "KIND", 8; "BYTES", 12 ]
let private enums =
    [ "KIND_BUFFER", 1; "KIND_IMAGE", 2; "KIND_SLM", 3; "KIND_SCRATCH", 4
      "ELEM_NONE", 0; "ELEM_U32", 1; "ELEM_I32", 2; "ELEM_F32", 3
      "ACCESS_READ", 1; "ACCESS_WRITE", 2; "ACCESS_ATOMIC", 4
      "FLAG_BARRIER", 1; "FLAG_SLM", 2; "FLAG_SCRATCH", 4; "FLAG_ATOMICS", 8; "FLAG_IMAGES", 16
      "REGION_CROSS_THREAD", 0; "REGION_PER_THREAD", 1
      "CURBE_THREAD_INDEX", 1
      "BTI_SCRATCH", 253; "BTI_SLM", 254 ]

/// F# header: [<Literal>] byte offsets and constants (int, so both .NET F#
/// and fsc's 64-bit-int subset can use them with 32-bit reads).
let fsharpHeader () : string =
    let sb = StringBuilder()
    let l (s: string) = sb.AppendLine s |> ignore
    l "// GKP (Gen12 compiled-kernel package) format constants, version 1."
    l "// Generated by `Gpu pack`; specification: ../gpu/docs/gkp.md."
    l "// All fields are little-endian u32; *_OFF are byte offsets."
    l "[<AutoOpen>]"
    l "module GkpFormat"
    l ""
    l "[<Literal>]"
    l "let GKP_MAGIC = 0x31504B47"
    l "[<Literal>]"
    l "let GKP_VERSION = 1"
    l "[<Literal>]"
    l (sprintf "let GKP_HEADER_BYTES = %d" HeaderBytes)
    l "[<Literal>]"
    l (sprintf "let GKP_BINDING_BYTES = %d" BindingBytes)
    l "[<Literal>]"
    l (sprintf "let GKP_CURBE_ENTRY_BYTES = %d" CurbeEntryBytes)
    l "[<Literal>]"
    l (sprintf "let GKP_IDD_BYTES = %d" IddBytes)
    l ""
    l "// header fields (byte offsets)"
    for (n, i, d) in fields do
        l (sprintf "/// %s" d)
        l "[<Literal>]"
        l (sprintf "let GKP_%s_OFF = %d" n (4 * i))
    l ""
    l "// binding entry fields (byte offsets within an entry)"
    for (n, o) in bindingFields do
        l "[<Literal>]"
        l (sprintf "let GKP_B_%s_OFF = %d" n o)
    l ""
    l "// CURBE entry fields (byte offsets within an entry)"
    for (n, o) in curbeFields do
        l "[<Literal>]"
        l (sprintf "let GKP_C_%s_OFF = %d" n o)
    l ""
    for (n, v) in enums do
        l "[<Literal>]"
        l (sprintf "let GKP_%s = %d" n v)
    sb.ToString()

/// C header: the same constants as macros.
let cHeader () : string =
    let sb = StringBuilder()
    let l (s: string) = sb.AppendLine s |> ignore
    l "/* GKP (Gen12 compiled-kernel package) format constants, version 1."
    l " * Generated by `Gpu pack`; specification: ../gpu/docs/gkp.md."
    l " * All fields are little-endian u32. GKP_H_* are header dword indices,"
    l " * GKP_B_* / GKP_C_* dword indices within a binding / CURBE entry. */"
    l "#ifndef GKP_FORMAT_H"
    l "#define GKP_FORMAT_H"
    l "#define GKP_MAGIC 0x31504B47u"
    l "#define GKP_VERSION 1u"
    l (sprintf "#define GKP_HEADER_BYTES %d" HeaderBytes)
    l (sprintf "#define GKP_BINDING_BYTES %d" BindingBytes)
    l (sprintf "#define GKP_CURBE_ENTRY_BYTES %d" CurbeEntryBytes)
    l (sprintf "#define GKP_IDD_BYTES %d" IddBytes)
    for (n, i, d) in fields do
        l (sprintf "#define GKP_H_%s %d /* %s */" n i (d.Replace("*/", "* /")))
    for (n, o) in bindingFields do
        l (sprintf "#define GKP_B_%s %d" n (o / 4))
    for (n, o) in curbeFields do
        l (sprintf "#define GKP_C_%s %d" n (o / 4))
    for (n, v) in enums do
        l (sprintf "#define GKP_%s %d" n v)
    l "#endif"
    sb.ToString()
