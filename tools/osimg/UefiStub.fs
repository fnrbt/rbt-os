/// UEFI entry stub for a freestanding kernel image. Adapted from the legacy fsc
/// boot-image writer's generateUefiStubEx: the same firmware work (GOP query,
/// boot-info page, legacy GOP copy at phys 0x1000, memory map,
/// ExitBootServices), but no fsc context: it hands a boot-info page to a
/// runtime start symbol and leaves R14/R12 alone.
///
/// Contract (agreed with RB3/RC, 2026-12-16):
///   rt_kernel_start(RDI = boot-info page, RSI = kernel entry address), SysV,
///   RSP = 8 mod 16 at its first instruction, RBP = 0, never returns
///   (if it does, the stub hlt-loops: boot services are gone).
/// Boot-info page (4 KiB, zeroed), version 3:
///   +0x00 u64 GOP FrameBufferBase   +0x08 u64 FrameBufferSize
///   +0x10 u32 HorizontalResolution  +0x14 u32 VerticalResolution
///   +0x18 u32 PixelsPerScanLine     +0x1C u32 PixelFormat
///   +0x20 u32 0x474F5021 "GOP!" when the GOP fields are valid
///   +0x28 u64 EFI_SYSTEM_TABLE*     +0x30 u64 ImageHandle
///   +0x38 u64 version = 3           +0x40 u64 symbol table (0 = none)
///   +0x48 u64 linked .text base (address of linked text offset 0)
///   +0x50 u64 UEFI memory map base  +0x58 u64 descriptor count
///   +0x60 u64 descriptor size       +0x68 u64 kernel entry address
///   +0x70 u64 __gctable             +0x78 u64 __gctable_end
///   +0x80 u64 __image_base          +0x88 u64 image size (bytes)
///   +0x90 u64 boot window base      +0x98 u64 boot window size (bytes)
///         (AllocatePages(AnyPages, LoaderData) before GetMemoryMap, so the
///         window is LoaderData in the map; base/size 0 if it failed. The
///         runtime puts the boot heap and kernel stack there.)
///   +0xA0 u64 read-only actor directory (0 = none): u64 count, then
///         {u64 id; ptr <main>; ptr rt_closure_entry; ptr heap literals}[].
///   +0xA8 u64 read-only image asset  +0xB0 u64 length in bytes (both 0 if absent)
/// If the boot-info allocation fails, RDI = 0.
module OsImg.UefiStub

open System
open System.IO
open System.Text
open Fsc.Asm.Encoding
open Fsc.Asm.X64Codec

module Off =
    let Version = 0x38
    let SymTab = 0x40
    let TextBase = 0x48
    let MmapBase = 0x50
    let MmapCount = 0x58
    let MmapDescSize = 0x60
    let Entry = 0x68
    let GcTable = 0x70
    let GcTableEnd = 0x78
    let ImageBase = 0x80
    let ImageSize = 0x88
    let WindowBase = 0x90
    let WindowSize = 0x98
    let ActorDirectory = 0xA0
    let Asset = 0xA8
    let AssetSize = 0xB0

[<Literal>]
let BootInfoVersion = 3

/// Stub code plus its rel32 fixups: (offset of the 4-byte field, symbol);
/// the field must hold address(symbol) - (address(field) + 4).
type Stub = { Code: byte[]; Fixups: (int * string) list }

type Options =
    { /// Symbol the stub calls (the runtime start).
      StartSymbol: string
      /// Symbol whose address is passed in RSI and stored at +0x68.
      EntrySymbol: string
      /// Symbols for +0x48 / +0x70 / +0x78 / +0x80.
      TextBaseSymbol: string
      GcTableSymbol: string
      GcTableEndSymbol: string
      ImageBaseSymbol: string
      ActorDirectorySymbol: string option
      Asset: (string * int) option
      ImageSize: int
      /// Bytes of boot window to allocate (multiple of 4 KiB; 0 = none).
      BootWindowBytes: int64
      /// Also write the GOP fields to physical 0x1000..0x1023 (fsc legacy).
      LegacyGop1000: bool }

let generate (o: Options) : Stub =
    use ms = new MemoryStream()
    let fixups = ResizeArray<int * string>()
    let w (bs: byte[]) = ms.Write(bs, 0, bs.Length)
    let pos () = int ms.Position
    /// lea reg, [rip + symbol]
    let leaSym (r: Reg) (sym: string) =
        let ins = leaRipRel32 r 0
        w ins
        fixups.Add(pos () - 4, sym)
    /// Patch a forward jcc/jmp rel32 emitted at `at` to land here.
    let patchHere (at: int) (mk: int32 -> byte[]) =
        let len = (mk 0).Length
        let target = pos ()
        let bytes = mk (int32 (target - (at + len)))
        ms.Seek(int64 at, SeekOrigin.Begin) |> ignore
        ms.Write(bytes, 0, bytes.Length)
        ms.Seek(int64 target, SeekOrigin.Begin) |> ignore

    // MS ABI entry: RCX = ImageHandle, RDX = SystemTable, RSP = 8 mod 16.
    for r in [ Reg.RDI; Reg.RSI; Reg.RBX; Reg.R12; Reg.R13; Reg.R15 ] do
        w (X64.push r)
    // 6 pushes keep RSP = 8 mod 16; every firmware call below subtracts an
    // odd multiple of 8 so RSP = 0 mod 16 at the call.
    w (X64.movRegReg Reg.R13 Reg.RDX) // SystemTable
    w (X64.movRegReg Reg.R12 Reg.RCX) // ImageHandle

    // Inline UTF-16LE NUL-terminated string jumped over, address loaded into `dst`.
    let loadUtf16 (dst: Reg) (text: string) =
        let chars = Encoding.Unicode.GetBytes(text + "\000")
        let jOver = pos ()
        w (X64.jmpRel32 0)
        let strAt = pos ()
        w chars
        patchHere jOver X64.jmpRel32
        let leaAt = pos ()
        let ins = leaRipRel32 dst 0
        let disp = int32 (strAt - (leaAt + ins.Length))
        w (leaRipRel32 dst disp)

    // Print via SystemTable->ConOut->OutputString (best effort; no-op if null).
    // Safe only before GetMemoryMap (or after ExitBootServices fails permanently).
    let conOutPrint (text: string) =
        w (movRegMemDisp8 Reg.RCX Reg.R13 0x40y) // ConOut
        w (X64.testRegReg Reg.RCX Reg.RCX)
        let jNoCon = pos ()
        w (X64.jeRel32 0)
        w (movRegMemDisp8 Reg.RAX Reg.RCX 0x08y) // OutputString
        w (X64.testRegReg Reg.RAX Reg.RAX)
        let jNoOut = pos ()
        w (X64.jeRel32 0)
        loadUtf16 Reg.RDX text
        w (X64.subImm32 Reg.RSP 40) // 8 mod 16 -> 0 mod 16 at call
        w (X64.callReg Reg.RAX)
        w (X64.addImm32 Reg.RSP 40)
        patchHere jNoCon X64.jeRel32
        patchHere jNoOut X64.jeRel32

    // Clear UEFI text console via ConOut->ClearScreen (offset 0x30).
    let conOutClear () =
        w (movRegMemDisp8 Reg.RCX Reg.R13 0x40y) // ConOut
        w (X64.testRegReg Reg.RCX Reg.RCX)
        let jNoCon = pos ()
        w (X64.jeRel32 0)
        w (movRegMemDisp8 Reg.RAX Reg.RCX 0x30y) // ClearScreen
        w (X64.testRegReg Reg.RAX Reg.RAX)
        let jNoClr = pos ()
        w (X64.jeRel32 0)
        w (X64.subImm32 Reg.RSP 40)
        w (X64.callReg Reg.RAX)
        w (X64.addImm32 Reg.RSP 40)
        patchHere jNoCon X64.jeRel32
        patchHere jNoClr X64.jeRel32

    // Stall via BootServices->Stall(microseconds) (offset 0xF8).
    let bsStall (microseconds: uint32) =
        w (movRegMemDisp8 Reg.RAX Reg.R13 0x60y) // BootServices
        w (X64.testRegReg Reg.RAX Reg.RAX)
        let jNoBs = pos ()
        w (X64.jeRel32 0)
        w (movRegMemDisp32 Reg.RAX Reg.RAX 0xF8) // Stall
        w (X64.testRegReg Reg.RAX Reg.RAX)
        let jNoSt = pos ()
        w (X64.jeRel32 0)
        w (X64.movImm32 Reg.RCX microseconds)
        w (X64.subImm32 Reg.RSP 40)
        w (X64.callReg Reg.RAX)
        w (X64.addImm32 Reg.RSP 40)
        patchHere jNoBs X64.jeRel32
        patchHere jNoSt X64.jeRel32

    // Paint a 160x16 solid 32-bit block at (x = slot*160, y = 0..15) in the GOP fb.
    // Preserves RBX, R12, R13, R15; clobbers RAX, RCX, RDX, RSI, RDI, R8.
    let drawGopBar (slot: int) (rgb: uint32) =
        w (X64.testRegReg Reg.R15 Reg.R15)
        let jNoBi = pos ()
        w (X64.jeRel32 0)
        w (movReg32MemDisp8 Reg.RAX Reg.R15 0x20y)
        w (X64.cmpImm32 Reg.RAX 0x474F5021)
        let jNoMagic = pos ()
        w (X64.jneRel32 0)
        w (movRegMem Reg.RSI Reg.R15) // fb base
        w (X64.testRegReg Reg.RSI Reg.RSI)
        let jNoFb = pos ()
        w (X64.jeRel32 0)
        w (movReg32MemDisp8 Reg.RAX Reg.R15 0x10y) // width
        w (X64.cmpImm32 Reg.RAX ((slot + 1) * 160))
        let jTooNarrow = pos ()
        w [| 0x0Fuy; 0x82uy; 0uy; 0uy; 0uy; 0uy |] // jb rel32
        w (movReg32MemDisp8 Reg.RAX Reg.R15 0x14y) // height
        w (X64.cmpImm32 Reg.RAX 16)
        let jTooShort = pos ()
        w [| 0x0Fuy; 0x82uy; 0uy; 0uy; 0uy; 0uy |] // jb rel32
        w (movReg32MemDisp8 Reg.R8 Reg.R15 0x18y) // pixels per scanline
        w (X64.cmpImm32 Reg.R8 ((slot + 1) * 160))
        let jBadStride = pos ()
        w [| 0x0Fuy; 0x82uy; 0uy; 0uy; 0uy; 0uy |] // jb rel32
        w (X64.shlImm Reg.R8 2) // stride bytes
        if slot > 0 then
            w (X64.addImm32 Reg.RSI (slot * 160 * 4))
        w (X64.movImm32 Reg.RDX 16u) // 16 rows
        w (X64.movImm32 Reg.RAX rgb)
        let rowLoop = pos ()
        w (X64.movRegReg Reg.RDI Reg.RSI)
        w (X64.movImm32 Reg.RCX 160u)
        w [| 0xF3uy; 0xABuy |] // rep stosd
        w (X64.addRegReg Reg.RSI Reg.R8)
        w (X64.subImm32 Reg.RDX 1)
        w (X64.jneRel32 (int32 (rowLoop - (pos () + 6))))
        patchHere jNoBi X64.jeRel32
        patchHere jNoMagic X64.jneRel32
        patchHere jNoFb X64.jeRel32
        let jbRel32 d = Array.append [| 0x0Fuy; 0x82uy |] (BitConverter.GetBytes(d: int32))
        patchHere jTooNarrow jbRel32
        patchHere jTooShort jbRel32
        patchHere jBadStride jbRel32

    // Allocate `pages` of EfiLoaderData (2), preferring below 4 GiB
    // (AllocateMaxAddress=1, addr=0xFFFFF000), falling back to AnyPages=0.
    // Returns EFI_STATUS in RCX and allocated physical address in RDX.
    let allocPagesBelow4G (pages: uint32) =
        w (X64.subImm32 Reg.RSP 40)
        // First try AllocateMaxAddress below 4 GiB
        w (X64.movImm64 Reg.RAX 0xFFFFF000UL)
        w (movMemDisp32Reg Reg.RSP 32 Reg.RAX)
        w (X64.movImm32 Reg.RCX 1u) // AllocateMaxAddress
        w (X64.movImm32 Reg.RDX 2u) // EfiLoaderData
        w (X64.movImm32 Reg.R8 pages)
        w (leaRegMemDisp8 Reg.R9 Reg.RSP 32y)
        w (movRegMemDisp8 Reg.RAX Reg.R13 0x60y)
        w (callMemDisp32 Reg.RAX 0x28)
        w (X64.testRegReg Reg.RAX Reg.RAX)
        let jAllocOk = pos ()
        w (X64.jeRel32 0)
        // Fallback: AllocateAnyPages
        w (X64.xorRegReg Reg.RAX Reg.RAX)
        w (movMemDisp32Reg Reg.RSP 32 Reg.RAX)
        w (X64.xorRegReg Reg.RCX Reg.RCX) // AllocateAnyPages
        w (X64.movImm32 Reg.RDX 2u) // EfiLoaderData
        w (X64.movImm32 Reg.R8 pages)
        w (leaRegMemDisp8 Reg.R9 Reg.RSP 32y)
        w (movRegMemDisp8 Reg.RAX Reg.R13 0x60y)
        w (callMemDisp32 Reg.RAX 0x28)
        patchHere jAllocOk X64.jeRel32
        w (X64.movRegReg Reg.RCX Reg.RAX)
        w (movRegMemDisp32 Reg.RDX Reg.RSP 32)
        w (X64.addImm32 Reg.RSP 40)

    // Clear console, print visible UEFI banner, and pause 2s so it cannot silently flash past.
    conOutClear ()
    conOutPrint "[rbt-os] UEFI v3\r\n"
    bsStall 2000000u

    // --- Boot-info page: 1 page LoaderData (prefer < 4 GiB) -> R15 ---
    allocPagesBelow4G 1u
    w (X64.movRegReg Reg.R15 Reg.RDX)
    w (X64.testRegReg Reg.RCX Reg.RCX)
    let jOk = pos ()
    w (X64.jeRel32 0)
    w (X64.xorRegReg Reg.R15 Reg.R15) // failed: no boot-info page
    patchHere jOk X64.jeRel32

    // Zero it and fill the fixed fields (skipped when R15 = 0).
    w (X64.testRegReg Reg.R15 Reg.R15)
    let jSkipFill = pos ()
    w (X64.jeRel32 0)
    w (X64.movRegReg Reg.RDI Reg.R15)
    w (X64.xorRegReg Reg.RAX Reg.RAX)
    w (X64.movImm32 Reg.RCX 512u)
    w (repStosq ())
    w (movMemDisp8Reg Reg.R15 0x28y Reg.R13)
    w (movMemDisp8Reg Reg.R15 0x30y Reg.R12)
    w (X64.movImm32 Reg.RAX (uint32 BootInfoVersion))
    w (movMemDisp8Reg Reg.R15 (int8 Off.Version) Reg.RAX)
    let storeSym (off: int) (sym: string) =
        leaSym Reg.RAX sym
        w (movMemDisp32Reg Reg.R15 (int32 off) Reg.RAX)
    storeSym Off.TextBase o.TextBaseSymbol
    storeSym Off.Entry o.EntrySymbol
    storeSym Off.GcTable o.GcTableSymbol
    storeSym Off.GcTableEnd o.GcTableEndSymbol
    storeSym Off.ImageBase o.ImageBaseSymbol
    Option.iter (storeSym Off.ActorDirectory) o.ActorDirectorySymbol
    match o.Asset with
    | Some (symbol, length) ->
        storeSym Off.Asset symbol
        w (X64.movImm32 Reg.RAX (uint32 length))
        w (movMemDisp32Reg Reg.R15 (int32 Off.AssetSize) Reg.RAX)
    | None -> () // already zeroed
    w (X64.movImm32 Reg.RAX (uint32 o.ImageSize))
    w (movMemDisp32Reg Reg.R15 (int32 Off.ImageSize) Reg.RAX)
    patchHere jSkipFill X64.jeRel32

    // Store a GOP field (RAX) into the boot-info page and, in legacy mode,
    // at physical 0x1000 + off.
    let storeGop (off: int) (is32: bool) =
        w (X64.testRegReg Reg.R15 Reg.R15)
        let st = if is32 then movMemDisp32Reg32 Reg.R15 (int32 off) Reg.RAX else movMemDisp32Reg Reg.R15 (int32 off) Reg.RAX
        w (X64.jeRel32 (int32 st.Length))
        w st
        if o.LegacyGop1000 then
            w (X64.movImm32 Reg.RCX (uint32 (0x1000 + off)))
            if is32 then w (movMemReg32 Reg.RCX Reg.RAX) else w (movMemReg Reg.RCX Reg.RAX)

    // --- GOP: LocateProtocol(&guid, NULL, &iface) ---
    // GUID 9042a9de-23dc-4a38-96fb-7aded080516a on the stack.
    w (X64.subImm32 Reg.RSP 16)
    w (X64.movImm64 Reg.RAX 0x4a3823dc9042a9deUL)
    w (movMemReg Reg.RSP Reg.RAX)
    w (X64.movImm64 Reg.RAX 0x6a5180d0de7afb96UL)
    w (movMemDisp8Reg Reg.RSP 8y Reg.RAX)
    w (X64.subImm32 Reg.RSP 40)
    w (movRegMemDisp8 Reg.RAX Reg.R13 0x60y)
    w (leaRegMemDisp8 Reg.RCX Reg.RSP 40y)
    w (X64.xorRegReg Reg.RDX Reg.RDX)
    w (leaRegMemDisp8 Reg.R8 Reg.RSP 32y)
    w (callMemDisp32 Reg.RAX 0x140)
    w (X64.testRegReg Reg.RAX Reg.RAX)
    let jNoGop = pos ()
    w (X64.jneRel32 0)
    w (movRegMemDisp32 Reg.RSI Reg.RSP 32) // GOP*
    w (movRegMemDisp8 Reg.RDI Reg.RSI 0x18y) // Mode*
    w (movRegMemDisp8 Reg.RAX Reg.RDI 0x18y) // FrameBufferBase
    storeGop 0x00 false
    w (movRegMemDisp8 Reg.RAX Reg.RDI 0x20y) // FrameBufferSize
    storeGop 0x08 false
    w (movRegMemDisp8 Reg.RSI Reg.RDI 0x08y) // Info*
    w (movReg32MemDisp8 Reg.RAX Reg.RSI 4y)
    storeGop 0x10 true
    w (movReg32MemDisp8 Reg.RAX Reg.RSI 8y)
    storeGop 0x14 true
    w (movReg32MemDisp8 Reg.RAX Reg.RSI 0x20y)
    storeGop 0x18 true
    w (movReg32MemDisp8 Reg.RAX Reg.RSI 0x0Cy)
    storeGop 0x1C true
    w (X64.movImm32 Reg.RAX 0x474F5021u)
    storeGop 0x20 true
    patchHere jNoGop X64.jneRel32
    w (X64.addImm32 Reg.RSP 56)

    // Stage 1: Blue bar (UEFI GOP OK)
    drawGopBar 0 0x000066FFu
    conOutPrint "[rbt-os] GOP OK\r\n"

    // --- Boot window: LoaderData (prefer < 4 GiB) -> +0x90/+0x98 ---
    if o.BootWindowBytes > 0L then
        if o.BootWindowBytes % 4096L <> 0L then failwith "boot window size must be a multiple of 4 KiB"
        allocPagesBelow4G (uint32 (o.BootWindowBytes / 4096L))
        w (X64.testRegReg Reg.R15 Reg.R15)
        let jNoInfoW = pos ()
        w (X64.jeRel32 0)
        w (X64.testRegReg Reg.RCX Reg.RCX)
        let jFailW = pos ()
        w (X64.jneRel32 0)
        w (movMemDisp32Reg Reg.R15 (int32 Off.WindowBase) Reg.RDX)
        w (X64.movImm64 Reg.RAX (uint64 o.BootWindowBytes))
        w (movMemDisp32Reg Reg.R15 (int32 Off.WindowSize) Reg.RAX)
        patchHere jNoInfoW X64.jeRel32
        patchHere jFailW X64.jneRel32

    // --- Memory map buffer: 64 pages (256 KiB, prefer < 4 GiB) -> RBX ---
    let mmapPages = 64
    allocPagesBelow4G (uint32 mmapPages)
    w (X64.movRegReg Reg.RBX Reg.RDX)

    // GetMemoryMap + ExitBootServices retry loop (up to 16 attempts; NO printing inside!).
    // Frame: shadow[0..31] arg5[32] size[40] key[48] descSize[56] descVer[64] retries[72];
    // 88 bytes keeps RSP = 0 mod 16 at the calls.
    w (X64.subImm32 Reg.RSP 88)
    w (X64.movImm32 Reg.RAX 16u)
    w (movMemDisp8Reg Reg.RSP 72y Reg.RAX)
    let ebsLoop = pos ()
    w (X64.movImm64 Reg.RAX (uint64 (mmapPages * 4096)))
    w (movMemDisp32Reg Reg.RSP 40 Reg.RAX)
    w (X64.xorRegReg Reg.RAX Reg.RAX)
    w (movMemDisp32Reg Reg.RSP 48 Reg.RAX)
    w (movMemDisp32Reg Reg.RSP 56 Reg.RAX)
    w (movMemDisp32Reg Reg.RSP 64 Reg.RAX)
    w (leaRegMemDisp8 Reg.RCX Reg.RSP 40y)
    w (X64.movRegReg Reg.RDX Reg.RBX)
    w (leaRegMemDisp8 Reg.R8 Reg.RSP 48y)
    w (leaRegMemDisp8 Reg.R9 Reg.RSP 56y)
    w (leaRegMemDisp8 Reg.RAX Reg.RSP 64y)
    w (movMemDisp32Reg Reg.RSP 32 Reg.RAX)
    w (movRegMemDisp8 Reg.RAX Reg.R13 0x60y)
    w (callMemDisp32 Reg.RAX 0x38)
    w (X64.testRegReg Reg.RAX Reg.RAX)
    let jGmmFail = pos ()
    w (X64.jneRel32 0)
    // Check descSize != 0 before dividing
    w (movRegMemDisp8 Reg.RCX Reg.RSP 56y)
    w (X64.testRegReg Reg.RCX Reg.RCX)
    let jDescZero = pos ()
    w (X64.jeRel32 0)
    // Memory map into the boot-info page (if any).
    w (X64.testRegReg Reg.R15 Reg.R15)
    let jNoInfo = pos ()
    w (X64.jeRel32 0)
    w (movMemDisp32Reg Reg.R15 (int32 Off.MmapBase) Reg.RBX)
    w (movRegMemDisp8 Reg.RAX Reg.RSP 40y) // size in bytes
    w (movRegMemDisp8 Reg.RCX Reg.RSP 56y) // descriptor size
    w (X64.xorRegReg Reg.RDX Reg.RDX)
    w (idivReg Reg.RCX)
    w (movMemDisp32Reg Reg.R15 (int32 Off.MmapCount) Reg.RAX)
    w (movRegMemDisp8 Reg.RAX Reg.RSP 56y)
    w (movMemDisp32Reg Reg.R15 (int32 Off.MmapDescSize) Reg.RAX)
    patchHere jNoInfo X64.jeRel32
    // ExitBootServices(ImageHandle, MapKey).
    w (X64.movRegReg Reg.RCX Reg.R12)
    w (movRegMemDisp8 Reg.RDX Reg.RSP 48y)
    w (movRegMemDisp8 Reg.RAX Reg.R13 0x60y)
    w (callMemDisp32 Reg.RAX 0xE8)
    w (X64.testRegReg Reg.RAX Reg.RAX)
    let jEbsOk = pos ()
    w (X64.jeRel32 0)
    patchHere jGmmFail X64.jneRel32
    patchHere jDescZero X64.jeRel32
    w (movRegMemDisp8 Reg.RAX Reg.RSP 72y)
    w (X64.subImm32 Reg.RAX 1)
    w (movMemDisp8Reg Reg.RSP 72y Reg.RAX)
    w (X64.jneRel32 (int32 (ebsLoop - (pos () + 6))))
    // All 16 attempts failed: paint red bar, print error, pause 8s, return EFI_ABORTED cleanly.
    w (X64.addImm32 Reg.RSP 88)
    drawGopBar 1 0x00FF0000u
    conOutPrint "[rbt-os] EBS FAIL\r\n"
    bsStall 8000000u
    for r in [ Reg.R15; Reg.R13; Reg.R12; Reg.RBX; Reg.RSI; Reg.RDI ] do
        w (X64.pop r)
    w (X64.movImm64 Reg.RAX 0x8000000000000015UL) // EFI_ABORTED
    w (X64.ret ())

    patchHere jEbsOk X64.jeRel32
    w (X64.addImm32 Reg.RSP 88)

    // Stage 2: Cyan bar (ExitBootServices OK)
    drawGopBar 1 0x0000CCCCu

    // --- rt_kernel_start(bootInfo, entry) with RBP = 0 ---
    w (X64.movRegReg Reg.RDI Reg.R15)
    leaSym Reg.RSI o.EntrySymbol
    w (X64.subImm32 Reg.RSP 8) // RSP = 0 mod 16 at the call
    w (X64.xorRegReg Reg.RBP Reg.RBP)
    w (X64.callRel32 0)
    fixups.Add(pos () - 4, o.StartSymbol)
    // Not reached: hlt forever.
    let spin = pos ()
    w (cli ())
    w (hlt ())
    w [| 0xEBuy; byte (sbyte (spin - (pos () + 2))) |]
    { Code = ms.ToArray(); Fixups = List.ofSeq fixups }
