// dotnet fsi integration.fsx RUN IMAGE MAILBOX
//
// The trusted side: the real PasteService.fs behind the real WinClipboard.fs. First hostile
// requests and lost approvals, directly; then the native consumer, whose polls run `plan`.
// Failures name the check, never the text.
#load "../../../../lib/storage/VfsScope.fs"
#load "../../../../lib/protocols/Powerbox.fs"
#load "../../../../lib/protocols/Paste.fs"
#load "../../../../services/storage/PasteService.fs"
#load "../WinClipboard.fs"

open System
open System.Diagnostics
open System.IO
open System.IO.MemoryMappedFiles
open System.Text
open System.Threading

let check (what: string) (ok: bool) : unit = if not ok then failwith what
let utf8 (text: string) : byte[] = Encoding.UTF8.GetBytes text

// ---------------------------------------------------------------- the desktop
let ask (seat: PasteService.Seat) (client: Paste.Client) : Paste.Ticket * PasteService.Prompt =
    match Paste.request client with
    | None -> failwith "a focused application could not ask for a paste"
    | Some ticket ->
        match PasteService.next seat with
        | Some prompt -> (ticket, prompt)
        | None -> failwith "a request reached no chooser"

/// The user picks a row of the full history; 0 is the latest.
let approve (row: int) (prompt: PasteService.Prompt) : unit =
    let rows = PasteService.rows prompt true
    check "the chooser lacks the planned row" (row < rows.Length)
    check "the chooser's approval was refused" (PasteService.choose prompt rows.[row])

/// One seat with the application under test, which starts focused, and another one.
type Desk () =
    let now = ref 1000L
    let seat = PasteService.create (fun () -> now.Value)
    let app = PasteService.connect seat "app"
    let other = PasteService.connect seat "other"
    let appClient = PasteService.client app
    let otherClient = PasteService.client other
    do PasteService.focus app "document"

    member _.Seat : PasteService.Seat = seat
    member _.Client : Paste.Client = appClient
    member _.Advance (ms: int64) : unit = now.Value <- now.Value + ms
    member _.FocusApp () : unit = PasteService.focus app "document"
    member _.FocusOther () : unit = PasteService.focus other "document"
    member _.Disconnect () : unit = PasteService.disconnect app

    member desk.OtherCopies (text: string) : unit =
        desk.FocusOther ()
        check "the other application could not copy" (Paste.offer otherClient false (utf8 text))
        desk.FocusApp ()

    /// Sensitive, size and preview of every row, latest first.
    member desk.History () : (bool * int * string)[] =
        desk.FocusOther ()
        let (ticket, prompt) = ask seat otherClient
        let rows =
            PasteService.rows prompt true
            |> Array.map (fun row ->
                (PasteService.sensitive row, PasteService.byteCount row, PasteService.preview row))
        Paste.cancel ticket
        desk.FocusApp ()
        rows

    /// What the other application gets when the user approves the latest item for it.
    member desk.OtherPastes () : byte[] =
        desk.FocusOther ()
        let (ticket, prompt) = ask seat otherClient
        approve 0 prompt
        let outcome = Paste.poll ticket
        desk.FocusApp ()
        match outcome with
        | Paste.Delivered bytes -> bytes
        | _ -> failwith "an approved paste was not delivered"

/// One Ctrl+V in the application. `decide` is all the user does, and must end the request.
let ctrlV (desk: Desk) (write: int -> int -> unit) (decide: PasteService.Prompt -> bool) : int64 =
    let decided = ref false
    let wait () =
        check "the request outlived the user's decision" (not decided.Value)
        decided.Value <- true
        match PasteService.next desk.Seat with
        | Some prompt -> decide prompt
        | None -> failwith "Ctrl+V reached no chooser"
    let reply = WinClipboard.paste desk.Client (fun () -> true) write wait
    check "Ctrl+V did not wait for the user" decided.Value
    reply

let pasted (units: int) : int64 = (int64 units <<< 16) ||| 0x302L // WM_PASTE

// ---------------------------------------------------------------- hostile requests
let maxUnits = 32767

let testWire () : unit =
    let desk = Desk ()
    let send (mapped: bool) (memory: byte[]) (op, a, b, c, d, e, reserved) : bool =
        let read at = if at >= 0 && at < memory.Length then int memory.[at] else -1
        WinClipboard.dispatch desk.Client (fun () -> mapped) read op a b c d e reserved = 1L
    let offer (memory: byte[]) : bool = send true memory (10, memory.Length, 0, 0, 0, 0, 0)

    // The memory holds good text throughout, so only the record can be at fault.
    let text = Encoding.Unicode.GetBytes (String ('a', maxUnits + 1))
    for request in
        [ (0, 2, 0, 0, 0, 0, 0); (11, 2, 0, 0, 0, 0, 0); (-1, 2, 0, 0, 0, 0, 0)
          (9, 1, 0, 0, 0, 0, 0); (9, 0, 1, 0, 0, 0, 0); (9, 0, 0, 0, 0, 0, 1)
          (10, 0, 0, 0, 0, 0, 0); (10, 1, 0, 0, 0, 0, 0); (10, 3, 0, 0, 0, 0, 0)
          (10, -2, 0, 0, 0, 0, 0); (10, Int32.MinValue, 0, 0, 0, 0, 0)
          (10, 65535, 0, 0, 0, 0, 0); (10, 65536, 0, 0, 0, 0, 0); (10, Int32.MaxValue, 0, 0, 0, 0, 0)
          (10, 2, 2, 0, 0, 0, 0); (10, 2, -1, 0, 0, 0, 0)
          (10, 2, 0, 1, 0, 0, 0); (10, 2, 0, 0, 1, 0, 0); (10, 2, 0, 0, 0, 1, 0); (10, 2, 0, 0, 0, 0, 1) ] do
        check (sprintf "malformed request %A was accepted" request) (not (send true text request))

    [ [ 0xD800 ]; [ 0x61; 0xD800 ]; [ 0xD800; 0x61 ]; [ 0xDC00 ]; [ 0xDC00; 0xD800 ]; [ 0x61; 0; 0x62 ] ]
    |> List.iteri (fun index units ->
        let memory = units |> List.collect (fun unit -> [ byte unit; byte (unit >>> 8) ]) |> Array.ofList
        check (sprintf "malformed UTF-16 %d was accepted" index) (not (offer memory)))
    check "unreadable memory was accepted" (not (send true (utf8 "a\000") (10, 4, 0, 0, 0, 0, 0)))
    check "text over the UTF-8 limit was accepted"
        (not (offer (Encoding.Unicode.GetBytes (String ('\u20ac', maxUnits)))))
    check "a request passed without the pages"
        (not (send false text (9, 0, 0, 0, 0, 0, 0)) && not (send false text (10, 2, 0, 0, 0, 0, 0)))
    check "a refused request left something in the history" (desk.History().Length = 0)

    check "the pages were refused" (send true text (9, 0, 0, 0, 0, 0, 0))
    check "the longest text was refused" (send true text (10, maxUnits * 2, 0, 0, 0, 0, 0))
    let afterLongest = desk.History ()
    check "the longest text was not kept whole"
        (afterLongest.Length = 1 && (let (_, size, _) = afterLongest.[0] in size = maxUnits))

    desk.FocusOther ()
    check "an unfocused caller could offer" (not (send true text (10, 2, 0, 0, 0, 0, 0)))
    desk.Disconnect ()
    desk.FocusApp ()
    check "a disconnected caller could offer" (not (send true text (10, 2, 0, 0, 0, 0, 0)))
    check "a denied caller changed the history" (desk.History().Length = 1)

// ---------------------------------------------------------------- approvals that do not count
let testPaste () : unit =
    let longest = String ('a', maxUnits)
    let attempt (text: string) (decide: Desk -> PasteService.Prompt -> bool) : int64 * int =
        let desk = Desk ()
        desk.OtherCopies text
        let writes = ref 0
        let write at (_: int) =
            check "a write outside the pages" (at >= 0 && at < maxUnits * 2)
            writes.Value <- writes.Value + 1
        let reply = ctrlV desk write (decide desk)
        (reply, writes.Value)

    check "the longest approved text was not delivered"
        (attempt longest (fun _ prompt -> approve 0 prompt; true) = (pasted maxUnits, maxUnits * 2))

    let refused (what: string) (text: string) (decide: Desk -> PasteService.Prompt -> bool) : unit =
        check (what + ": something was delivered") (attempt text decide = (0L, 0))
    /// The user approves, but this happens before the application is served.
    let spoiled (what: string) (event: Desk -> unit) : unit =
        refused what "text" (fun desk prompt ->
            approve 0 prompt
            event desk
            true)
    refused "overlong text" (longest + "a") (fun _ prompt -> approve 0 prompt; true)
    refused "dismissed" "text" (fun _ prompt -> PasteService.dismiss prompt; true)
    refused "expired request" "text" (fun desk _ -> desk.Advance 60000L; true)
    spoiled "expired approval" (fun desk -> desk.Advance 10000L) // The request itself lasts longer.
    spoiled "focus lost" (fun desk -> desk.FocusOther ())
    spoiled "focus lost and regained" (fun desk -> desk.FocusOther (); desk.FocusApp ())
    spoiled "disconnected" (fun desk -> desk.Disconnect ())
    spoiled "shut down" (fun desk -> PasteService.shutdown desk.Seat)

    // The wait fails, as when the window closes. The chooser may still be on screen.
    refused "failed wait" "text" (fun _ _ -> false)
    let desk = Desk ()
    desk.OtherCopies "text"
    let shown = ref None
    let noWrite (_: int) (_: int) : unit = failwith "a write without an approval"
    let reply =
        ctrlV desk noWrite (fun prompt ->
            shown.Value <- Some (prompt, (PasteService.rows prompt true).[0])
            false)
    check "a failed wait returned a paste" (reply = 0L)
    match shown.Value with
    | Some (prompt, row) -> check "a late approval was accepted" (not (PasteService.choose prompt row))
    | None -> failwith "the chooser was not shown"

    let noWait () : bool = failwith "a paste that cannot succeed waited for the user"
    check "a paste passed without the pages"
        (WinClipboard.paste desk.Client (fun () -> false) noWrite noWait = 0L)
    check "a paste without the pages reached the chooser" (Option.isNone (PasteService.next desk.Seat))
    desk.FocusOther ()
    check "an unfocused caller could paste"
        (WinClipboard.paste desk.Client (fun () -> true) noWrite noWait = 0L)

// ---------------------------------------------------------------- the user, for consumer.c
// consumer.c has the same texts.
let own = "Own\t\u20ac\U0001F600\r\nend"
let foreign = "A\u0001\t\r\n\u00e9\u20ac\U0001F600\u007fZ"
let secret = "one-time secret"
let plain = "Plain ASCII\r\n"
let decoy = "another copy, later than the approved one"

let desk = Desk ()
let mutable mapped = false

let expectHistory (count: int) : unit =
    let actual = desk.History().Length
    check (sprintf "the history has %d items instead of %d" actual count) (actual = count)

/// The application's copy is the latest of `count` items, visible and exact.
let expectCopy (count: int) (text: string) : unit =
    expectHistory count
    let (sensitive, size, preview) = desk.History().[0]
    check "an ordinary copy is concealed" (not sensitive && size = (utf8 text).Length && preview <> "")
    check "a copy is not exact" (desk.OtherPastes () = utf8 text)

/// The latest item, on top of `count` ordinary ones, is concealed and gone after one paste.
let expectSecret (count: int) (text: string) : unit =
    expectHistory (count + 1)
    check "an excluded copy is not concealed" (desk.History().[0] = (true, 0, ""))
    check "an excluded copy is not exact" (desk.OtherPastes () = utf8 text)
    expectHistory count

/// One step per WinPoll. It gets the write access to the transfer page and returns the reply.
let plan : ((int -> int -> unit) -> int64)[] =
    let quiet (act: unit -> unit) (_: int -> int -> unit) : int64 =
        act ()
        0L
    let approveForeign (write: int -> int -> unit) : int64 =
        ctrlV desk write (fun prompt -> approve 1 prompt; true)
    [| // testUngranted
       quiet (fun () -> expectHistory 0; mapped <- true; desk.FocusOther ())
       quiet (fun () -> expectHistory 0) // This also gives the focus back.
       // testCopy
       quiet (fun () -> expectCopy 1 own)
       quiet (fun () -> expectCopy 2 plain)
       quiet (fun () -> expectHistory 2)
       // testHints
       quiet (fun () -> expectSecret 2 secret)
       quiet (fun () -> expectSecret 2 secret)
       quiet (fun () -> expectSecret 2 secret)
       quiet (fun () -> expectSecret 2 secret)
       quiet (fun () -> expectCopy 3 secret)
       // testPaste
       fun write ->
           expectCopy 4 own
           desk.OtherCopies foreign
           desk.OtherCopies decoy
           approveForeign write
       fun write -> ctrlV desk write (fun prompt -> PasteService.dismiss prompt; true)
       approveForeign
       quiet (fun () -> expectCopy 6 decoy) |] // The application offered nothing of its own since.

let mutable polls = 0

// ---------------------------------------------------------------- the mailbox
// endpoint.c has the same layout. The state is 1 while a request is pending.
// Each barrier orders the state against the rest, as acquire and release do there.
let mailboxBytes = 8192L
let wordsAt = 4L
let resultAt = 40L
let pageAt = 4096L
let pageBytes = 4096

let serve (view: MemoryMappedViewAccessor) : unit =
    let words = Array.init 8 (fun i -> view.ReadInt32 (wordsAt + 4L * int64 i))
    let read (at: int) : int =
        if at >= 0 && at < pageBytes then int (view.ReadByte (pageAt + int64 at)) else -1
    let write (at: int) (value: int) : unit =
        check "a write outside the test's page" (at >= 0 && at < pageBytes)
        view.Write (pageAt + int64 at, byte value)
    check "a request named another window" (words.[1] = 1)
    let result =
        if words.[0] = 4 then
            check "consumer.c polls more often than planned" (polls < plan.Length)
            polls <- polls + 1
            plan.[polls - 1] write
        else
            check "an offer without the pages, which would fault" (mapped || words.[0] <> 10)
            WinClipboard.dispatch desk.Client (fun () -> mapped) read
                words.[0] words.[2] words.[3] words.[4] words.[5] words.[6] words.[7]
    view.Write (resultAt, result)
    Thread.MemoryBarrier ()
    view.Write (0L, 0)

// ---------------------------------------------------------------- the consumer
let limit = TimeSpan.FromSeconds 10.0 // Less than check.sh allows for everything

let supervise (runner: string) (image: string) (mailbox: string) : int =
    use file = MemoryMappedFile.CreateFromFile (mailbox, FileMode.CreateNew, null, mailboxBytes)
    use view = file.CreateViewAccessor (0L, mailboxBytes)
    let info = ProcessStartInfo (runner, UseShellExecute = false)
    for argument in [ mailbox; image; "consumer.c" ] do info.ArgumentList.Add argument
    let clock = Stopwatch.StartNew ()
    use child = Process.Start info
    try
        let mutable spin = SpinWait ()
        let mutable running = true
        while running do
            if clock.Elapsed > limit then failwithf "consumer.c: no result after %g seconds" limit.TotalSeconds
            if view.ReadInt32 0L = 1 then
                Thread.MemoryBarrier ()
                try serve view
                with error -> failwithf "consumer.c, poll %d of %d: %s" polls plan.Length error.Message
                spin.Reset ()
            elif child.HasExited then running <- false
            else spin.SpinOnce ()
        child.ExitCode
    finally
        if not child.HasExited then
            child.Kill ()
            child.WaitForExit 5000 |> ignore

let status =
    try
        match fsi.CommandLineArgs with
        | [| _; runner; image; mailbox |] ->
            testWire ()
            testPaste ()
            match supervise runner image mailbox with
            | 0 ->
                check "consumer.c polled less often than planned" (polls = plan.Length)
                printfn "WinClipboard.fs: passed"
                0
            | 1 | 2 as code -> code     // run already explained these
            | 159 ->
                eprintfn "consumer.c: killed by SIGSYS: PE code made a system call"
                1
            | code ->
                eprintfn "consumer.c: exited with status %d (139 is a memory fault)" code
                1
        | _ ->
            eprintfn "usage: integration.fsx RUN IMAGE MAILBOX"
            2
    with error ->
        eprintfn "integration.fsx: %s" error.Message
        1
exit status
