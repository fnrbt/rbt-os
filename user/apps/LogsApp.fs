module LogsApp

open Rbt.Renderer
open Rbt.Renderer.Types

[<Literal>]
let WinW = 900
[<Literal>]
let WinH = 540

let private groups =
    [| "All"; "Kernel"; "ACPI / PCI"; "Wi-Fi"; "Network"; "Graphics"; "USB / Input";
       "Storage"; "Audio"; "Power"; "Applications"; "Firmware"; "Scheduler" |]

let private lower c = if c >= 'A' && c <= 'Z' then char (int c + 32) else c

/// True when index i falls between the two halves of a surrogate pair.
let private splitsPair (s: string) i =
    if i <= 0 || i >= s.Length then false
    else
        let high = int s.[i-1]
        let low = int s.[i]
        high >= 0xD800 && high <= 0xDBFF && low >= 0xDC00 && low <= 0xDFFF

let private contains (s: string) (query: string) =
    let mutable i = 0
    let mutable found = false
    while not found && i <= s.Length - query.Length do
        let mutable j = 0
        while j < query.Length && lower s.[i+j] = lower query.[j] do j <- j + 1
        found <- j = query.Length
        i <- i + 1
    found

let private groupNumber (name: string) =
    let mutable i = groups.Length - 1
    while i > 0 && groups.[i] <> name do i <- i - 1
    i

// One cache slot per possible retained sequence, independent of the lifetime
// of the process. Matching sequences are a second ring, not a list we shift
// or reconstruct every time the producer wraps. [First,Loaded) is cached;
// [First,Scan) is indexed for the active filter.
let private capacity = 32768
let private slot (seqNo: int64) = int seqNo &&& (capacity - 1)

type private Index =
    { Entries: LogReader.Entry[]
      Categories: int[]
      Matches: int64[]
      Groups: int[]
      Levels: int[]
      mutable Source: int
      mutable Boot: int64
      mutable Position: int64
      mutable First: int64
      mutable Retained: int64
      mutable Loaded: int64
      mutable Scan: int64
      mutable Target: int64
      mutable Missing: int
      mutable Front: int
      mutable Count: int
      mutable Group: int
      mutable Level: int
      mutable Query: string }

type private Selection =
    { mutable Top: int
      mutable Anchor: int
      mutable Focus: int }

let private selection () = { Top = 0; Anchor = -1; Focus = -1 }
let private firstSelected sel = min sel.Anchor sel.Focus
let private lastSelected sel = max sel.Anchor sel.Focus
let private selectedCount sel = if sel.Focus < 0 then 0 else lastSelected sel - firstSelected sel + 1

let private clearSelection sel =
    sel.Anchor <- -1
    sel.Focus <- -1

// Cached glyph runs are bounded by viewport height, not history length.
type private Row =
    { Seq: int64
      Time: Text.GlyphRun list
      Severity: Text.GlyphRun list
      Name: Text.GlyphRun list
      Message: Text.GlyphRun list }

type private Screen =
    { Raster: Backend
      Regular: Text.FontData list
      Bold: Text.FontData list
      Repairs: int[]
      mutable Width: int
      mutable Height: int
      mutable Dirty: int
      mutable Pending: int
      mutable Cache: Row option[] }

type private State =
    { Screen: Screen
      Log: Index
      Records: Selection
      Other: Selection
      mutable Tab: int
      mutable Section: int
      mutable Lines: string[]
      mutable Clipboard: string[]
      mutable ClipRecords: LogReader.Entry[]
      mutable Offset: int
      mutable Menu: int
      mutable Search: bool
      mutable Follow: bool
      mutable Paused: bool
      mutable SelectAll: bool
      mutable CopyAll: bool
      mutable SideTop: int
      mutable Details: string[]
      mutable DetailTop: int
      mutable TextStart: int
      mutable TextEnd: int
      mutable Drag: int
      mutable X: int
      mutable Y: int
      mutable Notice: string
      mutable ExportStatus: string }

let private toolbar = 1
let private sidebar = 2
let private rows = 4
let private details = 8
let private footer = 16
let private all = 31
let private dirty st mask = st.Screen.Dirty <- st.Screen.Dirty ||| mask
let private top = 72
let private lineH = 20
let private small st = st.Screen.Width < 440 || st.Screen.Height < 184
let private sideW st = if st.Screen.Width >= 630 then 146 else 0
let private bottom st = st.Screen.Height - 24
let private detailY st =
    if st.Tab <> 0 || st.Screen.Height < 300 then bottom st
    else bottom st - (if st.Screen.Height >= 400 then 104 else 74)
let private page st = max 1 ((detailY st - top - 24) / lineH)
let private sidePage st = max 1 ((bottom st - top - 24) / lineH)
let private previewRows st = max 0 ((bottom st - detailY st - 28) / 15)
let private searchX st = if sideW st = 0 then 108 else 154
let private searchRight st = st.Screen.Width - (if sideW st = 0 then 178 else 268)
let private sel st = if st.Tab = 0 then st.Records else st.Other
let private clipCount st = st.Clipboard.Length + st.ClipRecords.Length
let private total st = if st.Tab = 0 then st.Log.Count elif st.Tab = 1 then st.Lines.Length else clipCount st
let private maxTop st = max 0 (total st - page st)
let private entry index i = index.Entries.[slot index.Matches.[(index.Front + i) % capacity]]
let private levelCount index level =
    if level = -1 then index.Groups.[0]
    elif level = 6 then index.Levels.[4] + index.Levels.[5]
    else index.Levels.[level]
let private levelName level =
    if level = -1 then "All levels" elif level = 6 then "Errors" else LogReader.levelName level

let private resetDetail st =
    st.Details <- [||]
    st.DetailTop <- 0
    st.TextStart <- -1
    st.TextEnd <- -1
    dirty st details

let private refilter st =
    let index = st.Log
    st.SelectAll <- false
    st.CopyAll <- false
    index.Scan <- index.First
    index.Front <- 0
    index.Count <- 0
    clearSelection st.Records
    st.Records.Top <- 0
    resetDetail st
    dirty st all

let private sample index =
    // Read the wake cursor first: a publication racing this sample will
    // either be in Target or leave the change event ready (possibly both).
    index.Position <- logRingPos
    index.Target <- LogReader.head index.Source
    index.Retained <- min index.Target (LogReader.oldest index.Source)

let private switchSource st source =
    let index = st.Log
    index.Source <- source
    index.Boot <- LogReader.bootId source
    sample index
    index.First <- index.Retained
    index.Loaded <- index.First
    index.Missing <- 0
    for i = 0 to index.Groups.Length - 1 do index.Groups.[i] <- 0
    for i = 0 to index.Levels.Length - 1 do index.Levels.[i] <- 0
    st.Follow <- source = LogReader.current
    st.Paused <- false
    st.Screen.Cache <- Array.create (page st) None
    refilter st

let private countEntry index k delta =
    let g = index.Categories.[k]
    if g < 0 then index.Missing <- index.Missing + delta
    else
        let level = index.Entries.[k].Level
        index.Levels.[level] <- index.Levels.[level] + delta
        index.Groups.[0] <- index.Groups.[0] + delta
        if g > 0 then index.Groups.[g] <- index.Groups.[g] + delta

let private pending index = index.First < index.Retained || index.Scan < index.Target

let private batch st =
    let index = st.Log
    let selection = st.Records
    let mutable budget = 256
    let mutable dropped = 0
    let before = index.Count
    let loaded = index.Loaded
    let first = index.First
    while budget > 0 && index.First < index.Retained && index.First < index.Loaded do
        if index.Count > 0 && index.Matches.[index.Front] = index.First then
            index.Front <- (index.Front + 1) % capacity
            index.Count <- index.Count - 1
            dropped <- dropped + 1
        countEntry index (slot index.First) -1
        index.First <- index.First + 1L
        budget <- budget - 1
    if index.First = index.Loaded && index.First < index.Retained then
        index.First <- index.Retained
        index.Loaded <- index.First
    index.Scan <- max index.Scan index.First
    if dropped > 0 then
        selection.Top <- max 0 (selection.Top - dropped)
        if selection.Focus >= 0 && selection.Focus < dropped then resetDetail st
        if lastSelected selection < dropped then clearSelection selection
        else
            selection.Focus <- max 0 (selection.Focus - dropped)
            selection.Anchor <- max 0 (selection.Anchor - dropped)
    while budget > 0 && index.Scan < index.Target do
        let k = slot index.Scan
        if index.Scan = index.Loaded then
            match LogReader.read index.Source index.Scan with
            | None -> index.Categories.[k] <- -1
            | Some e ->
                index.Entries.[k] <- e
                index.Categories.[k] <- groupNumber (LogReader.group e)
            countEntry index k 1
            index.Loaded <- index.Loaded + 1L
        if index.Categories.[k] >= 0 && (index.Group = 0 || index.Group = index.Categories.[k]) then
            let e = index.Entries.[k]
            if (index.Level = -1 || index.Level = e.Level || (index.Level = 6 && e.Level >= 4)) &&
               (index.Query.Length = 0 || contains e.Text index.Query || contains e.Source index.Query ||
                contains (LogReader.levelName e.Level) index.Query) then
                index.Matches.[(index.Front + index.Count) % capacity] <- index.Scan
                index.Count <- index.Count + 1
        index.Scan <- index.Scan + 1L
        budget <- budget - 1
    if st.Follow then selection.Top <- maxTop st
    // Also replace the transient indexing hint when a scan finds no rows.
    if dropped > 0 || before <> index.Count || (index.Count = 0 && not (pending index)) then dirty st rows
    if loaded <> index.Loaded || first <> index.First then dirty st sidebar
    if st.Menu = 2 then dirty st toolbar
    dirty st footer

let private follow st enabled =
    st.Follow <- enabled
    if enabled then
        st.Paused <- false
        st.Records.Top <- maxTop st
        dirty st rows
    dirty st (toolbar ||| footer)

let private pause st =
    if st.Log.Source = LogReader.current then
        st.Paused <- not st.Paused
        follow st (not st.Paused)

let private scroll st y =
    let selection = sel st
    selection.Top <- max 0 (min (maxTop st) y)
    if st.Tab = 0 && st.Follow && selection.Top < maxTop st then follow st false
    dirty st rows

let private select st i extend =
    let selection = sel st
    if i >= 0 && i < total st then
        if not extend || selection.Anchor < 0 then selection.Anchor <- i
        selection.Focus <- i
        if st.Tab = 0 then
            st.SelectAll <- false
            st.CopyAll <- false
            if st.Follow then follow st false
            resetDetail st
        scroll st (min i (max selection.Top (i - page st + 1)))
        dirty st footer

let private move st delta wrap extend =
    let selection = sel st
    let n = total st
    if n > 0 then
        let mutable target = selection.Focus + delta
        if selection.Focus < 0 then
            target <- if delta < 0 then min (n - 1) (selection.Top + page st - 1) else selection.Top
            if wrap then target <- if delta < 0 then n - 1 else 0
            elif delta > 1 || delta < -1 then target <- selection.Top + delta
        if not wrap && (delta > 1 || delta < -1) then scroll st (selection.Top + delta)
        if wrap then target <- (target + n) % n
        select st (max 0 (min (n - 1) target)) extend

let private openTab st tab =
    st.Tab <- tab
    st.Menu <- 0
    st.Search <- false
    st.Other.Top <- 0
    st.Offset <- 0
    clearSelection st.Other
    if tab = 1 then st.Lines <- LogDiagnostics.snapshot st.Section
    elif tab = 0 then
        if st.Follow then st.Records.Top <- maxTop st
        else st.Records.Top <- min st.Records.Top (maxTop st)
    dirty st all

let private otherLine st i =
    if st.Tab = 1 then st.Lines.[i]
    elif st.ClipRecords.Length > 0 then LogReader.format st.ClipRecords.[i]
    else st.Clipboard.[i]

let private notice st text =
    st.Notice <- text
    dirty st footer

let private detailText st =
    let text = (entry st.Log st.Records.Focus).Text
    let a = min st.TextStart st.TextEnd
    let b = max st.TextStart st.TextEnd
    text.Substring(a, b-a)

// Like Editor, the clipboard belongs to this process, not a shared heap.
// Copying a large range pins immutable, sanitized records; formatting is
// deferred until the user reads the corresponding line in the Clip tab.
let private copy st =
    let selection = sel st
    let count = selectedCount selection
    let start = firstSelected selection
    if st.Tab = 0 && st.TextStart >= 0 && st.TextStart <> st.TextEnd then
        st.Clipboard <- [| detailText st |]
        st.ClipRecords <- [||]
    elif count > 0 then
        if st.Tab = 0 then
            st.ClipRecords <- Array.init count (fun i -> entry st.Log (start + i))
            st.Clipboard <- [||]
        elif st.Tab = 2 && st.ClipRecords.Length > 0 then
            if count <> st.ClipRecords.Length then
                st.ClipRecords <- Array.init count (fun i -> st.ClipRecords.[start+i])
                openTab st 2
        else
            st.Clipboard <- Array.init count (fun i -> otherLine st (start + i))
            st.ClipRecords <- [||]
            if st.Tab = 2 then openTab st 2
    if count = 0 then notice st "Select a record or drag across text to copy"
    else notice st ("Copied " + string (clipCount st) + " to Clip  |  Ctrl+V pastes into search")

let private copySelection st =
    if st.Tab = 0 && st.SelectAll then st.CopyAll <- true
    else copy st

let private selectAll st =
    if st.Tab = 0 && pending st.Log then
        // Include every match up to this snapshot's head, including entries
        // whose scan has not yet run. A subsequent Ctrl+C stays nonblocking.
        st.SelectAll <- true
    elif total st > 0 then
        select st (total st - 1) false
        (sel st).Anchor <- 0

let private export st kind =
    let count = if kind = "selected" then selectedCount st.Records else st.Log.Count
    let first = if kind = "selected" then firstSelected st.Records else 0
    st.Menu <- 0
    dirty st toolbar
    if (kind = "filtered" || (kind = "selected" && st.SelectAll)) && pending st.Log then
        notice st "Indexing in progress. Export when complete."
    elif kind <> "all" && count = 0 then notice st "No records to export"
    else
        let seqs = if kind = "all" then [||] else Array.init count (fun i -> (entry st.Log (first+i)).Seq)
        if LogExport.request kind st.Log.Source seqs then notice st "USB export queued"
        else notice st ("Cannot queue export: " + st.ExportStatus)

let private editSearch st text =
    st.Log.Query <- text
    refilter st

let private key st code mods =
    let ctrl = mods &&& 0x11 <> 0
    let shift = mods &&& 0x22 <> 0
    let selection = sel st
    let logs = st.Tab = 0
    notice st ""
    if code = 1 then
        if st.Menu <> 0 then st.Menu <- 0
        elif logs && (st.Search || st.Log.Query.Length > 0) then
            st.Search <- false
            if st.Log.Query.Length > 0 then editSearch st ""
        elif st.Tab <> 0 && selection.Focus < 0 then openTab st 0
        else
            st.SelectAll <- false
            st.CopyAll <- false
            clearSelection selection
            resetDetail st
            dirty st rows
        dirty st toolbar
    elif st.Menu = 1 then
        if code = 2 || code = 28 then export st "all"
        elif code = 3 then export st "selected"
        elif code = 4 then export st "filtered"
    elif ctrl then
        match code with
        | 33 ->
            if not logs then openTab st 0
            st.Search <- true
            st.Menu <- 0
            dirty st toolbar
        | 30 -> selectAll st
        | 46 -> copySelection st
        | 47 when logs && st.Search && clipCount st > 0 ->
            let s = if st.Clipboard.Length > 0 then st.Clipboard.[0] else st.ClipRecords.[0].Text
            editSearch st (if s.Length > 128 then s.Substring(0, (if splitsPair s 128 then 127 else 128)) else s)
        | 31 ->
            if not logs then openTab st 0
            st.Menu <- 1
            dirty st toolbar
        | _ -> ()
    else
        match code with
        | 15 -> openTab st ((st.Tab + (if shift then 2 else 1)) % 3)
        | 61 | 28 when logs ->
            st.Search <- false
            dirty st toolbar
            move st (if shift then -1 else 1) true false
        | 63 when st.Tab = 1 -> openTab st 1
        | 102 -> select st 0 shift
        | 107 -> select st (total st - 1) shift
        | 103 -> move st -1 false shift
        | 108 -> move st 1 false shift
        | 104 -> move st (-page st) false shift
        | 109 -> move st (page st) false shift
        | 105 | 106 when not logs ->
            st.Offset <- max 0 (st.Offset + (if code = 105 then -20 else 20))
            dirty st rows
        | 57 when logs && not st.Search -> pause st
        | 14 when st.Search && st.Log.Query.Length > 0 ->
            let q = st.Log.Query
            editSearch st (q.Substring(0, q.Length - (if splitsPair q (q.Length - 1) then 2 else 1)))
        | _ when st.Search && st.Log.Query.Length < 128 ->
            match KeyMap.translate (code + 8) shift with
            | Some k when k.Length = 1 -> editSearch st (st.Log.Query + k)
            | _ -> ()
        | _ -> ()

let private ink = Color.rgb 32uy 43uy 56uy
let private muted = Color.rgb 81uy 96uy 110uy
let private blue = Color.rgb 40uy 77uy 128uy
let private border = Color.rgb 159uy 169uy 180uy
let private chrome = Color.rgb 229uy 233uy 237uy
let private pale = Color.rgb 244uy 247uy 250uy
let private selected = Color.rgb 198uy 223uy 252uy
let private warning = Color.rgb 147uy 81uy 0uy
let private error = Color.rgb 170uy 36uy 44uy
let private green = Color.rgb 22uy 106uy 71uy
let private tone level = if level >= 4 then error elif level = 3 then warning elif level = 2 then green else muted

let private fill cmds x y w h color =
    if w <= 0 || h <= 0 then cmds
    else FillRect(rect (float x) (float y) (float w) (float h), color) :: cmds

let private draw cmds x y color runs =
    DrawGlyphs(vec2 (float x) (float y), runs, Solid color) :: cmds

let private shape fonts text = Text.layoutWithFallback fonts 12.0 text
// Advances are fractional, so round up: a width must hold what is painted.
let private measure fonts text = int (ceil (Text.measureWidthWithFallback fonts 12.0 text))
/// Longest prefix within a pixel width, never ending inside a surrogate pair.
let private fit fonts width (s: string) =
    let mutable a = 0
    let mutable b = min s.Length (max 0 width)
    if b = s.Length && measure fonts s <= width then b
    else
        while a < b do
            let mid = (a + b + 1) / 2
            if measure fonts (s.Substring(0, mid)) <= width then a <- mid else b <- mid - 1
        if splitsPair s a then a - 1 else a

let private clipped fonts width (s: string) =
    let n = fit fonts width s
    if n = s.Length then s
    else
        let dots = measure fonts "..."
        if n < 4 || dots > width then ""
        else s.Substring(0, fit fonts (width-dots) (s.Substring(0,n))) + "..."

let private label cmds fonts x y color text = draw cmds x y color (shape fonts text)

let private button c fonts x y width active text =
    let bg = if active then blue else pale
    let fg = if active then Color.white else ink
    let mutable cmds = fill c x y width 26 (if active then blue else border)
    cmds <- fill cmds (x+1) (y+1) (width-2) 24 bg
    let shown = clipped fonts (width-4) text
    label cmds fonts (x + (width - measure fonts shown) / 2) (y+17) fg shown

let private sourceLabel i =
    if i = 0 then "Current"
    elif i = 1 then "Previous"
    elif LogReader.bootId LogReader.crash <> 0L then "Crash !"
    else "Crash"

let private renderToolbar st =
    let ui = st.Screen
    let w = ui.Width
    let f = ui.Regular
    let index = st.Log
    let compact = sideW st = 0
    let mutable c = fill [] 0 0 w top chrome
    c <- button c ui.Bold 8 5 54 (st.Tab = 0) "Logs"
    c <- button c f 62 5 96 (st.Tab = 1) "Diagnostics"
    c <- button c f 158 5 46 (st.Tab = 2) "Clip"
    if st.Tab = 0 then
        if compact then c <- button c f 210 5 82 true (sourceLabel index.Source + " >")
        else
            for i = 0 to 2 do c <- button c f (218 + i*78) 5 78 (index.Source = i) (sourceLabel i)
        c <- button c f (w-144) 5 54 false "Copy"
        c <- button c ui.Bold (w-86) 5 78 false "Export..."
        if st.Menu = 1 then
            let bw = (w-16)/3
            c <- button c f 8 39 bw false "1. USB: complete"
            c <- button c f (8+bw) 39 bw false "2. Selected"
            c <- button c f (8+bw*2) 39 bw false "3. Filtered"
        elif st.Menu = 2 then
            let bw = (w-16)/7
            for i = 0 to 6 do
                let level = i-1
                let name = if i = 0 then "All" else levelName level
                let title = if w >= 800 then name + " " + string (levelCount index level) else name
                c <- button c f (8+i*bw) 39 bw (index.Level = level) title
        else
            let sx = searchX st
            let r = searchRight st
            c <- button c f 8 39 (sx-16) (index.Level <> -1) (levelName index.Level + " >")
            c <- fill c sx 39 (r-sx) 26 (if st.Search then blue else border)
            c <- fill c (sx+1) 40 (r-sx-2) 24 Color.white
            let prompt = index.Query.Length = 0 && not st.Search
            let text = if prompt then "Search logs  (Ctrl+F)" elif st.Search then index.Query + "|" else index.Query
            let mutable start = 0
            if st.Search && measure f text > r-sx-12 then
                let mutable limit = text.Length
                while start < limit do
                    let mid = (start + limit) / 2
                    if measure f (text.Substring(mid,text.Length-mid)) <= r-sx-12 then limit <- mid
                    else start <- mid+1
                if splitsPair text start then start <- start+1
            let s = if start > 0 then text.Substring(start,text.Length-start) else text
            c <- label c f (sx+6) 56 (if prompt then muted else ink) (clipped f (r-sx-12) s)
            let bw = if compact then 30 else 50
            c <- button c f (r+5) 39 bw false (if compact then "<" else "Prev")
            c <- button c f (r+5+bw) 39 bw false (if compact then ">" else "Next")
            if compact then c <- button c f (w-109) 39 101 true (clipped f 89 (groups.[index.Group] + " >"))
            elif index.Source = LogReader.current then
                c <- button c f (w-152) 39 70 st.Follow "Follow"
                c <- button c f (w-78) 39 70 st.Paused (if st.Paused then "Resume" else "Pause")
            else c <- label c f (w-140) 56 muted "Saved snapshot"
    else
        c <- button c f (w-72) 5 64 false "Copy"
        if st.Tab = 1 then
            c <- button c f 8 39 138 true (LogDiagnostics.sections.[st.Section] + " >")
            c <- button c f 154 39 110 false "Refresh  (F5)"
        else c <- label c f 14 56 muted "Local clipboard   |   Ctrl+V to paste into search"
        if w >= 630 then
            let hint = "Left / Right to scroll across lines"
            c <- label c f (w - 14 - measure f hint) 56 muted hint
    c <- fill c 0 (top-1) w 1 border
    List.rev c

let private sideCount st = if st.Tab = 1 then LogDiagnostics.sections.Length elif st.Tab = 2 then 0 else groups.Length + 2
let private renderSide st =
    let ui = st.Screen
    let w = sideW st
    let index = st.Log
    let mutable c = fill [] 0 top w (bottom st - top) pale
    c <- fill c (w-1) top 1 (bottom st - top) border
    let title = if st.Tab = 0 then "Sources" elif st.Tab = 1 then "Snapshots" else "Clipboard"
    c <- label c ui.Bold 10 (top+16) muted title
    let first = if st.Tab = 0 then st.SideTop else 0
    for i = first to min (sideCount st - 1) (first + sidePage st - 1) do
        let y = top + 24 + (i-first) * lineH
        let group = max 0 (i-2)
        let level = if i = 1 then 6 elif i = 2 then 3 else -1
        let active =
            if st.Tab = 1 then i = st.Section
            elif i = 1 || i = 2 then index.Level = level
            else index.Group = group && (group <> 0 || index.Level = -1)
        let name =
            if st.Tab = 1 then LogDiagnostics.sections.[i]
            elif i = 0 then "All messages" elif i = 1 then "Errors" elif i = 2 then "Warnings" else groups.[group]
        let color = if st.Tab = 0 && level >= 0 then tone level elif active then blue else ink
        if active then c <- fill c 4 y (w-9) lineH selected
        let fonts = if active then ui.Bold else ui.Regular
        let mutable right = w - 11
        if st.Tab = 0 then
            let n = if level >= 0 then levelCount index level else index.Groups.[group]
            let count = string n
            right <- right - measure ui.Regular count
            c <- label c ui.Regular right (y+14) color count
            right <- right - 6
        c <- label c fonts 10 (y+14) color (clipped fonts (right-10) name)
    if st.Tab = 0 && sidePage st < sideCount st then c <- label c ui.Regular 86 (top+16) muted "Scroll"
    List.rev c

let private timestamp us =
    let part = string (1000000L + us % 1000000L)
    string (us / 1000000L) + "." + part.Substring(1,6)

/// A long uptime gives up microseconds before it gives up digits to an ellipsis.
let private timeCell fonts width us =
    let s = timestamp us
    if measure fonts s <= width then s else clipped fonts width (s.Substring(0, s.Length-3))

let private messageX st = sideW st + (if sideW st = 0 then 202 else 246)
let private row st i (e: LogReader.Entry) =
    let ui = st.Screen
    let k = (st.Log.Front + i) % ui.Cache.Length
    match ui.Cache.[k] with
    | Some r when r.Seq = e.Seq -> r
    | _ ->
        let slim = sideW st = 0
        let r =
            { Seq = e.Seq
              Time = shape ui.Regular (timeCell ui.Regular (if slim then 72 else 88) e.Us)
              Severity = shape ui.Bold (LogReader.levelName e.Level)
              Name = shape ui.Regular (clipped ui.Regular (if slim then 54 else 79) e.Source)
              Message = shape ui.Regular (clipped ui.Regular (ui.Width - messageX st - 21) e.Text) }
        ui.Cache.[k] <- Some r
        r

let private renderRows st =
    let ui = st.Screen
    let selection = sel st
    let x = sideW st
    let width = ui.Width - x
    let height = detailY st - top
    let n = total st
    let levelX = x + (if x = 0 then 84 else 104)
    let nameX = levelX + 58
    let mutable c = fill [] x top width height Color.white
    c <- fill c x top width 24 pale
    if st.Tab = 0 then
        c <- label c ui.Bold (x+10) (top+16) muted "Time (s)"
        c <- label c ui.Bold levelX (top+16) muted "Level"
        c <- label c ui.Bold nameX (top+16) muted "Source"
        c <- label c ui.Bold (messageX st) (top+16) muted "Message"
    else
        c <- label c ui.Bold (x+10) (top+16) muted (if st.Tab = 1 then LogDiagnostics.sections.[st.Section] else "Copied text")
    if n = 0 then
        let hint =
            if st.Tab = 2 then "Nothing copied yet."
            elif st.Tab = 1 then "No snapshot available."
            elif st.Log.Boot = 0L then "No " + sourceLabel st.Log.Source + " log available."
            elif pending st.Log then "Indexing records..." else "No matching records."
        c <- label c ui.Regular (x+12) (top+44) muted hint
    for i = selection.Top to min (n-1) (selection.Top + page st - 1) do
        let y = top + 24 + (i - selection.Top) * lineH
        let active = i >= firstSelected selection && i <= lastSelected selection
        if active then c <- fill c x y (width-10) lineH selected
        elif i % 2 = 1 then c <- fill c x y (width-10) lineH pale
        if st.Tab = 0 then
            let e = entry st.Log i
            let r = row st i e
            let color = tone e.Level
            if e.Level >= 3 then c <- fill c x y 3 lineH color
            c <- draw c (x+10) (y+14) muted r.Time
            c <- draw c levelX (y+14) color r.Severity
            c <- draw c nameX (y+14) blue r.Name
            c <- draw c (messageX st) (y+14) (if e.Level >= 3 then color else ink) r.Message
        else
            let line = otherLine st i
            if st.Offset < line.Length then
                let start = if splitsPair line st.Offset then st.Offset+1 else st.Offset
                let s = if start = 0 then line else line.Substring(start,line.Length-start)
                c <- label c ui.Regular (x+10) (y+14) ink (clipped ui.Regular (width-27) s)
    if n > page st then
        let track = height-24
        let thumb = max 12 (track * page st / n)
        let dy = selection.Top * (track-thumb) / (maxTop st)
        c <- fill c (ui.Width-10) (top+24) 10 track chrome
        c <- fill c (ui.Width-9) (top+24+dy) 8 thumb border
    List.rev c

let private wrapText fonts width (text: string) =
    let lines = ResizeArray<string>()
    let mutable i = 0
    while i < text.Length do
        let rest = text.Substring(i, min (text.Length-i) width)
        let mutable n = max 1 (fit fonts width rest)
        // rest itself may end inside a pair. Always advance by a whole scalar.
        if splitsPair text (i+n) then n <- if n > 1 then n-1 else 2
        let mutable j = 0
        while j < n && text.[i+j] <> '\n' do j <- j+1
        if j < n then n <- j+1
        lines.Add(text.Substring(i,n))
        i <- i+n
    lines.ToArray()

let private renderDetails st =
    let ui = st.Screen
    let x = sideW st
    let y = detailY st
    let width = ui.Width - x
    let mutable c = fill [] x y width (bottom st-y) pale
    c <- fill c x y width 1 border
    if st.Records.Focus < 0 then
        c <- label c ui.Bold (x+10) (y+19) ink "Event details"
        c <- label c ui.Regular (x+10) (y+41) muted "Select a record for details. Drag to select a range."
        if bottom st-y >= 86 then
            c <- label c ui.Regular (x+10) (y+65) muted "Ctrl+F  Search     F3 / Shift+F3  Next / Previous     Space  Pause     Ctrl+S  Export"
    else
        let e = entry st.Log st.Records.Focus
        let info = "#" + string e.Seq + "    Boot " + string e.Boot + "    CPU " + string e.Cpu + "    PID " + string e.Pid + "    Event " + string e.EventId + "    " + timestamp e.Us + " s    " + e.Source
        if st.Details.Length = 0 then st.Details <- wrapText ui.Regular (width-35) e.Text
        let position =
            if st.Details.Length > previewRows st then string (st.DetailTop+1) + "/" + string st.Details.Length else ""
        let positionX = ui.Width - 10 - measure ui.Regular position
        c <- label c ui.Bold (x+10) (y+18) ink (clipped ui.Bold (min (width-46) (positionX-x-18)) info)
        let a = min st.TextStart st.TextEnd
        let b = max st.TextStart st.TextEnd
        let mutable offset = 0
        for i = 0 to min (st.Details.Length-1) (st.DetailTop + previewRows st - 1) do
            let line = st.Details.[i]
            if i >= st.DetailTop then
                let yy = y + 37 + (i-st.DetailTop)*15
                if b > offset && a < offset+line.Length then
                    let left = measure ui.Regular (line.Substring(0,max 0 (a-offset)))
                    let right = measure ui.Regular (line.Substring(0,min line.Length (b-offset)))
                    c <- fill c (x+10+left) (yy-12) (right-left) 15 selected
                c <- label c ui.Regular (x+10) yy (if e.Level >= 3 then tone e.Level else ink) line
            offset <- offset+line.Length
        if position.Length > 0 then c <- label c ui.Regular positionX (y+18) muted position
    List.rev c

let private renderFooter st =
    let ui = st.Screen
    let y = bottom st
    let index = st.Log
    let n = selectedCount (sel st)
    let mutable c = fill [] 0 y ui.Width 24 chrome
    c <- fill c 0 y ui.Width 1 border
    let mode =
        if st.Tab <> 0 then "Snapshot"
        elif pending index then "Indexing..."
        elif index.Source <> LogReader.current then "Saved"
        elif st.Paused then "Paused"
        elif st.Follow then "Live" else "Scrollback"
    let text =
        if st.Menu = 1 then st.ExportStatus
        elif st.Notice.Length > 0 then st.Notice
        elif st.Tab <> 0 then string (total st) + " lines   |   " + string n + " selected   |   Column " + string (st.Offset + 1)
        else
            "Boot " + string index.Boot + "   |   " + string index.Count + " matching   |   " +
            string n + " selected   |   " + string (index.First + int64 index.Missing) + " overwritten"
    c <- label c ui.Regular 10 (y+16) ink (clipped ui.Regular (ui.Width-108) text)
    c <- label c ui.Bold (ui.Width-82) (y+16) (if st.Follow && not st.Paused then green else muted) mode
    List.rev c

let private paint st mask =
    let ui = st.Screen
    if small st then
        ui.Raster.Submit [ Clear chrome; DrawGlyphs(vec2 8.0 19.0, shape ui.Regular "Enlarge the window to view logs", Solid ink) ]
    else
        if mask &&& toolbar <> 0 then ui.Raster.Submit (renderToolbar st)
        if mask &&& sidebar <> 0 && sideW st > 0 then ui.Raster.Submit (renderSide st)
        if mask &&& rows <> 0 then ui.Raster.Submit (renderRows st)
        if mask &&& details <> 0 && detailY st < bottom st then ui.Raster.Submit (renderDetails st)
        if mask &&& footer <> 0 then ui.Raster.Submit (renderFooter st)

// As in NetworkApp, pending damage is relative to the submitted frame,
// whereas each reusable GPU slot needs repairs since its own last use.
let private band st mask =
    if small st then struct (0,st.Screen.Height)
    else
        let a = if mask &&& toolbar <> 0 then 0 elif mask &&& (sidebar ||| rows) <> 0 then top elif mask &&& details <> 0 then detailY st else bottom st
        let b = if mask &&& footer <> 0 then st.Screen.Height elif mask &&& (sidebar ||| details) <> 0 then bottom st elif mask &&& rows <> 0 then detailY st else top
        struct (a,b)

let private present st surface =
    let ui = st.Screen
    if ui.Dirty <> 0 then
        paint st ui.Dirty
        ui.Pending <- ui.Pending ||| ui.Dirty
        for i = 0 to ui.Repairs.Length-1 do ui.Repairs.[i] <- ui.Repairs.[i] ||| ui.Dirty
        ui.Dirty <- 0
    let struct (a,b) = band st ui.Pending
    let ok = RawSurface.presentDamageWith surface (struct (0,a,ui.Width,b-a)) (fun i handle length ->
        let struct (first,stop) = band st ui.Repairs.[i]
        let fb = ui.Raster.Finish ()
        let copied = length >= ui.Width*ui.Height*4 && RawSurface.copyPixelRange handle fb.Px (first*ui.Width) ((stop-first)*ui.Width)
        if copied then ui.Repairs.[i] <- 0
        copied)
    if ok then ui.Pending <- 0
    ok

let private resize st surface =
    let struct (w,h) = RawSurface.size surface
    let ui = st.Screen
    ui.Width <- w
    ui.Height <- h
    ui.Raster.Init w h
    ui.Cache <- Array.create (page st) None
    ui.Pending <- 0
    st.SideTop <- min st.SideTop (max 0 (groups.Length+2-sidePage st))
    st.Drag <- 0
    let selection = sel st
    selection.Top <- if st.Tab = 0 && st.Follow then maxTop st else min selection.Top (maxTop st)
    resetDetail st
    dirty st all

let private sideClick st i =
    if st.Tab = 1 then
        st.Section <- i
        openTab st 1
    elif st.Tab = 0 then
        if i = 0 then
            st.Log.Group <- 0
            st.Log.Level <- -1
        elif i = 1 || i = 2 then
            let level = if i = 1 then 6 else 3
            st.Log.Level <- if st.Log.Level = level then -1 else level
        else st.Log.Group <- i-2
        refilter st

let private toolClick st x y =
    let w = st.Screen.Width
    let compact = sideW st = 0
    let index = st.Log
    let menu = st.Menu
    st.Menu <- 0
    dirty st toolbar
    if y >= 5 && y < 31 then
        if x >= 8 && x < 204 then openTab st (if x < 62 then 0 elif x < 158 then 1 else 2)
        elif st.Tab <> 0 then
            if x >= w-72 then copy st
        elif x >= w-86 then st.Menu <- if menu = 1 then 0 else 1
        elif x >= w-144 then copySelection st
        elif compact && x >= 210 && x < 292 then switchSource st ((index.Source+1)%3)
        elif not compact && x >= 218 && x < 452 then switchSource st ((x-218)/78)
    elif y >= 39 && y < 65 && x >= 8 && x < w-8 then
        if st.Tab = 1 then
            if x < 146 then sideClick st ((st.Section + 1) % LogDiagnostics.sections.Length)
            elif x >= 154 && x < 264 then openTab st 1
        elif st.Tab = 0 then
            if menu = 1 then
                let which = (x-8) / ((w-16)/3)
                export st (if which = 0 then "all" elif which = 1 then "selected" else "filtered")
            elif menu = 2 then
                index.Level <- min 5 ((x-8) / ((w-16)/7) - 1)
                refilter st
            elif x < searchX st then st.Menu <- 2
            elif x < searchRight st then st.Search <- true
            elif x < searchRight st + 5 + (if compact then 60 else 100) then
                let backwards = x < searchRight st + 5 + (if compact then 30 else 50)
                move st (if backwards then -1 else 1) true false
            elif compact then
                index.Group <- (index.Group + 1) % groups.Length
                refilter st
            elif index.Source = LogReader.current then
                if x < w-78 then follow st true else pause st

let private textPoint st x y =
    let line = max 0 (min (st.Details.Length-1) (st.DetailTop + (y-detailY st-25) / 15))
    let mutable pos = 0
    for i = 0 to line-1 do pos <- pos + st.Details.[i].Length
    pos + fit st.Screen.Regular (max 0 (x-sideW st-10)) st.Details.[line]

let private drag st =
    let y = st.Y
    if st.Drag = 1 then
        let i = (sel st).Top + max 0 (min (page st-1) ((y-top-24) / lineH))
        if i <> (sel st).Focus then select st (min (total st - 1) i) true
    elif st.Drag = 2 then
        let track = detailY st-top-24
        let thumb = max 12 (track * page st / max 1 (total st))
        scroll st ((y-top-24-thumb/2) * maxTop st / max 1 (track-thumb))
    elif st.Drag = 3 && st.Details.Length > 0 then
        st.TextEnd <- textPoint st st.X y
        dirty st details

let private click st =
    let x = st.X
    let y = st.Y
    notice st ""
    if st.Search then
        st.Search <- false
        dirty st toolbar
    if y < top then toolClick st x y
    elif st.Menu <> 0 then
        st.Menu <- 0
        dirty st toolbar
    elif x < sideW st then
        let offset = (y-top-24) / lineH
        let i = (if st.Tab = 0 then st.SideTop else 0) + offset
        if y >= top+24 && offset < sidePage st && i < sideCount st then sideClick st i
    elif y >= top+24 && y < detailY st then
        if x >= st.Screen.Width-10 && total st > page st then
            st.Drag <- 2
            drag st
        else
            let i = (y-top-24) / lineH
            if i < page st && i + (sel st).Top < total st then
                select st (i + (sel st).Top) false
                st.Drag <- 1
    elif y >= detailY st + 25 && y < bottom st && st.Details.Length > 0 then
        st.Drag <- 3
        st.TextStart <- textPoint st x y
        st.TextEnd <- st.TextStart
        dirty st details

let private wheel st delta =
    if st.X < sideW st && st.Tab = 0 then
        st.SideTop <- max 0 (min (sideCount st - sidePage st) (st.SideTop + delta))
        dirty st sidebar
    elif st.Y >= detailY st && st.Y < bottom st then
        st.DetailTop <- max 0 (min (st.Details.Length - previewRows st) (st.DetailTop + delta))
        dirty st details
    else scroll st ((sel st).Top + delta*3)

let private loadFonts (pack: FrozenBuf) =
    let regular = NotoSans.regular ()
    let bold = NotoSans.bold ()
    if pack = noFrozenBuf || not (bufFrozenTake pack) then [regular], [bold]
    else
        let fonts =
            match Fonts.openCatalog pack with
            | None -> [regular], [bold]
            | Some cat ->
                let view = Fonts.grant cat (Fonts.filterByGenerics [Fonts.SansSerif])
                let registry = WebFont.create ()
                let load strong fallback =
                    match Fonts.desktopFace view strong with
                    | None -> [fallback]
                    | Some info ->
                        match Fonts.readFace view info.Handle with
                        | None -> [fallback]
                        | Some bytes ->
                            let handle = WebFont.register registry bytes
                            match (if handle >= 3 then WebFont.scalableFace registry handle else None) with
                            | Some font -> [font; fallback]
                            | None -> [fallback]
                load false regular, load true bold
        bufFrozenRelease pack
        fonts

let private run (port: GpuPort, w: int, h: int, pack: FrozenBuf, group: int) =
    bufCapStrict ()
    let regular,bold = loadFonts pack
    match RawSurface.openResizableClient port w h with
    | None -> putS "[LOGS-APP] FAIL openClient\n"
    | Some surface ->
        let title = if group < 0 then "Logs - Crash" elif group = 3 then "Logs - Wi-Fi" else "Logs"
        RawSurface.setTitle surface title |> ignore
        let ui =
            { Raster = Raster.create (); Regular = regular; Bold = bold; Repairs = Array.create RawSurface.slotCount all
              Width = w; Height = h; Dirty = all; Pending = 0; Cache = [||] }
        let index =
            { Entries = Array.zeroCreate capacity; Categories = Array.zeroCreate capacity; Matches = Array.zeroCreate capacity
              Groups = Array.zeroCreate groups.Length; Levels = Array.zeroCreate 6; Source = 0; Boot = 0L; Position = 0L
              First = 0L; Retained = 0L; Loaded = 0L; Scan = 0L; Target = 0L; Missing = 0; Front = 0; Count = 0
              Group = max 0 group; Level = -1; Query = "" }
        let st =
            { Screen = ui; Log = index; Records = selection (); Other = selection (); Tab = 0; Section = 0; Lines = [||]
              Clipboard = [||]; ClipRecords = [||]; Offset = 0; Menu = 0; Search = false; Follow = true; Paused = false
              SelectAll = false; CopyAll = false; SideTop = 0; Details = [||]; DetailTop = 0
              TextStart = -1; TextEnd = -1; Drag = 0; X = 0; Y = 0
              Notice = ""; ExportStatus = LogExport.status () }
        resize st surface
        switchSource st (if group < 0 then LogReader.crash else LogReader.current)
        let mutable running = true
        let handle (ev: RawSurface.RawInput) =
            let s = ev.Scalar
            if s = -1 || s = 0x06000000 then running <- false
            elif s = RawSurface.resizeTag then resize st surface
            elif s = 0x05000000 || s = 0x03000110 then st.Drag <- 0
            elif s >>> 24 = 2 then
                st.X <- s &&& 4095
                st.Y <- (s >>> 12) &&& 4095
                if st.Drag <> 0 then drag st
            elif s = 0x03010110 && not (small st) then click st
            elif s >>> 24 = 4 then
                let dy = s &&& 4095
                wheel st (if dy >= 2048 then 4096-dy else -dy)
            elif s >>> 16 = 0x101 || s >>> 16 = 0x102 then key st (s &&& 65535) ev.Mods
        RawSurface.takeInitialFocus surface |> ignore
        let input = RawSurface.inputEvent surface (fun ev -> handle ev; 1)
        let mutable announced = false
        let mutable paintAfter = deadlineNever
        while running do
            if st.Tab = 0 && pending index then batch st
            let busy = st.Tab = 0 && pending index
            if st.Tab = 0 && not busy && st.SelectAll then
                let copyAfter = st.CopyAll
                st.SelectAll <- false
                st.CopyAll <- false
                selectAll st
                if copyAfter then copy st
            let mutable events = input
            let mutable deadline = deadlineNever
            if ui.Dirty <> 0 || ui.Pending <> 0 then
                if not (deadlineIsNever paintAfter) && not (deadlinePassed paintAfter) then deadline <- paintAfter
                else
                    let buffers = bufGeneration ()
                    let messages = msgGeneration ()
                    if present st surface then
                        paintAfter <- deadlineInMs 33L<ms>
                        if not announced then
                            announced <- true
                            putS "[LOGS-APP] ready\n"
                    else
                        events <- Choose(input, Choose(BuffersChanged buffers, MessagesChanged messages))
            let exportEvent = Wrap(LogExport.changed (), fun _ -> 2)
            events <- Choose(events, exportEvent)
            if busy then events <- Choose(events, Always 3)
            elif st.Tab = 0 && not st.Paused && index.Source = LogReader.current then
                events <- Choose(events, Wrap(Proc.logChangeEvent index.Position, fun _ -> 4))
            let action = syncUntil events deadline
            if action = 4 then sample index
            elif action = 2 then
                let status = LogExport.status ()
                if status <> st.ExportStatus then notice st status
                st.ExportStatus <- status
                if LogReader.bootId index.Source <> index.Boot then switchSource st index.Source
                dirty st toolbar
        RawSurface.retire surface
        putS "[LOGS-APP] closed\n"

let start (port: GpuPort) (w: int) (h: int) (fontPack: FrozenBuf) (initialFilter: string) : ProcIdentity =
    // Only the scalar group number crosses into the new process heap.
    let group =
        if initialFilter = "Crash" then -1
        elif contains initialFilter "wifi" || contains initialFilter "wi-fi" then 3
        else groupNumber initialFilter
    let abort child =
        endpointAbort child
        if fontPack <> noFrozenBuf then bufFrozenReclaim fontPack child
    let id =
        spawnWithWiring "logs-app" -1 (heapSize 100663296L<bytes>) 524288L<bytes>
            (fun child ->
                let bound = gpuMovePort port child
                if not (gpuPortAvailable bound) then None
                elif fontPack <> noFrozenBuf && not (bufFrozenShare fontPack child) then None
                else Some (bound, w, h, fontPack, group))
            run abort
    if int64 id = 0L then
        gpuClosePort port
        putS "[LOGS-APP] FAIL spawn\n"
    id
