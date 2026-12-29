module MachineCoreTest

// Behaviour of the machine manager core, against counting fake providers.
// Runs both under dotnet fsi (test_machines_core.fsx) and rbtc --run, so it
// stays within the dialect both accept. rbtc needs --define HOST_TEST: it always
// sets RBT, and HOST_TEST keeps MachineServer from requiring the kernel-only
// MachineTransport. main returns 0, or the number of the
// first failed check: 1xx codec, 2xx delegation, 3xx handle lifetime,
// 4xx changes under a held handle, 5xx fields, 6xx pins, 7xx revocation,
// 8xx actor framing.

open MachineProtocol

type Checks = { mutable Failed: int }

let expect (t: Checks) (code: int) (ok: bool) : unit =
    if not ok && t.Failed = 0 then t.Failed <- code

// ---- Provider fixture -------------------------------------------------------

/// Two fixtures deliberately share provider label, machine id and entry ids.
type Fixture =
    { Title: string
      mutable Alive: bool
      mutable Gen: int64
      mutable Running: bool
      mutable Variant: int // which descriptor "Limits" currently has
      mutable HasShell: bool
      mutable Refuse: bool
      mutable Mutations: int
      mutable Created: int
      mutable Launches: int
      mutable LastText: string
      mutable LastNumber: string }

let fixture (title: string) : Fixture =
    { Title = title
      Alive = true
      Gen = 1L
      Running = false
      Variant = 0
      HasShell = true
      Refuse = false
      Mutations = 0
      Created = 0
      Launches = 0
      LastText = ""
      LastNumber = "" }

/// Everything a provider was ever asked to do.
let touched (fx: Fixture) : int = fx.Mutations + fx.Created + fx.Launches

let field (key: string) (kind: int) (value: string) (choices: string[]) (low: int) (high: int) : Field =
    { Key = key; Label = key; Kind = kind; Value = value; Choices = choices; Min = low; Max = high }

let act (label: string) (section: string) (destructive: bool) (fields: Field[])
        (run: string[] -> Result<string, string>) : Action =
    { Label = label
      Detail = ""
      Section = section
      Destructive = destructive
      Fields = fields
      Invoke = run }

let noStrings () : string[] = [||]
let noFields () : Field[] = [||]

let limitFields (fx: Fixture) : Field[] =
    let top: int = if fx.Variant = 3 then 9 else 10
    let choices: string[] =
        if fx.Variant = 4 then [| "fast"; "safe" |] else [| "fast"; "slow" |]
    [| field "name" Text "web" (noStrings ()) 0 64
       field "cpus" Number "2" (noStrings ()) 0 top
       field "net" Toggle "0" (noStrings ()) 0 0
       field "speed" Choice "fast" choices 0 0 |]

let machineActions (fx: Fixture) : Action[] =
    let label: string = if fx.Variant = 1 then "Limits (changed)" else "Limits"
    let limits: Action =
        act label "Permissions" (fx.Variant = 2) (limitFields fx) (fun (values: string[]) ->
            fx.Mutations <- fx.Mutations + 1
            fx.LastText <- values.[0]
            fx.LastNumber <- values.[1]
            if fx.Refuse then Error "refused" else Ok "done")
    if fx.Variant = 5 then [||] else [| limits |]

let entry (fx: Fixture) (id: string) (label: string) (pinnable: bool) : Entry =
    { Id = id
      Label = label
      Detail = ""
      Pinnable = pinnable
      Open =
        (fun () ->
            fx.Launches <- fx.Launches + 1
            Ok "opened") }

let machineEntries (fx: Fixture) : Entry[] =
    let console: Entry = entry fx "raw-console" "Console" false
    if fx.HasShell then [| entry fx "raw-shell" "Shell" true; console |] else [| console |]

let instanceOf (fx: Fixture) : Instance =
    { Id = "raw-machine"
      Generation = fx.Gen
      Label = fx.Title
      Mode = "VM"
      State = (if fx.Running then "Running" else "Stopped")
      Mark = ""
      Detail = ""
      Actions = machineActions fx
      Entries = machineEntries fx }

let providerActions (fx: Fixture) : Action[] =
    [| act "Create" "New" false [| field "name" Text "" (noStrings ()) 0 64 |] (fun (_: string[]) ->
           fx.Created <- fx.Created + 1
           Ok "created") |]

let providerOf (fx: Fixture) : Provider =
    { Label = "Machines"
      Actions = (fun () -> providerActions fx)
      Instances = (fun () -> if fx.Alive then [| instanceOf fx |] else [||]) }

// ---- Pin store fixture ------------------------------------------------------

type Store =
    { mutable Held: Pin list
      mutable Adds: int }

let samePin (a: Pin) (b: Pin) : bool =
    a.Provider = b.Provider && a.Machine = b.Machine && a.Generation = b.Generation && a.Entry = b.Entry

let rec holds (pin: Pin) (held: Pin list) : bool =
    match held with
    | [] -> false
    | first :: rest -> samePin first pin || holds pin rest

let rec without (pin: Pin) (held: Pin list) : Pin list =
    match held with
    | [] -> []
    | first :: rest -> if samePin first pin then without pin rest else first :: without pin rest

let newStore () : Store = { Held = []; Adds = 0 }

let pinsOf (store: Store) : Pins =
    { Contains = (fun (pin: Pin) -> holds pin store.Held)
      Add =
        (fun (pin: Pin) ->
            store.Adds <- store.Adds + 1
            store.Held <- pin :: store.Held
            Ok "pinned")
      Remove =
        (fun (pin: Pin) ->
            store.Held <- without pin store.Held
            Ok "unpinned") }

let serverOf (a: Fixture) (b: Fixture) (store: Store) : MachineServer.Server =
    let grants: struct (int64 * Provider)[] =
        [| struct (1L, providerOf a); struct (2L, providerOf b) |]
    MachineServer.create grants (Some (pinsOf store))

let fullLane (server: MachineServer.Server) : MachineServer.Lane =
    MachineServer.createLane server (fun (_: int64) -> true)

// ---- Requests ---------------------------------------------------------------

/// Every request and reply in this file passes through the wire codec.
let send (lane: MachineServer.Lane) (request: Request) : Reply =
    match decodeRequest (encodeRequest request) with
    | None -> Status (Error "request codec")
    | Some decoded ->
        match decodeReply (encodeReply (MachineServer.dispatch lane decoded)) with
        | None -> Status (Error "reply codec")
        | Some reply -> reply

let accepted (reply: Reply) : bool =
    match reply with
    | Status result ->
        match result with
        | Ok _ -> true
        | Error _ -> false
    | Catalog _ -> false

let rejected (reply: Reply) : bool =
    match reply with
    | Status result ->
        match result with
        | Ok _ -> false
        | Error _ -> true
    | Catalog _ -> false

let sourcesIn (reply: Reply) : Source[] =
    match reply with
    | Catalog result ->
        match result with
        | Ok sources -> sources
        | Error _ -> [||]
    | Status _ -> [||]

let catalog (lane: MachineServer.Lane) : Source[] = sourcesIn (send lane Snapshot)

let goodValues () : string[] = [| "web"; "5"; "1"; "fast" |]

// ---- Catalog lookup ---------------------------------------------------------
// Missing things have handle -1. Tests that expect a rejection first check that
// the handle they hold was really offered.

let machineNamed (sources: Source[]) (label: string) : Machine option =
    let mutable found: Machine option = None
    for s = 0 to sources.Length - 1 do
        let source: Source = sources.[s]
        for m = 0 to source.Machines.Length - 1 do
            if source.Machines.[m].Label = label then found <- Some source.Machines.[m]
    found

let sourceOf (sources: Source[]) (label: string) : Source option =
    let mutable found: Source option = None
    for s = 0 to sources.Length - 1 do
        let source: Source = sources.[s]
        for m = 0 to source.Machines.Length - 1 do
            if source.Machines.[m].Label = label then found <- Some source
    found

let machineHandle (sources: Source[]) (label: string) : int64 =
    match machineNamed sources label with
    | Some machine -> machine.Handle
    | None -> -1L

let sourceHandle (sources: Source[]) (label: string) : int64 =
    match sourceOf sources label with
    | Some source -> source.Handle
    | None -> -1L

/// The machine's only action.
let limitsHandle (sources: Source[]) (label: string) : int64 =
    match machineNamed sources label with
    | Some machine -> if machine.Actions.Length = 1 then machine.Actions.[0].Handle else -1L
    | None -> -1L

/// The only action of the provider which owns the named machine.
let createHandle (sources: Source[]) (label: string) : int64 =
    match sourceOf sources label with
    | Some source -> if source.Actions.Length = 1 then source.Actions.[0].Handle else -1L
    | None -> -1L

let appNamed (sources: Source[]) (label: string) (name: string) : App option =
    let mutable found: App option = None
    match machineNamed sources label with
    | Some machine ->
        for e = 0 to machine.Entries.Length - 1 do
            if machine.Entries.[e].Label = name then found <- Some machine.Entries.[e]
    | None -> ()
    found

let appHandle (sources: Source[]) (label: string) (name: string) : int64 =
    match appNamed sources label name with
    | Some app -> app.Handle
    | None -> -1L

/// 1 or 0, or -1 if the app is not listed.
let pinnedFlag (sources: Source[]) (label: string) (name: string) : int =
    match appNamed sources label name with
    | Some app -> if app.Pinned then 1 else 0
    | None -> -1

// ---- 1xx: codec -------------------------------------------------------------

let nasty () : string = "a;b|c,d:e=f\\g\"h%i\r\n\t\u0000\u001f 3;x"
let unicode () : string = "\u00e9 \u6f22\u5b57 \ud83d\ude42 \u2028"

let sameStrings (a: string[]) (b: string[]) : bool =
    let mutable same: bool = a.Length = b.Length
    if same then
        for i = 0 to a.Length - 1 do
            if a.[i] <> b.[i] then same <- false
    same

let sameField (a: Field) (b: Field) : bool =
    a.Key = b.Key && a.Label = b.Label && a.Kind = b.Kind && a.Value = b.Value
    && a.Min = b.Min && a.Max = b.Max && sameStrings a.Choices b.Choices

let sameOffer (a: Offer) (b: Offer) : bool =
    let mutable same: bool =
        a.Handle = b.Handle && a.Label = b.Label && a.Detail = b.Detail && a.Section = b.Section
        && a.Destructive = b.Destructive && a.Fields.Length = b.Fields.Length
    if same then
        for i = 0 to a.Fields.Length - 1 do
            if not (sameField a.Fields.[i] b.Fields.[i]) then same <- false
    same

let sameApp (a: App) (b: App) : bool =
    a.Handle = b.Handle && a.Label = b.Label && a.Detail = b.Detail
    && a.Pinnable = b.Pinnable && a.Pinned = b.Pinned

let sameMachine (a: Machine) (b: Machine) : bool =
    let mutable same: bool =
        a.Handle = b.Handle && a.Generation = b.Generation && a.Label = b.Label && a.Mode = b.Mode
        && a.State = b.State && a.Mark = b.Mark && a.Detail = b.Detail
        && a.Actions.Length = b.Actions.Length && a.Entries.Length = b.Entries.Length
    if same then
        for i = 0 to a.Actions.Length - 1 do
            if not (sameOffer a.Actions.[i] b.Actions.[i]) then same <- false
        for i = 0 to a.Entries.Length - 1 do
            if not (sameApp a.Entries.[i] b.Entries.[i]) then same <- false
    same

let sameSource (a: Source) (b: Source) : bool =
    let mutable same: bool =
        a.Handle = b.Handle && a.Label = b.Label
        && a.Actions.Length = b.Actions.Length && a.Machines.Length = b.Machines.Length
    if same then
        for i = 0 to a.Actions.Length - 1 do
            if not (sameOffer a.Actions.[i] b.Actions.[i]) then same <- false
        for i = 0 to a.Machines.Length - 1 do
            if not (sameMachine a.Machines.[i] b.Machines.[i]) then same <- false
    same

let invokeSurvives (handle: int64) (values: string[]) : bool =
    match decodeRequest (encodeRequest (Invoke (handle, values))) with
    | Some request ->
        match request with
        | Invoke (gotHandle, gotValues) -> gotHandle = handle && sameStrings gotValues values
        | _ -> false
    | None -> false

/// 0 snapshot, 1 invoke, 2 open, 3 pin, 4 unpin, -1 undecodable.
let requestKind (request: Request) : int =
    match decodeRequest (encodeRequest request) with
    | Some decoded ->
        match decoded with
        | Snapshot -> 0
        | Invoke (_, _) -> 1
        | OpenApp handle -> if handle = 9007199254740993L then 2 else -1
        | PinApp handle -> if handle = 9007199254740993L then 3 else -1
        | UnpinApp handle -> if handle = 9007199254740993L then 4 else -1
    | None -> -1

/// The text of a decoded status or catalog error, tagged by which it was.
let replyText (reply: Reply) : string =
    match decodeReply (encodeReply reply) with
    | Some decoded ->
        match decoded with
        | Status result ->
            match result with
            | Ok text -> "ok:" + text
            | Error text -> "error:" + text
        | Catalog result ->
            match result with
            | Ok _ -> "catalog"
            | Error text -> "catalog error:" + text
    | None -> "undecodable"

let requestDecodes (text: string) : bool =
    match decodeRequest text with
    | Some _ -> true
    | None -> false

let replyDecodes (text: string) : bool =
    match decodeReply text with
    | Some _ -> true
    | None -> false

let sampleSource () : Source =
    let odd: Field =
        { Key = nasty ()
          Label = unicode ()
          Kind = Choice
          Value = nasty ()
          Choices = [| ""; nasty (); unicode () |]
          Min = -2147483647
          Max = 2147483647 }
    let offer: Offer =
        { Handle = 9007199254740993L
          Label = nasty ()
          Detail = unicode ()
          Section = nasty ()
          Destructive = true
          Fields = [| odd; field "" Text "" (noStrings ()) 0 0 |] }
    let plain: Offer =
        { Handle = 2L; Label = ""; Detail = ""; Section = ""; Destructive = false; Fields = noFields () }
    let first: App =
        { Handle = 3L; Label = unicode (); Detail = nasty (); Pinnable = true; Pinned = false }
    let second: App = { Handle = 4L; Label = ""; Detail = ""; Pinnable = false; Pinned = true }
    let machine: Machine =
        { Handle = 5L
          Generation = 9007199254740995L
          Label = nasty ()
          Mode = unicode ()
          State = "s;"
          Mark = "|m"
          Detail = ""
          Actions = [| offer; plain |]
          Entries = [| first; second |] }
    { Handle = 6L; Label = unicode (); Actions = [| plain; offer |]; Machines = [| machine |] }

let testCodec (t: Checks) : unit =
    expect t 101 (requestKind Snapshot = 0)
    expect t 102 (requestKind (OpenApp 9007199254740993L) = 2)
    expect t 103 (requestKind (PinApp 9007199254740993L) = 3)
    expect t 104 (requestKind (UnpinApp 9007199254740993L) = 4)
    expect t 105 (invokeSurvives 9007199254740993L [| nasty (); ""; unicode (); "plain" |])
    // No values and one empty value are different requests.
    expect t 106 (invokeSurvives 1L (noStrings ()))
    expect t 107 (invokeSurvives 1L [| "" |])
    expect t 108 (invokeSurvives 1L [| ""; "" |])

    expect t 110 (replyText (Status (Ok (nasty ()))) = "ok:" + nasty ())
    expect t 111 (replyText (Status (Error (unicode ()))) = "error:" + unicode ())
    expect t 112 (replyText (Status (Ok "")) = "ok:")
    expect t 113 (replyText (Catalog (Error (nasty ()))) = "catalog error:" + nasty ())

    let source: Source = sampleSource ()
    let encoded: string = encodeReply (Catalog (Ok [| source |]))
    match decodeReply encoded with
    | Some reply ->
        let decoded: Source[] = sourcesIn reply
        expect t 114 (decoded.Length = 1)
        if decoded.Length = 1 then expect t 115 (sameSource source decoded.[0])
    | None -> expect t 116 false
    expect t 117 (replyText (Catalog (Ok [||])) = "catalog")

    // A shortened frame must not become a different valid one.
    let request: string = encodeRequest (Invoke (12L, [| "one"; unicode (); "three" |]))
    for n = 0 to request.Length - 1 do
        expect t 120 (not (requestDecodes (request.Substring(0, n))))
    // A stride keeps the garbage from this loop small in the rbtc heap.
    let mutable cut: int = 0
    while cut < encoded.Length do
        expect t 121 (not (replyDecodes (encoded.Substring(0, cut))))
        cut <- cut + 7
    expect t 122 (not (replyDecodes (encoded.Substring(0, encoded.Length - 1))))
    expect t 123 (not (requestDecodes "") && not (replyDecodes ""))
    expect t 124 (not (requestDecodes "not a frame") && not (replyDecodes "not a frame"))

// ---- 2xx: delegation --------------------------------------------------------

let containsText (text: string) (needle: string) : bool =
    let mutable found: bool = false
    let mutable at: int = 0
    while not found && at + needle.Length <= text.Length do
        let mutable i: int = 0
        while i < needle.Length && text.[at + i] = needle.[i] do i <- i + 1
        if i = needle.Length then found <- true
        at <- at + 1
    found

let testDelegation (t: Checks) : unit =
    let a: Fixture = fixture "Alpha"
    let b: Fixture = fixture "Beta"
    let server: MachineServer.Server = serverOf a b (newStore ())
    let lane: MachineServer.Lane = fullLane server

    // Same provider label and machine id, still two separate machines.
    let first: Source[] = catalog lane
    expect t 201 (first.Length = 2)
    expect t 202 (machineHandle first "Alpha" <> -1L && machineHandle first "Beta" <> -1L)
    expect t 203 (machineHandle first "Alpha" <> machineHandle first "Beta")
    expect t 204 (sourceHandle first "Alpha" <> sourceHandle first "Beta")
    expect t 205 (accepted (send lane (Invoke (limitsHandle first "Beta", goodValues ()))))
    expect t 206 (b.Mutations = 1 && touched b = 1 && touched a = 0)
    expect t 207 (accepted (send lane (OpenApp (appHandle (catalog lane) "Alpha" "Shell"))))
    expect t 208 (a.Launches = 1 && touched a = 1 && touched b = 1)
    expect t 209 (accepted (send lane (Invoke (createHandle (catalog lane) "Beta", [| "new" |]))))
    expect t 210 (b.Created = 1 && touched b = 2 && touched a = 1)

    let wire: string = encodeReply (MachineServer.dispatch lane Snapshot)
    expect t 211 (not (containsText wire "raw-machine"))
    expect t 212 (not (containsText wire "raw-shell"))

    // A child lane sees only what it was given.
    let child: MachineServer.Lane = MachineServer.createLane server (fun (token: int64) -> token = 1L)
    let parentView: Source[] = catalog lane
    let betaLimits: int64 = limitsHandle parentView "Beta"
    let betaCreate: int64 = createHandle parentView "Beta"
    let betaShell: int64 = appHandle parentView "Beta" "Shell"
    let alphaLimits: int64 = limitsHandle parentView "Alpha"
    let alphaShell: int64 = appHandle parentView "Alpha" "Shell"
    expect t 220 (betaLimits <> -1L && betaCreate <> -1L && betaShell <> -1L)
    expect t 221 (alphaLimits <> -1L && alphaShell <> -1L)

    // Before its first snapshot the child has been offered nothing at all, so
    // every handle taken from the parent's lane is a forgery.
    let beforeA: int = touched a
    let beforeB: int = touched b
    expect t 222 (rejected (send child (Invoke (alphaLimits, goodValues ()))))
    expect t 223 (rejected (send child (OpenApp alphaShell)))
    expect t 224 (rejected (send child (Invoke (betaLimits, goodValues ()))))
    expect t 225 (rejected (send child (OpenApp betaShell)))
    expect t 226 (touched a = beforeA && touched b = beforeB)

    let childView: Source[] = catalog child
    expect t 230 (childView.Length = 1 && machineHandle childView "Alpha" <> -1L)
    expect t 231 (machineHandle childView "Beta" = -1L)

    // Handles may coincide between lanes, so only the effect is certain here:
    // nothing the child sends can reach Beta.
    send child (Invoke (betaLimits, goodValues ())) |> ignore
    catalog child |> ignore
    send child (Invoke (betaCreate, [| "x" |])) |> ignore
    catalog child |> ignore
    send child (OpenApp betaShell) |> ignore
    catalog child |> ignore
    send child (PinApp betaShell) |> ignore
    expect t 232 (touched b = beforeB)

    let childAgain: Source[] = catalog child
    let ownBefore: int = a.Mutations
    expect t 233 (accepted (send child (Invoke (limitsHandle childAgain "Alpha", goodValues ()))))
    expect t 234 (a.Mutations = ownBefore + 1 && touched b = beforeB)

    catalog child |> ignore
    let steady: int = touched a
    expect t 235 (rejected (send child (Invoke (0L, goodValues ()))))
    expect t 236 (rejected (send child (Invoke (-1L, goodValues ()))))
    expect t 237 (rejected (send child (OpenApp 9223372036854775807L)))
    expect t 238 (touched a = steady && touched b = beforeB)

// ---- 3xx: handle lifetime ---------------------------------------------------

let testLifetime (t: Checks) : unit =
    let a: Fixture = fixture "Alpha"
    let b: Fixture = fixture "Beta"
    let server: MachineServer.Server = serverOf a b (newStore ())
    let lane: MachineServer.Lane = fullLane server

    let first: Source[] = catalog lane
    let second: Source[] = catalog lane
    expect t 301 (sourceHandle first "Alpha" <> -1L && sourceHandle first "Alpha" = sourceHandle second "Alpha")
    expect t 302 (machineHandle first "Alpha" <> -1L && machineHandle first "Alpha" = machineHandle second "Alpha")

    // Offers and apps from before the refresh are dead.
    expect t 303 (limitsHandle first "Alpha" <> -1L && appHandle first "Alpha" "Shell" <> -1L)
    expect t 304 (rejected (send lane (Invoke (limitsHandle first "Alpha", goodValues ()))))
    catalog lane |> ignore
    expect t 305 (rejected (send lane (OpenApp (appHandle first "Alpha" "Shell"))))
    expect t 306 (touched a = 0 && touched b = 0)

    // An offer works once, whether or not the provider succeeds.
    let offer: int64 = limitsHandle (catalog lane) "Alpha"
    expect t 310 (accepted (send lane (Invoke (offer, goodValues ()))))
    expect t 311 (rejected (send lane (Invoke (offer, goodValues ()))))
    expect t 312 (a.Mutations = 1)
    a.Refuse <- true
    let refused: int64 = limitsHandle (catalog lane) "Alpha"
    expect t 313 (rejected (send lane (Invoke (refused, goodValues ()))))
    expect t 314 (a.Mutations = 2)
    a.Refuse <- false
    expect t 315 (rejected (send lane (Invoke (refused, goodValues ()))))
    expect t 316 (a.Mutations = 2)

    let app: int64 = appHandle (catalog lane) "Alpha" "Shell"
    expect t 317 (accepted (send lane (OpenApp app)))
    expect t 318 (rejected (send lane (OpenApp app)))
    expect t 319 (a.Launches = 1)

    // One lane's refresh leaves another lane's handles alone.
    let other: MachineServer.Lane = fullLane server
    let held: int64 = limitsHandle (catalog other) "Beta"
    catalog lane |> ignore
    expect t 320 (accepted (send other (Invoke (held, goodValues ()))))
    expect t 321 (b.Mutations = 1)

// ---- 4xx: changes under a held handle ---------------------------------------

/// Take handles, let the provider change, then use them.
let refusedAfter (t: Checks) (code: int) (change: Fixture -> unit) (alsoApp: bool) : unit =
    let a: Fixture = fixture "Alpha"
    let b: Fixture = fixture "Beta"
    let lane: MachineServer.Lane = fullLane (serverOf a b (newStore ()))
    let other: MachineServer.Lane = fullLane (serverOf a b (newStore ()))
    let offer: int64 = limitsHandle (catalog lane) "Alpha"
    let app: int64 = appHandle (catalog other) "Alpha" "Shell"
    expect t code (offer <> -1L && app <> -1L)
    change a
    expect t (code + 1) (rejected (send lane (Invoke (offer, goodValues ()))))
    if alsoApp then expect t (code + 2) (rejected (send other (OpenApp app)))
    // In particular it must not fall through to the other "raw-machine".
    expect t (code + 3) (touched a = 0 && touched b = 0)

let testChanges (t: Checks) : unit =
    refusedAfter t 400 (fun (fx: Fixture) -> fx.Alive <- false) true
    refusedAfter t 410 (fun (fx: Fixture) -> fx.Gen <- 2L) true
    // The values sent remain valid under each changed descriptor.
    refusedAfter t 420 (fun (fx: Fixture) -> fx.Variant <- 1) false
    refusedAfter t 430 (fun (fx: Fixture) -> fx.Variant <- 2) false
    refusedAfter t 440 (fun (fx: Fixture) -> fx.Variant <- 3) false
    refusedAfter t 450 (fun (fx: Fixture) -> fx.Variant <- 4) false
    refusedAfter t 460 (fun (fx: Fixture) -> fx.Variant <- 5) false

    // A removed entry cannot be opened, and a vanished machine is not listed.
    let a: Fixture = fixture "Alpha"
    let b: Fixture = fixture "Beta"
    let lane: MachineServer.Lane = fullLane (serverOf a b (newStore ()))
    let app: int64 = appHandle (catalog lane) "Alpha" "Shell"
    expect t 470 (app <> -1L)
    a.HasShell <- false
    expect t 471 (rejected (send lane (OpenApp app)))
    a.Alive <- false
    let gone: Source[] = catalog lane
    expect t 472 (machineHandle gone "Alpha" = -1L && machineHandle gone "Beta" <> -1L)
    expect t 473 (touched a = 0 && touched b = 0)

// ---- 5xx: fields ------------------------------------------------------------

let testFields (t: Checks) : unit =
    let a: Fixture = fixture "Alpha"
    let b: Fixture = fixture "Beta"
    let lane: MachineServer.Lane = fullLane (serverOf a b (newStore ()))
    // Each attempt uses a fresh offer, so only the values can be at fault.
    let attempt (values: string[]) : Reply =
        send lane (Invoke (limitsHandle (catalog lane) "Alpha", values))
    let refuse (code: int) (values: string[]) : unit =
        let before: int = a.Mutations
        expect t code (rejected (attempt values) && a.Mutations = before)
    let allow (code: int) (values: string[]) : unit =
        let before: int = a.Mutations
        expect t code (accepted (attempt values) && a.Mutations = before + 1)

    allow 501 (goodValues ())
    allow 502 [| "web"; "0"; "0"; "slow" |]
    allow 503 [| "web"; "10"; "1"; "fast" |]
    expect t 504 (a.LastText = "web" && a.LastNumber = "10")

    refuse 510 (noStrings ())
    refuse 511 [| "web"; "5"; "1" |]
    refuse 512 [| "web"; "5"; "1"; "fast"; "extra" |]
    refuse 513 [| "web"; "11"; "1"; "fast" |]
    refuse 514 [| "web"; "-1"; "1"; "fast" |]
    refuse 515 [| "web"; ""; "1"; "fast" |]
    refuse 516 [| "web"; "-"; "1"; "fast" |]
    refuse 517 [| "web"; "5x"; "1"; "fast" |]
    refuse 518 [| "web"; "4294967301"; "1"; "fast" |] // 5 after 32-bit wrap
    refuse 519 [| "web"; "18446744073709551621"; "1"; "fast" |] // 5 after 64-bit wrap
    refuse 520 [| "web"; "5"; "2"; "fast" |]
    refuse 521 [| "web"; "5"; "true"; "fast" |]
    refuse 522 [| "web"; "5"; ""; "fast" |]
    refuse 523 [| "web"; "5"; "1"; "Fast" |]
    refuse 524 [| "web"; "5"; "1"; "fas" |]
    refuse 525 [| "web"; "5"; "1"; "" |]

    // Refusals left the action itself usable, and nothing reached Beta.
    allow 530 (goodValues ())
    expect t 531 (touched b = 0)

// ---- 6xx: pins --------------------------------------------------------------

let opens (pin: Pin) : bool =
    match pin.Open () with
    | Ok _ -> true
    | Error _ -> false

/// How many of the server's pins name this grant and entry.
let countPins (server: MachineServer.Server) (token: int64) (entryId: string) : int =
    let listed: Pin[] = MachineServer.pins server
    let mutable count: int = 0
    for i = 0 to listed.Length - 1 do
        if listed.[i].Provider = token && listed.[i].Entry = entryId then count <- count + 1
    count

let testPins (t: Checks) : unit =
    let a: Fixture = fixture "Alpha"
    let b: Fixture = fixture "Beta"
    let store: Store = newStore ()
    let server: MachineServer.Server = serverOf a b store
    let lane: MachineServer.Lane = fullLane server

    let first: Source[] = catalog lane
    expect t 601 (pinnedFlag first "Alpha" "Shell" = 0)
    expect t 602 (accepted (send lane (PinApp (appHandle first "Alpha" "Shell"))))
    expect t 603 (store.Adds = 1 && touched a = 0)
    let after: Source[] = catalog lane
    expect t 604 (pinnedFlag after "Alpha" "Shell" = 1)
    // Beta has the same machine and entry ids.
    expect t 605 (pinnedFlag after "Beta" "Shell" = 0)
    expect t 606 (countPins server 1L "raw-shell" = 1)

    // Not pinnable: refused, never listed, but still opens.
    expect t 610 (appHandle after "Alpha" "Console" <> -1L)
    expect t 611 (rejected (send lane (PinApp (appHandle after "Alpha" "Console"))))
    expect t 612 (store.Adds = 1 && countPins server 1L "raw-console" = 0)
    expect t 613 (accepted (send lane (OpenApp (appHandle (catalog lane) "Alpha" "Console"))))
    expect t 614 (a.Launches = 1)

    match store.Held with
    | [] -> expect t 620 false
    | pin :: _ ->
        expect t 621 (pin.Provider = 1L && pin.Machine = "raw-machine")
        expect t 622 (pin.Generation = 1L && pin.Entry = "raw-shell")
        expect t 623 (opens pin && a.Launches = 2)
        // Unlike handles, a pin lasts, including across start and stop.
        a.Running <- true
        expect t 624 (opens pin && a.Launches = 3)
        a.HasShell <- false
        expect t 625 (not (opens pin) && a.Launches = 3)
        a.HasShell <- true
        a.Alive <- false
        expect t 626 (not (opens pin) && a.Launches = 3)
        a.Alive <- true
        a.Gen <- 2L
        expect t 627 (not (opens pin) && a.Launches = 3)
        expect t 628 (pinnedFlag (catalog lane) "Alpha" "Shell" = 0)
        expect t 629 (touched b = 0)

    // Pin and unpin through the lane.
    expect t 640 (accepted (send lane (PinApp (appHandle (catalog lane) "Beta" "Shell"))))
    let pinned: Source[] = catalog lane
    expect t 641 (pinnedFlag pinned "Beta" "Shell" = 1)
    expect t 642 (accepted (send lane (UnpinApp (appHandle pinned "Beta" "Shell"))))
    expect t 643 (pinnedFlag (catalog lane) "Beta" "Shell" = 0)

    // Without a store there is nowhere to pin.
    let grants: struct (int64 * Provider)[] = [| struct (1L, providerOf a) |]
    let bare: MachineServer.Lane = fullLane (MachineServer.create grants None)
    let bareApp: int64 = appHandle (catalog bare) "Alpha" "Shell"
    expect t 650 (bareApp <> -1L && rejected (send bare (PinApp bareApp)))

// ---- 7xx: revocation --------------------------------------------------------

let testRevocation (t: Checks) : unit =
    let a: Fixture = fixture "Alpha"
    let b: Fixture = fixture "Beta"
    let store: Store = newStore ()
    let server: MachineServer.Server = serverOf a b store
    let lane: MachineServer.Lane = fullLane server
    let other: MachineServer.Lane = fullLane server

    expect t 701 (accepted (send lane (PinApp (appHandle (catalog lane) "Beta" "Shell"))))
    let offer: int64 = limitsHandle (catalog lane) "Beta"
    let app: int64 = appHandle (catalog other) "Beta" "Shell"
    expect t 702 (offer <> -1L && app <> -1L)
    MachineServer.revoke server 2L
    expect t 703 (rejected (send lane (Invoke (offer, goodValues ()))))
    expect t 704 (rejected (send other (OpenApp app)))
    match store.Held with
    | [] -> expect t 705 false
    | pin :: _ -> expect t 706 (pin.Provider = 2L && not (opens pin))
    expect t 707 (touched b = 0)
    expect t 708 (countPins server 2L "raw-shell" = 0)

    // The other grant is unaffected, on old lanes and new ones.
    let left: Source[] = catalog lane
    expect t 710 (machineHandle left "Beta" = -1L)
    expect t 711 (accepted (send lane (Invoke (limitsHandle left "Alpha", goodValues ()))))
    let fresh: Source[] = catalog (fullLane server)
    expect t 712 (machineHandle fresh "Beta" = -1L && machineHandle fresh "Alpha" <> -1L)

    // Closing one lane ends only that lane.
    let closing: int64 = limitsHandle (catalog lane) "Alpha"
    let surviving: int64 = limitsHandle (catalog other) "Alpha"
    expect t 720 (closing <> -1L && surviving <> -1L)
    MachineServer.close lane
    expect t 721 (rejected (send lane (Invoke (closing, goodValues ()))))
    expect t 722 ((catalog lane).Length = 0)
    expect t 723 (a.Mutations = 1)
    expect t 724 (accepted (send other (Invoke (surviving, goodValues ()))))
    expect t 725 (a.Mutations = 2)

    let last: int64 = limitsHandle (catalog other) "Alpha"
    expect t 730 (last <> -1L)
    MachineServer.closeServer server
    expect t 731 (rejected (send other (Invoke (last, goodValues ()))))
    expect t 732 (a.Mutations = 2 && touched b = 0)

// ---- 8xx: actor framing -----------------------------------------------------
// Plays the trusted host: moves whole frames through the client's word protocol.

let word (tag: int) (low: int64) : int64 = (int64 tag <<< 56) ||| low

let readRequest (client: Client) : string =
    let length: int = int (step client (word PollTag 0L))
    let chars: char[] = Array.zeroCreate<char> length
    let mutable at: int = 0
    while at < length do
        let units: int64 = step client (word ReadTag (int64 at))
        for i = 0 to 2 do
            if at + i < length then
                chars.[at + i] <- char (int ((units >>> (16 * i)) &&& 0xFFFFL))
        at <- at + 3
    System.String(chars)

let unitOf (text: string) (at: int) : int64 =
    if at < text.Length then int64 (int text.[at]) else 0L

/// Announces the full length but delivers only the first `count` units.
let writeResponse (client: Client) (text: string) (count: int) : unit =
    step client (word BeginTag (int64 text.Length)) |> ignore
    let mutable at: int = 0
    while at < count do
        let units: int64 =
            unitOf text at ||| (unitOf text (at + 1) <<< 16) ||| (unitOf text (at + 2) <<< 32)
        step client (word WriteTag units) |> ignore
        at <- at + 3
    step client (word EndTag 0L) |> ignore

/// Serve the client's one queued request and take its reply.
let serve (lane: MachineServer.Lane) (client: Client) : Reply option =
    match decodeRequest (readRequest client) with
    | Some request ->
        let text: string = encodeReply (MachineServer.dispatch lane request)
        writeResponse client text text.Length
        takeReply client
    | None -> None

let served (reply: Reply option) : Reply =
    match reply with
    | Some value -> value
    | None -> Status (Error "no reply")

let isCatalogError (reply: Reply option) : bool =
    match reply with
    | Some value ->
        match value with
        | Catalog result ->
            match result with
            | Ok _ -> false
            | Error _ -> true
        | Status _ -> false
    | None -> false

let testFraming (t: Checks) : unit =
    let a: Fixture = fixture "Alpha"
    let b: Fixture = fixture "Beta"
    let lane: MachineServer.Lane = fullLane (serverOf a b (newStore ()))
    let client: Client = createClient ()
    expect t 801 (not (busy client) && step client (word PollTag 0L) = 0L)

    snapshot client
    expect t 802 (busy client && step client (word PollTag 0L) > 0L)
    let sources: Source[] = sourcesIn (served (serve lane client))
    expect t 803 (sources.Length = 2 && not (busy client))

    // Separators and non-ASCII text arrive exactly.
    let text: string = "a;b|3:\u00e9\u6f22\ud83d\ude42"
    invoke client (limitsHandle sources "Alpha") [| text; "7"; "1"; "slow" |]
    expect t 804 (accepted (served (serve lane client)))
    expect t 805 (a.Mutations = 1 && a.LastText = text && a.LastNumber = "7")

    // A request that has been read is not offered to the host again.
    snapshot client
    expect t 810 (readRequest client <> "")
    expect t 811 (step client (word PollTag 0L) = 0L && busy client)

    // A short response is an error of the kind asked for, not a partial list.
    let reply: string = encodeReply (MachineServer.dispatch lane Snapshot)
    writeResponse client reply (reply.Length - 6)
    expect t 812 (isCatalogError (takeReply client))

    // As is a response of the wrong kind.
    snapshot client
    readRequest client |> ignore
    let wrong: string = encodeReply (Status (Ok "done"))
    writeResponse client wrong wrong.Length
    expect t 813 (isCatalogError (takeReply client))

    // The client recovers, and each reply is taken once.
    snapshot client
    let again: Source[] = sourcesIn (served (serve lane client))
    expect t 814 (again.Length = 2)
    match takeReply client with
    | Some _ -> expect t 815 false
    | None -> ()
    openApp client (appHandle again "Beta" "Shell")
    expect t 816 (accepted (served (serve lane client)))
    expect t 817 (b.Launches = 1 && touched b = 1 && touched a = 1)

let main (_arg: int) : int =
    let t: Checks = { Failed = 0 }
    testCodec t
    testDelegation t
    testLifetime t
    testChanges t
    testFields t
    testPins t
    testRevocation t
    testFraming t
    t.Failed
