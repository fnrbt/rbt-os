[<AutoOpen>]
module RtBoot

// ============================================================================
// OS layer v1: runtime boot facts (tracks RB7/RB8 for fsc, RB3 for rbt). Part
// of the runtime layer (rt.fsi "boot"), split out of rt.fs so files compiled
// before page.fs/rt.fs (pci.fs, page.fs) can use it. Only boot-context reads:
// the final UEFI memory map and the boot-info scalars.
//
// Opaque values (README "OPAQUE VALUE TYPES"): OS code uses the scalar
// accessors (bootMemDescType i, bootGopFb (), ...), never record fields. The
// accessors build no records, so they are safe in PID 0 (no GC heap).
// bootInfo ()/bootMemDesc i return whole records for code that has a heap.
//
// `0 = unknown`: under fsc the UEFI stub does not hand over ImageBytes, the
// boot stack range or the CPU count; those accessors return 0.
// ============================================================================

#if RBT
[<Struct>]
#endif
type BootInfo =
    { MemMapK: KPtr; MemMapCount: int; MemDescBytes: int<bytes>
      HeapWindow: PAddr; HeapWindowBytes: int64<bytes>
      ImageBase: PAddr; ImageBytes: int64<bytes>
      BootStackLo: PAddr; BootStackHi: PAddr
      GopFb: PAddr; GopStride: int<bytes>; GopW: int<px>; GopH: int<px>
      Rsdp: PAddr; CpuCount: int }

/// One UEFI memory map entry (EFI_MEMORY_DESCRIPTOR: Type u32 +0, PhysicalStart +8,
/// NumberOfPages +24, Attribute +32).
#if RBT
[<Struct>]
#endif
type MemDesc = { Type: int; Phys: PAddr; Pages: int64; Attr: int64 }

#if RBT
// rbt: rt_kernel_start stores the boot-info page (osimg UefiStub, version 3) in the kernel
// heap's host block (BootInfo, ctx-120); spawned heaps inherit it. Page: +0x00 GOP fb,
// +0x10/+0x14 width/height, +0x18 pixels per scan line, +0x20 "GOP!", +0x28
// EFI_SYSTEM_TABLE*, +0x50/+0x58/+0x60 memory map base/count/descriptor size, +0x80/+0x88
// image base/size, +0x90/+0x98 boot heap window (its last 1 MiB is the boot stack).
let rtBootPage () : int64 = Raw.ctxRead64 -120
let rtBootRd (off: int64) : int64 = let bi = rtBootPage () in if bi = 0L then 0L else Raw.rd64 (bi + off)
let rtBootStackBytes = 1048576L
let rtGopOk () : bool =
    let bi = rtBootPage ()
    bi <> 0L && Raw.rd32 (bi + 0x20L) = 0x474F5021
let bootMemMapK () : KPtr = kptrOf (rtBootRd 0x50L)
let bootMemDescCount () : int = if rtBootRd 0x50L = 0L then 0 else int (rtBootRd 0x58L)
let bootMemDescBytes () : int<bytes> = int (rtBootRd 0x60L) * 1<bytes>
let bootHeapWindow () : PAddr = paddrOf (rtBootRd 0x90L)
let bootHeapWindowBytes () : int64<bytes> = rtBootRd 0x98L * 1L<bytes>
let bootImageBase () : PAddr = paddrOf (rtBootRd 0x80L)
let bootImageBytes () : int64<bytes> = rtBootRd 0x88L * 1L<bytes>
let bootStackHi () : PAddr = paddrOf (if rtBootRd 0x90L = 0L then 0L else rtBootRd 0x90L + rtBootRd 0x98L)
let bootStackLo () : PAddr = paddrOf (if rtBootRd 0x90L = 0L then 0L else rtBootRd 0x90L + rtBootRd 0x98L - rtBootStackBytes)
let bootGopFb () : PAddr = paddrOf (if rtGopOk () then Raw.rd64 (rtBootPage ()) else 0L)
let bootGopStride () : int<bytes> = (if rtGopOk () then Raw.rd32 (rtBootPage () + 0x18L) * 4 else 0) * 1<bytes>
let bootGopW () : int<px> = (if rtGopOk () then Raw.rd32 (rtBootPage () + 0x10L) else 0) * 1<px>
let bootGopH () : int<px> = (if rtGopOk () then Raw.rd32 (rtBootPage () + 0x14L) else 0) * 1<px>
let bootCpuCount () : int = 0                          // 0 = unknown (ap.fs counts the MADT)
#else
// fsc: the UEFI stub (compiler/BootImage.fs) leaves the memory map in ctx +40/+48/+56,
// the boot heap in ctx +16/+24/+32, the code base in ctx +192 and the boot-info page
// pointer in ctx +64: +0x00 GOP fb, +0x10/+0x14 width/height, +0x18 pixels per scan
// line, +0x20 "GOP!" when valid, +0x28 EFI_SYSTEM_TABLE*. Only the kernel's (boot)
// context carries them: the first call, made by the kernel at boot, records it for
// calls from any proc later.
let mutable rtBootCtx = 0L
let rtBootCtxGet () : int64 =
    if rtBootCtx = 0L then rtBootCtx <- int64 (ctxSelfAddr ())
    rtBootCtx
let rtBootRd (off: int64) : int64 = Raw.rd64 (rtBootCtxGet () + off)
let rtBootPage () : int64 = rtBootRd 64L
let rtGopOk () : bool =
    let bi = rtBootPage ()
    bi <> 0L && Raw.rd32 (bi + 0x20L) = 0x474F5021

let bootMemMapK () : KPtr = kptrOf (rtBootRd 40L)
let bootMemDescCount () : int = if rtBootRd 40L = 0L then 0 else int (rtBootRd 48L)
let bootMemDescBytes () : int<bytes> = int (rtBootRd 56L) * 1<bytes>
let bootHeapWindow () : PAddr =
    let a = rtBootRd 16L
    let b = rtBootRd 24L
    paddrOf (if a < b then a else b)
let bootHeapWindowBytes () : int64<bytes> = 2L * rtBootRd 32L * 1L<bytes>
/// fsc: the code base (address of code offset 0).
let bootImageBase () : PAddr = paddrOf (rtBootRd 192L)
let bootImageBytes () : int64<bytes> = 0L<bytes>       // 0 = unknown (fsc)
let bootStackLo () : PAddr = paddrOf 0L                // 0 = unknown (fsc)
let bootStackHi () : PAddr = paddrOf 0L                // 0 = unknown (fsc)
let bootGopFb () : PAddr = paddrOf (if rtGopOk () then Raw.rd64 (rtBootPage ()) else 0L)
let bootGopStride () : int<bytes> = (if rtGopOk () then Raw.rd32 (rtBootPage () + 0x18L) * 4 else 0) * 1<bytes>
let bootGopW () : int<px> = (if rtGopOk () then Raw.rd32 (rtBootPage () + 0x10L) else 0) * 1<px>
let bootGopH () : int<px> = (if rtGopOk () then Raw.rd32 (rtBootPage () + 0x14L) else 0) * 1<px>

let bootCpuCount () : int = 0                          // 0 = unknown (fsc; ap.fs counts the MADT)
#endif

// ---- shared: RSDP (both boot-info pages keep EFI_SYSTEM_TABLE* at +0x28) ----
let rtGuidIs (g: int64) (a: int) (b: int) (c: int) (d: int) =
    Raw.rd32 g = a && Raw.rd32 (g + 4L) = b && Raw.rd32 (g + 8L) = c && Raw.rd32 (g + 12L) = d
let rtIsRsdp (p: int64) = p <> 0L && Raw.rd32 p = 0x20445352 && Raw.rd32 (p + 4L) = 0x20525450   // "RSD PTR "
/// RSDP from the EFI configuration table: ACPI 2.0 GUID first, then 1.0. 0 = none.
let bootRsdp () : PAddr =
    let bi = rtBootPage ()
    let st = if bi = 0L then 0L else Raw.rd64 (bi + 0x28L)
    if st = 0L || Raw.rd32 st <> 0x20494249 || Raw.rd32 (st + 4L) <> 0x54535953 then paddrOf 0L
    else
        let n = Raw.rd64 (st + 0x68L)
        let ct = Raw.rd64 (st + 0x70L)
        let mutable r20 = 0L
        let mutable r10 = 0L
        let mutable i = 0L
        while ct <> 0L && i < n && i < 256L do
            let e = ct + i * 24L
            if rtGuidIs e 0x8868E871 0x11D3E4F1 0x800022BC 0x81883CC7 then r20 <- Raw.rd64 (e + 16L)
            if rtGuidIs e 0xEB9D2D30 0x11D32D88 0x9000169A 0x4DC13F27 then r10 <- Raw.rd64 (e + 16L)
            i <- i + 1L
        paddrOf (if rtIsRsdp r20 then r20 elif rtIsRsdp r10 then r10 else 0L)

// ---- shared: memory map entries (scalars; no record) ----
let rtMemDescAt (i: int) : KPtr = kAdd (bootMemMapK ()) ((i * int (bootMemDescBytes ())) * 1<bytes>)
/// UEFI memory type of entry i (7 = conventional, 3/4 = boot services code/data, ...).
let bootMemDescType (i: int) : int = kRd32 (rtMemDescAt i) 0<bytes>
let bootMemDescPhys (i: int) : PAddr = paddrOf (kRd64 (rtMemDescAt i) 8<bytes>)
let bootMemDescPages (i: int) : int64 = kRd64 (rtMemDescAt i) 24<bytes>
let bootMemDescAttr (i: int) : int64 = kRd64 (rtMemDescAt i) 32<bytes>

// ---- shared: whole records (allocate under fsc: not for PID 0 loops) ----
let bootMemDesc (i: int) : MemDesc =
    { Type = bootMemDescType i; Phys = bootMemDescPhys i; Pages = bootMemDescPages i; Attr = bootMemDescAttr i }
let bootInfo () : BootInfo =
    { MemMapK = bootMemMapK (); MemMapCount = bootMemDescCount (); MemDescBytes = bootMemDescBytes ()
      HeapWindow = bootHeapWindow (); HeapWindowBytes = bootHeapWindowBytes ()
      ImageBase = bootImageBase (); ImageBytes = bootImageBytes ()
      BootStackLo = bootStackLo (); BootStackHi = bootStackHi ()
      GopFb = bootGopFb (); GopStride = bootGopStride (); GopW = bootGopW (); GopH = bootGopH ()
      Rsdp = bootRsdp (); CpuCount = bootCpuCount () }
