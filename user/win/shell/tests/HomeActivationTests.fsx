// dotnet fsi --define:HOST_TEST user/win/shell/tests/HomeActivationTests.fsx
// Sends guest requests through the real NtResources.dispatch to real ShellActivation grants.
// Also tests selectNotes. createWithNotes needs the OS, so it is not covered here.
#load "../../resources/NtResources.fs"
#load "../ShellActivation.fs"
#load "../HomeActivation.fs"

open NtResources.HostPages
open ShellActivation

let mutable checks = 0
let equal label (actual: 'T) (expected: 'T) =
    checks <- checks + 1
    if actual <> expected then failwithf "%s: got %A, expected %A" label actual expected

let owner = 7
let notes = "rbt-app:notes"
let document = "C:\\Documents\\Report 1.txt"
let url = "https://example.com/a/b"
let ascii (s: string) = System.Text.Encoding.ASCII.GetBytes s

/// An activation that counts its runs.
type Receipt() =
    member val Runs = 0 with get, set
    member val Result = true with get, set
    member val During : unit -> unit = ignore with get, set
    member this.Run () =
        this.Runs <- this.Runs + 1
        this.During ()
        this.Result

let launch policy =
    let grant =
        NtResources.create
            { Pad = None; Shell = Some (HomeActivation.create policy); Print = None; Trust = None; Web = None }
    equal "bind owner" (NtResources.bind grant owner) true
    grant

/// Dispatch as a process. The reply is always empty, so publish must never run.
let callAs caller grant op (memory: byte[]) =
    let capture page =
        for i = 0 to memory.Length - 1 do kWr8 page (i * 1<bytes>) (int memory.[i])
        true
    NtResources.dispatch grant caller NtResources.serviceShell op (int64 memory.Length) capture
        (fun _ _ -> failwith "published a reply")
let send grant (target: string) = callAs owner grant 1L (ascii target)
let grantTo policy target activation = (bind policy target activation).Value

let tests = ResizeArray<string * (unit -> unit)>()
let test name body = tests.Add((name, body))

test "each kind reaches its own callback" (fun () ->
    let policy = create ()
    let app, doc, web = Receipt(), Receipt(), Receipt()
    grantTo policy notes (LaunchApp app.Run) |> ignore
    grantTo policy document (OpenDocument doc.Run) |> ignore
    grantTo policy url (OpenWeb web.Run) |> ignore
    let grant = launch policy
    let runs () = app.Runs, doc.Runs, web.Runs
    equal "app" (send grant notes) 0L
    equal "app receipt" (runs ()) (1, 0, 0)
    equal "document" (send grant document) 0L
    equal "document receipt" (runs ()) (1, 1, 0)
    equal "web" (send grant url) 0L
    equal "web receipt" (runs ()) (1, 1, 1)
    equal "again" (send grant notes) 0L
    equal "second receipt" (runs ()) (2, 1, 1)
    NtResources.revoke grant)

test "nothing is granted by default" (fun () ->
    let grant = launch (create ())
    for target in [ notes; document; url ] do equal target (send grant target) -1L
    NtResources.revoke grant)

test "only the exact bytes, operation and length" (fun () ->
    let policy = create ()
    let receipt = Receipt()
    grantTo policy notes (LaunchApp receipt.Run) |> ignore
    let grant = launch policy
    let deny label op memory = equal label (callAs owner grant op memory) -1L
    for op in [ 0L; 2L; -1L; System.Int64.MaxValue ] do deny (sprintf "op %d" op) op (ascii notes)
    deny "empty" 1L [||]
    deny "prefix" 1L (ascii "rbt-app:note")
    deny "case" 1L (ascii "rbt-app:Notes")
    deny "terminator" 1L (ascii (notes + "\000"))
    deny "embedded NUL" 1L (ascii "rbt-app:\000otes")
    deny "high bit" 1L (Array.append (ascii "rbt-app:") (Array.map (fun b -> b ||| 0x80uy) (ascii "notes")))
    for size in [ 1024; 1025; 4096 ] do
        deny (sprintf "%d bytes" size) 1L (Array.append (ascii notes) (Array.zeroCreate (size - notes.Length)))
    equal "no receipt" receipt.Runs 0
    // The buffer still holds the end of longer requests.
    equal "exact" (send grant notes) 0L
    equal "receipt" receipt.Runs 1
    NtResources.revoke grant)

test "a target of 1024 bytes" (fun () ->
    let policy = create ()
    let receipt = Receipt()
    let longest = "https://example.com/" + String.replicate 1004 "a"
    grantTo policy longest (OpenWeb receipt.Run) |> ignore
    let grant = launch policy
    equal "size" longest.Length 1024
    equal "longest" (send grant longest) 0L
    equal "last byte differs" (send grant (longest.Substring(0, 1023) + "b")) -1L
    equal "one more byte" (send grant (longest + "a")) -1L
    equal "receipts" receipt.Runs 1
    NtResources.revoke grant)

test "the request is a snapshot" (fun () ->
    let policy = create ()
    let app, other = Receipt(), Receipt()
    grantTo policy notes (LaunchApp app.Run) |> ignore
    grantTo policy "rbt-app:other" (LaunchApp other.Run) |> ignore
    let grant = launch policy
    let memory = ascii notes
    // The guest rewrites its memory after the capture, here as the callback runs.
    app.During <- fun () -> (ascii "rbt-app:other").CopyTo(memory, 0)
    equal "first" (callAs owner grant 1L memory) 0L
    equal "chosen by the captured bytes" (app.Runs, other.Runs) (1, 0)
    equal "rewritten" (callAs owner grant 1L memory) 0L
    equal "new capture" (app.Runs, other.Runs) (1, 1)
    NtResources.revoke grant)

test "a revoked target" (fun () ->
    let policy = create ()
    let app, doc = Receipt(), Receipt()
    let appGrant = grantTo policy notes (LaunchApp app.Run)
    grantTo policy document (OpenDocument doc.Run) |> ignore
    let grant = launch policy
    equal "before" (send grant notes) 0L
    revoke appGrant
    equal "after" (send grant notes) -1L
    equal "other target" (send grant document) 0L
    equal "receipts" (app.Runs, doc.Runs) (1, 1)
    NtResources.revoke grant)

test "a callback that returns false" (fun () ->
    let policy = create ()
    let receipt, denied = Receipt(), Receipt()
    grantTo policy notes (LaunchApp receipt.Run) |> ignore
    let grant = launch policy
    receipt.Result <- false
    equal "failed" (send grant notes) -1L
    equal "failed receipt" receipt.Runs 1
    // A failure leaves the grant bound, and a refused bind neither replaces it nor adds another.
    let refuse label target activation = equal label (Option.isNone (bind policy target activation)) true
    refuse "already granted" notes (LaunchApp denied.Run)
    refuse "wrong kind" document (LaunchApp denied.Run)
    refuse "not canonical" "https://example.com/a/../b" (OpenWeb denied.Run)
    equal "failed again" (send grant notes) -1L
    for target in [ document; "https://example.com/a/../b" ] do equal target (send grant target) -1L
    equal "receipts while failing" (receipt.Runs, denied.Runs) (2, 0)
    receipt.Result <- true
    equal "recovered" (send grant notes) 0L
    equal "receipts" (receipt.Runs, denied.Runs) (3, 0)
    NtResources.revoke grant)

test "principals do not share grants" (fun () ->
    let mine, theirs = create (), create ()
    let receipt = Receipt()
    grantTo mine notes (LaunchApp receipt.Run) |> ignore
    let grant = launch mine
    let otherGrant =
        NtResources.create
            { Pad = None; Shell = Some (HomeActivation.create theirs); Print = None; Trust = None; Web = None }
    equal "bind other" (NtResources.bind otherGrant 8) true
    equal "other process, my grant" (callAs 8 grant 1L (ascii notes)) -1L
    equal "other process, its grant" (callAs 8 otherGrant 1L (ascii notes)) -1L
    equal "no receipt" receipt.Runs 0
    NtResources.revoke otherGrant
    equal "mine still works" (send grant notes) 0L
    equal "receipt" receipt.Runs 1
    NtResources.revoke grant)

test "close" (fun () ->
    let policy = create ()
    let receipt = Receipt()
    grantTo policy notes (LaunchApp receipt.Run) |> ignore
    let grant = launch policy
    NtResources.revoke grant
    equal "dispatch" (send grant notes) -1L
    equal "policy is shut" (Option.isNone (bind policy document (OpenDocument receipt.Run))) true
    // A provider that is called after Close, past NtResources.
    let direct = HomeActivation.create (create ())
    direct.Close ()
    let page = umTryNewPage ()
    for i = 0 to notes.Length - 1 do kWr8 page (i * 1<bytes>) (int notes.[i])
    equal "provider" (direct.Call 1L page (int64 notes.Length)) -1L
    pageFreeK page
    equal "no receipt" receipt.Runs 0)

test "close during a callback" (fun () ->
    let policy = create ()
    let receipt = Receipt()
    grantTo policy notes (LaunchApp receipt.Run) |> ignore
    let grant = launch policy
    receipt.During <- fun () ->
        equal "nested" (send grant notes) -1L
        NtResources.revoke grant
    equal "running call" (send grant notes) -1L
    equal "receipt" receipt.Runs 1
    equal "afterwards" (send grant notes) -1L
    equal "still one receipt" receipt.Runs 1
    equal "policy is shut" (Option.isNone (bind policy document (OpenDocument receipt.Run))) true)

let selector imageUnit (id: string) =
    Array.append [| byte (imageUnit &&& 0xff); byte (imageUnit >>> 8) |] (ascii id)
let installed = [| "nt:notepad"; "nt:paint"; "nt:notepad2" |]
let select bytes = HomeActivation.selectNotes bytes installed
let refused label bytes = equal label (select bytes) None

test "a selector names one installed medium" (fun () ->
    for index in 0 .. installed.Length - 1 do
        equal installed.[index] (select (selector 0x1234 installed.[index])) (Some (struct (index, 0x1234)))
    // The unit is little-endian.
    equal "byte order" (select (Array.append [| 0x34uy; 0x12uy |] (ascii "nt:paint"))) (Some (struct (1, 0x1234)))
    let longest = "nt:" + String.replicate 63 "a"
    equal "longest" (HomeActivation.selectNotes (selector 0x1020 longest) [| longest |]) (Some (struct (0, 0x1020)))
    equal "longest size" (selector 0x1020 longest).Length HomeActivation.maxSelector
    let longer = longest + "a"
    equal "too long" (HomeActivation.selectNotes (selector 0x1020 longer) [| longer |]) None)

test "selector image units" (fun () ->
    for imageUnit in [ 0x1020; 0x3fbf ] do
        equal (sprintf "%x" imageUnit) (select (selector imageUnit "nt:paint")) (Some (struct (1, imageUnit)))
    for imageUnit in [ 0; 0x190; 0x101f; 0x3fc0; 0x2010 <<< 2; 0xffff ] do
        refused (sprintf "%x" imageUnit) (selector imageUnit "nt:paint"))

test "malformed selectors" (fun () ->
    let whole = selector 0x1020 "nt:paint"
    for size in 0 .. whole.Length - 1 do refused (sprintf "%d bytes" size) whole.[.. size - 1]
    for id in [ "nt:paint\000"; "nt:paint\n"; "nt:paint "; " nt:paint"; "nt:paint\000nt:notepad" ] do
        refused (sprintf "%A" id) (selector 0x1020 id)
    // Even a medium installed under the same invalid ID cannot be selected.
    for id in [ "nt:"; "paint"; "NT:paint"; "nt:pa int"; "nt:pa\000nt"; "nt:pa\127nt" ] do
        equal (sprintf "installed %A" id) (HomeActivation.selectNotes (selector 0x1020 id) [| id |]) None
    refused "high bit" (Array.append whole.[.. 8] [| whole.[9] ||| 0x80uy |])
    let high = Array.append (selector 0x1020 "nt:") [| 0xe9uy |]
    equal "not ASCII" (HomeActivation.selectNotes high [| "nt:\u00e9" |]) None)

test "selectors that match no medium, or two" (fun () ->
    for id in [ "nt:other"; "nt:Paint"; "nt:pain"; "nt:paints"; "nt:notepad3"; "nt:paint/fresh" ] do
        refused id (selector 0x1020 id)
    let paint = selector 0x1020 "nt:paint"
    equal "no media" (HomeActivation.selectNotes paint [||]) None
    for ids in [ [| "nt:paint"; "nt:paint" |]; [| "nt:paint"; "nt:x"; "nt:paint" |]
                 [| "nt:paint"; "nt:paint"; "nt:paint" |] ] do
        equal (sprintf "%A" ids) (HomeActivation.selectNotes paint ids) None
    equal "another ID twice" (HomeActivation.selectNotes paint [| "nt:x"; "nt:x"; "nt:paint" |]) (Some (struct (2, 0x1020))))

for name, body in tests do
    try body () with e -> failwithf "%s: %s" name e.Message
equal "pages freed" frames.Count 0
printfn "PASS: HomeActivation.fs (%d tests, %d checks)" tests.Count checks
