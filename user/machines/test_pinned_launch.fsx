// Run: dotnet fsi --define:HOST_TEST --exec user/machines/test_pinned_launch.fsx
//
// Drives a pin from a lane's snapshot to a launcher activation, through the real
// MachineServer, MachinePins and AppRunner. Two grants show the same names and use
// the same machine and entry ids, so only the grant token tells them apart.
// onChanged is left unset: every refresh here is explicit.
#load "../../services/storage/block_lease.fs" "../../services/storage/block_pool.fs" "../packages/app_runner.fs" "MachineProtocol.fs" "MachinePins.fs" "MachineServer.fs"

open System.Collections.Generic

let mutable checks = 0

let equal name expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

// ---- Two providers which look the same --------------------------------------

let starts = ResizeArray<string>()

let provider (name: string) (generation: int64 ref) : MachineProtocol.Provider =
    let instances () : MachineProtocol.Instance[] =
        let started = generation.Value
        let entry : MachineProtocol.Entry =
            { Id = "notes"
              Label = "Notes"
              Detail = ""
              Pinnable = true
              Open = (fun () -> starts.Add(sprintf "%s/%d" name started); Ok "Opened.") }
        let instance : MachineProtocol.Instance =
            { Id = "vm"
              Generation = started
              Label = "Work"
              Mode = "Persistent"
              State = "Stopped"
              Mark = "W"
              Detail = ""
              Actions = [||]
              Entries = [| entry |] }
        [| instance |]
    { Label = "Machines"; Actions = (fun () -> [||]); Instances = instances }

let leftToken, rightToken = 11L, 22L
let leftGeneration, rightGeneration = ref 1L, ref 1L

let items = Dictionary<string, string>() // published catalog id -> label

let publish (id: string) (label: string) : bool =
    if not (items.TryAdd(id, label)) then failwithf "id %s was published twice" id
    true

let withdraw (id: string) : unit =
    if not (items.Remove id) then failwithf "id %s was not published" id

let state = MachinePins.createWith publish withdraw (fun (_: string) -> ()) None (fun _ -> false)

let server =
    MachineServer.create
        [| struct (leftToken, provider "left" leftGeneration)
           struct (rightToken, provider "right" rightGeneration) |]
        (Some (MachinePins.service state))

let leftLane = MachineServer.createLane server (fun token -> token = leftToken)
let rightLane = MachineServer.createLane server (fun token -> token = rightToken)

// ---- Helpers ----------------------------------------------------------------

let refresh () = MachinePins.refresh state (MachineServer.pins server)

/// The lane's only app. A second source, machine or app fails the test.
let appOf name lane : MachineProtocol.App =
    match MachineServer.dispatch lane MachineProtocol.Snapshot with
    | MachineProtocol.Catalog (Ok [| source |]) ->
        match source.Machines with
        | [| machine |] when machine.Entries.Length = 1 -> machine.Entries.[0]
        | other -> failwithf "%s: expected one machine with one app, got %A" name other
    | other -> failwithf "%s: expected one source, got %A" name other

let accepted name lane request =
    checks <- checks + 1
    match MachineServer.dispatch lane request with
    | MachineProtocol.Status (Ok _) -> ()
    | other -> failwithf "%s: expected success, got %A" name other

let refused name lane request =
    checks <- checks + 1
    match MachineServer.dispatch lane request with
    | MachineProtocol.Status (Error _) -> ()
    | other -> failwithf "%s: expected a refusal, got %A" name other

/// Pin the lane's app and return the one catalog id that this published.
let pinned name lane : string =
    let before = HashSet<string>(items.Keys)
    accepted name lane (MachineProtocol.PinApp (appOf name lane).Handle)
    match [ for id in items.Keys do if not (before.Contains id) then id ] with
    | [ id ] -> id
    | other -> failwithf "%s: expected one new item, got %A" name other

/// Activate a catalog id, and compare both the result and every start it caused.
let activates name id expected =
    starts.Clear()
    let result = MachinePins.activate state id
    equal name (not (List.isEmpty expected), expected) (result, List.ofSeq starts)

// ---- Lanes and handles ------------------------------------------------------

refresh ()
equal "nothing is pinned at first" 0 items.Count

let leftApp, rightApp = appOf "left snapshot" leftLane, appOf "right snapshot" rightLane
equal "same visible name" leftApp.Label rightApp.Label
equal "both pinnable, neither pinned" (true, false, true, false)
    (leftApp.Pinnable, leftApp.Pinned, rightApp.Pinnable, rightApp.Pinned)
refused "pin through another lane's handle" leftLane (MachineProtocol.PinApp rightApp.Handle)
refused "open through another lane's handle" leftLane (MachineProtocol.OpenApp rightApp.Handle)
equal "a foreign handle publishes nothing" 0 items.Count

let firstLeftId = pinned "pin left" leftLane
equal "only the left app is pinned" (true, false)
    ((appOf "left pinned" leftLane).Pinned, (appOf "right not pinned" rightLane).Pinned)
let rightId = pinned "pin right" rightLane
equal "labels are the same" items.[firstLeftId] items.[rightId]
equal "pinning starts nothing" 0 starts.Count

// ---- Exact launch and unpin -------------------------------------------------

activates "left launch" firstLeftId [ "left/1" ]
activates "right launch" rightId [ "right/1" ]

let rightPinned = appOf "right before unpin" rightLane
refused "unpin through another lane's handle" leftLane (MachineProtocol.UnpinApp rightPinned.Handle)
equal "a foreign handle unpins nothing" 2 items.Count

accepted "unpin left" leftLane (MachineProtocol.UnpinApp (appOf "left before unpin" leftLane).Handle)
equal "only the right item is left" [ rightId ] (List.ofSeq items.Keys)
activates "unpinned id" firstLeftId []
activates "right after left is unpinned" rightId [ "right/1" ]

let leftId = pinned "pin left again" leftLane
equal "a new pin has a new id" false (leftId = firstLeftId)
activates "left launch again" leftId [ "left/1" ]

// ---- Live membership is checked before any refresh --------------------------

rightGeneration.Value <- 2L
equal "changed generation is still published" true (items.ContainsKey rightId)
activates "changed generation before refresh" rightId []
activates "left is unaffected" leftId [ "left/1" ]
refresh ()
equal "changed generation is withdrawn" [ leftId ] (List.ofSeq items.Keys)
activates "changed generation after refresh" rightId []

MachineServer.revoke server leftToken
equal "revoked grant is still published" true (items.ContainsKey leftId)
activates "revoked grant before refresh" leftId []
refresh ()
equal "revoked grant is withdrawn" 0 items.Count
activates "revoked grant after refresh" leftId []

printfn "PASS: pinned launch (%d checks)" checks
