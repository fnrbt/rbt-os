/// Minimal test runner (no xunit): groups of named checks, a PASS/FAIL line each, exit code = failures.
module Check
open System
open HostLayer

let mutable failures = 0
let mutable passes = 0
let check (name: string) (ok: bool) (detail: string) =
    if ok then passes <- passes + 1
    else
        printfn "  FAIL: %s: %s" name detail
        failures <- failures + 1
let eq name (expected: 'a) (actual: 'a) = check name (expected = actual) (sprintf "expected %A, got %A" expected actual)
/// `f` must raise HostFault (an access the simulated machine refuses).
let faults name (f: unit -> 'a) =
    try
        f () |> ignore
        check name false "no HostFault"
    with
    | HostFault _ -> check name true ""
    | ex -> check name false (sprintf "%s instead of HostFault" (ex.GetType().Name))
/// Each group runs on a fresh machine.
let group (title: string) (body: unit -> unit) =
    HostBoot.boot ()
    let before = failures
    printfn "  %s" title
    try body ()
    with ex ->
        printfn "  FAIL: %s crashed: %s" title (ex.ToString())
        failures <- failures + 1
    if failures = before then printfn "    ok"
