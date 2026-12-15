namespace FakeGpu

/// Sink / cable behaviour knobs (--sink-knobs, control channel "knobs ...").
/// Defaults describe a good monitor on a good cable: it locks at the
/// lowest drive level the source offers.
type SinkKnobs() =
    /// Minimum voltage swing level (0-3) every lane must be driven at before
    /// the sink achieves clock recovery (a long or lossy cable).
    member val MinSwing = 0 with get, set
    /// Minimum pre-emphasis level (0-3) for channel equalisation, applied
    /// at link rates >= PreEmphFromRate (DPCD rate code).
    member val MinPreEmph = 0 with get, set
    member val PreEmphFromRate = 0x14uy with get, set
    /// "Bad cable": clock recovery never succeeds at link rates >= this
    /// DPCD rate code (0 = off); the sink keeps asking for more swing.
    member val FailRate = 0uy with get, set
    /// Channel EQ never succeeds at rates >= this rate code (0 = off).
    member val FailEqRate = 0uy with get, set
    /// Clock recovery never succeeds with more than this many lanes (0 = off).
    member val FailLanesAbove = 0 with get, set
    /// Sink caps overrides (0 = from the sink preset).
    member val MaxRate = 0uy with get, set
    member val MaxLanes = 0 with get, set
    /// Training pattern 3 / 4 support (None = by DPCD revision).
    member val Tps3 : bool option = None with get, set
    member val Tps4 : bool option = None with get, set
    /// HDMI: max TMDS character rate the sink accepts (kHz, 0 = from EDID).
    member val MaxTmdsKHz = 0 with get, set
    /// DP: the monitor supports DSC 1.2 + FEC (a DP 1.4 sink; Dsc.fs).
    member val Dsc = false with get, set
    member this.Describe() =
        $"min-swing={this.MinSwing} min-preemph={this.MinPreEmph} preemph-from=0x{this.PreEmphFromRate:x2} fail-rate=0x{this.FailRate:x2} fail-eq-rate=0x{this.FailEqRate:x2} fail-lanes-above={this.FailLanesAbove} max-rate=0x{this.MaxRate:x2} max-lanes={this.MaxLanes} max-tmds={this.MaxTmdsKHz} dsc={(if this.Dsc then 1 else 0)}"

/// The sink side of a DP main link (8b/10b): per-lane lock state from the
/// last evaluation, the adjust requests the sink is making, and the link
/// parameters it last trained at.
type LinkState() =
    member val Cr : bool[] = Array.zeroCreate 4
    member val Eq : bool[] = Array.zeroCreate 4
    member val Aligned = false with get, set
    member val ReqVs : int[] = Array.zeroCreate 4
    member val ReqPe : int[] = Array.zeroCreate 4
    /// Forced link loss (control "link-loss"): locks stay down until the
    /// source retrains (a new TPS1).
    member val Lost = false with get, set
    /// DPCD 0x204 bit 7 LINK_STATUS_UPDATED.
    member val StatusUpdated = false with get, set
    /// DEVICE_SERVICE_IRQ_VECTOR (0x201) / LINK_SERVICE_IRQ_VECTOR_ESI0 (0x2005).
    member val DevIrq = 0uy with get, set
    member val LinkIrq = 0uy with get, set
    /// Statistics.
    member val Trainings = 0 with get, set
    member val Successes = 0 with get, set
    member val CrFails = 0 with get, set
    member val EqFails = 0 with get, set
    member val LastPattern = 0 with get, set
    member val LastLog = "" with get, set
    member this.Clear() =
        for i in 0..3 do
            this.Cr.[i] <- false; this.Eq.[i] <- false; this.ReqVs.[i] <- 0; this.ReqPe.[i] <- 0
        this.Aligned <- false
