// dotnet fsi --define:HOST_TEST user/win/resources/NtResourcesTests.fsx
// Runs NtResources.fs against host pages. Freed pages fault on any access.
#load "NtResources.fs"

open System.Collections.Generic
open NtResources
open NtResources.HostPages

let mutable checks = 0
let equal label (actual: 'T) (expected: 'T) =
    checks <- checks + 1
    if actual <> expected then failwithf "%s: got %A, expected %A" label actual expected

let none = { Pad = None; Shell = None; Print = None; Trust = None; Web = None }

/// A provider that counts its calls and closes; Reply op page length does the work.
type Recorder(name: string, log: List<string>) =
    member val Calls = 0 with get, set
    member val Closes = 0 with get, set
    member val Reply : int64 -> KPtr -> int64 -> int64 = (fun _ _ _ -> 0L) with get, set
    member val OnClose : unit -> unit = ignore with get, set
    member this.Provider =
        { Call = fun op page length ->
            this.Calls <- this.Calls + 1
            this.Reply op page length
          Close = fun () ->
            this.Closes <- this.Closes + 1
            log.Add name
            this.OnClose () }

/// Guest memory and the pager's two copies.
type Guest(memory: byte[]) =
    member val Captures = 0 with get, set
    member val Published = List<int64>()
    member val CaptureOk = true with get, set
    member val PublishOk = true with get, set
    member _.Memory = memory
    member this.Capture (page: KPtr) =
        this.Captures <- this.Captures + 1
        for i = 0 to memory.Length - 1 do kWr8 page (i * 1<bytes>) (int memory.[i])
        this.CaptureOk
    member this.Publish (page: KPtr) (count: int64) =
        this.Published.Add count
        if this.PublishOk then
            for i = 0 to int count - 1 do memory.[i] <- byte (kRd8 page (i * 1<bytes>))
        this.PublishOk
    member this.Call grant owner service op =
        dispatch grant owner service op (int64 memory.Length) this.Capture this.Publish
    member this.Untouched = this.Captures = 0 && this.Published.Count = 0

let guest (length: int) = Guest(Array.init length (fun i -> byte (i + 1)))
let increment (_: int64) (page: KPtr) (length: int64) =
    for i = 0 to int length - 1 do
        kWr8 page (i * 1<bytes>) (kRd8 page (i * 1<bytes>) + 1)
    length
/// Providers closed so far. Their order is not part of the contract.
let closed (log: List<string>) = List.sort (List.ofSeq log)

// ---- binding ------------------------------------------------------------------
let binding () =
    let grant = create none
    equal "zero owner" (bind grant 0) false
    equal "negative owner" (bind grant -1) false
    equal "first bind" (bind grant 7) true
    equal "same owner again" (bind grant 7) false
    equal "other owner" (bind grant 8) false
    revoke grant
    equal "bind after revoke" (bind grant 7) false
    let unbound = create none
    revoke unbound
    equal "bind revoked unbound" (bind unbound 7) false

// ---- routing and denial ---------------------------------------------------------
let routing () =
    let log = List<string>()
    let r = [| for n in [ "pad"; "shell"; "print"; "trust"; "web" ] -> Recorder(n, log) |]
    let all =
        { Pad = Some r.[0].Provider; Shell = Some r.[1].Provider; Print = Some r.[2].Provider
          Trust = Some r.[3].Provider; Web = Some r.[4].Provider }
    let grant = create all
    let before = allocations

    // Every denial leaves the guest, the providers and the allocator alone.
    let denied label owner service =
        let g = guest 4
        let calls = r |> Array.sumBy (fun p -> p.Calls)
        equal label (g.Call grant owner service 1L) resDenied
        equal (label + " copies") g.Untouched true
        equal (label + " calls") (r |> Array.sumBy (fun p -> p.Calls)) calls
    denied "unbound" 7 servicePad
    denied "unbound zero" 0 servicePad
    bind grant 7 |> ignore
    denied "spoofed owner" 8 servicePad
    denied "zero owner" 0 servicePad
    denied "negative owner" -7 servicePad
    for service in [ 0L; -1L; 6L; 0x100000001L; System.Int64.MinValue; System.Int64.MaxValue ] do
        denied (sprintf "service %d" service) 7 service
    equal "denials allocate nothing" allocations before

    // The guest reads back which provider answered, and which operation it ran.
    [ servicePad; serviceShell; servicePrint; serviceTrust; serviceWeb ]
    |> List.iteri (fun i service ->
        r.[i].Reply <- fun op page _ ->
            kWr8 page 0<bytes> (0xA0 + i)
            kWr8 page 1<bytes> (int op * 2)
            2L
        let g = guest 4
        equal "granted" (g.Call grant 7 service (10L + int64 i)) 2L
        equal "answer" g.Memory [| byte (0xA0 + i); byte (20 + 2 * i); 3uy; 4uy |])

    revoke grant
    equal "page freed" frames.Count 0
    for service = 1 to 5 do denied "revoked" 7 (int64 service)
    revoke grant
    equal "each closed once" (r |> Array.map (fun p -> p.Closes)) [| 1; 1; 1; 1; 1 |]
    equal "no page after revoke" frames.Count 0

// ---- separate clients ------------------------------------------------------------
let clients () =
    let log = List<string>()
    let a, b = Recorder("a", log), Recorder("b", log)
    a.Reply <- increment
    b.Reply <- fun _ page _ ->
        kWr8 page 0<bytes> 0xBB
        1L
    let first = create { none with Pad = Some a.Provider }
    let second = create { none with Pad = Some b.Provider; Web = Some b.Provider }
    equal "bind a" (bind first 10) true
    equal "bind b" (bind second 11) true
    let ga, gb = guest 3, guest 3
    equal "a" (ga.Call first 10 servicePad 1L) 3L
    equal "b" (gb.Call second 11 servicePad 2L) 1L
    equal "a bytes" ga.Memory [| 2uy; 3uy; 4uy |]
    equal "b bytes" gb.Memory [| 0xBBuy; 2uy; 3uy |]
    equal "b through a" ((guest 1).Call first 11 servicePad 1L) resDenied
    equal "a through b" ((guest 1).Call second 10 servicePad 1L) resDenied
    equal "a has no web" ((guest 1).Call first 10 serviceWeb 1L) resDenied
    revoke first
    equal "a revoked" ((guest 1).Call first 10 servicePad 1L) resDenied
    equal "b survives" ((guest 1).Call second 11 servicePad 1L) 1L
    equal "b open" b.Closes 0
    revoke second
    equal "all freed" frames.Count 0

// ---- renewal ----------------------------------------------------------------------
let renewal () =
    let log = List<string>()
    let old, fresh = Recorder("old", log), Recorder("fresh", log)
    old.Reply <- increment
    fresh.Reply <- increment
    let first = create { none with Pad = Some old.Provider }
    equal "bind first" (bind first 20) true
    equal "first" ((guest 1).Call first 20 servicePad 1L) 1L
    revoke first
    // Service resumes only through a new grant, bound to the new generation.
    let second = create { none with Pad = Some fresh.Provider }
    equal "bind second" (bind second 21) true
    let calls = old.Calls
    let refused label grant owner =
        let g = guest 1
        equal label (g.Call grant owner servicePad 1L) resDenied
        equal (label + " copies") g.Untouched true
    refused "stale owner, new grant" second 20
    refused "new owner, stale grant" first 21
    refused "stale owner, stale grant" first 20
    equal "old provider not called" old.Calls calls
    equal "new provider not called" fresh.Calls 0
    let g = guest 2
    equal "renewed" (g.Call second 21 servicePad 1L) 2L
    equal "renewed bytes" g.Memory [| 2uy; 3uy |]
    revoke first
    equal "only the old provider closed" (closed log) [ "old" ]
    equal "still renewed" ((guest 1).Call second 21 servicePad 1L) 1L
    revoke second
    equal "renewal freed" frames.Count 0

// ---- snapshots ----------------------------------------------------------------------
let snapshots () =
    let r = Recorder("r", List<string>())
    let grant = create { none with Trust = Some r.Provider; Web = Some r.Provider }
    bind grant 1 |> ignore
    // The provider sees the captured bytes even if the guest changes its own.
    let g = guest 4
    let seen : int[] ref = ref [||]
    r.Reply <- fun _ page length ->
        for i = 0 to 3 do g.Memory.[i] <- 0xEEuy
        seen.Value <- [| for i in 0 .. int length - 1 -> kRd8 page (i * 1<bytes>) |]
        kWr8 page 0<bytes> 0x55
        kWr8 page 1<bytes> 0x66
        2L
    equal "partial reply" (g.Call grant 1 serviceTrust 1L) 2L
    equal "captured bytes" seen.Value [| 1; 2; 3; 4 |]
    equal "only the reply is written" g.Memory [| 0x55uy; 0x66uy; 0xEEuy; 0xEEuy |]
    // Nothing of one request, whole or failed, is left for the next.
    let clean label =
        let sum = ref 0
        r.Reply <- fun _ page _ ->
            for i = 0 to 4095 do sum.Value <- sum.Value + kRd8 page (i * 1<bytes>)
            0L
        equal label ((guest 0).Call grant 1 serviceWeb 1L) 0L
        equal (label + " page") sum.Value 0
    clean "after a reply"
    let bad = guest 4096
    bad.CaptureOk <- false
    let calls = r.Calls
    equal "capture fault" (bad.Call grant 1 serviceTrust 1L) resFault
    equal "capture fault calls" r.Calls calls
    equal "capture fault publishes" bad.Published.Count 0
    clean "after a failed capture"
    revoke grant

// ---- limits and results ----------------------------------------------------------------
let limits () =
    let r = Recorder("r", List<string>())
    let grant = create { none with Print = Some r.Provider }
    bind grant 1 |> ignore
    for length in [ -1L; 4097L; 0x100000000L; System.Int64.MinValue; System.Int64.MaxValue ] do
        let g = guest 1
        equal "length" (dispatch grant 1 servicePrint 1L length g.Capture g.Publish) resInvalid
        // Authority is checked first.
        equal "denied length" (dispatch grant 2 servicePrint 1L length g.Capture g.Publish) resDenied
        equal "length copies" g.Untouched true
    equal "length calls" r.Calls 0

    allocationsLeft <- 0
    let g = guest 1
    equal "no memory" (g.Call grant 1 servicePrint 1L) resNoMemory
    equal "no memory copies" g.Untouched true
    equal "no memory calls" r.Calls 0
    allocationsLeft <- System.Int32.MaxValue

    r.Reply <- increment
    let full = guest 4096
    equal "full page" (full.Call grant 1 servicePrint 1L) 4096L
    equal "full bytes" full.Memory (Array.init 4096 (fun i -> byte (i + 2)))
    let empty = guest 0
    let calls = r.Calls
    equal "empty" (empty.Call grant 1 servicePrint 1L) 0L
    equal "empty copies" empty.Untouched true
    equal "empty reaches the provider" r.Calls (calls + 1)

    for reply, expected in [ 0L, 0L; -1L, -1L; -77L, -77L; System.Int64.MinValue, System.Int64.MinValue
                             5L, resProvider; System.Int64.MaxValue, resProvider ] do
        r.Reply <- fun _ page _ ->
            kWr8 page 0<bytes> 0xFF
            reply
        let g = guest 4
        equal "reply" (g.Call grant 1 servicePrint 1L) expected
        equal "reply not published" g.Published.Count 0
        equal "reply leaves memory" g.Memory [| 1uy; 2uy; 3uy; 4uy |]

    r.Reply <- increment
    let refused = guest 4
    refused.PublishOk <- false
    equal "publish fault" (refused.Call grant 1 servicePrint 1L) resFault
    equal "still usable" ((guest 4).Call grant 1 servicePrint 1L) 4L
    revoke grant
    equal "freed" frames.Count 0

// ---- revocation -------------------------------------------------------------------------
let revocation () =
    let log = List<string>()
    let pad, web = Recorder("pad", log), Recorder("web", log)
    let make () = create { none with Pad = Some pad.Provider; Web = Some web.Provider }

    // Never bound, but every provider is still closed. Closing may revoke again.
    let unbound = make ()
    pad.OnClose <- fun () -> revoke unbound
    revoke unbound
    revoke unbound
    equal "unbound closes" (closed log) [ "pad"; "web" ]

    // Denial precedes every close.
    let bound = make ()
    bind bound 3 |> ignore
    let during = List<int64>()
    let probe () = during.Add ((guest 1).Call bound 3 serviceWeb 1L)
    pad.OnClose <- probe
    web.OnClose <- probe
    log.Clear()
    revoke bound
    equal "denied during close" (List.ofSeq during) [ resDenied; resDenied ]
    equal "bound closes" (closed log) [ "pad"; "web" ]
    equal "no calls" (pad.Calls + web.Calls) 0
    pad.OnClose <- ignore
    web.OnClose <- ignore

    // From inside a call: the page outlives the call, the reply does not.
    let inside = make ()
    bind inside 4 |> ignore
    log.Clear()
    let nested = ref 0L
    let stillOpen = ref false
    pad.Reply <- fun _ page length ->
        nested.Value <- (guest 1).Call inside 4 serviceWeb 1L
        revoke inside
        revoke inside
        stillOpen.Value <- (log.Count = 0)
        kWr8 page 0<bytes> 0xAA
        length
    let g = guest 2
    equal "revoked in call" (g.Call inside 4 servicePad 1L) resDenied
    equal "nested call" nested.Value resDenied
    equal "closed after the call" stillOpen.Value true
    equal "nothing published" g.Published.Count 0
    equal "closed once" (closed log) [ "pad"; "web" ]
    equal "page freed" frames.Count 0

    // From capture: the provider is never called.
    let early = make ()
    bind early 5 |> ignore
    log.Clear()
    let calls = pad.Calls
    let capture (_: KPtr) =
        revoke early
        true
    equal "revoked in capture" (dispatch early 5 servicePad 1L 1L capture g.Publish) resDenied
    equal "provider not called" pad.Calls calls
    equal "capture closes" (closed log) [ "pad"; "web" ]
    equal "nothing leaked" frames.Count 0

// ---- single use ---------------------------------------------------------------------------
let throws label (run: unit -> unit) =
    let failed =
        try
            run ()
            false
        with _ -> true
    equal label failed true

/// Permanently revoked and empty: no owner can bind it or call any service.
let inert label (grant: Grant) =
    let before = allocations
    equal (label + " bind") (bind grant 7) false
    for service = 1 to 5 do
        let g = guest 1
        equal (label + " call") (g.Call grant 7 (int64 service) 1L) resDenied
        equal (label + " copies") g.Untouched true
    revoke grant
    equal (label + " rebind") (bind grant 7) false
    equal (label + " allocates nothing") allocations before

let singleUses () =
    let epoch () = 0L
    let shot, other = oneShot (), oneShot ()
    equal "first claim" (claim shot) true
    equal "second claim" (claim shot) false
    equal "third claim" (claim shot) false
    equal "separate claim" (claim other) true
    inert "revoked grant" (createRevoked ())

    // Repeated: the first grant keeps working, and later ones hold nothing.
    let r = Recorder("r", List<string>())
    r.Reply <- increment
    let builds = ref 0
    let factory =
        singleUse (fun foreground ->
            builds.Value <- builds.Value + 1
            equal "foreground passed on" (foreground ()) 42L
            create { none with Pad = Some r.Provider })
    let first = factory (fun () -> 42L)
    equal "bind built" (bind first 7) true
    for _ in 1 .. 2 do inert "repeated build" (factory (fun () -> 42L))
    equal "first still serves" ((guest 1).Call first 7 servicePad 1L) 1L
    equal "first still open" r.Closes 0
    revoke first
    inert "build after revoke" (factory (fun () -> 42L))
    equal "built once" builds.Value 1
    equal "provider closed once" r.Closes 1

    // Failed: the attempt is spent.
    let attempts = ref 0
    let failing =
        singleUse (fun _ ->
            attempts.Value <- attempts.Value + 1
            failwith "build failed")
    throws "failed build" (fun () -> failing epoch |> ignore)
    inert "after a failed build" (failing epoch)
    equal "failed build not retried" attempts.Value 1

    // Re-entrant: the inner call is refused, the outer one completes.
    let self : ((unit -> int64) -> Grant) ref = ref (fun _ -> createRevoked ())
    let entries = ref 0
    self.Value <-
        singleUse (fun foreground ->
            entries.Value <- entries.Value + 1
            inert "re-entrant build" (self.Value foreground)
            create none)
    let outer = self.Value epoch
    equal "entered once" entries.Value 1
    equal "outer build is live" (bind outer 7) true
    revoke outer
    equal "single use freed" frames.Count 0

// ---- one attempt --------------------------------------------------------------------------
/// The guard DesktopResources.wire runs its launch in.
let attempts () =
    let seen = List<int>()
    let accept child =
        seen.Add child
        Some (child * 10)
    let first, second = once accept, once accept

    // One attempt each, whichever argument comes next.
    equal "first attempt" (first 1) (Some 10)
    equal "other argument" (first 2) None
    equal "same argument" (first 1) None
    equal "ran once" (List.ofSeq seen) [ 1 ]
    equal "separate attempt" (second 2) (Some 20)
    equal "separate ran once" (List.ofSeq seen) [ 1; 2 ]

    // A refused attempt is spent.
    let refusals = ref 0
    let refusing : int -> int option =
        once (fun _ ->
            refusals.Value <- refusals.Value + 1
            None)
    equal "refused" (refusing 1) None
    equal "after a refusal" (refusing 2) None
    equal "refused once" refusals.Value 1

    // So is a failed one.
    let failures = ref 0
    let failing : int -> int option =
        once (fun _ ->
            failures.Value <- failures.Value + 1
            failwith "attempt failed")
    throws "failed attempt" (fun () -> failing 1 |> ignore)
    equal "after a failure" (failing 2) None
    equal "failed once" failures.Value 1

    // An attempt cannot start another from inside its own callback.
    let self : (int -> int option) ref = ref (fun _ -> None)
    let entries = ref 0
    self.Value <-
        once (fun child ->
            entries.Value <- entries.Value + 1
            // Checked first, so that a broken guard fails instead of recursing.
            equal "entered once" entries.Value 1
            equal "re-entrant attempt" (self.Value (child + 1)) None
            Some child)
    equal "outer attempt" (self.Value 1) (Some 1)

// ---- launches -----------------------------------------------------------------------------
/// A network capability that counts its calls and closes.
type Net() =
    member val Calls = 0 with get, set
    member val Closes = 0 with get, set
    member val OnClose : unit -> unit = ignore with get, set

let closeNet (n: Net) =
    n.Closes <- n.Closes + 1
    n.OnClose ()
let callNet (result: int64) (n: Net) =
    n.Calls <- n.Calls + 1
    result
let epoch () = 0L
let netDenied = -10013L
let admitted label (result: Launch<Net> option) =
    equal label (Option.isSome result) true
    Option.get result
let refusedLaunch label (result: Launch<Net> option) = equal label (Option.isNone result) true
let build providers = Some (fun (_: unit -> int64) -> create providers)
let route (g: Guest) l token serial service =
    routeResources l token serial service 1L (int64 g.Memory.Length) g.Capture g.Publish

/// Neither route works, and neither touches the guest or the network.
let shut label (l: Launch<Net>) token serial =
    let g = guest 1
    for service = 1 to 5 do
        equal (label + " resources") (route g l token serial (int64 service)) resDenied
    equal (label + " copies") g.Untouched true
    let invoked = ref 0
    let invoke (_: Net) =
        invoked.Value <- invoked.Value + 1
        1L
    equal (label + " network") (routeNetwork l token serial invoke) netDenied
    equal (label + " invokes") invoked.Value 0

let concurrentLaunches () =
    let log = List<string>()
    let pad, print = Recorder("pad", log), Recorder("print", log)
    pad.Reply <- increment
    print.Reply <- increment
    let net = Net()
    let seen = ref 0L
    let a =
        launch 0x1020 (Some net) closeNet
            (Some (fun foreground ->
                seen.Value <- foreground ()
                create { none with Pad = Some pad.Provider }))
    let b = launch 0x3fbf None closeNet (build { none with Print = Some print.Provider })
    let entries = [| a; b |]
    equal "unit" (launchUnit b) 0x3fbf
    equal "a configured" (hasNetwork a, hasResources a) (true, true)
    equal "b configured" (hasNetwork b, hasResources b) (false, true)
    shut "before admission" a 1 101L
    shut "before admission, no root" a 0 0L

    // The second entry's image arrives first.
    let lb = admitted "b admitted" (admit entries 0x3fbf 1 101L epoch)
    let la = admitted "a admitted" (admit entries 0x1020 2 102L (fun () -> 42L))
    equal "a is a" (obj.ReferenceEquals (la, a)) true
    equal "b is b" (obj.ReferenceEquals (lb, b)) true
    equal "foreground passed on" seen.Value 42L
    equal "a holds" (hasNetwork la, hasResources la) (true, true)

    let ga, gb = guest 2, guest 2
    equal "a pad" (route ga la 2 102L servicePad) 2L
    equal "b print" (route gb lb 1 101L servicePrint) 2L
    equal "a bytes" ga.Memory [| 2uy; 3uy |]
    equal "b bytes" gb.Memory [| 2uy; 3uy |]
    equal "a has no print" (route (guest 1) la 2 102L servicePrint) resDenied
    equal "b has no pad" (route (guest 1) lb 1 101L servicePad) resDenied
    equal "a network" (routeNetwork la 2 102L (callNet 77L)) 77L
    equal "network error passed on" (routeNetwork la 2 102L (callNet -10035L)) -10035L
    equal "b has no network" (routeNetwork lb 1 101L (callNet 77L)) netDenied
    equal "network calls" net.Calls 2

    for token, serial in [ 1, 102L; 2, 101L; 1, 101L; 2, 0L; 0, 102L; -2, 102L; 2, -102L; 2, 0x100000066L ] do
        shut "wrong root" la token serial

    // Retiring one leaves the other alone.
    retire la
    retire la
    equal "a holds nothing" (hasNetwork la, hasResources la) (false, false)
    shut "a retired" la 2 102L
    equal "a closed once" (net.Closes, pad.Closes) (1, 1)
    equal "b open" print.Closes 0
    equal "b survives" (route (guest 1) lb 1 101L servicePrint) 1L
    retire lb
    equal "b closed once" print.Closes 1
    equal "launches freed" frames.Count 0

let admission () =
    let builds = ref 0
    let net = Net()
    let r = Recorder("r", List<string>())
    r.Reply <- increment
    let counted =
        Some (fun (_: unit -> int64) ->
            builds.Value <- builds.Value + 1
            create { none with Pad = Some r.Provider })
    let l = launch 0x2000 (Some net) closeNet counted
    let other = launch 0x2001 None closeNet None
    let entries = [| l; other |]

    // Refusals before the claim leave the entry usable.
    for u, token, serial in [ 0x2002, 1, 9L; 0x2000, 0, 9L; 0x2000, -1, 9L; 0x2000, 4096, 9L
                              0x2000, 1, 0L; 0, 1, 9L; -1, 1, 9L ] do
        refusedLaunch "bad request" (admit entries u token serial epoch)
    refusedLaunch "no entries" (admit [||] 0x2000 1 9L epoch)
    equal "nothing built" builds.Value 0
    let first = admitted "admitted" (admit entries 0x2000 4095 9L epoch)

    // Neither a replay, a new root, nor another image on the same root.
    refusedLaunch "replay" (admit entries 0x2000 4095 9L epoch)
    refusedLaunch "second root" (admit entries 0x2000 2 10L epoch)
    refusedLaunch "live token" (admit entries 0x2001 4095 10L epoch)
    refusedLaunch "live serial" (admit entries 0x2001 2 9L epoch)
    equal "first still serves" (route (guest 1) first 4095 9L servicePad) 1L
    retire first
    refusedLaunch "replacement" (admit entries 0x2000 3 11L epoch)
    refusedLaunch "spent token" (admit entries 0x2001 4095 11L epoch)
    refusedLaunch "spent serial" (admit entries 0x2001 3 9L epoch)
    shut "stale root" first 4095 9L
    shut "replacement root" first 3 11L
    equal "built once" builds.Value 1
    equal "closed once" (net.Closes, r.Closes) (1, 1)

    // An entry with no services is still a launch.
    let bare = admitted "no services" (admit entries 0x2001 3 11L epoch)
    equal "holds nothing" (hasNetwork bare, hasResources bare) (false, false)
    shut "no services" bare 3 11L
    refusedLaunch "no services replay" (admit entries 0x2001 4 12L epoch)
    retire bare

    // Units outside the external interval are never admitted.
    for u in [ -1; 0; 0x190; 0x101f; 0x3fc0; System.Int32.MaxValue ] do
        let n = Net()
        let bad = launch u (Some n) closeNet counted
        refusedLaunch "bad unit" (admit [| bad |] u 1 1L epoch)
        retire bad
        retire bad
        equal "bad unit closed once" n.Closes 1

    // Two entries for one image: neither is chosen, even once one has retired.
    let n1, n2 = Net(), Net()
    let d1 = launch 0x3000 (Some n1) closeNet counted
    let d2 = launch 0x3000 (Some n2) closeNet counted
    refusedLaunch "duplicate" (admit [| d1; d2 |] 0x3000 1 1L epoch)
    refusedLaunch "same entry twice" (admit [| d1; d1 |] 0x3000 1 1L epoch)
    retire d1
    refusedLaunch "retired duplicate" (admit [| d1; d2 |] 0x3000 1 1L epoch)
    refusedLaunch "retired before admission" (admit [| d1 |] 0x3000 1 1L epoch)
    retire d2
    equal "duplicates closed" (n1.Closes, n2.Closes) (1, 1)
    equal "duplicates never built" builds.Value 1
    equal "admission freed" frames.Count 0

let launchFactories () =
    // The factory runs after the claim, and cannot use or re-admit its own launch.
    let net, r = Net(), Recorder("r", List<string>())
    r.Reply <- increment
    let entries : Launch<Net>[] = Array.zeroCreate 2
    let runs = ref 0
    entries.[0] <-
        launch 0x1100 (Some net) closeNet
            (Some (fun _ ->
                runs.Value <- runs.Value + 1
                equal "factory runs once" runs.Value 1
                refusedLaunch "re-entrant admit" (admit entries 0x1100 1 1L epoch)
                refusedLaunch "re-entrant new root" (admit entries 0x1100 2 2L epoch)
                refusedLaunch "re-entrant token" (admit entries 0x1101 1 2L epoch)
                shut "during the factory" entries.[0] 1 1L
                create { none with Pad = Some r.Provider }))
    entries.[1] <- launch 0x1101 None closeNet None
    let l = admitted "outer admission" (admit entries 0x1100 1 1L epoch)
    equal "live after the factory" (route (guest 1) l 1 1L servicePad) 1L
    retire l
    equal "factory launch closed" (net.Closes, r.Closes) (1, 1)

    // Retired by its own factory: nothing is admitted, and all of it closes.
    let net, r = Net(), Recorder("r", List<string>())
    let self : Launch<Net>[] = Array.zeroCreate 1
    self.[0] <-
        launch 0x1100 (Some net) closeNet
            (Some (fun _ ->
                retire self.[0]
                equal "network outlives the factory" net.Closes 0
                equal "authority already gone" (hasNetwork self.[0]) false
                create { none with Pad = Some r.Provider }))
    refusedLaunch "retired in the factory" (admit self 0x1100 1 1L epoch)
    shut "retired in the factory" self.[0] 1 1L
    retire self.[0]
    equal "factory retire closes" (net.Closes, r.Closes) (1, 1)

    // An unusable grant fails the whole launch.
    let net = Net()
    let bad = launch 0x1100 (Some net) closeNet (Some (fun _ -> createRevoked ()))
    refusedLaunch "revoked grant" (admit [| bad |] 0x1100 1 1L epoch)
    refusedLaunch "revoked grant is spent" (admit [| bad |] 0x1100 2 2L epoch)
    retire bad
    equal "revoked grant closes the network" net.Closes 1
    equal "factories freed" frames.Count 0

let launchCalls () =
    let make () =
        let net, r = Net(), Recorder("r", List<string>())
        let l = launch 0x1200 (Some net) closeNet (build { none with Pad = Some r.Provider; Web = Some r.Provider })
        net, r, admitted "call launch" (admit [| l |] 0x1200 5 50L epoch)
    let stillOpen = ref false

    // Retired inside a resource call: no reply, and nothing closes under it.
    let net, r, l = make ()
    r.Reply <- fun _ page length ->
        shut "nested in a resource call" l 5 50L
        retire l
        retire l
        shut "retired in a resource call" l 5 50L
        stillOpen.Value <- (net.Closes = 0 && r.Closes = 0)
        kWr8 page 0<bytes> 0xAA
        length
    let g = guest 2
    equal "resource reply dropped" (route g l 5 50L servicePad) resDenied
    equal "resource reply not published" g.Published.Count 0
    equal "open during the resource call" stillOpen.Value true
    equal "resource call closes once" (net.Closes, r.Closes, r.Calls) (1, 2, 1)
    retire l
    equal "still closed once" (net.Closes, r.Closes) (1, 2)

    // Inside a copy. Once publishing has begun, only the result can be dropped.
    for inCapture in [ true; false ] do
        let net, r, l = make ()
        r.Reply <- increment
        let capture (_: KPtr) =
            if inCapture then retire l
            true
        let publish (_: KPtr) (_: int64) =
            equal "publishing only without a retire" inCapture false
            retire l
            true
        equal "retired in a copy" (routeResources l 5 50L servicePad 1L 1L capture publish) resDenied
        equal "copy calls" r.Calls (if inCapture then 0 else 1)
        equal "copy closes once" (net.Closes, r.Closes) (1, 2)

    // Inside a network call: the capability stays open until the call returns.
    let net, r, l = make ()
    let invoke (n: Net) =
        shut "nested in a network call" l 5 50L
        retire l
        retire l
        equal "seen by the call" (hasNetwork l) false
        stillOpen.Value <- (n.Closes = 0)
        callNet 6L n
    stillOpen.Value <- false
    equal "network result dropped" (routeNetwork l 5 50L invoke) netDenied
    equal "open during the network call" stillOpen.Value true
    equal "network call closes once" (net.Closes, r.Closes, net.Calls) (1, 2, 1)
    shut "after the network call" l 5 50L

    // Closing may re-enter. Authority has already ended.
    let net, r, l = make ()
    let again () =
        shut "during close" l 5 50L
        retire l
    net.OnClose <- again
    r.OnClose <- again
    retire l
    equal "re-entrant close" (net.Closes, r.Closes) (1, 2)

    // A nested call is refused without ending the outer one, and a call inside
    // one launch may retire another.
    let net, r, l = make ()
    let victimNet, victimProvider, victim = make ()
    r.Reply <- fun op page length ->
        shut "nested only" l 5 50L
        retire victim
        increment op page length
    equal "outer call completes" (route (guest 1) l 5 50L servicePad) 1L
    equal "victim closed at once" (victimNet.Closes, victimProvider.Closes) (1, 2)
    r.Reply <- increment
    equal "caller survives" (route (guest 1) l 5 50L servicePad) 1L
    equal "caller network survives" (routeNetwork l 5 50L (callNet 1L)) 1L
    equal "caller open" (net.Closes, r.Closes) (0, 0)
    retire l
    equal "calls freed" frames.Count 0

binding ()
routing ()
clients ()
renewal ()
snapshots ()
limits ()
revocation ()
singleUses ()
attempts ()
concurrentLaunches ()
admission ()
launchFactories ()
launchCalls ()
printfn "PASS: NtResources (%d checks)" checks
