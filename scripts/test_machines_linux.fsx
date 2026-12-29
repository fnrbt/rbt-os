// Run: dotnet fsi --define:HOST_TEST --exec scripts/test_machines_linux.fsx
//
// Drives the MachineProtocol.Provider of MachinesLinux over a real
// LinuxCompartments.Store. Only the boundary is simulated: the VM workers, their
// disks and the System Linux agent. It records every request it receives.
#load "../user/machines/MachineProtocol.fs" "../user/linux/LinuxCompartments.fs" "../user/machines/MachinesLinux.fs"

open System.Collections.Generic
open System.Text.Json
open MachineProtocol

let equal name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let succeeded name (result: Result<string, string>) =
    match result with
    | Ok _ -> ()
    | Error e -> failwithf "%s: unexpected error: %s" name e

let rejected name (result: Result<string, string>) =
    match result with
    | Ok text -> failwithf "%s: expected refusal, got Ok %A" name text
    | Error e -> if e = "" then failwithf "%s: refused without a reason" name

// ============================================================================
// Instrumented boundary
// ============================================================================

type Boundary() =
    let requests = List<string>()
    let mutable pid = 100
    /// Workers which are really up, whatever the store says.
    member val Workers = HashSet<string>()
    member val Connects = 0 with get, set
    member val Connected = true with get, set
    member val RefuseStart = false with get, set
    member val RefuseStop = false with get, set
    member val RefuseRollback = false with get, set
    /// A guest request containing this text fails. "" fails none.
    member val Fail = "" with get, set
    /// What flatpak list prints.
    member val Installed = "" with get, set

    /// Compares and forgets the requests received since the last call.
    member _.Expect (name: string, [<System.ParamArray>] expected: string[]) =
        let actual = requests.ToArray()
        requests.Clear()
        equal (name + ": requests") expected actual

    member private this.Transact (json: string) : LinuxCompartments.LrResult<string> =
        use doc = JsonDocument.Parse json
        let fields = [ for p in doc.RootElement.EnumerateObject() -> p.Name, p.Value.GetString() ]
        requests.Add(fields |> List.map (fun (k, v) -> k + "=" + v) |> String.concat " ")
        let get key = fields |> List.tryFind (fun (k, _) -> k = key) |> Option.map snd
        if not this.Connected then failwith "request sent without a connection"
        if this.Fail <> "" && json.Contains(this.Fail) then
            LinuxCompartments.Err "{\"ok\":false,\"error\":\"guest_refused\"}"
        else
            match (get "verb").Value with
            | "flatpak-run" ->
                pid <- pid + 1
                let profile =
                    match get "profile" with
                    | Some id -> sprintf ",\"profile\":\"%s\"" id
                    | None -> ""
                LinuxCompartments.Ok (sprintf "{\"ok\":true,\"verb\":\"flatpak-run\",\"app_id\":\"%s\",\"pid\":%d%s}"
                                          (get "arg").Value pid profile)
            | "flatpak-list" ->
                LinuxCompartments.Ok (sprintf "{\"ok\":true,\"verb\":\"flatpak-list\",\"output\":%s}"
                                          (JsonSerializer.Serialize this.Installed))
            | "podman-nix-fetch" ->
                LinuxCompartments.Ok "{\"ok\":true,\"verb\":\"podman-nix-fetch\",\"output\":\"\"}"
            | verb -> failwithf "unexpected guest verb: %s" verb

    member private this.SetRunning (c: LinuxCompartments.CompartmentSpec) (on: bool) : bool =
        if on then
            requests.Add(sprintf "start %s %s %06x" c.Id c.Marking.Label c.Marking.AccentRgb)
            if not this.RefuseStart then this.Workers.Add c.Id |> ignore
            not this.RefuseStart
        else
            requests.Add("stop " + c.Id)
            if not this.RefuseStop then this.Workers.Remove c.Id |> ignore
            not this.RefuseStop

    member this.Hook : LinuxCompartments.SystemLinuxHook =
        { EnsureConnected = fun () ->
              this.Connects <- this.Connects + 1
              this.Connected
          Transact = fun json _ -> this.Transact json
          OpenBuildProject = fun _ -> failwith "unexpected build"
          SetVmRunning = this.SetRunning
          IsVmRunning = fun c -> Some (this.Workers.Contains c.Id)
          TryRollback = fun c ->
              requests.Add("rollback " + c.Id)
              if this.Workers.Contains c.Id then failwith "rolled back the disk of a live worker"
              not this.RefuseRollback
          ArmInstall = fun () -> failwith "unexpected install"
          TakeInstall = fun () -> failwith "unexpected install"
          CloseWindow = fun () -> failwith "unexpected window close" }

// ============================================================================
// Provider access, always through a fresh snapshot unless a test keeps a callback
// ============================================================================

let fresh () =
    let store = LinuxCompartments.createStore ()
    let boundary = Boundary()
    store, boundary, MachinesLinux.create store (Some boundary.Hook) (fun () -> failwith "unexpected Containers")

let tryMachine (p: Provider) id = p.Instances() |> Array.tryFind (fun m -> m.Id = id)

let machine (p: Provider) id =
    match tryMachine p id with
    | Some m -> m
    | None -> failwithf "machine %s is not listed" id

let offered (actions: Action[]) label = actions |> Array.exists (fun a -> a.Label = label)

let find (actions: Action[]) label =
    match actions |> Array.tryFind (fun a -> a.Label = label) with
    | Some a -> a
    | None -> failwithf "action %s is not offered in %A" label (actions |> Array.map (fun a -> a.Label))

/// Submits the form as its window would: untouched fields keep their offered value.
let submit (action: Action) (edits: (string * string) list) =
    for key, _ in edits do
        if not (action.Fields |> Array.exists (fun f -> f.Key = key)) then
            failwithf "%s has no field %s" action.Label key
    action.Fields
    |> Array.map (fun f ->
        match List.tryFind (fun (key, _) -> key = f.Key) edits with
        | Some (_, value) -> value
        | None -> f.Value)
    |> action.Invoke

let act p id label edits = submit (find (machine p id).Actions label) edits
let create (p: Provider) label id =
    submit (find (p.Actions()) label) [ "id", id; "name", id; "label", "MARK"; "color", "0x112233" ]
    |> succeeded ("create " + id)
let persistent p id = create p "New persistent machine" id
let disposable p id = create p "New disposable machine" id

let entry p id entryId =
    match (machine p id).Entries |> Array.tryFind (fun e -> e.Id = entryId) with
    | Some e -> e
    | None -> failwithf "%s has no entry %s" id entryId
let session p id = entry p id "session"

let spec store id = (LinuxCompartments.getCompartment store id).Value

// ============================================================================
// Lifecycle
// ============================================================================

let lifecycle () =
    let store, b, p = fresh ()
    persistent p "dev"
    equal "created stopped" "Stopped" (machine p "dev").State
    rejected "duplicate id" (submit (find (p.Actions()) "New disposable machine") [ "id", "dev" ])
    b.Expect "create"

    let kept = session p "dev"
    b.RefuseStart <- true
    rejected "start refused" (act p "dev" "Start" [])
    rejected "open refused" (kept.Open())
    equal "state after refused start" "Stopped" (machine p "dev").State
    b.Expect ("refused starts", "start dev MARK 112233", "start dev MARK 112233")

    b.RefuseStart <- false
    let keptDelete = find (machine p "dev").Actions "Delete"
    succeeded "start" (act p "dev" "Start" [])
    equal "state after start" "Running" (machine p "dev").State
    equal "delete offered while running" false (offered (machine p "dev").Actions "Delete")
    rejected "kept delete while running" (submit keptDelete [])
    b.Expect ("start", "start dev MARK 112233")

    b.RefuseStop <- true
    rejected "stop refused" (act p "dev" "Stop" [])
    equal "state after refused stop" "Running" (machine p "dev").State
    b.RefuseStop <- false
    succeeded "stop" (act p "dev" "Stop" [])
    equal "state after stop" "Stopped" (machine p "dev").State
    b.Expect ("stops", "stop dev", "stop dev")

    succeeded "kept entry after stop" (kept.Open())
    equal "worker after reopening" true (b.Workers.Contains "dev")
    b.Expect ("reopen", "start dev MARK 112233")

    // The worker exits by itself, so the store's Running is out of date.
    b.Workers.Remove "dev" |> ignore
    succeeded "open after worker exit" (kept.Open())
    equal "worker after its exit" true (b.Workers.Contains "dev")
    equal "state after worker exit" "Running" (machine p "dev").State
    b.Expect ("worker exit", "start dev MARK 112233")

let rollback () =
    let store, b, p = fresh ()
    persistent p "dev"
    succeeded "start" (act p "dev" "Start" [])
    let overlay = (spec store "dev").OverlayGen
    b.Expect ("start", "start dev MARK 112233")

    b.RefuseStop <- true
    rejected "worker did not stop" (act p "dev" "Roll back" [])
    equal "state with live worker" "Running" (machine p "dev").State
    b.Expect ("no disk request", "stop dev")

    b.RefuseStop <- false
    b.RefuseRollback <- true
    rejected "disk refused" (act p "dev" "Roll back" [])
    equal "state after refused disk" "Stopped" (machine p "dev").State
    equal "overlay after refused disk" overlay (spec store "dev").OverlayGen
    b.Expect ("refused disk", "stop dev", "rollback dev")

    b.RefuseRollback <- false
    succeeded "roll back" (act p "dev" "Roll back" [])
    equal "state after roll back" "Rolled back" (machine p "dev").State
    equal "overlay after roll back" (overlay + 1) (spec store "dev").OverlayGen
    b.Expect ("roll back", "rollback dev")

    disposable p "temp"
    succeeded "start disposable" (act p "temp" "Start" [])
    succeeded "roll back disposable" (act p "temp" "Roll back" [])
    equal "disposable worker" false (b.Workers.Contains "temp")
    b.Expect ("disposable has no disk", "start temp MARK 112233", "stop temp")

let recreate () =
    let _, b, p = fresh ()
    persistent p "dev"
    let old = machine p "dev"
    succeeded "delete" (act p "dev" "Delete" [])
    equal "listed after delete" None (tryMachine p "dev" |> Option.map (fun m -> m.Id))
    rejected "entry of deleted machine" (old.Entries.[0].Open())

    disposable p "dev"
    equal "generation reused" false ((machine p "dev").Generation = old.Generation)
    rejected "stale entry" (old.Entries.[0].Open())
    for action in old.Actions do rejected ("stale " + action.Label) (submit action [])
    equal "replacement survives" ("Disposable", "Stopped") ((machine p "dev").Mode, (machine p "dev").State)
    b.Expect "stale callbacks"
    succeeded "replacement entry" ((session p "dev").Open())
    b.Expect ("replacement", "start dev MARK 112233")

let mark () =
    let _, b, p = fresh ()
    persistent p "dev"
    let kept = session p "dev"
    let edits = [ "label", "WORK"; "color", "0xABCDEF" ]
    succeeded "start" (act p "dev" "Start" [])
    let before = (machine p "dev").Mark
    rejected "mark while running" (act p "dev" "Change mark" edits)
    equal "mark while running" before (machine p "dev").Mark
    succeeded "stop" (act p "dev" "Stop" [])
    rejected "bad color" (act p "dev" "Change mark" [ "color", "0xNOPE00" ])
    succeeded "mark" (act p "dev" "Change mark" edits)
    rejected "entry under old mark" (kept.Open())
    succeeded "open under new mark" ((session p "dev").Open())
    b.Expect ("mark", "start dev MARK 112233", "stop dev", "start dev WORK abcdef")

// ============================================================================
// Grants
// ============================================================================

let grants () =
    let store, b, p = fresh ()
    disposable p "temp"
    /// A grant change must invalidate callbacks handed out before it.
    let change name label edits =
        let kept = session p "temp"
        succeeded name (act p "temp" label edits)
        rejected (name + ": earlier entry") (kept.Open())
    let refuse name label edits =
        let before = spec store "temp"
        rejected name (act p "temp" label edits)
        equal (name + ": policy") before (spec store "temp")
    let media () = (spec store "temp").Audio, (spec store "temp").Clipboard
    let folders () = (spec store "temp").VfsGrants |> Array.map (fun g -> g.Path, g.ReadOnly)

    change "allow audio" "Audio and clipboard" [ "audio", "1" ]
    equal "audio only" (true, false) (media ())
    change "swap to clipboard" "Audio and clipboard" [ "audio", "0"; "clipboard", "1" ]
    equal "clipboard only" (false, true) (media ())
    change "revoke clipboard" "Audio and clipboard" [ "clipboard", "0" ]
    equal "neither" (false, false) (media ())

    change "allowlist" "Network policy" [ "policy", "allowlist"; "hosts", "example.org,localhost" ]
    equal "allowed hosts" (LinuxCompartments.Allowlist [| "example.org"; "localhost" |]) (spec store "temp").NetPolicy
    refuse "empty allowlist" "Network policy" [ "hosts", "" ]
    change "full network" "Network policy" [ "policy", "full" ]
    equal "full network" LinuxCompartments.Full (spec store "temp").NetPolicy
    change "revoke network" "Network policy" [ "policy", "off" ]
    equal "no network" LinuxCompartments.Off (spec store "temp").NetPolicy

    change "allow code" "Allow folder" [ "path", "/shared/code" ]
    change "allow docs" "Allow folder" [ "path", "/shared/docs" ]
    change "make code writable" "Allow folder" [ "path", "/shared/code"; "writable", "1" ]
    equal "folders" [| "/shared/code", false; "/shared/docs", true |] (folders ())
    refuse "parent path" "Allow folder" [ "path", "/shared/../etc" ]
    refuse "writable Nix store" "Allow folder" [ "path", "/nix/store"; "writable", "1" ]
    change "revoke code" "Remove /shared/code" []
    equal "remaining folder" [| "/shared/docs", true |] (folders ())
    equal "revoked folder still offered" false (offered (machine p "temp").Actions "Remove /shared/code")
    b.Expect "policy is local"

    // Stopping a disposable machine revokes what is left, but only once it has stopped.
    let kept = session p "temp"
    succeeded "start" (kept.Open())
    b.RefuseStop <- true
    rejected "refused stop" (act p "temp" "Stop" [])
    equal "folders of live worker" [| "/shared/docs", true |] (folders ())
    b.RefuseStop <- false
    succeeded "stop" (act p "temp" "Stop" [])
    equal "folders after stop" [||] (folders ())
    rejected "entry with revoked folder" (kept.Open())
    b.Expect ("disposable stop", "start temp MARK 112233", "stop temp", "stop temp")

// ============================================================================
// Nix toolchains
// ============================================================================

let toolchains () =
    let store, b, p = fresh ()
    persistent p "dev"
    let sync = "Sync toolchains"
    let tool id = (LinuxCompartments.findToolchain store id).Value
    let fetch id = "verb=podman-nix-fetch arg=" + (tool id).ClosureHash
    let cached id = (tool id).CacheStatus = LinuxCompartments.Cached
    equal "nothing to fetch" false (offered (machine p "dev").Actions sync)
    succeeded "select" (act p "dev" "Toolchains" [ "rust", "1"; "python", "1" ])
    equal "selection" [| "core-cli"; "python"; "rust" |] (spec store "dev").Toolchains
    b.Expect "selecting fetches nothing"

    b.Connected <- false
    rejected "sync offline" (act p "dev" sync [])
    equal "cached offline" (false, false) (cached "rust", cached "python")
    b.Expect "offline"

    b.Connected <- true
    b.Fail <- (tool "python").ClosureHash
    match act p "dev" sync [] with
    | Error e when e.Contains "guest_refused" && not (e.Contains "{") -> ()
    | other -> failwithf "partial sync: %A" other
    equal "cached after partial sync" (true, false) (cached "rust", cached "python")
    b.Expect ("partial sync", fetch "rust", fetch "python")

    b.Fail <- ""
    succeeded "retry" (act p "dev" sync [])
    equal "cached after retry" true (cached "python")
    equal "unselected toolchain" false (cached "go")
    equal "sync offered when done" false (offered (machine p "dev").Actions sync)
    b.Expect ("retry fetches the rest", fetch "python")

// ============================================================================
// Flatpak
// ============================================================================

let system = LinuxCompartments.SystemLinuxId
let paint = "org.example.Paint"
let firefox = "org.mozilla.firefox"
let run app = "verb=flatpak-run arg=" + app

let flatpaks () =
    let store, b, p = fresh ()
    let refresh () = submit (find (p.Actions()) "Refresh Flatpaks") []
    let ids () = (machine p system).Entries |> Array.map (fun e -> e.Id)
    let launches app profile =
        let app = store.Flatpaks |> Array.find (fun a -> a.AppId = app)
        (app.Profiles |> Array.find (fun x -> x.ProfileId = profile)).LaunchCount

    equal "samples offered" [||] (ids ())
    equal "listing woke System Linux" 0 b.Connects
    b.Connected <- false
    rejected "refresh offline" (refresh ())
    b.Connected <- true
    b.Fail <- "flatpak-list"
    rejected "refresh failed" (refresh ())
    equal "samples after failure" [||] (ids ())
    b.Fail <- ""
    b.Installed <- paint + "\tPaint\t1.2\n" + firefox + "\tFirefox\t133.0\n"
    succeeded "refresh" (refresh ())
    equal "installed apps" [| paint + "/default"; firefox + "/default" |] (ids ())
    equal "app label" "Paint" (entry p system (paint + "/default")).Label
    b.Expect ("refreshes", "verb=flatpak-list", "verb=flatpak-list")

    let first = entry p system (paint + "/default")
    b.Fail <- "flatpak-run"
    rejected "failed launch" (first.Open())
    equal "launches after failure" 0 (launches paint "default")
    b.Fail <- ""
    succeeded "default launch" (first.Open())
    succeeded "launch keeps the entry" (first.Open())
    equal "default launches" 2 (launches paint "default")
    b.Expect ("default launches", run paint, run paint, run paint)

    succeeded "new profile" (act p system "New profile for Paint" [ "id", "work"; "name", "Work" ])
    rejected "entry before new profile" (first.Open())
    equal "profiles" [| paint + "/default"; paint + "/work"; firefox + "/default" |] (ids ())
    b.Expect "new profile is local"
    succeeded "named launch" ((entry p system (paint + "/work")).Open())
    equal "launches by profile" (2, 1) (launches paint "default", launches paint "work")
    b.Expect ("named launch", run paint + " profile=work")

    match LinuxCompartments.grantFlatpakProfileVfs store paint "work" "g1" "/shared/art" true with
    | LinuxCompartments.Ok _ -> ()
    | LinuxCompartments.Err e -> failwith e
    let work = entry p system (paint + "/work")
    let reset = find (machine p system).Actions "Reset profile of Paint"
    succeeded "reset" (submit reset [ "profile", "work" ])
    let profiles = (store.Flatpaks |> Array.find (fun a -> a.AppId = paint)).Profiles
    equal "reset profile only" [| "default", 2, 0; "work", 0, 0 |]
        (profiles |> Array.map (fun x -> x.ProfileId, x.LaunchCount, x.VfsGrants.Length))
    rejected "entry before reset" (work.Open())
    rejected "reset before reset" (submit reset [ "profile", "work" ])
    b.Expect "reset is local"
    succeeded "launch after reset" ((entry p system (paint + "/work")).Open())
    b.Expect ("launch after reset", run paint + " profile=work")

    // Paint is removed and installed again; the kept entry belongs to the old install.
    let installed = b.Installed
    let old = entry p system (paint + "/default")
    b.Installed <- firefox + "\tFirefox\t133.0\n"
    succeeded "refresh without Paint" (refresh ())
    equal "after removal" [| firefox + "/default" |] (ids ())
    rejected "removed app" (old.Open())
    b.Installed <- installed
    succeeded "refresh with new Paint" (refresh ())
    equal "after reinstall" [| paint + "/default"; firefox + "/default" |] (ids ())
    rejected "entry of old install" (old.Open())
    b.Expect ("reinstall", "verb=flatpak-list", "verb=flatpak-list")

// ============================================================================
// Containers, and no virtual machine service
// ============================================================================

let handoff () =
    let store = LinuxCompartments.createStore ()
    let b = Boundary()
    let containers = ref true
    let calls = ref 0
    let p = MachinesLinux.create store (Some b.Hook) (fun () -> calls.Value <- calls.Value + 1; containers.Value)
    let openContainers () = submit (find (p.Actions()) "Open Containers") []
    equal "opened by listing" 0 calls.Value
    succeeded "containers" (openContainers ())
    containers.Value <- false
    rejected "containers refused" (openContainers ())
    equal "handoffs" 2 calls.Value
    b.Expect "containers belong to their own window"
    equal "containers connected" 0 b.Connects

    let p = MachinesLinux.create store None (fun () -> false)
    persistent p "dev"
    rejected "start without service" (act p "dev" "Start" [])
    rejected "open without service" ((session p "dev").Open())
    equal "state without service" "Stopped" (machine p "dev").State
    rejected "refresh without service" (submit (find (p.Actions()) "Refresh Flatpaks") [])

for name, test in
    [ "lifecycle", lifecycle; "rollback", rollback; "recreate", recreate; "mark", mark
      "grants", grants; "toolchains", toolchains; "flatpaks", flatpaks; "handoff", handoff ] do
    test ()
    printfn "ok %s" name
printfn "PASS: Machines Linux provider"
