module DinahLogs

open Base
open Ipc

// Both Dinah frontends keep only the newest bounded snapshot. Scanning from
// newest to oldest makes sparse filters useful even after long boots.
[<Literal>]
let maxRows = 200

type Query =
    | Tail of int
    | Errors
    | Previous
    | Filter of string
    | Crash
    | Follow

type Cursor =
    { Source: int
      Filter: string
      MinLevel: int
      Limit: int
      Live: bool
      Rows: ResizeArray<struct (int * string)>
      mutable Next: int64
      mutable Floor: int64
      mutable Lost: int64 }

// No writes, pointers, or raw log data cross the desktop grant boundary.
type Access =
    { Start: Query -> Cursor
      Ready: Cursor -> Event
      Step: Cursor -> bool }

let private start query =
    let source =
        match query with
        | Previous -> LogReader.previous
        | Crash -> LogReader.crash
        | _ -> LogReader.current
    let floor = LogReader.oldest source
    let stop = LogReader.head source
    let live = match query with Follow -> true | _ -> false
    let cursor =
        { Source = source
          Filter = match query with Filter s -> s | _ -> ""
          MinLevel = match query with Errors -> 4 | _ -> 0
          Limit = match query with Tail n -> min maxRows n | _ -> maxRows
          Live = live
          Rows = ResizeArray<struct (int * string)>()
          Next = if live then max floor (stop - 10L) else stop
          Floor = floor
          Lost = 0L }
    if live then cursor.Rows.Add(struct (2, "Following current boot (Ctrl+C to stop)"))
    elif LogReader.bootId source = 0L then
        let label = if source = LogReader.crash then "crash report" elif source = LogReader.previous then "previous boot" else "current boot"
        cursor.Rows.Add(struct (3, "(" + label + " unavailable)"))
    cursor

let private ready (c: Cursor) =
    // Capture the notification token BEFORE checking the record cursor.
    let token = logRingPos
    if not c.Live || c.Rows.Count > 0 || c.Next < LogReader.head c.Source then Always 1
    else Proc.logChangeEvent token

let private reportLost (c: Cursor) =
    if c.Lost > 0L then
        c.Rows.Add(struct (3, "(" + string c.Lost + " log records overwritten)"))
        c.Lost <- 0L

let private step (c: Cursor) =
    let floor = LogReader.oldest c.Source
    if c.Live then
        if c.Next < floor then
            c.Lost <- floor - c.Next
            c.Next <- floor
        let stop = min (LogReader.head c.Source) (c.Next + 32L)
        while c.Next < stop do
            match LogReader.read c.Source c.Next with
            | None -> c.Lost <- c.Lost + 1L
            | Some entry ->
                reportLost c
                c.Rows.Add(struct (entry.Level, LogReader.format entry))
            c.Next <- c.Next + 1L
        reportLost c
        c.Rows.Count > 0
    else
        c.Floor <- max floor c.Floor
        let stop = max c.Floor (c.Next - 64L)
        while c.Next > stop && c.Rows.Count < c.Limit do
            c.Next <- c.Next - 1L
            match LogReader.read c.Source c.Next with
            | None -> c.Lost <- c.Lost + 1L
            | Some entry ->
                if entry.Level >= c.MinLevel && (c.Filter.Length = 0 || LogReader.matches c.Filter entry) then
                    c.Rows.Add(struct (entry.Level, LogReader.format entry))
        if c.Next > c.Floor && c.Rows.Count < c.Limit then false
        else
            if c.Rows.Count = 0 then c.Rows.Add(struct (2, "(no matching records)"))
            c.Lost <- c.Lost + min c.Next c.Floor
            reportLost c
            true

let readOnly = { Start = start; Ready = ready; Step = step }

let emit (c: Cursor) (write: int -> string -> unit) =
    for i = 0 to c.Rows.Count - 1 do
        let index = if c.Live then i else c.Rows.Count - 1 - i
        let struct (level, text) = c.Rows.[index]
        write level text
    c.Rows.Clear()

let takeText (c: Cursor) =
    let mutable size = 0
    for i = 0 to c.Rows.Count - 1 do
        let struct (_, text) = c.Rows.[i]
        size <- size + text.Length + 1
    let chars = Array.zeroCreate<char> size
    let mutable offset = 0
    emit c (fun _ text ->
        for i = 0 to text.Length - 1 do chars.[offset + i] <- text.[i]
        offset <- offset + text.Length
        chars.[offset] <- '\n'
        offset <- offset + 1)
    System.String(chars)
