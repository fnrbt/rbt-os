namespace FakeGpu

open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open FakeGpu.Regs

/// The Intel i915 fake-GPU device model (Python VfioUserFakeGpu, i915 paths).
type IntelGpuModel(opts: ModelOptions, log: string -> unit) =
    let g = Gpu(opts, log)
    // DG2-only registers (Dg2.fs) through the dGPU MMIO handler hook.
    do if g.Desc.IsDgfx then
        g.MmioHandlers.Add(Dg2.handler g)
        Dg2.lmem g |> ignore
    /// DG2: the host owns the LMEM backing and implements the REBAR resize.
    let mutable lmemHost = false

    let raisePending () =
        // Called after releasing g.Sync.
        let n =
            lock g.Sync (fun () ->
                let n = g.PendingIrqs
                g.PendingIrqs <- 0
                n)
        match g.Irq with
        | Some irq -> for _ in 1..n do irq.Raise 0
        | None -> ()

    let mutable onTimer : unit -> unit = ignore
    let mutable lastDisplayOn : string option = None

    /// Arm the clock callback for the next observable display event.
    let reschedule () =
        if not g.Stopped then
            match Engine.nextDeadline g with
            | Some t when g.Timer.IsNone || t < g.TimerDue ->
                g.Timer |> Option.iter (fun d -> d.Dispose())
                g.TimerDue <- t
                g.Timer <- Some(g.DeviceClock.Schedule(t, fun () -> onTimer ()))
            | _ -> ()

    let locked (f: unit -> 'a) : 'a =
        let r =
            lock g.Sync (fun () ->
                if not g.Stopped then Engine.advance g g.NowNs
                let r = f ()
                reschedule ()
                r)
        if g.PendingIrqs > 0 then raisePending ()
        r

    do onTimer <- fun () ->
        locked (fun () ->
            g.Timer <- None
            g.TimerDue <- Int64.MaxValue)

    // ---------------- init (Python _init_config / _init_bar) ----------------
    let initConfig () =
        let c = g.Config
        let put16 (o: int) (v: int) = c.[o] <- byte v; c.[o + 1] <- byte (v >>> 8)
        put16 0x00 (int opts.Vendor)
        put16 0x02 (int opts.Device)
        put16 0x04 0x0006
        put16 0x06 (if opts.PciMsiCap then PCI_STATUS_CAP_LIST else 0)
        c.[0x08] <- g.Desc.PciRevision
        c.[0x09] <- 0uy
        c.[0x0A] <- 0uy
        c.[0x0B] <- 0x03uy
        c.[0x0E] <- 0uy
        put16 0x2C (int opts.Vendor)
        put16 0x2E (int opts.Device)
        if opts.I915AckForcewake then put16 I915_GGC_CONFIG I915_GGC_GGMS_8M
        if opts.StolenMb > 0 then
            let ggc = int c.[I915_GGC_CONFIG] ||| (gmsOfMb opts.StolenMb <<< 8)
            put16 I915_GGC_CONFIG ggc
            let b = opts.StolenBase
            let lo = uint32 b &&& 0xFFF00000u ||| 1u      // bit 0: lock (BIOS sets it)
            for i in 0..3 do
                if g.Desc.GraphicsVer >= 1100 then
                    c.[I915_GEN11_BSM_DW0 + i] <- byte (lo >>> (8 * i))
                    c.[I915_GEN11_BSM_DW0 + 4 + i] <- byte (uint32 (b >>> 32) >>> (8 * i))
                c.[I915_BDSM + i] <- byte (lo >>> (8 * i))
        if ModelOptions.hasOpRegion opts then
            // ASLS: physical address of the ACPI IGD OpRegion.
            let a = uint32 (ModelOptions.opRegionAddr opts)
            for i in 0..3 do c.[0xFC + i] <- byte (a >>> (8 * i))
        // PCI Power Management capability, as on the real iGPU (lspci: "[d0]
        // Power Management version 2, DSI+, NoSoftReset+"): the frontend
        // links its MSI capability in front of it (fakegpu_pci_caps).
        c.[PowerMgmt.PM_CAP] <- 0x01uy
        c.[PowerMgmt.PM_CAP + 1] <- 0uy
        put16 (PowerMgmt.PM_CAP + 2) 0x0022
        put16 (PowerMgmt.PM_CAP + 4) 0x0008
        if opts.PciMsiCap then
            c.[0x34] <- byte PCI_MSI_CAP_OFFSET
            c.[PCI_MSI_CAP_OFFSET] <- byte PCI_CAP_ID_MSI
            c.[PCI_MSI_CAP_OFFSET + 1] <- 0uy
            put16 (PCI_MSI_CAP_OFFSET + 2) PCI_MSI_FLAGS_64BIT
        if g.Desc.IsDgfx then
            put16 0x06 PCI_STATUS_CAP_LIST
            c.[0x08] <- (Dg2.sku opts).Revision
            Dg2.initConfig c (lmemHost && opts.Rebar)

    let initBar () =
        let b = g.Bar0
        b.PutU32(REG_MAGIC, MAGIC)
        b.PutU32(REG_VERSION, VERSION)
        b.PutU64(REG_FB_BASE, uint64 FB_OFFSET)
        b.PutU64(REG_FB_SIZE, uint64 g.FbSize)
        b.PutU32(REG_WIDTH, uint32 opts.Width)
        b.PutU32(REG_HEIGHT, uint32 opts.Height)
        b.PutU32(REG_STRIDE, uint32 g.Stride)
        b.PutU32(REG_FORMAT, 1u)
        b.PutU32(REG_CONTROL, 1u)
        if opts.I915AckForcewake then
            for (off, v) in I915_PROBE_DEFAULTS do
                if int64 off + 4L <= b.Length then b.PutU32(off, v)
            if int64 I915_GGC_MMIO + 4L <= b.Length then b.PutU32(I915_GGC_MMIO, I915_GGC_MMIO_VALUE)
            // SKL_FUSE_STATUS: xelpd also reports PG6..PG9 (PW_A..PW_D).
            if g.Desc.PowerWells = Platform.XelpdWells || g.Desc.PowerWells = Platform.XelpdpWells then b.PutU32(0x42000, I915_ADLP_FUSE_STATUS)
            if g.Desc.GraphicsVer = 900 then
                // gen9_sseu_info_init: one slice, SS3 disabled, 3 x 8 EUs.
                b.PutU32(0x9120, (1u <<< 25) ||| (8u <<< 20))
                b.PutU32(0x9138, 0u)
                b.PutU32(0xA26C, 3u <<< 1) // CTC_MODE: undivided 24 MHz crystal
                for bank = 0 to 3 do b.PutU32(I915_GEN8_GT_IMR + 16 * bank, 0xFFFFFFFFu)
                Execlists.reset g 1u
            // gen12_sseu_info_init: one slice, one bit per enabled DSS,
            // GEN11_EU_DISABLE = 0 (all eight EU pairs enabled per DSS).
            // icl_wa_init_mcr steers to the first set bit in this mask.
            if g.Desc.GraphicsVer = 1200 && b.Length >= 0x9140L then
                b.PutU32(0x913C, g.Desc.XeLpDssMask)
            // icl_readout_refclk: every entry in mtl_cdclk_table uses 38.4 MHz.
            if g.Desc.DisplayVer = 14 then
                b.PutU32(SKL_DSSM, 2u <<< 29)
                b.PutU32(Pica.IMR, 0xFFFFFFFFu)
                Cx0.reset g
            if g.Desc.HasMediaGt then
                // Intel CI bat-mtlp-8 (7d55): Xe-LPG uses enable polarity for
                // EU pairs and media engines. GT1 exposes the high DSS octet.
                b.PutU32(GU_CNTL_PROTECTED, 1u <<< 9) // DEPRESENT
                for gt, dss in [ 0, 0xFFu; MTL_MEDIA_GSI, 0xFF00u ] do
                    b.PutU32(gt + 0x9134, 0xFFu) // XEHP_EU_ENABLE
                    b.PutU32(gt + 0x913C, dss)   // geometry
                    b.PutU32(gt + 0x9144, dss)   // compute
                b.PutU32(MTL_MEDIA_GSI + 0x9140, 0x10005u) // VCS0/2, VECS0
                b.PutU32(MTL_MEDIA_GSI + 0x911C, 3u <<< 24) // SFC per VDBOX pair
            for off, v in g.Desc.GmdIds do b.PutU32(off, v)
            for gt, baseK, sizeK in g.Desc.GucWopcm do
                // intel_uc.c: the GT with HuC uses HUC_LOADING_AGENT_GUC.
                let agent = if gt = MTL_MEDIA_GSI then 2u else 0u
                b.PutU32(gt + Guc.DMA_GUC_WOPCM_OFFSET, (baseK * 1024u) ||| agent ||| 1u)
                b.PutU32(gt + Guc.GUC_WOPCM_SIZE, (sizeK * 1024u) ||| 1u)
            if g.Desc.Laptop then
                // BIOS default: 80% duty, output off until panel power-up.
                // SPT counts in steps of 16 clocks at 24 MHz (SOUTH_CHICKEN1
                // alternate granularity clear); CNP+ counts 19.2 MHz clocks.
                let spt = g.Desc.DisplayVer = 9
                let period = (if spt then 24000000u / 16u else 19200000u) / uint32 Vbt.PwmHz
                let duty = period * 80u / 100u
                if spt then b.PutU32(Panel.BLC_FREQ 0, (period <<< 16) ||| duty)
                else
                    b.PutU32(Panel.BLC_FREQ Vbt.BlcController, period)
                    b.PutU32(Panel.BLC_DUTY Vbt.BlcController, duty)
            if int64 I915_DSMBASE_MMIO + 8L <= b.Length then b.PutU64(I915_DSMBASE_MMIO, 0UL)
            // External DP sink on DDI TC3: hot-plug live status in SDEISR
            // (lpt_digital_port_connected: SDEISR & pch_hpd[HPD_PORT_TC3],
            // SDE_TC_HOTPLUG_ICP(TC3) = bit 26).
            if g.Ext.IsSome && g.ExtHotplugBit <> 0u then b.PutU32(I915_SDEISR, g.ExtHotplugBit)
            // Type-C DP-alt / TBT live status (GEN11_DE_HPD_ISR).
            if g.Ext.IsSome && g.ExtDeHpdBit <> 0u then b.PutU32(0x44470, g.ExtDeHpdBit)
            if opts.StolenMb > 0 then
                let top = opts.StolenBase + uint64 opts.StolenMb * 0x100000UL
                if g.Desc.GraphicsVer >= 1100 && int64 I915_DSMBASE_MMIO + 8L <= b.Length then
                    b.PutU64(I915_DSMBASE_MMIO, opts.StolenBase ||| 1UL)
                // Top 1 MiB of DSM reserved (WOPCM), as firmware programs it.
                if int64 I915_STOLEN_RESERVED + 8L <= b.Length then
                    b.PutU64(I915_STOLEN_RESERVED, (top - 0x100000UL) ||| 1UL)
                if int64 I915_GGC_MMIO + 4L <= b.Length then
                    b.PutU32(I915_GGC_MMIO, I915_GGC_MMIO_VALUE ||| (uint32 (gmsOfMb opts.StolenMb) <<< 8))
            if g.Desc.IsDgfx then Dg2.initRegs g

    let resetBars () =
        g.ForcewakeAck.Clear()
        g.Dkl.Clear()
        g.ResetCtl.Clear()
        g.AuxEdidOffset <- 0
        g.AuxEdidSegment <- 0
        g.Ggtt.Clear()
        g.Planes.Clear()
        g.GgttLogCount <- 0
        g.PlaneLogCount <- 0
        g.DsbLogCount <- 0
        g.FbWriteWeakLogCount <- 0
        g.DsbExecStack.Clear()
        g.ScanoutLogged <- false
        g.ActivePipes.Clear()
        g.VblankLogged <- false
        for p in 0..3 do Timing.disable g p
        for p in 0..3 do
            for id in 0 .. I915_DSB_ID_COUNT - 1 do
                let e = g.Dsbs.[p, id]
                e.Running <- false
                e.Wait <- NoWait
        g.Edp.Reset()
        Panel.reset g
        Gt.reset g
        g.Pm.Reset()
        g.Ext |> Option.iter (fun k -> k.Reset())
        g.IrqLine <- false
        for b in g.Bars do b |> Option.iter (fun m -> m.Clear())
        // A device reset (FLR) wipes local memory, as on real DG2.
        if g.Desc.IsDgfx then Dg2.wipeLmem g
        initBar ()
        PowerMgmt.captureReset g
        opts.SeedState |> Option.iter (DeviceState.load g)
        if opts.ExtUnplugged then g.Ext |> Option.iter (fun k -> k.Connected <- false)   // the flag beats the seed
        Hpd.syncLive g

    do
        if g.Bars.[0].IsNone then failwith "BAR0 size must be non-zero"
        if int64 (FB_OFFSET + g.FbSize) > g.Bar0.Length then failwith "framebuffer does not fit in BAR0"
        g.WriteReg <- Mmio.regWrite g
        g.Edp.DpcdHook <- Psr.dpcd g g.Edp
        (Guc.state g).OnSlpc <- Freq.onSlpc g
        if opts.FrameDumpDir.IsSome then
            // Snapshot a quarter frame after the latch (mid-scanout): copying
            // the surface takes ms, and doing it in the first MMIO after
            // vblank lands inside i915's vblank-evasion critical section.
            g.OnFlipLatched <- fun p pl ->
                let due = g.CurNs + max 1L (int64 (g.Pipes.[p].FrameNs / 4.0))
                g.Deferred.Add((due, fun () -> FrameDump.dump g p pl false))
        g.ReadReg <- Mmio.regRead g
        g.OnVblank <- fun p -> Hdmi.onVblank g p; Dsc.onVblank g p; Mst.onVblank g p; Crc.onVblank g p
        g.OnSinkUnplug <- fun k -> Hdcp.resetSink k; Mst.reset k
        g.VblankWanted <- Crc.wanted g
        initConfig ()
        // Sink / cable knobs and the initial cable state (Link.fs, Hpd.fs).
        opts.EdpKnobs |> Option.iter (Link.applyKnobs g.Edp)
        g.Ext |> Option.iter (fun k ->
            opts.SinkKnobs |> Option.iter (Link.applyKnobs k)
            if opts.ExtUnplugged then k.Connected <- false)
        initBar ()
        PowerMgmt.captureReset g
        opts.SeedState |> Option.iter (DeviceState.load g)
        if opts.ExtUnplugged then g.Ext |> Option.iter (fun k -> k.Connected <- false)   // the flag beats the seed
        Hpd.syncLive g
        opts.CtlFile |> Option.iter (Control.startFilePoll g)
        // --dump-state: remember the last display-on state in case the guest
        // switches the display off (e.g. at shutdown) before the model stops.
        if opts.DumpState.IsSome then
            g.BeforeLastPipeOff <- fun () -> lastDisplayOn <- Some(DeviceState.write g "last-pipe-off")

    /// ADL-S: BAR0 GTTMMADR 64-bit non-prefetchable, BAR2 GMADR 64-bit
    /// prefetchable (each takes the next BAR slot as its upper half).
    let bar64 (i: int) =
        not opts.Bar32 && opts.Vendor = 0x8086us
        && ((i = 0 && opts.Bar1Size = 0UL) || (i = 2 && opts.Bar3Size = 0UL))

    // ADL uses GMADR; MTL exposes stolen memory directly through LMEMBAR.
    let aperture = opts.Vendor = 0x8086us && not opts.NoAperture && not g.Desc.IsDgfx && not g.Desc.HasMediaGt

    // ---------------- BAR access (Python _read_bar_region / _write_bar_region) ----------------
    let regSpace (region: int) (off: int64) = region = 0 && off < int64 I915_GGTT_BASE

    let barRead (region: int) (off: uint64) (buf: byte[]) (bufOff: int) (len: int) =
        if g.Pm.D3 && PowerMgmt.d3Access g region off false then
            for i in 0 .. len - 1 do buf.[bufOff + i] <- 0xFFuy
        else
        match (if region >= 0 && region < 6 then g.Bars.[region] else None) with
        | Some m when off + uint64 len <= uint64 m.Length ->
            m.Read(int64 off, buf, bufOff, len)
            let o = int64 off
            if regSpace region o then
                // Live register values for every dword the access covers.
                let mutable d = o &&& ~~~3L
                while d < o + int64 len do
                    let v = Mmio.regRead g (int d)
                    for i in 0..3 do
                        let a = d + int64 i
                        if a >= o && a < o + int64 len then buf.[bufOff + int (a - o)] <- byte (v >>> (8 * i))
                    d <- d + 4L
        | _ ->
            // Python raises EINVAL (error reply); we have no error channel.
            Array.Clear(buf, bufOff, len)

    let barWrite (region: int) (off64: uint64) (data: byte[]) =
        if g.Pm.D3 && PowerMgmt.d3Access g region off64 true then () else
        match (if region >= 0 && region < 6 then g.Bars.[region] else None) with
        | Some bar when off64 + uint64 data.Length <= uint64 bar.Length ->
            let off = int64 off64
            let endp = off + int64 data.Length
            if regSpace region off && endp <= int64 I915_GGTT_BASE then
                // Merge partial writes into whole dwords, then apply register semantics.
                let mutable d = off &&& ~~~3L
                while d < endp do
                    let mutable v = g.U32(int d)
                    for i in 0..3 do
                        let a = d + int64 i
                        if a >= off && a < endp then
                            v <- (v &&& ~~~(0xFFu <<< (8 * i))) ||| (uint32 data.[int (a - off)] <<< (8 * i))
                    Mmio.regWrite g (int d) v
                    d <- d + 4L
            else
                bar.Write(off, data, 0, data.Length)
            if region = 0 then
                if opts.I915ScanoutSniff then Ggtt.ggttWrite g off data.Length
                if off <= int64 REG_FLUSH_CMD && int64 REG_FLUSH_CMD < endp then
                    g.FlushCount <- g.FlushCount + 1
                    g.SawFlush <- true
                    let x = g.U32 REG_FLUSH_X
                    let y = g.U32 REG_FLUSH_Y
                    let w = g.U32 REG_FLUSH_W
                    let h = g.U32 REG_FLUSH_H
                    let fb = g.Bar0.ReadBytes(int64 FB_OFFSET, g.FbSize)
                    let checksum, nonzero = Bytes.sampleChecksum fb 0 g.FbSize
                    g.LastChecksum <- checksum
                    g.LastNonzero <- nonzero
                    if nonzero > 0 then g.SawPixels <- true
                    g.Log($"[vfio-fakegpu] flush#{g.FlushCount} rect={x},{y} {w}x{h} checksum=0x{checksum:x8} samples={nonzero}")
                elif not opts.ProbeNoFb && int64 FB_OFFSET <= off && off < int64 (FB_OFFSET + g.FbSize) then
                    g.SawPixels <- true
        | _ -> ()

    // ---------------- config (Python _write_config) ----------------
    let configWrite (off: int) (len: int) (value: uint32) =
        let endp = off + len
        let locked (o: int) =
            opts.StolenMb > 0
            && ((o >= I915_GGC_CONFIG && o < I915_GGC_CONFIG + 2) || (o >= I915_BDSM && o < I915_BDSM + 4)
                || (o >= I915_GEN11_BSM_DW0 && o < I915_GEN11_BSM_DW0 + 8))
        if off >= 0 && endp <= g.Config.Length then
            let pmcsr = PowerMgmt.PM_CAP + 4
            for i in 0 .. len - 1 do
                let o = off + i
                if o = pmcsr then PowerMgmt.pmcsrWrite g g.Config (byte (value >>> (8 * i)))
                elif o > pmcsr && o < pmcsr + 4 then ()          // PME_Status RW1C (no PME), reserved
                elif o >= PowerMgmt.PM_CAP && o < pmcsr then ()  // read-only header / PMC
                elif not (locked o) then g.Config.[o] <- byte (value >>> (8 * i))
            for barIndex in 0..5 do
                let barOff = 0x10 + barIndex * 4
                if off <= barOff && barOff + 4 <= endp then
                    // the upper half of a 64-bit BAR has no flag bits
                    let raw = BitConverter.ToUInt32(g.Config, barOff)
                    g.ConfigBars.[barIndex] <- (if barIndex % 2 = 1 && bar64 (barIndex - 1) then raw else raw &&& ~~~0xFu)
            g.ConfigBar0 <- g.ConfigBars.[0]
            if (if bar64 0 then off < 0x18 && 0x10 < endp else off <= 0x10 && 0x14 <= endp) then
                let hi = if bar64 0 then uint64 g.ConfigBars.[1] <<< 32 else 0UL
                g.Bar0.PutU64(REG_FB_BASE, (hi ||| uint64 g.ConfigBar0) + uint64 FB_OFFSET)

    let rawConfigRead (off: int) (len: int) =
        let mutable v = 0u
        for i in 0 .. len - 1 do
            if off + i >= 0 && off + i < g.Config.Length then
                v <- v ||| (uint32 g.Config.[off + i] <<< (8 * i))
        v

    // ---------------- access trace (Python _trace_access) ----------------
    let flushTraceRepeat () =
        if not (isNull g.TraceLast) && g.TraceRepeat > 0 then
            g.Log($"[vfio-fakegpu] previous access repeated {g.TraceRepeat} more times")
            g.TraceRepeat <- 0

    let traceAccess (op: string) (region: int) (off: uint64) (buf: byte[]) (bufOff: int) (len: int) =
        if opts.TraceAccess && not (region = 0 && off >= uint64 FB_OFFSET && not opts.TraceBarAll) then
            let regionName =
                match region with
                | r when r >= 0 && r <= 5 -> "bar" + string r
                | 7 -> "cfg"
                | r -> "region" + string r
            let n = min len 16
            let sb = StringBuilder()
            for i in 0 .. n - 1 do
                if i > 0 then sb.Append(' ') |> ignore
                sb.Append(buf.[bufOff + i].ToString("x2")) |> ignore
            if len > n then sb.Append(" ...") |> ignore
            let line = $"[vfio-fakegpu] {op} {regionName}+0x{off:x} len={len} {sb}"
            if line = g.TraceLast then g.TraceRepeat <- g.TraceRepeat + 1
            else
                flushTraceRepeat ()
                if g.TraceCount < opts.TraceLimit then
                    g.TraceLast <- line
                    g.TraceRepeat <- 0
                    g.TraceCount <- g.TraceCount + 1
                    g.Log line

    // ---------------- finish (Python _finish) ----------------
    let passed () = g.SawPixels && (g.SawFlush || not opts.RequireFlush)

    let writePpm (path: string) =
        use out = new FileStream(path, FileMode.Create, FileAccess.Write)
        let hdr = Encoding.ASCII.GetBytes($"P6\n{opts.Width} {opts.Height}\n255\n")
        out.Write(hdr, 0, hdr.Length)
        let row = Array.zeroCreate<byte> (opts.Width * 3)
        for y in 0 .. opts.Height - 1 do
            let src = g.Bar0.ReadBytes(int64 (FB_OFFSET + y * g.Stride), opts.Width * 4)
            for x in 0 .. opts.Width - 1 do
                let v = BitConverter.ToUInt32(src, x * 4)
                row.[x * 3] <- byte (v >>> 16)
                row.[x * 3 + 1] <- byte (v >>> 8)
                row.[x * 3 + 2] <- byte v
            out.Write(row, 0, row.Length)

    let pyBool b = if b then "True" else "False"

    let finish () =
      let first = lock g.Sync (fun () -> let f = not g.Stopped in g.Stopped <- true; f)
      if first then
          lock g.Sync (fun () ->
              g.Timer |> Option.iter (fun d -> d.Dispose())
              g.Timer <- None)
          locked (fun () ->
              flushTraceRepeat ()
              if opts.I915ScanoutSniff then Scanout.trySample g "finish" |> ignore
              match opts.Proof with
              | Some path ->
                  let sb = StringBuilder()
                  sb.Append((if g.SawFlush then "saw_flush=1\n" else "saw_flush=0\n"))
                    .Append((if g.SawPixels then "saw_pixels=1\n" else "saw_pixels=0\n"))
                    .Append($"checksum=0x{g.LastChecksum:x8}\n")
                    .Append($"nonzero_samples={g.LastNonzero}\n")
                    .Append($"flush_count={g.FlushCount}\n")
                    .Append($"bar0=0x{g.ConfigBar0:x8}\n") |> ignore
                  File.WriteAllText(path, sb.ToString())
              | None -> ()
              match opts.Ppm with
              | Some path when g.SawPixels -> writePpm path
              | _ -> ()
              FrameDump.dumpAll g
              match opts.DumpState with
              | Some path ->
                  let text =
                      if g.ActivePipes.Count = 0 && lastDisplayOn.IsSome then lastDisplayOn.Value
                      else DeviceState.write g "stop"
                  File.WriteAllText(path, text)
                  g.Log("[vfio-fakegpu] i915 dump-state " + path)
              | None -> ()
              let status = if passed () then "PASS" else "FAIL"
              g.Emit("finish", [ "passed", box (passed ()); "checksum", box ($"0x{g.LastChecksum:x8}"); "samples", box g.LastNonzero ])
              g.Log($"[vfio-fakegpu] {status} saw_flush={pyBool g.SawFlush} saw_pixels={pyBool g.SawPixels} checksum=0x{g.LastChecksum:x8} samples={g.LastNonzero}"))

    /// Internal state, for tests.
    member _.State = g
    /// Runtime control command (Control.fs); returns the acknowledgement.
    member _.Control(cmd: string) = locked (fun () -> Control.exec g cmd)
    /// Display-audio state of transcoder `t` for the HDA codec (fakegpu_audio_pin).
    member _.AudioPin(t: int) = locked (fun () -> Audio.pin g t)
    /// Deepest package C-state the GPU currently lets the SoC enter (0 = none,
    /// 8 = PC8 with the display in DC5, 10 = PC10 in DC6 / DC9 or D3hot).
    member _.PkgCstateLimit() =
        locked (fun () ->
            PowerMgmt.update g
            if g.Pm.D3 then 10
            else match g.Pm.Dc with 5 -> 8 | 6 | 9 -> 10 | _ -> 0)
    /// DG2: the host's LMEM backing (ABI draft 9 fakegpu_lmem_attach).  The
    /// host then serves the LMEM BAR and the REBAR capability registers.
    member _.AttachLmem(lm: Dg2.ILmem) =
        lock g.Sync (fun () ->
            Dg2.setLmem g lm
            lmemHost <- true
            Dg2.initConfig g.Config opts.Rebar)
    /// The model clock when it is a ManualClock (DisableTimers / tests / replay).
    member _.ManualClock = match g.DeviceClock with :? ManualClock as c -> Some c | _ -> None
    /// Advance a manual clock to `t` (ns), running due timers.
    member this.AdvanceTo(t: int64) =
        match this.ManualClock with
        | Some c -> c.AdvanceTo t; locked ignore
        | None -> ()
    /// Advance a manual clock to the next vblank of any enabled pipe.
    member this.RunToNextVblank() =
        let t =
            lock g.Sync (fun () ->
                g.Pipes |> Array.filter (fun p -> p.Enabled) |> Array.map (fun p -> p.NextVblankNs)
                |> fun a -> if a.Length = 0 then None else Some(Array.min a))
        match t with
        | Some t -> this.AdvanceTo t
        | None -> ()

    interface IPciDeviceModelExt with
        member _.VendorId = opts.Vendor
        member _.DeviceId = opts.Device
        member _.ClassCode = 0x030000u
        member _.Bars =
            [ for i in 0..5 do
                let s = ModelOptions.barSize opts i
                if s > 0UL then yield { Index = i; Size = s; Is64 = bar64 i; Prefetchable = (i = 2 && bar64 i) } ]
        member _.ConfigRead(off, len) =
            // Frontend owns the standard header (<0x40) and the MSI capability.
            if off < 0x40 then None
            elif opts.PciMsiCap && not g.Desc.IsDgfx && off >= PCI_MSI_CAP_OFFSET && off < PCI_MSI_CAP_OFFSET + 0x18 then None
            elif off + len > g.Config.Length then None
            else
                Some(locked (fun () ->
                    // Firmware-owned memory the model fills on first use: the
                    // OpRegion behind ASLS (written by DMA, which needs bus
                    // mastering; i915 sets it before intel_opregion_setup).
                    if off <= 0xFC && 0xFC < off + len && ModelOptions.hasOpRegion opts && not g.OpRegionWritten then
                        let data = Vbt.opRegion g.Desc g.Edp.Spec (g.Ext |> Option.map (fun k -> k.Spec)) { Tc = g.BootExtTc; Mode = g.BootTcMode }
                                   |> (if g.Opts.PsrSink <> "none" then PsrVbt.apply Vbt.PanelType else id)
                        match g.Dma with
                        | Some d when d.Write(ModelOptions.opRegionAddr opts, data, 0, data.Length) ->
                            g.OpRegionWritten <- true
                            g.Log("[vfio-fakegpu] i915 opregion at 0x" + (ModelOptions.opRegionAddr opts).ToString("x")
                                  + " (VBT " + string (BitConverter.ToUInt16(data, 0x400 + 24)) + " bytes, BDB "
                                  + string Vbt.BdbVersion + ")")
                        | _ -> ()
                    rawConfigRead off len))
        member _.ConfigWrite(off, len, value) = locked (fun () -> configWrite off len value)
        member _.BarRead(bar, off, buf, bufOff, len) =
            if bar = 2 && g.Desc.IsDgfx then
                // LMEM BAR served by the model (no host-owned backing).
                lock g.Sync (fun () ->
                    let m = Dg2.lmem g
                    if off + uint64 len <= m.Size then m.Read(off, buf, bufOff, len)
                    else Array.fill buf bufOff len 0xFFuy)
            elif bar = 2 && g.Desc.HasMediaGt then
                lock g.Sync (fun () ->
                    if off + uint64 len > opts.Bar2Size || not (Mem.read g (Mem.LocalTag ||| off) buf bufOff len) then
                        Array.fill buf bufOff len 0xFFuy)
            elif bar = 2 && aperture && off + uint64 len <= opts.Bar2Size then
                // GMADR: no register side effects, so no time advance needed.
                lock g.Sync (fun () -> Aperture.access g false off buf bufOff len)
            else locked (fun () -> barRead bar off buf bufOff len)
        member _.BarWrite(bar, off, buf, bufOff, len) =
          if bar = 2 && g.Desc.IsDgfx then
            lock g.Sync (fun () ->
                let m = Dg2.lmem g
                if off + uint64 len <= m.Size then m.Write(off, buf, bufOff, len))
          elif bar = 2 && g.Desc.HasMediaGt then
            lock g.Sync (fun () ->
                if off + uint64 len <= opts.Bar2Size then Mem.write g (Mem.LocalTag ||| off) buf bufOff len |> ignore)
          elif bar = 2 && aperture && off + uint64 len <= opts.Bar2Size then
            lock g.Sync (fun () -> Aperture.access g true off buf bufOff len)
          else
            let data = Array.sub buf bufOff len
            locked (fun () -> barWrite bar off data)
        member _.Attach(dma, irq) =
            lock g.Sync (fun () ->
                g.Dma <- Some(if g.Desc.IsDgfx then Dg2.LmRouter(dma, g) :> IDmaMemory else dma)
                g.Irq <- Some irq)
        member _.DmaMapChanged(iova, size, added) =
            locked (fun () ->
                if added then g.DmaMaps.Add(struct (iova, size))
                else
                    // Python samples before dropping the mapping, so the
                    // frontend must call this while the region is still readable.
                    if opts.I915ScanoutSniff then Scanout.trySample g "dma-unmap" |> ignore
                    let idx = g.DmaMaps.FindIndex(fun (struct (a, s)) -> a = iova && s = size)
                    if idx >= 0 then g.DmaMaps.RemoveAt idx)
        member _.Start() = ()
        member _.Stop() = finish ()
        member _.Passed = lock g.Sync passed
        member _.Reset() = locked (fun () -> g.Emit("reset", []); resetBars ())
        member _.DumpState(path) =
            locked (fun () -> File.WriteAllText(path, DeviceState.write g "on-demand"))
        member _.SeedState(path) =
            let seed = DeviceState.parse (File.ReadAllText path)
            locked (fun () -> g.Emit("reset", []); resetBars (); DeviceState.apply g seed; Hpd.syncLive g)
        member _.SetEventSink(sink) = lock g.Sync (fun () -> g.EventSink <- Some sink)
        member _.SetClock(clock) =
            locked (fun () ->
                // Rebase all model times onto the new clock.
                let delta = clock.NowNs() - g.CurNs
                for ps in g.Pipes do ps.T0 <- ps.T0 + delta
                for p in 0..3 do
                    for id in 0 .. I915_DSB_ID_COUNT - 1 do
                        let e = g.Dsbs.[p, id]
                        e.Wait <-
                            match e.Wait with
                            | Until t -> Until(t + delta)
                            | PollRetry(r, m, v, l, w, t) -> PollRetry(r, m, v, l, w, t + delta)
                            | w -> w
                g.CurNs <- g.CurNs + delta
                g.Timer |> Option.iter (fun d -> d.Dispose())
                g.Timer <- None
                g.DeviceClock <- clock)
        member _.DumpSnapshot(dir) = locked (fun () -> Snapshot.dump g dir (passed ()))
        member _.TraceAccess(op, region, off, buf, bufOff, len) =
            locked (fun () -> traceAccess op region off buf bufOff len)
        member _.RawConfigRead(off, len) = locked (fun () -> rawConfigRead off len)
        member this.VblankTick() = this.RunToNextVblank()

module IntelModel =
    let private consoleLock = obj ()
    let consoleLog (line: string) =
        lock consoleLock (fun () ->
            Console.Out.WriteLine line
            Console.Out.Flush())

    let createWithLog (opts: ModelOptions) (log: string -> unit) : IPciDeviceModel =
        IntelGpuModel(opts, log) :> IPciDeviceModel

    let create (opts: ModelOptions) : IPciDeviceModel = createWithLog opts consoleLog
