/// The integrated GPU PCI function: BARs, config space and the IP blocks of
/// the chip table.
///   BAR0  64-bit prefetchable  host-mapped RAM alias onto the UMA carve-out
///   BAR2  64-bit prefetchable  doorbells
///   BAR4  I/O 256 B            MM_INDEX/MM_DATA
///   BAR5  32-bit               MMIO registers (512 KiB; MSI-X table/PBA at 0x42000/0x43000)
namespace FakeAmd

open System
open System.Collections.Generic

type BarDesc = { Index: int; Is64: bool; Prefetch: bool; Io: bool; Size: int64 }

type AmdApu(opts: AmdOptions, host: IAmdHost, clock: IDeviceClock) =
    let chip = opts.Chip
    do if not chip.IsApu then invalidArg "opts" "Vega APU device cannot model discrete chips"
    let lint = Lint(fun m -> host.Log(1, m))
    /// Level 2 = an unmodelled access: a lint finding, keyed by its first word pair.
    let log lvl (msg: string) =
        if lvl = 2 then
            let sp = msg.IndexOf ' '
            lint.Report(msg.Substring(0, sp), msg.Split(' ').[2], msg.Substring(sp + 1))
        else host.Log(lvl, msg)
    let regs = RegFile(int (chip.MmioBarSize / 4L), log)
    let vramSize = uint64 opts.VramMb * 1048576UL
    let vramBase = AmdOptions.vramBase opts
    let ctx =
        { Chip = chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = vramBase; VramSize = vramSize; Linter = lint }
    let pci = PciConfig()

    // ---- SMN (system management network) space, reached through PCIE_INDEX2/DATA2.
    let smn = Dictionary<uint32, uint32>()
    let isClockGatingSmn a =
        a = 0x1013a05cu || a = 0x11180070u   // NBIF_MGCG_CTRL_LCLK, PCIE_CNTL2
    let smnRead (a: uint32) =
        let v = match smn.TryGetValue a with | true, v -> v | _ -> 0u
        if not (isClockGatingSmn a) then lint.Report("unmodelled_smn", a.ToString("x"), $"""SMN read 0x{a:x8} = 0x{v:x8}""")
        v
    let smnWrite (a: uint32) (v: uint32) =
        if not (isClockGatingSmn a) then lint.Report("unmodelled_smn", a.ToString("x"), $"""SMN write 0x{a:x8} <- 0x{v:x8}""")
        smn.[a] <- v

    let doorbellReported = HashSet<int>()
    let doorbellHi : uint32[] = Array.zeroCreate (int (chip.DoorbellBarSize / 4L))
    let mem = PhysMem(host)
    let nbio = Nbio7(ctx, smnRead, smnWrite)
    let gmc = Gmc9(ctx, mem)
    let ih = Ih4(ctx, mem)
    let psp = Psp10(ctx, gmc)
    let smu = Smu10(ctx, gmc)
    let sdma = Sdma4(ctx, gmc, ih)
    let gfx = Gfx9(ctx, gmc, ih)
    let vcn = Vcn1(ctx, gmc, ih)
    do
        psp.Bind(PspFw.SDMA0, sdma.Firmware)
        psp.Bind(PspFw.VCN, vcn.Firmware)
        for t, slot in gfx.Firmware do psp.Bind(t, slot)
        smu.OnDriverReset <- fun () -> gfx.Reset(); sdma.Reset()
    let blocks : IpBlock list =
        [ nbio :> IpBlock; gmc :> IpBlock; ih :> IpBlock; Hdp4(ctx) :> IpBlock; Athub1(ctx) :> IpBlock
          SocMisc(ctx) :> IpBlock; Dcn1(ctx) :> IpBlock; psp :> IpBlock; smu :> IpBlock
          gfx :> IpBlock; sdma :> IpBlock; vcn :> IpBlock ]

    /// Doorbell routing (BAR2, dword index): the NBIO ranges select SDMA / IH /
    /// MMSCH (VCN); everything else goes to the CP.
    let doorbell (index: int) (value: uint64) =
        let inRange reg =
            match nbio.DoorbellRange reg with
            | Some (first, size) -> index >= first && index < first + size
            | None -> false
        if inRange FakeAmd.RavenRegs.Nbio.BIF_IH_DOORBELL_RANGE then ih.DoorbellRptr(uint32 value)
        elif inRange FakeAmd.RavenRegs.Nbio.BIF_SDMA0_DOORBELL_RANGE then sdma.Doorbell(index, value)
        elif gfx.Doorbell(index, value) then ()
        else
            if doorbellReported.Add index then
                lint.Report("unrouted_doorbell", index.ToString("x"), $"""doorbell dword 0x{index:x} <- 0x{value:x} outside every enabled range""")

    let bars =
        [ { Index = 0; Is64 = true; Prefetch = true; Io = false; Size = chip.FbBarSize }
          { Index = 2; Is64 = true; Prefetch = true; Io = false; Size = chip.DoorbellBarSize }
          { Index = 4; Is64 = false; Prefetch = false; Io = true; Size = 256L }
          { Index = 5; Is64 = false; Prefetch = false; Io = false; Size = chip.MmioBarSize } ]

    let readLe (b: byte[]) len =
        let mutable v = 0UL
        let n = min (min len 8) b.Length
        for i in 0 .. n - 1 do v <- v ||| (uint64 b.[i] <<< (8 * i))
        v
    let writeLe (b: byte[]) len (v: uint64) =
        let n = min len b.Length
        for i in 0 .. n - 1 do
            b.[i] <- if i < 8 then byte (v >>> (8 * i)) else 0uy

    let mmioAddr (off: uint64) =
        let dw = off >>> 2
        if dw < uint64 regs.Size then int dw else -1
    let mmioRead (off: uint64) (buf: byte[]) (len: int) =
        // dword granular; sub-dword reads pick bytes, 8-byte reads take two dwords
        if len > 0 then
            let a = mmioAddr off
            if a < 0 then
                System.Array.Clear(buf, 0, min len buf.Length)
            else
                let sh = int (off &&& 3UL) * 8
                if len = 8 then writeLe buf 8 (uint64 (regs.Read a) ||| (uint64 (regs.Read(a + 1)) <<< 32))
                else writeLe buf len (uint64 (regs.Read a) >>> sh)
    let mmioWrite (off: uint64) (buf: byte[]) (len: int) =
        let a = mmioAddr off
        if a >= 0 && len > 0 && len <= buf.Length then
            let v = readLe buf len
            match len with
            | 4 -> regs.Write(a, uint32 v)
            | 8 -> regs.Write(a, uint32 v); regs.Write(a + 1, uint32 (v >>> 32))
            | _ ->
                if len < 4 then
                    // sub-dword: read-modify-write of the backing value
                    let sh = int (off &&& 3UL) * 8
                    let mask = ((1UL <<< (len * 8)) - 1UL) <<< sh
                    let old = uint64 regs.[a]
                    regs.Write(a, uint32 ((old &&& ~~~mask) ||| ((v <<< sh) &&& mask)))

    let mutable ioIndex = 0u
    let mutable ioIndexHi = 0u
    let ioRegAddr () =
        let dw = ((uint64 ioIndexHi <<< 31) ||| uint64 (ioIndex &&& 0x7FFFFFFFu)) >>> 2
        if dw < uint64 regs.Size then int dw else -1

    let reset () =
        regs.Reset()
        pci.Reset()
        smn.Clear()
        System.Array.Clear doorbellHi
        doorbellReported.Clear()
        ioIndex <- 0u
        ioIndexHi <- 0u
        for b in blocks do b.Reset()
        regs.Trace <- opts.TraceRegs

    do reset ()

    member _.Chip = chip
    member _.Ctx = ctx
    member _.Regs = regs
    member _.Pci = pci
    member _.Bars = bars
    member _.VramBase = vramBase
    member _.VramSize = vramSize
    member _.Reset() = reset ()

    member _.BarRead(bar: int, off: uint64, buf: byte[], len: int) =
        match bar with
        | 5 -> mmioRead off buf len
        | 4 ->
            if len > 0 && len <= 4 && len <= buf.Length then
                let v =
                    match off with
                    | 0UL -> ioIndex
                    | 4UL -> regs.Read(ioRegAddr ())
                    | 0x18UL -> ioIndexHi
                    | _ -> 0u
                writeLe buf len (uint64 v)
            elif len > 0 then
                System.Array.Clear(buf, 0, min len buf.Length)
        | 2 ->
            if len > 0 then System.Array.Clear(buf, 0, min len buf.Length)
        | _ -> if len > 0 then System.Array.Clear(buf, 0, min len buf.Length)

    member _.BarWrite(bar: int, off: uint64, buf: byte[], len: int) =
        match bar with
        | 5 -> mmioWrite off buf len
        | 4 ->
            if len > 0 && len <= 4 && len <= buf.Length then
                let v = uint32 (readLe buf len)
                match off with
                | 0UL -> ioIndex <- v
                | 4UL -> regs.Write(ioRegAddr (), v)
                | 0x18UL -> ioIndexHi <- v
                | _ -> ()
        | 2 ->
            // 64-bit doorbells (WDOORBELL64) arrive as one 8-byte write; a
            // split pair delivers on the low half with the last high half.
            let barSize = uint64 chip.DoorbellBarSize
            if not nbio.DoorbellApertureEnabled then
                let v = readLe buf len
                lint.Report("doorbell_aperture_off", "", $"""doorbell write 0x{off:x} <- 0x{v:x} with RCC_DOORBELL_APER_EN clear""")
            elif len <= 0 || len > 8 || len > buf.Length || uint64 len > barSize || off > barSize - uint64 len then
                lint.Report("doorbell_oob", $"{off:x}", $"""doorbell write 0x{off:x} ({len} B) outside BAR2 size 0x{barSize:x}""")
            else
                let v = readLe buf len
                let dw = int (off >>> 2)
                if dw >= doorbellHi.Length then
                    lint.Report("doorbell_oob", $"{off:x}", $"""doorbell write 0x{off:x} ({len} B) outside BAR2 size 0x{barSize:x}""")
                elif len = 8 then
                    doorbellHi.[dw] <- uint32 (v >>> 32)
                    doorbell dw v
                elif dw &&& 1 = 1 then doorbellHi.[dw - 1] <- uint32 v
                else doorbell dw ((uint64 doorbellHi.[dw] <<< 32) ||| v)
        | _ -> ()

    member _.ConfigRead(off: int, len: int) = pci.Read(off, len)
    member _.ConfigWrite(off: int, len: int, v: uint32) = pci.Write(off, len, v)

    member _.Gmc = gmc
    member _.Ih = ih
    member _.Psp = psp
    member _.Smu = smu
    member _.Sdma = sdma
    member _.Gfx = gfx
    member _.Vcn = vcn
    member _.Lint = lint
    member _.Passed = psp.Failures = 0 && smu.Unknown = 0 && lint.Count = 0
    member _.Summary() =
        $"""{chip.FwName} {chip.VendorId:x4}:{chip.DeviceId:x4} vram {vramSize >>> 20} MiB @ 0x{vramBase:x}; HWLINT {lint.Count} (+{lint.Infos} info); PSP {psp.Commands} cmds {psp.Failures} failed; SMU {smu.Messages} msgs {smu.Unknown} unknown; IH {ih.Posted} posted {ih.Dropped} dropped; CP {gfx.Packets} packets {gfx.Eops} EOPs; SDMA {sdma.Executed} packets {sdma.Traps} traps"""
