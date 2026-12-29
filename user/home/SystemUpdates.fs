module SystemUpdates

// Trusted System Updates popup and its private lane to the package provider.
//
// Only the root desktop holds the client end, and only on a machine whose
// deployment is enrolled. It is not an AppManager profile: no app can launch,
// receive or impersonate it. The provider owns the package store; this module
// sees generation numbers and pass/fail results, never the store itself.
//
// Everything outside #if RBT also builds on the host, for
// scripts/test_system_updates.fsx.

open Rbt.Renderer
open Wisp.Reactive
open Wisp.Layout
open Wisp.Theme
open Wisp.Widgets

// ── service state ────────────────────────────────────────

type Phase =
    | PhaseReady
    | PhaseStaged
    | PhaseTrial
    | PhaseFailed
    | PhaseConfirmed
    | PhaseRolledBack

type Generations =
    { Active: int64
      Trial: int64
      High: int64
      Phase: Phase
      /// -1 on slot-only disks, 0 if nothing has been retained.
      Candidate: int64
      Previewing: bool }

type Service =
    | Unknown
    | Disabled
    | Unavailable
    | Lost
    | Installed of Generations

// Everything a user can ask for. Confirming a trial boot is deliberately not
// here: only the desktop's own health check (`tick`) can send it.
type Command =
    | CheckStatus
    | Install
    | Preview
    | StopPreview
    | Rollback
    | Restart

[<Literal>]
let OpNone = 0
[<Literal>]
let OpStatus = 1
[<Literal>]
let OpInstall = 2
[<Literal>]
let OpRollback = 3
[<Literal>]
let OpRestart = 4
[<Literal>]
let OpConfirm = 5
[<Literal>]
let OpPreview = 6
[<Literal>]
let OpStopPreview = 7

let private commandOp command =
    match command with
    | CheckStatus -> OpStatus
    | Install -> OpInstall
    | Preview -> OpPreview
    | StopPreview -> OpStopPreview
    | Rollback -> OpRollback
    | Restart -> OpRestart

let private number (s: string) : int64 =
    if s.Length = 0 || s.Length > 18 then -1L
    else
        let mutable n = 0L
        let mutable i = 0
        while n >= 0L && i < s.Length do
            let c = int s.[i]
            if c < 48 || c > 57 then n <- -1L
            else n <- n * 10L + int64 (c - 48)
            i <- i + 1
        n

let private digits (value: int64) : string =
    if value <= 0L then "0"
    else
        let mutable n = value
        let mutable out = ""
        while n > 0L do
            out <- string (char (48 + int (n % 10L))) + out
            n <- n / 10L
        out

let private phaseCode phase =
    match phase with
    | PhaseReady -> 1
    | PhaseStaged -> 2
    | PhaseTrial -> 3
    | PhaseFailed -> 4
    | PhaseConfirmed -> 5
    | PhaseRolledBack -> 6

let private phaseOfCode code =
    match code with
    | 1 -> Some PhaseReady
    | 2 -> Some PhaseStaged
    | 3 -> Some PhaseTrial
    | 4 -> Some PhaseFailed
    | 5 -> Some PhaseConfirmed
    | 6 -> Some PhaseRolledBack
    | _ -> None

let private phaseOfName (name: string) =
    match name with
    | "ready" -> 1
    | "staged" -> 2
    | "trial" -> 3
    | "failed" -> 4
    | "confirmed" -> 5
    | "rollback" -> 6
    | _ -> 0

/// "active=1 trial=0 high=1 state=ready". Each field must appear exactly
/// once; anything malformed is reported as unavailable, never guessed.
let parseStatus (s: string) : Service =
    if s = "disabled" then Disabled
    else
        let mutable active = -1L
        let mutable trial = -1L
        let mutable high = -1L
        let mutable phase = 0
        let mutable fields = 0
        let mutable start = 0
        for i = 0 to s.Length do
            if i = s.Length || s.[i] = ' ' then
                let mutable eq = start
                while eq < i && s.[eq] <> '=' do eq <- eq + 1
                if eq < i then
                    let key = s.Substring(start, eq - start)
                    let value = s.Substring(eq + 1, i - eq - 1)
                    if key = "active" then
                        active <- number value
                        fields <- fields + 1
                    elif key = "trial" then
                        trial <- number value
                        fields <- fields + 1
                    elif key = "high" then
                        high <- number value
                        fields <- fields + 1
                    elif key = "state" then
                        phase <- phaseOfName value
                        fields <- fields + 1
                start <- i + 1
        match phaseOfCode phase with
        | Some p when fields = 4 && active >= 0L && trial >= 0L && high >= 0L ->
            Installed { Active = active; Trial = trial; High = high; Phase = p
                        Candidate = -1L; Previewing = false }
        | _ -> Unavailable

// ── provider side: one operation, one result ─────────────

type Operations =
    { Status: unit -> string
      Candidate: unit -> int64
      PreviewActive: unit -> bool
      Retain: unit -> bool
      Preview: int64 -> bool
      CancelPreview: unit -> bool
      Promote: int64 -> bool
      UpdateSlots: unit -> bool
      Revert: unit -> bool
      Confirm: unit -> bool
      Reboot: unit -> bool }

// A staged or trial image must be started and settled before the deployment
// can change again. The state names the last result, so a staged rollback or a
// failed action shows a waiting image only by its trial generation.
let private settled (g: Generations) =
    g.Trial = 0L && g.Phase <> PhaseStaged && g.Phase <> PhaseTrial

// Running a trial image. After a failed confirmation the state is "failed", but
// the running image is still the trial one.
let private onTrial (g: Generations) =
    g.Phase = PhaseTrial || (g.Phase = PhaseFailed && g.Trial <> 0L && g.Active = g.Trial)

let private status (ops: Operations) =
    match parseStatus (ops.Status ()) with
    | Installed g ->
        Installed { g with Candidate = ops.Candidate (); Previewing = ops.PreviewActive () }
    | other -> other

let offeredCandidate service =
    match service with
    | Installed g -> g.Candidate
    | _ -> -1L

// The private lane has one outstanding request. Bind both actions to the
// generation in its last reply. Only a genuinely empty offer allows a fetch.
let private useCandidate (ops: Operations) (g: Generations) offered consume =
    if offered <> g.Candidate || offered < 0L then false
    elif offered > 0L then consume offered
    elif not (ops.Retain ()) then false
    else
        let retained = ops.Candidate ()
        retained > 0L && consume retained

/// Runs in the provider process. The panel's gating is only a convenience, so
/// the state is checked again here. Confirm applies only to a trial boot.
let perform (ops: Operations) offered (op: int) : struct (bool * Service) =
    let before = status ops
    if op = OpStatus then
        let ok = match before with Installed _ | Disabled -> true | _ -> false
        struct (ok, before)
    else
        let ok =
            match before with
            | Installed g ->
                match op with
                | OpPreview when settled g && not g.Previewing ->
                    useCandidate ops g offered ops.Preview
                | OpStopPreview when g.Candidate >= 0L -> ops.CancelPreview ()
                | OpInstall when settled g && offered = g.Candidate ->
                    if g.Candidate = -1L then ops.UpdateSlots ()
                    else
                        (not g.Previewing || ops.CancelPreview ())
                        && useCandidate ops g offered ops.Promote
                | OpRollback when settled g -> (not g.Previewing || ops.CancelPreview ()) && ops.Revert ()
                | OpConfirm when onTrial g -> ops.Confirm ()
                | OpRestart -> (not g.Previewing || ops.CancelPreview ()) && ops.Reboot ()
                | _ -> false
            | _ -> false
        struct (ok, status ops)

// ── desktop side: request state ──────────────────────────

type Tone =
    | Neutral
    | Good
    | Bad

type Model =
    { Service: Service
      /// The operation awaiting a reply; OpNone when idle.
      Busy: int
      Seq: int
      /// The restart question is showing.
      Asking: bool
      Message: string
      Tone: Tone
      ConfirmTries: int }

type Reply =
    { ReplySeq: int
      ReplyOp: int
      Succeeded: bool
      Result: Service }

[<Literal>]
let private MaxConfirmTries = 3

let initial : Model =
    { Service = Unknown; Busy = OpNone; Seq = 0; Asking = false
      Message = "Contacting the update service..."; Tone = Neutral; ConfirmTries = 0 }

let allowed (m: Model) (command: Command) : bool =
    if m.Busy <> OpNone then false
    else
        match m.Service, command with
        | Lost, _ -> false
        | _, CheckStatus -> true
        | Installed g, Install | Installed g, Rollback -> settled g
        | Installed g, Preview -> settled g && g.Candidate >= 0L && not g.Previewing
        | Installed g, StopPreview -> g.Previewing
        | Installed _, Restart -> true
        | _ -> false

let private busyText op =
    if op = OpInstall then "Installing update..."
    elif op = OpPreview then "Preparing a disposable preview..."
    elif op = OpStopPreview then "Stopping preview..."
    elif op = OpRollback then "Rolling back..."
    elif op = OpRestart then "Restarting..."
    elif op = OpConfirm then "Confirming this trial boot..."
    else "Refreshing status..."

let private start (m: Model) op : Model =
    { m with
        Busy = op
        Seq = (if m.Seq >= 1000000000 then 1 else m.Seq + 1)
        Asking = false
        Message = busyText op
        Tone = Neutral }

let private outcome op ok service : string =
    if op = OpInstall then
        if not ok then "Update failed. Open Logs for details."
        else
            match service with
            | Installed g when g.Phase = PhaseStaged -> "Update installed. Restart to try it."
            | _ -> "Update check complete."
    elif op = OpPreview then
        if ok then "Preview opened. Host boot unchanged."
        else "Preview failed. Open Logs for details."
    elif op = OpStopPreview then
        if ok then "Preview stopped. Candidate retained."
        else "Could not stop preview."
    elif op = OpRollback then
        if ok then "Rollback set. Restart to apply it."
        else "Rollback failed. Open Logs for details."
    elif op = OpRestart then "Restart was refused."
    elif op = OpConfirm then
        if ok then "This version started correctly." else "Could not confirm this trial boot."
    elif ok then "Status is up to date."
    else "The update service is unavailable."

/// A reply counts only if it answers the one outstanding request.
let receive (m: Model) (r: Reply) : Model =
    if m.Busy = OpNone || r.ReplySeq <> m.Seq || r.ReplyOp <> m.Busy then m
    else
        // A successful restart never replies.
        let ok = r.Succeeded && r.ReplyOp <> OpRestart
        { m with
            Service = r.Result
            Busy = OpNone
            Message = outcome r.ReplyOp ok r.Result
            Tone = (if not ok then Bad elif r.ReplyOp = OpStatus then Neutral else Good) }

let private lose (m: Model) : Model =
    { m with
        Service = Lost; Busy = OpNone; Asking = false
        Message = "The update service stopped."; Tone = Bad }

let stateText (m: Model) : string =
    match m.Service with
    | Unknown -> "Contacting service"
    | Disabled -> "Disabled"
    | Unavailable -> "Unavailable"
    | Lost -> "Service stopped"
    | Installed g ->
        match g.Phase with
        | PhaseReady -> "Ready"
        | PhaseStaged -> "Staged, restart to try"
        | PhaseTrial -> "Trial, not yet confirmed"
        | PhaseFailed -> "Last action failed"
        | PhaseConfirmed -> "Confirmed"
        | PhaseRolledBack -> "Rollback, restart to try"

let private generationText (m: Model) (pick: Generations -> int64) : string =
    match m.Service with
    | Installed g ->
        let n = pick g
        if n = 0L then "None" else digits n
    | _ -> "-"

let activeText m = generationText m (fun g -> g.Active)
let trialText m = generationText m (fun g -> g.Trial)
let highText m = generationText m (fun g -> g.High)
let candidateText (m: Model) =
    match m.Service with
    | Installed g when g.Candidate > 0L -> digits g.Candidate
    | Installed g when g.Candidate = 0L -> "Not downloaded"
    | _ -> "Unavailable"

// ── the panel ────────────────────────────────────────────

[<Literal>]
let Width = 400
[<Literal>]
let Height = 342

// Host-set boot fixture flags. At most one may be set.
[<Literal>]
let FlagUpdate = 1
[<Literal>]
let FlagRollback = 2
[<Literal>]
let FlagNoConfirm = 4

type private Session =
    { State: RefSignal<Model>
      /// Queue one request; false if it was not sent.
      Send: int -> int -> bool
      mutable CatalogReady: bool
      mutable Painted: bool
      mutable Started: bool
      mutable CloseAsked: bool
      mutable Dirty: bool
      /// Boot fixture flags; 0 on a normal boot.
      mutable Flags: int
      /// The ready or withheld line was logged.
      mutable Announced: bool
      mutable Log: string -> unit }

type Panel =
    private
        { Session: Session
          Root: Element
          Dispose: unit -> unit
          mutable Captured: Element option
          mutable OriginX: float
          mutable OriginY: float
          mutable Frame: Framebuffer option }

let private publish (s: Session) (next: Model) =
    s.State.Value <- next
    s.Dirty <- true

let private request (s: Session) op =
    let next = start (s.State.Peek()) op
    publish s next
    if not (s.Send next.Seq op) then
        publish s { next with Busy = OpNone; Message = "Could not reach the update service."; Tone = Bad }

let private submit (s: Session) (command: Command) =
    if allowed (s.State.Peek()) command then request s (commandOp command)

let private ask (s: Session) showing =
    let m = s.State.Peek()
    if m.Asking <> showing && (not showing || allowed m Restart) then publish s { m with Asking = showing }

// Fires on release inside the same button, if it is still enabled. A release
// at (-1, -1) cancels the press.
let private commandButton (w: float) (h: float) (label: string) primary (enabled: unit -> bool) (onClick: unit -> unit) : Element =
    let pressed = signal false
    pointerRegion
        (fun kind x y ->
            match kind with
            | Down -> pressed.Value <- enabled ()
            | Move -> ()
            | Up ->
                let fire = pressed.Peek() && x >= 0.0 && x < w && y >= 0.0 && y < h
                pressed.Value <- false
                if fire && enabled () then onClick ())
        (canvas w h (fun x y _ _ ->
            let on = enabled ()
            let down = pressed.Peek()
            let bg =
                if not on then Palette.surface
                elif primary then (if down then Palette.accentDown else Palette.accent)
                else (if down then Palette.surfaceDown else Palette.surfaceHover)
            let fg = if not on then Palette.textDim elif primary then Palette.accentText else Palette.text
            let f = Font.bold ()
            let tw = Text.measureWidth f FontSize.body label
            [ FillRoundedRect(rect x y w h, Radius.md * 1.0<px>, bg)
              DrawGlyphs(vec2 (x + (w - tw) / 2.0) (y + h / 2.0 + 5.0), Text.layout f FontSize.body label, Solid fg) ]))

let private at x y w h child = offset x y (sizedBox w h child)

let private field y name (value: unit -> string) : Element list =
    [ at 12.0 y 150.0 20.0 (labelDim name)
      at 172.0 y 216.0 20.0 (labelf value) ]

let private build (s: Session) : Element =
    let model () = s.State.Value
    let can command () = allowed (s.State.Peek()) command
    let message =
        canvas 376.0 22.0 (fun x y _ _ ->
            let m = s.State.Peek()
            let color =
                match m.Tone with
                | Neutral -> Palette.text
                | Good -> Color.rgb 122uy 206uy 142uy
                | Bad -> Color.rgb 242uy 134uy 122uy
            [ DrawGlyphs(vec2 x (y + 15.0), Text.layout (Font.regular ()) FontSize.body m.Message, Solid color) ])
    let close =
        pointerRegion
            (fun kind x y ->
                if kind = Up && x >= 0.0 && x < 28.0 && y >= 0.0 && y < 24.0 then s.CloseAsked <- true)
            (center (Icon.close 16.0 Palette.textDim))
    let commands () =
        stack
            [ at 12.0 162.0 184.0 34.0 (commandButton 184.0 34.0 "Install update" true (can Install) (fun () -> submit s Install))
              at 204.0 162.0 184.0 34.0 (commandButton 184.0 34.0 "Roll back" false (can Rollback) (fun () -> submit s Rollback))
              at 12.0 204.0 184.0 34.0 (commandButton 184.0 34.0 "Refresh" false (can CheckStatus) (fun () -> submit s CheckStatus))
              at 204.0 204.0 184.0 34.0 (commandButton 184.0 34.0 "Restart..." false (can Restart) (fun () -> ask s true))
              at 12.0 246.0 184.0 34.0 (commandButton 184.0 34.0 "Try this release" false (can Preview) (fun () -> submit s Preview))
              at 204.0 246.0 184.0 34.0 (commandButton 184.0 34.0 "Stop preview" false (can StopPreview) (fun () -> submit s StopPreview)) ]
    // Cancel takes the place of "Restart...", so a double click cannot restart.
    let question () =
        stack
            [ at 12.0 170.0 376.0 20.0 (label "Restart now? Open apps will be closed.")
              at 12.0 204.0 184.0 34.0 (commandButton 184.0 34.0 "Restart now" true (can Restart) (fun () -> submit s Restart))
              at 204.0 204.0 184.0 34.0 (commandButton 184.0 34.0 "Cancel" false (fun () -> true) (fun () -> ask s false)) ]
    stack
        ([ fill Palette.border
           at 1.0 1.0 (float (Width - 2)) (float (Height - 2)) (fill Palette.bg)
           at 12.0 10.0 300.0 24.0 (title "System Updates")
           at 364.0 8.0 28.0 24.0 close
           at 12.0 38.0 376.0 1.0 (divider ()) ]
         @ field 46.0 "State" (fun () -> stateText (model ()))
         @ field 67.0 "Active generation" (fun () -> activeText (model ()))
         @ field 88.0 "Trial generation" (fun () -> trialText (model ()))
         @ field 109.0 "Highest accepted" (fun () -> highText (model ()))
         @ field 288.0 "Candidate" (fun () -> candidateText (model ()))
         @ [ at 12.0 311.0 376.0 20.0 (labelDim "Disposable VM • No host files shared")
             at 12.0 134.0 376.0 22.0 message
             show (fun () -> not (model ()).Asking) commands
             show (fun () -> (model ()).Asking) question ])

/// `send seq op` queues one request on the desktop's private lane.
let create (send: int -> int -> bool) : Panel =
    let session =
        { State = refSignal initial; Send = send
          CatalogReady = false; Painted = false; Started = false; CloseAsked = false; Dirty = true
          Flags = 0; Announced = false; Log = (fun _ -> ()) }
    createRoot (fun dispose ->
        let root = build session
        root.OnInvalidate <- Some (fun () -> session.Dirty <- true)
        { Session = session; Root = root; Dispose = dispose
          Captured = None; OriginX = 0.0; OriginY = 0.0; Frame = None })

let model (panel: Panel) : Model = panel.Session.State.Peek()
let dirty (panel: Panel) : bool = panel.Session.Dirty

let private layout (panel: Panel) =
    panel.Root.Layout(BoxConstraints.tightWH (float Width) (float Height))
    flushLayout ()

let paint (panel: Panel) : Framebuffer =
    let frame =
        match panel.Frame with
        | Some f -> f
        | None ->
            let f = Framebuffer.create Width Height Palette.bg
            panel.Frame <- Some f
            f
    if panel.Session.Dirty then
        layout panel
        for cmd in panel.Root.Paint(0.0, 0.0) do Raster.dispatch frame cmd
        panel.Session.Dirty <- false
    frame

let cancelPointer (panel: Panel) =
    match panel.Captured with
    | Some e ->
        panel.Captured <- None
        match e.OnPointer with
        | Some handle -> handle Up -1.0 -1.0
        | None -> ()
        panel.Session.Dirty <- true
    | None -> ()

/// Coordinates are relative to the popup.
let pointerDown (panel: Panel) (x: int) (y: int) =
    cancelPointer panel
    layout panel
    match hitTest panel.Root (float x) (float y) with
    | Some (e, lx, ly) ->
        panel.Captured <- Some e
        panel.OriginX <- float x - lx
        panel.OriginY <- float y - ly
        match e.OnPointer with
        | Some handle -> handle Down lx ly
        | None -> ()
        panel.Session.Dirty <- true
    | None -> ()

let pointerUp (panel: Panel) (x: int) (y: int) =
    match panel.Captured with
    | Some e ->
        panel.Captured <- None
        match e.OnPointer with
        | Some handle -> handle Up (float x - panel.OriginX) (float y - panel.OriginY)
        | None -> ()
        panel.Session.Dirty <- true
    | None -> ()

/// True once after the close button was clicked.
let takeClose (panel: Panel) : bool =
    let asked = panel.Session.CloseAsked
    panel.Session.CloseAsked <- false
    asked

let opened (panel: Panel) = submit panel.Session CheckStatus

/// Closing the popup abandons an unanswered restart question. A request
/// already sent carries on, and its result shows next time.
let closed (panel: Panel) =
    cancelPointer panel
    ask panel.Session false

let catalogReady (panel: Panel) = panel.Session.CatalogReady <- true
let painted (panel: Panel) = panel.Session.Painted <- true

/// Set the boot fixture flags and the marker log. Conflicting flags run no
/// scripted action, but a request to withhold confirmation still holds.
let configure (panel: Panel) (flags: int) (log: string -> unit) =
    panel.Session.Flags <- flags
    panel.Session.Log <- log
    if (flags &&& (flags - 1)) <> 0 then log "[HOME-UPDATE] conflicting boot flags rejected"

let replied (panel: Panel) (reply: Reply) =
    let s = panel.Session
    let before = model panel
    let after = receive before reply
    publish s after
    // Only the reply to the outstanding request clears Busy.
    if after.Busy = OpNone then
        if before.Busy = OpInstall then
            s.Log (if reply.Succeeded then "[HOME-UPDATE] update ok" else "[HOME-UPDATE] update failed")
        elif before.Busy = OpRollback then
            s.Log (if reply.Succeeded then "[HOME-UPDATE] rollback ok" else "[HOME-UPDATE] rollback failed")

let disconnected (panel: Panel) =
    match (model panel).Service with
    | Lost -> ()
    | _ -> publish panel.Session (lose (model panel))

/// Called from the live compositor loop. Nothing is sent until the desktop has
/// drawn a frame, and a trial boot is confirmed only once the app catalog has
/// also arrived. A scripted action goes through `submit`, like a click, once the
/// running image is known not to be an unconfirmed trial.
let tick(panel: Panel) (connected: bool) =
    let s = panel.Session
    if not connected then disconnected panel
    elif s.Painted then
        if not s.Started then
            s.Started <- true
            submit s CheckStatus
        elif s.CatalogReady then
            let m = s.State.Peek()
            match m.Service with
            | Installed g when m.Busy = OpNone ->
                if onTrial g then
                    if (s.Flags &&& FlagNoConfirm) <> 0 then
                        if not s.Announced then
                            s.Announced <- true
                            s.Log "[HOME-UPDATE] confirmation withheld"
                    elif m.ConfirmTries < MaxConfirmTries then
                        publish s { m with ConfirmTries = m.ConfirmTries + 1 }
                        request s OpConfirm
                elif not s.Announced then
                    s.Announced <- true
                    s.Log "[HOME-UPDATE] ready"
                    if s.Flags = FlagUpdate then submit s Install
                    elif s.Flags = FlagRollback then submit s Rollback
            | _ -> ()

let dispose (panel: Panel) =
    cancelPointer panel
    panel.Root.OnInvalidate <- None
    panel.Dispose ()

#if RBT
// ── the private lane ─────────────────────────────────────
// Request: length 12, then op, seq, 0. Reply: one 52-byte record. At most one
// request is outstanding, and only plain numbers cross between the heaps.

[<Literal>]
let private RequestBytes = 12
[<Literal>]
let private ReplyBytes = 52

type Client =
    { Request: SendEndpoint
      Reply: RecvEndpoint }

type Server =
    { Commands: RecvEndpoint
      Results: SendEndpoint
      mutable Offered: int64
      mutable Closed: bool }

let closeClient (c: Client) =
    if int64 c.Request <> 0L then endpointCloseSend c.Request |> ignore
    if int64 c.Reply <> 0L then endpointCloseRecv c.Reply |> ignore

let closeServer (s: Server) =
    if not s.Closed then
        s.Closed <- true
        if int64 s.Commands <> 0L then endpointCloseRecv s.Commands |> ignore
        if int64 s.Results <> 0L then endpointCloseSend s.Results |> ignore

let wire () : (Client * Server) option =
    let struct (requestCtl, requestTx, requestRx) = endpointCreate 16
    let struct (replyCtl, replyTx, replyRx) = endpointCreate 16
    if int64 requestTx = 0L || int64 replyTx = 0L then
        if int64 requestCtl <> 0L then endpointRevoke requestCtl |> ignore
        if int64 replyCtl <> 0L then endpointRevoke replyCtl |> ignore
        putS "[UPDATES] FAIL private lane\n"
        None
    else
        Some ({ Request = requestTx; Reply = replyRx },
              { Commands = requestRx; Results = replyTx; Offered = -1L; Closed = false })

// Neither end can be delegated again. If only one half moves, the new owner
// still closes it: the desktop runs without updates rather than not at all.
let moveClient (c: Client) (dest: ProcIdentity) : Client =
    let request = endpointMoveSend c.Request dest false
    let reply = endpointMoveRecv c.Reply dest false
    { Request = request; Reply = reply }

let moveServer (s: Server) (dest: ProcIdentity) : Server =
    let commands = endpointMoveRecv s.Commands dest false
    let results = endpointMoveSend s.Results dest false
    { Commands = commands; Results = results; Offered = -1L; Closed = false }

/// False once the provider has exited or closed the lane.
let connected (c: Client) : bool =
    int64 c.Request <> 0L && int64 c.Reply <> 0L &&
    endpointReceiverForSend c.Request > 0 && endpointSenderForRecv c.Reply > 0

let private opName op =
    if op = OpStatus then "status"
    elif op = OpInstall then "install"
    elif op = OpRollback then "rollback"
    elif op = OpRestart then "restart"
    elif op = OpConfirm then "confirm"
    elif op = OpPreview then "preview"
    elif op = OpStopPreview then "stop-preview"
    else "invalid"

let private phaseName phase =
    match phase with
    | PhaseReady -> "ready"
    | PhaseStaged -> "staged"
    | PhaseTrial -> "trial"
    | PhaseFailed -> "failed"
    | PhaseConfirmed -> "confirmed"
    | PhaseRolledBack -> "rollback"

let send (c: Client) (seq: int) (op: int) : bool =
    endpointTrySend4To c.Request (endpointReceiverForSend c.Request) RequestBytes op seq 0 = 1

let private serviceCode service =
    match service with
    | Installed g -> phaseCode g.Phase
    | Disabled -> 100
    | _ -> 0

let private sendReply (s: Server) sender seq op ok service =
    let m = msgAlloc ReplyBytes
    if m <= 0 then false
    else
        let p = msgPayloadK m
        let struct (active, trial, high) =
            match service with
            | Installed g -> struct (g.Active, g.Trial, g.High)
            | _ -> struct (0L, 0L, 0L)
        kWr32 p 0<bytes> seq
        kWr32 p 4<bytes> op
        kWr32 p 8<bytes> (if ok then 1 else 0)
        kWr32 p 12<bytes> (serviceCode service)
        kWr64 p 16<bytes> active
        kWr64 p 24<bytes> trial
        kWr64 p 32<bytes> high
        kWr64 p 40<bytes> (offeredCandidate service)
        kWr32 p 48<bytes> (match service with Installed g when g.Previewing -> 1 | _ -> 0)
        let sent = endpointTrySendRecordTo s.Results sender p (ReplyBytes * 1<bytes>) = 1
        msgRelease m
        sent

let private report op ok service =
    putS "[UPDATES] "; putS (opName op)
    putS (if ok then " ok=1" else " ok=0")
    match service with
    | Installed g ->
        putS " active="; putS (digits g.Active)
        putS " trial="; putS (digits g.Trial)
        putS " high="; putS (digits g.High)
        putS " state="; putS (phaseName g.Phase)
        if g.Candidate >= 0L then
            putS " candidate="; putS (digits g.Candidate)
    | Disabled -> putS " state=disabled"
    | _ -> putS " state=unavailable"
    nl ()

// A reply that cannot be sent closes the lane, so the panel reports a lost
// service instead of waiting forever.
let private serve (s: Server) (ops: Operations) len =
    if len <> RequestBytes then closeServer s
    else
        let sender = endpointSenderForRecv s.Commands
        let struct (status, op, seq, _) = endpointTryRead3 s.Commands
        if status <> 1 || sender <= 0 then closeServer s
        else
            let struct (ok, service) = perform ops s.Offered op
            s.Offered <- offeredCandidate service
            report op ok service
            if not (sendReply s sender seq op ok service) then
                putS "[UPDATES] lane closed\n"
                closeServer s

let addRequests (s: Server) (ops: Operations) (events: ResizeArray<Event>) =
    if int64 s.Commands = 0L || int64 s.Results = 0L then closeServer s
    if not s.Closed then
        events.Add(Wrap(EndpointRecv s.Commands, fun len ->
            serve s ops len
            if s.Closed && ops.PreviewActive () then ops.CancelPreview () |> ignore
            // Preview windows add/remove provider event sources.
            1))

/// Read the reply announced by a wake of `len`. None is a broken lane.
let readReply (c: Client) (len: int) : Reply option =
    if len <> ReplyBytes then None
    else
        let m = msgAlloc ReplyBytes
        if m <= 0 then None
        else
            let p = msgPayloadK m
            let reply =
                if endpointReadRecord c.Reply p (ReplyBytes * 1<bytes>) <> 1 then None
                else
                    let code = kRd32 p 12<bytes>
                    let service =
                        match phaseOfCode code with
                        | Some phase ->
                            Installed { Active = kRd64 p 16<bytes>; Trial = kRd64 p 24<bytes>
                                        High = kRd64 p 32<bytes>; Phase = phase
                                        Candidate = kRd64 p 40<bytes>; Previewing = kRd32 p 48<bytes> = 1 }
                        | None -> if code = 100 then Disabled else Unavailable
                    Some { ReplySeq = kRd32 p 0<bytes>; ReplyOp = kRd32 p 4<bytes>
                           Succeeded = (kRd32 p 8<bytes> = 1); Result = service }
            msgRelease m
            reply
#endif
