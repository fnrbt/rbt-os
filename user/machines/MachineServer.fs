module MachineServer

// Parent side of the machine manager. The parent delegates providers under
// opaque grant tokens; each lane sees a fixed subset of them through numeric
// handles which mean nothing on any other lane. Provider ids, tokens and
// closures never leave this process.
//
// A handle is only a claim. Before anything runs, the machine, its generation
// and the action or entry are looked up again in the provider's live answer.

#if RBT && !HOST_TEST
// First, so that nothing in it shadows a protocol name.
open Base
#endif
open MachineProtocol

/// Longest accepted field value, whatever the provider declares.
[<Literal>]
let private MaxValueChars = 4096

[<Literal>]
let private Stale = "This item has changed. Try again."
[<Literal>]
let private LaneClosed = "Machine access has been closed."

// These hold closures, tokens and provider ids, so none of them can be read or
// built outside this file.

type private Grant =
    { Token: int64
      Source: Provider
      mutable Revoked: bool
      mutable Shutdown: (unit -> unit) option }

/// A grant as one lane knows it. Retired is set the first time Allow is seen
/// to refuse, and never cleared.
type private LaneGrant =
    { Grant: Grant
      Handle: int64
      Allow: int64 -> bool
      mutable Retired: bool }

type private MachineName =
    { Token: int64
      Id: string
      Handle: int64 }

/// Offer is a private copy of what the client was shown. Machine is "" and
/// Generation 0 for a provider-wide action.
type private ActionRef =
    { Owner: LaneGrant
      Machine: string
      Generation: int64
      Index: int
      Offer: Offer
      Run: string[] -> Result<string,string> }

/// Pinnable and Pinned are what the client was shown.
type private AppRef =
    { Owner: LaneGrant
      Machine: string
      Generation: int64
      Entry: string
      Handle: int64
      Pinnable: bool
      Pinned: bool
      Start: unit -> Result<string,string> }

/// Shared by every lane of one server.
type private Core =
    { mutable NextHandle: int64
      Pins: Pins option
      mutable Changed: (unit -> unit) option
      /// A change which Changed has not yet been told about.
      mutable Dirty: bool
      mutable Notifying: bool
      /// Depth of running pin enumerations.
      mutable Enumerating: int }

type Lane =
    private
        { Core: Core
          Grants: LaneGrant[]
          mutable Names: ResizeArray<MachineName>
          Actions: ResizeArray<ActionRef>
          Apps: ResizeArray<AppRef>
#if RBT && !HOST_TEST
          mutable Port: MachineTransport.Port option
#endif
          mutable Closed: bool }

type Server =
    private
        { Core: Core
          Grants: Grant[]
          Lanes: ResizeArray<Lane>
          mutable Closed: bool }

let private nextHandle (core: Core) : int64 =
    let handle : int64 = core.NextHandle
    core.NextHandle <- handle + 1L
    handle

// ── change notice ────────────────────────────────────────

/// Changes made by the callback itself, or during a pin enumeration, are
/// reported once that has finished rather than from inside it.
let private flushChanges (core: Core) : unit =
    if core.Enumerating = 0 && not core.Notifying then
        core.Notifying <- true
        try
            while core.Dirty do
                core.Dirty <- false
                match core.Changed with
                | Some callback -> callback ()
                | None -> ()
        finally
            core.Notifying <- false

let private notify (core: Core) : unit =
    core.Dirty <- true
    flushChanges core

/// Call back after every revocation, and after every command whether or not it
/// succeeded. There is one callback; a later registration replaces it.
let onChanged (server: Server) (callback: unit -> unit) : unit =
    server.Core.Changed <- Some callback

// ── descriptors ──────────────────────────────────────────

let private copyStrings (source: string[]) : string[] =
    let copy : string[] = Array.zeroCreate<string> source.Length
    for i = 0 to source.Length - 1 do copy.[i] <- source.[i]
    copy

let private copyFields (source: Field[]) : Field[] =
    let copy : ResizeArray<Field> = ResizeArray<Field>()
    for i = 0 to source.Length - 1 do
        let f : Field = source.[i]
        let field : Field =
            { Key = f.Key; Label = f.Label; Kind = f.Kind; Value = f.Value
              Choices = copyStrings f.Choices; Min = f.Min; Max = f.Max }
        copy.Add field
    copy.ToArray()

/// fields becomes part of the offer without being copied.
let private offerOf (handle: int64) (action: Action) (fields: Field[]) : Offer =
    { Handle = handle
      Label = action.Label
      Detail = action.Detail
      Section = action.Section
      Destructive = action.Destructive
      Fields = fields }

let private sameStrings (a: string[]) (b: string[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable same : bool = true
        for i = 0 to a.Length - 1 do
            if a.[i] <> b.[i] then same <- false
        same

let private sameField (a: Field) (b: Field) : bool =
    a.Key = b.Key && a.Label = b.Label && a.Kind = b.Kind && a.Value = b.Value
    && a.Min = b.Min && a.Max = b.Max && sameStrings a.Choices b.Choices

let private sameAction (offer: Offer) (action: Action) : bool =
    if offer.Label <> action.Label || offer.Detail <> action.Detail
       || offer.Section <> action.Section
       || offer.Destructive <> action.Destructive
       || offer.Fields.Length <> action.Fields.Length then false
    else
        let mutable same : bool = true
        for i = 0 to offer.Fields.Length - 1 do
            if not (sameField offer.Fields.[i] action.Fields.[i]) then same <- false
        same

// ── field values ─────────────────────────────────────────

/// Fields are single-line, so control characters are never valid.
let private printable (s: string) : bool =
    let mutable ok : bool = true
    for i = 0 to s.Length - 1 do
        let c : int = int s.[i]
        if c < 32 || c = 127 then ok <- false
    ok

/// Decimal with an optional leading '-', within min..max. The running value is
/// checked at every digit, so it cannot overflow.
let private decimalWithin (s: string) (min: int) (max: int) : bool =
    let negative : bool = s.Length > 0 && s.[0] = '-'
    let start : int = if negative then 1 else 0
    if s.Length = start then false
    else
        let mutable ok : bool = true
        let mutable value : int64 = 0L
        let mutable i : int = start
        while ok && i < s.Length do
            let digit : int = int s.[i] - 48
            if digit < 0 || digit > 9 then ok <- false
            else
                value <- value * 10L + int64 digit
                if value > 2147483648L then ok <- false
            i <- i + 1
        let signed : int64 = if negative then 0L - value else value
        ok && signed >= int64 min && signed <= int64 max

let private containsString (items: string[]) (value: string) : bool =
    let mutable found : bool = false
    for i = 0 to items.Length - 1 do
        if items.[i] = value then found <- true
    found

/// For text, Min and Max bound the length. Max = 0 declares no limit.
let private validValue (field: Field) (value: string) : bool =
    if value.Length > MaxValueChars then false
    elif field.Kind = Text then
        printable value && value.Length >= field.Min
        && (field.Max = 0 || value.Length <= field.Max)
    elif field.Kind = Number then decimalWithin value field.Min field.Max
    elif field.Kind = Toggle then value = "0" || value = "1"
    elif field.Kind = Choice then containsString field.Choices value
    else false

/// "" if every value is acceptable, otherwise what to tell the user.
let private checkValues (fields: Field[]) (values: string[]) : string =
    if fields.Length <> values.Length then "The wrong number of values was supplied."
    else
        let mutable problem : string = ""
        for i = 0 to fields.Length - 1 do
            if problem = "" && not (validValue fields.[i] values.[i]) then
                problem <- "Invalid value for " + fields.[i].Label + "."
        problem

// ── live lookup ──────────────────────────────────────────
// An id used twice is ambiguous, so neither holder is offered or resolved.

let private usableInstance (items: Instance[]) (index: int) : bool =
    let item : Instance = items.[index]
    if item.Id = "" || item.Generation <= 0L then false
    else
        let mutable unique : bool = true
        for i = 0 to items.Length - 1 do
            if i <> index && items.[i].Id = item.Id then unique <- false
        unique

let private usableEntry (items: Entry[]) (index: int) : bool =
    let item : Entry = items.[index]
    if item.Id = "" then false
    else
        let mutable unique : bool = true
        for i = 0 to items.Length - 1 do
            if i <> index && items.[i].Id = item.Id then unique <- false
        unique

let private findInstance (grant: Grant) (id: string) (generation: int64) : Instance option =
    if grant.Revoked then None
    else
        let items : Instance[] = grant.Source.Instances ()
        let mutable found : int = -1
        for i = 0 to items.Length - 1 do
            if items.[i].Id = id && items.[i].Generation = generation && usableInstance items i then
                found <- i
        if found < 0 || grant.Revoked then None else Some items.[found]

let private findEntry (instance: Instance) (id: string) : Entry option =
    let items : Entry[] = instance.Entries
    let mutable found : int = -1
    for i = 0 to items.Length - 1 do
        if items.[i].Id = id && usableEntry items i then found <- i
    if found < 0 then None else Some items.[found]

// ── pins ─────────────────────────────────────────────────

/// A pin outlives any snapshot, so it carries no authority of its own: each
/// Open needs the grant, generation and entry to be current and still pinnable.
let private openPinned (grant: Grant) (machine: string) (generation: int64) (entry: string)
                       : Result<string,string> =
    match findInstance grant machine generation with
    | None -> Error "This pinned app is no longer available."
    | Some instance ->
        match findEntry instance entry with
        | Some live when live.Pinnable -> live.Open ()
        | _ -> Error "This pinned app is no longer available."

let private pinLabel (grant: Grant) (instance: Instance) (entry: Entry) : string =
    let mark : string = if instance.Mark = "" then "" else " [" + instance.Mark + "]"
    entry.Label + " - " + instance.Label + mark + " (" + grant.Source.Label + ")"

let private pinOf (grant: Grant) (instance: Instance) (entry: Entry) : Pin =
    let machine : string = instance.Id
    let generation : int64 = instance.Generation
    let entryId : string = entry.Id
    { Provider = grant.Token
      Machine = machine
      Generation = generation
      Entry = entryId
      Label = pinLabel grant instance entry
      Open = (fun () -> openPinned grant machine generation entryId) }

let private addPins (grant: Grant) (found: ResizeArray<struct (Grant * Pin)>) : unit =
    if not grant.Revoked then
        let instances : Instance[] = grant.Source.Instances ()
        for i = 0 to instances.Length - 1 do
            if usableInstance instances i then
                let instance : Instance = instances.[i]
                for e = 0 to instance.Entries.Length - 1 do
                    if instance.Entries.[e].Pinnable && usableEntry instance.Entries e then
                        found.Add (struct (grant, pinOf grant instance instance.Entries.[e]))

/// Everything which may be pinned now, over all grants. For the parent only:
/// pins carry raw ids.
let pins (server: Server) : Pin[] =
    let core : Core = server.Core
    let found : ResizeArray<struct (Grant * Pin)> = ResizeArray<struct (Grant * Pin)>()
    core.Enumerating <- core.Enumerating + 1
    try
        for g = 0 to server.Grants.Length - 1 do addPins server.Grants.[g] found
    finally
        core.Enumerating <- core.Enumerating - 1
    flushChanges core
    // A provider or the callback may have revoked a grant already visited.
    let result : ResizeArray<Pin> = ResizeArray<Pin>()
    for i = 0 to found.Count - 1 do
        let struct (grant, pin) = found.[i]
        if not grant.Revoked then result.Add pin
    result.ToArray()

// ── lifetime ─────────────────────────────────────────────

let private forget (lane: Lane) : unit =
    lane.Actions.Clear ()
    lane.Apps.Clear ()

/// Idempotent.
let close (lane: Lane) : unit =
    if not lane.Closed then
        lane.Closed <- true
        forget lane
        lane.Names.Clear ()
#if RBT && !HOST_TEST
        match lane.Port with
        | Some port ->
            lane.Port <- None
            MachineTransport.close port
        | None -> ()
#endif

/// A token which is not positive, or is used twice, delegates nothing.
let create (grants: struct (int64 * Provider)[]) (pins: Pins option) : Server =
    let accepted : ResizeArray<Grant> = ResizeArray<Grant>()
    for i = 0 to grants.Length - 1 do
        let struct (token, source) = grants.[i]
        let mutable usable : bool = token > 0L
        for j = 0 to grants.Length - 1 do
            let struct (other, _) = grants.[j]
            if i <> j && other = token then usable <- false
        if usable then
            let grant : Grant = { Token = token; Source = source; Revoked = false; Shutdown = None }
            accepted.Add grant
    let core : Core =
        { NextHandle = 1L
          Pins = pins
          Changed = None
          Dirty = false
          Notifying = false
          Enumerating = 0 }
    { Core = core
      Grants = accepted.ToArray()
      Lanes = ResizeArray<Lane>()
      Closed = false }

/// Register the owner's cleanup once, independently of management lanes and
/// pins. A rejected grant must not leave its provider running either.
let onRevoke (server: Server) (token: int64) (shutdown: unit -> unit) =
    let mutable installed = false
    for grant in server.Grants do
        if grant.Token = token && not grant.Revoked && grant.Shutdown.IsNone then
            grant.Shutdown <- Some shutdown
            installed <- true
    if not installed then shutdown ()

let private shutdownGrant (grant: Grant) =
    let callback = grant.Shutdown
    grant.Shutdown <- None
    Option.iter (fun shutdown -> shutdown ()) callback

/// Takes effect at once, on every lane and every pin. It cannot be undone.
let revoke (server: Server) (token: int64) : unit =
    let mutable changed : bool = false
    for i = 0 to server.Grants.Length - 1 do
        let grant : Grant = server.Grants.[i]
        if grant.Token = token && not grant.Revoked then
            grant.Revoked <- true
            shutdownGrant grant
            changed <- true
    // Drop the captured closures too, and with them whatever they hold.
    for l = 0 to server.Lanes.Count - 1 do
        let lane : Lane = server.Lanes.[l]
        for i = lane.Actions.Count - 1 downto 0 do
            if lane.Actions.[i].Owner.Grant.Token = token then lane.Actions.RemoveAt i
        for i = lane.Apps.Count - 1 downto 0 do
            if lane.Apps.[i].Owner.Grant.Token = token then lane.Apps.RemoveAt i
    if changed then notify server.Core

let private dropClosedLanes (server: Server) : unit =
    for i = server.Lanes.Count - 1 downto 0 do
        if server.Lanes.[i].Closed then server.Lanes.RemoveAt i

/// The lane's grants are chosen here. allow is asked again on each use, and the
/// first refusal seen is final, so it can narrow the lane but never widen it.
let createLane (server: Server) (allow: int64 -> bool) : Lane =
    let granted : ResizeArray<LaneGrant> = ResizeArray<LaneGrant>()
    if not server.Closed then
        for i = 0 to server.Grants.Length - 1 do
            let grant : Grant = server.Grants.[i]
            if not grant.Revoked && allow grant.Token then
                let item : LaneGrant =
                    { Grant = grant; Handle = nextHandle server.Core; Allow = allow; Retired = false }
                granted.Add item
    let lane : Lane =
        { Core = server.Core
          Grants = granted.ToArray()
          Names = ResizeArray<MachineName>()
          Actions = ResizeArray<ActionRef>()
          Apps = ResizeArray<AppRef>()
#if RBT && !HOST_TEST
          Port = None
#endif
          Closed = server.Closed }
    if not lane.Closed then
        dropClosedLanes server
        server.Lanes.Add lane
    lane

/// Revokes every grant, so pins already handed out stop working as well.
let closeServer (server: Server) : unit =
    if not server.Closed then
        server.Closed <- true
        for i = 0 to server.Grants.Length - 1 do server.Grants.[i].Revoked <- true
        for grant in server.Grants do shutdownGrant grant
        for i = 0 to server.Lanes.Count - 1 do close server.Lanes.[i]
        server.Lanes.Clear ()
        notify server.Core

let private visible (lane: Lane) (item: LaneGrant) : bool =
    if lane.Closed || item.Retired || item.Grant.Revoked then false
    elif not (item.Allow item.Grant.Token) then
        item.Retired <- true
        false
    // Allow is the parent's code, and may itself have closed or revoked.
    else not lane.Closed && not item.Retired && not item.Grant.Revoked

// ── snapshot ─────────────────────────────────────────────

let private machineHandle (lane: Lane) (token: int64) (id: string) : int64 =
    let mutable handle : int64 = 0L
    for i = 0 to lane.Names.Count - 1 do
        let name : MachineName = lane.Names.[i]
        if name.Token = token && name.Id = id then handle <- name.Handle
    if handle = 0L then nextHandle lane.Core else handle

let private offerActions (lane: Lane) (owner: LaneGrant) (machine: string) (generation: int64)
                         (actions: Action[]) : Offer[] =
    let offers : ResizeArray<Offer> = ResizeArray<Offer>()
    for i = 0 to actions.Length - 1 do
        let action : Action = actions.[i]
        let handle : int64 = nextHandle lane.Core
        let item : ActionRef =
            { Owner = owner
              Machine = machine
              Generation = generation
              Index = i
              Offer = offerOf handle action (copyFields action.Fields)
              Run = action.Invoke }
        lane.Actions.Add item
        // For display only. It shares the provider's arrays, never the private
        // copy above, which is the one checked.
        offers.Add (offerOf handle action action.Fields)
    offers.ToArray()

let private offerApps (lane: Lane) (owner: LaneGrant) (instance: Instance) : App[] =
    let apps : ResizeArray<App> = ResizeArray<App>()
    for i = 0 to instance.Entries.Length - 1 do
        if usableEntry instance.Entries i then
            let entry : Entry = instance.Entries.[i]
            let handle : int64 = nextHandle lane.Core
            let mutable pinnable : bool = false
            let mutable pinned : bool = false
            match lane.Core.Pins with
            | Some store ->
                pinnable <- entry.Pinnable
                pinned <- store.Contains (pinOf owner.Grant instance entry)
            | None -> ()
            let item : AppRef =
                { Owner = owner
                  Machine = instance.Id
                  Generation = instance.Generation
                  Entry = entry.Id
                  Handle = handle
                  Pinnable = pinnable
                  Pinned = pinned
                  Start = entry.Open }
            lane.Apps.Add item
            let app : App =
                { Handle = handle; Label = entry.Label; Detail = entry.Detail
                  Pinnable = pinnable; Pinned = pinned }
            apps.Add app
    apps.ToArray()

let private takeSnapshot (lane: Lane) : Result<Source[],string> =
    forget lane
    let sources : ResizeArray<Source> = ResizeArray<Source>()
    // Rebuilt each time, so a machine which has gone also loses its handle.
    let names : ResizeArray<MachineName> = ResizeArray<MachineName>()
    for g = 0 to lane.Grants.Length - 1 do
        let owner : LaneGrant = lane.Grants.[g]
        if visible lane owner then
            let actions : Action[] = owner.Grant.Source.Actions ()
            let instances : Instance[] = owner.Grant.Source.Instances ()
            // Either callback may have revoked the grant.
            if visible lane owner then
                let offers : Offer[] = offerActions lane owner "" 0L actions
                let machines : ResizeArray<Machine> = ResizeArray<Machine>()
                for i = 0 to instances.Length - 1 do
                    if usableInstance instances i then
                        let instance : Instance = instances.[i]
                        let handle : int64 = machineHandle lane owner.Grant.Token instance.Id
                        let name : MachineName =
                            { Token = owner.Grant.Token; Id = instance.Id; Handle = handle }
                        names.Add name
                        let machineOffers : Offer[] =
                            offerActions lane owner instance.Id instance.Generation instance.Actions
                        let apps : App[] = offerApps lane owner instance
                        let machine : Machine =
                            { Handle = handle
                              Generation = instance.Generation
                              Label = instance.Label
                              Mode = instance.Mode
                              State = instance.State
                              Mark = instance.Mark
                              Detail = instance.Detail
                              Actions = machineOffers
                              Entries = apps }
                        machines.Add machine
                let source : Source =
                    { Handle = owner.Handle
                      Label = owner.Grant.Source.Label
                      Actions = offers
                      Machines = machines.ToArray() }
                sources.Add source
    if lane.Closed then
        forget lane
        Error LaneClosed
    else
        lane.Names <- names
        Ok (sources.ToArray())

// ── commands ─────────────────────────────────────────────
// Using any handle spends the whole snapshot before the provider is called, so
// neither a repeated request nor a re-entrant one can run anything twice.

let private takeAction (lane: Lane) (handle: int64) : ActionRef option =
    let mutable found : ActionRef option = None
    for i = 0 to lane.Actions.Count - 1 do
        if lane.Actions.[i].Offer.Handle = handle then found <- Some lane.Actions.[i]
    if Option.isSome found then forget lane
    found

let private takeApp (lane: Lane) (handle: int64) : AppRef option =
    let mutable found : AppRef option = None
    for i = 0 to lane.Apps.Count - 1 do
        if lane.Apps.[i].Handle = handle then found <- Some lane.Apps.[i]
    if Option.isSome found then forget lane
    found

let private stillOffered (item: ActionRef) : bool =
    let mutable live : Action[] = Array.zeroCreate<Action> 0
    if item.Machine = "" then live <- item.Owner.Grant.Source.Actions ()
    else
        match findInstance item.Owner.Grant item.Machine item.Generation with
        | Some instance -> live <- instance.Actions
        | None -> ()
    item.Index < live.Length && sameAction item.Offer live.[item.Index]

let private invokeAction (lane: Lane) (handle: int64) (values: string[]) : Result<string,string> =
    match takeAction lane handle with
    | None -> Error Stale
    | Some item ->
        let problem : string = checkValues item.Offer.Fields values
        if problem <> "" then Error problem
        elif not (visible lane item.Owner) then Error Stale
        elif not (stillOffered item) then Error Stale
        // Asking the provider may itself have revoked the grant.
        elif not (visible lane item.Owner) then Error Stale
        else item.Run values

[<Literal>]
let private DoOpen = 1
[<Literal>]
let private DoPin = 2
[<Literal>]
let private DoUnpin = 3

let private addPin (store: Pins) (pin: Pin) : Result<string,string> =
    if store.Contains pin then Ok "Already pinned." else store.Add pin

let private removePin (store: Pins) (pin: Pin) : Result<string,string> =
    if store.Contains pin then store.Remove pin else Error "This app is not pinned."

let private useApp (lane: Lane) (handle: int64) (what: int) : Result<string,string> =
    match takeApp lane handle with
    | None -> Error Stale
    | Some item ->
        if not (visible lane item.Owner) then Error Stale
        // Only what was offered, whatever has become possible since.
        elif what = DoPin && not item.Pinnable then Error "This app cannot be pinned."
        elif what = DoUnpin && not item.Pinned then Error "This app is not pinned."
        else
            let grant : Grant = item.Owner.Grant
            match findInstance grant item.Machine item.Generation with
            | None -> Error Stale
            | Some instance ->
                match findEntry instance item.Entry with
                | None -> Error Stale
                | Some entry ->
                    if not (visible lane item.Owner) then Error Stale
                    elif what = DoOpen then item.Start ()
                    else
                        match lane.Core.Pins with
                        | None -> Error "Pinning is not available."
                        | Some store ->
                            let pin : Pin = pinOf grant instance entry
                            // An entry which stops being pinnable can still be unpinned.
                            if what = DoUnpin then removePin store pin
                            elif entry.Pinnable then addPin store pin
                            else Error "This app cannot be pinned."

/// The command has already run by the time this is called.
let private completed (lane: Lane) (result: Result<string,string>) : Reply =
    notify lane.Core
    Status result

let dispatch (lane: Lane) (request: Request) : Reply =
    match request with
    | Snapshot ->
        if lane.Closed then Catalog (Error LaneClosed) else Catalog (takeSnapshot lane)
    | Invoke (handle, values) ->
        completed lane (if lane.Closed then Error LaneClosed else invokeAction lane handle values)
    | OpenApp handle ->
        completed lane (if lane.Closed then Error LaneClosed else useApp lane handle DoOpen)
    | PinApp handle ->
        completed lane (if lane.Closed then Error LaneClosed else useApp lane handle DoPin)
    | UnpinApp handle ->
        completed lane (if lane.Closed then Error LaneClosed else useApp lane handle DoUnpin)

#if RBT && !HOST_TEST
// ── IPC ──────────────────────────────────────────────────

// Outcome only: labels, values and provider text are never logged. An empty
// frame is a reply too large to send, which the client sees as a failure.
let private report (reply: Reply) (frame: string) : unit =
    match reply with
    | Catalog (Ok _) when frame <> "" -> putS "[machines] snapshot"
    | Status (Ok _) -> putS "[machines] accepted"
    | _ -> putS "[machines] rejected"
    nl ()

let private answer (lane: Lane) (text: string) : string =
    let request : Request option = decodeRequest text
    let reply : Reply =
        match request with
        | Some command -> dispatch lane command
        | None -> Status (Error "Malformed request.")
    let frame : string = encodeReply reply
    // After a malformed request, or a reply the client will never see, it must
    // start again from a new snapshot.
    if Option.isNone request || frame = "" then forget lane
    report reply frame
    frame

/// A client whose lane sees only the grants which allow accepts. The client is
/// empty if the server is closed or no port could be made.
let mintFiltered (server: Server) (allow: int64 -> bool) : MachineTransport.Client =
    let lane : Lane = createLane server allow
    if lane.Closed then MachineTransport.emptyClient
    else
        let struct (client, port) = MachineTransport.wire ()
        if MachineTransport.closed port || not (MachineTransport.clientAvailable client) then
            MachineTransport.closeClient client
            MachineTransport.close port
            close lane
            dropClosedLanes server
            MachineTransport.emptyClient
        else
            lane.Port <- Some port
            client

let mint (server: Server) : MachineTransport.Client =
    mintFiltered server (fun (_: int64) -> true)

/// Add the wake source of every open lane to the owner's event set, and drop
/// lanes whose client has gone.
let addRpcRequests (server: Server) (events: ResizeArray<Ipc.Event>) : unit =
    for i = 0 to server.Lanes.Count - 1 do
        let lane : Lane = server.Lanes.[i]
        match lane.Port with
        | Some port ->
            if MachineTransport.closed port then close lane
            else MachineTransport.addRequest port (fun (text: string) -> answer lane text) events
        | None -> ()
    dropClosedLanes server
#endif
