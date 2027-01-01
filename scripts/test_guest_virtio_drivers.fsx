// End-to-end pure-F# verification suite for all 4 guest-side VirtIO 1.2 PCI drivers:
//   - drivers/virtio/virtio_rng.fs      (PCI 0x1AF4:0x1044, Device ID 4, CSPRNG + Device.Message)
//   - drivers/virtio/virtio_balloon.fs  (PCI 0x1AF4:0x1045, Device ID 5, FREE_PAGE_REPORTING + Memory/IMemBudget)
//   - drivers/virtio/virtio_snd.fs      (PCI 0x1AF4:0x1059, Device ID 25, AudioControl + AudioStream)
//   - drivers/virtio/virtio_fs.fs       (PCI 0x1AF4:0x105A, Device ID 26, FUSE 7.31 + DAX SHM + VfsScope)
//
// Run after `dotnet build lib/protocols/Rbt.Contracts.fsproj -c Release`:
//   TMPDIR=/srv/rbt/dev/tmp dotnet fsi --define:HOST_TEST --exec scripts/test_guest_virtio_drivers.fsx

#load "../lib/protocols/Wire.fs"
#load "../lib/protocols/obj/Release/net10.0/Device.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/Memory.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/AudioControl.protocol.g.fs"
#load "../lib/protocols/obj/Release/net10.0/AudioStream.protocol.g.fs"
#load "../lib/storage/VfsScope.fs"
#load "../drivers/virtio/virtio_rng.fs"
#load "../drivers/virtio/virtio_balloon.fs"
#load "../drivers/virtio/virtio_snd.fs"
#load "../drivers/virtio/virtio_fs.fs"

open System
open System.Collections.Generic
open VirtioRng.Transport

let mutable checks = 0

let check name cond =
    checks <- checks + 1
    if not cond then failwithf "FAIL [%s]" name

// ============================================================================
// Pure-F# Off-Heap Buffer Arena + SharedBuffer Registry (with leak tracking)
// ============================================================================

type HostBufArena() =
    let mutable totalAllocs = 0
    let mutable liveCleaners = 0
    let mutable nextSharedHandle = 1
    let sharedMap = Dictionary<int, OwnedBuf>()

    member _.TotalAllocs = totalAllocs
    member _.LiveCleaners = liveCleaners
    member _.SharedCount = sharedMap.Count

    member _.Alloc(size: int) : OwnedBuf =
        let cap = max 1 size
        totalAllocs <- totalAllocs + 1
        System.Threading.Interlocked.Increment(&liveCleaners) |> ignore
        let cleaner = HostCleanerToken(fun () ->
            System.Threading.Interlocked.Decrement(&liveCleaners) |> ignore)
        { Data = Array.zeroCreate<byte> cap
          Capacity = cap
          Cleaner = cleaner }

    member _.ExportShared(buf: OwnedBuf) : Wire.SharedBuffer =
        let h = nextSharedHandle
        nextSharedHandle <- nextSharedHandle + 1
        sharedMap.[h] <- buf
        Wire.wrapBuffer h

    member _.ImportShared(sb: Wire.SharedBuffer) : OwnedBuf option =
        let h = Wire.handle sb
        match sharedMap.TryGetValue(h) with
        | true, b -> Some b
        | false, _ -> None

    member _.ClearSharedRegistry() =
        sharedMap.Clear()

// ============================================================================
// Generic VirtIO 1.2 PCI Split-Queue Host Simulator Harness
// ============================================================================

type SimQueue =
    { mutable Size: int
      mutable NextToken: int
      InFlight: Dictionary<int, BufSeg[]>
      Used: Queue<int * int> }

type VirtioSimDevice =
    { DeviceId: int
      OfferedFeatures: uint64
      Config: byte[]
      ShmWindow: byte[]
      Queues: SimQueue[]
      mutable NegotiatedFeatures: uint64
      mutable DriverOk: bool
      mutable Failed: bool
      mutable ResetCount: int
      mutable ConfigGen: byte
      mutable OnKick: int -> SimQueue -> unit
      mutable OnConfigWrite32: int -> uint32 -> unit
      mutable OnPfnReport: int -> (uint32 * int)[] -> bool }

let readU16 (b: byte[]) off = uint16 b.[off] ||| (uint16 b.[off + 1] <<< 8)
let writeU16 (b: byte[]) off (v: uint16) =
    b.[off] <- byte (v &&& 0xFFus)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFFus)
let readU32 (b: byte[]) off =
    uint32 b.[off] ||| (uint32 b.[off + 1] <<< 8) ||| (uint32 b.[off + 2] <<< 16) ||| (uint32 b.[off + 3] <<< 24)
let writeU32 (b: byte[]) off (v: uint32) =
    b.[off] <- byte (v &&& 0xFFu)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)
let readU64 (b: byte[]) off =
    uint64 (readU32 b off) ||| (uint64 (readU32 b (off + 4)) <<< 32)
let writeU64 (b: byte[]) off (v: uint64) =
    writeU32 b off (uint32 (v &&& 0xFFFFFFFFUL))
    writeU32 b (off + 4) (uint32 (v >>> 32))

let gatherReadSegs (segs: BufSeg[]) : byte[] =
    let out = ResizeArray<byte>()
    for s in segs do
        match s with
        | ReadSeg (buf, off, len) ->
            for i = 0 to len - 1 do out.Add buf.Data.[off + i]
        | WriteSeg _ -> ()
    out.ToArray()

let scatterWriteSegs (segs: BufSeg[]) (payload: byte[]) : int =
    let mutable pos = 0
    for s in segs do
        match s with
        | WriteSeg (buf, off, len) ->
            let take = min len (payload.Length - pos)
            for i = 0 to take - 1 do
                buf.Data.[off + i] <- payload.[pos + i]
            pos <- pos + take
        | ReadSeg _ -> ()
    pos

let createSimDevice (deviceId: int) (offeredFeatures: uint64) (cfgLen: int) (shmLen: int) (numQueues: int) : VirtioSimDevice =
    { DeviceId = deviceId
      OfferedFeatures = offeredFeatures ||| VIRTIO_F_VERSION_1
      Config = Array.zeroCreate<byte> cfgLen
      ShmWindow = Array.zeroCreate<byte> shmLen
      Queues = Array.init numQueues (fun _ -> { Size = 0; NextToken = 1; InFlight = Dictionary(); Used = Queue() })
      NegotiatedFeatures = 0UL
      DriverOk = false
      Failed = false
      ResetCount = 0
      ConfigGen = 0uy
      OnKick = fun _ _ -> ()
      OnConfigWrite32 = fun _ _ -> ()
      OnPfnReport = fun _ _ -> false }

let toTransport (arena: HostBufArena) (sim: VirtioSimDevice) : VirtioTransport =
    let submit q segs =
        if q < 0 || q >= sim.Queues.Length || sim.Queues.[q].Size <= 0 then -1
        else
            let sq = sim.Queues.[q]
            let tok = sq.NextToken
            sq.NextToken <- tok + 1
            sq.InFlight.[tok] <- segs
            tok
    let kick q =
        if q >= 0 && q < sim.Queues.Length then
            sim.OnKick q sim.Queues.[q]
    let pollUsed q =
        if q < 0 || q >= sim.Queues.Length then None
        else
            let sq = sim.Queues.[q]
            if sq.Used.Count = 0 then None
            else
                let (tok, len) = sq.Used.Dequeue()
                sq.InFlight.Remove(tok) |> ignore
                Some (tok, len)
    { DeviceId = sim.DeviceId
      MaxQueues = sim.Queues.Length
      DeviceCfgLen = sim.Config.Length
      ShmLen = int64 sim.ShmWindow.Length
      Reset = fun () ->
          sim.ResetCount <- sim.ResetCount + 1
          sim.DriverOk <- false
          sim.Failed <- false
          sim.NegotiatedFeatures <- 0UL
          for sq in sim.Queues do
              sq.Size <- 0
              sq.InFlight.Clear()
              sq.Used.Clear()
      NegotiateFeatures = fun want ->
          sim.ResetCount <- sim.ResetCount + 1
          let accepted = sim.OfferedFeatures &&& (want ||| VIRTIO_F_VERSION_1)
          if (accepted &&& VIRTIO_F_VERSION_1) = 0UL then
              sim.Failed <- true
              None
          else
              sim.NegotiatedFeatures <- accepted
              Some accepted
      SetupQueue = fun q ->
          if q < 0 || q >= sim.Queues.Length then 0
          else
              sim.Queues.[q].Size <- 64
              64
      SetDriverOk = fun () -> sim.DriverOk <- true
      SetFailed = fun () -> sim.Failed <- true
      ReadConfig8 = fun off -> if off >= 0 && off < sim.Config.Length then sim.Config.[off] else 0uy
      ReadConfig16 = fun off -> if off >= 0 && off + 2 <= sim.Config.Length then readU16 sim.Config off else 0us
      ReadConfig32 = fun off -> if off >= 0 && off + 4 <= sim.Config.Length then readU32 sim.Config off else 0u
      ReadConfig64 = fun off -> if off >= 0 && off + 8 <= sim.Config.Length then readU64 sim.Config off else 0UL
      WriteConfig32 = fun off v ->
          if off >= 0 && off + 4 <= sim.Config.Length then
              writeU32 sim.Config off v
              sim.OnConfigWrite32 off v
      ReadConfigGen = fun () -> sim.ConfigGen
      ReadShm = fun off dst dstOff len ->
          if off < 0L || len < 0 || dstOff < 0 || off + int64 len > int64 sim.ShmWindow.Length ||
             dstOff + len > dst.Length then false
          else
              Array.Copy(sim.ShmWindow, int off, dst, dstOff, len)
              true
      Submit = submit
      Kick = kick
      PollUsed = pollUsed
      Transact = fun q segs _timeout ->
          let tok = submit q segs
          if tok < 0 then None
          else
              kick q
              let mutable found = None
              while Option.isNone found && sim.Queues.[q].Used.Count > 0 do
                  match pollUsed q with
                  | Some (t, l) when t = tok -> found <- Some (t, l)
                  | _ -> ()
              found
      SubmitPfnReport = fun q pfns -> sim.OnPfnReport q pfns
      AllocBuf = fun sz -> Some (arena.Alloc sz)
      ImportShared = fun sb -> arena.ImportShared sb
      ExportShared = fun b -> arena.ExportShared b }

let assertAllQueuesEmpty (label: string) (sim: VirtioSimDevice) =
    for qi = 0 to sim.Queues.Length - 1 do
        check (sprintf "%s q%d no leaked in-flight descs" label qi) (sim.Queues.[qi].InFlight.Count = 0)
        check (sprintf "%s q%d no unconsumed used entries" label qi) (sim.Queues.[qi].Used.Count = 0)

let arena = HostBufArena()

// ============================================================================
// TEST 1: virtio-rng (PCI 0x1AF4:0x1044, Device ID 4)
// ============================================================================
let runRngTests () =
    let sim = createSimDevice VirtioRng.VIRTIO_ID_RNG 0UL 0 0 1
    let mutable hostCtr = 0x9E3779B9u
    let mutable hostBytesDelivered = 0
    sim.OnKick <- fun q sq ->
        check "rng kick on q0" (q = 0)
        let tokens = Seq.toArray sq.InFlight.Keys
        for tok in tokens do
            let segs = sq.InFlight.[tok]
            let mutable total = 0
            for s in segs do
                match s with
                | WriteSeg (buf, off, len) ->
                    for i = 0 to len - 1 do
                        hostCtr <- hostCtr * 1664525u + 1013904223u
                        buf.Data.[off + i] <- byte ((hostCtr >>> 24) &&& 0xFFu)
                    total <- total + len
                | ReadSeg _ -> ()
            hostBytesDelivered <- hostBytesDelivered + total
            sq.Used.Enqueue(tok, total)

    let pool = VirtioRng.createCsprngPool ()
    let preOut = Array.zeroCreate<byte> 32
    check "rng pool fails closed before seeding" (not (VirtioRng.fillRandom pool preOut 0 32))

    let tr = toTransport arena sim
    let dev =
        match VirtioRng.init tr pool with
        | Ok d -> d
        | Err e -> failwithf "rng init failed: %s" e
    check "rng DriverOk set" sim.DriverOk
    check "rng pool seeded on init" pool.Seeded
    check "rng initial 64B seeded" (dev.BytesReceived = 64L && hostBytesDelivered = 64)

    let out1 = Array.zeroCreate<byte> 64
    let out2 = Array.zeroCreate<byte> 64
    check "rng fillRandom #1" (VirtioRng.fillRandom pool out1 0 64)
    check "rng fillRandom #2" (VirtioRng.fillRandom pool out2 0 64)
    check "rng outputs distinct (forward-secrecy ratchet)" (out1 <> out2)
    check "rng output non-zero" (Array.exists (fun b -> b <> 0uy) out1)

    // Speak Rbt.Contracts Device.Message
    let r0 = VirtioRng.handleDeviceFrame dev (Device.MessageCodec.encode (Device.Message.Get 0))
    check "rng Device.Get(0) bytes=64" (Device.MessageCodec.tryDecode r0 = Some (Device.Message.Result (0, 64)))
    let rTx = VirtioRng.handleDeviceFrame dev (Device.MessageCodec.encode (Device.Message.Transfer (0, 128)))
    check "rng Device.Transfer(0, 128)" (Device.MessageCodec.tryDecode rTx = Some (Device.Message.Result (0, 128)))
    let r0b = VirtioRng.handleDeviceFrame dev (Device.MessageCodec.encode (Device.Message.Get 0))
    check "rng Device.Get(0) bytes=192" (Device.MessageCodec.tryDecode r0b = Some (Device.Message.Result (0, 192)))
    let r2 = VirtioRng.handleDeviceFrame dev (Device.MessageCodec.encode (Device.Message.Get 2))
    check "rng Device.Get(2) seeded=1" (Device.MessageCodec.tryDecode r2 = Some (Device.Message.Result (0, 1)))
    let rBad = VirtioRng.handleDeviceFrame dev (Device.MessageCodec.encode (Device.Message.Get 99))
    check "rng Device.Get(99) -> -ENOSYS" (Device.MessageCodec.tryDecode rBad = Some (Device.Message.Result (-38, 0)))

    // Wrong device ID must be rejected
    let wrongSim = createSimDevice 99 0UL 0 0 1
    match VirtioRng.init (toTransport arena wrongSim) (VirtioRng.createCsprngPool ()) with
    | Err _ -> check "rng wrong device id rejected" true
    | Ok _ -> check "rng wrong device id rejected" false

    assertAllQueuesEmpty "virtio-rng" sim

// ============================================================================
// TEST 2: virtio-balloon (PCI 0x1AF4:0x1045, Device ID 5, FREE_PAGE_REPORTING)
// ============================================================================
let runBalloonTests () =
    let feats =
        VirtioBalloon.VIRTIO_BALLOON_F_MUST_TELL_HOST
        ||| VirtioBalloon.VIRTIO_BALLOON_F_STATS_VQ
        ||| VirtioBalloon.VIRTIO_BALLOON_F_DEFLATE_ON_OOM
        ||| VirtioBalloon.VIRTIO_BALLOON_F_FREE_PAGE_REPORTING
    let sim = createSimDevice VirtioBalloon.VIRTIO_ID_BALLOON feats 16 0 4

    // Simulated guest physical page pool (256 free pages: PFN 0x1000..0x10FF)
    let totalGuestPages = 256
    let freeSet = HashSet<uint32>()
    for i = 0 to totalGuestPages - 1 do freeSet.Add(0x1000u + uint32 i) |> ignore
    let hostBallooned = HashSet<uint32>()
    let hostReported = ResizeArray<uint32 * int>()
    let mutable lastStatsCount = 0
    let mutable lastStatsMemFree = 0UL
    let mutable hostDeflateCalls = 0
    let mutable hostMustTellViolation = false

    let pagePool : VirtioBalloon.BalloonPagePool =
        { AllocPage = fun () ->
              if freeSet.Count = 0 then None
              else
                  let pfn = Seq.head freeSet
                  freeSet.Remove(pfn) |> ignore
                  Some (VirtioBalloon.PageFrame pfn)
          FreePage = fun (VirtioBalloon.PageFrame pfn) ->
              // Under MUST_TELL_HOST, guest must NEVER free a page still held by host balloon!
              if hostBallooned.Contains(pfn) then hostMustTellViolation <- true
              freeSet.Add(pfn) |> ignore
          FreePages = fun () -> freeSet.Count
          TotalPages = fun () -> totalGuestPages
          ReserveMinFreePages = 16 }

    sim.OnKick <- fun q sq ->
        let tokens = Seq.toArray sq.InFlight.Keys
        for tok in tokens do
            let segs = sq.InFlight.[tok]
            let data = gatherReadSegs segs
            if q = VirtioBalloon.Q_INFLATE then
                for i = 0 to (data.Length / 4) - 1 do
                    let pfn = readU32 data (i * 4)
                    hostBallooned.Add(pfn) |> ignore
                sq.Used.Enqueue(tok, 0)
            elif q = VirtioBalloon.Q_DEFLATE then
                hostDeflateCalls <- hostDeflateCalls + 1
                for i = 0 to (data.Length / 4) - 1 do
                    let pfn = readU32 data (i * 4)
                    hostBallooned.Remove(pfn) |> ignore
                sq.Used.Enqueue(tok, 0)
            elif q = 2 then // statsq
                lastStatsCount <- data.Length / 10
                for i = 0 to lastStatsCount - 1 do
                    let tag = readU16 data (i * 10)
                    let v = readU64 data (i * 10 + 2)
                    if tag = VirtioBalloon.VIRTIO_BALLOON_S_MEMFREE then
                        lastStatsMemFree <- v
                sq.Used.Enqueue(tok, 0)

    sim.OnPfnReport <- fun q pfns ->
        check "balloon reporting on q3" (q = 3)
        for (pfn, len) in pfns do
            check "balloon reported page isolated (not in freeSet during report)" (not (freeSet.Contains pfn))
            check "balloon reported page size 4096" (len = 4096)
            hostReported.Add(pfn, len)
        true

    let tr = toTransport arena sim
    let dev =
        match VirtioBalloon.init tr pagePool with
        | Ok d -> d
        | Err e -> failwithf "balloon init failed: %s" e

    check "balloon DriverOk" sim.DriverOk
    check "balloon MUST_TELL_HOST negotiated" (VirtioBalloon.hasMustTellHost dev)
    check "balloon STATS_VQ negotiated" (VirtioBalloon.hasStatsVq dev)
    check "balloon DEFLATE_ON_OOM negotiated" (VirtioBalloon.hasDeflateOnOom dev)
    check "balloon FREE_PAGE_REPORTING negotiated" (VirtioBalloon.hasFreePageReporting dev)
    check "balloon reporting_vq idx=3" (dev.ReportingQIdx = 3)

    // Capture Memory.IMemBudget pressure hints emitted to RBT-OS
    let hintsReceived = ResizeArray<Memory.PressureLevel * int64>()
    let guestBudgetSink =
        { new Memory.IMemBudget with
            member _.PressureHint(lvl, bytes) = hintsReceived.Add(lvl, bytes) }

    // 1. Host requests inflate to 40 pages (160 KiB)
    writeU32 sim.Config VirtioBalloon.CFG_NUM_PAGES 40u
    match VirtioBalloon.syncWithHost dev (Some guestBudgetSink) with
    | Ok n -> check "balloon inflated 40 pages" (n = 40)
    | Err e -> failwithf "inflate err: %s" e
    check "balloon actual=40 in config" (readU32 sim.Config VirtioBalloon.CFG_ACTUAL = 40u)
    check "balloon host holds 40 PFNs" (hostBallooned.Count = 40)
    check "balloon guest free pages = 216" (freeSet.Count = 216)
    check "balloon emitted PressureHint to IMemBudget" (hintsReceived.Count = 1 && snd hintsReceived.[0] = 40L * 4096L)

    // 2. Publish stats on statsq
    match VirtioBalloon.publishStats dev with
    | Ok n -> check "balloon stats published 6 entries" (n = 6 && lastStatsCount = 6)
    | Err e -> failwithf "stats err: %s" e
    check "balloon MEMFREE matches 216 pages" (lastStatsMemFree = 216UL * 4096UL)

    // 3. Guest OOM PressureHint via Rbt.Contracts Memory.BudgetRequest -> deflates 10 pages
    let oomFrame =
        Memory.BudgetRequestCodec.encode
            (Memory.BudgetRequest.PressureHint (Memory.PressureLevel.Critical, 10L * 4096L))
    let oomReply = VirtioBalloon.handleBudgetFrame dev oomFrame
    check "balloon OOM PressureHint ack Ok"
        (Memory.BudgetResponseCodec.tryDecode oomReply = Some (Memory.BudgetResponse.Ack Memory.MemoryError.Ok))
    check "balloon deflated 10 pages on OOM -> actual=30" (dev.ActualPages = 30u && hostBallooned.Count = 30)
    check "balloon MUST_TELL_HOST honored (zero violations)" (not hostMustTellViolation && hostDeflateCalls = 1)

    // 4. FREE_PAGE_REPORTING via Memory.BudgetRequest.PressureHint (Nominal, 16 pages)
    let freeBeforeReport = freeSet.Count
    let repFrame =
        Memory.BudgetRequestCodec.encode
            (Memory.BudgetRequest.PressureHint (Memory.PressureLevel.Nominal, 16L * 4096L))
    let repReply = VirtioBalloon.handleBudgetFrame dev repFrame
    check "balloon free-page-reporting ack Ok"
        (Memory.BudgetResponseCodec.tryDecode repReply = Some (Memory.BudgetResponse.Ack Memory.MemoryError.Ok))
    check "balloon reported 16 free pages to host" (hostReported.Count = 16 && dev.TotalReportedPages = 16L)
    check "balloon returned ALL 16 reported pages to guest pool" (freeSet.Count = freeBeforeReport)

    // 5. InspectBudget via Rbt.Contracts Memory.BudgetRequest
    let inspReply =
        VirtioBalloon.handleBudgetFrame dev (Memory.BudgetRequestCodec.encode Memory.BudgetRequest.InspectBudget)
    match Memory.BudgetResponseCodec.tryDecode inspReply with
    | Some (Memory.BudgetResponse.Stats st) ->
        check "balloon InspectBudget LimitBytes reflects 256-30 pages" (st.LimitBytes = 226L * 4096L)
    | other -> failwithf "unexpected InspectBudget reply: %A" other

    // 6. Attenuation check: AllocRegion denied on balloon budget
    let allocReply =
        VirtioBalloon.handleBudgetFrame
            dev
            (Memory.BudgetRequestCodec.encode
                (Memory.BudgetRequest.AllocRegion (4096L, Memory.AccessRights.ReadWrite, Memory.CacheAttr.WriteBack)))
    check "balloon denies AllocRegion (attenuated)"
        (Memory.BudgetResponseCodec.tryDecode allocReply = Some (Memory.BudgetResponse.Ack Memory.MemoryError.Denied))

    // 7. Host deflates remaining 30 pages back to 0
    writeU32 sim.Config VirtioBalloon.CFG_NUM_PAGES 0u
    match VirtioBalloon.syncWithHost dev (Some guestBudgetSink) with
    | Ok n -> check "balloon deflated remaining 30 pages" (n = -30)
    | Err e -> failwithf "deflate err: %s" e
    check "balloon 100% page conservation" (freeSet.Count = totalGuestPages && hostBallooned.Count = 0 && dev.ActualPages = 0u)
    check "balloon MUST_TELL_HOST still zero violations" (not hostMustTellViolation)

    assertAllQueuesEmpty "virtio-balloon" sim

// ============================================================================
// TEST 3: virtio-snd (PCI 0x1AF4:0x1059, Device ID 25, AudioControl+AudioStream)
// ============================================================================
let runSndTests () =
    let sim = createSimDevice VirtioSnd.VIRTIO_ID_SND 0UL 12 0 4
    // 2 jacks, 2 streams (0=playback, 1=capture), 0 chmaps
    writeU32 sim.Config VirtioSnd.CFG_JACKS 2u
    writeU32 sim.Config VirtioSnd.CFG_STREAMS 2u
    writeU32 sim.Config VirtioSnd.CFG_CHMAPS 0u

    let streamPhase = [| 0; 0 |] // 0=idle, 1=params, 2=prepared, 3=running
    let playedBytes = ResizeArray<byte>()
    let capturePattern = Array.init 1920 (fun i -> byte ((i * 7 + 13) &&& 0xFF))
    let mutable ctlCommands = 0

    sim.OnKick <- fun q sq ->
        if q = VirtioSnd.Q_EVENT then
            () // keep event buffers queued until host injects events
        else
            let tokens = Seq.toArray sq.InFlight.Keys
            for tok in tokens do
                let segs = sq.InFlight.[tok]
                let req = gatherReadSegs segs
                if q = VirtioSnd.Q_CONTROL then
                    ctlCommands <- ctlCommands + 1
                    let code = readU32 req 0
                    if code = VirtioSnd.VIRTIO_SND_R_JACK_INFO then
                        let count = int (readU32 req 8)
                        let resp = Array.zeroCreate<byte> (4 + count * 24)
                        writeU32 resp 0 VirtioSnd.VIRTIO_SND_S_OK
                        for i = 0 to count - 1 do
                            let off = 4 + i * 24
                            writeU32 resp off (uint32 i) // hda_fn_nid
                            resp.[off + 16] <- 1uy       // connected = 1
                        let n = scatterWriteSegs segs resp
                        sq.Used.Enqueue(tok, n)
                    elif code = VirtioSnd.VIRTIO_SND_R_PCM_INFO then
                        let count = int (readU32 req 8)
                        let resp = Array.zeroCreate<byte> (4 + count * 32)
                        writeU32 resp 0 VirtioSnd.VIRTIO_SND_S_OK
                        for i = 0 to count - 1 do
                            let off = 4 + i * 32
                            writeU32 resp off (uint32 i) // hda_fn_nid
                            writeU64 resp (off + 8) ((1UL <<< int VirtioSnd.VIRTIO_SND_PCM_FMT_S16) ||| (1UL <<< int VirtioSnd.VIRTIO_SND_PCM_FMT_FLOAT))
                            writeU64 resp (off + 16) ((1UL <<< int VirtioSnd.VIRTIO_SND_PCM_RATE_44100) ||| (1UL <<< int VirtioSnd.VIRTIO_SND_PCM_RATE_48000))
                            resp.[off + 24] <- if i = 0 then VirtioSnd.VIRTIO_SND_D_OUTPUT else VirtioSnd.VIRTIO_SND_D_INPUT
                            resp.[off + 25] <- 1uy // ch min
                            resp.[off + 26] <- 2uy // ch max
                        let n = scatterWriteSegs segs resp
                        sq.Used.Enqueue(tok, n)
                    elif code = VirtioSnd.VIRTIO_SND_R_PCM_SET_PARAMS then
                        let sid = int (readU32 req 4)
                        let resp = Array.zeroCreate<byte> 4
                        if sid >= 0 && sid < 2 then
                            streamPhase.[sid] <- 1
                            writeU32 resp 0 VirtioSnd.VIRTIO_SND_S_OK
                        else
                            writeU32 resp 0 VirtioSnd.VIRTIO_SND_S_BAD_MSG
                        sq.Used.Enqueue(tok, scatterWriteSegs segs resp)
                    elif code = VirtioSnd.VIRTIO_SND_R_PCM_PREPARE then
                        let sid = int (readU32 req 4)
                        let resp = Array.zeroCreate<byte> 4
                        streamPhase.[sid] <- 2
                        writeU32 resp 0 VirtioSnd.VIRTIO_SND_S_OK
                        sq.Used.Enqueue(tok, scatterWriteSegs segs resp)
                    elif code = VirtioSnd.VIRTIO_SND_R_PCM_START then
                        let sid = int (readU32 req 4)
                        let resp = Array.zeroCreate<byte> 4
                        streamPhase.[sid] <- 3
                        writeU32 resp 0 VirtioSnd.VIRTIO_SND_S_OK
                        sq.Used.Enqueue(tok, scatterWriteSegs segs resp)
                    elif code = VirtioSnd.VIRTIO_SND_R_PCM_STOP then
                        let sid = int (readU32 req 4)
                        let resp = Array.zeroCreate<byte> 4
                        streamPhase.[sid] <- 2
                        writeU32 resp 0 VirtioSnd.VIRTIO_SND_S_OK
                        sq.Used.Enqueue(tok, scatterWriteSegs segs resp)
                    elif code = VirtioSnd.VIRTIO_SND_R_PCM_RELEASE then
                        let sid = int (readU32 req 4)
                        let resp = Array.zeroCreate<byte> 4
                        streamPhase.[sid] <- 1
                        writeU32 resp 0 VirtioSnd.VIRTIO_SND_S_OK
                        sq.Used.Enqueue(tok, scatterWriteSegs segs resp)
                elif q = VirtioSnd.Q_TX then
                    let sid = int (readU32 req 0)
                    let resp = Array.zeroCreate<byte> 8
                    if sid = 0 && streamPhase.[0] = 3 then
                        for i = 4 to req.Length - 1 do playedBytes.Add req.[i]
                        writeU32 resp 0 VirtioSnd.VIRTIO_SND_S_OK
                        writeU32 resp 4 256u // latency bytes
                    else
                        writeU32 resp 0 VirtioSnd.VIRTIO_SND_S_IO_ERR
                    sq.Used.Enqueue(tok, scatterWriteSegs segs resp)
                elif q = VirtioSnd.Q_RX then
                    let sid = int (readU32 req 0)
                    let payload = Array.zeroCreate<byte> (capturePattern.Length + 8)
                    if sid = 1 && streamPhase.[1] = 3 then
                        Array.Copy(capturePattern, 0, payload, 0, capturePattern.Length)
                        writeU32 payload capturePattern.Length VirtioSnd.VIRTIO_SND_S_OK
                        writeU32 payload (capturePattern.Length + 4) 128u
                    else
                        writeU32 payload capturePattern.Length VirtioSnd.VIRTIO_SND_S_IO_ERR
                    sq.Used.Enqueue(tok, scatterWriteSegs segs payload)

    let tr = toTransport arena sim
    let dev =
        match VirtioSnd.init tr with
        | Ok d -> d
        | Err e -> failwithf "snd init failed: %s" e

    check "snd DriverOk" sim.DriverOk
    check "snd discovered 2 jacks, 2 streams" (dev.Jacks.Length = 2 && dev.Streams.Length = 2)
    check "snd default out=0, in=1" (dev.DefaultOutputId = 0 && dev.DefaultInputId = 1)

    // AudioControl: ListEndpoints, SetVolume, ListStreams
    let epFrames = VirtioSnd.handleControlFrame dev (AudioControl.RequestCodec.encode AudioControl.Request.ListEndpoints)
    check "snd ListEndpoints returned 2 endpoints" (epFrames.Length = 2)
    match AudioControl.ResponseCodec.tryDecode epFrames.[0] with
    | Some (AudioControl.Response.Endpoint (0, 2, info, lbl)) ->
        check "snd ep0 is default Speaker output" (info.Id = 0 && info.IsOutput && info.IsDefault && info.Kind = AudioControl.EndpointKind.Speaker)
        match tr.ImportShared lbl with
        | Some b -> check "snd ep0 label UTF-8" (bufReadAscii b 0 (bufCapacity b) = "VirtIO Audio Out 0")
        | None -> check "snd ep0 label SharedBuffer resolvable" false
    | other -> failwithf "unexpected ep0: %A" other

    let volFrames = VirtioSnd.handleControlFrame dev (AudioControl.RequestCodec.encode (AudioControl.Request.SetVolume (0, 750us, false)))
    match AudioControl.ResponseCodec.tryDecode volFrames.[0] with
    | Some (AudioControl.Response.Changed (0, _, AudioControl.JackState.Plugged, 750us, false)) ->
        check "snd SetVolume updated to 750 permille" true
    | other -> failwithf "unexpected SetVolume reply: %A" other

    let badVol = VirtioSnd.handleControlFrame dev (AudioControl.RequestCodec.encode (AudioControl.Request.SetVolume (0, 1500us, false)))
    check "snd SetVolume >1000 denied"
        (AudioControl.ResponseCodec.tryDecode badVol.[0] = Some (AudioControl.Response.Ack AudioControl.ControlError.Denied))

    // Inject jack unplug + XRUN on eventq and verify AudioControl.Response.Changed
    let injectedTokens = HashSet<int>()
    let injectEvent (evType: uint32) (data: uint32) =
        let sq = sim.Queues.[VirtioSnd.Q_EVENT]
        let tok = sq.InFlight.Keys |> Seq.find (fun k -> not (injectedTokens.Contains k))
        injectedTokens.Add tok |> ignore
        let segs = sq.InFlight.[tok]
        let ev = Array.zeroCreate<byte> 8
        writeU32 ev 0 evType
        writeU32 ev 4 data
        let n = scatterWriteSegs segs ev
        sq.Used.Enqueue(tok, n)

    injectEvent VirtioSnd.VIRTIO_SND_EVT_JACK_DISCONNECTED 0u
    injectEvent VirtioSnd.VIRTIO_SND_EVT_PCM_XRUN 0u
    let evFrames = VirtioSnd.pollEvents dev
    check "snd eventq emitted 1 jack Changed frame" (evFrames.Length = 1)
    match AudioControl.ResponseCodec.tryDecode evFrames.[0] with
    | Some (AudioControl.Response.Changed (0, _, AudioControl.JackState.Unplugged, 750us, false)) ->
        check "snd jack 0 now Unplugged" true
    | other -> failwithf "unexpected jack event: %A" other
    check "snd stream 0 xrun recorded" (dev.Streams.[0].Xruns = 1)

    // Re-plug jack 0
    injectEvent VirtioSnd.VIRTIO_SND_EVT_JACK_CONNECTED 0u
    let evFrames2 = VirtioSnd.pollEvents dev
    check "snd jack 0 re-plugged" (evFrames2.Length = 1 && dev.Jacks.[0].Connected)

    // AudioStream Playback (zero-copy over txq)
    let playCap =
        match VirtioSnd.openStream dev 0 with
        | Ok c -> c
        | Err e -> failwithf "open playback stream failed: %s" e
    let ringDummy = tr.ExportShared (arena.Alloc 4096)
    let openPlayRes =
        VirtioSnd.handleStreamFrame
            playCap
            (AudioStream.RequestCodec.encode
                (AudioStream.Request.Open (AudioStream.StreamDir.Playback, 48000, 2uy, AudioStream.PcmFormat.S16Le, ringDummy)))
    check "snd AudioStream Open playback ok" (Option.isNone openPlayRes)
    check "snd AudioStream Start playback ok"
        (Option.isNone (VirtioSnd.handleStreamFrame playCap (AudioStream.RequestCodec.encode AudioStream.Request.Start)))

    let pcmOutBuf = arena.Alloc 1920 // 480 frames * 2ch * 2B
    for i = 0 to 1919 do pcmOutBuf.Data.[i] <- byte ((i * 11 + 5) &&& 0xFF)
    let pcmOutShared = tr.ExportShared pcmOutBuf
    let txEv =
        VirtioSnd.handleStreamFrame
            playCap
            (AudioStream.RequestCodec.encode (AudioStream.Request.SubmitPcm (480, 42, pcmOutShared)))
    match txEv |> Option.bind AudioStream.EventCodec.tryDecode with
    | Some (AudioStream.Event.BufferDone (42, 480, 1)) -> check "snd playback BufferDone(seq=42, frames=480, xruns=1)" true
    | other -> failwithf "unexpected playback event: %A" other
    check "snd playback zero-copy bytes match" (playedBytes.ToArray() = pcmOutBuf.Data)

    let stopEv = VirtioSnd.handleStreamFrame playCap (AudioStream.RequestCodec.encode AudioStream.Request.Stop)
    match stopEv |> Option.bind AudioStream.EventCodec.tryDecode with
    | Some (AudioStream.Event.Closed (AudioStream.StreamError.Ok, 480L)) -> check "snd playback Stop -> Closed(Ok, 480)" true
    | other -> failwithf "unexpected stop event: %A" other

    // AudioStream Capture (zero-copy over rxq) via IAudioStream capability proxy
    let capCap =
        match VirtioSnd.openStream dev 1 with
        | Ok c -> c
        | Err e -> failwithf "open capture stream failed: %s" e
    check "snd capture Open ok"
        (Option.isNone
            (VirtioSnd.handleStreamFrame
                capCap
                (AudioStream.RequestCodec.encode
                    (AudioStream.Request.Open (AudioStream.StreamDir.Capture, 48000, 2uy, AudioStream.PcmFormat.S16Le, ringDummy)))))
    let capEvents = ResizeArray<AudioStream.Event>()
    let capIface =
        VirtioSnd.asAudioStream capCap (fun f ->
            match AudioStream.EventCodec.tryDecode f with
            | Some ev -> capEvents.Add ev
            | None -> ())
    capIface.Start()
    let pcmInBuf = arena.Alloc 1920
    capIface.SubmitPcm(480, 7, tr.ExportShared pcmInBuf)
    check "snd capture BufferDone emitted" (capEvents.Count = 1 && capEvents.[0] = AudioStream.Event.BufferDone (7, 480, 0))
    check "snd capture zero-copy bytes match host mic" (pcmInBuf.Data = capturePattern)
    capIface.Stop()
    check "snd capture Closed emitted" (capEvents.Count = 2 && capEvents.[1] = AudioStream.Event.Closed (AudioStream.StreamError.Ok, 480L))

    // Drain queued event slots on reset check (control/tx/rx must have 0 in-flight!)
    check "snd controlq empty" (sim.Queues.[0].InFlight.Count = 0 && sim.Queues.[0].Used.Count = 0)
    check "snd txq empty" (sim.Queues.[2].InFlight.Count = 0 && sim.Queues.[2].Used.Count = 0)
    check "snd rxq empty" (sim.Queues.[3].InFlight.Count = 0 && sim.Queues.[3].Used.Count = 0)

// ============================================================================
// TEST 4: virtio-fs (PCI 0x1AF4:0x105A, Device ID 26, FUSE 7.31 + DAX + VfsScope)
// ============================================================================
type SimFsNode =
    { NodeId: uint64
      IsDir: bool
      mutable Data: byte[]
      Children: Dictionary<string, uint64>
      mutable Lookups: uint64 }

let runFsTests (enableDax: bool) =
    let shmBytes = if enableDax then 65536 else 0
    let sim = createSimDevice VirtioFs.VIRTIO_ID_FS 0UL 40 shmBytes 2
    let tagStr = if enableDax then "mac-shared-dax" else "linux-shared"
    for i = 0 to tagStr.Length - 1 do sim.Config.[i] <- byte (int tagStr.[i])
    writeU32 sim.Config VirtioFs.CFG_NUM_REQUEST_QUEUES 1u

    let nodes = Dictionary<uint64, SimFsNode>()
    let mutable nextNodeId = 2UL
    let mutable nextFh = 100UL
    let openHandles = Dictionary<uint64, uint64>() // fh -> nodeId
    let mutable daxSetupCount = 0
    let mutable daxRemoveCount = 0
    let mutable forgetsHandled = 0

    let rootNode =
        { NodeId = VirtioFs.FUSE_ROOT_ID
          IsDir = true
          Data = [||]
          Children = Dictionary<string, uint64>()
          Lookups = 1UL }
    nodes.[VirtioFs.FUSE_ROOT_ID] <- rootNode

    // Seed initial host file "/welcome.txt"
    let welcomeBytes = System.Text.Encoding.ASCII.GetBytes("Hello from host macOS/Linux VirtIO-FS!")
    let welcomeNode =
        { NodeId = nextNodeId
          IsDir = false
          Data = welcomeBytes
          Children = Dictionary<string, uint64>()
          Lookups = 0UL }
    nextNodeId <- nextNodeId + 1UL
    nodes.[welcomeNode.NodeId] <- welcomeNode
    rootNode.Children.["welcome.txt"] <- welcomeNode.NodeId

    let encodeOutErr (unique: uint64) (err: int) : byte[] =
        let out = Array.zeroCreate<byte> 16
        writeU32 out 0 16u
        writeU32 out 4 (uint32 err)
        writeU64 out 8 unique
        out

    let encodeOutOk (unique: uint64) (payload: byte[]) : byte[] =
        let out = Array.zeroCreate<byte> (16 + payload.Length)
        writeU32 out 0 (uint32 out.Length)
        writeU32 out 4 0u
        writeU64 out 8 unique
        Array.Copy(payload, 0, out, 16, payload.Length)
        out

    let writeAttr (dst: byte[]) (off: int) (n: SimFsNode) =
        writeU64 dst off n.NodeId
        writeU64 dst (off + 8) (int64 n.Data.Length |> uint64)
        writeU32 dst (off + 52) (if n.IsDir then (0o040000u ||| 0o755u) else (0o100000u ||| 0o644u))

    let encodeEntryOut (n: SimFsNode) : byte[] =
        let p = Array.zeroCreate<byte> 128
        writeU64 p 0 n.NodeId
        writeU64 p 8 1UL // generation
        writeAttr p 40 n
        p

    let readCString (buf: byte[]) (start: int) : string =
        let mutable i = start
        while i < buf.Length && buf.[i] <> 0uy do i <- i + 1
        System.Text.Encoding.ASCII.GetString(buf, start, i - start)

    sim.OnKick <- fun q sq ->
        let tokens = Seq.toArray sq.InFlight.Keys
        for tok in tokens do
            let segs = sq.InFlight.[tok]
            let req = gatherReadSegs segs
            let op = readU32 req 4
            let unique = readU64 req 8
            let nodeId = readU64 req 16
            if q = VirtioFs.Q_HIPRIO then
                if op = VirtioFs.FUSE_FORGET then
                    let nlookup = readU64 req 40
                    if nodes.ContainsKey nodeId then
                        let nd = nodes.[nodeId]
                        nd.Lookups <- if nd.Lookups >= nlookup then nd.Lookups - nlookup else 0UL
                    forgetsHandled <- forgetsHandled + 1
                sq.Used.Enqueue(tok, 0)
            else
                let reply =
                    if op = VirtioFs.FUSE_INIT then
                        let p = Array.zeroCreate<byte> 64
                        writeU32 p 0 7u
                        writeU32 p 4 31u
                        writeU32 p 20 32768u // max_write
                        encodeOutOk unique p
                    elif op = VirtioFs.FUSE_GETATTR then
                        match nodes.TryGetValue nodeId with
                        | true, nd ->
                            let p = Array.zeroCreate<byte> 104
                            writeAttr p 16 nd
                            encodeOutOk unique p
                        | false, _ -> encodeOutErr unique -2
                    elif op = VirtioFs.FUSE_LOOKUP then
                        let name = readCString req 40
                        match nodes.TryGetValue nodeId with
                        | true, parent when parent.IsDir ->
                            match parent.Children.TryGetValue name with
                            | true, cid ->
                                let child = nodes.[cid]
                                child.Lookups <- child.Lookups + 1UL
                                encodeOutOk unique (encodeEntryOut child)
                            | false, _ -> encodeOutErr unique -2
                        | _ -> encodeOutErr unique -20
                    elif op = VirtioFs.FUSE_OPEN || op = VirtioFs.FUSE_OPENDIR then
                        let flags = readU32 req 40
                        match nodes.TryGetValue nodeId with
                        | true, nd ->
                            if op = VirtioFs.FUSE_OPEN && (flags &&& 0x200u) <> 0u then
                                nd.Data <- [||]
                            let fh = nextFh
                            nextFh <- nextFh + 1UL
                            openHandles.[fh] <- nodeId
                            let p = Array.zeroCreate<byte> 16
                            writeU64 p 0 fh
                            encodeOutOk unique p
                        | false, _ -> encodeOutErr unique -2
                    elif op = VirtioFs.FUSE_RELEASE || op = VirtioFs.FUSE_RELEASEDIR then
                        let fh = readU64 req 40
                        openHandles.Remove fh |> ignore
                        encodeOutOk unique [||]
                    elif op = VirtioFs.FUSE_CREATE then
                        let name = readCString req (40 + 16)
                        match nodes.TryGetValue nodeId with
                        | true, parent when parent.IsDir ->
                            let child =
                                { NodeId = nextNodeId
                                  IsDir = false
                                  Data = [||]
                                  Children = Dictionary<string, uint64>()
                                  Lookups = 1UL }
                            nextNodeId <- nextNodeId + 1UL
                            nodes.[child.NodeId] <- child
                            parent.Children.[name] <- child.NodeId
                            let fh = nextFh
                            nextFh <- nextFh + 1UL
                            openHandles.[fh] <- child.NodeId
                            let p = Array.zeroCreate<byte> 144
                            Array.Copy(encodeEntryOut child, 0, p, 0, 128)
                            writeU64 p 128 fh
                            encodeOutOk unique p
                        | _ -> encodeOutErr unique -20
                    elif op = VirtioFs.FUSE_MKDIR then
                        let name = readCString req (40 + 8)
                        match nodes.TryGetValue nodeId with
                        | true, parent when parent.IsDir ->
                            if parent.Children.ContainsKey name then encodeOutErr unique -17
                            else
                                let child =
                                    { NodeId = nextNodeId
                                      IsDir = true
                                      Data = [||]
                                      Children = Dictionary<string, uint64>()
                                      Lookups = 1UL }
                                nextNodeId <- nextNodeId + 1UL
                                nodes.[child.NodeId] <- child
                                parent.Children.[name] <- child.NodeId
                                encodeOutOk unique (encodeEntryOut child)
                        | _ -> encodeOutErr unique -20
                    elif op = VirtioFs.FUSE_UNLINK || op = VirtioFs.FUSE_RMDIR then
                        let name = readCString req 40
                        match nodes.TryGetValue nodeId with
                        | true, parent when parent.IsDir ->
                            match parent.Children.TryGetValue name with
                            | true, cid ->
                                let child = nodes.[cid]
                                if op = VirtioFs.FUSE_RMDIR && child.Children.Count > 0 then encodeOutErr unique -39
                                else
                                    parent.Children.Remove name |> ignore
                                    encodeOutOk unique [||]
                            | false, _ -> encodeOutErr unique -2
                        | _ -> encodeOutErr unique -20
                    elif op = VirtioFs.FUSE_READ then
                        let off = int (readU64 req 48)
                        let size = int (readU32 req 56)
                        match nodes.TryGetValue nodeId with
                        | true, nd ->
                            if off >= nd.Data.Length then encodeOutOk unique [||]
                            else
                                let take = min size (nd.Data.Length - off)
                                encodeOutOk unique (Array.sub nd.Data off take)
                        | false, _ -> encodeOutErr unique -2
                    elif op = VirtioFs.FUSE_WRITE then
                        let off = int (readU64 req 48)
                        let size = int (readU32 req 56)
                        match nodes.TryGetValue nodeId with
                        | true, nd ->
                            let need = off + size
                            if need > nd.Data.Length then
                                let grown = Array.zeroCreate<byte> need
                                Array.Copy(nd.Data, 0, grown, 0, nd.Data.Length)
                                nd.Data <- grown
                            Array.Copy(req, 80, nd.Data, off, size)
                            let p = Array.zeroCreate<byte> 8
                            writeU32 p 0 (uint32 size)
                            encodeOutOk unique p
                        | false, _ -> encodeOutErr unique -2
                    elif op = VirtioFs.FUSE_READDIR then
                        let cookie = int (readU64 req 48)
                        match nodes.TryGetValue nodeId with
                        | true, nd when nd.IsDir ->
                            let items = Seq.toArray nd.Children
                            let buf = ResizeArray<byte>()
                            for i = cookie to items.Length - 1 do
                                let kv = items.[i]
                                let child = nodes.[kv.Value]
                                let nameBytes = System.Text.Encoding.ASCII.GetBytes kv.Key
                                let recLen = (24 + nameBytes.Length + 7) &&& ~~~7
                                let ent = Array.zeroCreate<byte> recLen
                                writeU64 ent 0 child.NodeId
                                writeU64 ent 8 (uint64 (i + 1))
                                writeU32 ent 16 (uint32 nameBytes.Length)
                                writeU32 ent 20 (if child.IsDir then 4u else 8u)
                                Array.Copy(nameBytes, 0, ent, 24, nameBytes.Length)
                                buf.AddRange ent
                            encodeOutOk unique (buf.ToArray())
                        | _ -> encodeOutErr unique -20
                    elif op = VirtioFs.FUSE_SETUPMAPPING then
                        if not enableDax then encodeOutErr unique -38
                        else
                            let fileOff = int (readU64 req 48)
                            let mapLen = int (readU64 req 56)
                            let shmOff = int (readU64 req 72)
                            match nodes.TryGetValue nodeId with
                            | true, nd when shmOff + mapLen <= sim.ShmWindow.Length ->
                                Array.Clear(sim.ShmWindow, shmOff, mapLen)
                                if fileOff < nd.Data.Length then
                                    let copyLen = min mapLen (nd.Data.Length - fileOff)
                                    Array.Copy(nd.Data, fileOff, sim.ShmWindow, shmOff, copyLen)
                                daxSetupCount <- daxSetupCount + 1
                                encodeOutOk unique [||]
                            | _ -> encodeOutErr unique -22
                    elif op = VirtioFs.FUSE_REMOVEMAPPING then
                        daxRemoveCount <- daxRemoveCount + 1
                        encodeOutOk unique [||]
                    else
                        encodeOutErr unique -38
                let written = scatterWriteSegs segs reply
                sq.Used.Enqueue(tok, written)

    let tr = toTransport arena sim
    let dev =
        match VirtioFs.init tr with
        | Ok d -> d
        | Err e -> failwithf "virtio-fs init failed: %s" e

    let mode = if enableDax then "dax" else "fuse-read"
    check (mode + ": DriverOk") sim.DriverOk
    check (mode + ": mount tag parsed") (dev.Tag = tagStr)
    check (mode + ": FUSE 7.31 negotiated") (dev.MajorVersion = 7u && dev.MinorVersion = 31u)

    // Mount as a revocable, quota-enforced VfsScope grant!
    let provider, rootGrant =
        match VirtioFs.mountScope dev 101L VfsScope.ReadWrite (1024L * 1024L) 64 with
        | VfsScope.Ok pair -> pair
        | VfsScope.Err e -> failwithf "mountScope failed: %A" e

    // Read pre-existing host file
    match VfsScope.read rootGrant "welcome.txt" with
    | VfsScope.Ok bytes -> check (mode + ": read host welcome.txt") (bytes = welcomeBytes)
    | VfsScope.Err e -> failwithf "read welcome.txt failed: %A" e

    // Range read (exercises DAX SHM when enabled!)
    match VfsScope.readRange rootGrant "welcome.txt" 6L 4 with
    | VfsScope.Ok slice ->
        check (mode + ": readRange 'from'") (System.Text.Encoding.ASCII.GetString slice = "from")
    | VfsScope.Err e -> failwithf "readRange failed: %A" e

    if enableDax then
        check "dax: SETUPMAPPING & REMOVEMAPPING used" (daxSetupCount >= 2 && daxSetupCount = daxRemoveCount && dev.DaxReads >= 2)
    else
        check "fuse-read: DAX not used when ShmLen=0" (daxSetupCount = 0 && dev.DaxReads = 0)

    // Mkdir + Write + List + Stat + Read
    check (mode + ": mkdir docs") (VfsScope.mkdir rootGrant "docs" = VfsScope.Ok ())
    let noteBytes = System.Text.Encoding.ASCII.GetBytes("Pure F# VirtIO-FS over VfsScope!")
    check (mode + ": write docs/note.txt") (VfsScope.write rootGrant "docs/note.txt" noteBytes = VfsScope.Ok ())
    match VfsScope.read rootGrant "docs/note.txt" with
    | VfsScope.Ok got -> check (mode + ": read back docs/note.txt") (got = noteBytes)
    | VfsScope.Err e -> failwithf "read note.txt failed: %A" e

    match VfsScope.list rootGrant "docs" with
    | VfsScope.Ok entries ->
        check (mode + ": list docs has note.txt") (entries.Length = 1 && entries.[0].Name = "note.txt" && entries.[0].Size = int64 noteBytes.Length)
    | VfsScope.Err e -> failwithf "list docs failed: %A" e

    // Narrow to ReadOnly child grant on docs
    let roGrant =
        match VfsScope.narrow rootGrant 202L "docs" VfsScope.ReadOnly 4096L 8 with
        | VfsScope.Ok g -> g
        | VfsScope.Err e -> failwithf "narrow failed: %A" e
    check (mode + ": ro child reads note.txt") (VfsScope.read roGrant "note.txt" = VfsScope.Ok noteBytes)
    check (mode + ": ro child denied write") (VfsScope.write roGrant "evil.txt" [| 1uy |] = VfsScope.Err VfsScope.Denied)
    check (mode + ": ro child path traversal rejected") (VfsScope.read roGrant "../welcome.txt" = VfsScope.Err VfsScope.InvalidPath)

    // Delete file & directory through rootGrant
    check (mode + ": delete docs/note.txt") (VfsScope.delete rootGrant "docs/note.txt" = VfsScope.Ok ())
    check (mode + ": delete docs") (VfsScope.delete rootGrant "docs" = VfsScope.Ok ())

    // Revoke rootGrant -> immediate revocation of both rootGrant and child roGrant!
    VfsScope.revoke rootGrant
    check (mode + ": revoked rootGrant rejected") (VfsScope.read rootGrant "welcome.txt" = VfsScope.Err VfsScope.Revoked)
    check (mode + ": revoked child roGrant rejected") (VfsScope.stat roGrant "" = VfsScope.Err VfsScope.Revoked)
    VfsScope.retire provider

    // Zero-leak verification on FUSE state & queues!
    check (mode + ": FUSE_FORGET sent on hiprio") (forgetsHandled > 0 && dev.ForgetsSent = forgetsHandled)
    check (mode + ": 0 leaked open file handles") (openHandles.Count = 0)
    for kv in nodes do
        if kv.Key > VirtioFs.FUSE_ROOT_ID then
            check (sprintf "%s: node %d lookup refcount == 0" mode kv.Key) (kv.Value.Lookups = 0UL)
    assertAllQueuesEmpty ("virtio-fs-" + mode) sim

// Run all 4 driver suites (including both DAX and non-DAX virtio-fs)
runRngTests ()
runBalloonTests ()
runSndTests ()
runFsTests true
runFsTests false

// Clear SharedBuffer test registry & trigger GC cleaners to verify 0 leaked OwnedBufs!
arena.ClearSharedRegistry()
for _ = 1 to 3 do
    GC.Collect()
    GC.WaitForPendingFinalizers()
    GC.Collect()
check "all cleaner-backed off-heap OwnedBufs reclaimed (0 leaks)" (arena.LiveCleaners = 0 && arena.TotalAllocs > 0)

printfn "PASS: test_guest_virtio_drivers (%d checks, %d off-heap OwnedBufs allocated, %d leaked)" checks arena.TotalAllocs arena.LiveCleaners
