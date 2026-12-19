namespace FakeGpu

open System
open System.Collections.Generic
open FakeGpu.Regs

/// A register-range handler for a dGPU-only unit (Mmio.fs consults the
/// registered handlers, in order, before the built-in units, and only when
/// the platform IsDgfx).  Read/Write are called under Sync.
[<NoEquality; NoComparison>]
type MmioHandler =
    { Name: string
      /// Register (BAR0 dword offset) belongs to this unit.
      Owns: int -> bool
      Read: int -> uint32
      /// reg, old value, written value.
      Write: int -> uint32 -> uint32 -> unit }

/// Per-pipe timing generator state.  Logical scanline 0 = first active
/// line; vblank begins at VblankStart.  Times are model-clock nanoseconds.
type PipeState() =
    member val Enabled = false with get, set
    member val T0 = 0L with get, set
    member val LineNs = 0.0 with get, set
    member val Vtotal = 1 with get, set
    member val VblankStart = 0 with get, set
    member val RefreshHz = 0.0 with get, set
    /// Vblanks processed since the pipe was enabled.
    member val VblanksDone = 0L with get, set
    member val FrameCount = 0u with get, set
    member val FlipCount = 0u with get, set
    /// Planes with a PLANE_SURF write armed, latched at the next vblank.
    member val PendingFlips = HashSet<int>()
    member this.FrameNs = this.LineNs * float this.Vtotal
    member this.NextVblankNs =
        // First instant at which the logical line counter reads VblankStart.
        this.T0 + int64 (System.Math.Ceiling(this.LineNs * (float this.VblankStart + float this.Vtotal * float this.VblanksDone)))

type DsbWait =
    | NoWait
    | StartVblank
    | Vblanks of int
    | Until of int64
    | DslIn of int * int
    | DslOut of int * int
    | PollRetry of reg: int * mask: uint32 * value: uint32 * left: int * waitNs: int64 * at: int64

type DsbEngine(pipe: int, id: int) =
    member _.Pipe = pipe
    member _.Id = id
    member val Running = false with get, set
    member val Pc = 0u with get, set
    member val Tail = 0u with get, set
    member val Wait = NoWait with get, set

/// A DP sink behind one AUX channel: DPCD (with writable shadow), link
/// training state and the I2C-over-AUX EDID cursor.
type DpSink(spec: Edid.SinkSpec, isEdp: bool) =
    /// The monitor on the port (replaceable at runtime: "plug KIND:MODE").
    member val Spec = spec with get, set
    member _.IsEdp = isEdp
    member val Dpcd : byte[] = Array.zeroCreate 0x1000
    /// Sink registers answered by another model (PSR / ALPM caps and status, Psr.fs).
    member val DpcdHook : int -> byte option = (fun _ -> None) with get, set
    member val Trained = false with get, set
    member val EdidSegment = 0 with get, set
    member val EdidOffset = 0 with get, set
    /// Cable plugged in (HPD live status; see Hpd.fs / Control.fs).
    member val Connected = true with get, set
    /// Invalidates pending pin transitions across a cable change or reset.
    member val HpdEpoch = 0 with get, set
    /// Sink side of the DP main link (Link.fs) and cable/sink knobs.
    member val Link = LinkState()
    member val Knobs = SinkKnobs()
    /// HDMI 2.0 SCDC registers (I2C 0x54 on DDC).
    member val Scdc : byte[] = Array.zeroCreate 256
    member this.Reset() =
        this.HpdEpoch <- this.HpdEpoch + 1
        Array.fill this.Dpcd 0 this.Dpcd.Length 0uy
        this.Trained <- false
        this.EdidSegment <- 0
        this.EdidOffset <- 0
        this.Link.Clear()
        this.Link.Lost <- false
        this.Link.StatusUpdated <- false
        this.Link.DevIrq <- 0uy
        this.Link.LinkIrq <- 0uy
        this.Link.LastPattern <- 0
        this.Link.LastLog <- ""
        Array.fill this.Scdc 0 this.Scdc.Length 0uy

/// All mutable model state (Python: attributes of VfioUserFakeGpu).  Every
/// access happens under `Sync`.
type Gpu(opts: ModelOptions, log: string -> unit) =
    let bars : SparseMem option[] =
        Array.init 6 (fun i ->
            let s = ModelOptions.barSize opts i
            if s > 0UL then Some(SparseMem(int64 s)) else None)

    /// Platform descriptor (Platform.fs): the capabilities model code tests.
    member val Desc = Platform.ofName opts.Platform
    /// Options; the external sink's port fields (ExtPort / TcMode / TcLanes)
    /// change at runtime when the cable moves to another Type-C port (ctl
    /// "plug port=tcN", Tc.fs).
    member val Opts = opts with get, set
    // External sink port: the platform's non-Type-C connector (Desc.Ext:
    // ADL-S DDI TC3, a combo PHY there; ADL-P DDI B) or a Type-C port
    // TC1..TC4 (Dekel PHY, see Tc.fs).
    /// Type-C port of the external sink (1..4), 0 if not on a TC port.
    member this.ExtTc =
        (if this.Desc.HasTypeC && this.Opts.ExtPort.StartsWith "tc" then int this.Opts.ExtPort.[2] - int '0' else 0)
    /// The port wiring the firmware (VBT) describes: where the external sink
    /// was at power-on.  A runtime cable move does not rewrite the VBT.
    member val BootExtTc =
        (if (Platform.ofName opts.Platform).HasTypeC && opts.ExtPort.StartsWith "tc" then int opts.ExtPort.[2] - int '0' else 0)
    member val BootTcMode = opts.TcMode
    /// enum port of the external sink: ADL-S TC3 = PORT_F (5); ADL-P B = 1,
    /// TCn = PORT_TC1 (PORT_D, 3) + n - 1.
    member this.ExtPortIdx =
        if this.ExtTc > 0 then Array.IndexOf(this.Desc.Ports, Platform.TypeC(this.ExtTc - 1)) else this.Desc.Ext.Port
    /// DP_AUX_CH_CTL of the external port (enum aux_ch follows the port:
    /// AUX USBC3 on ADL-S, AUX B / AUX USBCn on ADL-P).
    member this.ExtAuxCtl = 0x64010 + 0x100 * this.ExtPortIdx
    /// SDEISR live-status bit: SDE_TC_HOTPLUG_ICP(TC3) / SDE_DDI_HOTPLUG_ICP(B)
    /// / SDE_TC_HOTPLUG_ICP(TCn) for a legacy TC port; 0 for DP-alt and TBT
    /// (their live status is in the north GEN11_DE_HPD_ISR).
    member this.ExtHotplugBit =
        if this.ExtTc = 0 then this.Desc.Ext.SdeBit
        elif this.Opts.TcMode = "legacy" then 1u <<< (24 + this.ExtTc - 1)
        else 0u
    /// GEN11_DE_HPD_ISR live status: GEN11_TC_HOTPLUG (16 + tc) for DP-alt,
    /// GEN11_TBT_HOTPLUG (tc) for a Thunderbolt tunnel.
    member this.ExtDeHpdBit =
        if this.ExtTc = 0 then 0u
        elif this.Opts.TcMode = "dp-alt" then 1u <<< (16 + this.ExtTc - 1)
        elif this.Opts.TcMode = "tbt" then 1u <<< (this.ExtTc - 1)
        else 0u
    /// TRANS_DDI_FUNC_CTL port select (TGL: port + 1): TC3 = 6, B = 2, TC1 = 4.
    member this.ExtDdiSelect = uint32 (this.ExtPortIdx + 1)
    /// GMBUS pin: GMBUS_PIN_11_TC3_ICP / GMBUS_PIN_2_BXT / GMBUS_PIN_9_TC1_ICP + n - 1.
    member this.ExtGmbusPin = if this.ExtTc > 0 then uint32 (8 + this.ExtTc) else this.Desc.Ext.GmbusPin
    /// Dekel PHY register banks (tc 0..3, bank, offset) -> value: each PHY
    /// is a 4 KiB MMIO window selected by HIP_INDEX_REG (intel_dkl_phy.c).
    member val Dkl = SortedDictionary<int, uint32>()
    /// TGL: TC-cold blocked through pcode (TGL_PCODE_TCCOLD block request,
    /// i915's TC_cold_off power well), Tc.fs.
    member val TcColdBlocked = false with get, set
    /// Cx0 (C10/C20) PHY lane registers, key Cx0.key port lane addr (Cx0.fs).
    member val Cx0 = Dictionary<int, byte>()
    member val Sync = obj ()
    member _.Log(line: string) = log line
    member val ControlSequence = 0 with get, set
    member val OnSinkUnplug : DpSink -> unit = ignore with get, set
    member _.Bars = bars
    member _.Bar0 : SparseMem = bars.[0].Value
    member val Config : byte[] = Array.zeroCreate 4096

    member val Stride = opts.Width * 4
    member val FbSize = opts.Width * 4 * opts.Height

    // --- PASS bookkeeping ---
    member val SawFlush = false with get, set
    member val SawPixels = false with get, set
    member val LastChecksum = 0u with get, set
    member val LastNonzero = 0 with get, set
    member val FlushCount = 0 with get, set
    member val ConfigBar0 = 0u with get, set
    member val ConfigBars : uint32[] = Array.zeroCreate 6

    // --- access trace ---
    member val TraceCount = 0 with get, set
    member val TraceLast : string = null with get, set
    member val TraceRepeat = 0 with get, set

    // --- frontend handles ---
    member val Dma : IDmaMemory option = None with get, set
    member val Irq : IIrqSink option = None with get, set
    /// dGPU local memory (LMEM) backing, offsets from the start of LMEM
    /// (MemTarget.fs); None on an iGPU.
    member val LocalMem : IDmaMemory option = None with get, set
    /// dGPU register-range handlers (MmioHandler above; IsDgfx only).
    member val MmioHandlers = List<MmioHandler>()
    /// IRQs requested while holding Sync; raised after the lock is released.
    member val PendingIrqs = 0 with get, set
    member val DmaMaps = List<struct (uint64 * uint64)>()
    member val DmaLogCount = 0 with get, set
    member val EventSink : IEventSink option = None with get, set
    // --- hardware timing ---
    member val DeviceClock : IDeviceClock =
        (if opts.DisableTimers then ManualClock() :> IDeviceClock else WallClock() :> IDeviceClock) with get, set
    member this.NowNs = this.DeviceClock.NowNs()
    /// Model time the display engine has been advanced to.
    member val CurNs = 0L with get, set
    /// Outstanding clock callback and its due time.
    member val Timer : IDisposable option = None with get, set
    member val TimerDue = Int64.MaxValue with get, set
    /// The eDP panel (AUX A) and the optional external DP sink (AUX USBC3).
    member val Edp = DpSink(Edid.panel opts.EdidMode, true)
    member val Ext : DpSink option = (opts.ExtSink |> Option.map (fun s -> DpSink(Edid.external s, false)))
    member this.DpcdTrained with get () = this.Edp.Trained and set (v: bool) = this.Edp.Trained <- v
    /// HWLINT (rule@reg) keys already reported.
    member val LintSeen = HashSet<string>()
    /// BAR2 aperture accesses that hit an invalid GGTT PTE / failed DMA.
    member val ApertureUnmapped = 0L with get, set
    member val ApertureDmaFailed = 0L with get, set
    /// GMBUS read cycle bytes not yet fetched through GMBUS3.
    member val GmbusRead = Queue<byte>()
    member val FrameSeq = 0 with get, set
    /// Model-time deferred work (due ns, action), run by Engine.advance and
    /// covered by the clock deadline.  Used to keep slow work (frame-dump
    /// snapshots) out of the guest's vblank-evasion window.
    member val Deferred = ResizeArray<int64 * (unit -> unit)>()
    /// Panel power sequencer: generation (cancels stale steps) and the end
    /// of the running power-cycle delay, per PPS instance.
    member val PpsGen = Array.zeroCreate<int> 2
    /// The OpRegion has been written into guest memory.
    member val OpRegionWritten = false with get, set
    member val PpsCycleEnd = Array.zeroCreate<int64> 2
    /// Last logged backlight (ctl, freq, duty) per PWM controller.
    member val BlcLogged = Array.create 2 (0u, 0u, 0u)
    member val FrameDumps = 0 with get, set
    /// Called after a plane's surface update latched (frame dumps).
    member val OnFlipLatched : int -> int -> unit = (fun _ _ -> ()) with get, set
    /// Called before the last enabled pipe is switched off (state capture).
    member val BeforeLastPipeOff : unit -> unit = ignore with get, set
    member val Pipes : PipeState[] = Array.init 4 (fun _ -> PipeState())
    /// DMC / DC-state / PSR state (PowerMgmt.fs, Dmc.fs, Psr.fs).
    member val Pm = PmState()
    member val Dsbs : DsbEngine[,] = Array2D.init 4 3 (fun p i -> DsbEngine(p, i))
    /// Last computed level of the interrupt output (MSI fires on 0->1).
    member val IrqLine = false with get, set
    member val IrqCount = 0L with get, set
    /// Sink DPCD shadow for writable registers (link config, training, power).
    member this.Dpcd : byte[] = this.Edp.Dpcd
    /// Register write path (set by Mmio); used by DSB instruction execution.
    member val WriteReg : int -> uint32 -> unit = (fun _ _ -> ()) with get, set
    member val ReadReg : int -> uint32 = (fun _ -> 0u) with get, set

    /// Last successful sample (Python jsonl_sample_src).
    member val SampleSource : (string * obj) list option = None with get, set
    /// DMA-scan signature hits: (ram, kind).
    member val SigHits = List<struct (uint64 * string)>()

    // --- i915 state ---
    member val ForcewakeAck = Dictionary<int, uint32>()
    member val ResetCtl = Dictionary<int, uint32>()
    member this.AuxEdidOffset with get () = this.Edp.EdidOffset and set (v: int) = this.Edp.EdidOffset <- v
    member this.AuxEdidSegment with get () = this.Edp.EdidSegment and set (v: int) = this.Edp.EdidSegment <- v
    member val Ggtt = SortedDictionary<int64, uint64>()
    member val Planes = SortedDictionary<struct (int * int), Dictionary<string, uint32>>()
    member val GgttLogCount = 0 with get, set
    member val PlaneLogCount = 0 with get, set
    member val DsbLogCount = 0 with get, set
    member val FbWriteWeakLogCount = 0 with get, set
    member val DsbExecStack = HashSet<struct (int * int * uint32 * uint32)>()
    member val ScanoutLogged = false with get, set
    member val ActivePipes = SortedSet<int>()
    member val VblankLogged = false with get, set
    member val Stopped = false with get, set
    /// Called (under Sync) when the first pipe becomes active.
    member val OnFirstPipeActive : unit -> unit = ignore with get, set
    /// Called (under Sync) to schedule the 5 ms IMR-unmask follow-up IRQ.
    member val ScheduleFollowup : int -> unit = ignore with get, set
    /// Called at every vblank of a pipe (pipe CRC, Crc.fs).
    member val OnVblank : int -> unit = ignore with get, set
    /// Extra reasons a pipe's vblank must be simulated (CRC capture armed).
    member val VblankWanted : int -> bool = (fun _ -> false) with get, set

    member this.Emit(ev: string, fields: (string * obj) list) =
        match this.EventSink with
        | Some s -> s.Emit(ev, fields)
        | None -> ()
    member this.EmitSample(kind: string, reason: string, checksum: uint32, nonzero: int, where': (string * obj) list) =
        let f = [ "kind", box kind; "reason", box reason; "checksum", box ($"0x{checksum:x8}"); "samples", box nonzero ] @ where'
        this.SampleSource <- Some f
        this.Emit("sample", f)
    member this.U32(off: int) = this.Bar0.GetU32 off
    member this.Put(off: int, v: uint32) = this.Bar0.PutU32(off, v)
    member this.Bar0Len = this.Bar0.Length
    member this.TriggerIrq() = this.PendingIrqs <- this.PendingIrqs + 1

    /// Python _amdgpu_log_dma (despite the name, used for i915 DMA misses too).
    member this.LogDma(kind: string, address: uint64, count: int) =
        if opts.TraceAccess && this.DmaLogCount < 64 then
            this.Log($"[vfio-fakegpu] dma-{kind} addr=0x{address:x} count={count}")
            this.DmaLogCount <- this.DmaLogCount + 1

    /// Python _dma_read: None if unmapped.
    member this.DmaRead(address: uint64, count: int) : byte[] option =
        match this.Dma with
        | None ->
            this.LogDma("read-unmapped", address, count)
            None
        | Some d ->
            let buf = Array.zeroCreate count
            if d.Read(address, buf, 0, count) then Some buf
            else
                this.LogDma("read-unmapped", address, count)
                None
    member this.DmaWrite(address: uint64, data: byte[]) : bool =
        match this.Dma with
        | None -> false
        | Some d -> d.Write(address, data, 0, data.Length)
    // --- GT (execlists) ---
    /// Per-engine pending GT interrupt bits (not yet claimed via the selector).
    member val GtPending : uint32[] = Array.zeroCreate 16
    /// Queued ELSP submissions: (due ns, engine index, port descriptors).
    member val GtQueue = ResizeArray<struct (int64 * int * uint64[])>()
    member val GtLogCount = 0 with get, set

module Gpu =
    let hexOf (b: byte[]) = Convert.ToHexString(b).ToLowerInvariant()

    /// Python's `off <= reg and reg + 4 <= end` coverage test.
    let inline covers (off: int64) (endp: int64) (reg: int) =
        off <= int64 reg && int64 reg + 4L <= endp

    /// u32 from the write payload at `reg - off` (little endian).
    let inline dataU32 (data: byte[]) (off: int64) (reg: int) =
        BitConverter.ToUInt32(data, int (int64 reg - off))
