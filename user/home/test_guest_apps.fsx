// Host proof that the guest desktop's launcher starts only apps bound to their own
// runner, routes concurrent windows to the intended app and its own store, holds the
// window limit, and leaves nothing behind on retirement, relaunch and close.
// dotnet fsi --define:RBO_HOST --define:VFS_SCOPE_HOST --define:BLOB_HOST --define:HOST_TEST user/home/test_guest_apps.fsx
//
// Registration, launching and storage are the production code. Only the window
// handles and process ids are injected; no app code runs.
#load "../../os/rbo.fs"
#load "../../os/managed_link.fs"
#load "../../lib/storage/VfsScope.fs"
#load "../../services/storage/block_lease.fs"
#load "../../services/storage/block_pool.fs"
#load "../../services/storage/blob.fs"
#load "../packages/packages.fs"
#load "../packages/SignedApps.fs"
#load "../packages/app_runner.fs"
#load "AppStorage.fs"
#load "GuestNotes.fs"

open System.Collections.Generic

let mutable checks = 0
let require what ok =
    if not ok then failwithf "FAIL: %s" what
    checks <- checks + 1

let app name label : SignedApps.App =
    { Package = { Name = name; Version = "7"; DigestHex = Packages.sha256Hex (System.Text.Encoding.ASCII.GetBytes(name + label)) }
      Label = label; Width = 540; Height = 380; Mono = false; Render = false }

// Signed labels may contain characters that the registry refuses as a name.
let notes = app "pkg-notes" "Notes (signed) #1"
let paint = app "pkg-paint" "Paint"
let locked = app "pkg-locked" "Locked"
require "test catalog is valid" (SignedApps.isValid [| notes; paint; locked |])

type Window = { Handle: string }

type Instance =
    { Owner: string; Shown: Window; Size: int * int
      mutable Stops: int; mutable Retires: int; mutable Dead: bool }

let instances = Dictionary<int, Instance>()
let mutable attempts = 0

/// A program that starts a new process id, or cannot start at all.
let program accessible (spec: SignedApps.App) : GuestApps.Program<Window, int> =
    { App = spec
      Start = fun request window ->
          attempts <- attempts + 1
          if not accessible then None
          else
              let pid = 100 + instances.Count
              let item = { Owner = spec.Package.Name; Shown = window; Size = (request.WinW, request.WinH)
                           Stops = 0; Retires = 0; Dead = false }
              require "request names the bound app" (request.App.AppId = spec.Package.Name)
              require "no capabilities or network" (request.Profile.GrantedCaps.Length = 0 && request.Profile.NetPolicy = "off")
              instances.Add(pid, item)
              Some { Pid = pid
                     Stop = fun () -> item.Stops <- item.Stops + 1
                     Retire = fun () -> item.Retires <- item.Retires + 1 } }

let retired pid = instances.[pid].Dead
let refused result = match result with AppRunner.Err _ -> true | AppRunner.Ok _ -> false
let started what result = match result with AppRunner.Ok pid -> pid | AppRunner.Err e -> failwithf "FAIL: %s: %s" what e

// ---- a runner accepts only its own package ------------------------------------

let runner = GuestApps.runnerFor (ResizeArray()) (program true notes)
let registry = AppRunner.createRegistry ()
require "another app is refused" (refused (GuestApps.register registry runner paint))
let altered = { notes with Package = { notes.Package with DigestHex = paint.Package.DigestHex } }
require "another digest is refused" (refused (GuestApps.register registry runner altered))
require "nothing was registered" ((AppRunner.listApps registry).Length = 0)
require "an unregistered app does not launch"
    (refused (AppRunner.launch registry "pkg-notes" "default" 540 380 { Handle = "none" }))
require "the bound app registers" (not (refused (GuestApps.register registry runner notes)))
require "disposable storage is refused"
    (refused (AppRunner.launchDisposable registry "pkg-notes" "default" 540 380 { Handle = "none" }))
require "nothing started" (attempts = 0)

require "an empty catalog has no launcher" ((GuestApps.createLauncher retired [||] : GuestApps.Launcher<Window, int> option).IsNone)
require "a repeated app has no launcher" ((GuestApps.createLauncher retired [| program true notes; program true notes |]).IsNone)

// ---- concurrent windows -------------------------------------------------------

let launcher =
    match GuestApps.createLauncher retired [| program true notes; program true paint; program false locked |] with
    | Some launcher -> launcher
    | None -> failwith "FAIL: launcher"

let launch name handle = GuestApps.launchWindow launcher name 540 380 { Handle = handle }

require "an app outside the catalog is refused" (refused (launch "pkg-other" "x"))
require "the runner of an unknown app is never asked" (attempts = 0)
require "an inaccessible app is refused" (refused (launch "pkg-locked" "x") && attempts = 1)
require "a refused launch leaves nothing" (GuestApps.liveCount launcher = 0 && instances.Count = 0)

let first = started "first notes" (launch "pkg-notes" "a")
let second = started "paint" (launch "pkg-paint" "b")
let third = started "second notes" (launch "pkg-notes" "c")
let shows pid owner handle =
    instances.[pid].Owner = owner && instances.[pid].Shown.Handle = handle && instances.[pid].Size = (540, 380)
require "windows reach the intended app"
    (shows first "pkg-notes" "a" && shows second "pkg-paint" "b" && shows third "pkg-notes" "c")
require "three windows are live" (GuestApps.liveCount launcher = GuestApps.MaxWindows && GuestApps.MaxWindows = 3)
let before = attempts
require "a fourth is refused" (refused (launch "pkg-paint" "d") && attempts = before)

// ---- retirement and relaunch --------------------------------------------------

instances.[first].Dead <- true
require "retirement frees a place" (GuestApps.liveCount launcher = 2)
require "it is freed once and not stopped" (instances.[first].Retires = 1 && instances.[first].Stops = 0)
let fourth = started "relaunch" (launch "pkg-notes" "e")
require "a relaunch is a new instance" (fourth <> first && shows fourth "pkg-notes" "e")
require "the others were not touched"
    (List.forall (fun pid -> instances.[pid].Stops = 0 && instances.[pid].Retires = 0) [ second; third; fourth ])

// ---- close --------------------------------------------------------------------

let live = [ second; third; fourth ]
let joined = ResizeArray<int>()
let join pid =
    require "all are stopped before any wait" (List.forall (fun id -> instances.[id].Stops = 1) live)
    joined.Add pid
    instances.[pid].Dead <- true
GuestApps.closeLauncher launcher join
require "close waits for every live instance" (List.sort (List.ofSeq joined) = List.sort live)
require "each is stopped and freed once"
    (List.forall (fun pid -> instances.[pid].Stops = 1 && instances.[pid].Retires = 1) live)
require "an instance that had retired is left alone" (instances.[first].Stops = 0 && instances.[first].Retires = 1)
require "nothing is live" (GuestApps.liveCount launcher = 0)
require "a closed launcher starts nothing" (refused (launch "pkg-notes" "f"))
GuestApps.closeLauncher launcher (fun _ -> failwith "FAIL: waited twice")

// ---- one store for each app ---------------------------------------------------

let catalog =
    match BlockPool.formatAndOpen (BlockLease.createRamBackend 1024) 8 with
    | BlockPool.Ok catalog -> catalog
    | BlockPool.Err e -> failwithf "FAIL: format: %A" e
let store id =
    match GuestApps.openStore catalog id with
    | Some grant -> grant
    | None -> failwithf "FAIL: store of %s" id
let lease what result = match result with BlockLease.Ok x -> x | BlockLease.Err e -> failwithf "FAIL: %s: %A" what e
let firstByte grant =
    let block = Array.zeroCreate<byte> BlockLease.BlockSize
    lease "read" (BlockLease.readBlock grant 0 block 0)
    block.[0]
let fill grant value = lease "write" (BlockLease.writeBlock grant 0 (Array.create BlockLease.BlockSize value) 0)

let notesStore, paintStore = store "pkg-notes", store "pkg-paint"
fill notesStore 0x4Euy
fill paintStore 0x50uy
require "stores are separate" (firstByte notesStore = 0x4Euy && firstByte paintStore = 0x50uy)
require "a later desktop finds the same store" (firstByte (store "pkg-notes") = 0x4Euy)
require "one volume for each app"
    (BlockPool.listEntries catalog |> Array.map (fun e -> e.Name) |> Array.sort = [| "pkg-notes/default"; "pkg-paint/default" |])
BlockPool.provisionVolume catalog (AppStorage.defaultName "pkg-small") 1 1 |> ignore
require "a volume of another size is refused" ((GuestApps.openStore catalog "pkg-small").IsNone)

printfn "guest apps: %d checks passed" checks
