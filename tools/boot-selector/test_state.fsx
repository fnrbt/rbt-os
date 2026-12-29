// A/B boot state records: torn writes, trial boots, replay and malformed input.
// Run: dotnet fsi --exec tools/boot-selector/test_state.fsx
#load "../../lib/storage/BootState.fs"

open System
open System.Security.Cryptography
open BootState

let mutable checks = 0

let check (name: string) (cond: bool) =
    checks <- checks + 1
    if not cond then failwithf "FAIL: %s" name

let ok (name: string) (result: State option) : State =
    checks <- checks + 1
    match result with
    | Some state -> state
    | None -> failwithf "FAIL: %s: refused" name

let refused (name: string) (result: State option) = check (name + ": accepted") result.IsNone

// F# compares records and arrays structurally.
let same (name: string) (want: State) (got: State option) =
    checks <- checks + 1
    if got <> Some want then failwithf "FAIL: %s: wanted %A, got %A" name want got

let hashOf (seed: int) : byte[] = Array.init 32 (fun i -> byte (1 + (seed * 37 + i * 11) % 255))

let img (generation: int64) : Image =
    { Generation = generation
      Length = 1000 + int (generation % 1000L)
      Digest = hashOf (int (generation % 1000L))
      Closure = hashOf (500 + int (generation % 1000L)) }

let zeros () : byte[] = Array.zeroCreate<byte> 32
let none : Image = { Generation = 0L; Length = 0; Digest = zeros (); Closure = zeros () }
let blank : byte[] = Array.zeroCreate<byte> 512
let bootstrap : Image = { img 1L with Closure = zeros () }

let record (name: string) (state: State) : byte[] =
    let bytes = encode state
    check (name + ": encodes to one sector") (bytes.Length = 512)
    bytes

/// choose, with `mine` where `state` belongs and `theirs` in the other sector.
let chooseAt (state: State) (mine: byte[]) (theirs: byte[]) : State option =
    if sector state = 0L then choose mine theirs else choose theirs mine

// ---- Fixed placement --------------------------------------------------------

let mib = 2048L

for name, start, count, startMiB, countMiB in
    [ "ESP", EspStart, EspSectors, 1L, 64L
      "RBT-BOOT", BootStart, BootSectors, 65L, 1L
      "RBT-A", ImageAStart, ImageSectors, 66L, 256L
      "RBT-B", ImageBStart, ImageSectors, 322L, 256L
      "FSCPKG-BLOCKS", PackagesStart, PackagesSectors, 578L, 64L
      "FSCAPP-BLOCKS", AppsStart, AppsSectors, 642L, 256L
      "FSCPKG-BLOCKS-B", PackagesBStart, PackagesSectors, 898L, 64L
      "legacy FSCAPP-BLOCKS", AppsStart, LegacyAppsSectors, 642L, 16L
      "legacy FSCPKG-BLOCKS-B", LegacyPackagesBStart, PackagesSectors, 658L, 64L ] do
    check (name + " start") (start = startMiB * mib)
    check (name + " size") (count = countMiB * mib)

for name, disk, diskMiB, apps, packagesB in
    [ "disk", DiskSectors, 963L, AppsSectors, PackagesBStart
      "legacy disk", LegacyDiskSectors, 723L, LegacyAppsSectors, LegacyPackagesBStart ] do
    check (name + " size") (disk = diskMiB * mib)
    check (name + " pools are adjacent") (AppsStart + apps = packagesB)
    check (name + " has room for backup GPT") (packagesB + PackagesSectors = disk - mib)
check "largest image fills its slot" (int64 MaxImageBytes = ImageSectors * int64 SectorBytes)

// ---- Transition chains ------------------------------------------------------

let s1 = ok "initial" (initial bootstrap)
let s2 = ok "stage 2" (stage s1 (img 2L))
let s3 = ok "consume 2" (consume s2)
let s4 = ok "confirm 2" (confirm s3)

check "initial" (s1 = { Sequence = 1L; HighWater = 1L; Good = 0; Phase = 0; A = bootstrap; B = none })
check "stage" (s2 = { s1 with Sequence = 2L; HighWater = 2L; Phase = 1; B = img 2L })
check "consume" (s3 = { s2 with Sequence = 3L; Phase = 2 })
check "confirm" (s4 = { s3 with Sequence = 4L; Phase = 0; Good = 1 })

let c5 = ok "clear" (clearInactive s4)
let c6 = ok "stage 3 in A" (stage c5 (img 3L))
let c7 = ok "consume 3" (consume c6)
let c8 = ok "reject 3" (reject c7)

check "clear" (c5 = { s4 with Sequence = 5L; A = none })
check "stage into A" (c6 = { c5 with Sequence = 6L; HighWater = 3L; Phase = 1; A = img 3L })
check "reject" (c8 = { c7 with Sequence = 8L; Phase = 0; A = none })
refused "nothing left to roll back to" (rollback c8)
refused "rejected generation replayed" (stage c8 (img 3L))

let r5 = ok "rollback" (rollback s4)
let r6 = ok "consume rollback" (consume r5)
let r7 = ok "confirm rollback" (confirm r6)
let x7 = ok "reject rollback" (reject r6)

check "rollback" (r5 = { s4 with Sequence = 5L; Phase = 1 })
check "rollback confirmed" (r7 = { r6 with Sequence = 7L; Phase = 0; Good = 0 })
check "rollback rejected" (x7 = { r6 with Sequence = 7L; Phase = 0; A = none })
refused "replay after rollback" (stage r7 (img 2L))
refused "older than high-water" (stage r7 (img 1L))
check "newer after rollback" ((ok "stage 3" (stage r7 (img 3L))).HighWater = 3L)
check "stage replaces a retained image" ((ok "stage over" (stage s4 (img 3L))).A = img 3L)

check "slot A" (image s4 0 = bootstrap)
check "slot B" (image s4 1 = img 2L)
check "no such slot" (image s4 2 = none && image s4 -1 = none)

// Every operation is refused outside its own phase.
for name, state in [ "stable", s4; "pending", s2; "tried", s3 ] do
    let allowed (op: string) (phase: int) (result: State option) =
        check (sprintf "%s while %s" op name) (result.IsSome = (state.Phase = phase))
    allowed "clearInactive" 0 (clearInactive state)
    allowed "stage" 0 (stage state (img 9L))
    allowed "rollback" 0 (rollback state)
    allowed "consume" 1 (consume state)
    allowed "reject" 2 (reject state)
    allowed "confirm" 2 (confirm state)

// ---- Torn writes ------------------------------------------------------------

let chains : State list list =
    [ [ s1; s2; s3; s4; c5; c6; c7; c8 ]
      [ s3; s4; r5; r6; r7 ]
      [ r5; r6; x7 ] ]

/// Write `next` over `under` while `current` sits in the other sector. The torn
/// record must never be believed, and `current` must survive every tear.
let tear (name: string) (current: State option) (next: State) (under: byte[]) =
    let fresh = record name next
    let safe = match current with Some state -> record name state | None -> blank
    for cut in 0 .. 512 do
        let prefix = Array.append (Array.sub fresh 0 cut) (Array.sub under cut (512 - cut))
        let suffix = Array.append (Array.sub under 0 cut) (Array.sub fresh cut (512 - cut))
        for torn in [ prefix; suffix ] do
            let want = if torn = fresh then Some next else current
            checks <- checks + 1
            if chooseAt next torn safe <> want then
                failwithf "FAIL: %s: torn at byte %d" name cut

tear "first write" None s1 blank

for chain in chains do
    let states = List.toArray chain
    for i in 1 .. states.Length - 1 do
        let name = sprintf "sequence %d" states.[i].Sequence
        check (name + " alternates sectors") (sector states.[i] <> sector states.[i - 1])
        tear name (Some states.[i - 1]) states.[i] blank
        tear name (Some states.[i - 1]) states.[i] (Array.create 512 0xFFuy)
        if i >= 2 then
            tear name (Some states.[i - 1]) states.[i] (record name states.[i - 2])

// ---- Reboots on a simulated disk --------------------------------------------

let disk : byte[] = Array.zeroCreate<byte> (16 * 512)
let load () = choose (Array.sub disk 0 512) (Array.sub disk (8 * 512) 512)

let save (state: State) =
    Array.blit (record "save" state) 0 disk (int (sector state) * 512) 512
    same "reload" state (load ())

let change (name: string) (step: State -> State option) =
    save (ok name (step (ok (name + ": load") (load ()))))

/// What a selector does at power-on; returns the generation it starts.
let boot () : int64 =
    let state = ok "boot" (load ())
    if state.Phase = PhasePending then
        change "boot: consume" consume
        (image state (1 - state.Good)).Generation
    else
        if state.Phase = PhaseTried then change "boot: reject" reject
        (image state state.Good).Generation

check "blank disk" (load ()).IsNone
save s1
check "bootstrap boots" (boot () = 1L)
change "stage 2" (fun s -> stage s (img 2L))
check "trial boots once" (boot () = 2L)
check "unconfirmed trial falls back" (boot () = 1L)
check "fallback is stable" (boot () = 1L)
check "failed trial is gone" ((ok "load" (load ())).B = none)
refused "failed release replayed" (stage (ok "load" (load ())) (img 2L))
change "stage 3" (fun s -> stage s (img 3L))
check "second trial" (boot () = 3L)
change "confirm 3" confirm
check "confirmed image sticks" (boot () = 3L && boot () = 3L)
change "rollback" rollback
check "rollback trial" (boot () = 1L)
check "unconfirmed rollback falls back" (boot () = 3L)
check "high-water survives" ((ok "load" (load ())).HighWater = 3L)

// ---- Damaged and malformed records ------------------------------------------

let good4 = record "s4" s4

for i in 0 .. 511 do
    for bit in 0 .. 7 do
        let bad = Array.copy good4
        bad.[i] <- bad.[i] ^^^ (1uy <<< bit)
        checks <- checks + 1
        if (chooseAt s4 bad blank).IsSome then failwithf "FAIL: flipped bit %d of byte %d accepted" bit i
        if i % 16 = 0 then same "flipped bit falls back" s3 (chooseAt s4 bad (record "s3" s3))

/// Edit a record and give it a correct hash, so only validation can refuse it.
let forge (state: State) (edit: byte[] -> unit) : byte[] =
    let bytes = Array.copy (record "forge" state)
    edit bytes
    Array.blit (SHA256.HashData(Array.sub bytes 0 480)) 0 bytes 480 32
    bytes

let put (offset: int) (value: int64) (bytes: byte[]) =
    for i in 0 .. 7 do
        bytes.[offset + i] <- byte ((value >>> (8 * i)) &&& 0xFFL)

let clear (offset: int) (count: int) (bytes: byte[]) = Array.fill bytes offset count 0uy

let malformed (name: string) (state: State) (edit: byte[] -> unit) =
    let bytes = forge state edit
    refused (name + " in sector 0") (choose bytes blank)
    refused (name + " in sector 8") (choose blank bytes)

same "forge without edits" s4 (chooseAt s4 (forge s4 ignore) blank)

for i in Seq.append (seq { 26 .. 31 }) (seq { 192 .. 479 }) do
    malformed (sprintf "padding byte %d" i) s4 (fun b -> b.[i] <- 1uy)
for i in 0 .. 7 do
    malformed (sprintf "magic byte %d" i) s4 (fun b -> b.[i] <- b.[i] ^^^ 1uy)

for value in [ 0L; -1L; Int64.MinValue ] do
    malformed (sprintf "sequence %d" value) s4 (put 8 value)
    malformed (sprintf "high-water %d" value) s4 (put 16 value)
malformed "high-water below an image" s4 (put 16 1L)
malformed "good slot 2" s4 (fun b -> b.[24] <- 2uy)
malformed "phase 3" s4 (fun b -> b.[25] <- 3uy)

// s4 holds generation 1 in A (inactive) and 2 in B (good).
for name, slot in [ "A", 32; "B", 112 ] do
    malformed (name + " negative generation") s4 (put slot -1L)
    malformed (name + " generation 0 but not empty") s4 (put slot 0L)
    malformed (name + " length 0") s4 (put (slot + 8) 0L)
    malformed (name + " negative length") s4 (put (slot + 8) -1L)
    malformed (name + " oversized") s4 (put (slot + 8) (int64 MaxImageBytes + 1L))
    malformed (name + " length over 32 bits") s4 (put (slot + 8) 0x100000001L)
    malformed (name + " zero digest") s4 (clear (slot + 16) 32)
malformed "generations equal" s4 (put 32 2L)
malformed "zero closure after bootstrap" s4 (clear (112 + 48) 32)
malformed "good slot absent" s4 (clear 112 80)
malformed "pending without a trial" s2 (clear 112 80)
malformed "tried without a trial" s3 (clear 112 80)

for i in 0 .. 79 do
    malformed (sprintf "absent slot byte %d" i) s1 (fun b -> b.[112 + i] <- 1uy)

// Valid records in the wrong sector, or replayed from an older state.
for state in [ s1; s2; s3; s4 ] do
    let bytes = record "parity" state
    refused "wrong parity" (if sector state = 0L then choose blank bytes else choose bytes blank)
same "older record loses" s4 (choose (record "s1" s1) good4)
same "newer record wins" c5 (choose (record "c5" c5) good4)

for name, bytes in
    [ "null", null
      "empty", [||]
      "short", Array.sub good4 0 511
      "long", Array.append good4 [| 0uy |] ] do
    refused (name + " sectors") (choose bytes bytes)
    same (name + " beside a good record") s4 (choose bytes good4)

// ---- Limits and invalid inputs ----------------------------------------------

for length in [ 1; MaxImageBytes ] do
    let state = ok "length limit" (initial { bootstrap with Length = length })
    same "length limit round trip" state (choose (record "length" state) blank)

let badImages : (string * Image) list =
    [ "generation 0", { img 5L with Generation = 0L }
      "negative generation", { img 5L with Generation = -5L }
      "absent", none
      "length 0", { img 5L with Length = 0 }
      "negative length", { img 5L with Length = -1 }
      "oversized", { img 5L with Length = MaxImageBytes + 1 }
      "zero digest", { img 5L with Digest = zeros () }
      "null digest", { img 5L with Digest = null }
      "short digest", { img 5L with Digest = Array.create 31 1uy }
      "long digest", { img 5L with Digest = Array.create 33 1uy }
      "zero closure", { img 5L with Closure = zeros () }
      "null closure", { img 5L with Closure = null }
      "short closure", { img 5L with Closure = Array.create 31 1uy } ]

// High enough that only the image itself can make the state invalid.
let roomy = { s4 with HighWater = 9L }
check "valid good image encodes" ((encode { roomy with B = img 5L }).Length = 512)

for name, bad in badImages do
    refused ("initial " + name) (initial bad)
    refused ("stage " + name) (stage s4 bad)
    check ("encode " + name) ((encode { roomy with B = bad }).Length = 0)

let everyStep (state: State) : State option list =
    [ stage state (img Int64.MaxValue); clearInactive state; rollback state
      consume state; reject state; confirm state ]

for phase in 0 .. 2 do
    let from = { s4 with Phase = phase }
    let invalid : (string * State) list =
        [ "sequence 0", { from with Sequence = 0L }
          "negative sequence", { from with Sequence = -1L }
          "high-water 0", { from with HighWater = 0L }
          "low high-water", { from with HighWater = 1L }
          "good 2", { from with Good = 2 }
          "good -1", { from with Good = -1 }
          "good absent", { from with B = none }
          "equal generations", { from with A = img 2L } ]
    for name, state in invalid do
        check (name + ": encoded") ((encode state).Length = 0)
        for result in everyStep state do refused name result

    // The last sequence number is readable, but nothing may follow it.
    let last = { from with Sequence = Int64.MaxValue }
    same "last sequence" last (choose (record "last" last) blank)
    for result in everyStep last do refused "sequence wrap" result
    let before = { from with Sequence = Int64.MaxValue - 1L }
    check "step to the last sequence" (everyStep before |> List.exists Option.isSome)

for phase in [ -1; 3 ] do
    let state = { s4 with Phase = phase }
    check "bad phase encoded" ((encode state).Length = 0)
    for result in everyStep state do refused "bad phase" result

let top = ok "last generation" (stage s4 (img Int64.MaxValue))
let settled = ok "reject last" (reject (ok "consume last" (consume top)))
refused "generation wrap" (stage settled (img Int64.MinValue))
refused "last generation replayed" (stage settled (img Int64.MaxValue))

// A caller's later writes to its own arrays must not reach a state.
let mine = img 7L
let held = ok "stage 7" (stage s4 mine)
mine.Digest.[0] <- mine.Digest.[0] ^^^ 0xFFuy
mine.Closure.[0] <- mine.Closure.[0] ^^^ 0xFFuy
check "hashes are copied" (held.A = img 7L)

printfn "boot state: %d checks passed" checks
