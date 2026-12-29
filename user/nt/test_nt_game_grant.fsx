// Run: dotnet fsi --define:HOST_TEST --exec user/nt/test_nt_game_grant.fsx
//
// Drives the validation, hashing and disk composition of NtGameGrant, all of which
// the OS runs too, over real NtBranches leases on a RAM disk. Only the raw partition
// is a stand-in: sparse sectors in memory, which can fail and which record each load.
// The last test hashes its installation twice: 13 MiB, or 13 GiB with
// --define:FULL_GAME_TEST or FULL_GAME_TEST=1 in the environment.
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/block_tree.fs" "../../lib/storage/VfsScope.fs" "../../lib/storage/CowFs.fs"
#load "../../services/storage/block_lease.fs" "../../services/storage/block_pool.fs" "../packages/app_runner.fs"
#load "NtProfile.fs" "NtFileNames.fs" "NtFileService.fs" "NtFileVolume.fs" "NtBranches.fs" "NtGameGrant.fs"

open System
open System.Collections.Generic
open System.Security.Cryptography
open System.Text

let equal what expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" what expected actual

let sameBytes what (expected: byte[]) (actual: byte[]) =
    equal (what + " length") expected.Length actual.Length
    match Seq.tryFindIndex id (Seq.map2 (<>) expected actual) with
    | Some i -> failwithf "%s: byte %d is %d, expected %d" what i actual.[i] expected.[i]
    | None -> ()

let good what (result: Result<'a, string>) : 'a =
    match result with
    | Ok value -> value
    | Error e -> failwithf "%s: %s" what e

let refused what (result: Result<'a, string>) =
    match result with
    | Ok _ -> failwithf "%s: unexpectedly succeeded" what
    | Error _ -> ()

let refusedWith what (expected: string) (result: Result<'a, string>) =
    match result with
    | Ok _ -> failwithf "%s: unexpectedly succeeded" what
    | Error e -> equal what expected e

let run name test =
    test ()
    printfn "%s PASS" name

let ascii (text: string) = Encoding.ASCII.GetBytes text
let zeros (size: int) : byte[] = Array.zeroCreate size

/// Differs between any two sectors: the number itself comes first.
let content (sector: int64) =
    let data = Array.init 512 (fun i -> byte (1 + (int (sector % 255L) * 37 + i * 31) % 255))
    BitConverter.GetBytes(sector + 1L).CopyTo(data, 0)
    data

// ---- Installations ----

/// As volume_header in scripts/nt_game_media.py.
let header (kind: uint32) (slots: uint32) (total: uint32) (data: uint32) (flags: uint32) =
    let bytes = zeros 512
    (ascii "RBTGAME1").CopyTo(bytes, 0)
    [ kind; slots; total; data; flags ]
    |> List.iteri (fun i word -> BitConverter.GetBytes(word).CopyTo(bytes, 8 + 4 * i))
    bytes

/// A partition of zeros, but for the sectors put there.
type Media(blocks: int64) =
    let stored = Dictionary<int64, byte[]>()
    let window = zeros (NtGameGrant.WindowSectors * 512)
    let mutable hash : IncrementalHash = null
    member val BlockBytes = 512 with get, set
    member val Loads = ResizeArray<struct (int64 * int)>() with get
    member val Closes = 0 with get, set
    member val Opens = 0 with get, set
    /// Loads which include this sector fail, after changing the window.
    member val Broken = -1L with get, set
    member val Hashes = true with get, set
    member val Finishes = true with get, set
    member val OnLoad : unit -> unit = ignore with get, set

    member _.Put(sector: int64, data: byte[]) = stored.[sector] <- data
    member _.At(sector: int64) =
        let mutable data : byte[] = null
        if stored.TryGetValue(sector, &data) then data else zeros 512

    /// Computed in another way than hashInstall does.
    member _.Digest(total: int64) =
        use sha = IncrementalHash.CreateHash HashAlgorithmName.SHA256
        let blank = zeros (1024 * 1024)
        let skip (count: int64) =
            let mutable left = count * 512L
            while left > 0L do
                let part = int (min left (int64 blank.Length))
                sha.AppendData(blank, 0, part)
                left <- left - int64 part
        let mutable next = 0L
        for sector in stored.Keys |> Seq.filter (fun at -> at < total) |> Seq.sort |> Seq.toArray do
            skip (sector - next)
            sha.AppendData(stored.[sector])
            next <- sector + 1L
        skip (total - next)
        Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant()

    member this.Source : NtGameGrant.Source =
        this.Opens <- this.Opens + 1
        let usable what = if this.Closes >= this.Opens then failwithf "%s after close" what
        { Blocks = blocks
          BlockBytes = this.BlockBytes
          Load = fun sector count ->
              usable "load"
              if count < 1 || count > NtGameGrant.WindowSectors || sector < 0L || sector + int64 count > blocks then
                  failwithf "load of %d sectors at %d" count sector
              this.Loads.Add(struct (sector, count))
              let react = this.OnLoad
              react ()
              if this.Broken >= sector && this.Broken < sector + int64 count then
                  Array.Fill(window, 0xEEuy)
                  false
              else
                  Array.Clear(window, 0, count * 512)
                  let mutable data : byte[] = null
                  for i = 0 to count - 1 do
                      if stored.TryGetValue(sector + int64 i, &data) then Array.blit data 0 window (i * 512) 512
                  true
          Copy = fun index data ->
              usable "copy"
              Array.blit window (index * 512) data 0 data.Length
          StartHash = fun () ->
              if this.Hashes then hash <- IncrementalHash.CreateHash HashAlgorithmName.SHA256
              this.Hashes
          AddHash = fun count -> hash.AppendData(window, 0, count)
          FinishHash = fun () ->
              if this.Finishes then Some (Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()) else None
          Close = fun () -> this.Closes <- this.Closes + 1 }

/// total sectors of installation, then other data up to the end of the partition.
let installation (total: int64) (capacity: int64) =
    let media = Media capacity
    media.Put(0L, header 0u 3u (uint32 total) 4u 1u)
    for sector in 1L .. capacity - 1L do media.Put(sector, content sector)
    media

let medium = String('a', 64)
let app = "nt:game"

let planFor install =
    match NtGameGrant.plan (ascii app) (ascii medium) (ascii install) "FSCVM-game" [| "FSCVM-other" |] with
    | Some plan -> plan
    | None -> failwith "valid plan refused"

let openMedia (media: Media) total =
    NtGameGrant.openGrant (planFor (media.Digest total)) (Some medium) (fun () -> Some media.Source)

// ---- Machines ----

let sectors = 40000L
let installAt = sectors + NtGameGrant.ProfileSectors
let always () = true

let newStore () =
    match BlockPool.formatAndOpen (BlockLease.createRamBackend 4096) 8 with
    | BlockPool.Ok pool -> NtBranches.openStore pool 1024 |> good "open store"
    | BlockPool.Err e -> failwithf "format pool: %A" e

let create store name = NtBranches.create store name |> good ("create " + name)

let launchWhile alive store name selected =
    NtGameGrant.attach selected (fun appId size -> NtBranches.acquire store name appId size alive) app sectors

let launch store name grant = launchWhile always store name (Ok grant) |> good ("launch " + name)

let expect what (lease: NtBranches.Lease) sector (expected: byte[]) =
    // Start dirty, so a read that leaves the buffer alone cannot pass as zeros.
    let data = Array.create 512 0xEEuy
    equal (what + " read") (Ok ()) (lease.Disk.Read sector data)
    sameBytes what expected data

let write (lease: NtBranches.Lease) sector data =
    equal (sprintf "write sector %d" sector) (Ok ()) (lease.Disk.Write sector data)

let dead what (lease: NtBranches.Lease) =
    equal (what + " live") false (lease.Live ())
    equal (what + " device live") false (lease.Disk.IsLive ())
    for sector in [ 0L; sectors; installAt ] do
        let data = Array.create 512 0xEEuy
        equal (what + " read") (Error BlockClient.Revoked) (lease.Disk.Read sector data)
        sameBytes (what + " buffer") (Array.create 512 0xEEuy) data
        equal (what + " write") (Error BlockClient.Revoked) (lease.Disk.Write sector data)
    equal (what + " flush") (Error BlockClient.Revoked) (lease.Disk.Flush ())

// ---- Tests ----

run "plan" (fun () ->
    let install = String('0', 64)
    let make (app: string) (media: string) (install: string) label exclusions =
        NtGameGrant.plan (ascii app) (ascii media) (ascii install) label exclusions
    let accepted what plan = if Option.isNone plan then failwithf "%s refused" what
    let denied what plan = if Option.isSome plan then failwithf "%s accepted" what
    let label = "FSCVM-game"

    accepted "plain" (make app medium install label [||])
    accepted "longest names" (make ("nt:" + String('x', 63)) medium install ("FSCVM-" + String('g', 30)) [| "FSCVM-a"; "b" |])
    for bad in [ ""; "nt:"; "game"; "NT:game"; "nt:ga me"; "nt:game\n"; "nt:game\000"; " nt:game"; "nt:" + String('x', 64) ] do
        denied (sprintf "app %A" bad) (make bad medium install label [||])
    for bad in [ ""; String('a', 63); String('a', 65); String('A', 64); String('a', 63) + "g"
                 String('a', 63) + "\n"; medium + "\n"; "0x" + String('a', 62) ] do
        denied (sprintf "medium %A" bad) (make app bad install label [||])
        denied (sprintf "install %A" bad) (make app medium bad label [||])
    for bad in [ ""; "FSCVM-"; "FSCVM"; "fscvm-game"; "FSCROOT-JFS"; "FSCVM-" + String('g', 31) ] do
        denied (sprintf "label %A" bad) (make app medium install bad [||])
    denied "excluded" (make app medium install label [| "FSCVM-other"; label |])
    denied "invalid exclusion" (make app medium install label [| "" |])

    let plan = planFor install
    equal "selects its app" true (NtGameGrant.selects plan app)
    for other in [ "nt:gam"; "nt:game2"; "nt:Game"; "game"; "" ] do
        equal (sprintf "selects %A" other) false (NtGameGrant.selects plan other))

run "header" (fun () ->
    let size bytes capacity = NtGameGrant.installSectors bytes capacity
    let limit = 0x7fffffffL - NtGameGrant.ProfileSectors
    equal "whole partition" (Some 100L) (size (header 0u 3u 100u 4u 0u) 100L)
    equal "padded, with log" (Some 100L) (size (header 0u 3u 100u 4u 1u) 101L)
    equal "empty" (Some 1L) (size (header 0u 0u 1u 1u 0u) 1L)
    equal "most slots" (Some 131073L) (size (header 0u 131072u 131073u 131073u 0u) 131073L)
    equal "largest" (Some limit) (size (header 0u 3u (uint32 limit) 4u 0u) Int64.MaxValue)
    // Sizes in bytes, and capacities in sectors, that do not fit in 32 bits.
    let large = 13L * 1024L * 1024L * 1024L / 512L
    equal "13 GiB" (Some large) (size (header 0u 3u (uint32 large) 4u 0u) large)
    equal "13 GiB truncated" None (size (header 0u 3u (uint32 large) 4u 0u) (large - 1L))
    equal "capacity above 32 bits" (Some 100L) (size (header 0u 3u 100u 4u 0u) 0x100000001L)

    let bad what bytes capacity = equal what None (size bytes capacity)
    bad "truncated" (header 0u 3u 100u 4u 0u) 99L
    bad "no partition" (header 0u 0u 1u 1u 0u) 0L
    bad "too large" (header 0u 3u (uint32 limit + 1u) 4u 0u) Int64.MaxValue
    // Must not turn negative.
    bad "top bit" (header 0u 3u 0x80000000u 4u 0u) Int64.MaxValue
    bad "all bits" (header 0u 0xffffffffu 0xffffffffu 0u 0u) Int64.MaxValue
    bad "profile" (header 1u 1024u 262144u 1025u 0u) 262144L
    bad "too many slots" (header 0u 131073u 200000u 131074u 0u) 200000L
    bad "wrong data start" (header 0u 3u 100u 5u 0u) 100L
    bad "slots past the end" (header 0u 3u 3u 4u 0u) 100L
    bad "unknown policy" (header 0u 3u 100u 4u 2u) 100L
    bad "blank" (zeros 512) 100L
    for length in [ 0; 28; 511; 513 ] do
        bad (sprintf "%d bytes" length) (Array.append (header 0u 3u 100u 4u 0u) (zeros 1) |> Array.truncate length) 100L
    for at in Seq.append [ 0 .. 7 ] [ 28 .. 511 ] do
        let bytes = header 0u 3u 100u 4u 0u
        bytes.[at] <- bytes.[at] ^^^ 0x20uy
        bad (sprintf "byte %d" at) bytes 100L)

run "verification" (fun () ->
    let total = 1000L
    let media = installation total 1200L
    let install = media.Digest total
    let grant = openMedia media total |> good "open"
    equal "identity" (medium + "+" + install) (NtGameGrant.identity grant)
    // The header alone, then the exact installation once, in order. Never the padding.
    let struct (first, count) = media.Loads.[0]
    equal "header load" (0L, 1) (first, count)
    let mutable next = 0L
    for i in 1 .. media.Loads.Count - 1 do
        let struct (sector, count) = media.Loads.[i]
        equal "contiguous" next sector
        next <- sector + int64 count
    equal "hashed" total next
    equal "loads" (1 + 4) media.Loads.Count
    equal "still open" 0 media.Closes
    NtGameGrant.close grant
    NtGameGrant.close grant
    equal "closed once" 1 media.Closes

    // The padding is no part of the identity.
    let other = installation total 1200L
    other.Put(total, content 5L)
    openMedia other total |> good "other padding" |> NtGameGrant.close
    equal "same digest" install (other.Digest total)

    let never () : NtGameGrant.Source option = failwith "opened for another medium"
    refused "no medium" (NtGameGrant.openGrant (planFor install) None never)
    refused "another medium" (NtGameGrant.openGrant (planFor install) (Some (String('b', 64))) never)
    refused "no partition" (NtGameGrant.openGrant (planFor install) (Some medium) (fun () -> None))

    let fails what (change: Media -> unit) =
        let media = installation total 1200L
        change media
        refused what (NtGameGrant.openGrant (planFor install) (Some medium) (fun () -> Some media.Source))
        equal (what + " closes") 1 media.Closes
        media
    fails "4 KiB sectors" (fun media -> media.BlockBytes <- 4096) |> ignore
    fails "header unreadable" (fun media -> media.Broken <- 0L) |> ignore
    fails "first sector unreadable" (fun media -> media.Broken <- 1L) |> ignore
    fails "last sector unreadable" (fun media -> media.Broken <- total - 1L) |> ignore
    fails "no hash" (fun media -> media.Hashes <- false) |> ignore
    fails "no digest" (fun media -> media.Finishes <- false) |> ignore
    let blank = fails "no installation" (fun media -> media.Put(0L, zeros 512))
    equal "only the header was read" 1 blank.Loads.Count
    for sector in [ 1L; 255L; 256L; total - 1L ] do
        fails (sprintf "changed sector %d" sector) (fun media ->
            let data = content sector
            data.[511] <- data.[511] ^^^ 1uy
            media.Put(sector, data)) |> ignore
    // A valid header, but for another size.
    fails "shorter" (fun media -> media.Put(0L, header 0u 3u (uint32 total - 1u) 4u 1u)) |> ignore
    fails "longer" (fun media -> media.Put(0L, header 0u 3u (uint32 total + 1u) 4u 1u)) |> ignore

    let short = Media (total - 1L)
    short.Put(0L, media.At 0L)
    refused "truncated" (NtGameGrant.openGrant (planFor install) (Some medium) (fun () -> Some short.Source))
    equal "truncated closes" 1 short.Closes
    let none = Media 0L
    refused "empty" (NtGameGrant.openGrant (planFor install) (Some medium) (fun () -> Some none.Source))
    equal "empty closes" 1 none.Closes)

run "launch disk" (fun () ->
    // Its last window is short, and more data follows it in the partition.
    let total = 1000L
    let media = installation total 1200L
    let grant = openMedia media total |> good "open"
    let store = newStore ()
    create store "m"
    let lease = launch store "m" grant
    let disk = lease.Disk
    let capacity = installAt + total
    equal "capacity" capacity disk.Capacity
    equal "sector size" 512 disk.BlockSize
    equal "writable" true disk.Writable
    equal "live" true (disk.IsLive ())

    expect "own hole" lease (sectors - 1L) (zeros 512)
    write lease 0L (content 70L)
    write lease (sectors - 1L) (content 71L)
    expect "own first" lease 0L (content 70L)
    expect "own last" lease (sectors - 1L) (content 71L)
    let before = media.Loads.Count
    for sector in [ sectors; sectors + 1L; installAt - 1L ] do expect "blank profile" lease sector (zeros 512)
    equal "the profile is not read from the media" before media.Loads.Count
    for sector in [ 0L; 1L; 63L; 64L; 65L; 127L; 128L; 500L; total - 41L; total - 40L; total - 1L; 0L ] do
        expect (sprintf "install %d" sector) lease (installAt + sector) (media.At sector)

    for sector in [ sectors; installAt - 1L; installAt; installAt + 5L; capacity - 1L ] do
        equal (sprintf "write %d" sector) (Error BlockClient.Denied) (disk.Write sector (content 9L))
    expect "profile unchanged" lease sectors (zeros 512)
    expect "install unchanged" lease (installAt + 5L) (content 5L)
    for sector in [ -1L; Int64.MinValue; capacity; Int64.MaxValue ] do
        equal "read out of bounds" (Error BlockClient.OutOfBounds) (disk.Read sector (zeros 512))
        equal "write out of bounds" (Error BlockClient.OutOfBounds) (disk.Write sector (zeros 512))
    for sector in [ 0L; sectors; installAt ] do
        for size in [ 0; 511; 513; 4096 ] do
            equal "read size" (Error BlockClient.InvalidArg) (disk.Read sector (zeros size))
            equal "write size" (Error BlockClient.InvalidArg) (disk.Write sector (zeros size))
        equal "null read" (Error BlockClient.InvalidArg) (disk.Read sector null)
    equal "flush" (Ok ()) (disk.Flush ())

    // A failed load must not leave its window, or an older one, to be served.
    expect "cached" lease (installAt + 1L) (content 1L)
    media.Broken <- 200L
    for attempt in 1 .. 2 do
        equal "broken read" (Error BlockClient.IoError) (disk.Read (installAt + 200L) (zeros 512))
    expect "elsewhere" lease (installAt + 1L) (content 1L)
    media.Broken <- -1L
    expect "readable again" lease (installAt + 200L) (content 200L)

    lease.Release ()
    lease.Release ()
    dead "released" lease
    equal "machine idle" true (NtBranches.idle store "m")
    equal "source stays open" 0 media.Closes
    NtGameGrant.close grant
    NtBranches.close store)

run "shared by machines and copies" (fun () ->
    let total = 1000L
    let media = installation total total
    let grant = openMedia media total |> good "open"
    let store = newStore ()
    create store "base"
    let install = launch store "base" grant
    write install 3L (content 30L)
    install.Release ()
    NtBranches.snapshot store "base" "saved" |> good "snapshot"
    // As a trial run does.
    NtBranches.clone store "saved" "trial" |> good "clone"
    create store "other"

    let leases = [ for name in [ "base"; "trial"; "other" ] -> name, launch store name grant ]
    let before = media.Loads.Count
    for name, lease in leases do expect name lease (installAt + 700L) (content 700L)
    equal "one load for all" (before + 1) media.Loads.Count
    for name, lease in leases do
        expect (name + " start") lease 3L (if name = "other" then zeros 512 else content 30L)
    leases |> List.iteri (fun i (_, lease) -> write lease 3L (content (int64 (40 + i))))
    leases |> List.iteri (fun i (name, lease) -> expect (name + " own data") lease 3L (content (int64 (40 + i))))

    // One launch ending leaves the others alone.
    let _, trial = leases.[1]
    trial.Release ()
    dead "trial" trial
    NtBranches.drop store "trial" |> good "drop trial"
    expect "base goes on" (snd leases.[0]) (installAt + 1L) (content 1L)
    equal "opened once" 1 media.Opens

    // Reopened, as after a restart: the same identity and data. Old disks stay dead.
    let identity = NtGameGrant.identity grant
    NtGameGrant.close grant
    for name, lease in leases do dead (name + " after close") lease
    refused "launch when closed" (launchWhile always store "trial" (Ok grant))
    for _, lease in leases do lease.Release ()
    equal "releases still work" true (NtBranches.idle store "base")
    let again = openMedia media total |> good "reopen"
    equal "same identity" identity (NtGameGrant.identity again)
    let lease = launch store "base" again
    expect "own data kept" lease 3L (content 40L)
    expect "install again" lease (installAt + total - 1L) (content (total - 1L))
    dead "old disk" (snd leases.[0])

    // The order of MachinesNt.create: the store first, then the grant.
    NtBranches.close store
    dead "store closed" lease
    NtGameGrant.close again
    equal "every source closed" 2 media.Closes
    lease.Release ())

run "refused launches" (fun () ->
    let total = 300L
    let media = installation total total
    let grant = openMedia media total |> good "open"
    let store = newStore ()
    create store "m"

    let never (_: string) (_: int64) : Result<NtBranches.Lease, string> = failwith "acquired without a grant"
    refusedWith "unverified" "wrong" (NtGameGrant.attach (Error "wrong") never app sectors)
    refusedWith "acquire's own error" "busy" (NtGameGrant.attach (Ok grant) (fun _ _ -> Error "busy") app sectors)
    refused "no such machine" (launchWhile always store "nothing" (Ok grant))

    // A disk of another size would move the installation. Its lease must not leak.
    let releases = ref 0
    let resized (appId: string) (size: int64) =
        NtBranches.acquire store "m" appId (size + 1L) always
        |> Result.map (fun lease ->
            { lease with
                Release = fun () ->
                    releases.Value <- releases.Value + 1
                    lease.Release () })
    refused "another disk size" (NtGameGrant.attach (Ok grant) resized app sectors)
    equal "released once" 1 releases.Value
    equal "nothing held" true (NtBranches.idle store "m")
    NtGameGrant.close grant
    refused "closed" (NtGameGrant.attach (Ok grant) never app sectors)
    NtBranches.close store)

run "death during a read" (fun () ->
    let total = 300L
    let media = installation total total
    let grant = openMedia media total |> good "open"
    let store = newStore ()
    create store "m"
    let alive = ref true
    let lease = launchWhile (fun () -> alive.Value) store "m" (Ok grant) |> good "launch"
    media.OnLoad <- fun () -> alive.Value <- false
    equal "launch died" (Error BlockClient.Revoked) (lease.Disk.Read (installAt + 1L) (zeros 512))
    dead "dead launch" lease
    media.OnLoad <- ignore
    lease.Release ()

    let next = launch store "m" grant
    expect "next launch" next (installAt + 1L) (content 1L)
    next.Release ()
    NtGameGrant.close grant
    NtBranches.close store)

let fullSize =
#if FULL_GAME_TEST
    true
#else
    Environment.GetEnvironmentVariable "FULL_GAME_TEST" = "1"
#endif

// The same test at both sizes: 13 units, with sectors marked around multiples of 4. In
// GiB, those are where byte offsets outgrow 32 bits.
run (if fullSize then "13 GiB installation" else "13 MiB installation") (fun () ->
    let unitBytes = if fullSize then 1024L * 1024L * 1024L else 1024L * 1024L
    let total = 13L * unitBytes / 512L
    let boundary = 4L * unitBytes / 512L
    let media = Media (total + 2048L)
    media.Put(0L, header 0u 3u (uint32 total) 4u 0u)
    let marked = [ 1L; boundary - 1L; boundary; 2L * boundary + 5L; total - 1L ]
    for sector in marked do media.Put(sector, content sector)
    media.Put(total, content total)

    let plan = planFor (media.Digest total)
    let before = GC.GetAllocatedBytesForCurrentThread()
    let grant = NtGameGrant.openGrant plan (Some medium) (fun () -> Some media.Source) |> good "open"
    // One window, not a copy: the limit is far below the size of either installation.
    let allocated = GC.GetAllocatedBytesForCurrentThread() - before
    if allocated > (if fullSize then 64L else 1L) * 1024L * 1024L then failwithf "%d bytes allocated" allocated
    let hashed = media.Loads |> Seq.skip 1 |> Seq.sumBy (fun (struct (_, count)) -> int64 count)
    equal "whole installation hashed" total hashed

    let store = newStore ()
    create store "a"
    create store "b"
    let a = launch store "a" grant
    let b = launch store "b" grant
    equal "capacity" (installAt + total) a.Disk.Capacity
    let loads = media.Loads.Count
    for sector in marked do
        for lease in [ a; b ] do expect (sprintf "sector %d" sector) lease (installAt + sector) (content sector)
    for sector in [ 2L; boundary - 2L; boundary + 1L; 2L * boundary; total - 2L ] do
        expect (sprintf "hole %d" sector) a (installAt + sector) (zeros 512)
    equal "the padding is unreachable" (Error BlockClient.OutOfBounds) (a.Disk.Read (installAt + total) (zeros 512))
    // Launching and reading cost only the windows in use.
    if media.Loads.Count - loads > 2 * marked.Length then failwithf "%d loads" (media.Loads.Count - loads)
    for i in loads .. media.Loads.Count - 1 do
        let struct (_, count) = media.Loads.[i]
        if count > 64 then failwithf "%d sectors loaded to serve one" count

    a.Release ()
    b.Release ()
    NtBranches.close store
    NtGameGrant.close grant
    equal "closed" 1 media.Closes)

printfn "nt game grant: all PASS"
