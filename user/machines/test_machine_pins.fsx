// Run: dotnet fsi --define:HOST_TEST --exec user/machines/test_machine_pins.fsx
//
// Drives MachinePins through its real AppRunner registry and a real BlockPool on
// a RAM disk. A cold boot mounts the same disk again with a new catalog and state.
#load "../../services/storage/block_lease.fs" "../../services/storage/block_pool.fs" "../packages/app_runner.fs" "MachineProtocol.fs" "MachinePins.fs"

open System.Collections.Generic

let mutable checks = 0

let equal name expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let accepted name (result: Result<string, string>) =
    checks <- checks + 1
    match result with
    | Ok text -> text
    | Error e -> failwithf "%s: unexpected error: %s" name e

let refused name (result: Result<string, string>) =
    checks <- checks + 1
    match result with
    | Error _ -> ()
    | Ok text -> failwithf "%s: expected an error, got %s" name text

// ---- Disk -------------------------------------------------------------------

type Disk =
    { Backend: BlockLease.BlockBackend
      FailRead: bool ref
      FailWrite: bool ref
      FailFlush: bool ref }

let mountDisk (disk: Disk) =
    match BlockPool.mountAndOpen disk.Backend with
    | BlockPool.Ok catalog -> catalog
    | BlockPool.Err e -> failwithf "mount: %A" e

let newDisk () : Disk =
    let ram = BlockLease.createRamBackend 64
    let failRead, failWrite, failFlush = ref false, ref false, ref false
    let backend : BlockLease.BlockBackend =
        { TotalBlocks = ram.TotalBlocks
          ReadBlock = fun block dst off -> not failRead.Value && ram.ReadBlock block dst off
          WriteBlock = fun block src off -> not failWrite.Value && ram.WriteBlock block src off
          Flush = fun () -> not failFlush.Value && ram.Flush () }
    match BlockPool.formatAndOpen backend 8 with
    | BlockPool.Ok _ -> ()
    | BlockPool.Err e -> failwithf "format: %A" e
    { Backend = backend; FailRead = failRead; FailWrite = failWrite; FailFlush = failFlush }

let pinSession (catalog: BlockPool.Catalog) =
    match BlockPool.openOwner catalog MachinePins.VolumeName with
    | BlockPool.Err e -> failwithf "pin volume: %A" e
    | BlockPool.Ok owner ->
        match BlockLease.delegateSession owner true with
        | BlockLease.Ok session -> session
        | BlockLease.Err e -> failwithf "pin session: %A" e

let readPins catalog =
    let block = Array.zeroCreate<byte> BlockLease.BlockSize
    match BlockLease.readBlock (pinSession catalog) 0 block 0 with
    | BlockLease.Ok () -> block
    | BlockLease.Err e -> failwithf "read pins: %A" e

let writePins catalog (block: byte[]) =
    match BlockLease.writeBlock (pinSession catalog) 0 block 0 with
    | BlockLease.Ok () -> ()
    | BlockLease.Err e -> failwithf "write pins: %A" e

// ---- Boot -------------------------------------------------------------------

type Boot =
    { State: MachinePins.State
      Pins: MachineProtocol.Pins
      Items: Dictionary<string, string> // launcher id -> label
      Log: ResizeArray<string>
      Accept: bool ref }

let bootWith isDurable pool : Boot =
    let items = Dictionary<string, string>()
    let log = ResizeArray<string>()
    let accept = ref true
    let publish (id: string) (label: string) =
        if accept.Value then
            if not (items.TryAdd(id, label)) then failwithf "id %s was published twice" id
        accept.Value
    let withdraw (id: string) =
        if not (items.Remove id) then failwithf "id %s was not published" id
    let state = MachinePins.createWith publish withdraw (fun line -> log.Add line) pool isDurable
    { State = state; Pins = MachinePins.service state; Items = items; Log = log; Accept = accept }

let boot pool = bootWith (fun _ -> true) pool
let bootDisk disk = boot (Some (mountDisk disk))
let bootDiskWith isDurable disk = bootWith isDurable (Some (mountDisk disk))

let idOf (b: Boot) label =
    let found = [ for item in b.Items do if item.Value = label then item.Key ]
    match found with
    | [ id ] -> id
    | _ -> failwithf "expected one item labelled %s, got %A" label found

let opened = ResizeArray<string>()

let pin provider machine generation entry label : MachineProtocol.Pin =
    let name = sprintf "%d/%s/%d/%s" provider machine generation entry
    { Provider = provider
      Machine = machine
      Generation = generation
      Entry = entry
      Label = label
      Open = (fun () -> opened.Add name; Ok "Opened.") }

/// The same selector with a callback that must never run.
let forged (real: MachineProtocol.Pin) : MachineProtocol.Pin =
    { real with Label = "Forged"; Open = fun () -> failwith "a submitted callback was run" }

let openedBy action =
    opened.Clear()
    let result = action ()
    result, List.ofSeq opened

let notes = pin 7L "vm-a" 1L "notes" "Notes [A]"
let paint = pin 7L "vm-a" 1L "paint" "Paint [A]"

// ---- Durable pin, cold restore, exact launch, durable unpin -----------------

let durable () =
    let disk = newDisk ()
    let first = bootDisk disk
    refused "add before the first refresh" (first.Pins.Add notes)
    MachinePins.refresh first.State [| notes; paint |]
    equal "nothing is pinned by default" 0 first.Items.Count
    equal "durable add" "Pinned." (accepted "add" (first.Pins.Add notes))
    equal "contains" (true, false) (first.Pins.Contains notes, first.Pins.Contains paint)
    equal "add log" [ "[PINS] saved"; "[PINS] added Notes [A]" ] (List.ofSeq first.Log)
    accepted "repeated add" (first.Pins.Add notes) |> ignore
    equal "one item" 1 first.Items.Count
    equal "id prefix" true ((idOf first "Notes [A]").StartsWith "/pin/")

    let second = bootDisk disk
    equal "nothing is published before refresh" 0 second.Items.Count
    MachinePins.refresh second.State [| paint; notes |]
    equal "only the saved pin returns" [ "Notes [A]" ] (List.ofSeq second.Items.Values)
    equal "restore log" [ "[PINS] restored Notes [A]" ] (List.ofSeq second.Log)
    let id = idOf second "Notes [A]"
    equal "launch" (true, [ "7/vm-a/1/notes" ]) (openedBy (fun () -> MachinePins.activate second.State id))
    equal "launch log" "[PINS] launched Notes [A]" second.Log.[second.Log.Count - 1]
    equal "relaunch" (true, [ "7/vm-a/1/notes" ]) (openedBy (fun () -> MachinePins.activate second.State id))
    for wrong in [ ""; "/pin/"; "/pin/999"; "Notes [A]"; "notes"; "machine-pin-1" ] do
        equal ("activate " + wrong) (false, []) (openedBy (fun () -> MachinePins.activate second.State wrong))

    accepted "unpin" (second.Pins.Remove notes) |> ignore
    equal "removal log" true (second.Log.Contains "[PINS] removed Notes [A]")
    equal "item withdrawn" 0 second.Items.Count
    equal "old id" (false, []) (openedBy (fun () -> MachinePins.activate second.State id))
    refused "unpin twice" (second.Pins.Remove notes)
    accepted "pin again" (second.Pins.Add notes) |> ignore
    equal "an id is never reused" false (idOf second "Notes [A]" = id)
    equal "old id after a new pin" (false, []) (openedBy (fun () -> MachinePins.activate second.State id))
    accepted "final unpin" (second.Pins.Remove notes) |> ignore

    let third = bootDisk disk
    MachinePins.refresh third.State [| notes; paint |]
    equal "the removal is durable" 0 third.Items.Count

// ---- Only an exact, unambiguous, approved selector is bound -----------------

let matching () =
    let disk = newDisk ()
    let first = bootDisk disk
    MachinePins.refresh first.State [| notes |]
    accepted "add" (first.Pins.Add notes) |> ignore
    let others =
        [ "provider", { notes with Provider = 8L }
          "machine", { notes with Machine = "vm-b" }
          "generation", { notes with Generation = 2L }
          "entry", { notes with Entry = "paint" } ]
    for (name, other) in others do
        let b = bootDisk disk
        MachinePins.refresh b.State [| other |]
        equal (name + " mismatch") 0 b.Items.Count
        equal (name + " is not pinned") false (b.Pins.Contains other)
        // The mismatch must not have erased the saved pin.
        MachinePins.refresh b.State [| other; notes |]
        equal (name + " exact match") 1 b.Items.Count

    let ambiguous = bootDisk disk
    MachinePins.refresh ambiguous.State [| notes; notes |]
    equal "ambiguous restore" 0 ambiguous.Items.Count
    refused "ambiguous add" (ambiguous.Pins.Add notes)

    let invalid =
        [ { paint with Generation = 0L }
          { paint with Machine = "" }
          { paint with Entry = String.replicate 257 "x" }
          { paint with Entry = "a\nb" }
          { paint with Label = "Paint\n[PINS] saved" }
          { paint with Label = "" } ]
    let b = bootDisk disk
    for (i, bad) in List.indexed invalid do
        MachinePins.refresh b.State [| bad |]
        refused (sprintf "invalid pin %d" i) (b.Pins.Add bad)
        equal (sprintf "invalid pin %d is not published" i) 0 b.Items.Count

    // Pinning a new generation replaces the saved pin of the old one.
    let next = { notes with Generation = 2L }
    MachinePins.refresh b.State [| next |]
    accepted "pin the new generation" (b.Pins.Add next) |> ignore
    let after = bootDisk disk
    MachinePins.refresh after.State [| notes; next |]
    equal "only the new generation returns" 1 after.Items.Count
    equal "generations" (false, true) (after.Pins.Contains notes, after.Pins.Contains next)

// ---- Same label, different machines -----------------------------------------

let sameNames () =
    let b = boot None
    let left, right = pin 7L "vm-a" 1L "app" "App", pin 7L "vm-b" 1L "app" "App"
    MachinePins.refresh b.State [| left; right |]
    equal "session only" "Pinned for this session only." (accepted "add left" (b.Pins.Add left))
    let leftId = idOf b "App"
    accepted "add right" (b.Pins.Add right) |> ignore
    equal "no pool, nothing saved" false (b.Log.Contains "[PINS] saved")
    let rightId = [ for id in b.Items.Keys do if id <> leftId then id ] |> List.exactlyOne
    equal "left" (true, [ "7/vm-a/1/app" ]) (openedBy (fun () -> MachinePins.activate b.State leftId))
    equal "right" (true, [ "7/vm-b/1/app" ]) (openedBy (fun () -> MachinePins.activate b.State rightId))
    accepted "remove left" (b.Pins.Remove left) |> ignore
    equal "left is gone" (false, []) (openedBy (fun () -> MachinePins.activate b.State leftId))
    equal "right stays" (true, [ "7/vm-b/1/app" ]) (openedBy (fun () -> MachinePins.activate b.State rightId))

// ---- Submitted callbacks are never trusted ----------------------------------

let forgery () =
    let b = boot None
    MachinePins.refresh b.State [| notes |]
    refused "unapproved selector" (b.Pins.Add (forged paint))
    accepted "forged callback" (b.Pins.Add (forged notes)) |> ignore
    equal "approved label" [ "Notes [A]" ] (List.ofSeq b.Items.Values)
    let id = idOf b "Notes [A]"
    equal "approved callback" (true, [ "7/vm-a/1/notes" ]) (openedBy (fun () -> MachinePins.activate b.State id))
    // The caller's array is not kept either.
    let mine = [| notes |]
    MachinePins.refresh b.State mine
    accepted "remove" (b.Pins.Remove notes) |> ignore
    mine.[0] <- forged paint
    refused "changed array" (b.Pins.Add paint)

// ---- Disappearance, replacement, relabelling and revocation -----------------

let lifetime () =
    let b = boot None
    MachinePins.refresh b.State [| notes |]
    accepted "add" (b.Pins.Add notes) |> ignore
    let id = idOf b "Notes [A]"

    let calls = ref 0
    let renamed = { notes with Label = "Notes [B]"; Open = (fun () -> calls.Value <- calls.Value + 1; Ok "") }
    MachinePins.refresh b.State [| renamed |]
    equal "a new label keeps the id" id (idOf b "Notes [B]")
    equal "the new callback is used" (true, []) (openedBy (fun () -> MachinePins.activate b.State id))
    equal "one call" 1 calls.Value

    MachinePins.refresh b.State [||]
    equal "disappeared" 0 b.Items.Count
    equal "disappeared id" (false, []) (openedBy (fun () -> MachinePins.activate b.State id))
    MachinePins.refresh b.State [| { notes with Generation = 2L } |]
    equal "replaced machine" 0 b.Items.Count
    MachinePins.refresh b.State [| notes |]
    let returned = idOf b "Notes [A]"
    equal "a returning pin has a new id" false (returned = id)
    equal "stale id after return" (false, []) (openedBy (fun () -> MachinePins.activate b.State id))

    // Opening may start the machine, and so refresh in the middle of a launch.
    let during approved result : MachineProtocol.Pin =
        { notes with Open = (fun () -> MachinePins.refresh b.State approved; result) }
    MachinePins.refresh b.State [| during [| notes |] (Ok "") |]
    equal "still approved while opening" true (MachinePins.activate b.State returned)
    MachinePins.refresh b.State [| during [| notes |] (Error "machine failed") |]
    equal "failed open" false (MachinePins.activate b.State returned)
    equal "a failed open keeps the pin" returned (idOf b "Notes [A]")
    MachinePins.refresh b.State [| during [||] (Ok "") |]
    equal "revoked while opening" false (MachinePins.activate b.State returned)
    equal "revoked item" 0 b.Items.Count

    b.Accept.Value <- false
    MachinePins.refresh b.State [| notes |]
    equal "the launcher refused" 0 b.Items.Count
    refused "add while the launcher refuses" (b.Pins.Add notes)
    b.Accept.Value <- true
    MachinePins.refresh b.State [| notes |]
    let last = idOf b "Notes [A]"
    MachinePins.close b.State
    MachinePins.close b.State
    MachinePins.refresh b.State [| notes |]
    equal "closed" 0 b.Items.Count
    equal "closed id" (false, []) (openedBy (fun () -> MachinePins.activate b.State last))
    equal "closed contains" false (b.Pins.Contains notes)
    refused "add after close" (b.Pins.Add notes)
    refused "remove after close" (b.Pins.Remove notes)

let limits () =
    let b = boot None
    let many = Array.init 33 (fun i -> pin 7L "vm" 1L (string i) (sprintf "App %d" i))
    MachinePins.refresh b.State many
    for i = 0 to 31 do accepted "add" (b.Pins.Add many.[i]) |> ignore
    refused "one pin too many" (b.Pins.Add many.[32])
    equal "limit" 32 b.Items.Count

    // Long selectors fill the block before the pin limit is reached.
    let long i = String.replicate 126 "x" + sprintf "%02d" i
    let big = Array.init 32 (fun i -> pin 7L (long i) 1L (long i) (sprintf "Big %d" i))
    let disk = newDisk ()
    let full = bootDisk disk
    MachinePins.refresh full.State big
    let mutable count = 0
    while (match full.Pins.Add big.[count] with Ok _ -> true | Error _ -> false) do count <- count + 1
    equal "pins that fit" 14 count
    equal "the refused pin is withdrawn" 14 full.Items.Count
    let again = bootDisk disk
    MachinePins.refresh again.State big
    equal "a full block is restored" 14 again.Items.Count

// ---- Durable and session providers ------------------------------------------

let sessionPinned = "Pinned for this session only."
let sessionUnpinned = "Unpinned for this session only."
let onlySeven provider = (provider = 7L)
let guest = pin 9L "vm-a" 1L "notes" "Guest"

let mixed () =
    let disk = newDisk ()
    let b = bootDiskWith onlySeven disk
    let all = [| notes; paint; guest |]
    MachinePins.refresh b.State all
    equal "session add before any save" sessionPinned (accepted "add" (b.Pins.Add guest))
    match BlockPool.openOwner (mountDisk disk) MachinePins.VolumeName with
    | BlockPool.Err BlockPool.NotFound -> ()
    | _ -> failwith "a session pin created the pin volume"
    equal "durable add" "Pinned." (accepted "add" (b.Pins.Add notes))
    equal "both are pinned" (true, true, 2) (b.Pins.Contains notes, b.Pins.Contains guest, b.Items.Count)
    equal "session launch" (true, [ "9/vm-a/1/notes" ])
        (openedBy (fun () -> MachinePins.activate b.State (idOf b "Guest")))

    // A session pin returns within the session, under a new id.
    let id = idOf b "Guest"
    MachinePins.refresh b.State [| notes |]
    equal "session pin revoked" (false, []) (openedBy (fun () -> MachinePins.activate b.State id))
    MachinePins.refresh b.State all
    equal "session pin returns under a new id" false (idOf b "Guest" = id)

    // Even a policy that now calls the provider durable finds nothing saved.
    let everything = bootDisk disk
    MachinePins.refresh everything.State all
    equal "only the durable pin was saved" [ "Notes [A]" ] (List.ofSeq everything.Items.Values)
    equal "session unpin" sessionUnpinned (accepted "remove" (b.Pins.Remove guest))
    equal "durable unpin" "Unpinned." (accepted "remove" (b.Pins.Remove notes))
    equal "all withdrawn" 0 b.Items.Count

let policyChange () =
    let disk = newDisk ()
    let all = [| notes; paint; guest |]
    let first = bootDisk disk
    MachinePins.refresh first.State all
    accepted "add" (first.Pins.Add notes) |> ignore
    accepted "add" (first.Pins.Add guest) |> ignore
    let before = readPins (mountDisk disk)

    // Provider 7 keeps the same identity, but its grant is no longer durable.
    let second = bootDiskWith (fun provider -> provider = 9L) disk
    MachinePins.refresh second.State all
    equal "the old grant is not restored" [ "Guest" ] (List.ofSeq second.Items.Values)
    equal "the old grant is not selected" false (second.Pins.Contains notes)
    refused "the old grant cannot be unpinned" (second.Pins.Remove notes)
    equal "same identity, session pin" sessionPinned (accepted "add" (second.Pins.Add notes))
    equal "same identity, session unpin" sessionUnpinned (accepted "remove" (second.Pins.Remove notes))
    equal "session changes do not write" true (readPins (mountDisk disk) = before)

    // The next save drops the old grant, so restoring the old policy is too late.
    accepted "add" (second.Pins.Add notes) |> ignore
    accepted "save" (second.Pins.Remove guest) |> ignore
    let third = bootDisk disk
    MachinePins.refresh third.State all
    equal "nothing is left" 0 third.Items.Count

    // A policy that changes within one boot revokes at the next refresh.
    let durable = ref true
    let live = bootDiskWith (fun _ -> durable.Value) disk
    MachinePins.refresh live.State all
    accepted "add" (live.Pins.Add notes) |> ignore
    durable.Value <- false
    MachinePins.refresh live.State all
    equal "revoked by policy" (0, false) (live.Items.Count, live.Pins.Contains notes)

/// Session pins work, whatever state the disk is in.
let sessionWithoutDisk () =
    let toggle name (b: Boot) =
        MachinePins.refresh b.State [| notes; guest |]
        equal (name + ": session add") sessionPinned (accepted name (b.Pins.Add guest))
        equal (name + ": session item") [ "Guest" ] (List.ofSeq b.Items.Values)
        equal (name + ": session remove") sessionUnpinned (accepted name (b.Pins.Remove guest))
        equal (name + ": session item withdrawn") 0 b.Items.Count

    toggle "no pool" (bootWith onlySeven None)

    let disk = newDisk ()
    let first = bootDisk disk
    MachinePins.refresh first.State [| notes |]
    accepted "add" (first.Pins.Add notes) |> ignore
    let bad = readPins (mountDisk disk)
    bad.[0] <- bad.[0] ^^^ 0x40uy
    writePins (mountDisk disk) bad
    let corrupt = bootDiskWith onlySeven disk
    toggle "corrupt pins" corrupt
    refused "durable add over corruption" (corrupt.Pins.Add notes)
    equal "corruption is untouched" true (readPins (mountDisk disk) = bad)

    let failing = newDisk ()
    let b = bootDiskWith onlySeven failing
    for fault in [ failing.FailRead; failing.FailWrite; failing.FailFlush ] do fault.Value <- true
    toggle "failing disk" b
    refused "durable add on a failing disk" (b.Pins.Add notes)

    // Fill the storage before the pin volume exists.
    let catalog = mountDisk (newDisk ())
    let mutable count = 0
    while (match BlockPool.provisionVolume catalog (sprintf "other-%d" count) 1 1 with
           | BlockPool.Ok _ -> true
           | BlockPool.Err _ -> false) do count <- count + 1
    let full = bootWith onlySeven (Some catalog)
    toggle "full storage" full
    refused "durable add on full storage" (full.Pins.Add notes)

// ---- Long identities and stale selectors ------------------------------------

let longIdentity () =
    for length in [ 200; 255; 256 ] do
        let disk = newDisk ()
        let text = String.replicate length "e"
        let long = pin 7L text 1L text "Long"
        let near = pin 7L text 1L (text.Substring(1) + "f") "Near"
        let first = bootDisk disk
        MachinePins.refresh first.State [| long; near; notes |]
        equal (sprintf "%d characters" length) "Pinned." (accepted "add" (first.Pins.Add long))
        accepted "add after a long entry" (first.Pins.Add notes) |> ignore
        let again = bootDisk disk
        MachinePins.refresh again.State [| near; long; notes |]
        equal (sprintf "%d characters restored" length) [ "Long"; "Notes [A]" ]
            (List.sort (List.ofSeq again.Items.Values))

let staleSelectors () =
    // A new provider token each time, which always disappears while pinned.
    let nonce i = pin (100L + int64 i) "vm" 1L "app" (sprintf "Nonce %d" i)
    let churn (b: Boot) =
        for i = 0 to 99 do
            MachinePins.refresh b.State [| nonce i |]
            accepted (sprintf "nonce %d" i) (b.Pins.Add (nonce i)) |> ignore
            equal "only the present pin is bound" 1 b.Items.Count
        equal "the newest 32 are kept" (false, true) (b.Pins.Contains (nonce 67), b.Pins.Contains (nonce 68))
        MachinePins.refresh b.State [| nonce 0 |]
        equal "a dropped pin does not bind" 0 b.Items.Count

    let mixedDisk = newDisk ()
    let session = bootDiskWith onlySeven mixedDisk
    MachinePins.refresh session.State [| notes |]
    accepted "add" (session.Pins.Add notes) |> ignore
    let before = readPins (mountDisk mixedDisk)
    churn session
    equal "session churn does not write" true (readPins (mountDisk mixedDisk) = before)
    equal "session churn keeps the saved pin" true (session.Pins.Contains notes)

    let disk = newDisk ()
    churn (bootDisk disk)
    let again = bootDisk disk
    MachinePins.refresh again.State (Array.init 100 nonce)
    equal "saved after churn" 32 again.Items.Count

    // Stale saved pins do not use up the room for session pins.
    let beside = bootDiskWith (fun provider -> provider <> 9L) disk
    MachinePins.refresh beside.State [| guest |]
    accepted "session add beside 32 stale pins" (beside.Pins.Add guest) |> ignore

    // Only a successful save drops a stale pin, and only as many as needed.
    let b = bootDisk disk
    MachinePins.refresh b.State [| notes |]
    disk.FailWrite.Value <- true
    refused "failed save at capacity" (b.Pins.Add notes)
    disk.FailWrite.Value <- false
    equal "a failed save drops nothing" true (b.Pins.Contains (nonce 68))
    accepted "add at capacity" (b.Pins.Add notes) |> ignore
    equal "one stale pin made room" (false, true) (b.Pins.Contains (nonce 68), b.Pins.Contains (nonce 69))

    // Long selectors fill the block before the pin limit is reached.
    let text = String.replicate 256 "x"
    let big i = pin (200L + int64 i) text 1L text (sprintf "Big %d" i)
    let filled = bootDisk (newDisk ())
    for i = 0 to 19 do
        MachinePins.refresh filled.State [| big i |]
        accepted (sprintf "big %d" i) (filled.Pins.Add (big i)) |> ignore

    // Durable and session pins share the launcher's limit.
    let left = Array.init 20 (fun i -> pin 7L "vm" 1L (string i) (sprintf "L%d" i))
    let right = Array.init 20 (fun i -> pin 9L "vm" 1L (string i) (sprintf "R%d" i))
    let shared = bootDiskWith onlySeven (newDisk ())
    MachinePins.refresh shared.State (Array.append left right)
    for item in left do accepted "left" (shared.Pins.Add item) |> ignore
    for i = 0 to 11 do accepted "right" (shared.Pins.Add right.[i]) |> ignore
    refused "one item too many" (shared.Pins.Add right.[12])
    equal "shared limit" 32 shared.Items.Count

// ---- Corruption and I/O errors ----------------------------------------------

let corruption () =
    let disk = newDisk ()
    let first = bootDisk disk
    MachinePins.refresh first.State [| notes; paint |]
    accepted "add" (first.Pins.Add notes) |> ignore
    let good = readPins (mountDisk disk)
    // Magic, version, size, count, an entry, padding and the checksum.
    for at in [ 0; 4; 8; 12; 20; 3000; 4095 ] do
        let bad = Array.copy good
        bad.[at] <- bad.[at] ^^^ 0x40uy
        writePins (mountDisk disk) bad
        let b = bootDisk disk
        MachinePins.refresh b.State [| notes; paint |]
        equal (sprintf "corrupt byte %d" at) 0 b.Items.Count
        refused "add over corruption" (b.Pins.Add paint)
        refused "remove over corruption" (b.Pins.Remove notes)
        equal "corruption is not overwritten" true (readPins (mountDisk disk) = bad)
    writePins (mountDisk disk) good
    let b = bootDisk disk
    MachinePins.refresh b.State [| notes; paint |]
    equal "the good block is restored" 1 b.Items.Count
    // A crash between provisioning and the first write leaves zeros.
    writePins (mountDisk disk) (Array.zeroCreate BlockLease.BlockSize)
    let blank = bootDisk disk
    MachinePins.refresh blank.State [| notes; paint |]
    equal "a blank block has no pins" 0 blank.Items.Count
    accepted "add to a blank block" (blank.Pins.Add paint) |> ignore

let ioErrors () =
    let disk = newDisk ()
    let b = bootDisk disk
    MachinePins.refresh b.State [| notes; paint |]
    accepted "add" (b.Pins.Add notes) |> ignore
    let id = idOf b "Notes [A]"
    for (name, fault) in [ "write", disk.FailWrite; "flush", disk.FailFlush ] do
        b.Log.Clear()
        fault.Value <- true
        refused (name + " failure on add") (b.Pins.Add paint)
        refused (name + " failure on remove") (b.Pins.Remove notes)
        fault.Value <- false
        equal (name + " failure keeps the pins") (true, false) (b.Pins.Contains notes, b.Pins.Contains paint)
        equal (name + " failure keeps the items") [ id ] (List.ofSeq b.Items.Keys)
        equal (name + " failure logs nothing") 0 b.Log.Count
    equal "still launches" (true, [ "7/vm-a/1/notes" ]) (openedBy (fun () -> MachinePins.activate b.State id))
    accepted "add after the faults" (b.Pins.Add paint) |> ignore

    let catalog = mountDisk disk
    disk.FailRead.Value <- true
    let unread = boot (Some catalog)
    disk.FailRead.Value <- false
    MachinePins.refresh unread.State [| notes; paint |]
    equal "unreadable pins" 0 unread.Items.Count
    refused "add over unread pins" (unread.Pins.Add notes)
    let last = bootDisk disk
    MachinePins.refresh last.State [| notes; paint |]
    equal "both pins survive" 2 last.Items.Count

durable ()
matching ()
sameNames ()
forgery ()
lifetime ()
limits ()
mixed ()
policyChange ()
sessionWithoutDisk ()
longIdentity ()
staleSelectors ()
corruption ()
ioErrors ()
printfn "PASS: machine pins (%d checks)" checks
