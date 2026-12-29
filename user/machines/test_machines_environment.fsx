// dotnet fsi --define:HOST_TEST --exec user/machines/test_machines_environment.fsx
#load "../../services/storage/block_lease.fs" "../../services/storage/block_pool.fs" "MachineProtocol.fs" "MachineServer.fs" "MachinesEnvironment.fs"

open MachinesEnvironment
open MachineProtocol

let catalog = function BlockPool.Ok v -> v | BlockPool.Err e -> failwithf "catalog: %A" e
let block = function BlockLease.Ok v -> v | BlockLease.Err e -> failwithf "disk: %A" e
let require = function Ok v -> v | Error e -> failwith e
let refused = function Error _ -> () | Ok _ -> failwith "unexpected authority"
let backend = BlockLease.createRamBackend 4096
let pool = BlockPool.formatAndOpen backend 16 |> catalog
let a = provision pool "cedar" |> require
let b = provision pool "birch" |> require
provision pool "cedar" |> refused
provision pool "../cedar" |> refused

let acquire pool storage =
    match dataSession pool storage with
    | Some (struct (grant, revoke)) -> grant, revoke
    | None -> failwith "expected private data volume"

let read session =
    let bytes = Array.zeroCreate<byte> BlockLease.BlockSize
    BlockLease.readBlock session 0 bytes 0 |> block
    bytes.[0]

let write session marker =
    BlockLease.writeBlock session 0 (Array.create BlockLease.BlockSize marker) 0 |> block
    BlockLease.flush session |> block

// The actual provider's entries acquire private data leases. Keep one open
// across a management-lane disconnect; deleting or revoking the grant is a
// different operation from closing the panel.
let mutable held = None
let start isolation () =
    match isolation with
    | FullKernel -> Error "No VMM grant in this graph."
    | Managed -> Error "No desktop grant in this graph."
    | Userspace ->
        let session, revoke = acquire pool a
        write session 117uy
        held <- Some (session, revoke)
        Ok "Opened"

let equal name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let struct (entries, actions) = launchActions true (fun _ -> true) start
let labels (items: Action[]) = items |> Array.map (fun a -> a.Label)
equal "entry order" [| "process"; "vm"; "desktop" |] (entries |> Array.map (fun e -> e.Id))
equal "action order" [| "Run userspace"; "Run full OS"; "Run desktop" |] (labels actions)

// One run per isolation, and one user per private disk.
let runs = [| struct ("current", FullKernel); struct ("rbt-7", Managed) |]
let admits runs disk isolation = (refusal runs disk isolation).IsNone
equal "idle admits all" [| true; true; true |] (Array.map (admits [||] (Some "rbt-7")) [| Userspace; FullKernel; Managed |])
equal "a VM leaves the other modes" [| true; false; true |]
    (Array.map (admits [| runs.[0] |] None) [| Userspace; FullKernel; Managed |])
equal "a VM and a desktop leave the process" [| true; false; false |]
    (Array.map (admits runs None) [| Userspace; FullKernel; Managed |])
equal "a private disk has one user" [| false; false; false |]
    (Array.map (admits runs (Some "rbt-7")) [| Userspace; FullKernel; Managed |])
equal "another private disk is free" true (admits runs (Some "rbt-8") Userspace)
let struct (allEntries, beside) = launchActions false (admits [| runs.[0] |] None) start
equal "actions beside a VM" [| "Run userspace"; "Run desktop" |] (labels beside)
equal "entries stay for pins" 3 allEntries.Length

// Every run advances once per tick, also when others retire during it.
let ticking = ResizeArray [ 1; 2; 3; 4 ]
let visited = ResizeArray<int>()
let changed =
    sweep ticking (fun run ->
        visited.Add run
        if run % 2 = 0 then ticking.Remove run else false)
equal "a retirement rebuilds the sources" true changed
equal "every run is visited once" [ 1; 2; 3; 4 ] (visited |> Seq.sort |> List.ofSeq)
equal "only the retired runs are gone" [ 1; 3 ] (List.ofSeq ticking)
equal "a quiet tick changes nothing" false (sweep ticking (fun _ -> false))

let at width height isolation =
    let struct (x, y) = placement width height isolation
    x, y
equal "narrow" [| 96, 64; 96, 64; 96, 64 |] (Array.map (at 1024 768) [| Userspace; FullKernel; Managed |])
equal "wide" [| 96, 64; 1040, 90; 32, 90 |] (Array.map (at 2048 768) [| Userspace; FullKernel; Managed |])
for width in 2048 .. 7680 do
    let desktop, _ = at width 768 Managed
    let vm, _ = at width 768 FullKernel
    if desktop < 32 || desktop + 960 + 48 > vm || vm + 960 + 32 > width then
        failwithf "windows overlap or leave a desktop of width %d" width

equal "desktop title" "RBT desktop: Current OS" (windowTitle Managed "Current OS")
equal "VM title" "RBT VM: Current OS" (windowTitle FullKernel "Current OS")
for isolation in [ Userspace; FullKernel; Managed ] do
    for label in [ "Retained preview"; String.replicate 16 "m" ] do
        if (windowTitle isolation label).Length > 28 then failwithf "title of %A is cut off" isolation

let mutable revision = 1L
let provider : Provider =
    { Label = "RBT-OS"
      Actions = fun () -> [||]
      Instances = fun () ->
          [| { Id = "cedar"; Generation = revision; Label = "Cedar"; Mode = "Private"; Mark = "RBT"
               State = "Ready"; Detail = ""; Entries = entries; Actions = actions } |] }
let server = MachineServer.create [| struct (42L, provider) |] None
MachineServer.onRevoke server 42L (fun () ->
    match held with
    | Some (_, close) -> close ()
    | None -> failwith "grant withdrawn before launch")
let lane = MachineServer.createLane server ((=) 42L)
let machine =
    match MachineServer.dispatch lane Snapshot with
    | Catalog (Ok [| source |]) -> Array.exactlyOne source.Machines
    | reply -> failwithf "snapshot: %A" reply
let vm = machine.Entries |> Array.find (fun e -> e.Label = "Run full OS")
match MachineServer.dispatch lane (OpenApp vm.Handle) with
| Status (Error _) when held.IsNone -> ()
| other -> failwithf "VM refusal fell back to userspace: %A" other
let pin () = MachineServer.pins server |> Array.find (fun p -> p.Entry = "process")
let original = pin ()
original.Open () |> require |> ignore
MachineServer.close lane
let first, revoke = held.Value
let second, closeSecond = acquire pool b
if read first <> 117uy || read second <> 0uy then failwith "private disks alias"
write second 8uy
revoke ()
if BlockLease.sessionLive first || read second <> 8uy then failwith "wrong revoke scope"
closeSecond ()
revision <- 2L
original.Open () |> refused
let fresh = pin ()
fresh.Open () |> require |> ignore
let reopened, _ = held.Value
if read reopened <> 117uy then failwith "pin did not reopen exact machine after panel close"
MachineServer.revoke server 42L
if BlockLease.sessionLive reopened then failwith "provider withdrawal left the disk reachable"
fresh.Open () |> refused
MachineServer.closeServer server

// Reopen the same catalog without formatting. The new machine reusing a
// deleted name gets neither the old disk nor its deletion authority.
let recovered = BlockPool.mountAndOpen backend |> catalog
let restored = discover recovered
let old = restored |> Seq.find (fun storage ->
    let s, close = acquire recovered storage
    let found = read s = 117uy
    close ()
    found)
let before, _ = acquire recovered old
if not (erase recovered old) || BlockLease.sessionLive before then failwith "delete did not revoke"
let replacement = provision recovered "cedar" |> require
if erase recovered old || (dataSession recovered old).IsSome then failwith "stale deletion authority"
let blank, closeBlank = acquire recovered replacement
if read blank <> 0uy then failwith "new machine inherited a deleted disk"
closeBlank ()

let tiny = BlockPool.formatAndOpen (BlockLease.createRamBackend 64) 8 |> catalog
provision tiny "full" |> refused
if (discover tiny).Count <> 0 then failwith "failed provision retained its journal"
printfn "PASS: private disks, launch exclusion, fairness, placement, refusal, revocation, selector pins and name reuse"
