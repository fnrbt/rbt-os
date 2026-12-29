// System Updates popup: real Wisp elements, pointer dispatch and rendering,
// joined to the provider's own operation handler by an in-memory lane.
// dotnet fsi --exec scripts/test_system_updates.fsx

#r "/home/dave/.nuget/packages/rbt.unicode.core/0.1.7/lib/net10.0/Rbt.Unicode.Core.dll"
#r "/home/dave/.nuget/packages/rbt.bidi.core/0.1.7/lib/net10.0/Rbt.Bidi.Core.dll"
#r "/home/dave/.nuget/packages/rbt.opentype.core/0.1.7/lib/net10.0/Rbt.OpenType.Core.dll"
#r "/home/dave/.nuget/packages/rbt.shaper.core/0.1.7/lib/net10.0/Rbt.Shaper.Core.dll"
#r "/home/dave/.nuget/packages/rbt.text.engine/0.1.7/lib/net10.0/Rbt.Text.Engine.dll"
#r "/home/dave/.nuget/packages/rbt.image/0.1.6/lib/net10.0/Rbt.Image.dll"
#r "/home/dave/.nuget/packages/rbt.renderer/0.1.17/lib/net10.0/Rbt.Renderer.dll"
#r "/home/dave/.nuget/packages/rbt.wisp/0.2.6-tk86.2/lib/net10.0/Rbt.Wisp.dll"
#load "../user/home/SystemUpdates.fs"

open SystemUpdates

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let checkEq<'T when 'T : equality> (name: string) (actual: 'T) (expected: 'T) =
    if actual = expected then passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected=%A, actual=%A)" name expected actual

/// A provider with scripted results. Requests queue until `serve` runs.
type Rig(status: string) =
    member val Status = status with get, set
    member val Succeeds = true with get, set
    member val After = status with get, set
    member val Accepts = true with get, set
    member val Candidate = -1L with get, set
    member val Offered = -1L with get, set
    member val Previewing = false with get, set
    member val Queue = System.Collections.Generic.Queue<int * int>()
    member val Sent = ResizeArray<int>()
    member val Ran = ResizeArray<string>()

    member r.Send (seq: int) (op: int) =
        if r.Accepts then
            r.Queue.Enqueue((seq, op))
            r.Sent.Add op
        r.Accepts

    member r.Ops : Operations =
        let run name () =
            r.Ran.Add name
            if r.Succeeds then r.Status <- r.After
            r.Succeeds
        { Status = fun () -> r.Status
          Candidate = fun () -> r.Candidate
          PreviewActive = fun () -> r.Previewing
          Retain = fun () ->
              r.Ran.Add "retain"
              if r.Succeeds then r.Candidate <- 6L
              r.Succeeds
          Preview = fun id ->
              r.Ran.Add (sprintf "preview %d" id)
              r.Previewing <- r.Succeeds
              r.Succeeds
          CancelPreview = fun () ->
              r.Ran.Add "stop"
              if r.Succeeds then r.Previewing <- false
              r.Succeeds
          Promote = fun id ->
              if run (sprintf "promote %d" id) () then
                  r.Candidate <- 0L
                  true
              else false
          UpdateSlots = run "update"; Revert = run "rollback"; Confirm = run "confirm"
          Reboot = (fun () ->
              r.Ran.Add "reboot"
              false) }

    member r.Next() : Reply =
        let seq, op = r.Queue.Dequeue()
        let struct (ok, service) = perform r.Ops r.Offered op
        r.Offered <- offeredCandidate service
        { ReplySeq = seq; ReplyOp = op; Succeeded = ok; Result = service }

    member r.Serve(panel: Panel) =
        while r.Queue.Count > 0 do replied panel (r.Next())

let click panel (x, y) =
    pointerDown panel x y
    pointerUp panel x y

// Popup-relative button centres; the KVM recipe adds the popup origin (6, 28).
let install = 104, 179
let rollBack = 296, 179
let refresh = 104, 221
let restart = 296, 221
let preview = 104, 263
let stopPreview = 296, 263
let restartNow = refresh
let cancel = restart
let close = 378, 20

/// A panel whose first status request has been answered. The catalog is
/// withheld, so nothing here can be confirmed.
let ready status =
    let rig = Rig(status)
    let panel = create rig.Send
    painted panel
    tick panel true
    rig.Serve panel
    rig, panel

let stable = "active=3 trial=0 high=5 state=ready"
let staged = "active=3 trial=6 high=6 state=staged"
let trial = "active=6 trial=6 high=6 state=trial"
let confirmed = "active=6 trial=0 high=6 state=confirmed"

// ── status parsing ───────────────────────────────────────

checkEq "status parses" (parseStatus stable)
    (Installed { Active = 3L; Trial = 0L; High = 5L; Phase = PhaseReady; Candidate = -1L; Previewing = false })
checkEq "disabled" (parseStatus "disabled") Disabled
for name, phase in [ "staged", PhaseStaged; "trial", PhaseTrial; "failed", PhaseFailed
                     "confirmed", PhaseConfirmed; "rollback", PhaseRolledBack ] do
    checkEq ("state " + name) (parseStatus ("active=1 trial=2 high=2 state=" + name))
        (Installed { Active = 1L; Trial = 2L; High = 2L; Phase = phase; Candidate = -1L; Previewing = false })
for bad in [ ""; "unavailable"; "active=1 trial=0 high=1"; "active=1 trial=0 high=1 state=odd"
             "active=-1 trial=0 high=1 state=ready"; "active=1 active=1 high=1 state=ready"
             "active=9999999999999999999 trial=0 high=1 state=ready" ] do
    checkEq (sprintf "rejects %A" bad) (parseStatus bad) Unavailable

// ── startup, display and rendering ───────────────────────

(let rig = Rig(stable)
 let panel = create rig.Send
 catalogReady panel
 tick panel true
 check "nothing is sent before the first frame" (rig.Sent.Count = 0)
 painted panel
 tick panel true
 tick panel true
 checkEq "one status request" (List.ofSeq rig.Sent) [ OpStatus ]
 click panel install
 checkEq "no install while status is pending" (List.ofSeq rig.Sent) [ OpStatus ]
 let before = (paint panel).Px.ToArray()
 check "clean after paint" (not (dirty panel))
 rig.Serve panel
 check "a reply needs a repaint" (dirty panel)
 let frame = paint panel
 checkEq "frame size" (frame.W, frame.H) (Width, Height)
 check "a reply changes the picture" (before <> frame.Px.ToArray())
 let m = model panel
 checkEq "values shown" (stateText m, activeText m, trialText m, highText m) ("Ready", "3", "None", "5")
 tick panel true
 check "a stable boot is never confirmed" (not (rig.Sent.Contains OpConfirm)))

// ── install ──────────────────────────────────────────────

(let rig, panel = ready stable
 rig.After <- staged
 click panel install
 click panel install
 click panel rollBack
 click panel refresh
 checkEq "repeated clicks send one install" (List.ofSeq rig.Sent) [ OpStatus; OpInstall ]
 rig.Serve panel
 let m = model panel
 checkEq "update ran once" (List.ofSeq rig.Ran) [ "update" ]
 checkEq "install succeeded" (m.Tone, m.Busy, stateText m) (Good, OpNone, "Staged, restart to try")
 checkEq "trial generation shown" (trialText m) "6"
 click panel install
 click panel rollBack
 checkEq "a staged image blocks further changes" rig.Sent.Count 2)

(let rig, panel = ready stable
 rig.Succeeds <- false
 click panel install
 rig.Serve panel
 let m = model panel
 checkEq "failed install is shown" (m.Tone, m.Busy) (Bad, OpNone)
 checkEq "failure keeps the active generation" (activeText m) "3"
 rig.Succeeds <- true
 rig.After <- staged
 click panel install
 rig.Serve panel
 checkEq "a failed install can be retried" (model panel).Tone Good)

(let rig, panel = ready stable
 rig.Accepts <- false
 click panel install
 let m = model panel
 checkEq "an unsent request is not left pending" (m.Busy, m.Tone) (OpNone, Bad))

let shared status candidate =
    let rig, panel = ready status
    rig.Candidate <- candidate
    click panel refresh
    rig.Serve panel
    rig, panel

(let rig, panel = shared stable 0L
 click panel preview
 click panel preview
 rig.Serve panel
 let m = model panel
 checkEq "preview leaves the boot selection alone"
     (activeText m, trialText m, highText m, candidateText m) ("3", "None", "5", "6")
 click panel preview
 click panel stopPreview
 rig.Serve panel
 checkEq "cancel releases VM and keeps generation" (rig.Previewing, candidateText (model panel)) (false, "6")
 closed panel
 opened panel
 rig.Serve panel
 rig.After <- staged
 click panel install
 rig.Serve panel
 checkEq "offline install promotes the preview without a second fetch"
     (List.ofSeq rig.Ran, trialText (model panel)) (["retain"; "preview 6"; "stop"; "promote 6"], "6"))

(let rig, panel = shared stable 6L
 rig.Succeeds <- false
 click panel preview
 rig.Serve panel
 checkEq "refusal leaves the retained release intact"
     ((model panel).Tone, rig.Previewing, candidateText (model panel)) (Bad, false, "6")
 rig.Succeeds <- true
 click panel preview
 rig.Serve panel
 rig.Succeeds <- false
 click panel install
 rig.Serve panel
 checkEq "failed cancellation blocks promotion" (List.ofSeq rig.Ran) ["preview 6"; "preview 6"; "stop"])

(for replacement in [0L; 7L] do
    let rig, panel = shared stable 6L
    rig.Candidate <- replacement
    click panel install
    rig.Serve panel
    checkEq "missing or swapped offer cannot trigger a fetch or promotion" (rig.Ran.Count, (model panel).Tone) (0, Bad))

(for rig, panel in [ready stable; shared staged 7L; shared trial 7L] do
    click panel preview
    rig.Serve panel
    checkEq "old disk or unsettled boot cannot preview" rig.Ran.Count 0)

// ── rollback ─────────────────────────────────────────────

(let rig, panel = ready stable
 rig.After <- "active=3 trial=2 high=5 state=rollback"
 click panel rollBack
 rig.Serve panel
 checkEq "rollback ran" (List.ofSeq rig.Ran) [ "rollback" ]
 checkEq "rollback shown" (stateText (model panel), (model panel).Tone) ("Rollback, restart to try", Good)
 click panel install
 click panel rollBack
 checkEq "a staged rollback blocks further changes" rig.Sent.Count 2)

(let rig, panel = ready stable
 rig.Succeeds <- false
 click panel rollBack
 rig.Serve panel
 checkEq "failed rollback is shown" (model panel).Tone Bad)

// ── stale replies ────────────────────────────────────────

(let rig, panel = ready stable
 click panel refresh
 let late = rig.Next()
 let live = (model panel).Seq
 replied panel { late with ReplySeq = live - 1 }
 checkEq "an old sequence is ignored" (model panel).Busy OpStatus
 replied panel { late with ReplyOp = OpInstall }
 checkEq "a mismatched operation is ignored" (model panel).Busy OpStatus
 replied panel late
 checkEq "the matching reply completes" (model panel).Busy OpNone
 replied panel { late with Succeeded = false; Result = Unavailable }
 checkEq "a duplicate reply is ignored" (stateText (model panel)) "Ready")

// ── restart ──────────────────────────────────────────────

(let rig, panel = ready staged
 paint panel |> ignore
 click panel restart
 check "restart asks first" ((model panel).Asking && rig.Sent.Count = 1)
 click panel restart
 check "a double click lands on Cancel" (not (model panel).Asking && rig.Sent.Count = 1)
 click panel restart
 closed panel
 check "closing drops the question" (not (model panel).Asking)
 click panel restartNow
 checkEq "that button is Refresh again" (List.ofSeq rig.Sent) [ OpStatus; OpStatus ]
 rig.Serve panel
 click panel restart
 click panel restartNow
 click panel restartNow
 checkEq "a confirmed restart is sent once" (List.ofSeq rig.Sent) [ OpStatus; OpStatus; OpRestart ]
 checkEq "nothing rebooted before the provider ran" rig.Ran.Count 0
 rig.Serve panel
 checkEq "the provider rebooted once" (List.ofSeq rig.Ran) [ "reboot" ]
 checkEq "a reboot that returns is a failure" (model panel).Tone Bad)

// ── pointer behavior ─────────────────────────────────────

(let rig, panel = ready stable
 pointerDown panel (fst install) (snd install)
 pointerUp panel (fst refresh) (snd refresh)
 pointerDown panel (fst install) (snd install)
 cancelPointer panel
 pointerUp panel (fst install) (snd install)
 pointerUp panel (fst install) (snd install)
 checkEq "drag-off, cancel and stray release do nothing" rig.Sent.Count 1
 // The button is held while another request starts.
 pointerDown panel (fst install) (snd install)
 opened panel
 pointerUp panel (fst install) (snd install)
 checkEq "a release after the state changed does nothing" (List.ofSeq rig.Sent) [ OpStatus; OpStatus ]
 click panel close
 check "close is reported once" (takeClose panel && not (takeClose panel)))

// ── disabled, unavailable and lost services ──────────────

for status, text in [ "disabled", "Disabled"; "unavailable", "Unavailable" ] do
    let rig, panel = ready status
    checkEq (status + " text") (stateText (model panel)) text
    for target in [ install; rollBack; restart; restartNow ] do
        click panel target
        rig.Serve panel
    checkEq (status + " runs nothing") rig.Ran.Count 0
    check (status + " allows only refresh") (rig.Sent |> Seq.forall (fun op -> op = OpStatus))
    check (status + " never asks to restart") (not (model panel).Asking)

(let rig, panel = ready stable
 click panel install
 tick panel false
 checkEq "a lost service ends the request" ((model panel).Busy, stateText (model panel)) (OpNone, "Service stopped")
 replied panel (rig.Next())
 let sent = rig.Sent.Count
 for target in [ install; rollBack; refresh; restart ] do click panel target
 check "a lost service takes no requests" (rig.Sent.Count = sent && not (model panel).Asking))

// ── automatic confirmation ───────────────────────────────

(let rig, panel = ready trial
 tick panel true
 for target in [ install; rollBack; refresh; restart; cancel ] do
     click panel target
     rig.Serve panel
 tick panel true
 check "no click and no missing catalog can confirm" (not (rig.Sent.Contains OpConfirm))
 checkEq "a trial cannot be changed" rig.Ran.Count 0
 catalogReady panel
 rig.After <- confirmed
 tick panel true
 tick panel true
 rig.Serve panel
 tick panel true
 checkEq "confirmed exactly once" (List.ofSeq rig.Ran) [ "confirm" ]
 checkEq "confirmation shown" (stateText (model panel)) "Confirmed")

(let rig, panel = ready trial
 catalogReady panel
 rig.Succeeds <- false
 for _ in 1 .. 10 do
     tick panel true
     rig.Serve panel
 checkEq "confirmation attempts are bounded" rig.Ran.Count 3
 checkEq "failed confirmation is shown" (model panel).Tone Bad)

// The service reports state=failed after a failed confirmation, although the
// trial image is still running.
let failedTrial = "active=6 trial=6 high=6 state=failed"

(let rig, panel = ready trial
 catalogReady panel
 rig.Succeeds <- false
 rig.Status <- failedTrial
 tick panel true
 rig.Serve panel
 click panel install
 click panel rollBack
 checkEq "a failed confirmation leaves the trial locked" (List.ofSeq rig.Sent) [ OpStatus; OpConfirm ]
 rig.Succeeds <- true
 rig.After <- confirmed
 tick panel true
 rig.Serve panel
 checkEq "a failed confirmation is retried" (stateText (model panel)) "Confirmed")

// ── boot fixture flags and serial markers ────────────────

/// Requests sent and lines logged, in order, over several live ticks.
let fixture status after succeeds flags =
    let rig = Rig(status)
    rig.After <- after
    rig.Succeeds <- succeeds
    let events = ResizeArray<string>()
    let panel =
        create (fun seq op ->
            events.Add(sprintf "op %d" op)
            rig.Send seq op)
    configure panel flags (fun line -> events.Add line)
    let run () =
        for _ in 1 .. 6 do
            tick panel true
            rig.Serve panel
    painted panel
    run ()
    checkEq "only status is sent before the catalog" (events |> Seq.filter (fun e -> e.StartsWith "op ") |> List.ofSeq) [ "op 1" ]
    check "nothing is announced before the catalog"
        (not (events.Contains "[HOME-UPDATE] ready") && not (events.Contains "[HOME-UPDATE] confirmation withheld"))
    catalogReady panel
    run ()
    rig, panel, events

let readyLine = "[HOME-UPDATE] ready"
let conflictLine = "[HOME-UPDATE] conflicting boot flags rejected"

for flags, op, name, after in [ FlagUpdate, "op 2", "update", staged
                                FlagRollback, "op 3", "rollback", "active=3 trial=2 high=5 state=rollback" ] do
    let _, _, events = fixture stable after true flags
    checkEq ("scripted " + name) (List.ofSeq events) [ "op 1"; readyLine; op; "[HOME-UPDATE] " + name + " ok" ]
    let _, _, events = fixture stable stable false flags
    checkEq ("scripted " + name + " fails once") (List.ofSeq events)
        [ "op 1"; readyLine; op; "[HOME-UPDATE] " + name + " failed" ]

(let rig, panel, events = fixture stable staged true 0
 checkEq "no flag runs nothing" (List.ofSeq events) [ "op 1"; readyLine ]
 click panel install
 rig.Serve panel
 checkEq "a click logs its result" (List.ofSeq events) [ "op 1"; readyLine; "op 2"; "[HOME-UPDATE] update ok" ])

(let _, _, events = fixture trial confirmed true FlagUpdate
 checkEq "a trial is confirmed before ready and the action" (List.ofSeq events |> List.take 4)
     [ "op 1"; "op 5"; readyLine; "op 2" ])

(let _, _, events = fixture trial trial false FlagUpdate
 checkEq "a failed confirmation is never ready and runs no action" (List.ofSeq events) [ "op 1"; "op 5"; "op 5"; "op 5" ])

(let rig, _, events = fixture trial confirmed true FlagNoConfirm
 checkEq "confirmation withheld" (List.ofSeq events) [ "op 1"; "[HOME-UPDATE] confirmation withheld" ]
 checkEq "withheld runs nothing" rig.Ran.Count 0)

(let _, _, events = fixture stable stable true FlagNoConfirm
 checkEq "nothing to withhold on a stable boot" (List.ofSeq events) [ "op 1"; readyLine ])

for flags in [ FlagUpdate ||| FlagRollback; FlagUpdate ||| FlagNoConfirm; FlagRollback ||| FlagNoConfirm; 7 ] do
    let _, _, events = fixture stable staged true flags
    checkEq (sprintf "conflicting flags %d run nothing" flags) (List.ofSeq events) [ conflictLine; "op 1"; readyLine ]

(let _, _, events = fixture trial confirmed true (FlagUpdate ||| FlagNoConfirm)
 checkEq "a conflict still withholds confirmation" (List.ofSeq events)
     [ conflictLine; "op 1"; "[HOME-UPDATE] confirmation withheld" ])

// ── the provider checks for itself ───────────────────────

let attempt status op =
    let rig = Rig(status)
    let struct (ok, _) = perform rig.Ops rig.Offered op
    ok, List.ofSeq rig.Ran

checkEq "provider refuses install during a trial" (attempt trial OpInstall) (false, [])
checkEq "provider refuses rollback when staged" (attempt staged OpRollback) (false, [])
checkEq "provider refuses confirm on a stable boot" (attempt stable OpConfirm) (false, [])
checkEq "provider refuses confirm for a staged image" (attempt staged OpConfirm) (false, [])
checkEq "provider refuses confirm after a failed update" (attempt "active=3 trial=0 high=5 state=failed" OpConfirm) (false, [])
checkEq "provider refuses install over a staged rollback" (attempt "active=3 trial=2 high=5 state=rollback" OpInstall) (false, [])
checkEq "provider refuses restart when disabled" (attempt "disabled" OpRestart) (false, [])
checkEq "provider refuses unknown operations" (attempt stable 99) (false, [])

printfn "test_system_updates: %d passed, %d failed" passed failed
if failed > 0 then exit 1
