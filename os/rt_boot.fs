[<AutoOpen>]
module RtBoot

// ============================================================================
// OS layer v1: runtime boot facts. Part
// of the runtime layer (rt.fsi "boot"), split out of rt.fs so files compiled
// before page.fs/rt.fs (pci.fs, page.fs) can use it. Only boot-context reads:
// the final UEFI memory map and the boot-info scalars.
//
// Opaque values (README "OPAQUE VALUE TYPES"): OS code uses the scalar
// accessors (bootMemDescType i, bootGopFb (), ...), never record fields. The
// accessors build no records, so they are safe in PID 0 (no GC heap).
// bootInfo ()/bootMemDesc i return whole records for code that has a heap.
//
// ============================================================================

[<Struct>]
type BootInfo =
    { MemMapK: KPtr; MemMapCount: int; MemDescBytes: int<bytes>
      HeapWindow: PAddr; HeapWindowBytes: int64<bytes>
      ImageBase: PAddr; ImageBytes: int64<bytes>
      BootStackLo: PAddr; BootStackHi: PAddr
      GopFb: PAddr; GopStride: int<bytes>; GopW: int<px>; GopH: int<px>
      Rsdp: PAddr; CpuCount: int }

/// One UEFI memory map entry (EFI_MEMORY_DESCRIPTOR: Type u32 +0, PhysicalStart +8,
/// NumberOfPages +24, Attribute +32).
[<Struct>]
type MemDesc = { Type: int; Phys: PAddr; Pages: int64; Attr: int64 }

// rbt: rt_kernel_start stores the boot-info page (osimg UefiStub, version 3) in the kernel
// heap's host block (BootInfo, ctx-120); spawned heaps inherit it. Page: +0x00 GOP fb,
// +0x10/+0x14 width/height, +0x18 pixels per scan line, +0x20 "GOP!", +0x28
// EFI_SYSTEM_TABLE*, +0x50/+0x58/+0x60 memory map base/count/descriptor size, +0x80/+0x88
// image base/size, +0x90/+0x98 boot heap window (its last 1 MiB is the boot stack).
let rtBootPage () : int64 = Raw.ctxRead64 -120
let rtBootRd (off: int64) : int64 = let bi = rtBootPage () in if bi = 0L then 0L else Raw.rd64 (bi + off)
let rtBootWr (off: int64) (v: int64) : unit =
    let bi = rtBootPage ()
    if bi <> 0L then Raw.wr64 (bi + off) v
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

// ---- native guest: a direct VMM boot, without firmware ----
// The VMM fills the same version 3 page and adds: +0xB8 vCPU count, +0xC0 TSC Hz,
// +0xC8/+0xD0 bootstrap link GPA/size, +0xD8 RAM bytes, +0xE0 "RBT1". The UEFI stub
// zeroes the whole page, so a physical boot never has the magic.
let bootNative () : bool = rtBootRd 0xE0L = 0x31544252L
/// Real UEFI firmware booted this machine: the stub stored its EFI_SYSTEM_TABLE*.
/// False for a native guest and without a boot page. Tests the pointer only and never
/// follows it, so it is safe after the firmware's memory is reclaimed.
let bootFirmwareAvailable () : bool = not (bootNative ()) && rtBootRd 0x28L <> 0L
let bootNativeTscHz () : int64 = if bootNative () then rtBootRd 0xC0L else 0L
let bootNativeLink () : KPtr = kptrOf (if bootNative () then rtBootRd 0xC8L else 0L)
let bootNativeLinkBytes () : int<bytes> = (if bootNative () then int (rtBootRd 0xD0L) else 0) * 1<bytes>
// Optional package admission, set by the host's composer from the signed OS it
// selected: +0xF0 Notes digest (32 bytes), +0x110 OS generation, +0x118
// Compositor digest (32 bytes), +0x140 app catalog digest (32 bytes). A zero
// generation means none of them; a zero digest means that one is absent.
/// Generation of the signed OS that admitted the packages; 0 = none, or not a native guest.
let bootNativeGeneration () : int64 =
    let generation = if bootNative () then rtBootRd 0x110L else 0L
    if generation > 0L then generation else 0L
let private rtNativeDigest (off: int64) : byte[] =
    if bootNativeGeneration () = 0L ||
       (rtBootRd off ||| rtBootRd (off + 8L) ||| rtBootRd (off + 16L) ||| rtBootRd (off + 24L)) = 0L then [||]
    else
        let first = rtBootPage () + off
        let digest = Array.zeroCreate<byte> 32
        for i = 0 to 31 do digest.[i] <- byte (Raw.rd8 (first + int64 i))
        digest
/// The admitted Notes package digest: exactly 32 bytes, or empty if absent.
/// Returns a fresh array, so the caller needs a heap.
let bootNativeNotesDigest () : byte[] = rtNativeDigest 0xF0L
/// The admitted Compositor package digest, on the same terms.
let bootNativeCompositorDigest () : byte[] = rtNativeDigest 0x118L
/// The digest of the admitted app catalog, on the same terms.
let bootNativeCatalogDigest () : byte[] = rtNativeDigest 0x140L
/// Unvalidated desktop size hint at +0x138 (ShellWire.decodeViewport); 0 = none.
let bootNativeViewport () : int64 = if bootNative () then rtBootRd 0x138L else 0L
/// 0 = unknown (ap.fs counts the MADT).
let bootCpuCount () : int = if bootNative () then 1 else 0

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

// ---- native guest: handoff validation ----
// Every conventional range must be RAM that neither the image nor the boot
// window owns: the page allocator hands out whatever the map calls type 7.
// The page counts are bounded before use, so no end address can wrap.
let private rtNativeMapOk (ram: int64) (ownedLo: int64) (ownedHi: int64) : bool =
    let count = rtBootRd 0x58L
    let size = rtBootRd 0x60L
    if rtBootRd 0x50L <> 0x11000L || count < 1L || count > 256L ||
       size < 40L || size > 256L || size &&& 7L <> 0L then false
    else
        let mutable ok = true
        let mutable usable = false
        let mutable i = 0
        while i < int count && ok do
            if bootMemDescType i = 7 then
                let phys = int64 (bootMemDescPhys i)
                let pages = bootMemDescPages i
                ok <- phys >= 0L && phys < ram && phys &&& 4095L = 0L &&
                      pages > 0L && pages <= (ram - phys) / 4096L &&
                      (phys + pages * 4096L <= ownedLo || phys >= ownedHi)
                usable <- true
            i <- i + 1
        ok && usable

/// What is wrong with a native handoff, or "". Reads only the boot page and the
/// map, so it can run before the page allocator and the early log.
let bootNativeFault () : string =
    let ram = rtBootRd 0xD8L
    let hz = rtBootRd 0xC0L
    let image = rtBootRd 0x80L
    let imageBytes = rtBootRd 0x88L
    let window = rtBootRd 0x90L
    let windowBytes = rtBootRd 0x98L
    let rsp = int64 (ArchHw.readSp ())
    if rtBootPage () <> 0x10000L || rtBootRd 0x38L <> 3L then "[RBT-NATIVE] bad boot page"
    elif rtBootRd 0x28L <> 0L || rtBootRd 0x30L <> 0L || rtBootRd 0L <> 0L || rtGopOk () then
        "[RBT-NATIVE] unexpected firmware or framebuffer"
    elif rtBootRd 0xB8L <> 1L then "[RBT-NATIVE] requires one vCPU"
    elif hz < 100000000L || hz > 10000000000L then "[RBT-NATIVE] bad TSC rate"
    elif rtBootRd 0xC8L <> 0xC0000000L || rtBootRd 0xD0L <> 0x200000L then "[RBT-NATIVE] bad bootstrap link"
    elif ram < 0x20000000L || ram > 0xC0000000L || ram &&& 0x1FFFFFL <> 0L then "[RBT-NATIVE] bad RAM size"
    elif image <> 0x1000000L || imageBytes <= 0L || imageBytes > ram - image then "[RBT-NATIVE] bad image range"
    elif window <> ((image + imageBytes + 4095L) &&& ~~~4095L) || windowBytes &&& 4095L <> 0L ||
         windowBytes <= rtBootStackBytes || windowBytes > ram - window then "[RBT-NATIVE] bad boot window"
    elif rsp <= window + windowBytes - rtBootStackBytes || rsp > window + windowBytes then
        "[RBT-NATIVE] stack outside the boot window"
    elif not (rtNativeMapOk ram image (window + windowBytes)) then "[RBT-NATIVE] bad memory map"
    else ""

// ---- whole records ----
let bootMemDesc (i: int) : MemDesc =
    { Type = bootMemDescType i; Phys = bootMemDescPhys i; Pages = bootMemDescPages i; Attr = bootMemDescAttr i }
let bootInfo () : BootInfo =
    { MemMapK = bootMemMapK (); MemMapCount = bootMemDescCount (); MemDescBytes = bootMemDescBytes ()
      HeapWindow = bootHeapWindow (); HeapWindowBytes = bootHeapWindowBytes ()
      ImageBase = bootImageBase (); ImageBytes = bootImageBytes ()
      BootStackLo = bootStackLo (); BootStackHi = bootStackHi ()
      GopFb = bootGopFb (); GopStride = bootGopStride (); GopW = bootGopW (); GopH = bootGopH ()
      Rsdp = bootRsdp (); CpuCount = bootCpuCount () }
