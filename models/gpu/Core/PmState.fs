namespace FakeGpu

open System.Collections.Generic

/// Source-side PSR engine of one transcoder (Psr.fs).
type PsrSource() =
    /// PSR1 SRD state (EDP_PSR_STATUS 31:29) or PSR2 live state
    /// (EDP_PSR2_STATUS 31:28), depending on which mode is enabled.
    member val State = 0u with get, set
    /// Vblanks without an exit trigger since the last trigger / enable.
    member val IdleFrames = 0 with get, set
    /// Exit in progress: completes (state -> IDLE / CAPTURE) at this time.
    member val ExitDoneNs = -1L with get, set
    /// Link-off PSR state reached (PSR1 SRDENT, PSR2 DEEP_SLEEP).
    member val Deep = false with get, set
    /// Model time the current deep period started (perf counter).
    member val DeepSinceNs = 0L with get, set
    /// EDP_PSR_PERF_CNT accumulated before DeepSinceNs (us).
    member val PerfBase = 0L with get, set
    /// Vblank interrupt was unmasked at the last look (VBI enable trigger).
    member val VbiWasEnabled = false with get, set
    member val Entries = 0 with get, set
    member val Exits = 0 with get, set
    member this.Reset() =
        this.State <- 0u
        this.IdleFrames <- 0
        this.ExitDoneNs <- -1L
        this.Deep <- false
        this.DeepSinceNs <- 0L
        this.PerfBase <- 0L
        this.VbiWasEnabled <- false
        this.Entries <- 0
        this.Exits <- 0

/// Display power management state: the DMC's DC state machine and
/// counters, and the PSR engines.  See Dmc.fs, Psr.fs, PowerMgmt.fs.
/// GT render-C-state engine (Rc6.fs).
type GtRcState() =
    /// The GT is in RC6 (power context saved, wells gated).
    member val InRc6 = false with get, set
    member val Rc6EnterNs = 0L with get, set
    /// RC6 residency accumulated over completed RC6 periods.
    member val Rc6AccNs = 0L with get, set
    /// Time since which the GT has been idle (-1 = busy).
    member val IdleSinceNs = -1L with get, set
    /// Time since which RC6 has been enabled (-1 = disabled).
    member val EnabledSinceNs = -1L with get, set
    /// Forcewake acks held back while the GT leaves RC6: ack reg -> bits.
    member val AckHidden = Dictionary<int, uint32>()
    member val AckDueNs = 0L with get, set
    member val Exits = 0 with get, set
    member this.Reset() =
        this.InRc6 <- false
        this.Rc6EnterNs <- 0L
        this.Rc6AccNs <- 0L
        this.IdleSinceNs <- -1L
        this.EnabledSinceNs <- -1L
        this.AckHidden.Clear()
        this.AckDueNs <- 0L
        this.Exits <- 0
        this.GucRcOverride <- -1
    /// SLPC_PARAM_PWRGATE_RC_MODE override set through SLPC (Freq.fs): -1 none,
    /// 0 HW, 1 GUCRC_NO_RC6, 2 static timeout, 3 dynamic hysteresis.
    member val GucRcOverride = -1 with get, set

/// GT frequency (RPS / SLPC, Freq.fs).  Frequencies in hardware units of
/// 50/3 MHz (i915 "hw units" on gen9+).
type GtFreqState() =
    /// Last frequency request (GEN6_RPNSWREQ ratio, by i915 or by GuC SLPC).
    member val Req = 0 with get, set
    /// The request before Req, still in effect until the PLL relocks.
    member val Prev = 0 with get, set
    member val ReqAtNs = 0L with get, set
    /// GuC SLPC: running (after SLPC_EVENT_RESET), shared data GGTT address,
    /// parameters (override params at reset, PARAMETER_SET / UNSET after).
    member val Slpc = false with get, set
    member val SlpcData = 0UL with get, set
    member val Params = Dictionary<int, uint32>()
    /// Last time an engine was seen running a context (SLPC busyness).
    member val LastBusyNs = System.Int64.MinValue with get, set
    member val LogCount = 0 with get, set
    member this.Reset() =
        this.Req <- 0
        this.Prev <- 0
        this.ReqAtNs <- 0L
        this.Slpc <- false
        this.SlpcData <- 0UL
        this.Params.Clear()
        this.LastBusyNs <- System.Int64.MinValue
        this.LogCount <- 0

type PmState() =
    /// Current hardware DC state: 0 (DC0..3), 5, 6, 9.
    member val Dc = 0 with get, set
    /// DMC debug counters (TGL_DMC_DEBUG_DC5_COUNT / DC6_COUNT): firmware
    /// variables, so lost with the DMC RAM in DC9.
    member val Dc5Count = 0u with get, set
    member val Dc6Count = 0u with get, set
    /// Time since which the DC5/6 entry conditions hold (-1 = not eligible).
    member val EligibleSinceNs = -1L with get, set
    /// The main DMC program was seen loaded (for the load log line).
    member val MainLoadedLogged = false with get, set
    member val LogCount = 0 with get, set
    member val Psr : PsrSource[] = Array.init 4 (fun _ -> PsrSource())
    /// FBC: frames scanned since the CFB was last invalidated (Fbc.fs).
    member val FbcCleanFrames : int[] = Array.zeroCreate 2
    /// Memory subsystem QGV / PSF GV points currently masked by the display
    /// (pcode ICL_PCODE_SAGV_DE_MEM_SS_CONFIG).
    member val QgvMask = 0u with get, set
    /// Gen9 PCODE freezes the system agent at high frequency on disable.
    member val SagvDisabled = false with get, set
    /// Display 14 PM Demand requests acknowledged by the Punit.
    member val PmDemandCount = 0 with get, set
    /// Power-on (reset) values of the display registers, captured before
    /// any seed state is applied; restored when a power rail loses context.
    member val ResetImage = Dictionary<int, uint32>()
    /// PWR_WELL_CTL2 state bits last seen (well power-off detection).
    member val WellState = 0u with get, set
    /// Lint keys already reported by the PSR/DC model.
    member val Reported = HashSet<string>()
    member val Gt = GtRcState()
    member val Freq = GtFreqState()
    /// PCI power state D3hot (PMCSR PowerState = 3).
    member val D3 = false with get, set
    member this.Reset() =
        this.Dc <- 0
        this.Dc5Count <- 0u
        this.Dc6Count <- 0u
        this.EligibleSinceNs <- -1L
        this.MainLoadedLogged <- false
        this.LogCount <- 0
        for p in this.Psr do p.Reset()
        this.FbcCleanFrames.[0] <- 0
        this.FbcCleanFrames.[1] <- 0
        this.QgvMask <- 0u
        this.SagvDisabled <- false
        this.PmDemandCount <- 0
        this.WellState <- 0u
        this.Reported.Clear()
        this.Gt.Reset()
        this.Freq.Reset()
        this.D3 <- false

/// VBT contents for the panel self-refresh feature (BDB block 9 and the
/// PSR bit of block 44), as a laptop BIOS for a PSR panel fills them.
/// Layouts: intel_vbt_defs.h struct bdb_psr / bdb_lfp_power (v7.0).
module PsrVbt =
    /// struct psr_table[16] + psr2_tp2_tp3_wakeup_time.  For the panel: no
    /// full link, no AUX wake-up needed, idle_frames 0 (i915 uses at least
    /// 6), TP1 and TP2/TP3 wake-up 100 us (VBT 205+ code 1), PSR2 TP2/TP3
    /// wake-up 50 us (code 3).
    let block9 (panelType: int) : byte[] =
        let d = Array.zeroCreate<byte> (16 * 6 + 4)
        let o = panelType * 6
        d.[o + 2] <- 1uy
        d.[o + 4] <- 1uy
        let b = System.BitConverter.GetBytes(3u <<< (panelType * 2))
        System.Buffer.BlockCopy(b, 0, d, 96, 4)
        Array.concat [ [| 9uy; byte d.Length; byte (d.Length >>> 8) |]; d ]

    /// Byte offset of `u16 psr` in struct bdb_lfp_power (features 1 +
    /// als[5] 20 + lace profile 1 + dpst 2).
    let LfpPowerPsrOffset = 24

    /// The OpRegion with the VBT (mailbox 4 at 0x400) of a BIOS that
    /// enables PSR on `panelType`: the PSR bit set in block 44 and a block 9
    /// added (unless present).  Header sizes and the checksum are updated.
    let apply (panelType: int) (op: byte[]) : byte[] =
        let r = Array.copy op
        let vbt = 0x400
        if System.Text.Encoding.ASCII.GetString(r, vbt, 4) <> "$VBT" then r
        else
            let u16 (o: int) = int r.[o] ||| (int r.[o + 1] <<< 8)
            let put16 (o: int) (v: int) = r.[o] <- byte v; r.[o + 1] <- byte (v >>> 8)
            let vbtSize = u16 (vbt + 0x18)
            let bdb = vbt + int (System.BitConverter.ToUInt32(r, vbt + 0x1C))
            let bdbHdr = u16 (bdb + 18)
            let bdbSize = u16 (bdb + 20)
            let mutable o = bdb + bdbHdr
            let mutable has9 = false
            while o + 3 <= bdb + bdbSize do
                let id = int r.[o]
                let size = u16 (o + 1)
                if id = 9 then has9 <- true
                if id = 44 && size >= LfpPowerPsrOffset + 2 then
                    let a = o + 3 + LfpPowerPsrOffset
                    put16 a (u16 a ||| (1 <<< panelType))
                o <- o + 3 + size
            let r =
                if has9 then r
                else
                    let blk = block9 panelType
                    let endp = bdb + bdbSize
                    if vbt + vbtSize + blk.Length > 0x400 + 6 * 1024 then r
                    else
                        let n = Array.copy r
                        System.Buffer.BlockCopy(r, endp, n, endp + blk.Length, vbt + vbtSize - endp)
                        System.Buffer.BlockCopy(blk, 0, n, endp, blk.Length)
                        let p16 (o: int) (v: int) = n.[o] <- byte v; n.[o + 1] <- byte (v >>> 8)
                        p16 (bdb + 20) (bdbSize + blk.Length)
                        p16 (vbt + 0x18) (vbtSize + blk.Length)
                        n
            let size = int r.[vbt + 0x18] ||| (int r.[vbt + 0x19] <<< 8)
            r.[vbt + 0x1A] <- 0uy
            let mutable sum = 0
            for i in vbt .. vbt + size - 1 do sum <- sum + int r.[i]
            r.[vbt + 0x1A] <- byte ((256 - (sum &&& 0xFF)) &&& 0xFF)
            r
