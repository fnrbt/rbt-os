module BootState

// A/B boot state: which image is known good, and whether the other is on trial.
//
// Two 512-byte records live at relative sectors 0 (odd sequence) and 8 (even).
// Each update overwrites the older record, so a torn write leaves the current
// one intact. Integers are little-endian; bytes not listed are zero:
//     0  "RBTBOOT1"          8  u64 sequence     16  u64 generation high-water
//    24  u8 good slot       25  u8 phase
//    32  slot A            112  slot B          480  SHA-256 of bytes 0..479
// Slot: u64 generation, u64 length, 32-byte digest, 32-byte closure hash.
// An absent slot is all zero.
//
// The record hash detects torn or damaged records. It does not authenticate them.
//
// Callers must write encode's bytes at `sector` and flush before acting on the
// new state: in particular, persist `consume` before starting a trial image.

// ---- Fixed disk layout: 512-byte logical sectors, 963 MiB in total ----------
// Legacy disks are 723 MiB and differ only in the Legacy* values. The two sets
// must never be mixed: the exact disk size decides which one applies.
// Version 2 (CAS) disks are 2435 MiB. Entries 1-4 and 6 are the same, but entry
// 5 is RBT-STATE and entry 7 is RBT-CAS, one package store shared by both slots.

[<Literal>]
let SectorBytes = 512
[<Literal>]
let DiskSectors = 1972224L
[<Literal>]
let LegacyDiskSectors = 1480704L
[<Literal>]
let CasDiskSectors = 4986880L

// 1: ESP, MiB 1..65
[<Literal>]
let EspStart = 2048L
[<Literal>]
let EspSectors = 131072L

// 2: RBT-BOOT, MiB 65..66
[<Literal>]
let BootStart = 133120L
[<Literal>]
let BootSectors = 2048L

// 3: RBT-A, MiB 66..322
[<Literal>]
let ImageAStart = 135168L
// 4: RBT-B, MiB 322..578
[<Literal>]
let ImageBStart = 659456L
[<Literal>]
let ImageSectors = 524288L

// 5: FSCPKG-BLOCKS, MiB 578..642
[<Literal>]
let PackagesStart = 1183744L
// 7: FSCPKG-BLOCKS-B, MiB 898..962 (legacy 658..722)
[<Literal>]
let PackagesBStart = 1839104L
[<Literal>]
let LegacyPackagesBStart = 1347584L
[<Literal>]
let PackagesSectors = 131072L

// Version 2, 5: RBT-STATE, MiB 578..642
[<Literal>]
let StateStart = 1183744L
[<Literal>]
let StateSectors = 131072L
// Version 2, 7: RBT-CAS, MiB 898..2434
[<Literal>]
let CasStart = 1839104L
[<Literal>]
let CasSectors = 3145728L

// 6: FSCAPP-BLOCKS, MiB 642..898 (legacy 642..658)
[<Literal>]
let AppsStart = 1314816L
[<Literal>]
let AppsSectors = 524288L
[<Literal>]
let LegacyAppsSectors = 32768L

/// Record positions, relative to BootStart.
[<Literal>]
let OddRecordSector = 0L
[<Literal>]
let EvenRecordSector = 8L

[<Literal>]
let MaxImageBytes = 268435456 // 256 MiB
[<Literal>]
let HashBytes = 32

[<Literal>]
let PhaseStable = 0
[<Literal>]
let PhasePending = 1
[<Literal>]
let PhaseTried = 2

[<Literal>]
let private HashedBytes = 480
[<Literal>]
let private SlotAOffset = 32
[<Literal>]
let private SlotBOffset = 112
[<Literal>]
let private SlotsEnd = 192

let private maxInt64 = 9223372036854775807L

type Image =
    { Generation: int64
      Length: int
      Digest: byte[]
      Closure: byte[] }

type State =
    { Sequence: int64
      HighWater: int64
      Good: int    // 0 = A, 1 = B
      Phase: int   // PhaseStable, PhasePending or PhaseTried
      A: Image
      B: Image }

// ---- Bytes ------------------------------------------------------------------

let private allZero (bytes: byte[]) (offset: int) (count: int) : bool =
    let mutable zero = true
    let mutable i = 0
    while zero && i < count do
        if bytes.[offset + i] <> 0uy then zero <- false
        i <- i + 1
    zero

let private copyOut (bytes: byte[]) (offset: int) (count: int) : byte[] =
    let result = Array.zeroCreate<byte> count
    let mutable i = 0
    while i < count do
        result.[i] <- bytes.[offset + i]
        i <- i + 1
    result

let private copyIn (source: byte[]) (target: byte[]) (offset: int) : unit =
    let mutable i = 0
    while i < source.Length do
        target.[offset + i] <- source.[i]
        i <- i + 1

let private getInt64 (bytes: byte[]) (offset: int) : int64 =
    let mutable value = 0L
    let mutable i = 7
    while i >= 0 do
        value <- (value <<< 8) ||| int64 bytes.[offset + i]
        i <- i - 1
    value

let private putInt64 (bytes: byte[]) (offset: int) (value: int64) : unit =
    let mutable i = 0
    while i < 8 do
        bytes.[offset + i] <- byte (int ((value >>> (8 * i)) &&& 0xFFL))
        i <- i + 1

// "RBTBOOT1"
let private magicByte (i: int) : byte =
    match i with
    | 0 -> 0x52uy
    | 1 -> 0x42uy
    | 2 -> 0x54uy
    | 3 -> 0x42uy
    | 4 -> 0x4Fuy
    | 5 -> 0x4Fuy
    | 6 -> 0x54uy
    | _ -> 0x31uy

let private hasMagic (record: byte[]) : bool =
    let mutable same = true
    let mutable i = 0
    while same && i < 8 do
        if record.[i] <> magicByte i then same <- false
        i <- i + 1
    same

#if RBT
let private hexValue (c: char) : int =
    let n = int c
    if n >= 48 && n <= 57 then n - 48
    elif n >= 97 && n <= 102 then n - 87
    else -1

let private decodeHash (hex: string) : byte[] =
    if hex.Length <> HashBytes * 2 then Array.zeroCreate<byte> 0
    else
        let result = Array.zeroCreate<byte> HashBytes
        let mutable good = true
        let mutable i = 0
        while good && i < HashBytes do
            let high = hexValue hex.[i * 2]
            let low = hexValue hex.[i * 2 + 1]
            if high < 0 || low < 0 then good <- false
            else result.[i] <- byte (high * 16 + low)
            i <- i + 1
        if good then result else Array.zeroCreate<byte> 0
#endif

/// SHA-256 of the record's first 480 bytes, or an empty array on hash failure.
let private hashRecord (record: byte[]) : byte[] =
#if RBT
    let hex : string option =
        Sha256Stream.withHash None (fun hash ->
            Sha256Stream.update hash record 0 HashedBytes
            Sha256Stream.finishHex hash)
    match hex with
    | Some text -> decodeHash text
    | None -> Array.zeroCreate<byte> 0
#else
    let body : byte[] = copyOut record 0 HashedBytes
    System.Security.Cryptography.SHA256.HashData(body)
#endif

let private hashMatches (record: byte[]) : bool =
    let hash = hashRecord record
    if hash.Length <> HashBytes then false
    else
        let mutable same = true
        let mutable i = 0
        while same && i < HashBytes do
            if hash.[i] <> record.[HashedBytes + i] then same <- false
            i <- i + 1
        same

// ---- Validation -------------------------------------------------------------

let private absent () : Image =
    { Generation = 0L
      Length = 0
      Digest = Array.zeroCreate<byte> HashBytes
      Closure = Array.zeroCreate<byte> HashBytes }

let private hashesSized (image: Image) : bool =
    not (isNull image.Digest) && image.Digest.Length = HashBytes
    && not (isNull image.Closure) && image.Closure.Length = HashBytes

let private isAbsent (image: Image) : bool =
    hashesSized image
    && image.Generation = 0L
    && image.Length = 0
    && allZero image.Digest 0 HashBytes
    && allZero image.Closure 0 HashBytes

// Only the generation 1 bootstrap image may lack a package closure.
let private isPresent (image: Image) : bool =
    hashesSized image
    && image.Generation > 0L
    && image.Length >= 1
    && image.Length <= MaxImageBytes
    && not (allZero image.Digest 0 HashBytes)
    && (image.Generation = 1L || not (allZero image.Closure 0 HashBytes))

let private goodImage (state: State) : Image = if state.Good = 0 then state.A else state.B
let private otherImage (state: State) : Image = if state.Good = 0 then state.B else state.A

let private isValid (state: State) : bool =
    if state.Sequence <= 0L || state.HighWater <= 0L then false
    elif state.Good <> 0 && state.Good <> 1 then false
    elif state.Phase < PhaseStable || state.Phase > PhaseTried then false
    else
        let good = goodImage state
        let other = otherImage state
        if not (isPresent good) || good.Generation > state.HighWater then false
        elif isAbsent other then state.Phase = PhaseStable
        else
            isPresent other
            && other.Generation <= state.HighWater
            && other.Generation <> good.Generation

// ---- Records ----------------------------------------------------------------

let private putSlot (record: byte[]) (offset: int) (image: Image) : unit =
    putInt64 record offset image.Generation
    putInt64 record (offset + 8) (int64 image.Length)
    copyIn image.Digest record (offset + 16)
    copyIn image.Closure record (offset + 48)

// The caller has checked that the length fits.
let private getSlot (record: byte[]) (offset: int) : Image =
    { Generation = getInt64 record offset
      Length = int (getInt64 record (offset + 8))
      Digest = copyOut record (offset + 16) HashBytes
      Closure = copyOut record (offset + 48) HashBytes }

let private lengthFits (record: byte[]) (offset: int) : bool =
    let length = getInt64 record (offset + 8)
    length >= 0L && length <= int64 MaxImageBytes

/// Relative sector for this state's record: 0 for odd sequences, 8 for even.
let sector (state: State) : int64 =
    if (state.Sequence &&& 1L) = 1L then OddRecordSector else EvenRecordSector

let private decode (record: byte[]) (at: int64) : State option =
    if isNull record || record.Length <> SectorBytes then None
    elif not (hasMagic record) || not (hashMatches record) then None
    elif not (allZero record 26 (SlotAOffset - 26)) then None
    elif not (allZero record SlotsEnd (HashedBytes - SlotsEnd)) then None
    elif not (lengthFits record SlotAOffset) || not (lengthFits record SlotBOffset) then None
    else
        let state : State =
            { Sequence = getInt64 record 8
              HighWater = getInt64 record 16
              Good = int record.[24]
              Phase = int record.[25]
              A = getSlot record SlotAOffset
              B = getSlot record SlotBOffset }
        if isValid state && sector state = at then Some state else None

/// The 512-byte record for a state; empty if it is invalid or hashing fails.
let encode (state: State) : byte[] =
    if not (isValid state) then Array.zeroCreate<byte> 0
    else
        let record = Array.zeroCreate<byte> SectorBytes
        let mutable i = 0
        while i < 8 do
            record.[i] <- magicByte i
            i <- i + 1
        putInt64 record 8 state.Sequence
        putInt64 record 16 state.HighWater
        record.[24] <- byte state.Good
        record.[25] <- byte state.Phase
        putSlot record SlotAOffset state.A
        putSlot record SlotBOffset state.B
        let hash = hashRecord record
        if hash.Length <> HashBytes then Array.zeroCreate<byte> 0
        else
            copyIn hash record HashedBytes
            record

/// The newest valid record. Each is judged alone, so either may be torn.
/// Valid sequences never tie, because their parities differ.
let choose (sector0: byte[]) (sector8: byte[]) : State option =
    let odd = decode sector0 OddRecordSector
    let even = decode sector8 EvenRecordSector
    match odd with
    | None -> even
    | Some a ->
        match even with
        | None -> odd
        | Some b -> if a.Sequence > b.Sequence then odd else even

// ---- Transitions ------------------------------------------------------------
// Each returns the next state to persist, or None if it is not allowed.

// Copy the hashes, so the caller cannot change a state through its own arrays.
let private snapshot (image: Image) : Image =
    { Generation = image.Generation
      Length = image.Length
      Digest = copyOut image.Digest 0 HashBytes
      Closure = copyOut image.Closure 0 HashBytes }

let private canLeave (state: State) (phase: int) : bool =
    isValid state && state.Phase = phase && state.Sequence < maxInt64

// Takes the next sequence number. canLeave has ruled out overflow.
let private advance (state: State) (phase: int) (highWater: int64) (other: Image) : State option =
    let next : State =
        { Sequence = state.Sequence + 1L
          HighWater = highWater
          Good = state.Good
          Phase = phase
          A = (if state.Good = 0 then state.A else other)
          B = (if state.Good = 0 then other else state.B) }
    if isValid next then Some next else None

/// First state of a new disk: a stable image in slot A.
let initial (image: Image) : State option =
    if not (isPresent image) then None
    else
        let state : State =
            { Sequence = 1L
              HighWater = image.Generation
              Good = 0
              Phase = PhaseStable
              A = snapshot image
              B = absent () }
        Some state

/// Slot 0 is A and slot 1 is B. Any other slot reads as absent.
let image (state: State) (slot: int) : Image =
    if slot = 0 then state.A
    elif slot = 1 then state.B
    else absent ()

/// Stable only: forget the inactive image. Persist this before overwriting that
/// slot's image, so a half-written image can never be a rollback target.
let clearInactive (state: State) : State option =
    if not (canLeave state PhaseStable) then None
    else advance state PhaseStable state.HighWater (absent ())

/// Stable only: put a newer image, already written and flushed, on trial in the
/// inactive slot. Its generation must exceed every generation staged before.
let stage (state: State) (image: Image) : State option =
    if not (canLeave state PhaseStable) then None
    elif not (isPresent image) || image.Generation <= state.HighWater then None
    else advance state PhasePending image.Generation (snapshot image)

/// Stable only: put the retained inactive image on trial again. The high-water
/// mark stays, so this does not permit staging an old release.
let rollback (state: State) : State option =
    if not (canLeave state PhaseStable) then None
    else advance state PhasePending state.HighWater (otherImage state)

/// Pending to tried: spend the only boot attempt.
let consume (state: State) : State option =
    if not (canLeave state PhasePending) then None
    else advance state PhaseTried state.HighWater (otherImage state)

/// Tried to stable: the trial failed, so remove its descriptor.
let reject (state: State) : State option =
    if not (canLeave state PhaseTried) then None
    else advance state PhaseStable state.HighWater (absent ())

/// Tried to stable: the trial image becomes good; the old one is retained.
let confirm (state: State) : State option =
    if not (canLeave state PhaseTried) then None
    else
        let next : State =
            { Sequence = state.Sequence + 1L
              HighWater = state.HighWater
              Good = 1 - state.Good
              Phase = PhaseStable
              A = state.A
              B = state.B }
        if isValid next then Some next else None
