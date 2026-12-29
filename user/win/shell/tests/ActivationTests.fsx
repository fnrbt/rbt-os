// dotnet fsi user/win/shell/tests/ActivationTests.fsx
//
// Tests the provider in ShellActivation.fs, with plain callbacks in place of Home's.
#load "../ShellActivation.fs"

open System
open System.IO
open System.Text.RegularExpressions
open ShellActivation

let mutable checks = 0
let equal label (actual: 'T) (expected: 'T) =
    checks <- checks + 1
    if actual <> expected then failwithf "%s: got %A, expected %A" label actual expected

let ask (p: Provider) (text: string) =
    let bytes = Text.Encoding.Latin1.GetBytes text
    activate p bytes bytes.Length

let app, document, web = "rbt-app:browser", "C:\\Documents\\notes.txt", "https://example.com/a"
let yes () = true

// --- the shared vectors
let expand (text: string) =
    let repeated = Regex.Replace(text, @"<([^<>*]+)\*(\d+)>", fun m -> String.replicate (int m.Groups.[2].Value) m.Groups.[1].Value)
    Regex.Replace(repeated, @"<U\+([0-9A-F]{4})>", fun m -> string (char (Convert.ToInt32(m.Groups.[1].Value, 16))))

let mutable vectors = 0
File.ReadAllLines(Path.Combine(__SOURCE_DIRECTORY__, "targets.txt")) |> Array.iteri (fun i line ->
    if line <> "" && line.[0] <> '#' then
        let space = line.IndexOf ' '
        let target = expand (line.Substring(space + 1))
        let expected =
            match line.Substring(0, space) with
            | "app" -> Some App
            | "document" -> Some Document
            | "web" -> Some Web
            | "no" -> None
            | other -> failwithf "targets.txt:%d: kind %s" (i + 1) other
        vectors <- vectors + 1
        let label = sprintf "targets.txt:%d" (i + 1)
        equal label (kindOf target) expected
        // Only an activation of the target's own kind binds, and only then is it served.
        for kind, activation in [ App, LaunchApp yes; Document, OpenDocument yes; Web, OpenWeb yes ] do
            let p = create ()
            equal label (Option.isSome (bind p target activation)) (expected = Some kind)
            equal label (ask p target) (expected = Some kind))
equal "vectors" (vectors > 150) true
equal "a NUL" (kindOf "rbt-app:a\000b") None
equal "an empty target" (kindOf "") None

// --- dispatch
let calls = ResizeArray<string>()
let mutable result = true
let record name () = calls.Add name; result
let p = create ()
equal "nothing granted" (ask p app) false
let appGrant = (bind p app (LaunchApp (record "app"))).Value
bind p document (OpenDocument (record "document")) |> Option.isSome |> fun ok -> equal "bind document" ok true
bind p web (OpenWeb (record "web")) |> Option.isSome |> fun ok -> equal "bind web" ok true
equal "binding runs nothing" calls.Count 0
for target in [ app; document; web ] do equal target (ask p target) true
equal "each its own callback" (List.ofSeq calls) [ "app"; "document"; "web" ]
result <- false
equal "a failed dispatch" (ask p app) false
result <- true
equal "which did run" calls.Count 4

// Anything but the exact bytes of a grant is refused without a call.
calls.Clear()
for text in [ ""; "rbt-app:"; "rbt-app:browse"; "rbt-app:browser2"; "rbt-app:Browser"; app + "\000"; app + " "
              "rbt-app:other"; "C:\\Documents\\Notes.txt"; "C:\\Documents\\x\\..\\notes.txt"; "https://example.com/"
              "https://example.com/a/"; "https://example.com/a?b"; "https://example.com/A"; "notes.txt" ] do
    equal (sprintf "unknown %A" text) (ask p text) false
let bytes = Text.Encoding.Latin1.GetBytes(app + "garbage")
for length in [ -1; 0; app.Length - 1; app.Length + 1; bytes.Length + 1; Int32.MaxValue; Int32.MinValue ] do
    equal (sprintf "length %d" length) (activate p bytes length) false
equal "no callback ran" calls.Count 0
equal "scratch beyond the length is ignored" (activate p bytes app.Length) true

// --- binding
equal "already granted" (Option.isNone (bind p app (LaunchApp yes))) true
equal "another process" (ask (create ()) app) false
let full = create ()
for i in 1 .. maxGrants do equal "room" (Option.isSome (bind full (sprintf "rbt-app:a%d" i) (LaunchApp yes))) true
equal "full" (Option.isNone (bind full app (LaunchApp yes))) true

// --- revocation
calls.Clear()
revoke appGrant
equal "revoked" (ask p app) false
revoke appGrant
equal "the others stay" (ask p web) true
let renewed = (bind p app (LaunchApp (record "renewed"))).Value
revoke appGrant
equal "an old grant does not revoke a new one" (ask p app) true
equal "the new callback" (List.ofSeq calls) [ "web"; "renewed" ]
revoke renewed
for _ in 1 .. 3 * maxGrants do revoke (bind p app (LaunchApp yes)).Value
equal "revoked grants free their room" (Option.isSome (bind p app (LaunchApp yes))) true
shut p
for target in [ app; document; web ] do equal "shut" (ask p target) false
equal "shut for good" (Option.isNone (bind p app (LaunchApp yes))) true

// --- callbacks that change the provider
let q = create ()
let mutable once : Grant option = None
let mutable runs = 0
once <- bind q web (OpenWeb (fun () ->
    runs <- runs + 1
    revoke once.Value
    Option.isSome (bind q document (OpenDocument yes))))
equal "revoked while running" (ask q web) true
equal "then refused" (ask q web, runs) (false, 1)
equal "bound while running" (ask q document) true

printfn "ShellActivation: passed (%d checks, %d vectors)" checks vectors
