// The Machines window end to end: the real actor, client, pump and server over
// an in-memory provider. The test only sends window events, then looks at the
// text in accepted frames and at what the provider was asked to do.
#load "../lib/protocols/GraphicsCaps.fs"
#load "../lib/protocols/WindowWire.fs"
#load "../../rbt-renderer/PixelRaster.fs"
#load "../lib/graphics/Window.fs"
#load "../lib/graphics/UiTextMetrics.fs"
#load "../../rbt-platform/src/TextInputContract.fs"
#load "../../rbt-platform/src/NativeWindow.fs"
#load "../../rbt-wisp/native/Reactive.fs"
#load "../../rbt-wisp/TextInput.fs"
#load "../../rbt-wisp/native/Controls.fs"
#load "../../rbt-wisp/tk86/Button.fs"
#load "../../rbt-wisp/tk86/Editors.fs"
#load "../user/machines/MachineProtocol.fs"
#load "../user/machines/MachineServer.fs"
#load "../../rbt-wisp/editor/KeyMap.fs"
#load "../user/apps/MachinesWidgets.fs"
#load "../user/apps/MachinesModel.fs"
#load "../user/apps/MachinesView.fs"
#load "../user/apps/Machines.fs"

open System

module W = WindowWire
module P = MachineProtocol

let check (what: string) expected actual =
    if expected <> actual then failwithf "%s: expected %A; got %A" what expected actual

// ---- Provider ---------------------------------------------------------------

type Box =
    { Id: string
      Mode: string
      App: string // label of its first application; unique, so it reveals the selection
      mutable Label: string
      mutable Generation: int64
      mutable State: string
      mutable Detail: string }

let box id label mode app =
    { Id = id; Mode = mode; App = app; Label = label
      Generation = 1L; State = "Stopped"; Detail = "Private disk" }

let field key label kind value choices low high : P.Field =
    { Key = key; Label = label; Kind = kind; Value = value; Choices = choices; Min = low; Max = high }

let offered destructive section label fields invoke : P.Action =
    { Label = label; Detail = "Applies immediately"; Section = section
      Destructive = destructive; Fields = fields; Invoke = invoke }
let action section label fields invoke = offered false section label fields invoke

/// Every effect is logged, and changes the state the next snapshot reports.
type Fixture(label: string, offer: string, initial: Box list, tasks: int) =
    let boxes = ResizeArray<Box>(initial)
    let log = ResizeArray<string>()
    let ran (what: string) : Result<string, string> =
        log.Add what
        Ok "Done"

    let create (values: string[]) : Result<string, string> =
        let name = values.[0]
        if boxes.Exists(fun b -> b.Label = name) then Error "Name in use"
        else
            boxes.Add(box name name "Persistent" (name + " app"))
            ran ("create " + name)

    let actions (b: Box) : P.Action[] =
        if b.Mode = "System" then [||]
        else
            let power, state = if b.State = "Stopped" then "Start", "Running" else "Stop", "Stopped"
            let folder =
                [| field "write" "Allow writing" P.Toggle "1" [||] 0 0
                   field "scope" "Scope" P.Choice "Session" [| "Always"; "Session" |] 0 0
                   field "path" "Folder" P.Text "docs" [||] 1 32 |]
            [| action "Overview" power [||] (fun _ ->
                   b.State <- state
                   ran (power + " " + b.Id))
               offered true "Overview" "Delete machine" [||] (fun _ ->
                   boxes.Remove b |> ignore
                   ran ("delete " + b.Id))
               action "Permissions" "Share folder" folder (fun values ->
                   b.Generation <- b.Generation + 1L
                   ran (sprintf "share %s %s" b.Id (String.Join("|", values))))
               action "Storage" "Snapshot now" [||] (fun _ -> ran ("snapshot " + b.Id))
               action "Storage" "Set quota" [| field "gib" "GiB" P.Number "8" [||] 1 64 |] (fun values ->
                   ran (sprintf "quota %s %s" b.Id values.[0]))
               action "Tools" "Check disk" [||] (fun _ ->
                   log.Add("check " + b.Id)
                   Error "Disk is locked")
               for n = 1 to tasks do
                   let name = sprintf "task %02d" n
                   action "Tools" name [||] (fun _ -> ran name) |]

    // Entry ids repeat across machines: only the selected one may be launched.
    let entries (b: Box) : P.Entry[] =
        let entry id label pinnable : P.Entry =
            { Id = id; Label = label; Detail = "Installed"; Pinnable = pinnable
              Open = fun () -> ran (sprintf "open %s/%s" b.Id id) }
        [| entry "main" b.App true
           entry "aux" "Helper" false |]

    let instance (b: Box) : P.Instance =
        { Id = b.Id; Generation = b.Generation; Label = b.Label; Mode = b.Mode; State = b.State
          Mark = "green"; Detail = b.Detail; Actions = actions b; Entries = entries b }

    member _.Boxes = boxes
    member _.Provider : P.Provider =
        { Label = label
          Actions = fun () -> [| action "New" offer [| field "name" "Name" P.Text "" [||] 1 32 |] create |]
          Instances = fun () -> boxes.ToArray() |> Array.map instance }
    /// The effects since the last call, in order.
    member _.Expect (what: string) (effects: string list) =
        check what effects (List.ofSeq log)
        log.Clear()

/// The app menu: a real set, keyed the way the desktop identifies a pin.
let appMenu () =
    let held = ResizeArray<P.Pin>()
    let same (a: P.Pin) (b: P.Pin) =
        a.Provider = b.Provider && a.Machine = b.Machine && a.Generation = b.Generation && a.Entry = b.Entry
    let pins : P.Pins =
        { Contains = fun p -> held.Exists(fun q -> same p q)
          Add = fun p ->
              if held.Exists(fun q -> same p q) then Error "Already in the menu"
              else
                  held.Add p
                  Ok "Added"
          Remove = fun p ->
              if held.RemoveAll(fun q -> same p q) = 1 then Ok "Removed" else Error "Not in the menu" }
    held, pins

// ---- Window host ------------------------------------------------------------

let line = UiTextMetrics.lineHeight
let advances (s: string) = [ for r in s.EnumerateRunes() -> UiTextMetrics.advance r.Value ]
let width (s: string) = List.sum (advances s)

[<Struct>]
type Glyph = { X: int; Y: int; Scalar: int }
type Run = { Left: int; Top: int; Text: string }

let middle (g: Glyph) = g.X + UiTextMetrics.advance g.Scalar / 2, g.Y + line / 2

// evdev codes
let Esc = 1
let Tab = 15
let Enter = 28
let KeyA = 30
let KeyN = 49
let F5 = 63
let Home = 102
let Up = 103
let Down = 108
// Sections, by the evdev codes of the digit keys 1 to 5
let Overview = 2
let Permissions = 3
let Storage = 4
let Applications = 5
let Tools = 6
// Modifier bits
let Ctrl = 1
let Shift = 2

let keyFor (c: char) =
    if c = ' ' then 57
    else
        [ 2, "1234567890-"; 16, "qwertyuiop"; 30, "asdfghjkl"; 44, "zxcvbnm" ]
        |> List.pick (fun (first, row) ->
            match row.IndexOf c with
            | -1 -> None
            | at -> Some(first + at))

let leftmost (spots: (int * int) list) = List.minBy fst spots
let rightmost (spots: (int * int) list) = List.maxBy fst spots
let topmost (spots: (int * int) list) = List.minBy snd spots

type Ui(server: MachineServer.Server, initialWidth: int, initialHeight: int) =
    let actor = Actor.create ()
    let lane = MachineServer.createLane server (fun _ -> true)
    let mutable w = initialWidth
    let mutable h = initialHeight
    let mutable serial = 0
    let mutable glyphs : Glyph list = []
    let mutable runs : Run list = []

    let exchange (text: string) : string =
        match P.decodeRequest text with
        | Some request -> P.encodeReply (MachineServer.dispatch lane request)
        | None -> failwithf "the client sent an undecodable request: %A" text

    let post (word: int64) : int64 =
        let status = actor word
        if status <> W.idle && status <> W.redraw then failwithf "event %x returned %d" word status
        P.pump exchange actor status

    // Keep glyphs whose centre survives clipping and later opaque fills.
    let drain () : Glyph list =
        let seen = ResizeArray<Glyph>()
        let mutable clip = W.rect W.clipTag 0 0 w h
        check "frame damage" W.damageTag (W.tag (actor W.beginFrame))
        let inside word (x, y) =
            x >= W.x word && x < W.x word + W.width word && y >= W.y word && y < W.y word + W.height word
        let mutable word = actor W.next
        while word <> W.submit do
            let tag = W.tag word
            if tag = W.clipTag then clip <- word
            elif tag = W.fillTag then
                check "fill in window" true (W.x word + W.width word <= w && W.y word + W.height word <= h)
                // Carets, bevels and focus rings are thinner than this.
                if W.width word >= 8 && W.height word >= 8 then
                    let cover = word
                    seen.RemoveAll(fun g -> inside cover (middle g)) |> ignore
            elif tag = W.textGlyphTag then
                let g = { X = W.first word; Y = W.second word; Scalar = int word &&& 0xffffff }
                if inside clip (middle g) then seen.Add g
            elif tag <> W.brushTag then failwithf "unexpected draw command %x" word
            word <- actor W.next
        List.ofSeq seen

    let join (found: Glyph list) : Run list =
        let result = ResizeArray<Run>()
        let mutable next = 0
        for g in found do
            let text = System.Text.Rune(g.Scalar).ToString()
            let last = result.Count - 1
            if last >= 0 && result.[last].Top = g.Y && next = g.X then
                result.[last] <- { result.[last] with Text = result.[last].Text + text }
            else result.Add { Left = g.X; Top = g.Y; Text = text }
            next <- g.X + UiTextMetrics.advance g.Scalar
        List.ofSeq result

    // The screen changes only when the app asks for a redraw. Rejecting the
    // first frame, as a compositor may, makes the second repaint everything.
    let rec settle budget status =
        if status = W.redraw then
            if budget = 0 then failwith "the window never stops repainting"
            drain () |> ignore
            check "a rejected frame is repainted" W.redraw (post (W.released false))
            glyphs <- drain ()
            runs <- join glyphs
            settle (budget - 1) (post (W.released true))
        elif status <> W.idle then failwithf "the window ended with status %d" status

    let send word = settle 8 (post word)

    let resize width height =
        w <- width
        h <- height
        serial <- serial + 1
        // The host serializes these two words; nothing may come between them.
        check "configure" W.idle (actor (W.configure serial))
        send (W.geometry w h 1)

    // Whole runs are preferred, so a caption wins over a sentence containing it.
    let spots (text: string) : (int * int) list =
        let found =
            [ for run in runs do
                  let at = run.Text.IndexOf(text, StringComparison.Ordinal)
                  if at >= 0 then
                      let x = run.Left + width (run.Text.Substring(0, at)) + width text / 2
                      yield run.Text.Trim() = text, (x, run.Top + line / 2) ]
        match List.filter fst found with
        | [] -> List.map snd found
        | whole -> List.map snd whole

    let find (text: string) pick =
        match spots text with
        | [] -> failwithf "%A is not on screen: %A" text (runs |> List.map (fun r -> r.Text))
        | found -> pick found

    do
        check "bind" W.idle (post (W.bind false))
        resize w h
        send (W.focus 1)

    member _.Resize(width: int, height: int) : unit = resize width height
    member _.Shows(text: string) : bool = not (List.isEmpty (spots text))
    /// The text stands alone, rather than inside a longer one.
    member _.Caption(text: string) : bool = runs |> List.exists (fun r -> r.Text.Trim() = text)
    member _.MustShow(text: string) : unit = find text id |> ignore
    /// A row of the left pane has this machine's name directly above this
    /// provider's label. The detail pane never pairs the two like that.
    member _.Lists(machine: string, provider: string) : bool =
        runs |> List.exists (fun name ->
            name.Text = machine && name.Left < w * 3 / 10
            && runs |> List.exists (fun under ->
                under.Text = provider && under.Left = name.Left
                && under.Top > name.Top && under.Top < name.Top + 2 * line))
    member _.Press(code: int, mods: int) : unit =
        send (W.key code 1 mods)
        send (W.key code 0 mods)
    member ui.Press(code: int) : unit = ui.Press(code, 0)
    member ui.Type(text: string) : unit = for c in text do ui.Press(keyFor c)
    member ui.Replace(text: string) : unit =
        ui.Press(KeyA, Ctrl)
        ui.Type text
    member _.Click(text: string, pick: (int * int) list -> int * int) : unit =
        let x, y = find text pick
        send (W.pointer x y 0)
        send (W.button 0x110 1)
        send (W.button 0x110 0)
    /// Turn the wheel down over one text until another scrolls into view.
    member ui.WheelTo(over: string, pick: (int * int) list -> int * int, target: string) : unit =
        let x, y = find over pick
        send (W.pointer x y 0)
        let mutable turns = 0
        while not (ui.Shows target) && turns < 400 do
            send (W.axis -1 0)
            turns <- turns + 1
        ui.MustShow target
    /// Open a section afresh, which resets focus, and focus its nth action.
    member ui.Focus(section: int, nth: int) : unit =
        ui.Press(if section = Overview then Tools else Overview)
        ui.Press section
        for _ in 1 .. nth do ui.Press Tab
    member ui.Run(section: int, nth: int) : unit =
        ui.Focus(section, nth)
        ui.Press Enter
    /// Open the form of the nth provider-wide offer.
    member ui.New(nth: int) : unit =
        ui.Press KeyN
        for _ in 1 .. nth do ui.Press Tab
        ui.Press Enter
    /// Text is on screen, uncut by the window's sides and never overprinted.
    member _.CheckLayout(what: string) =
        check (what + ": has text") false (List.isEmpty glyphs)
        let cells = Array.ofList glyphs
        for i = 0 to cells.Length - 1 do
            let a = cells.[i]
            check (what + ": text inside the window") true
                (a.X >= 0 && a.X + UiTextMetrics.advance a.Scalar <= w)
            let ax, ay = middle a
            for j = i + 1 to cells.Length - 1 do
                let bx, by = middle cells.[j]
                if a.Scalar <> 32 && cells.[j].Scalar <> 32 && abs (ax - bx) < 3 && abs (ay - by) < 8 then
                    failwithf "%s: overprinted text at %d,%d: %A" what ax ay (runs |> List.map (fun r -> r.Text))
    member _.Disconnect() = check "disconnect" W.stop (actor W.disconnected)

let serve (fixtures: Fixture list) pins =
    let grants = fixtures |> List.mapi (fun i f -> struct (int64 (71 + i), f.Provider)) |> Array.ofList
    MachineServer.create grants pins
let start fixtures pins = Ui(serve fixtures pins, 940, 620)

/// The Applications section lists the selected machine's entries and no others.
let selected (ui: Ui) (fixture: Fixture) (target: Box) =
    ui.Press Applications
    ui.MustShow target.App
    for other in fixture.Boxes do
        if other.Id <> target.Id then check (other.Label + " is not selected") false (ui.Caption other.App)
    check (target.Label + " is listed with its provider") true (ui.Lists(target.Label, fixture.Provider.Label))

// ---- Browsing ---------------------------------------------------------------

// Deliberately not in the order of the groups.
let scratch = box "s" "Scratch" "Disposable" "Sandbox"
let work = box "w" "Work" "Persistent" "Ledger"
let system = box "b" "Base" "System" "Console"
let house = box "h" "Дом 日本" "Persistent" "Рецепты"
let main = Fixture("Погода & Co", "Create machine", [ scratch; work; system; house ], 0)
let menu, pins = appMenu ()
let ui = start [ main ] (Some pins)

for b in main.Boxes do ui.MustShow b.Label
ui.CheckLayout "first frame"
let labelled = ui.Shows "Погода & Co"
ui.Press KeyN
check "provider label" true (labelled || ui.Shows "Погода & Co")
ui.MustShow "Create machine"
ui.Press Esc

selected ui main work // the first persistent machine
ui.Press Home
selected ui main system
for next in [ work; house; scratch ] do
    ui.Press Down
    selected ui main next
for previous in [ house; work; system ] do
    ui.Press Up
    selected ui main previous

// System is protected: nothing offered, and nothing for the keyboard to reach.
for section in [ Overview; Permissions; Storage; Tools ] do
    ui.Run(section, 1)
    for caption in [ "Start"; "Stop"; "Delete machine"; "Share folder"; "Snapshot now"; "Check disk" ] do
        check (caption + " on System") false (ui.Caption caption)
main.Expect "System has no actions" []
selected ui main system

// ---- Applications and pins --------------------------------------------------

ui.Click(house.Label, leftmost)
selected ui main house
ui.Run(Applications, 1)
main.Expect "launch the selected machine's entry" [ "open h/main" ]

ui.Press Up
selected ui main work
ui.MustShow "Add to app menu"
ui.Run(Applications, 2)
main.Expect "pinning does not launch" []
let pin = Seq.exactlyOne menu
check "pin identity" (71L, "w", 1L, "main") (pin.Provider, pin.Machine, pin.Generation, pin.Entry)
check "pin label" true (pin.Label.Contains work.App)
ui.MustShow "Remove from app menu"
check "nothing left to pin" false (ui.Shows "Add to app menu")
check "open from the menu" true (Result.isOk (pin.Open()))
main.Expect "a pin launches its exact entry" [ "open w/main" ]
ui.Run(Applications, 2)
check "unpinned" 0 menu.Count
ui.MustShow "Add to app menu"

// ---- Actions, forms and errors ----------------------------------------------

check "nothing runs yet" false (ui.Shows "Running")
ui.Run(Overview, 1)
main.Expect "start" [ "Start w" ]
ui.MustShow "Running"

// Shift+Tab steps back from the second action to the first.
ui.Focus(Overview, 2)
ui.Press(Tab, Shift)
ui.Press Enter
main.Expect "stop" [ "Stop w" ]
check "stopped again" false (ui.Shows "Running")

ui.Click("Storage", topmost)
ui.Click("Snapshot now", rightmost)
main.Expect "click an action" [ "snapshot w" ]

// Typed values arrive in field order, in their exact wire form.
ui.Run(Permissions, 1)
for text in [ "Allow writing"; "Session"; "Folder" ] do ui.MustShow text
main.Expect "a form waits for submission" []
ui.Click("docs", rightmost)
ui.Press Enter
main.Expect "submit defaults" [ "share w 1|Session|docs" ]
check "a changed grant voids the old pin" true (Result.isError (pin.Open()))
main.Expect "a void pin launches nothing" []

// Change both pickers: the toggle by pointer, the choice by keyboard.
ui.Run(Permissions, 1) // focus starts in the folder editor, after both pickers
ui.Click("Off", topmost)
for _ in 1 .. 2 do ui.Press(Tab, Shift) // past Session, back to Always
ui.Press Enter
main.Expect "picking does not submit" []
for _ in 1 .. 2 do ui.Press Tab // past Session, on to the editor
ui.Press Enter
main.Expect "submit changed toggle and choice" [ "share w 0|Always|docs" ]

// Focus never outlives the content it was given for.
ui.Focus(Overview, 1)
ui.Press Down
ui.Press Enter
main.Expect "changing machines drops the focused action" []
selected ui main house
ui.Focus(Overview, 1)
ui.Press F5
ui.Press Enter
main.Expect "a refresh drops the focused action" []
for effect in [ "Start h"; "Stop h" ] do // focusing again acts on the new machine
    ui.Press Tab
    ui.Press Enter
    main.Expect "refocused action" [ effect ]
ui.Press Up
selected ui main work

ui.Run(Storage, 2)
ui.Replace "99"
ui.Press Enter
main.Expect "out of range never reaches the provider" []
ui.Press Esc
ui.Run(Storage, 2)
ui.Replace "16"
ui.Press Enter
main.Expect "in range" [ "quota w 16" ]

ui.Run(Tools, 1)
main.Expect "a failing action ran once" [ "check w" ]
ui.MustShow "Disk is locked"

work.Label <- "Office"
ui.Press F5
ui.MustShow "Office"
selected ui main work

// ---- New machines -----------------------------------------------------------

ui.New 1
ui.Type "zzz"
ui.MustShow "zzz"
ui.Press Esc
check "a cancelled draft is gone" false (ui.Shows "zzz")
main.Expect "cancel creates nothing" []
selected ui main work

// N and 2 are text here, not shortcuts.
ui.New 1
ui.Type "nova 2"
ui.Press Enter
main.Expect "create" [ "create nova 2" ]
let nova = main.Boxes.[4]
check "created name" "nova 2" nova.Label
ui.Click("nova 2", leftmost)
selected ui main nova

ui.New 1
ui.Type "nova 2"
ui.Press Enter
ui.MustShow "Name in use"
main.Expect "a duplicate is refused" []
check "no duplicate" 5 main.Boxes.Count
ui.Press Esc
selected ui main nova

// ---- Destructive actions ----------------------------------------------------

for cancel in [ Enter; Esc ] do // Cancel has the focus at first
    ui.Run(Overview, 2)
    main.Expect "deletion asks first" []
    ui.Press cancel
    main.Expect "deletion cancelled" []
    selected ui main nova
ui.Run(Overview, 2)
ui.Press Tab
ui.Press Enter
main.Expect "deletion confirmed" [ "delete nova 2" ]
check "deleted" false (main.Boxes.Contains nova)
check "gone from the window" false (ui.Shows "nova 2")

// ---- Window sizes -----------------------------------------------------------

ui.Click("Office", leftmost)
for w, h in [ 320, 240; 480, 360; 940, 620 ] do
    let size = sprintf "%dx%d" w h
    ui.Resize(w, h)
    ui.CheckLayout size
    for section in [ Overview; Permissions; Storage; Tools; Applications ] do
        ui.Press section
        ui.CheckLayout (sprintf "%s section %d" size section)
    ui.Focus(Applications, 1)
    ui.MustShow work.App
    ui.Press Enter
    main.Expect (size + " launch") [ "open w/main" ]
    ui.New 1
    ui.CheckLayout (size + " form")
    ui.Type "tiny"
    ui.MustShow "tiny"
    ui.Press Esc
    main.Expect (size + " cancel") []

// ---- Long lists -------------------------------------------------------------

let crowd = [ for n in 1 .. 40 -> box (string n) (sprintf "m%02d" n) "Persistent" (sprintf "app %02d" n) ]
let many = Fixture("Crowd", "Create machine", crowd, 0)
let long = start [ many ] None
check "the last machine starts out of view" false (long.Shows "m40")
long.WheelTo("m02", leftmost, "m40")
long.Click("m40", leftmost)
selected long many crowd.[39]
long.Resize(320, 240)
for _ in 1 .. 39 do long.Press Up
selected long many crowd.[0]
for _ in 1 .. 39 do long.Press Down
selected long many crowd.[39]
long.CheckLayout "long list at 320x240"

let busy = Fixture("Busy", "Create machine", [ box "t" "Tasks" "Persistent" "Runner" ], 30)
let tasks = start [ busy ] None
tasks.Focus(Tools, 31) // after Check disk
tasks.MustShow "task 30"
tasks.Press Enter
busy.Expect "keyboard reaches the last action" [ "task 30" ]
let wheel = Ui(serve [ busy ] None, 480, 360)
wheel.Press Tools
wheel.WheelTo("Check disk", rightmost, "task 30")
wheel.Click("task 30", rightmost)
busy.Expect "the wheel reaches the last action" [ "task 30" ]

let zones =
    [ for n in 1 .. 12 ->
          let name = sprintf "zone %02d" n
          // Every provider uses the same machine and entry ids.
          Fixture(name, "Add to " + name, [ box "x" name "Persistent" (sprintf "tool %02d" n) ], 0) ]
let wide = start zones None
wide.Resize(480, 360)
let reached =
    [ for _ in 1 .. zones.Length do
          wide.Focus(Applications, 1)
          yield! zones |> List.filter (fun z -> wide.Caption z.Boxes.[0].App)
          wide.Press Enter
          wide.Press Down ]
check "one selected provider at a time" zones.Length reached.Length
for zone in zones do zone.Expect "every provider's machine is reachable" [ "open x/main" ]
wide.Press KeyN
for _ in 1 .. 12 do wide.Press Tab
wide.MustShow "Add to zone 12"
wide.Press Enter
wide.Type "late"
wide.Press Enter
for zone in List.take 11 zones do zone.Expect "other providers are untouched" []
zones.[11].Expect "the last provider's offer" [ "create late" ]

// Machines of the same name are told apart by provider in the left pane, whatever
// the section. The small window's list has room for the selected row alone.
let twins =
    [ for name in [ "North"; "South" ] ->
          Fixture(name, "Create machine", [ box "x" "Twin" "Persistent" (name + " app") ], 0) ]
let pair = start twins None
for w, h, alone in [ 940, 620, false; 320, 240, true ] do
    pair.Resize(w, h)
    pair.Press Home
    for twin in twins do
        for section in [ Overview; Permissions; Storage; Applications; Tools ] do
            pair.Press section
            let listed = [ for t in twins do if pair.Lists("Twin", t.Provider.Label) then yield t.Provider.Label ]
            check (sprintf "providers listed at %dx%d, section %d" w h section)
                (if alone then [ twin.Provider.Label ] else [ "North"; "South" ]) listed
        selected pair twin twin.Boxes.[0]
        pair.Press Down

// ---- Independent windows ----------------------------------------------------

let solo name = Fixture(name, "Create machine", [ box "x" name "Persistent" (name + " app") ], 0)
let east, west = solo "East", solo "West"
let left, right = start [ east ] None, start [ west ] None
left.New 1
left.Type "draft"
check "no foreign machine" false (right.Shows "East")
right.Run(Applications, 1)
west.Expect "the right window acts on its own provider" [ "open x/main" ]
east.Expect "the left provider is untouched" []
check "no foreign draft" false (right.Shows "draft")
right.Disconnect()
left.Press Enter
east.Expect "the left form survives" [ "create draft" ]

// Two windows on one server have separate lanes but share the app menu.
let shared = solo "Shared"
let sharedMenu, sharedPins = appMenu ()
let server = serve [ shared ] (Some sharedPins)
let first, second = Ui(server, 940, 620), Ui(server, 940, 620)
first.Run(Applications, 2)
check "pinned once" 1 sharedMenu.Count
second.Press F5
second.Press Applications
second.MustShow "Remove from app menu"

// Without any provider the window still explains itself and takes input.
let empty = start [] None
empty.CheckLayout "no providers"
for code in [ Home; Down; Up; Tab; Enter; F5; Applications ] do empty.Press code
empty.CheckLayout "no providers after input"

printfn "machines app: browsing, launch, pins, forms, errors, confirmation, resize, scrolling and isolation PASS"
