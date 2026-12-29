// AppManager/1 catalog and request rules, run on the provider's own code.
//   dotnet fsi --define:HOST_TEST user/home/test_app_catalog.fsx
#load "app_manager.fs"

open AppManager

let mutable passed = 0
let mutable failed = 0

let checkEq name actual expected =
    if actual = expected then passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected=%A, actual=%A)" name expected actual

let profile id : ProfileInfo =
    { Id = id; Label = id; Badge = ""; DefaultW = 640; DefaultH = 480; WindowFactory = false }

/// One provider catalog, changed only through the rules under test.
type Catalog(launchable: string list) =
    let entries = ResizeArray<ProfileInfo>(List.map profile launchable)
    let activationIds = ResizeArray<string>()
    let mutable epoch = firstEpoch

    let keep (struct (changed, next)) =
        epoch <- next
        changed

    member _.Generation = epoch.Latest
    member _.Ids = [| for e in entries -> e.Id |]
    member _.Index id = entryIndex entries id
    member _.Add info = keep (addEntry entries activationIds epoch info)
    member _.AddActivation info = keep (addActivationEntry entries activationIds epoch info)
    member _.Remove id = keep (removeActivationEntry entries activationIds epoch id)
    member _.Static allow = [| for e in launchableEntries entries activationIds allow -> e.Id |]

    /// The ID a request reaches on a dynamic lane, or "" when refused.
    member c.Dynamic(op, idx, arg, generation) =
        let ids = c.Ids
        let found = resolveRequest epoch activationIds true ids op ((idx <<< 16) ||| arg) generation
        if found < 0 then "" else ids.[found]

    /// The same on a static lane that carries `ids`.
    member _.OnStatic(ids: string[], op, idx, arg) =
        let found = resolveRequest epoch activationIds false ids op ((idx <<< 16) ||| arg) 0
        if found < 0 then "" else ids.[found]

let indexedOps = [ opLaunch; opQueueLaunch; opActivate; opQueueActivate; opReset; opCreate ]

// Static lanes never carry an activation-only entry.
let staticLanes () =
    let c = Catalog [ "browser"; "pkg-notes" ]
    checkEq "activation entry added" (c.AddActivation(profile "vm-window")) true
    checkEq "dynamic catalog lists it" c.Ids [| "browser"; "pkg-notes"; "vm-window" |]
    checkEq "allowAll excludes it" (c.Static allowAll) [| "browser"; "pkg-notes" |]
    checkEq "naming it excludes it" (c.Static(fun p -> p.Id = "vm-window")) [||]
    checkEq "a filter still applies" (c.Static(fun p -> p.Id = "browser")) [| "browser" |]
    // A static lane may have been wired with an ID that became activation-only.
    for op in indexedOps do
        checkEq $"static op {op} refused" (c.OnStatic([| "browser"; "vm-window" |], op, 1, 0)) ""
        checkEq $"static op {op} on its neighbour" (c.OnStatic([| "browser"; "vm-window" |], op, 0, 0)) "browser"

// A dynamic lane can activate the entry with argument 0 and do nothing else.
let dynamicActivation () =
    let c = Catalog [ "browser" ]
    c.AddActivation(profile "vm-window") |> ignore
    let idx = c.Index "vm-window"
    for op in [ opActivate; opQueueActivate ] do
        checkEq $"op {op} activates" (c.Dynamic(op, idx, 0, c.Generation)) "vm-window"
        checkEq $"op {op} refuses argument 1" (c.Dynamic(op, idx, 1, c.Generation)) ""
        checkEq $"op {op} refuses argument 0xFFFF" (c.Dynamic(op, idx, 0xFFFF, c.Generation)) ""
        checkEq $"op {op} passes a launchable's argument" (c.Dynamic(op, 0, 1, c.Generation)) "browser"
    for op in [ opLaunch; opQueueLaunch; opReset; opCreate ] do
        checkEq $"op {op} refused" (c.Dynamic(op, idx, 0, c.Generation)) ""
        checkEq $"op {op} on a launchable" (c.Dynamic(op, 0, 0, c.Generation)) "browser"

let catalogEdits () =
    let c = Catalog [ "browser" ]
    c.AddActivation(profile "vm-window") |> ignore
    let before = c.Generation
    checkEq "cannot become launchable" (c.Add(profile "vm-window")) false
    checkEq "cannot shadow a launchable" (c.AddActivation(profile "browser")) false
    checkEq "cannot be added twice" (c.AddActivation(profile "vm-window")) false
    checkEq "cannot ask for a window factory" (c.AddActivation { profile "other" with WindowFactory = true }) false
    checkEq "cannot remove a launchable" (c.Remove "browser") false
    checkEq "cannot remove an unknown ID" (c.Remove "missing") false
    checkEq "refused edits publish nothing" c.Generation before
    checkEq "refused edits change nothing" c.Ids [| "browser"; "vm-window" |]

// Removal lets another entry take the index; an old request must not reach it.
let recycledIndex () =
    let c = Catalog [ "browser"; "logs" ]
    c.AddActivation(profile "vm-a") |> ignore
    c.Add(profile "editor") |> ignore
    let old = c.Generation
    let recycled = c.Index "vm-a"
    checkEq "removed" (c.Remove "vm-a") true
    checkEq "the next entry took the index" (c.Index "editor") recycled
    for op in indexedOps do
        checkEq $"stale op {op} refused" (c.Dynamic(op, recycled, 0, old)) ""
        checkEq $"stale op {op} below the removal" (c.Dynamic(op, 0, 0, old)) "browser"
        checkEq $"stale op {op} just below the removal" (c.Dynamic(op, 1, 0, old)) "logs"
        checkEq $"current op {op}" (c.Dynamic(op, recycled, 0, c.Generation)) "editor"
    // A new activation-only entry at a recycled index is equally unreachable.
    c.AddActivation(profile "vm-b") |> ignore
    let beforeB = c.Generation
    let slotB = c.Index "vm-b"
    c.Remove "vm-b" |> ignore
    c.AddActivation(profile "vm-c") |> ignore
    checkEq "vm-c took vm-b's index" (c.Index "vm-c") slotB
    checkEq "a request for vm-b misses vm-c" (c.Dynamic(opQueueActivate, slotB, 0, beforeB)) ""
    checkEq "vm-c itself activates" (c.Dynamic(opQueueActivate, slotB, 0, c.Generation)) "vm-c"
    // The later removal was higher up. It must not revive the first index.
    checkEq "the first index stays refused" (c.Dynamic(opLaunch, recycled, 0, old)) ""
    checkEq "the first entries stay launchable" (c.Dynamic(opLaunch, 1, 0, old)) "logs"

let snapshots () =
    let c = Catalog [ "browser" ]
    let old = c.Generation
    c.Add(profile "editor") |> ignore
    c.Add { profile "browser" with Label = "Web" } |> ignore
    checkEq "additions keep old indices" (c.Dynamic(opLaunch, 0, 0, old)) "browser"
    for generation in [ 0; -1; c.Generation + 1; System.Int32.MaxValue ] do
        checkEq $"generation {generation} refused" (c.Dynamic(opLaunch, 0, 0, generation)) ""
    checkEq "index past the end" (c.Dynamic(opLaunch, 2, 0, c.Generation)) ""
    checkEq "largest index" (c.Dynamic(opLaunch, 0xFFFF, 0, c.Generation)) ""

// mintActivation gives Notes a private lane that carries this one entry.
let privateNotes () =
    let c = Catalog [ "browser"; "pkg-notes" ]
    c.AddActivation(profile "vm-window") |> ignore
    let lane = c.Static(fun p -> p.Id = "pkg-notes")
    checkEq "Notes is eligible" lane [| "pkg-notes" |]
    checkEq "Notes activates" (c.OnStatic(lane, opActivate, 0, 0)) "pkg-notes"
    c.Remove "vm-window" |> ignore
    checkEq "a removal elsewhere changes nothing" (c.OnStatic(lane, opActivate, 0, 0)) "pkg-notes"

let records () =
    checkEq "static launch" (requestSize false opLaunch, requestSize false opQueueLaunch) (40, 40)
    checkEq "dynamic launch" (requestSize true opLaunch, requestSize true opQueueLaunch) (44, 44)
    for op in [ opActivate; opReset; opCreate ] do
        checkEq $"op {op} sizes" (requestSize false op, requestSize true op) (8, 12)
    checkEq "queued activation" (requestSize false opQueueActivate, requestSize true opQueueActivate) (12, 12)
    checkEq "watch needs a dynamic lane" (requestSize false opWatchCatalog, requestSize true opWatchCatalog) (0, 12)
    checkEq "PWA registration" (requestSize false opRegisterPwa) 8
    for op in [ 0; -1; 9 ] do
        checkEq $"unknown op {op}" (requestSize false op, requestSize true op) (0, 0)
    // Eleven words and a length, then four for the watch.
    checkEq "queued dynamic launch room" (launchRoom true opQueueLaunch) 16
    checkEq "dynamic launch room" (launchRoom true opLaunch) 12
    // endpointCreate 16 holds 15 words.
    checkEq "static launch fits its ring" (launchRoom false opLaunch <= 15) true
    for op in [ opLaunch; opActivate; opReset; opCreate; opRegisterPwa ] do
        checkEq $"op {op} is answered" (expectsReply op) true
    for op in [ opQueueLaunch; opQueueActivate; opWatchCatalog ] do
        checkEq $"op {op} is not answered" (expectsReply op) false

staticLanes ()
dynamicActivation ()
catalogEdits ()
recycledIndex ()
snapshots ()
privateNotes ()
records ()

printfn "app catalog: %d passed, %d failed" passed failed
if failed > 0 then exit 1
