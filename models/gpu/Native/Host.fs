/// In-process host for the F# device model: adapters from the C host function
/// pointers (fakegpu_model.h) to IDmaMemory / IIrqSink / IDeviceClock, the
/// JSONL trace writer and the finish sequence.  This is the in-process port of
/// models/gpu/Vfu (Frontend.fs, Jsonl.fs, Options.fs) minus everything that is
/// specific to the vfio-user socket.
///
/// No F# printf in this file: everything is String.Concat / ToString so the
/// NativeAOT image does not need the printf reflection machinery here.
namespace FakeGpu.Native

#nowarn "9"

open System
open System.Collections.Generic
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.Threading
open Microsoft.FSharp.NativeInterop
open FakeGpu

// ---------------------------------------------------------------- logging

/// stderr via write(2) on fd 2.  Not System.Console: on Unix its
/// initialisation can install terminal/signal handling inside the QEMU
/// process.  Not a FileStream on fd 2 either: for a regular-file stderr it
/// pwrite()s at its own cached offset and overwrites QEMU's log lines.
module private Libc =
    [<DllImport("libc", EntryPoint = "write")>]
    extern nativeint write(int fd, nativeint buf, unativeint count)

module Log =
    let private gate = obj ()
    let raw (text: string) =
        lock gate (fun () ->
            try
                let b = Encoding.UTF8.GetBytes(text + "\n")
                let h = GCHandle.Alloc(b, GCHandleType.Pinned)
                try
                    let p = h.AddrOfPinnedObject()
                    let mutable off = 0
                    let mutable tries = 0
                    while off < b.Length && tries < 100 do
                        let n = Libc.write(2, p + nativeint off, unativeint (b.Length - off))
                        if n > 0n then off <- off + int n else tries <- tries + 1
                finally h.Free()
            with _ -> ())
    let line (msg: string) = raw ("[vfio-fakegpu] " + msg)
    let hex (v: uint64) = "0x" + v.ToString("x")

// ---------------------------------------------------------------- C ABI types

/// fakegpu_host (fakegpu_model.h), x86-64 SysV layout, 72 bytes.
[<Struct; StructLayout(LayoutKind.Sequential)>]
type HostStruct =
    val mutable Opaque: nativeint
    val mutable DmaRead: nativeint
    val mutable DmaWrite: nativeint
    val mutable IrqRaise: nativeint
    val mutable ClockNowNs: nativeint
    val mutable TimerArm: nativeint
    val mutable RamRegionCount: int
    val mutable RamRegionStart: nativeint
    val mutable RamRegionSize: nativeint

/// fakegpu_bar, 24 bytes.
[<Struct; StructLayout(LayoutKind.Sequential)>]
type BarStruct =
    val mutable Index: uint32
    val mutable Is64: uint32
    val mutable Prefetch: uint32
    /// FAKEGPU_BAR_IO (1) = I/O-space BAR (was "pad")
    val mutable Flags: uint32
    val mutable Size: uint64

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type DmaReadFn = delegate of nativeint * uint64 * nativeint * uint64 -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type DmaWriteFn = delegate of nativeint * uint64 * nativeint * uint64 -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type IrqRaiseFn = delegate of nativeint * int -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type ClockNowFn = delegate of nativeint -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type TimerArmFn = delegate of nativeint * int64 -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type ApertureRunFn = delegate of nativeint * uint64 * uint64 * uint64 -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type LmemDiscardFn = delegate of nativeint * uint64 * uint64 -> unit

/// The host callbacks, bound once at create (the fakegpu_host struct itself
/// does not need to outlive fakegpu_create; `opaque` does).
type HostFns(h: HostStruct) =
    let req (p: nativeint) (name: string) =
        if p = 0n then failwith ("fakegpu_host." + name + " is NULL")
    do
        req h.DmaRead "dma_read"
        req h.DmaWrite "dma_write"
        req h.IrqRaise "irq_raise"
        req h.ClockNowNs "clock_now_ns"
        req h.TimerArm "timer_arm"
    let dmaRead = Marshal.GetDelegateForFunctionPointer<DmaReadFn> h.DmaRead
    let dmaWrite = Marshal.GetDelegateForFunctionPointer<DmaWriteFn> h.DmaWrite
    let irqRaise = Marshal.GetDelegateForFunctionPointer<IrqRaiseFn> h.IrqRaise
    let clockNow = Marshal.GetDelegateForFunctionPointer<ClockNowFn> h.ClockNowNs
    let timerArm = Marshal.GetDelegateForFunctionPointer<TimerArmFn> h.TimerArm
    let opaque = h.Opaque
    let regions =
        let n = max 0 h.RamRegionCount
        if n > 0 && (h.RamRegionStart = 0n || h.RamRegionSize = 0n) then
            failwith "fakegpu_host.ram_region_start/size is NULL"
        [| for i in 0 .. n - 1 ->
             struct (uint64 (Marshal.ReadInt64(h.RamRegionStart, 8 * i)),
                     uint64 (Marshal.ReadInt64(h.RamRegionSize, 8 * i))) |]
    member _.Regions = regions
    member _.DmaRead(addr: uint64, p: nativeint, len: uint64) = dmaRead.Invoke(opaque, addr, p, len)
    member _.DmaWrite(addr: uint64, p: nativeint, len: uint64) = dmaWrite.Invoke(opaque, addr, p, len)
    member _.IrqRaise(vector: int) = irqRaise.Invoke(opaque, vector)
    member _.NowNs() = clockNow.Invoke(opaque)
    member _.TimerArm(due: int64) = timerArm.Invoke(opaque, due)

// ---------------------------------------------------------------- host options

/// Host-side flags that still apply in-process (model flags go to
/// ModelOptions.parse on the same argv; socket/vfio-user-only flags such as
/// --socket, --timeout, --exit-on-pass, --max-*, --irq-*-count,
/// --vfu-dma-layout are accepted and ignored).
type HostOptions =
    { TraceJsonl: string option
      TraceJsonlHashOver: int
      DmaSnapshotDir: string option
      /// --revision N: PCI revision ID reported via fakegpu_revision.
      Revision: byte
      /// --bar4-io: report BAR4 as an I/O BAR (ADL-S legacy MMIO index/data
      /// window; size from --bar4-size, e.g. 64).
      Bar4Io: bool }

module HostOptions =
    // The default revision is the platform's production revid
    // (PlatformDesc.PciRevision: ADL-S/ADL-P 0x0C, TGL 0x01).
    let private valueFlags =
        set [ "--socket"; "--size"; "--bar1-size"; "--bar2-size"; "--bar3-size"; "--bar4-size"; "--bar5-size"
              "--timeout"; "--proof"; "--vendor"; "--device"; "--max-message"; "--max-xfer"; "--max-fds"
              "--trace-limit"; "--irq-intx-count"; "--irq-msi-count"; "--model"
              "--trace-jsonl"; "--trace-jsonl-hash-over"; "--dma-snapshot-dir"; "--dma-snapshot-max-pages"
              "--ppm"; "--vfu-dma-layout"; "--width"; "--height"; "--amdgpu-vram-mb"; "--revision"; "--platform" ]

    let parse (argv: string[]) : HostOptions =
        let values = Dictionary<string, string>()
        let mutable i = 0
        while i < argv.Length do
            let a = argv.[i]
            let eq = a.IndexOf '='
            if a.StartsWith "--" && eq > 0 then
                values.[a.Substring(0, eq)] <- a.Substring(eq + 1)
                i <- i + 1
            elif valueFlags.Contains a then
                if i + 1 >= argv.Length then failwith (a + " expects a value")
                values.[a] <- argv.[i + 1]
                i <- i + 2
            else i <- i + 1
        let get k = match values.TryGetValue k with | true, v -> Some v | _ -> None
        { TraceJsonl = get "--trace-jsonl"
          TraceJsonlHashOver = get "--trace-jsonl-hash-over" |> Option.map (ModelOptions.parseInt >> int) |> Option.defaultValue -1
          DmaSnapshotDir = get "--dma-snapshot-dir"
          Revision =
            get "--revision" |> Option.map (ModelOptions.parseInt >> byte)
            |> Option.defaultValue (Platform.ofName (ModelOptions.parse argv).Platform).PciRevision
          Bar4Io = argv |> Array.contains "--bar4-io" }

// ---------------------------------------------------------------- JSONL trace

/// Lossless event trace, byte-for-byte the format of models/gpu/Vfu/Jsonl.fs
/// (see models/gpu/harness/reference/README.md): one lock, one seq counter for
/// access events and the model's IEventSink events.
type JsonVal =
    | JInt of int64
    | JUInt of uint64
    | JBool of bool
    | JStr of string

type JsonlTrace(path: string, hashOver: int) =
    let gate = obj ()
    let sw = Diagnostics.Stopwatch.StartNew()
    let inv = Globalization.CultureInfo.InvariantCulture
    let mutable writer = new StreamWriter(path, false, UTF8Encoding(false))
    let mutable seq = 0L
    let hex (buf: byte[]) off len = Convert.ToHexString(buf, off, len).ToLowerInvariant()
    let jsonStr (sb: StringBuilder) (s: string) =
        sb.Append('"') |> ignore
        for c in s do
            match c with
            | '"' -> sb.Append("\\\"") |> ignore
            | '\\' -> sb.Append("\\\\") |> ignore
            | '\n' -> sb.Append("\\n") |> ignore
            | '\r' -> sb.Append("\\r") |> ignore
            | '\t' -> sb.Append("\\t") |> ignore
            | c when c < ' ' || c > '~' -> sb.Append("\\u").Append((int c).ToString("x4")) |> ignore
            | c -> sb.Append(c) |> ignore
        sb.Append('"') |> ignore
    let rec jsonObj (sb: StringBuilder) (o: obj) =
        match o with
        | null -> sb.Append("null") |> ignore
        | :? bool as b -> sb.Append(if b then "true" else "false") |> ignore
        | :? string as s -> jsonStr sb s
        | :? array<byte> as b -> jsonStr sb (hex b 0 b.Length)
        | :? int as i -> sb.Append(i) |> ignore
        | :? int64 as i -> sb.Append(i) |> ignore
        | :? uint32 as i -> sb.Append(i) |> ignore
        | :? uint64 as i -> sb.Append(i) |> ignore
        | :? int16 as i -> sb.Append(i) |> ignore
        | :? uint16 as i -> sb.Append(i) |> ignore
        | :? byte as i -> sb.Append(i) |> ignore
        | :? sbyte as i -> sb.Append(i) |> ignore
        | :? float as f -> sb.Append(f.ToString("R", inv)) |> ignore
        | :? float32 as f -> sb.Append((float f).ToString("R", inv)) |> ignore
        | :? JsonVal as v ->
            (match v with
             | JInt i -> sb.Append(i) |> ignore
             | JUInt u -> sb.Append(u) |> ignore
             | JBool b -> sb.Append(if b then "true" else "false") |> ignore
             | JStr s -> jsonStr sb s)
        | :? ((string * obj) list) as fields ->
            sb.Append('{') |> ignore
            let mutable first = true
            for (k, v) in fields do
                if not first then sb.Append(',') |> ignore
                first <- false
                jsonStr sb k
                sb.Append(':') |> ignore
                jsonObj sb v
            sb.Append('}') |> ignore
        | :? Collections.IDictionary as d ->
            sb.Append('{') |> ignore
            let mutable first = true
            for k in d.Keys do
                if not first then sb.Append(',') |> ignore
                first <- false
                jsonStr sb (string k)
                sb.Append(':') |> ignore
                jsonObj sb d.[k]
            sb.Append('}') |> ignore
        | :? Collections.IEnumerable as e ->
            sb.Append('[') |> ignore
            let mutable first = true
            for x in e do
                if not first then sb.Append(',') |> ignore
                first <- false
                jsonObj sb x
            sb.Append(']') |> ignore
        | o -> jsonStr sb (string o)

    let write (ev: string) (emitFields: StringBuilder -> unit) =
        lock gate (fun () ->
            if not (isNull writer) then
                let sb = StringBuilder(128)
                let t = Math.Round(sw.Elapsed.TotalSeconds, 6)
                sb.Append("{\"seq\":").Append(seq).Append(",\"t\":")
                  .Append(t.ToString("0.0#####", inv))
                  .Append(",\"ev\":") |> ignore
                jsonStr sb ev
                emitFields sb
                sb.Append('}') |> ignore
                seq <- seq + 1L
                writer.Write(sb.Append('\n').ToString())
                writer.Flush())

    member _.Event(ev: string, fields: (string * JsonVal) list) =
        write ev (fun sb ->
            for (k, v) in fields do
                sb.Append(',') |> ignore
                jsonStr sb k
                sb.Append(':') |> ignore
                jsonObj sb (box v))

    interface IEventSink with
        member _.Emit(ev, fields) =
            write ev (fun sb ->
                for (k, v) in fields do
                    sb.Append(',') |> ignore
                    jsonStr sb k
                    sb.Append(':') |> ignore
                    jsonObj sb v)

    member this.Access(ev: string, region: int, off: uint64, buf: byte[], bufOff: int, len: int) =
        if hashOver >= 0 && len > hashOver then
            let h = SHA256.HashData(ReadOnlySpan(buf, bufOff, len))
            this.Event(ev, [ "region", JInt(int64 region); "off", JUInt off; "len", JInt(int64 len)
                             "sha256", JStr(Convert.ToHexString(h).ToLowerInvariant()) ])
        else
            this.Event(ev, [ "region", JInt(int64 region); "off", JUInt off; "len", JInt(int64 len)
                             "val", JStr(hex buf bufOff len) ])

    member _.Close() =
        lock gate (fun () ->
            if not (isNull writer) then
                writer.Dispose()
                writer <- null)

// ---------------------------------------------------------------- clock

[<AllowNullLiteral>]
type private TimerEntry(due: int64, seq: int64, callback: unit -> unit) =
    member _.Due = due
    member _.Seq = seq
    member _.Callback = callback

/// IDeviceClock over the host's guest-virtual clock and its single timer.
/// Scheduled callbacks live in a priority queue; the host timer is always
/// armed at the earliest due time (or cancelled when the queue is empty).
/// Callbacks run only from OnTimer, on the host's thread, never under `sync`.
type HostClock(host: HostFns) =
    let sync = obj ()
    let queue =
        SortedSet<TimerEntry>(Comparer<TimerEntry>.Create(fun a b ->
            match compare a.Due b.Due with 0 -> compare a.Seq b.Seq | c -> c))
    let mutable seq = 0L
    /// Due time the host timer is armed at; -1 = not armed.
    let mutable armed = -1L
    let mutable stopped = false
    let mutable fired = 0L

    /// Call with `sync` held.
    let rearm () =
        let want = if stopped || queue.Count = 0 then -1L else max 0L queue.Min.Due
        if want <> armed then
            armed <- want
            host.TimerArm want

    member _.Pending = lock sync (fun () -> queue.Count)
    member _.Fired = fired

    /// Host timer expired: run everything that is due, then re-arm.
    member _.OnTimer() =
        lock sync (fun () -> armed <- -1L)
        let mutable go = true
        let mutable budget = 100000
        while go do
            let now = host.NowNs()
            let next =
                lock sync (fun () ->
                    if not stopped && queue.Count > 0 && queue.Min.Due <= now then
                        let e = queue.Min
                        queue.Remove e |> ignore
                        e
                    else null)
            if isNull next then go <- false
            else
                fired <- fired + 1L
                try next.Callback()
                with ex -> Log.line ("clock callback failed: " + ex.ToString())
                budget <- budget - 1
                if budget = 0 then
                    Log.line "clock: more than 100000 callbacks due in one on_timer; deferring the rest"
                    go <- false
        lock sync rearm

    /// No more callbacks after this (fakegpu_stop / destroy).
    member _.Shutdown() =
        lock sync (fun () ->
            stopped <- true
            queue.Clear()
            rearm ())

    interface IDeviceClock with
        member _.NowNs() = host.NowNs()
        member _.Schedule(dueNs, callback) =
            let e =
                lock sync (fun () ->
                    seq <- seq + 1L
                    let e = TimerEntry(dueNs, seq, callback)
                    if not stopped then
                        queue.Add e |> ignore
                        rearm ()
                    e)
            { new IDisposable with
                member _.Dispose() =
                    lock sync (fun () -> if queue.Remove e then rearm ()) }

// ---------------------------------------------------------------- the host object

/// What `void *m` points at (through a GCHandle).
[<AllowNullLiteral>]
type NativeHost(fns: HostFns, argv: string[]) =
    let opts = ModelOptions.parse argv
    let hopts = HostOptions.parse argv
    // DisableTimers only selects ManualClock as the initial clock, so no
    // WallClock (and no wall-clock thread) is ever created; HostClock replaces it.
    let model = IntelModel.createWithLog { opts with DisableTimers = true } Log.raw
    let ext =
        match model with
        | :? IPciDeviceModelExt as x -> x
        | _ -> failwith "model does not implement IPciDeviceModelExt"
    let clock = HostClock(fns)
    let mutable fenceScanLogs = 0
    let jsonl =
        match hopts.TraceJsonl with
        | Some p -> Some(JsonlTrace(p, hopts.TraceJsonlHashOver))
        | None -> None
    /// mtime of a pre-existing --proof file (DateTime.MinValue if absent), to tell
    /// whether the model rewrote it.
    let proofExisted =
        opts.Proof |> Option.map (fun p -> if File.Exists p then File.GetLastWriteTimeUtc p else DateTime.MinValue)
    let bars = model.Bars |> List.filter (fun b -> b.Size > 0UL) |> Array.ofList
    let barSize i = bars |> Array.tryFind (fun b -> b.Index = i) |> Option.map (fun b -> b.Size) |> Option.defaultValue 0UL
    let intel = model :?> IntelGpuModel
    let isDgfx = intel.State.Desc.IsDgfx
    /// DG2: MSI at 0xAC as on the real part ([LSPCI] 56a5 "[ac] MSI").
    let msiCapOff = if isDgfx then Dg2.MsiOff else 0x80
    /// A discrete part reports its own stepping (Dg2.sku) unless --revision is given.
    let revision = if isDgfx && not (Array.contains "--revision" argv) then (Dg2.sku opts).Revision else hopts.Revision
    /// fsc_host_ext (draft 9 lmem_discard) and the host's LMEM backing.
    let mutable lmemDiscard : LmemDiscardFn = null
    let mutable extOpaque = 0n
    let msiCapLen = 0x18
    // fsc-intel-gpu (QEMU) always places its MSI capability at 0x80..0x97, with
    // or without --pci-msi-cap, so those reads are never the model's.
    let inMsiCap off = off >= msiCapOff && off < msiCapOff + msiCapLen
    let frontendOwned off = off < 0x40 || inMsiCap off

    let mutable started = false
    let mutable finished = false
    let mutable irqRaised = 0L
    let mutable dmaFailLogged = 0

    let traceAccess op region off buf bufOff len =
        if opts.TraceAccess then ext.TraceAccess(op, region, off, buf, bufOff, len)

    // ---- DMA: only inside the host's RAM regions (like the vfio-user DMA map table) ----
    let regions = fns.Regions
    let findRegion (addr: uint64) =
        let mutable r = ValueNone
        for struct (s, n) in regions do
            if addr >= s && addr - s < n then r <- ValueSome(struct (s, n))
        r
    let transfer (isWrite: bool) (iova: uint64) (buf: byte[]) (off: int) (len: int) : bool =
        if len < 0 || off < 0 || off + len > buf.Length then invalidArg "len" "buffer range"
        if len = 0 then true
        else
            let h = GCHandle.Alloc(buf, GCHandleType.Pinned)
            try
                let basePtr = h.AddrOfPinnedObject()
                let mutable cur = iova
                let mutable pos = off
                let mutable remaining = len
                let mutable ok = true
                while ok && remaining > 0 do
                    let n =
                        if regions.Length = 0 then remaining
                        else
                            match findRegion cur with
                            | ValueSome(struct (s, sz)) -> int (min (uint64 remaining) (s + sz - cur))
                            | ValueNone -> 0
                    if n <= 0 then ok <- false
                    else
                        let p = basePtr + nativeint pos
                        let rc = if isWrite then fns.DmaWrite(cur, p, uint64 n) else fns.DmaRead(cur, p, uint64 n)
                        if rc <> 0 then
                            ok <- false
                            // Normal until the guest sets Bus Master Enable; say so once.
                            if Interlocked.Exchange(&dmaFailLogged, 1) = 0 then
                                Log.line ("dma " + (if isWrite then "write" else "read") + " addr=" + Log.hex cur
                                          + " len=" + string n + " failed (rc=" + string rc
                                          + "; bus mastering off?) -- further DMA failures not logged")
                        else
                            cur <- cur + uint64 n
                            pos <- pos + n
                            remaining <- remaining - n
                ok
            finally h.Free()

    let dma =
        { new IDmaMemory with
            member _.Read(iova, buf, off, len) = transfer false iova buf off len
            member _.Write(iova, buf, off, len) = transfer true iova buf off len }

    // ---- IRQ: the model raises after releasing its lock; forward synchronously ----
    let irq =
        { new IIrqSink with
            member _.Raise(vector) =
                Interlocked.Increment(&irqRaised) |> ignore
                // The C device decides MSI vs INTx; recorded as MSI (index 1) like the
                // vfio-user frontend does when QEMU gave it an MSI eventfd.
                for j in Option.toList jsonl do
                    j.Event("irq", [ "index", JInt 1L; "vector", JInt(int64 vector) ])
                if opts.TraceAccess then
                    Log.line ("irq-trigger index=1 subindex=" + string vector)
                fns.IrqRaise vector }

    do
        model.Attach(dma, irq)
        ext.SetClock(clock)
        jsonl |> Option.iter (fun j -> ext.SetEventSink(j :> IEventSink))
        for b in bars do
            Log.line ("bar" + string b.Index + " size=" + Log.hex b.Size
                      + (if b.Is64 then " 64bit" else "") + (if b.Prefetchable then " prefetch" else ""))

    let finishOnce () =
        if not finished then
            finished <- true
            if started then
                started <- false
                try model.Stop() with ex -> Log.line ("model Stop failed: " + ex.ToString())
            clock.Shutdown()
            match hopts.DmaSnapshotDir with
            | Some dir ->
                try
                    Directory.CreateDirectory dir |> ignore
                    ext.DumpSnapshot dir
                with ex -> Log.line ("dma snapshot failed: " + ex.ToString())
            | None -> ()
            let passed = model.Passed
            match opts.Proof with
            | Some p ->
                // The model writes the detailed proof in Stop; fall back to what the
                // host knows when it could not (never started, or Stop failed).
                // (Not an mtime-vs-start test as in Vfu: coarse fs timestamps can
                // predate a start a few ms earlier.)
                let modelWrote = proofExisted.IsSome && File.Exists p && File.GetLastWriteTimeUtc p <> proofExisted.Value
                if not modelWrote then
                    let bar0 = ext.RawConfigRead(0x10, 4) &&& ~~~0xFu
                    File.WriteAllText(p, "passed=" + (if passed then "1" else "0") + "\nbar0=0x" + bar0.ToString("x8") + "\n")
            | None -> ()
            Log.line ("frontend done passed=" + (if passed then "true" else "false")
                      + " irq raised=" + string irqRaised + " triggered=" + string irqRaised
                      + " no-eventfd=0 failed=0")
            for j in Option.toList jsonl do j.Close()

    member _.Model = model
    member _.Revision = revision
    member _.BarIsIo(index: int) = index = 4 && hopts.Bar4Io
    /// GMADR aperture runs for the host's RAM-alias fast path: maximal runs of
    /// BAR2 pages whose GGTT PTEs are valid system-memory PTEs pointing at
    /// consecutive physical pages, as (bar2 offset, phys, length).  Reads the
    /// GGTT straight from BAR0 (no register side effects, no trace lines);
    /// the same PTE rule as Aperture.translate.
    member _.ApertureRuns() : struct (uint64 * uint64 * uint64)[] =
        let apSize = barSize 2
        let pages = int (min (apSize / 4096UL) (uint64 FakeGpu.Regs.I915_GGTT_SIZE / 8UL))
        let runs = System.Collections.Generic.List<struct (uint64 * uint64 * uint64)>()
        if intel.State.Desc.HasMediaGt then
            // MTL's BAR2 is not a GGTT aperture: a single fixed DSM alias.
            // Using GGTT runs here would overwrite unrelated GT0 CT buffers
            // when i915 copies the GSC image into stolen-local memory.
            let start = FakeGpu.Mem.dsmOffset
            if apSize > start && opts.StolenMb > 0 then
                runs.Add(struct (start, opts.StolenBase, min (apSize - start) (FakeGpu.Mem.dsmSize opts)))
        elif pages > 0 && barSize 0 >= uint64 (FakeGpu.Regs.I915_GGTT_BASE + FakeGpu.Regs.I915_GGTT_SIZE) then
            let buf = Array.zeroCreate<byte> (pages * 8)
            model.BarRead(0, uint64 FakeGpu.Regs.I915_GGTT_BASE, buf, 0, buf.Length)
            let fences =
                match model with
                | :? FakeGpu.IntelGpuModel as im ->
                    [| for f in 0 .. FakeGpu.Aperture.FENCE_COUNT - 1 do
                         let lo = im.State.U32(FakeGpu.Aperture.FENCE_BASE + 8 * f)
                         if lo &&& 1u <> 0u then
                             let hi = im.State.U32(FakeGpu.Aperture.FENCE_BASE + 8 * f + 4)
                             yield struct (int64 (lo &&& 0xFFFFF000u), int64 (hi &&& 0xFFFFF000u) + 4096L) |]
                | _ -> [||]
            let mutable runOff = 0UL
            let mutable runPhys = 0UL
            let mutable runLen = 0UL
            for i in 0 .. pages - 1 do
                let pte = System.BitConverter.ToUInt64(buf, i * 8)
                // Pages behind a fence are detiled by the model: never aliased.
                let a = int64 i * 4096L
                let fenced = fences |> Array.exists (fun struct (s0, e0) -> a >= s0 && a < e0)
                let ok = pte &&& FakeGpu.Regs.I915_GGTT_PTE_VALID <> 0UL && pte &&& FakeGpu.Regs.I915_GGTT_PTE_LM = 0UL && not fenced
                let phys = pte &&& FakeGpu.Regs.I915_GGTT_PTE_ADDR_MASK
                let off = uint64 i * 4096UL
                if ok && runLen > 0UL && off = runOff + runLen && phys = runPhys + runLen then
                    runLen <- runLen + 4096UL
                else
                    if runLen > 0UL then runs.Add(struct (runOff, runPhys, runLen))
                    runLen <- 0UL
                    if ok then
                        runOff <- off
                        runPhys <- phys
                        runLen <- 4096UL
            if runLen > 0UL then runs.Add(struct (runOff, runPhys, runLen))
            if fences.Length > 0 && fenceScanLogs < 8 then
                fenceScanLogs <- fenceScanLogs + 1
                Log.raw ("[vfio-fakegpu] aperture runs: " + string fences.Length + " fence(s) excluded from the RAM fast path")
        runs.ToArray()
    member _.HasAperture = not isDgfx && barSize 2 > 0UL && barSize 0 >= uint64 (FakeGpu.Regs.I915_GGTT_BASE + FakeGpu.Regs.I915_GGTT_SIZE)
    /// (base, size) of the reported graphics stolen memory; size 0 = none.
    member _.Stolen = (opts.StolenBase, FakeGpu.Mem.dsmSize opts)
    member _.Clock = clock
    member _.IsDgfx = isDgfx
    member _.MsiCapOff = msiCapOff

    /// fsc_host_ext: only lmem_discard (v9, offset 72) is used here.
    member _.AttachExt(p: nativeint) =
        let size = Marshal.ReadInt32(p, 0)
        if size >= 80 then
            extOpaque <- Marshal.ReadIntPtr(p, 32)
            let f = Marshal.ReadIntPtr(p, 72)
            if f <> 0n then lmemDiscard <- Marshal.GetDelegateForFunctionPointer<LmemDiscardFn> f

    /// fakegpu_lmem_desc fields: (bar, lmem size, reset BAR size, rebar sizes,
    /// rebar offset); None without LMEM.
    member _.LmemInfo =
        if not isDgfx then None
        else
            let lmem = (Dg2.sku opts).LmemSize
            // REBAR: 256 MiB .. the power of two covering LMEM ([LSPCI]
            // A380 6 GiB: 256MB..8GB).
            let mutable top = 28
            while (1UL <<< top) < lmem do top <- top + 1
            let sizes = if opts.Rebar then (((1UL <<< (top - 20 + 1)) - 1UL) &&& ~~~((1UL <<< 8) - 1UL)) else 0UL
            Some(struct (2, lmem, opts.Bar2Size, sizes, Dg2.RebarOff))

    member _.LmemAttach(ptr: nativeint, size: uint64) =
        let discard (off: uint64) (len: uint64) =
            if isNull lmemDiscard then false
            else lmemDiscard.Invoke(extOpaque, off, len); true
        Log.line ("lmem attach size=" + Log.hex size)
        intel.AttachLmem(FakeGpu.Dg2.PtrLmem(ptr, size, discard))

    member _.LmemBarResized(bar: int, size: uint64) =
        Log.line ("lmem bar" + string bar + " resized to " + Log.hex size)
    member _.Bars = bars

    member _.ConfigRead(off: int, len: int) : uint32 voption =
        if frontendOwned off then ValueNone
        else
            match model.ConfigRead(off, len) with
            | Some v ->
                if jsonl.IsSome || opts.TraceAccess then
                    let tmp = Array.init len (fun j -> byte (v >>> (8 * j)))
                    jsonl |> Option.iter (fun j -> j.Access("cfg_read", 7, uint64 off, tmp, 0, len))
                    traceAccess "read" 7 (uint64 off) tmp 0 len
                ValueSome v
            | None -> ValueNone

    member _.ConfigWrite(off: int, len: int, value: uint32) =
        let tmp = Array.init len (fun j -> byte (value >>> (8 * j)))
        jsonl |> Option.iter (fun j -> j.Access("cfg_write", 7, uint64 off, tmp, 0, len))
        traceAccess "write" 7 (uint64 off) tmp 0 len
        // the model sees <=4-byte aligned pieces
        let mutable pos = 0
        while pos < len do
            let o = off + pos
            let n = min (len - pos) (4 - (o &&& 3))
            let mutable v = 0u
            for j in 0 .. n - 1 do v <- v ||| (uint32 tmp.[pos + j] <<< (8 * j))
            model.ConfigWrite(o, n, v)
            pos <- pos + n

    member _.BarRead(bar: int, off: uint64, buf: nativeint, len: int) =
        let tmp = Array.zeroCreate<byte> len
        if off + uint64 len <= barSize bar then
            model.BarRead(bar, off, tmp, 0, len)
        jsonl |> Option.iter (fun j -> j.Access("read", bar, off, tmp, 0, len))
        traceAccess "read" bar off tmp 0 len
        Marshal.Copy(tmp, 0, buf, len)

    member _.BarWrite(bar: int, off: uint64, buf: nativeint, len: int) =
        let tmp = Array.zeroCreate<byte> len
        Marshal.Copy(buf, tmp, 0, len)
        jsonl |> Option.iter (fun j -> j.Access("write", bar, off, tmp, 0, len))
        traceAccess "write" bar off tmp 0 len
        if off + uint64 len <= barSize bar then
            model.BarWrite(bar, off, tmp, 0, len)

    member _.Reset() =
        Log.line "reset type=device"
        ext.Reset()

    member _.Start() =
        if not started && not finished then
            for struct (s, n) in regions do
                jsonl |> Option.iter (fun j ->
                    j.Event("dma_map", [ "iova", JUInt s; "size", JUInt n; "file_offset", JUInt 0UL
                                         "flags", JUInt 3UL; "mmap", JBool true ]))
                if opts.TraceAccess then
                    Log.line ("dma-map addr=" + Log.hex s + " size=" + Log.hex n + " off=0x0 flags=0x3 mmap=yes")
                model.DmaMapChanged(s, n, true)
            Log.line "client connected"
            model.Start()
            started <- true

    member _.Stop() = finishOnce ()
    member _.OnTimer() = clock.OnTimer()
    member _.Passed = model.Passed
    member _.Destroy() = finishOnce ()
