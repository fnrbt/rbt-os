namespace FakeGpu

/// Structured trace events (D's JSONL kinds: dsb_exec, dsb_gosub, dsb_mmio,
/// vblank, sample, reset, finish).  Thread-safe.  The model calls Emit while
/// holding its own state lock (so events are ordered with the state changes
/// they describe); the frontend must therefore not call into the model while
/// holding the lock it uses inside Emit.
type IEventSink =
    abstract Emit : ev:string * fields:(string * obj) list -> unit

/// Time source for the model.  The model owns no thread: vblank, flip
/// latching and DSB waits are one-shot timers on this clock, and PIPEDSL /
/// frame counters are derived from NowNs and the programmed timings.
/// Callbacks must not run concurrently with BAR/config calls (the model also
/// takes its own lock inside every callback).
type IDeviceClock =
    abstract NowNs : unit -> int64
    /// One-shot: run `callback` once NowNs >= dueNs.  Dispose to cancel.
    abstract Schedule : dueNs:int64 * callback:(unit -> unit) -> System.IDisposable

/// Optional extras beyond the frozen IPciDeviceModel contract.  The frontend
/// can type-test the model (`match m with :? IPciDeviceModelExt as x -> ...`).
type IPciDeviceModelExt =
    inherit IPciDeviceModel
    /// VFIO_USER_DEVICE_RESET: Python `_reset_bars` (re-inits BAR contents and
    /// i915 tracking state; config space is untouched).
    abstract Reset : unit -> unit
    /// Python `_trace_access` (the `[vfio-fakegpu] read bar0+0x.. len=..` lines,
    /// with repeat collapsing and --trace-limit).  Call with op="write" before
    /// BarWrite/ConfigWrite and op="read" after BarRead/config read.
    /// region: 0..5 = BARn, 7 = config.
    abstract TraceAccess : op:string * region:int * off:uint64 * buf:byte[] * bufOff:int * len:int -> unit
    /// Full 4 KiB config shadow as Python keeps it (std header + GGC + MSI cap),
    /// regardless of which part the frontend owns.  Used by the replay tool.
    abstract RawConfigRead : off:int * len:int -> uint32
    /// Run one iteration of the 100 Hz vblank loop body synchronously.
    abstract VblankTick : unit -> unit
    /// Replace the model clock (default: FakeGpu.WallClock, or ManualClock when
    /// ModelOptions.DisableTimers).  Call before Start.
    abstract SetClock : IDeviceClock -> unit
    /// Write the device state (fakegpu-intel-state JSON) to `path` now.
    abstract DumpState : path:string -> unit
    /// Reset the device and boot it into a dumped state (as --seed-state).
    abstract SeedState : path:string -> unit
    /// Install the trace event sink (call before Start).
    abstract SetEventSink : IEventSink -> unit
    /// --dma-snapshot-dir: write snapshot.json, ggtt_pages.bin,
    /// scanout_<pipe><plane>.bin and ram_<addr>.bin windows into `dir`
    /// (format: models/gpu/harness/reference/README.md).  Call after Stop and
    /// before DMA maps are torn down.
    abstract DumpSnapshot : dir:string -> unit
