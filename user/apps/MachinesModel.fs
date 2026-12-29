/// Catalog, navigation and requests for the Machines window. The view lays out
/// Content and sends Commands back; nothing here knows about geometry.
module MachinesModel

type Tone =
    | Normal
    | Muted
    | Alert

type Command =
    | Refresh
    | NewMachine
    | SelectMachine of row: int
    | SelectTab of tab: int
    /// origin is the source handle when a source, not a machine, made the offer.
    | Begin of subject: string * origin: int64 option * offer: MachineProtocol.Offer
    | OpenApp of app: MachineProtocol.App
    | PinApp of app: MachineProtocol.App
    | UnpinApp of app: MachineProtocol.App
    | Edit of field: int
    | Pick of field: int * value: string
    | Submit
    | Cancel

type Button =
    { Text: string
      Command: Command
      Selected: bool
      Danger: bool }

type Block =
    | Heading of string
    | Paragraph of tone: Tone * text: string
    | Fact of name: string * value: string
    | Action of button: Button * detail: string
    | Entry of title: string * detail: string * buttons: Button[]
    | Choices of label: string * buttons: Button[]
    | Input of label: string * field: int

/// Machines in display order: by group, then source, then the source's order.
type Row =
    { Group: int
      Source: MachineProtocol.Source
      Machine: MachineProtocol.Machine }

/// An offer being filled in or confirmed. Values follow Offer.Fields.
type Draft =
    { Offer: MachineProtocol.Offer
      Subject: string
      Origin: int64 option
      Values: string[]
      mutable Confirming: bool
      mutable Problem: string }

/// A source action in flight, with the machines that existed before it.
type Creation = { Origin: int64; Known: int64[] }

type State =
    { Client: MachineProtocol.Client
      mutable Sources: MachineProtocol.Source[]
      mutable Rows: Row[]
      mutable Current: int            // index into Rows, or -1
      mutable Selected: int64 option  // survives a failed refresh
      mutable Tabs: string[]
      mutable Tab: string
      mutable Creating: bool
      mutable Draft: Draft option
      mutable Created: Creation option
      mutable Loaded: bool
      mutable Busy: bool              // from any request until the next catalog
      mutable Working: string
      mutable Status: string
      mutable StatusFailed: bool
      mutable Failure: string         // why there is no catalog
      mutable Content: Block[]
      mutable Stops: Command[]        // focusable controls of Content, in order
      mutable Focus: int              // index into Stops, or -1
      mutable Screen: int             // changes when Content is about something else
      mutable Revision: int }         // changes whenever a new layout is needed

// ---- Text -------------------------------------------------------------------

let isBlank (s: string) : bool =
    let mutable i = 0
    while i < s.Length && int s.[i] <= 32 do i <- i + 1
    i = s.Length

let private orElse (fallback: string) (s: string) : string = if isBlank s then fallback else s

let private digits (value: int) : string =
    let mutable left = if value < 0 then 0L - int64 value else int64 value
    let mutable text = "0123456789".Substring(int (left % 10L), 1)
    left <- left / 10L
    while left > 0L do
        text <- "0123456789".Substring(int (left % 10L), 1) + text
        left <- left / 10L
    if value < 0 then "-" + text else text

let private decimalWithin (s: string) (low: int) (high: int) : bool =
    let negative = s.Length > 0 && s.[0] = '-'
    let mutable i = if negative then 1 else 0
    let mutable ok = s.Length > i
    let mutable value = 0L
    while ok && i < s.Length do
        let digit = int s.[i] - 48
        value <- value * 10L + int64 digit
        ok <- digit >= 0 && digit <= 9 && value <= 2147483648L
        i <- i + 1
    let signed = if negative then 0L - value else value
    ok && signed >= int64 low && signed <= int64 high

let private contains (items: string[]) (item: string) : bool =
    let mutable i = 0
    while i < items.Length && items.[i] <> item do i <- i + 1
    i < items.Length

// ---- Catalog projections ----------------------------------------------------

[<Literal>]
let Overview = "Overview"
[<Literal>]
let Applications = "Applications"

let private commonTabs () : string[] =
    [| Overview; "Permissions"; "Storage"; Applications; "Tools" |]

// Mode is display text. Anything unfamiliar is one of the user's own machines,
// and its exact mode is shown in the overview.
let private groupOf (mode: string) : int =
    if mode = "System" then 0 elif mode = "Disposable" then 2 else 1

let groupLabel (group: int) : string =
    if group = 0 then "System" elif group = 2 then "Disposable" else "My machines"

let private arrange (sources: MachineProtocol.Source[]) : Row[] =
    let mutable count = 0
    for i = 0 to sources.Length - 1 do
        count <- count + sources.[i].Machines.Length
    let rows = Array.zeroCreate<Row> count
    let mutable n = 0
    for group = 0 to 2 do
        for i = 0 to sources.Length - 1 do
            let source: MachineProtocol.Source = sources.[i]
            for j = 0 to source.Machines.Length - 1 do
                let machine: MachineProtocol.Machine = source.Machines.[j]
                if groupOf machine.Mode = group then
                    rows.[n] <- { Group = group; Source = source; Machine = machine }
                    n <- n + 1
    rows

let private rowOf (rows: Row[]) (handle: int64) : int =
    let mutable found = -1
    for i = rows.Length - 1 downto 0 do
        if rows.[i].Machine.Handle = handle then found <- i
    found

let private defaultRow (rows: Row[]) : int =
    let mutable found = if rows.Length > 0 then 0 else -1
    for i = rows.Length - 1 downto 0 do
        if rows.[i].Group = 1 then found <- i
    found

let private createdRow (rows: Row[]) (creation: Creation) : int =
    let mutable found = -1
    for i = rows.Length - 1 downto 0 do
        if rows.[i].Source.Handle = creation.Origin then
            let mutable known = false
            for j = 0 to creation.Known.Length - 1 do
                if creation.Known.[j] = rows.[i].Machine.Handle then known <- true
            if not known then found <- i
    found

let private tabsOf (s: State) : string[] =
    let mutable tabs = commonTabs ()
    if s.Current >= 0 then
        let machine: MachineProtocol.Machine = s.Rows.[s.Current].Machine
        for i = 0 to machine.Actions.Length - 1 do
            let section = orElse Overview machine.Actions.[i].Section
            if not (contains tabs section) then
                let more = Array.create (tabs.Length + 1) section
                Array.blit tabs 0 more 0 tabs.Length
                tabs <- more
    tabs

// ---- Content ----------------------------------------------------------------

type private Builder =
    { mutable Items: Block[]
      mutable Count: int }

let private add (b: Builder) (block: Block) : unit =
    if b.Count = b.Items.Length then
        let more = Array.zeroCreate<Block> (b.Count * 2)
        Array.blit b.Items 0 more 0 b.Count
        b.Items <- more
    b.Items.[b.Count] <- block
    b.Count <- b.Count + 1

let private addText (b: Builder) (tone: Tone) (text: string) : unit =
    if not (isBlank text) then add b (Paragraph(tone, text))

let private button (text: string) (command: Command) : Button =
    { Text = text; Command = command; Selected = false; Danger = false }

let private addOffer (b: Builder) (subject: string) (origin: int64 option) (offer: MachineProtocol.Offer) : unit =
    let more = offer.Destructive || offer.Fields.Length > 0
    let control: Button =
        { Text = (if more then offer.Label + "\u2026" else offer.Label)
          Command = Begin(subject, origin, offer)
          Selected = false
          Danger = offer.Destructive }
    add b (Action(control, offer.Detail))

let private addApp (b: Builder) (app: MachineProtocol.App) : unit =
    let launch = button "Open" (OpenApp app)
    let buttons =
        if not app.Pinnable then [| launch |]
        elif app.Pinned then [| launch; button "Remove from app menu" (UnpinApp app) |]
        else [| launch; button "Add to app menu" (PinApp app) |]
    add b (Entry(app.Label, app.Detail, buttons))

let private addMachine (b: Builder) (row: Row) (tab: string) : unit =
    let machine: MachineProtocol.Machine = row.Machine
    if tab = Overview then
        add b (Heading machine.Label)
        add b (Fact("State", orElse "Unknown" machine.State))
        add b (Fact("Type", orElse "Not specified" machine.Mode))
        add b (Fact("Marking", orElse "None" machine.Mark))
        add b (Fact("Source", row.Source.Label))
        addText b Normal machine.Detail
    let start = b.Count
    if tab = Applications then
        for i = 0 to machine.Entries.Length - 1 do addApp b machine.Entries.[i]
        if machine.Entries.Length = 0 then addText b Muted "This machine has no applications."
    for i = 0 to machine.Actions.Length - 1 do
        let offer: MachineProtocol.Offer = machine.Actions.[i]
        if orElse Overview offer.Section = tab then addOffer b machine.Label None offer
    if b.Count = start then
        addText b Muted (if tab = Overview then "No actions are available for this machine."
                         else "This machine has nothing under " + tab + ".")

let private addSources (b: Builder) (sources: MachineProtocol.Source[]) : unit =
    let start = b.Count
    for i = 0 to sources.Length - 1 do
        let source: MachineProtocol.Source = sources.[i]
        if source.Actions.Length > 0 then add b (Heading source.Label)
        let mutable section = Overview
        for j = 0 to source.Actions.Length - 1 do
            let offer: MachineProtocol.Offer = source.Actions.[j]
            let next = orElse Overview offer.Section
            if next <> section then
                section <- next
                addText b Muted section
            addOffer b source.Label (Some source.Handle) offer
    if b.Count = start then addText b Muted "No source offers new machines."

let private fieldLabel (field: MachineProtocol.Field) : string = orElse field.Key field.Label

let private toggleLabel (value: string) : string = if value = "1" then "On" else "Off"

let private addField (b: Builder) (field: MachineProtocol.Field) (index: int) (value: string) : unit =
    let pick (text: string) (choice: string) : Button =
        { Text = text; Command = Pick(index, choice); Selected = (choice = value); Danger = false }
    let label = fieldLabel field
    if field.Kind = MachineProtocol.Toggle then
        add b (Choices(label, [| pick (toggleLabel "0") "0"; pick (toggleLabel "1") "1" |]))
    elif field.Kind = MachineProtocol.Choice then
        add b (Choices(label, Array.init field.Choices.Length (fun i -> pick field.Choices.[i] field.Choices.[i])))
    elif field.Kind = MachineProtocol.Number then
        add b (Input(label + " (" + digits field.Min + " to " + digits field.Max + ")", index))
    else add b (Input(label, index))

let private addDraft (b: Builder) (draft: Draft) : unit =
    let offer: MachineProtocol.Offer = draft.Offer
    add b (Heading(if draft.Confirming then "Confirm: " + offer.Label else offer.Label))
    add b (Fact("Applies to", draft.Subject))
    addText b Normal offer.Detail
    let cancel = button "Cancel" Cancel
    if draft.Confirming then
        for i = 0 to offer.Fields.Length - 1 do
            let field: MachineProtocol.Field = offer.Fields.[i]
            let value = draft.Values.[i]
            add b (Fact(fieldLabel field, (if field.Kind = MachineProtocol.Toggle then toggleLabel value else value)))
        addText b Alert "This is a destructive action. Nothing happens until you confirm."
        let confirm: Button = { Text = "Confirm"; Command = Submit; Selected = false; Danger = true }
        add b (Choices("", [| cancel; confirm |]))
    else
        for i = 0 to offer.Fields.Length - 1 do addField b offer.Fields.[i] i draft.Values.[i]
        addText b Alert draft.Problem
        let submit = button (if offer.Destructive then "Continue\u2026" else offer.Label) Submit
        add b (Choices("", [| submit; cancel |]))

/// Focusable controls in one block. The view numbers them in the same order.
let stopCount (block: Block) : int =
    match block with
    | Action _ | Input _ -> 1
    | Entry(_, _, buttons) -> buttons.Length
    | Choices(_, buttons) -> buttons.Length
    | Heading _ | Paragraph _ | Fact _ -> 0

let private stopsOf (content: Block[]) : Command[] =
    let mutable count = 0
    for i = 0 to content.Length - 1 do count <- count + stopCount content.[i]
    let stops = Array.create count Cancel
    let mutable n = 0
    let put (at: int) (buttons: Button[]) : unit =
        for i = 0 to buttons.Length - 1 do stops.[at + i] <- buttons.[i].Command
    for i = 0 to content.Length - 1 do
        match content.[i] with
        | Action(control, _) -> stops.[n] <- control.Command
        | Input(_, field) -> stops.[n] <- Edit field
        | Entry(_, _, buttons) -> put n buttons
        | Choices(_, buttons) -> put n buttons
        | Heading _ | Paragraph _ | Fact _ -> ()
        n <- n + stopCount content.[i]
    stops

let private rebuild (s: State) : unit =
    let b: Builder = { Items = Array.zeroCreate<Block> 16; Count = 0 }
    match s.Draft with
    | Some draft -> addDraft b draft
    | None ->
        // The status bar holds one line; a failure is shown here in full.
        if s.StatusFailed then addText b Alert s.Status
        if s.Failure.Length > 0 then
            addText b Alert s.Failure
            add b (Choices("", [| button "Try again" Refresh |]))
        elif not s.Loaded then addText b Muted "Loading machines\u2026"
        elif s.Creating then addSources b s.Sources
        elif s.Current >= 0 then addMachine b s.Rows.[s.Current] s.Tab
        elif s.Sources.Length = 0 then addText b Muted "No machine sources are available."
        else addText b Muted "There are no machines yet. Choose New machine to create one."
    s.Content <- Array.sub b.Items 0 b.Count
    s.Stops <- stopsOf s.Content
    if s.Focus >= s.Stops.Length then s.Focus <- s.Stops.Length - 1
    s.Revision <- s.Revision + 1

let private retab (s: State) : unit =
    s.Tabs <- tabsOf s
    if not (contains s.Tabs s.Tab) then s.Tab <- Overview

/// Show different content, from the top and with nothing focused.
let private show (s: State) : unit =
    s.Focus <- -1
    s.Screen <- s.Screen + 1
    retab s
    rebuild s

// ---- Requests ---------------------------------------------------------------

let private request (s: State) (working: string) : unit =
    s.Busy <- true
    s.Working <- working + "\u2026"
    s.Status <- ""
    s.StatusFailed <- false
    rebuild s

let private send (s: State) (draft: Draft) : unit =
    s.Created <-
        match draft.Origin with
        | Some origin -> Some { Origin = origin; Known = Array.init s.Rows.Length (fun i -> s.Rows.[i].Machine.Handle) }
        | None -> None
    if s.Draft.IsSome then
        s.Draft <- None
        show s
    request s draft.Offer.Label
    MachineProtocol.invoke s.Client draft.Offer.Handle draft.Values

// The stop that edits a field: its editor, or the first of its choices.
let private fieldStop (s: State) (field: int) : int =
    let mutable found = -1
    for i = s.Stops.Length - 1 downto 0 do
        match s.Stops.[i] with
        | Edit f when f = field -> found <- i
        | Pick(f, _) when f = field -> found <- i
        | _ -> ()
    found

let private firstEditor (s: State) : int =
    let mutable found = 0
    for i = s.Stops.Length - 1 downto 0 do
        match s.Stops.[i] with
        | Edit _ -> found <- i
        | _ -> ()
    found

let private openDraft (s: State) (draft: Draft) : unit =
    s.Draft <- Some draft
    show s
    // Confirmation starts on Cancel, a form on its first editor.
    s.Focus <- if draft.Confirming then 0 else firstEditor s

let private start (s: State) (subject: string) (origin: int64 option) (offer: MachineProtocol.Offer) : unit =
    let draft: Draft =
        { Offer = offer
          Subject = subject
          Origin = origin
          Values = Array.init offer.Fields.Length (fun i -> offer.Fields.[i].Value)
          Confirming = offer.Fields.Length = 0
          Problem = "" }
    if offer.Destructive || offer.Fields.Length > 0 then openDraft s draft
    else send s draft

// The same rules as the server, which has the last word. Checking here keeps
// the form open; "" means the value is acceptable.
let private problemWith (field: MachineProtocol.Field) (value: string) : string =
    let label = fieldLabel field
    if field.Kind = MachineProtocol.Number then
        if decimalWithin value field.Min field.Max then ""
        else label + " must be a whole number from " + digits field.Min + " to " + digits field.Max + "."
    elif field.Kind = MachineProtocol.Choice then
        if contains field.Choices value then "" else "Choose a value for " + label + "."
    elif field.Kind = MachineProtocol.Text then
        if value.Length < field.Min then
            if value.Length = 0 then label + " is required."
            else label + " needs at least " + digits field.Min + " characters."
        elif field.Max > 0 && value.Length > field.Max then
            label + " can have at most " + digits field.Max + " characters."
        else ""
    else ""

let private submit (s: State) (draft: Draft) : unit =
    let mutable bad = -1
    for i = draft.Values.Length - 1 downto 0 do
        if (problemWith draft.Offer.Fields.[i] draft.Values.[i]).Length > 0 then bad <- i
    if bad >= 0 then
        draft.Problem <- problemWith draft.Offer.Fields.[bad] draft.Values.[bad]
        s.Focus <- fieldStop s bad
        rebuild s
    elif draft.Offer.Destructive && not draft.Confirming then
        draft.Confirming <- true
        openDraft s draft
    else send s draft

// ---- Public operations ------------------------------------------------------

/// Whether a command can act now. Offers and app handles are usable only
/// between a catalog and the next request, and a draft is modal.
let allowed (s: State) (command: Command) : bool =
    match command with
    | Refresh | Begin _ | OpenApp _ | PinApp _ | UnpinApp _ -> not s.Busy && s.Draft.IsNone
    | NewMachine | SelectMachine _ | SelectTab _ -> s.Draft.IsNone
    | Edit _ | Pick _ | Submit -> not s.Busy && s.Draft.IsSome
    | Cancel -> s.Draft.IsSome || s.Creating

let private setDraftValue (s: State) (field: int) (value: string) : bool =
    match s.Draft with
    | Some draft when field >= 0 && field < draft.Values.Length ->
        draft.Values.[field] <- value
        let stale = draft.Problem.Length > 0
        draft.Problem <- ""
        stale
    | _ -> false

/// Record an editor's text. Lays out again only to remove an old complaint.
let setValue (s: State) (field: int) (value: string) : unit =
    if setDraftValue s field value then rebuild s

let perform (s: State) (command: Command) : unit =
    if allowed s command then
        match command with
        | Refresh ->
            request s "Refreshing machines"
            MachineProtocol.snapshot s.Client
        | NewMachine ->
            s.Creating <- true
            show s
        | SelectMachine row ->
            if row >= 0 && row < s.Rows.Length then
                s.Current <- row
                s.Selected <- Some s.Rows.[row].Machine.Handle
                s.Creating <- false
                show s
        | SelectTab tab ->
            if tab >= 0 && tab < s.Tabs.Length then
                s.Tab <- s.Tabs.[tab]
                s.Creating <- false
                show s
        | Begin(subject, origin, offer) -> start s subject origin offer
        | OpenApp app ->
            request s ("Opening " + app.Label)
            MachineProtocol.openApp s.Client app.Handle
        | PinApp app ->
            request s ("Adding " + app.Label)
            MachineProtocol.pin s.Client app.Handle
        | UnpinApp app ->
            request s ("Removing " + app.Label)
            MachineProtocol.unpin s.Client app.Handle
        | Edit field -> s.Focus <- fieldStop s field
        | Pick(field, value) ->
            setDraftValue s field value |> ignore
            rebuild s
        | Submit ->
            match s.Draft with
            | Some draft -> submit s draft
            | None -> ()
        | Cancel ->
            if s.Draft.IsSome then s.Draft <- None else s.Creating <- false
            show s

let private refreshed (s: State) (sources: MachineProtocol.Source[]) : unit =
    let interrupted = s.Draft.IsSome
    s.Sources <- sources
    s.Rows <- arrange sources
    s.Draft <- None
    s.Loaded <- true
    s.Failure <- ""
    s.Busy <- false
    let created =
        match s.Created with
        | Some creation -> createdRow s.Rows creation
        | None -> -1
    let kept =
        match s.Selected with
        | Some handle -> rowOf s.Rows handle
        | None -> -1
    s.Created <- None
    s.Current <- if created >= 0 then created elif kept >= 0 then kept else defaultRow s.Rows
    s.Selected <- if s.Current >= 0 then Some s.Rows.[s.Current].Machine.Handle else None
    if created >= 0 then
        s.Creating <- false
        s.Tab <- Overview
    if created >= 0 || kept < 0 || interrupted then show s
    else
        // The same position may now be a different action: focus nothing.
        s.Focus <- -1
        let tab = s.Tab
        retab s
        if s.Tab <> tab then s.Screen <- s.Screen + 1
        rebuild s

let receive (s: State) (reply: MachineProtocol.Reply) : unit =
    match reply with
    | MachineProtocol.Status result ->
        match result with
        | Ok message ->
            s.Status <- orElse "Done." message
            s.StatusFailed <- false
        | Error message ->
            s.Status <- orElse "The action failed." message
            s.StatusFailed <- true
            s.Created <- None
        s.Busy <- true
        rebuild s
        MachineProtocol.snapshot s.Client
    | MachineProtocol.Catalog(Ok sources) -> refreshed s sources
    | MachineProtocol.Catalog(Error message) ->
        s.Sources <- Array.zeroCreate<MachineProtocol.Source> 0
        s.Rows <- Array.zeroCreate<Row> 0
        s.Current <- -1
        s.Draft <- None
        s.Loaded <- false
        s.Busy <- false
        s.Failure <- orElse "The machine list is unavailable." message
        show s

/// The field being edited, or -1.
let editing (s: State) : int =
    if s.Focus < 0 then -1
    else
        match s.Stops.[s.Focus] with
        | Edit field -> field
        | _ -> -1

/// Move focus through the detail controls, wrapping at either end.
let cycle (s: State) (delta: int) : unit =
    let count = s.Stops.Length
    if count > 0 then
        s.Focus <-
            if s.Focus < 0 then (if delta > 0 then 0 else count - 1)
            else (s.Focus + delta + count) % count

/// Enter or Space on the focused control. From an editor, continue to the next
/// control, or submit when no editor follows.
let activate (s: State) : unit =
    if s.Focus >= 0 then
        match s.Stops.[s.Focus] with
        | Edit _ ->
            let mutable last = true
            for i = s.Focus + 1 to s.Stops.Length - 1 do
                match s.Stops.[i] with
                | Edit _ -> last <- false
                | _ -> ()
            if last then perform s Submit else cycle s 1
        | command -> perform s command

let statusLine (s: State) : string =
    if s.Status.Length > 0 then s.Status
    elif s.Busy then s.Working
    elif s.Failure.Length > 0 then s.Failure
    elif s.Draft.IsSome then "Tab moves between controls. Esc cancels."
    else "N new machine, F5 refresh, 1-5 sections, Tab actions"

/// Create the window's state and request the first catalog.
let create (client: MachineProtocol.Client) : State =
    let s: State =
        { Client = client
          Sources = Array.zeroCreate<MachineProtocol.Source> 0
          Rows = Array.zeroCreate<Row> 0
          Current = -1
          Selected = None
          Tabs = commonTabs ()
          Tab = Overview
          Creating = false
          Draft = None
          Created = None
          Loaded = false
          Busy = false
          Working = ""
          Status = ""
          StatusFailed = false
          Failure = ""
          Content = Array.zeroCreate<Block> 0
          Stops = Array.zeroCreate<Command> 0
          Focus = -1
          Screen = 0
          Revision = 0 }
    request s "Loading machines"
    MachineProtocol.snapshot client
    s
