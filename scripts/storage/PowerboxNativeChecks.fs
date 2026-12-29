module PowerboxNativeChecks

// The real picker loop, local host and client over memory providers, as compiled
// by rbtc. Sources: VfsScope.fs, Powerbox.fs, PowerboxService.fs, this file.
// main returns 42, or the number of the first failed check.
open VfsScope

let private failed = [| 0L |]
let private check (code: int64) (passed: bool) : unit =
    if failed.[0] = 0L && not passed then failed.[0] <- code

let private passes (code: int64) (result: ScopeResult<unit>) : unit =
    match result with | Ok _ -> () | Err _ -> check code false

let private reads (code: int64) (expected: byte[]) (doc: Document) : unit =
    match readDocument doc 0L 100 with
    | Err _ -> check code false
    | Ok found ->
        check code (found.Length = expected.Length)
        if found.Length = expected.Length then
            for i = 0 to expected.Length - 1 do check code (found.[i] = expected.[i])

let private unreadable (code: int64) (wanted: ScopeError) (doc: Document) : unit =
    match readDocument doc 0L 1 with
    | Ok _ -> check code false
    | Err e -> check code (e = wanted)

/// The chooser window. The next window event picks PickSource, or nothing if it is -1.
type private Screen = {
    mutable OnScreen: PowerboxService.Prompt option
    mutable ShowCount: int
    mutable HideCount: int
    mutable EventCount: int
    mutable WaitCount: int
    mutable PickSource: int
}

type private Rig = {
    App: Powerbox.Client
    Window: Screen
    Ready: unit -> bool
    Finish: unit -> unit
}

let private pathOf (source: int) : string = if source = 0 then "doc" else "other"

let private createRig (desktop: PowerboxService.Desktop) : Rig =
    let host = PowerboxService.localHost desktop "notes"
    let screen : Screen =
        { OnScreen = None
          ShowCount = 0
          HideCount = 0
          EventCount = 0
          WaitCount = 0
          PickSource = -1 }
    let show (prompt: PowerboxService.Prompt) : unit =
        check 10L screen.OnScreen.IsNone
        screen.OnScreen <- Some prompt
        screen.ShowCount <- screen.ShowCount + 1
    let hide () : unit =
        check 11L screen.OnScreen.IsSome
        screen.OnScreen <- None
        screen.HideCount <- screen.HideCount + 1
    let handle (code: int) : bool =
        check 12L (code = 42)
        screen.EventCount <- screen.EventCount + 1
        let source = screen.PickSource
        screen.PickSource <- -1
        match screen.OnScreen with
        | None -> check 13L false
        | Some prompt ->
            if source >= 0 then passes 14L (PowerboxService.choose prompt source (pathOf source) false)
        true
    // An event and a request are always both ready, so only the loop's preference
    // decides. A loop that starves requests is stopped, which fails its caller.
    let wait (preferRpc: bool) : PowerboxService.Input =
        screen.WaitCount <- screen.WaitCount + 1
        if screen.WaitCount > 2 then PowerboxService.PeerClosed
        elif preferRpc then PowerboxService.RpcReady
        else PowerboxService.UserInput 42
    let (ready, finish) = PowerboxService.pickerLoop host show hide handle wait
    { App = host.Client; Window = screen; Ready = ready; Finish = finish }

/// Run the loop up to the next request, which the caller then serves.
let private serve (code: int64) (rig: Rig) : unit =
    rig.Window.WaitCount <- 0
    check code (rig.Ready ())

/// As serve, but the window event that competes with the request picks a file.
let private approve (code: int64) (rig: Rig) (source: int) : unit =
    rig.Window.PickSource <- source
    serve code rig
    check code (rig.Window.PickSource = -1 && rig.Window.OnScreen.IsNone)

let private drawn (code: int64) (rig: Rig) (shows: int) (hides: int) : unit =
    check code (rig.Window.ShowCount = shows && rig.Window.HideCount = hides)

let private ask (code: int64) (rig: Rig) : Powerbox.Ticket =
    match Powerbox.request rig.App Powerbox.OpenDocument with
    | Ok ticket -> ticket
    | Err _ ->
        check code false
        Powerbox.makeTicket (fun () -> Powerbox.Failed Closed) (fun () -> ())

let private pending (code: int64) (ticket: Powerbox.Ticket) : unit =
    match Powerbox.poll ticket with
    | Powerbox.Pending -> ()
    | _ -> check code false

let private cancelled (code: int64) (ticket: Powerbox.Ticket) : unit =
    match Powerbox.poll ticket with
    | Powerbox.Cancelled -> ()
    | _ -> check code false

let private fails (code: int64) (wanted: ScopeError) (ticket: Powerbox.Ticket) : unit =
    match Powerbox.poll ticket with
    | Powerbox.Failed e -> check code (e = wanted)
    | _ -> check code false

let private collect (code: int64) (ticket: Powerbox.Ticket) : Document option =
    match Powerbox.poll ticket with
    | Powerbox.Granted (Powerbox.SelectedDocument doc) -> Some doc
    | _ ->
        check code false
        None

/// Cancel on either side of an approval, then deliver a third request.
let private checkCancellation (rig: Rig) : Document option =
    serve 100L rig
    let first = ask 101L rig
    for turn = 1 to 3 do
        serve 102L rig
        pending 103L first
        check 104L (rig.Window.EventCount = turn)
    drawn 105L rig 1 0

    // Withdrawn and replaced within one turn: the old prompt answers neither.
    let old = rig.Window.OnScreen
    serve 110L rig
    Powerbox.cancel first
    let second = ask 111L rig
    match old with
    | None -> check 112L false
    | Some prompt ->
        match PowerboxService.choose prompt 0 "doc" false with
        | Err Closed -> ()
        | _ -> check 113L false
    cancelled 114L first
    serve 115L rig
    drawn 116L rig 2 1
    pending 117L second

    // The user approves while the cancel is already waiting to be read.
    approve 120L rig 0
    drawn 121L rig 2 2
    Powerbox.cancel second
    cancelled 122L second
    fails 123L Closed second

    // The lost approval must not answer the same client's next request.
    serve 130L rig
    let third = ask 131L rig
    serve 132L rig
    pending 133L third
    approve 134L rig 0
    drawn 135L rig 3 3
    let delivered = collect 136L third
    fails 137L Closed third
    delivered

let private checkDocument (rig: Rig) (owner: Grant) (doc: Document) : unit =
    // The source is writable, but the app asked only to read.
    check 200L (documentRights doc = ReadOnly)
    check 201L (documentHolder doc = Powerbox.holder rig.App)
    match beginDraft doc with | Err Denied -> () | _ -> check 202L false
    reads 203L [| 1uy; 2uy; 3uy; 4uy |] doc
    // It is the chosen object, not whatever is at its path now.
    passes 204L (rename owner "doc" "moved")
    passes 205L (write owner "doc" [| 99uy |])
    reads 206L [| 1uy; 2uy; 3uy; 4uy |] doc

/// Revoke the first source between an approval and its delivery.
let private checkRevocation (rig: Rig) (shared: Grant) (otherOwner: Grant) (doc: Document) : unit =
    serve 300L rig
    let fourth = ask 301L rig
    approve 302L rig 1
    match collect 303L fourth with
    | None -> ()
    | Some other ->
        reads 304L [| 7uy; 8uy |] other
        serve 310L rig
        let fifth = ask 311L rig
        approve 312L rig 0
        revoke shared
        fails 313L Revoked fifth
        unreadable 314L Revoked doc
        // The other source is unaffected, and its document keeps its revision.
        reads 315L [| 7uy; 8uy |] other
        passes 316L (write otherOwner "other" [| 9uy |])
        unreadable 317L Changed other

        rig.Finish ()
        unreadable 320L Revoked other
        check 321L (not (rig.Ready ()))
        drawn 322L rig 5 5
        match Powerbox.request rig.App Powerbox.OpenDocument with
        | Err Closed -> ()
        | _ -> check 323L false

/// Full access to a new memory volume holding one file.
let private volume (code: int64) (path: string) (data: byte[]) : Grant option =
    match issueRootGrant (createMemProvider ()) 1L "" ReadWrite 0x7FFFFFFFFFFFFFFFL 100 with
    | Err _ ->
        check code false
        None
    | Ok owner ->
        passes code (write owner path data)
        Some owner

let private share (code: int64) (owner: Grant) (rights: Rights) : Grant option =
    match narrow owner 2L "" rights 0x7FFFFFFFFFFFFFFFL 100 with
    | Ok grant -> Some grant
    | Err _ ->
        check code false
        None

let private checkAll (owner: Grant) (shared: Grant) (otherOwner: Grant) (otherShared: Grant) : unit =
    let desktop = PowerboxService.create [| ("Main", shared); ("Other", otherShared) |]
    let rig = createRig desktop
    match checkCancellation rig with
    | None -> check 5L false
    | Some doc ->
        checkDocument rig owner doc
        checkRevocation rig shared otherOwner doc
    PowerboxService.shutdown desktop

let main () : int64 =
    match volume 1L "doc" [| 1uy; 2uy; 3uy; 4uy |], volume 2L "other" [| 7uy; 8uy |] with
    | Some owner, Some otherOwner ->
        match share 3L owner ReadWrite, share 4L otherOwner ReadOnly with
        | Some shared, Some otherShared -> checkAll owner shared otherOwner otherShared
        | _ -> check 5L false
    | _ -> check 5L false
    if failed.[0] = 0L then 42L else failed.[0]
