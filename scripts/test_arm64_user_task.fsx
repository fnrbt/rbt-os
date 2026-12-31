// AArch64 EL0 task work (os/arch/arm64/user_task.fs) and the managed turns around it (user_managed.fs): the client
// and the console service run against the real endpoint and page grant code (os/arch/arm64/endpoint.fs, grant.fs) on
// the host layer's simulated memory (HostMem).
//   dotnet fsi scripts/test_arm64_user_task.fsx
// The assembly entry and bridge, the runtime context checks, the MMU permissions and preemption itself are not
// covered. Both tasks reach the granted page at one kernel address here, so an access without holding the grant
// does not fault.
#load "../tools/hostbuild/layer/HostPrelude.fs" "../os/rc_attrs.fs" "../os/units.fs" "../tools/hostbuild/layer/HostMem.fs" "../tools/hostbuild/layer/VirtualClock.fs" "../tools/hostbuild/layer/HostIrq.fs" "../tools/hostbuild/layer/Raw.fs" "../os/addr.fs" "../os/ipc_scalar.fs" "../os/arch/arm64/endpoint.fs" "../os/arch/arm64/abi.fs" "../os/arch/arm64/grant.fs" "../os/arch/arm64/user_task.fs" "../os/arch/arm64/user_managed.fs"
#load "../os/arch/arm64/user_client.fs" "../os/arch/arm64/user_service.fs"

open System
open System.Collections.Generic
open System.Text
open HostLayer

// Layout, calls and batch size, restated so that a change in the task fails here.
let progress, arg0, arg1, status, word, sender = 8UL, 64UL, 72UL, 80UL, 88UL, 96UL
let grantLength = 168UL // x3 of an acquire
let bootOffset = 0x800UL
let generation, previousA, previousGrant, denied = 104UL, 112UL, 120UL, 128UL
/// Tag, progress, challenge, tickets (A, B, output, foreign A), grant tickets (own, foreign), payload address,
/// payload seed (client only, any value including zero; zero for the service).
let launchOffsets = [ 0UL; progress; 48UL; 16UL; 24UL; 32UL; 40UL; 120UL; 128UL; 136UL; 0xE0UL ]
let privateStart = 56UL // the task owns everything from here on, except the launch fields
let batch = 4096UL
let pageBytes = 4096UL

[<Literal>]
let Fatal = 0UL
[<Literal>]
let Send = 2UL
[<Literal>]
let Recv = 3UL
[<Literal>]
let Close = 4UL
[<Literal>]
let Exit = 5UL
[<Literal>]
let Output = 6UL
[<Literal>]
let Preemptions = 7UL
[<Literal>]
let Publish = 8UL
[<Literal>]
let Acquire = 9UL
[<Literal>]
let Release = 10UL

let ok, badTicket, again, eof = 0UL, uint64 (-9L), uint64 (-11L), uint64 (-32L)

let get (address: uint64) = uint64 (HostMem.read (int64 address) 8)
let set (address: uint64) (value: uint64) = HostMem.write (int64 address) 8 (int64 value)

let mutable checks = 0
let failures = ResizeArray<string>()
let expect name (wanted: 'a) (actual: 'a) =
    checks <- checks + 1
    if actual <> wanted then failures.Add(sprintf "%s: expected %A, got %A" name wanted actual)

// Only this harness links both roles. The actual images each bind a single turn at their entry.
let roleTurn tag = if tag = 1UL then ArmUserClient.turn else ArmUserService.turn

let call name tag data =
    try ArmUserTask.userTask tag data (roleTurn tag)
    with error ->
        failures.Add(sprintf "%s: threw %s" name error.Message)
        UInt64.MaxValue

/// Zeroed memory, as (physical address, kernel address).
let allocate (size: uint64) =
    let physical = HostMem.allocPhys (int64 size)
    let kva = uint64 (HostMem.physToKva physical)
    for offset in 0UL .. 8UL .. size - 8UL do set (kva + offset) 0UL
    uint64 physical, kva

/// The fields the kernel and user_task.S write before the first turn; `rest` starts at ticket A.
let launch (put: uint64 -> uint64 -> unit) tag challenge start rest =
    List.zip launchOffsets ([ tag; start; challenge ] @ rest)
    |> List.iter (fun (offset, value) -> put offset value)
    put (bootOffset + generation) 1UL

/// A zeroed page between two pages filled with a pattern, so that stray writes show.
let guardedPage () =
    let _, first = allocate (3UL * pageBytes)
    let data = first + pageBytes
    for offset in 0UL .. 8UL .. pageBytes - 8UL do
        set (first + offset) (0xA5A5000000000000UL + offset)
        set (data + pageBytes + offset) (0x5A5A000000000000UL + offset)
    data

let makePage tag challenge start rest =
    let data = guardedPage ()
    launch (fun offset value -> set (data + offset) value) tag challenge start rest
    data

let snapshot data =
    [| for address in data - pageBytes .. 8UL .. data + 2UL * pageBytes - 8UL -> address, get address |]

/// The words changed since `before`, as (address, new value).
let changed before data =
    Array.zip before (snapshot data) |> Array.filter (fun (a, b) -> a <> b) |> Array.map snd |> List.ofArray

let times count items = List.concat (List.replicate count items)

// ---- Managed program ----

// Boot fields used from the rendezvous on.
let evidence, phase, rendezvous, bridge, ipcEvidence = 64UL, 72UL, 80UL, 88UL, 96UL
let bridgeAddress = 0x4000010100UL // aligned; never called here

/// The hash of an intact graph, computed independently in 32-bit arithmetic.
let graphHashOf (tag: uint64) (seed: uint32) =
    let hash = Seq.fold (fun hash index -> hash * 33u + (seed + uint32 tag * index)) seed (seq { 1u .. 32u })
    uint64 (if hash = 0u then 1u else hash)

/// The boot info after the second preemption wait, with a stale IPC result. Returns its address.
let makeBoot page tag (seed: uint32) =
    let boot = page + bootOffset
    for offset, value in
        [ 0UL, tag; 8UL, uint64 seed; evidence, graphHashOf tag seed; phase, 2UL; rendezvous, 1UL
          bridge, bridgeAddress; ipcEvidence, 0xBADUL ] do
        set (boot + offset) value
    boot

let managed name action =
    try action ()
    with error ->
        failures.Add(sprintf "%s: threw %s" name error.Message)
        Int64.MinValue

let startIpc name (boot: uint64) =
    managed name (fun () -> ArmUserManaged.startIpc (Addr.kptrOf (int64 boot)))

let managedTurn name (boot: uint64) graph (tag: uint64) (seed: uint32) =
    managed name (fun () -> ArmUserManaged.ipcTurn (Addr.kptrOf (int64 boot)) graph (int64 tag) (int64 seed) (roleTurn tag))

// ---- Independent payload and digest ----

let payloadOf (seed: uint32) =
    seed
    |> Seq.unfold (fun state ->
        let next = 1664525u * state + 1013904223u
        Some(next, next))
    |> Seq.take 1024
    |> Seq.collect (fun word -> [ byte word; byte (word >>> 8); byte (word >>> 16); byte (word >>> 24) ])
    |> Array.ofSeq

/// The multiplicative hash of the little-endian words, XORed with the top ten bits of the last word.
let digestOf (bytes: byte[]) =
    let words =
        Array.chunkBySize 4 bytes
        |> Array.map (fun b -> uint32 b.[0] ||| (uint32 b.[1] <<< 8) ||| (uint32 b.[2] <<< 16) ||| (uint32 b.[3] <<< 24))
    Array.fold (fun hash word -> hash * 33u + word) 5381u words ^^^ (Array.last words >>> 22)

let readPage (page: uint64) = Array.init (int pageBytes) (fun i -> byte (HostMem.read (int64 page + int64 i) 1))
let writePage (page: uint64) (bytes: byte[]) =
    bytes |> Array.iteri (fun i value -> HostMem.write (int64 page + int64 i) 1 (int64 value))

// ---- Client and service over the real endpoints and grant ----

type Task =
    { Tag: uint64
      Page: uint64
      Start: uint64
      Before: (uint64 * uint64)[]
      Boot: uint64
      GraphSeed: uint32
      Graph: ArmUserManaged.Entry[]
      mutable Collected: bool // the host collected while this task was blocked
      mutable Pending: uint64 // a call that is still blocked
      mutable Batches: uint64
      mutable Done: bool }

// Completed calls except preemption queries, as (call, lane, status). Grant calls have no lane and show 0;
// their tickets are checked separately.
let clientCalls =
    List.concat
        [ [ (Recv, 0UL, badTicket); (Output, 2UL, badTicket) ]
          times 8 [ (Send, 0UL, ok) ]
          [ (Close, 0UL, ok); (Send, 0UL, badTicket) ]
          times 8 [ (Send, 1UL, ok) ]
          [ (Acquire, 0UL, badTicket); (Publish, 0UL, ok); (Publish, 0UL, badTicket) ]
          [ (Close, 1UL, ok); (Exit, 0UL, ok) ] ]

// B[0] is taken before A[7] and printed after the end of lane A.
let serviceCalls =
    List.concat
        [ times 7 [ (Recv, 0UL, ok); (Output, 2UL, ok) ]
          [ (Recv, 1UL, ok); (Recv, 0UL, ok); (Output, 2UL, ok); (Recv, 0UL, eof); (Output, 2UL, ok) ]
          times 7 [ (Recv, 1UL, ok); (Output, 2UL, ok) ]
          [ (Recv, 1UL, eof); (Acquire, 0UL, ok) ]
          times 8 [ (Output, 2UL, ok) ]
          [ (Release, 0UL, ok); (Release, 0UL, badTicket); (Exit, 0UL, ok) ] ]

let fresh page tag collections =
    ArmUserManaged.freshLaunch (Addr.kptrOf (int64 (page + bootOffset))) (int64 tag) collections

/// `previous` retains the old pages for inspection only. All launches use the same kernel objects,
/// so fresh tickets must come from advancing generations rather than resetting the host machine.
let exchange endpoints boot (previous: (Task * Task) option) (challenge: uint32) (seed: uint32) (replacement: byte[] option) =
    let label =
        sprintf "challenge %08x, seed %08x%s: %s" challenge seed (if replacement.IsSome then ", replaced page" else "")
    let frame, frameKva = allocate pageBytes
    let payload = guardedPage ()
    let payloadBefore = snapshot payload
    let filled = payloadOf seed
    let shared = defaultArg replacement filled
    expect (label "init") 1UL (ArmEndpoint.init endpoints)
    expect (label "grant init") 1UL (ArmGrant.init boot)
    let ticket tag lane = ArmEndpoint.ticket endpoints tag lane
    let clientGrant, serviceGrant = ArmGrant.ticket boot 1UL, ArmGrant.ticket boot 2UL
    expect (label "grant tickets differ") true (clientGrant <> serviceGrant)
    let makeTask tag taskChallenge taskSeed start graphSeed =
        let own, foreign = if tag = 1UL then clientGrant, serviceGrant else serviceGrant, clientGrant
        let tickets = [ ticket tag 0UL; ticket tag 1UL; ticket 2UL 2UL; ticket (3UL - tag) 0UL; own; foreign ]
        expect (label "tickets issued") false (List.contains 0UL tickets)
        let page = makePage tag taskChallenge 0UL (tickets @ [ payload; taskSeed ])
        let launch = page + bootOffset
        set launch tag
        set (launch + 8UL) (uint64 graphSeed)
        match previous with
        | None -> ()
        | Some (client, service) ->
            let old = if tag = 1UL then client else service
            set (launch + generation) (get (old.Boot + generation) + 1UL)
            set (launch + previousA) (get (old.Page + 16UL))
            set (launch + previousGrant) (get (old.Page + 120UL))
        expect (label "fresh launch") true (fresh page tag 0L)
        // Start the opposite binary with a perfectly valid page and live rights. Its own entry
        // must reject the role before touching managed context, waiting, or making a system call.
        let wrongEntry = if tag = 1UL then ArmUserService.launch else ArmUserClient.launch
        let before = snapshot page
        expect (label "wrong executable") -2L (wrongEntry (Addr.kptrOf (int64 launch)))
        expect (label "wrong executable leaves fresh page intact") [] (changed before page)
        // Exercise a 32-bit carry in the IPC counter independently of clean launch validation.
        set (page + progress) start
        let boot = makeBoot page tag graphSeed
        expect (label "IPC start") 0L (startIpc (label "IPC start") boot)
        expect (label "IPC phase, cleared result") [ 3UL; 0UL ] [ get (boot + phase); get (boot + ipcEvidence) ]
        { Tag = tag; Page = page; Start = start; Before = snapshot page
          Boot = boot; GraphSeed = graphSeed; Graph = ArmUserManaged.buildGraph (int64 tag) (int64 graphSeed)
          Collected = false; Pending = 0UL; Batches = 0UL; Done = false }
    // The client crosses 32 bits in its first batch. As in the kernel, its graph seed is the challenge and the
    // service's is the RAM size.
    let client = makeTask 1UL (uint64 challenge) (uint64 seed) (if previous.IsSome then 0UL else 0xFFFFFF80UL) challenge
    let service = makeTask 2UL 0UL 0UL (if previous.IsSome then 0UL else 1000UL) 0x10000000u
    expect (label "graphs share an object") false
        (obj.ReferenceEquals(client.Graph, service.Graph)
         || Array.exists2 (fun a b -> obj.ReferenceEquals(a, b)) client.Graph service.Graph)
    let console = StringBuilder()
    let trace = ResizeArray<uint64 * uint64 * uint64 * uint64>()
    let grants = ResizeArray<uint64 * uint64 * uint64 * uint64 * uint64>() // tag, call, ticket, length, status
    let releaseToken = ref 0UL
    let probes = ResizeArray<uint64 * uint64 * uint64 * uint64 * uint64>()

    /// Run a task until it blocks or exits. A blocked call is retried without another F# turn.
    let rec advance task fuel =
        if fuel > 0 && not task.Done then
            if task.Pending = 0UL then
                task.Pending <- uint64 (managedTurn (label "turn") task.Boot task.Graph task.Tag task.GraphSeed)
                expect (label "IPC result only at exit")
                    (if task.Pending = Exit then graphHashOf task.Tag task.GraphSeed else 0UL)
                    (get (task.Boot + ipcEvidence))
                if task.Pending = Preemptions then task.Batches <- task.Batches + 1UL
                expect (label "progress") (task.Start + task.Batches * batch * task.Tag) (get (task.Page + progress))
            let op, first, second = task.Pending, get (task.Page + arg0), get (task.Page + arg1)
            let result =
                match op with
                | Send -> ArmEndpoint.send endpoints task.Tag first second
                | Recv -> ArmEndpoint.receive endpoints task.Tag first frame
                | Close -> ArmEndpoint.close endpoints task.Tag first
                | Exit ->
                    expect (label "grant terminate") ok (ArmGrant.terminate boot task.Tag)
                    ArmEndpoint.terminate endpoints task.Tag
                | Publish ->
                    let published = ArmGrant.publish boot task.Tag first second
                    if published = ok then expect (label "payload at publish") filled (readPage payload)
                    published
                | Acquire ->
                    let acquired = ArmGrant.acquire boot task.Tag first frameKva
                    if acquired = ok then
                        releaseToken.Value <- get (frameKva + 8UL)
                        expect (label "granted length") pageBytes (get (frameKva + 24UL))
                        Option.iter (writePage payload) replacement
                    acquired
                | Release -> ArmGrant.release boot task.Tag first
                | Output when ArmEndpoint.authorize endpoints task.Tag first = ok ->
                    console.Append(char second) |> ignore
                    ok
                | Preemptions -> task.Batches - 1UL
                | _ -> badTicket
            let isGrant = op >= Publish && op <= Release
            if previous.IsSome && get (task.Boot + denied) <> 3UL then
                probes.Add(task.Tag, op, first, second, result)
            if isGrant then grants.Add((task.Tag, op, first, (if op = Publish then second else 0UL), result))
            if op <> Preemptions then trace.Add((task.Tag, op, (if isGrant then 0UL else first &&& 0xFFFFUL), result))
            if result <> again then
                let received = (op = Recv || op = Acquire) && result = ok
                if received then expect (label "sender") 1UL (get (frameKva + 16UL))
                set (task.Page + status) result
                set (task.Page + word) (if received then get (frameKva + 8UL) else second)
                set (task.Page + sender) (if received then get (frameKva + 16UL) else 0UL)
                set (task.Page + grantLength) (if received && op = Acquire then get (frameKva + 24UL) else 0UL)
                task.Pending <- 0UL
                task.Done <- op = Exit || op < Send || op > Release
                advance task (fuel - 1)
            elif not task.Collected then
                let collections = GC.CollectionCount GC.MaxGeneration
                GC.Collect()
                task.Collected <- GC.CollectionCount GC.MaxGeneration > collections

    for _ in 1 .. 16 do
        advance service 100
        advance client 100

    let entries = List.ofSeq trace
    let completed tag =
        entries |> List.filter (fun (t, _, _, s) -> t = tag && s <> again) |> List.map (fun (_, op, lane, s) -> op, lane, s)
    let restartCalls a b =
        if previous.IsSome then [ a, 0UL, badTicket; b, 0UL, badTicket ] else []
    expect (label "client calls") (restartCalls Send Publish @ clientCalls) (completed 1UL)
    expect (label "service calls") (restartCalls Recv Acquire @ serviceCalls) (completed 2UL)
    expect (label "service blocks first") (Some(2UL, Recv, 0UL, again))
        (entries |> List.skip (if previous.IsSome then 2 else 0) |> List.tryHead)
    entries
    |> List.filter (fun (_, _, _, s) -> s = again)
    |> List.map (fun (tag, op, lane, _) -> tag, op, lane)
    |> List.distinct
    |> List.sort
    |> expect (label "full and empty lanes")
        [ (1UL, Send, 0UL); (1UL, Send, 1UL); (2UL, Recv, 0UL); (2UL, Recv, 1UL) ]

    let beforeClose = entries |> List.takeWhile (fun (_, op, _, _) -> op <> Close)
    let count entry = beforeClose |> List.filter ((=) entry) |> List.length
    expect (label "words sent on A before its close") 8 (count (1UL, Send, 0UL, ok))
    expect (label "A[7] still queued at close") true (count (2UL, Recv, 0UL, ok) < 8)

    expect (label "release token is new") false (List.contains releaseToken.Value [ 0UL; clientGrant; serviceGrant ])
    let oldGrants =
        match previous with
        | None -> []
        | Some (oldClient, oldService) ->
            let oldReceive = get (oldService.Page + 16UL)
            let oldSend = get (oldClient.Page + 16UL)
            let oldAccept = get (oldService.Page + 120UL)
            let oldPublish = get (oldClient.Page + 120UL)
            expect (label "only retired tickets denied at restart")
                [ 2UL, Recv, oldReceive, 0UL, badTicket; 2UL, Acquire, oldAccept, 0UL, badTicket
                  1UL, Send, oldSend, 0UL, badTicket; 1UL, Publish, oldPublish, pageBytes, badTicket ]
                (List.ofSeq probes)
            [ 2UL, Acquire, oldAccept, 0UL, badTicket; 1UL, Publish, oldPublish, pageBytes, badTicket ]
    expect (label "grant calls")
        (oldGrants @
        [ (1UL, Acquire, serviceGrant, 0UL, badTicket)
          (1UL, Publish, clientGrant, pageBytes, ok)
          (1UL, Publish, clientGrant, pageBytes, badTicket)
          (2UL, Acquire, serviceGrant, 0UL, ok)
          (2UL, Release, releaseToken.Value, 0UL, ok)
          (2UL, Release, releaseToken.Value, 0UL, badTicket) ])
        (List.ofSeq grants)

    let text = console.ToString()
    let split = min 16 text.Length
    expect (label "output") (challenge.ToString("x8") + (~~~challenge).ToString("x8")) (text.Substring(0, split))
    expect (label "digest") ((digestOf shared).ToString("x8")) (text.Substring split)
    expect (label "payload after release") shared (readPage payload)
    changed payloadBefore payload
    |> List.filter (fun (address, _) -> address - payload >= pageBytes)
    |> expect (label "stray writes around the payload") []
    expect (label "final progress") [ client.Start + 12288UL; service.Start + 24576UL ]
        [ get (client.Page + progress); get (service.Page + progress) ]
    for task in [ client; service ] do
        expect (label (sprintf "retired rights denied, tag %d" task.Tag))
            (if previous.IsSome then 3UL else 0UL) (get (task.Boot + denied))
        expect (label (sprintf "collected while blocked, tag %d" task.Tag)) true task.Collected
        expect (label (sprintf "graph hash after IPC, tag %d" task.Tag))
            (graphHashOf task.Tag task.GraphSeed) (get (task.Boot + ipcEvidence))
        changed task.Before task.Page
        |> List.filter (fun (address, _) ->
            let offset = address - task.Page // wraps below the page
            offset <> progress
            && offset <> bootOffset + ipcEvidence
            && offset <> bootOffset + denied
            && (offset < privateStart || offset >= bootOffset || List.contains offset launchOffsets))
        |> expect (label (sprintf "stray writes, tag %d" task.Tag)) []
    client, service

let newSession () =
    HostMem.reset ()
    let endpoints, _ = allocate pageBytes
    let _, boot = allocate pageBytes // ArmGrant takes kernel addresses, ArmEndpoint physical ones
    endpoints, boot

let run challenge seed replacement =
    let endpoints, boot = newSession ()
    exchange endpoints boot None challenge seed replacement |> ignore

// No reset between retirement and reissue. In particular the service's graph input stays the
// same, but neither the graph nor its records may be shared between process instances.
let restart () =
    let endpoints, boot = newSession ()
    let oldClient, oldService = exchange endpoints boot None 0x01234567u 0x89ABCDEFu None
    let reissue (oldClient: Task, oldService: Task) challenge seed =
        let clientBefore, serviceBefore = snapshot oldClient.Page, snapshot oldService.Page
        let client, service =
            exchange endpoints boot (Some(oldClient, oldService)) challenge seed None
        for old, next, before in [ oldClient, client, clientBefore; oldService, service, serviceBefore ] do
            expect "no writes to retired page" [] (changed before old.Page)
            expect "new graph and records" false
                (obj.ReferenceEquals(old.Graph, next.Graph)
                 || Array.exists2 (fun a b -> obj.ReferenceEquals(a, b)) old.Graph next.Graph)
        expect "fresh client graph input" false (get (client.Boot + ipcEvidence) = get (oldClient.Boot + ipcEvidence))
        client, service
    let second = reissue (oldClient, oldService) 0x81234567u 0x09ABCDEFu
    reissue second 0x456789ABu 0x01234567u |> ignore

restart ()

// The seed never equals the challenge, so a page generated from the challenge fails. One challenge runs with
// three seeds; its seeds 0 and 0x80000000 differ only in the top bit, which the digest must show.
for challenge, seed in
    [ 1u, 0x13579BDFu
      0x80000000u, 1u
      0x7FFFFFFFu, 0x80000000u
      0xFFFFFFFFu, 0u
      0x01234567u, 0u
      0x01234567u, 0x80000000u
      0x01234567u, 0x2468ACE1u
      0x89ABCDEFu, 0xFFFFFFFFu
      0xF0000000u, 0x7FFFFFFFu ] do
    run challenge seed None

// The multiplicative hash alone ignores the top ten seed bits (its seed factor is a multiple of 1024). Seeds 0
// and 0x80000000 differ in the last word's top bit, which the digest folds into bit 9.
let seedPages = [ 0u; 0x80000000u; 0x2468ACE1u; 0x01234567u ] |> List.map payloadOf
expect "seeds and challenge have distinct pages" 4 (seedPages |> List.distinct |> List.length)
expect "seeds and challenge have distinct digests" 4 (seedPages |> List.map digestOf |> List.distinct |> List.length)
expect "top seed bit shows in the digest" 0x200u (digestOf seedPages.[0] ^^^ digestOf seedPages.[1])

// The digest must come from the page, not from the seed or the challenge.
let arbitrary = Array.init (int pageBytes) (fun i -> byte (i * 151 + (i >>> 8) * 29 + 7))
expect "arbitrary page has its own digest" false (List.contains (digestOf arbitrary) (List.map digestOf seedPages))
run 0x01234567u 0x2468ACE1u (Some arbitrary)

// ---- Rejected tags and pages ----

/// Made-up tickets, a real payload page and a seed that suits the calling tag; call after HostMem.reset.
let fakeTickets tag =
    [ 0x101UL; 0x102UL; 0x103UL; 0x104UL; 0x105UL; 0x106UL; guardedPage (); (if tag = 1UL then 0x2468ACE1UL else 0UL) ]

// The launch record and private sentinel are independently checked at full width. A matching
// header alone cannot turn either image into its peer, even with a plausible seed.
for tag, entry in [ 1UL, ArmUserClient.launch; 2UL, ArmUserService.launch ] do
    HostMem.reset ()
    expect "no launch record" -1L (entry (Addr.kptrOf 0L))
    let page = makePage tag (if tag = 1UL then 5UL else 0UL) 0UL (fakeTickets tag)
    let boot = page + bootOffset
    let peer = 3UL - tag
    for header, sentinel, seed, error in
        [ peer, tag, 5UL, -2L; tag, peer, 5UL, -2L
          tag + 0x100000000UL, tag, 5UL, -2L; tag, tag + 0x100000000UL, 5UL, -2L
          tag, tag, 0UL, -3L; tag, tag, 0x100000000UL, -3L ] do
        set page sentinel
        set boot header
        set (boot + 8UL) seed
        let before = snapshot page
        expect "role/seed mismatch" error (entry (Addr.kptrOf (int64 boot)))
        expect "no state or authority consumed" [] (changed before page)

// A stale launch must be rejected rather than silently cleaned by the application.
for tag in [ 1UL; 2UL ] do
    HostMem.reset ()
    let page = makePage tag (if tag = 1UL then 5UL else 0UL) 0UL (fakeTickets tag)
    let boot = page + bootOffset
    set boot tag
    set (boot + 8UL) 5UL
    expect "initial clean page" true (fresh page tag 0L)
    set (boot + previousA) 0x201UL
    expect "old lane in first launch" false (fresh page tag 0L)
    set (boot + generation) 2UL
    expect "missing previous grant" false (fresh page tag 0L)
    set (boot + previousGrant) 0x205UL
    expect "clean restarted page" true (fresh page tag 0L)
    set (boot + generation) 0x7FFFUL
    expect "last issuable generation" true (fresh page tag 0L)
    expect "heap already collected" false (fresh page tag 1L)
    for address, value in
        [ boot + generation, 0UL; boot + generation, 0x8000UL; boot + generation, 0x100000002UL
          boot + previousA, 0UL; boot + previousA, get (page + 16UL)
          boot + previousGrant, get (page + 120UL); boot + previousGrant, get (boot + previousA)
          boot + denied, 3UL; boot + phase, 3UL; boot + rendezvous, 1UL
          boot + evidence, 42UL; boot + ipcEvidence, 42UL; boot + 24UL, 900UL
          page + progress, 55UL; page + 56UL, 2UL; page + 104UL, 7UL
          page + 144UL, 0x207UL; page + 152UL, 0x1234UL; page + grantLength, pageBytes ] do
        let original = get address
        set address value
        expect (sprintf "stale field at %x" (address - page)) false (fresh page tag 0L)
        expect "stale evidence not overwritten" value (get address)
        set address original

    // Wrong statuses at either step must never let the fresh exchange start.
    for wrong in [ ok; again; eof; uint64 (-1L) ] do
        let before = snapshot page
        for failureAt in 0 .. 1 do
            expect "old lane probe" (if tag = 1UL then Send else Recv) (call "old lane" tag page)
            if failureAt = 1 then
                set (page + status) badTicket
                expect "old grant probe" (if tag = 1UL then Publish else Acquire) (call "old grant" tag page)
            set (page + status) wrong
            expect "unexpected retired ticket response" Fatal (call "rejected" tag page)
            expect "only actual denials recorded" (uint64 failureAt) (get (boot + denied))
            for address, value in before do set address value

// Challenge and seed suit the calling tag, so only the tag or the sentinel can be the reason.
for name, tag, sentinel, challenge in
    [ "tag 0 with matching sentinel", 0UL, 0UL, 0UL
      "tag 0 on task 1's page", 0UL, 1UL, 5UL
      "tag 3 with matching sentinel", 3UL, 3UL, 0UL
      "tag 1 with a high bit, matching sentinel", 0x100000001UL, 0x100000001UL, 5UL
      "largest tag with matching sentinel", UInt64.MaxValue, UInt64.MaxValue, 0UL
      "task 1 on task 2's page", 1UL, 2UL, 5UL
      "task 2 on task 1's page", 2UL, 1UL, 0UL
      "cleared sentinel", 1UL, 0UL, 5UL
      "sentinel equal in the low half only", 1UL, 0x100000001UL, 5UL ] do
    HostMem.reset ()
    let page = makePage sentinel challenge 0UL (fakeTickets tag)
    let before = snapshot page
    expect name Fatal (call name tag page)
    expect (name + " writes") [] (changed before page)

// ---- Rejected call results ----

/// The results of `turn` when each call is answered with the next (status, word, sender, length).
let play (put: uint64 -> uint64 -> unit) (turn: string -> 'result) responses =
    [ yield turn "first turn"
      for result, value, from, length in responses do
          put status result
          put word value
          put sender from
          put grantLength length
          yield turn "later turn" ]

let replay tag challenge responses =
    HostMem.reset ()
    let page = makePage tag challenge 0UL (fakeTickets tag)
    play (fun offset value -> set (page + offset) value) (fun name -> call name tag page) responses

let reply result = result, 0x30UL, 0UL, 0UL
let nibble = ok, 5UL, 1UL, 0UL
let granted = ok, 0x207UL, 1UL, pageBytes

for name, tag, challenge in
    [ "client without a challenge", 1UL, 0UL
      "client challenge above 32 bits", 1UL, 0x100000000UL
      "service with a challenge", 2UL, 1UL ] do
    expect name [ Fatal ] (replay tag challenge [])

expect "largest nibble" [ Recv; Preemptions ] (replay 2UL 0UL [ (ok, 15UL, 1UL, 0UL) ])
for name, (result, value, from) in
    [ "no sender", (ok, 5UL, 0UL)
      "service as sender", (ok, 5UL, 2UL)
      "sender with a high bit", (ok, 5UL, 0x100000001UL)
      "oversized nibble", (ok, 16UL, 1UL)
      "nibble with a high bit", (ok, 0x100000005UL, 1UL)
      "immediate end of lane A", (eof, 5UL, 1UL)
      "receive denied", (badTicket, 5UL, 1UL)
      "receive returned -11", (again, 5UL, 1UL)
      "receive returned 1", (1UL, 5UL, 1UL) ] do
    expect name [ Recv; Fatal ] (replay 2UL 0UL [ (result, value, from, 0UL) ])

// Up to the request for B[0]: seven words received and printed.
let toB0 = [ nibble; reply 2UL ] @ times 6 [ reply ok; nibble ] @ [ reply ok ]
let toB0Calls = [ Recv; Preemptions; Output ] @ times 6 [ Recv; Output ] @ [ Recv ]
let toStaleSend = [ reply 2UL; reply badTicket; reply badTicket ] @ times 9 [ reply ok ]
let toStaleSendCalls = [ Preemptions; Recv; Output ] @ times 8 [ Send ] @ [ Close; Send ]

// Up to the client's acquire with the service's ticket, and up to the service's own acquire.
let toForeignAcquire = toStaleSend @ [ reply badTicket ] @ times 8 [ reply ok ]
let toForeignAcquireCalls = toStaleSendCalls @ times 8 [ Send ] @ [ Acquire ]
let toAcquire =
    toB0 @ [ nibble; nibble; reply ok; reply eof; reply ok ] @ times 7 [ nibble; reply ok ] @ [ reply eof ]
let toAcquireCalls = toB0Calls @ [ Recv; Output; Recv; Output; Recv ] @ times 7 [ Output; Recv ] @ [ Acquire ]
let toRelease = toAcquire @ [ granted ] @ times 8 [ reply ok ]
let toReleaseCalls = toAcquireCalls @ times 8 [ Output ] @ [ Release ]

for name, response in
    [ "acquire without a sender", (ok, 0x207UL, 0UL, pageBytes)
      "acquire from the service", (ok, 0x207UL, 2UL, pageBytes)
      "acquire sender with a high bit", (ok, 0x207UL, 0x100000001UL, pageBytes)
      "acquire without a release token", (ok, 0UL, 1UL, pageBytes)
      "acquire of no bytes", (ok, 0x207UL, 1UL, 0UL)
      "acquire one byte short", (ok, 0x207UL, 1UL, pageBytes - 1UL)
      "acquire of two pages", (ok, 0x207UL, 1UL, 2UL * pageBytes)
      "acquire length with a high bit", (ok, 0x207UL, 1UL, 0x100000000UL + pageBytes)
      "acquire denied", (badTicket, 0x207UL, 1UL, pageBytes)
      "acquire returned 1", (1UL, 0x207UL, 1UL, pageBytes) ] do
    expect name (toAcquireCalls @ [ Fatal ]) (replay 2UL 0UL (toAcquire @ [ response ]))

for name, tag, responses, calls in
    [ "end of lane B before B[0]", 2UL, toB0 @ [ reply eof ], toB0Calls
      "end of lane A before A[7]", 2UL, toB0 @ [ nibble; reply eof ], toB0Calls @ [ Recv ]
      "ninth word on lane A", 2UL, toB0 @ [ nibble; nibble; reply ok; nibble ], toB0Calls @ [ Recv; Output; Recv ]
      "service output denied", 2UL, [ nibble; reply 2UL; reply badTicket ], [ Recv; Preemptions; Output ]
      "service preemption query failed", 2UL, [ nibble; reply (uint64 (-38L)) ], [ Recv; Preemptions ]
      "client preemption query failed", 1UL, [ reply (uint64 (-38L)) ], [ Preemptions ]
      "foreign receive allowed", 1UL, [ reply 2UL; reply ok ], [ Preemptions; Recv ]
      "client output allowed", 1UL, [ reply 2UL; reply badTicket; reply ok ], [ Preemptions; Recv; Output ]
      "client send denied", 1UL, List.take 3 toStaleSend @ [ reply badTicket ], [ Preemptions; Recv; Output; Send ]
      "stale send allowed", 1UL, toStaleSend @ [ reply ok ], toStaleSendCalls
      "foreign acquire allowed", 1UL, toForeignAcquire @ [ granted ], toForeignAcquireCalls
      "publish denied", 1UL, toForeignAcquire @ times 2 [ reply badTicket ], toForeignAcquireCalls @ [ Publish ]
      "stale publish allowed", 1UL, toForeignAcquire @ [ reply badTicket; reply ok; reply ok ],
                             toForeignAcquireCalls @ times 2 [ Publish ]
      "digest output denied", 2UL, toAcquire @ [ granted; reply badTicket ], toAcquireCalls @ [ Output ]
      "release denied", 2UL, toRelease @ [ reply badTicket ], toReleaseCalls
      "stale release allowed", 2UL, toRelease @ times 2 [ reply ok ], toReleaseCalls @ [ Release ] ] do
    expect name (calls @ [ Fatal ]) (replay tag (if tag = 1UL then 5UL else 0UL) responses)

// ---- Managed program: exit only with an intact graph ----

let toClientExit = toForeignAcquire @ [ reply badTicket; reply ok; reply badTicket; reply ok ]
let toClientExitCalls = toForeignAcquireCalls @ [ Publish; Publish; Close ]
let toServiceExit = toRelease @ [ reply ok; reply badTicket ]
let toServiceExitCalls = toReleaseCalls @ [ Release ]

/// The managed turn results, then the IPC result word. `damage` gets the graph and the boot info first.
let replayManaged tag seed responses damage =
    HostMem.reset ()
    let page = makePage tag (if tag = 1UL then 5UL else 0UL) 0UL (fakeTickets tag)
    let boot = makeBoot page tag seed
    expect "managed replay start" 0L (startIpc "managed replay start" boot)
    let graph = ArmUserManaged.buildGraph (int64 tag) (int64 seed)
    damage graph boot
    let results =
        play (fun offset value -> set (page + offset) value) (fun name -> managedTurn name boot graph tag seed) responses
    results, get (boot + ipcEvidence)

let intact (_: ArmUserManaged.Entry[]) (_: uint64) = ()
let graphSeed = 0xFFFFFFF0u // the words wrap at 32 bits

for tag, responses, calls in
    [ 1UL, toClientExit, toClientExitCalls
      2UL, toServiceExit, toServiceExitCalls ] do
    let before = List.map int64 calls
    let hash = graphHashOf tag graphSeed
    expect (sprintf "managed exit, tag %d" tag)
        (before @ [ int64 Exit ], hash) (replayManaged tag graphSeed responses intact)
    for name, damage in
        [ "wrong word in the last entry", fun (graph: ArmUserManaged.Entry[]) (_: uint64) ->
              graph.[31] <- { graph.[31] with ArmUserManaged.Word = graph.[31].Word ^^^ 1L }
          "wrong index in the first entry", fun graph _ -> graph.[0] <- { graph.[0] with ArmUserManaged.Index = 2 }
          "swapped entries", fun graph _ ->
              let first = graph.[0]
              graph.[0] <- graph.[1]
              graph.[1] <- first
          "no recorded hash", fun _ boot -> set (boot + evidence) 0UL
          "other recorded hash", fun _ boot -> set (boot + evidence) (hash ^^^ 1UL)
          "recorded hash with a high bit", fun _ boot -> set (boot + evidence) (hash + 0x100000000UL) ] do
        expect (sprintf "%s, tag %d" name tag)
            (before @ [ -13L ], 0UL) (replayManaged tag graphSeed responses damage)

expect "managed turn without a call" ([ int64 Preemptions; -11L ], 0UL)
    (replayManaged 1UL graphSeed [ reply (uint64 (-38L)) ] intact)

// A refused start leaves the phase and the IPC result alone.
for name, field, value in
    [ "rendezvous 2", rendezvous, 2UL
      "rendezvous with a high bit", rendezvous, 0x100000001UL
      "negative rendezvous", rendezvous, UInt64.MaxValue
      "no bridge", bridge, 0UL
      "bridge off by 1", bridge, bridgeAddress + 1UL
      "bridge off by 2", bridge, bridgeAddress + 2UL ] do
    HostMem.reset ()
    let boot = makeBoot (guardedPage ()) 1UL graphSeed
    set (boot + field) value
    expect name -10L (startIpc name boot)
    expect (name + " writes") [ 2UL; 0xBADUL ] [ get (boot + phase); get (boot + ipcEvidence) ]

// The rendezvous arrives only at the fourth read.
let lateRendezvous () =
    HostMem.reset ()
    let reads = ref 0
    let writes = ResizeArray<int64 * int64>()
    let window =
        { new IIoWindow with
            member _.Read(offset, _) =
                if offset = int64 rendezvous then
                    reads.Value <- reads.Value + 1
                    if reads.Value > 3 then 1L else 0L
                else int64 bridgeAddress
            member _.Write(offset, _, value) = writes.Add((offset, value)) }
    let size = int64 pageBytes
    let boot = uint64 (HostMem.mmioMap (HostMem.addWindow size window) size)
    let result = startIpc "late rendezvous" boot
    result, reads.Value, List.ofSeq writes

expect "late rendezvous" (0L, 4, [ int64 phase, 3L; int64 ipcEvidence, 0L ]) (lateRendezvous ())

// ---- Every progress value is published ----

// A register window in place of the page records each progress store in order.
let published tag challenge start responses =
    HostMem.reset ()
    let fields = Dictionary<int64, uint64>()
    let stores = ResizeArray<int64 * int * uint64>()
    let window =
        { new IIoWindow with
            member _.Read(offset, _) =
                match fields.TryGetValue offset with
                | true, value -> int64 value
                | _ -> 0L
            member _.Write(offset, width, value) =
                fields.[offset] <- uint64 value
                if offset >= 8L && offset < 16L then stores.Add((offset, width, uint64 value)) }
    let size = int64 pageBytes
    let page = uint64 (HostMem.mmioMap (HostMem.addWindow size window) size)
    let put (offset: uint64) (value: uint64) = fields.[int64 offset] <- value
    launch put tag challenge start (fakeTickets tag)
    let calls = play put (fun name -> call name tag page) responses
    calls, List.ofSeq stores

for tag, challenge, start, responses, calls in
    [ 1UL, 5UL, 0UL, [], [ Preemptions ]
      2UL, 0UL, 77UL, [ nibble ], [ Recv; Preemptions ] ] do
    expect (sprintf "stores, tag %d" tag)
        (calls, [ for n in 1UL .. batch -> int64 progress, 8, start + n * tag ])
        (published tag challenge start responses)

// ---- Result ----

if failures.Count > 0 then
    for failure in Seq.truncate 40 failures do eprintfn "FAIL: %s" failure
    eprintfn "%d failures in %d checks" failures.Count checks
    exit 1
printfn "arm64 user task: %d checks passed" checks
