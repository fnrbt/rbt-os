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
/// If the boot-info allocation fails, RDI = 0.
module OsImg.UefiStub

open System
open System.IO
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

    // --- Boot-info page: AllocatePages(AnyPages, LoaderData, 1, &addr) -> R15 ---
    w (X64.subImm32 Reg.RSP 40)
    w (X64.xorRegReg Reg.RAX Reg.RAX)
    w (movMemDisp32Reg Reg.RSP 32 Reg.RAX)
    w (X64.xorRegReg Reg.RCX Reg.RCX)
    w (X64.movImm32 Reg.RDX 2u)
    w (X64.movImm32 Reg.R8 1u)
    w (leaRegMemDisp8 Reg.R9 Reg.RSP 32y)
    w (movRegMemDisp8 Reg.RAX Reg.R13 0x60y)
    w (callMemDisp32 Reg.RAX 0x28)
    w (X64.movRegReg Reg.RCX Reg.RAX)
    w (movRegMemDisp32 Reg.R15 Reg.RSP 32)
    w (X64.addImm32 Reg.RSP 40)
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

    // --- Boot window: AllocatePages(AnyPages, LoaderData, n, &addr) -> +0x90/+0x98 ---
    if o.BootWindowBytes > 0L then
        if o.BootWindowBytes % 4096L <> 0L then failwith "boot window size must be a multiple of 4 KiB"
        w (X64.subImm32 Reg.RSP 40)
        w (X64.xorRegReg Reg.RAX Reg.RAX)
        w (movMemDisp32Reg Reg.RSP 32 Reg.RAX)
        w (X64.xorRegReg Reg.RCX Reg.RCX)
        w (X64.movImm32 Reg.RDX 2u)
        w (X64.movImm32 Reg.R8 (uint32 (o.BootWindowBytes / 4096L)))
        w (leaRegMemDisp8 Reg.R9 Reg.RSP 32y)
        w (movRegMemDisp8 Reg.RAX Reg.R13 0x60y)
        w (callMemDisp32 Reg.RAX 0x28)
        w (X64.movRegReg Reg.RCX Reg.RAX)          // EFI_STATUS
        w (movRegMemDisp32 Reg.RDX Reg.RSP 32)     // base
        w (X64.addImm32 Reg.RSP 40)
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

    // --- Memory map buffer: AllocatePages(AnyPages, LoaderData, 32, &addr) -> RBX ---
    let mmapPages = 32
    w (X64.subImm32 Reg.RSP 40)
    w (X64.xorRegReg Reg.RAX Reg.RAX)
    w (movMemDisp32Reg Reg.RSP 32 Reg.RAX)
    w (X64.xorRegReg Reg.RCX Reg.RCX)
    w (X64.movImm32 Reg.RDX 2u)
    w (X64.movImm32 Reg.R8 (uint32 mmapPages))
    w (leaRegMemDisp8 Reg.R9 Reg.RSP 32y)
    w (movRegMemDisp8 Reg.RAX Reg.R13 0x60y)
    w (callMemDisp32 Reg.RAX 0x28)
    w (movRegMemDisp32 Reg.RBX Reg.RSP 32)
    w (X64.addImm32 Reg.RSP 40)

    // GetMemoryMap(&size, map, &key, &descSize, &descVersion).
    // Frame: shadow[0..31] arg5[32] size[40] key[48] descSize[56] descVer[64];
    // 88 bytes keeps RSP = 0 mod 16 at the call.
    w (X64.subImm32 Reg.RSP 88)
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
    // ExitBootServices(ImageHandle, MapKey). No boot services after this.
    w (X64.movRegReg Reg.RCX Reg.R12)
    w (movRegMemDisp8 Reg.RDX Reg.RSP 48y)
    w (movRegMemDisp8 Reg.RAX Reg.R13 0x60y)
    w (callMemDisp32 Reg.RAX 0xE8)
    w (X64.addImm32 Reg.RSP 88)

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
