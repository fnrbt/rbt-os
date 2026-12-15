/// Adapts an IPciDeviceModel to libvfio-user.
///
/// Threading model
/// ---------------
/// * All libvfio-user calls are made while holding `ctxLock` (a Monitor, so it is
///   re-entrant). The run loop holds it while calling vfu_run_ctx (non-blocking
///   mode), so every model callback (config/BAR/DMA-map) runs on the run thread
///   with the lock held.
/// * IIrqSink.Raise never blocks: from the run thread it triggers directly,
///   otherwise it queues the vector and wakes the run loop through an eventfd.
/// * IDmaMemory: regions that QEMU shared with an fd (memory-backend-*,share=on)
///   are mmapped by libvfio-user; we copy straight from that mapping on any
///   thread (guarded by a reader/writer lock against unmap). Regions without an
///   fd fall back to vfu_sgl_read/write (VFIO_USER_DMA_READ/WRITE messages),
///   which take `ctxLock` -- a non-run thread doing this blocks until the run
///   loop is between messages, so it must not hold a lock that the model's
///   run-thread callbacks need.
namespace FakeGpu.Vfu

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Runtime.InteropServices
open System.Threading
open FakeGpu
open FakeGpu.Vfu.Native

module Log =
    let private gate = obj ()
    let private verdictRx =
        Text.RegularExpressions.Regex(@"\] (PASS|FAIL) .*checksum=(0x[0-9a-fA-F]+) samples=(\d+)")
    /// (checksum, samples) from the model's final PASS/FAIL line, for the JSONL finish event.
    let mutable lastVerdict: (string * int64) option = None
    let raw (text: string) =
        let m = verdictRx.Match text
        if m.Success then lastVerdict <- Some(m.Groups.[2].Value, int64 m.Groups.[3].Value)
        lock gate (fun () ->
            Console.Error.WriteLine text
            Console.Error.Flush())
    let line (msg: string) = raw ("[vfio-fakegpu] " + msg)

/// Wire layout for VFIO_USER_DMA_READ/WRITE: QEMU < 11.1 uses a 32-bit count
/// (fixed upstream in 11.1). "auto" asks the installed qemu-system-x86_64.
module DmaLayout =
    let private qemuVersion () =
        let exe =
            match Environment.GetEnvironmentVariable "FAKEGPU_QEMU" with
            | null | "" -> "qemu-system-x86_64"
            | e -> e
        try
            let psi = Diagnostics.ProcessStartInfo(exe, "--version", RedirectStandardOutput = true, UseShellExecute = false)
            use p = Diagnostics.Process.Start psi
            let out = p.StandardOutput.ReadToEnd()
            p.WaitForExit 5000 |> ignore
            let m = Text.RegularExpressions.Regex.Match(out, @"version (\d+)\.(\d+)")
            if m.Success then Some(exe, int m.Groups.[1].Value, int m.Groups.[2].Value) else None
        with _ -> None

    let resolve (setting: string) =
        match setting with
        | "spec" | "qemu10" ->
            Log.line (sprintf "vfu dma layout %s (--vfu-dma-layout)" setting)
            setting
        | _ ->
            match qemuVersion () with
            | Some(exe, major, minor) ->
                let l = if (major, minor) < (11, 1) then "qemu10" else "spec"
                Log.line (sprintf "vfu dma layout %s (auto: %s is %d.%d)" l exe major minor)
                l
            | None ->
                Log.line "WARNING: vfu dma layout spec (auto: could not run qemu-system-x86_64 --version; pass --vfu-dma-layout)"
                "spec"

type private DmaRegion = { Iova: uint64; Size: uint64; Vaddr: nativeint; Writable: bool }

type private BarKind =
    | NoBar
    | Lo of size: uint64 * flagBits: uint32
    | Hi64 of size: uint64

[<AllowNullLiteral>]
type VfuFrontend(opts: FrontendOptions, model: IPciDeviceModel) =
    let ctxLock = obj ()
    let mutable ctx = 0n
    let mutable cfg = 0n // native config space buffer (owned by libvfio-user)
    let cfgSize = 4096
    let msiCapOff = 0x80 // same as PCI_MSI_CAP_OFFSET in fake_gpu_vfio_user.py
    let msiCapLen = 0x18
    let FB_OFFSET = 0x1000UL

    let runStart = DateTime.UtcNow
    let debug = not (String.IsNullOrEmpty(Environment.GetEnvironmentVariable "FAKEGPU_VFU_DEBUG"))
    let mutable connected = false
    let mutable started = false
    let mutable wakeFd = -1

    // ---- trace (format matches fake_gpu_vfio_user.py _trace_access) ----
    let mutable traceLast: string = null
    let mutable traceRepeat = 0
    let mutable traceCount = 0
    let flushTraceRepeat () =
        if not (isNull traceLast) && traceRepeat > 0 then
            Log.line (sprintf "previous access repeated %d more times" traceRepeat)
            traceRepeat <- 0
    let jsonl =
        match opts.TraceJsonl with
        | Some p -> Some(JsonlTrace(p, opts.TraceJsonlHashOver))
        | None -> None
    let ext = match model with :? IPciDeviceModelExt as x -> Some x | _ -> None
    /// Ext models get the JSONL sink and emit their own "finish"/"reset" events.
    let modelEmitsFinish = ext.IsSome
    let modelEmitsReset = ext.IsSome
    let traceAccess (op: string) (region: int) (off: uint64) (data: byte[]) (dataOff: int) (len: int) =
        match ext with
        | Some x -> x.TraceAccess(op, region, off, data, dataOff, len)
        | None ->
        if opts.TraceAccess && not (region = 0 && off >= FB_OFFSET && not opts.TraceBarAll) then
            let name = if region = VFU_PCI_DEV_CFG_REGION_IDX then "cfg" else sprintf "bar%d" region
            let n = min len 16
            let hex = String.Join(" ", [| for i in 0 .. n - 1 -> data.[dataOff + i].ToString("x2") |])
            let hex = if len > n then hex + " ..." else hex
            let line = sprintf "%s %s+0x%x len=%d %s" op name off len hex
            if line = traceLast then traceRepeat <- traceRepeat + 1
            else
                flushTraceRepeat ()
                if traceCount < opts.TraceLimit then
                    traceLast <- line
                    traceRepeat <- 0
                    traceCount <- traceCount + 1
                    Log.line line

    // ---- BAR layout ----
    let bars: BarInfo[] =
        let fromModel = model.Bars |> List.map (fun b -> b.Index, b) |> Map.ofList
        [| for i in 0 .. 5 do
             let m = Map.tryFind i fromModel
             match opts.BarSizes.[i], m with
             | Some s, Some b when s <> 0UL && s <> b.Size ->
                 Log.line (sprintf "bar%d size 0x%x from command line overrides model size 0x%x" i s b.Size)
                 yield { b with Size = s }
             | Some s, None when s <> 0UL ->
                 yield { Index = i; Size = s; Is64 = false; Prefetchable = false }
             | _, Some b -> yield b
             | _ -> () |]
        |> Array.filter (fun b -> b.Size > 0UL)
    let barKinds: BarKind[] =
        let k = Array.create 6 NoBar
        for b in bars do
            let flags = (if b.Is64 then 0x4u else 0u) ||| (if b.Prefetchable then 0x8u else 0u)
            k.[b.Index] <- Lo(b.Size, flags)
            if b.Is64 && b.Index < 5 then k.[b.Index + 1] <- Hi64 b.Size
        k

    // ---- config space ----
    let wmask = Array.zeroCreate<byte> cfgSize
    do
        wmask.[0x04] <- 0xFFuy
        wmask.[0x05] <- 0x07uy
        wmask.[0x0C] <- 0xFFuy
        wmask.[0x0D] <- 0xFFuy
        wmask.[0x3C] <- 0xFFuy
        for i in 0x40 .. cfgSize - 1 do wmask.[i] <- 0xFFuy
        if opts.PciMsiCap then
            for i in msiCapOff .. msiCapOff + msiCapLen - 1 do wmask.[i] <- 0uy
            wmask.[msiCapOff + 2] <- 0x71uy // MSI enable + multiple message enable
            wmask.[msiCapOff + 4] <- 0xFCuy
            for i in msiCapOff + 5 .. msiCapOff + 0x0D do wmask.[i] <- 0xFFuy

    let inMsiCap off = opts.PciMsiCap && off >= msiCapOff && off < msiCapOff + msiCapLen
    let frontendOwned off = off < 0x40 || inMsiCap off

    let cfgByte off = Marshal.ReadByte(cfg, off)
    let setCfgByte off (v: byte) = Marshal.WriteByte(cfg, off, v)
    let cfgDword off = uint32 (Marshal.ReadInt32(cfg, off))
    let setCfgDword off (v: uint32) = Marshal.WriteInt32(cfg, off, int v)
    let setCfgWord off (v: uint16) = Marshal.WriteInt16(cfg, off, int16 v)

    let fixupBar (i: int) =
        let off = 0x10 + 4 * i
        let v = cfgDword off
        let nv =
            match barKinds.[i] with
            | NoBar -> 0u
            | Lo(size, flags) -> (v &&& uint32 (~~~(size - 1UL)) &&& 0xFFFFFFF0u) ||| flags
            | Hi64 size -> v &&& uint32 (~~~((size - 1UL) >>> 32))
        setCfgDword off nv

    let scratch = ref (Array.zeroCreate<byte> 4096)
    let getScratch n =
        if scratch.Value.Length < n then scratch.Value <- Array.zeroCreate (max n (2 * scratch.Value.Length))
        scratch.Value

    let configRead (buf: nativeint) (count: int) (offset: int) =
        let tmp = getScratch count
        let mutable pos = 0
        while pos < count do
            let off = offset + pos
            let n = min (count - pos) (4 - (off &&& 3))
            if frontendOwned off then
                for j in 0 .. n - 1 do tmp.[pos + j] <- cfgByte (off + j)
            else
                match model.ConfigRead(off, n) with
                | Some v ->
                    for j in 0 .. n - 1 do tmp.[pos + j] <- byte (v >>> (8 * j))
                | None ->
                    for j in 0 .. n - 1 do tmp.[pos + j] <- cfgByte (off + j)
            pos <- pos + n
        Marshal.Copy(tmp, 0, buf, count)
        jsonl |> Option.iter (fun j -> j.Access("cfg_read", VFU_PCI_DEV_CFG_REGION_IDX, uint64 offset, tmp, 0, count))
        traceAccess "read" VFU_PCI_DEV_CFG_REGION_IDX (uint64 offset) tmp 0 count

    let configWrite (buf: nativeint) (count: int) (offset: int) =
        let tmp = getScratch count
        Marshal.Copy(buf, tmp, 0, count)
        jsonl |> Option.iter (fun j -> j.Access("cfg_write", VFU_PCI_DEV_CFG_REGION_IDX, uint64 offset, tmp, 0, count))
        traceAccess "write" VFU_PCI_DEV_CFG_REGION_IDX (uint64 offset) tmp 0 count
        let touchedBars = HashSet<int>()
        for j in 0 .. count - 1 do
            let off = offset + j
            if off >= 0x10 && off < 0x28 then
                setCfgByte off tmp.[j]
                touchedBars.Add((off - 0x10) / 4) |> ignore
            else
                let m = wmask.[off]
                if m <> 0uy then setCfgByte off ((cfgByte off &&& ~~~m) ||| (tmp.[j] &&& m))
        for i in touchedBars do fixupBar i
        // notify the model of every write, in <=4-byte aligned pieces
        let mutable pos = 0
        while pos < count do
            let off = offset + pos
            let n = min (count - pos) (4 - (off &&& 3))
            let mutable v = 0u
            for j in 0 .. n - 1 do v <- v ||| (uint32 tmp.[pos + j] <<< (8 * j))
            model.ConfigWrite(off, n, v)
            pos <- pos + n

    // ---- DMA ----
    let dmaLock = new ReaderWriterLockSlim(LockRecursionPolicy.SupportsRecursion)
    let dmaRegions = List<DmaRegion>()
    let sgSize = lazy (int (dma_sg_size ()))

    let findRegion (addr: uint64) =
        let mutable r = None
        for x in dmaRegions do
            if addr >= x.Iova && addr - x.Iova < x.Size then r <- Some x
        r

    let mutable warnedMsgDma = false
    let mutable slowFails = 0
    let slowFailLog (msg: string) =
        slowFails <- slowFails + 1
        if opts.TraceAccess || slowFails <= 16 then Log.line ("dma " + msg)

    /// Message-based (or fd-based) transfer for regions not mmapped. Caller holds no dmaLock.
    let slowTransfer (isWrite: bool) (iova: uint64) (buf: byte[]) (off: int) (len: int) =
        if not warnedMsgDma then
            warnedMsgDma <- true
            Log.line (sprintf "WARNING: DMA %s iova=0x%x len=0x%x is going through vfio-user messages (range not shared with an fd). Supported mode is guest RAM via memory-backend-memfd,share=on; message DMA is slow and depends on the libvfio-user QEMU-compat patch."
                          (if isWrite then "write" else "read") iova len)
        lock ctxLock (fun () ->
            if ctx = 0n || not connected then false
            else
                let sg = Marshal.AllocHGlobal(sgSize.Value * 4)
                try
                    let prot = if isWrite then PROT_WRITE else PROT_READ
                    let n = vfu_addr_to_sgl (ctx, nativeint iova, unativeint len, sg, 4un, prot)
                    if n <> 1 then
                        slowFailLog (sprintf "vfu_addr_to_sgl(0x%x, %d) = %d errno=%d" iova len n (lastErrno ()))
                        false
                    else
                        let h = GCHandle.Alloc(buf, GCHandleType.Pinned)
                        try
                            let p = h.AddrOfPinnedObject() + nativeint off
                            let rc =
                                if isWrite then vfu_sgl_write (ctx, sg, 1un, p, VFU_SGL_DIRECT_ACCESS)
                                else vfu_sgl_read (ctx, sg, 1un, p, VFU_SGL_DIRECT_ACCESS)
                            if rc <> 0 then
                                slowFailLog (sprintf "vfu_sgl_%s(0x%x, %d) errno=%d" (if isWrite then "write" else "read") iova len (lastErrno ()))
                            rc = 0
                        finally h.Free()
                finally Marshal.FreeHGlobal sg)

    let transfer (isWrite: bool) (iova: uint64) (buf: byte[]) (off: int) (len: int) : bool =
        if len < 0 || off < 0 || off + len > buf.Length then invalidArg "len" "buffer range"
        let mutable cur = iova
        let mutable pos = off
        let mutable remaining = len
        let mutable ok = true
        while ok && remaining > 0 do
            // fast path under the read lock; decide what to do for this chunk
            dmaLock.EnterReadLock()
            let action =
                try
                    match findRegion cur with
                    | None -> None
                    | Some r when isWrite && r.Vaddr <> 0n && not r.Writable -> None
                    | Some r ->
                        let n = int (min (uint64 remaining) (r.Iova + r.Size - cur))
                        if r.Vaddr <> 0n then
                            let p = r.Vaddr + nativeint (cur - r.Iova)
                            if isWrite then Marshal.Copy(buf, pos, p, n) else Marshal.Copy(p, buf, pos, n)
                            Some(n, true)
                        else Some(n, false)
                finally dmaLock.ExitReadLock()
            match action with
            | None -> ok <- false
            | Some(n, true) ->
                cur <- cur + uint64 n; pos <- pos + n; remaining <- remaining - n
            | Some(n, false) ->
                if slowTransfer isWrite cur buf pos n then
                    cur <- cur + uint64 n; pos <- pos + n; remaining <- remaining - n
                else ok <- false
        ok

    let dmaRegister (info: VfuDmaInfo) =
        let r = { Iova = uint64 info.Iova.Base; Size = uint64 info.Iova.Len; Vaddr = info.Vaddr
                  Writable = (int info.Prot &&& PROT_WRITE) <> 0 }
        dmaLock.EnterWriteLock()
        try dmaRegions.Add r finally dmaLock.ExitWriteLock()
        model.DmaMapChanged(r.Iova, r.Size, true)

    let mutable finished = false
    let mutable onTeardown: unit -> unit = ignore
    /// Range of the DMA_UNMAP request being handled (set by the message hook).
    let mutable clientUnmap: (uint64 * uint64) option = None
    let dmaUnregister (info: VfuDmaInfo) =
        let iova = uint64 info.Iova.Base
        let size = uint64 info.Iova.Len
        let fromClient =
            match clientUnmap with
            | Some(a, s) -> iova >= a && iova + size <= a + s
            | None -> false
        // libvfio-user drops all mappings when the client disconnects (the
        // Python backend kept its mmaps until _finish). Finish -- final sample,
        // DMA snapshot -- while they are all still readable.
        if not fromClient && not finished then onTeardown ()
        // let the model take a last look before the mapping goes away
        if not finished then model.DmaMapChanged(iova, size, false)
        dmaLock.EnterWriteLock()
        try dmaRegions.RemoveAll(fun r -> r.Iova = iova && r.Size = size) |> ignore
        finally dmaLock.ExitWriteLock()

    // ---- IRQ ----
    let irqQueue = ConcurrentQueue<int>()
    // (index, subindex) pairs with an eventfd, tracked from SET_IRQS (run thread only)
    let irqEventfds = HashSet<struct (int * int)>()
    let mutable irqRaised = 0L
    let mutable irqTriggered = 0L
    let mutable irqNoFd = 0L
    let mutable irqFailed = 0L
    let triggerNow (vector: int) =
        if ctx <> 0n && connected then
            // Like Python: interrupts with no eventfd are dropped silently;
            // MSI preferred, INTx as fallback.
            let index =
                if irqEventfds.Contains(struct (1, vector)) then 1
                elif irqEventfds.Contains(struct (0, vector)) then 0
                else -1
            if index < 0 then irqNoFd <- irqNoFd + 1L
            if index >= 0 then
                let rc = vfu_irq_trigger (ctx, uint32 vector)
                if rc = 0 then irqTriggered <- irqTriggered + 1L else irqFailed <- irqFailed + 1L
                if rc = 0 then
                  for j in Option.toList jsonl do
                    j.Event("irq", [ "index", JInt(int64 index); "vector", JInt(int64 vector) ])
                if opts.TraceAccess then
                    if rc = 0 then Log.line (sprintf "irq-trigger index=%d subindex=%d" index vector)
                    else Log.line (sprintf "irq-trigger failed index=%d subindex=%d errno=%d" index vector (lastErrno ()))
    let wake () =
        if wakeFd >= 0 then
            write (wakeFd, BitConverter.GetBytes(1UL), 8un) |> ignore
    let drainIrqs () =
        let mutable v = 0
        while irqQueue.TryDequeue(&v) do triggerNow v

    // ---- logging from the library ----
    let mutable noFdLogs = 0
    let logCb =
        VfuLogFn(fun _ level msg ->
            let s = Marshal.PtrToStringUTF8 msg
            if not (isNull s) && s.StartsWith "no fd for interrupt" then
                noFdLogs <- noFdLogs + 1
                if noFdLogs <= 3 then Log.line ("libvfio-user: " + s + (if noFdLogs = 3 then " (suppressing further)" else ""))
            else Log.line (sprintf "libvfio-user[%d]: %s" level s))

    // Python-format protocol traces, from the patched libvfio-user request hook.
    let rdU16 (p: nativeint) o = uint16 (Marshal.ReadInt16(p, o))
    let rdU32 (p: nativeint) o = uint32 (Marshal.ReadInt32(p, o))
    let rdU64 (p: nativeint) o = uint64 (Marshal.ReadInt64(p, o))
    let onMessage (cmd: int) (p: nativeint) (len: int) (nfds: int) =
        clientUnmap <- (if cmd = 3 && len >= 24 then Some(rdU64 p 8, rdU64 p 16) else None)
        match cmd with
        | 1 when len >= 4 -> Log.line (sprintf "version %d.%d" (rdU16 p 0) (rdU16 p 2))
        | 2 when len >= 32 ->
            for j in Option.toList jsonl do
                j.Event("dma_map", [ "iova", JUInt(rdU64 p 16); "size", JUInt(rdU64 p 24); "file_offset", JUInt(rdU64 p 8)
                                     "flags", JUInt(uint64 (rdU32 p 4)); "mmap", JBool(nfds > 0) ])
            if opts.TraceAccess then
              Log.line (sprintf "dma-map addr=0x%x size=0x%x off=0x%x flags=0x%x mmap=%s"
                          (rdU64 p 16) (rdU64 p 24) (rdU64 p 8) (rdU32 p 4) (if nfds > 0 then "yes" else "no"))
        | 3 when len >= 24 ->
            for j in Option.toList jsonl do
                j.Event("dma_unmap", [ "iova", JUInt(rdU64 p 8); "size", JUInt(rdU64 p 16) ])
            if opts.TraceAccess then
                Log.line (sprintf "dma-unmap addr=0x%x size=0x%x" (rdU64 p 8) (rdU64 p 16))
        | 7 when len >= 12 && opts.TraceAccess ->
            let index = int (rdU32 p 8)
            let flags, count =
                if index = 0 && opts.IrqIntxCount > 0 then 0x7, opts.IrqIntxCount
                elif index = 1 && opts.IrqMsiCount > 0 then 0x9, opts.IrqMsiCount
                else 0, 0
            Log.line (sprintf "irq-info index=%d flags=0x%x count=%d" index flags count)
        | 8 when len >= 20 ->
            let flags = rdU32 p 4
            let index = int (rdU32 p 8)
            let start = int (rdU32 p 12)
            let count = int (rdU32 p 16)
            if opts.TraceAccess then
                Log.line (sprintf "irq-set index=%d start=%d count=%d flags=0x%x fds=%d" index start count flags nfds)
            let ACTION_TRIGGER = 0x20u
            let DATA_EVENTFD = 0x4u
            if flags &&& ACTION_TRIGGER <> 0u then
                if count = 0 then irqEventfds.RemoveWhere(fun (struct (i, _)) -> i = index) |> ignore
                elif flags &&& DATA_EVENTFD <> 0u then
                    for k in 0 .. count - 1 do
                        // eventfds travel as SCM_RIGHTS; the payload may or may not carry fd slots
                        let fd =
                            if len >= 20 + 4 * (k + 1) then Marshal.ReadInt32(p, 20 + 4 * k)
                            elif k < nfds then 0
                            else -1
                        if fd >= 0 then irqEventfds.Add(struct (index, start + k)) |> ignore
                        else irqEventfds.Remove(struct (index, start + k)) |> ignore
        | _ -> ()
    let msgHook =
        VfuMsgHook(fun _ cmd payload len nfds ->
            try onMessage (int cmd) payload (int len) (int nfds)
            with ex -> Log.line ("message hook failed: " + ex.Message))

    let guard (name: string) (f: unit -> nativeint) : nativeint =
        try f ()
        with ex ->
            Log.line (sprintf "%s callback failed: %s" name (ex.ToString()))
            setErrno EIO
            -1n

    let cfgCb =
        VfuRegionAccessCb(fun _ buf count offset isWrite ->
            guard "config" (fun () ->
                let count = int count
                let offset = int offset
                if offset < 0 || offset + count > cfgSize then
                    setErrno EINVAL
                    -1n
                else
                    if isWrite then configWrite buf count offset else configRead buf count offset
                    nativeint count))

    let barCbs =
        [| for i in 0 .. 5 ->
             VfuRegionAccessCb(fun _ buf count offset isWrite ->
                 guard (sprintf "bar%d" i) (fun () ->
                     let n = int count
                     let barSize = match barKinds.[i] with Lo(sz, _) -> sz | _ -> 0UL
                     if offset < 0L || uint64 offset + uint64 n > barSize then
                         // Python answered out-of-bounds region accesses with EINVAL
                         setErrno EINVAL
                         -1n
                     else
                         let tmp = getScratch n
                         if isWrite then
                             Marshal.Copy(buf, tmp, 0, n)
                             jsonl |> Option.iter (fun j -> j.Access("write", i, uint64 offset, tmp, 0, n))
                             traceAccess "write" i (uint64 offset) tmp 0 n
                             model.BarWrite(i, uint64 offset, tmp, 0, n)
                         else
                             Array.Clear(tmp, 0, n)
                             model.BarRead(i, uint64 offset, tmp, 0, n)
                             jsonl |> Option.iter (fun j -> j.Access("read", i, uint64 offset, tmp, 0, n))
                             traceAccess "read" i (uint64 offset) tmp 0 n
                             Marshal.Copy(tmp, 0, buf, n)
                         nativeint n)) |]

    let dmaRegCb =
        VfuDmaCb(fun _ info ->
            try dmaRegister (Marshal.PtrToStructure<VfuDmaInfo> info)
            with ex -> Log.line ("dma register callback failed: " + ex.ToString()))
    let dmaUnregCb =
        VfuDmaCb(fun _ info ->
            try dmaUnregister (Marshal.PtrToStructure<VfuDmaInfo> info)
            with ex -> Log.line ("dma unregister callback failed: " + ex.ToString()))
    let resetCb =
        VfuResetCb(fun _ t ->
            let name =
                match t with
                | 0 -> "device"
                | 1 -> "lost-connection"
                | 2 -> "pci-flr"
                | _ -> string t
            Log.line (sprintf "reset type=%s" name)
            if t = VFU_RESET_LOST_CONN then connected <- false
            elif t = VFU_RESET_DEVICE || t = VFU_RESET_PCI_FLR then
                if not modelEmitsReset then jsonl |> Option.iter (fun j -> j.Event("reset", []))
                match ext with
                | Some x -> (try x.Reset() with ex -> Log.line ("model Reset failed: " + ex.Message))
                | None -> ()
            0)

    let check (what: string) (rc: int) =
        if rc < 0 then
            let e = lastErrno ()
            failwithf "%s failed: errno=%d (%s)" what e (strerror e)

    /// End of run, exactly once: model.Stop (final sample, PASS/FAIL line),
    /// --dma-snapshot-dir, proof fallback, JSONL finish. Must run while DMA maps are readable.
    let finishOnce () =
        if not finished then
            finished <- true
            flushTraceRepeat ()
            if started then
                started <- false
                try model.Stop() with ex -> Log.line ("model Stop failed: " + ex.ToString())
            match opts.DmaSnapshotDir, ext with
            | Some dir, Some x ->
                try
                    Directory.CreateDirectory dir |> ignore
                    x.DumpSnapshot dir
                with ex -> Log.line ("dma snapshot failed: " + ex.ToString())
            | Some _, None -> Log.line "--dma-snapshot-dir: model does not support snapshots"
            | None, _ -> ()
            let passed = model.Passed
            match opts.Proof with
            | Some p ->
                // The model writes the detailed proof itself; fall back to what the frontend knows.
                let modelWrote = File.Exists p && File.GetLastWriteTimeUtc p >= runStart
                if not modelWrote then
                    let bar0 = if cfg = 0n then 0u else cfgDword 0x10 &&& ~~~0xFu
                    File.WriteAllText(p, sprintf "passed=%d\nbar0=0x%08x\n" (if passed then 1 else 0) bar0)
            | None -> ()
            Log.line (sprintf "frontend done passed=%b irq raised=%d triggered=%d no-eventfd=%d failed=%d"
                          passed irqRaised irqTriggered irqNoFd irqFailed)
            for j in Option.toList jsonl do
                if not modelEmitsFinish then
                    let checksum, samples = defaultArg Log.lastVerdict ("0x00000000", 0L)
                    j.Event("finish", [ "passed", JBool passed; "checksum", JStr checksum; "samples", JInt samples ])
                j.Close()
    do onTeardown <- finishOnce

    let dmaMemory =
        { new IDmaMemory with
            member _.Read(iova, buf, off, len) = transfer false iova buf off len
            member _.Write(iova, buf, off, len) = transfer true iova buf off len }

    let irqSink =
        { new IIrqSink with
            member _.Raise(vector) =
                Interlocked.Increment(&irqRaised) |> ignore
                if Monitor.IsEntered ctxLock then triggerNow vector
                else
                    irqQueue.Enqueue vector
                    wake () }

    member _.Dma = dmaMemory
    member _.Irq = irqSink
    member _.Bars = bars

    /// Current BAR0 config value (address bits), for the proof file.
    member _.ConfigBar0 = if cfg = 0n then 0u else cfgDword 0x10 &&& ~~~0xFu

    member private _.Setup() =
        installResolver ()
        try File.Delete opts.Socket with _ -> ()
        ctx <- vfu_create_ctx (VFU_TRANS_SOCK, opts.Socket, LIBVFIO_USER_FLAG_ATTACH_NB, 0n, VFU_DEV_TYPE_PCI)
        if ctx = 0n then
            let e = lastErrno ()
            failwithf "vfu_create_ctx(%s) failed: errno=%d (%s)" opts.Socket e (strerror e)
        check "vfu_setup_log" (vfu_setup_log (ctx, Marshal.GetFunctionPointerForDelegate logCb, (if debug then LOG_DEBUG else LOG_INFO)))
        vfu_fakegpu_set_msg_hook (ctx, Marshal.GetFunctionPointerForDelegate msgHook)
        let layout = DmaLayout.resolve opts.VfuDmaLayout
        vfu_fakegpu_set_dma_layout (ctx, (if layout = "qemu10" then VFU_FAKEGPU_DMA_LAYOUT_QEMU10 else VFU_FAKEGPU_DMA_LAYOUT_SPEC))
        check "vfu_pci_init" (vfu_pci_init (ctx, VFU_PCI_TYPE_EXPRESS, PCI_HEADER_TYPE_NORMAL, 0))
        let vid = defaultArg opts.Vendor model.VendorId
        let did = defaultArg opts.Device model.DeviceId
        vfu_pci_set_id (ctx, vid, did, vid, did)
        let cc = model.ClassCode
        vfu_pci_set_class (ctx, byte (cc >>> 16), byte (cc >>> 8), byte cc)
        cfg <- vfu_pci_get_config_space ctx
        // Header defaults matching fake_gpu_vfio_user.py _init_config.
        setCfgWord 0x04 0x0006us
        setCfgByte 0x08 1uy
        if opts.IrqIntxCount > 0 then setCfgByte 0x3D 1uy // INTA#
        if opts.PciMsiCap then
            // struct msicap: id=5, next=0, mc.c64=1; library writes it at 0x80 and links cap list
            let cap = Marshal.AllocHGlobal msiCapLen
            try
                for i in 0 .. msiCapLen - 1 do Marshal.WriteByte(cap, i, 0uy)
                Marshal.WriteByte(cap, 0, 0x05uy)
                Marshal.WriteInt16(cap, 2, 0x0080s)
                let pos = vfu_pci_add_capability (ctx, unativeint msiCapOff, 0, cap)
                if pos < 0n then check "vfu_pci_add_capability(MSI)" -1
                elif int pos <> msiCapOff then failwithf "MSI cap placed at 0x%x, wanted 0x%x" pos msiCapOff
            finally Marshal.FreeHGlobal cap
        // Config region: always call back so every write can be forwarded to the model.
        check "vfu_setup_region(cfg)"
            (vfu_setup_region (ctx, VFU_PCI_DEV_CFG_REGION_IDX, unativeint cfgSize, Marshal.GetFunctionPointerForDelegate cfgCb,
                               VFU_REGION_FLAG_RW ||| VFU_REGION_FLAG_ALWAYS_CB, 0n, 0u, -1, 0UL))
        for b in bars do
            if b.Size &&& (b.Size - 1UL) <> 0UL then failwithf "bar%d size 0x%x is not a power of two" b.Index b.Size
            let flags =
                VFU_REGION_FLAG_RW ||| VFU_REGION_FLAG_MEM
                ||| (if b.Is64 then VFU_REGION_FLAG_64_BITS else 0)
                ||| (if b.Prefetchable then VFU_REGION_FLAG_PREFETCH else 0)
            check (sprintf "vfu_setup_region(bar%d)" b.Index)
                (vfu_setup_region (ctx, b.Index, unativeint b.Size, Marshal.GetFunctionPointerForDelegate barCbs.[b.Index],
                                   flags, 0n, 0u, -1, 0UL))
        check "vfu_setup_device_reset_cb" (vfu_setup_device_reset_cb (ctx, Marshal.GetFunctionPointerForDelegate resetCb))
        check "vfu_setup_device_dma"
            (vfu_setup_device_dma (ctx, LIBVFIO_USER_MAX_DMA_REGIONS, Marshal.GetFunctionPointerForDelegate dmaRegCb,
                                   Marshal.GetFunctionPointerForDelegate dmaUnregCb))
        check "vfu_setup_device_nr_irqs(INTx)" (vfu_setup_device_nr_irqs (ctx, VFU_DEV_INTX_IRQ, uint32 opts.IrqIntxCount))
        check "vfu_setup_device_nr_irqs(MSI)" (vfu_setup_device_nr_irqs (ctx, VFU_DEV_MSI_IRQ, uint32 opts.IrqMsiCount))
        check "vfu_realize_ctx" (vfu_realize_ctx ctx)
        // vfu_realize_ctx sets the BAR type bits; make sure our view agrees.
        for i in 0 .. 5 do fixupBar i
        if opts.PciMsiCap then
            setCfgByte 0x34 (byte msiCapOff)
            setCfgWord 0x06 ((uint16 (Marshal.ReadInt16(cfg, 0x06))) ||| 0x10us)
        wakeFd <- eventfd (0u, EFD_NONBLOCK ||| EFD_CLOEXEC)
        if wakeFd < 0 then check "eventfd" -1
        for b in bars do
            Log.line (sprintf "bar%d size=0x%x%s%s" b.Index b.Size (if b.Is64 then " 64bit" else "") (if b.Prefetchable then " prefetch" else ""))

    /// Run until the client disconnects, the timeout expires, or (with --exit-on-pass) the model passes.
    /// Returns the process exit code.
    member this.Run() : int =
        try
            this.Setup()
            model.Attach(dmaMemory, irqSink)
            match ext with
            | Some x when jsonl.IsSome -> x.SetEventSink(jsonl.Value :> IEventSink)
            | _ -> ()
            Log.line (sprintf "listening %s" opts.Socket)
            let timeoutMs = int (opts.Timeout * 1000.0)
            let sw = Diagnostics.Stopwatch.StartNew()
            let pfd = [| PollFd(Fd = 0, Events = POLLIN, REvents = 0s) |]
            let mutable attached = false
            while not attached && sw.ElapsedMilliseconds < int64 timeoutMs do
                let rc = lock ctxLock (fun () -> vfu_attach_ctx ctx)
                if rc = 0 then attached <- true
                else
                    let e = lastErrno ()
                    if e <> EAGAIN then failwithf "vfu_attach_ctx failed: errno=%d (%s)" e (strerror e)
                    pfd.[0].Fd <- vfu_get_poll_fd ctx
                    pfd.[0].REvents <- 0s
                    poll (pfd, 1un, 100) |> ignore
            if not attached then
                Log.line "no client connected before timeout"
                finishOnce ()
                1
            else
                Log.line "client connected"
                connected <- true
                model.Start()
                started <- true
                let deadline = Diagnostics.Stopwatch.StartNew()
                let fds = [| PollFd(Fd = vfu_get_poll_fd ctx, Events = POLLIN, REvents = 0s)
                             PollFd(Fd = wakeFd, Events = POLLIN, REvents = 0s) |]
                let drainBuf = Array.zeroCreate<byte> 8
                let mutable running = true
                while running && deadline.ElapsedMilliseconds < int64 timeoutMs do
                    fds.[0].REvents <- 0s
                    fds.[1].REvents <- 0s
                    let prc = poll (fds, 2un, 100)
                    if debug then Log.line (sprintf "debug poll rc=%d fd=%d rev0=%d rev1=%d" prc fds.[0].Fd fds.[0].REvents fds.[1].REvents)
                    if prc < 0 && lastErrno () <> EINTR then
                        failwithf "poll failed: errno=%d" (lastErrno ())
                    if fds.[1].REvents <> 0s then read (wakeFd, drainBuf, 8un) |> ignore
                    lock ctxLock (fun () ->
                        drainIrqs ()
                        let mutable more = fds.[0].REvents <> 0s
                        while more && running do
                            let rc = vfu_run_ctx ctx
                            if debug then Log.line (sprintf "debug run_ctx rc=%d errno=%d" rc (if rc < 0 then lastErrno () else 0))
                            if rc > 0 then drainIrqs ()
                            elif rc = 0 then more <- false
                            else
                                let e = lastErrno ()
                                if e = EAGAIN || e = EBUSY then more <- false
                                elif e = EINTR then ()
                                elif e = ENOTCONN || e = ECONNRESET then
                                    Log.line "client disconnected"
                                    connected <- false
                                    running <- false
                                else
                                    Log.line (sprintf "vfu_run_ctx failed: errno=%d (%s)" e (strerror e))
                                    connected <- false
                                    running <- false
                        if running && not connected then running <- false)
                    if running && opts.ExitOnPass && model.Passed then
                        Log.line "model passed; exiting (--exit-on-pass)"
                        running <- false
                if running then Log.line (sprintf "timeout after %.1fs" opts.Timeout)
                finishOnce ()
                if model.Passed then 0 else 1
        finally
            this.Destroy()

    member private _.Destroy() =
        lock ctxLock (fun () ->
            connected <- false
            if ctx <> 0n then
                vfu_destroy_ctx ctx
                ctx <- 0n
                cfg <- 0n)
        if wakeFd >= 0 then
            close wakeFd |> ignore
            wakeFd <- -1
        try File.Delete opts.Socket with _ -> ()
        // keep delegates reachable until the context is gone
        GC.KeepAlive(logCb); GC.KeepAlive(cfgCb); GC.KeepAlive(barCbs)
        GC.KeepAlive(dmaRegCb); GC.KeepAlive(dmaUnregCb); GC.KeepAlive(resetCb); GC.KeepAlive(msgHook)
