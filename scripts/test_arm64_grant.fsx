// Zero-copy page grant: the AArch64 adapter (os/arch/arm64/grant.fs) on the shared holder rules (os/ipc_scalar.fs).
//   dotnet fsi scripts/test_arm64_grant.fsx
// The production F# runs here one call at a time on simulated memory (HostMem). The boot harness covers
// system calls and page mappings.
#load "../tools/hostbuild/layer/HostPrelude.fs" "../os/rc_attrs.fs" "../os/units.fs" "../tools/hostbuild/layer/HostMem.fs" "../tools/hostbuild/layer/VirtualClock.fs" "../tools/hostbuild/layer/HostIrq.fs" "../tools/hostbuild/layer/Raw.fs" "../os/addr.fs" "../os/ipc_scalar.fs" "../os/arch/arm64/endpoint.fs" "../os/arch/arm64/grant.fs"

open System
open HostLayer

let mutable checks = 0
let failures = ResizeArray<string>()
let check name want got =
    checks <- checks + 1
    if got <> want then failures.Add(sprintf "%s: expected %A, got %A" name want got)
/// Statuses are compared as int64, so an error that is only sign-extended to 32 bits fails.
let status name (want: int64) (got: uint64) = check name want (int64 got)
/// Run one group of checks; a fault in it does not hide the results of the others.
let test name body =
    try body ()
    with error -> failures.Add(sprintf "%s: %s" name (error.ToString()))

let Client = 1UL
let Service = 2UL
let Success = 0L
let Invalid = -9L
let Again = -11L
let Busy = -16L
let BadLength = -22L
let Eof = -32L

// ---- memory: every word the adapter does not own holds a pattern ----

let untouched = 0xA5A5A5A5A5A5A5A5UL
let words (at: uint64) = [ for index in 0 .. 511 -> uint64 (HostMem.read (int64 at + int64 index * 8L) 8) ]
let fill (at: uint64) indexes =
    for index in indexes do HostMem.write (int64 at + int64 index * 8L) 8 (int64 untouched)
let isReserved index = index >= 0x580 / 8 && index < 0x600 / 8

let newBoot () =
    let boot = uint64 (HostMem.physToKva (HostMem.allocPhys 4096L))
    fill boot (Seq.filter (isReserved >> not) [ 0 .. 511 ])
    boot
let framePhys = HostMem.allocPhys 4096L    // unmapped pages on both sides
let frame = uint64 (HostMem.physToKva framePhys)

let changedIn at = [ for index, word in List.indexed (words at) do if word <> untouched then yield index, word ]
let confined name boot =
    check (name + ", outside the reserved bytes") [] [ for index, word in changedIn boot do
                                                         if not (isReserved index) then yield index, word ]
let unchanged name boot action =
    let before = words boot
    action ()
    check (name + ", boot page unchanged") true (before = words boot)

/// Acquire into a frame of old data. Only `writes`, as (word index, value), may change.
let acquireWith name want writes boot tag token =
    fill frame [ 0 .. 511 ]
    status name want (ArmGrant.acquire boot tag token frame)
    check (name + ", frame") writes (changedIn frame)

// ---- every state, reached through the public calls ----

type Stage = Blank | Writable | Published | Acquired | Drained | Abandoned | Retired
let stages = [ Blank; Writable; Published; Acquired; Drained; Abandoned; Retired ]
let length = 1234UL
let owns name want boot = check (name + ", owner") want (ArmGrant.owner boot)
let init name boot = status (name + ": init") 1L (ArmGrant.init boot)

/// Take a writable grant to a later stage.
let advance name stage boot =
    if List.contains stage [ Published; Acquired; Drained ] then
        status (name + ": publish") Success (ArmGrant.publish boot Client (ArmGrant.ticket boot Client) length)
    if stage = Acquired || stage = Drained then
        status (name + ": acquire") Success (ArmGrant.acquire boot Service (ArmGrant.ticket boot Service) frame)
    if stage = Drained then
        status (name + ": release") Success (ArmGrant.release boot Service (ArmGrant.ticket boot Service))
    if stage = Abandoned then status (name + ": client exit") Success (ArmGrant.terminate boot Client)
    if stage = Retired then status (name + ": service exit") Success (ArmGrant.terminate boot Service)
let reach stage =
    let boot = newBoot ()
    if stage <> Blank then
        init "reach" boot
        advance "reach" stage boot
    boot

let ownerAt stage =
    match stage with
    | Writable -> 1UL
    | Published -> 3UL
    | Acquired -> 2UL
    | _ -> 0UL

type Operation = Publish | Acquire | Release
let operations = [ Publish; Acquire; Release ]
let holderOf operation = if operation = Publish then Client else Service
/// The live tokens of a grant, which is drained by collecting them.
let collect boot =
    let publish, accept = ArmGrant.ticket boot Client, ArmGrant.ticket boot Service
    advance "collect" Acquired boot
    let release = ArmGrant.ticket boot Service
    status "collect: release" Success (ArmGrant.release boot Service release)
    function Publish -> publish | Acquire -> accept | Release -> release
/// Tokens depend only on the generation, so these are the ones of every first grant.
let genuine = collect (reach Writable)

let newEndpoint () =
    let page = uint64 (HostMem.allocPhys 4096L)
    status "endpoint init" 1L (ArmEndpoint.init page)
    page
let scalarTokens page =
    [ for tag, lane in [ Client, 0UL; Client, 1UL; Service, 0UL; Service, 1UL; Service, 2UL ] -> ArmEndpoint.ticket page tag lane ]

/// Denied with -9 and no change. The bad length shows that the token is checked first.
let denied name boot operation tag token =
    let name = sprintf "%s: %A, tag 0x%x, token 0x%x" name operation tag token
    unchanged name boot (fun () ->
        match operation with
        | Publish -> status name Invalid (ArmGrant.publish boot tag token 4097UL)
        | Acquire -> acquireWith name Invalid [] boot tag token
        | Release -> status name Invalid (ArmGrant.release boot tag token))

let testTickets () =
    let tokens = List.map genuine operations
    check "tickets: all different" 3 (List.distinct tokens).Length
    for token in tokens do
        check "tickets: generation 1, index 3" 0x10003UL (token &&& 0xFFFFFFFFUL)
        check "tickets: ticket" true (token >>> 32 > 0UL)
    check "tickets: none shared with endpoints" [] (List.filter (fun token -> List.contains token tokens) (scalarTokens (newEndpoint ())))
    for stage in stages do
        let name = sprintf "tickets, %A" stage
        let boot = reach stage
        let service =
            match stage with
            | Writable | Published | Abandoned -> genuine Acquire
            | Acquired -> genuine Release
            | _ -> 0UL
        unchanged name boot (fun () ->
            owns name (ownerAt stage) boot
            check (name + ", generation") (if stage = Blank then 0UL else 1UL) (ArmGrant.generation boot)
            check (name + ", retired") (stage = Drained || stage = Retired) (ArmGrant.isRetired boot)
            check (name + ", client") (if stage = Writable then genuine Publish else 0UL) (ArmGrant.ticket boot Client)
            check (name + ", service") service (ArmGrant.ticket boot Service)
            for tag in [ 0UL; 3UL; 0x100000001UL; 0x100000002UL; UInt64.MaxValue ] do
                check (sprintf "%s, tag 0x%x" name tag) 0UL (ArmGrant.ticket boot tag))
        confined name boot

/// Each operation with its genuine token, at every stage.
let testTransitions () =
    for stage in stages do
        let run operation want after writes =
            let name = sprintf "%A when %A" operation stage
            let boot = reach stage
            let act () =
                match operation with
                | Publish -> status name want (ArmGrant.publish boot Client (genuine Publish) length)
                | Acquire -> acquireWith name want writes boot Service (genuine Acquire)
                | Release -> status name want (ArmGrant.release boot Service (genuine Release))
            if want = Success || want = Eof then act () else unchanged name boot act
            owns name after boot
            confined name boot
            // Nothing succeeds twice.
            if want = Eof || (want = Success && operation <> Acquire) then
                denied (name + ", repeated") boot operation (holderOf operation) (genuine operation)
        let same = ownerAt stage
        if stage = Writable then run Publish Success 3UL [] else run Publish Invalid same []
        match stage with
        | Writable -> run Acquire Again same []
        | Published -> run Acquire Success 2UL [ 1, genuine Release; 2, Client; 3, length ]
        | Acquired -> run Acquire Busy same []
        | Abandoned -> run Acquire Eof 0UL []
        | _ -> run Acquire Invalid same []
        if stage = Acquired then run Release Success 0UL [] else run Release Invalid same []

let testDenials () =
    let foreign = scalarTokens (newEndpoint ())
    for stage in stages do
        let boot = reach stage
        for operation in operations do
            let holder, token = holderOf operation, genuine operation
            let altered = [ for bit in [ 0; 2; 14; 15; 16; 19; 30; 31; 32; 47; 63 ] -> token ^^^ (1UL <<< bit) ]
            let parts = [ 0UL; token &&& 0xFFFFFFFFUL; token &&& 0xFFFFFFFF00000000UL; UInt64.MaxValue ]
            let addresses = [ boot; boot + 0x580UL; frame ]
            for other in List.map genuine operations @ altered @ parts @ addresses @ foreign do
                if other <> token then denied (sprintf "denials, %A" stage) boot operation holder other
            for tag in [ 0UL; 3UL - holder; 3UL; holder ||| 0x100000000UL; holder ||| 0x8000000000000000UL ] do
                denied (sprintf "denials, %A" stage) boot operation tag token

let testLengths () =
    let boot = reach Writable
    for bad in [ 0UL; 4097UL; 0xFFFFFFFFUL; 0x100000001UL; 0x100001000UL; 0x8000000000000001UL; UInt64.MaxValue ] do
        let name = sprintf "length 0x%x" bad
        unchanged name boot (fun () -> status name BadLength (ArmGrant.publish boot Client (genuine Publish) bad))
    // The rejected calls left the grant usable; reuse it for each good length.
    for good in [ 1UL; 4095UL; 4096UL ] do
        let name = sprintf "length %d" good
        status (name + ", publish") Success (ArmGrant.publish boot Client (ArmGrant.ticket boot Client) good)
        let accept = ArmGrant.ticket boot Service
        fill frame [ 0 .. 511 ]
        status (name + ", acquire") Success (ArmGrant.acquire boot Service accept frame)
        let release = ArmGrant.ticket boot Service
        check (name + ", frame") [ 1, release; 2, Client; 3, good ] (changedIn frame)
        status (name + ", release") Success (ArmGrant.release boot Service release)
        init name boot

let testTerminate () =
    for stage in stages do
        let name = sprintf "client exit when %A" stage
        let boot = reach stage
        let exit () = status name Success (ArmGrant.terminate boot Client)
        if stage = Writable then exit () else unchanged name boot exit
        unchanged (name + ", repeated") boot exit
        owns name (if stage = Writable then 0UL else ownerAt stage) boot
        confined name boot
        denied name boot Publish Client (genuine Publish)
        // The service can still finish.
        if stage = Writable then acquireWith (name + ", end") Eof [] boot Service (genuine Acquire)
        if stage = Published then
            acquireWith (name + ", acquire") Success [ 1, genuine Release; 2, Client; 3, length ] boot Service (genuine Acquire)
        if stage = Published || stage = Acquired then
            status (name + ", release") Success (ArmGrant.release boot Service (genuine Release))
        if stage <> Abandoned then init name boot

        let name = sprintf "service exit when %A" stage
        let boot = reach stage
        let exit () = status name Success (ArmGrant.terminate boot Service)
        exit ()
        unchanged (name + ", repeated") boot exit
        owns name 0UL boot
        confined name boot
        for tag in [ Client; Service ] do check (name + ", ticket") 0UL (ArmGrant.ticket boot tag)
        for operation in operations do denied name boot operation (holderOf operation) (genuine operation)
        // A later client exit must not leave an EOF behind.
        unchanged (name + ", then client") boot (fun () -> status name Success (ArmGrant.terminate boot Client))
        init name boot

        let boot = reach stage
        for tag in [ 0UL; 3UL; 0x100000001UL; 0x100000002UL; UInt64.MaxValue ] do
            let name = sprintf "exit when %A, tag 0x%x" stage tag
            unchanged name boot (fun () -> status name Invalid (ArmGrant.terminate boot tag))

let testReinit () =
    for stage in [ Writable; Published; Acquired; Abandoned ] do
        let name = sprintf "init when %A" stage
        let boot = reach stage
        unchanged name boot (fun () -> status name 0L (ArmGrant.init boot))
    let low, high = 0xFFFFFFFFUL, 0xFFFFFFFF00000000UL
    for ending in [ Drained; Retired ] do
        let again () =
            let boot = reach ending
            init "init again" boot
            boot
        let current = collect (again ())
        for stage in [ Writable; Published; Acquired; Drained; Abandoned; Retired ] do
            let name = sprintf "generation 2 after %A, %A" ending stage
            let boot = again ()
            advance name stage boot
            owns name (ownerAt stage) boot
            confined name boot
            for operation in operations do
                let before, now = genuine operation, current operation
                check (name + ", new handle") 0x20003UL (now &&& low)
                check (name + ", new ticket") true ((before &&& high) <> (now &&& high))
                for token in [ before; (before &&& high) ||| (now &&& low); (now &&& high) ||| (before &&& low) ] do
                    denied name boot operation (holderOf operation) token

let testExhaustion () =
    let boot = newBoot ()
    let mutable failed = 0
    let mutable last = 0UL
    for generation in 1 .. 0x7FFF do
        if ArmGrant.init boot <> 1UL then failed <- failed + 1
        let token = ArmGrant.ticket boot Client
        if token <= last then failed <- failed + 1
        last <- token
        if generation < 0x7FFF && ArmGrant.terminate boot Service <> 0UL then failed <- failed + 1
    check "exhaustion: every generation" 0 failed
    check "exhaustion: last handle" 0x7FFF0003UL (last &&& 0xFFFFFFFFUL)
    let final = collect boot    // the last generation still works
    check "exhaustion: frozen generation" 0x7FFFUL (ArmGrant.generation boot)
    check "exhaustion: last grant retired" true (ArmGrant.isRetired boot)
    for _ in 1 .. 2 do
        unchanged "exhaustion" boot (fun () -> status "exhaustion: init" 0L (ArmGrant.init boot))
    owns "exhaustion" 0UL boot
    confined "exhaustion" boot
    for operation in operations do
        for token in [ genuine operation; final operation ] do
            denied "exhaustion" boot operation (holderOf operation) token

/// Scalar endpoints and grants work side by side and refuse each other's tokens.
let testScalar () =
    let page = newEndpoint ()
    let pageAt = uint64 (HostMem.physToKva (int64 page))
    for stage in stages do
        let name = sprintf "scalar IPC, %A" stage
        let before = words pageAt
        let boot = reach stage
        check (name + ", endpoint page unchanged") true (before = words pageAt)
        unchanged name boot (fun () ->
            for lane in [ 0UL; 1UL ] do
                let word = 40UL + lane
                status (name + ", send") Success (ArmEndpoint.send page Client (ArmEndpoint.ticket page Client lane) word)
                fill frame [ 0 .. 511 ]
                status (name + ", receive") Success
                    (ArmEndpoint.receive page Service (ArmEndpoint.ticket page Service lane) (uint64 framePhys))
                check (name + ", frame") [ 1, word; 2, Client ] (changedIn frame)
            status (name + ", output") Success (ArmEndpoint.authorize page Service (ArmEndpoint.ticket page Service 2UL)))
    for token in List.map genuine operations do
        status "grant token, send" Invalid (ArmEndpoint.send page Client token 5UL)
        status "grant token, close" Invalid (ArmEndpoint.close page Client token)
        status "grant token, receive" Invalid (ArmEndpoint.receive page Service token (uint64 framePhys))
        status "grant token, output" -1L (ArmEndpoint.authorize page Service token)

/// Both tasks exit on the same wiring. Outstanding acquires and receives must see the client's death
/// exactly once. Reusing the same pages must neither replay that EOF nor accept the previous rights.
let testRestart () =
    let name = "client exit and restart"
    let page, boot = newEndpoint (), reach Writable
    let receive = ArmEndpoint.ticket page Service 0UL
    let accept = ArmGrant.ticket boot Service
    let retry want =
        fill frame [ 0 .. 511 ]
        status (name + ": receive") want (ArmEndpoint.receive page Service receive (uint64 framePhys))
        check (name + ": receive frame") [] (changedIn frame)
        acquireWith (name + ": acquire") want [] boot Service accept
    retry Again
    status (name + ": close sends") Success (ArmEndpoint.terminate page Client)
    status (name + ": revoke grant") Success (ArmGrant.terminate boot Client)
    check (name + ": pending grant EOF") false (ArmGrant.isRetired boot)
    retry Eof
    check (name + ": consumed grant EOF") true (ArmGrant.isRetired boot)
    check (name + ": other rights live") false (ArmEndpoint.isRetired page)
    retry Invalid
    status (name + ": close service") Success (ArmEndpoint.terminate page Service)
    status (name + ": release service") Success (ArmGrant.terminate boot Service)
    check (name + ": endpoint retired") true (ArmEndpoint.isRetired page)
    check (name + ": grant retired") true (ArmGrant.isRetired boot)
    check (name + ": same epoch") (ArmEndpoint.generation page) (ArmGrant.generation boot)
    status (name + ": reopen") 1L (ArmEndpoint.init page)
    init name boot
    retry Invalid
    check (name + ": new epoch") 2UL (ArmGrant.generation boot)
    check (name + ": grant live") false (ArmGrant.isRetired boot)
    acquireWith (name + ": new grant") Again [] boot Service (ArmGrant.ticket boot Service)
    status (name + ": new receive") Again (ArmEndpoint.receive page Service (ArmEndpoint.ticket page Service 0UL) (uint64 framePhys))

test "tickets" testTickets
test "transitions" testTransitions
test "denials" testDenials
test "lengths" testLengths
test "terminate" testTerminate
test "init again" testReinit
test "exhaustion" testExhaustion
test "scalar IPC" testScalar
test "restart" testRestart

if failures.Count > 0 then
    for failure in Seq.truncate 40 failures do eprintfn "FAIL: %s" failure
    eprintfn "%d failures in %d checks" failures.Count checks
    exit 1
printfn "arm64 grant: %d checks passed" checks
