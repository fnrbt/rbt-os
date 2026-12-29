module NtGameGrant

// One read-only RBTGAME1 installation, G:, for the machine runs of one NT application.
//
// The boot parent names all of it: the application, the exact engine medium, the
// partition and the exact installation. Nothing is searched for or guessed. The process
// that owns the machines resolves the partition and hashes the whole installation once,
// before any launch. Every machine, copy and trial run of the application then shares
// that one source. A launch gets its own disk with the installation appended, as
// Usermode.runDiskDesktop expects:
//
//   the application's own disk     read and write, from its lease
//   ProfileSectors of zeros        read-only: P: is in the private files, and a blank
//                                  old profile means that there is none to import
//   the installation               read-only, exactly as long as its header says
//
// Call everything but boot from the owning process. HOST_TEST omits only the OS binding
// at the end; all validation, hashing order and composition is shared with the tests.

[<Literal>]
let private SectorBytes = 512

// As in harness/nt-host/engine/game_media.h and scripts/nt_game_media.py.
[<Literal>]
let private Magic = "RBTGAME1"
[<Literal>]
let private HeaderBytes = 28
[<Literal>]
let private MaxSlots = 131072L
[<Literal>]
let ProfileSectors = 262144L
/// Limits the profile and the installation together.
[<Literal>]
let private MaxExtra = 0x7fffffffL

/// The most sectors that one Load may ask for: 128 KiB.
[<Literal>]
let WindowSectors = 256

/// Loaded at a time to serve reads: 32 KiB, as the guest's own bounce buffer.
[<Literal>]
let private ServeSectors = 64

[<Literal>]
let private DigestChars = 64
/// "nt:" and a catalog id of 63 bytes.
[<Literal>]
let private MaxApp = 66
[<Literal>]
let private MaxLabel = 36
[<Literal>]
let private LabelPrefix = "FSCVM-"

/// Plain data, so that it can be copied to another process. Grants nothing by itself.
type Plan =
    private
        { AppId: string
          Media: string
          Install: string
          Label: string
          /// Partitions already given to someone else.
          Exclusions: string[] }

/// Raw access to one read-only partition through one window. Owned by its grant.
[<NoEquality; NoComparison>]
type Source =
    { Blocks: int64
      BlockBytes: int
      /// Read count sectors, up to WindowSectors, from a sector into the window's start.
      Load: int64 -> int -> bool
      /// Copy one sector of the window, given its index there.
      Copy: int -> byte[] -> unit
      StartHash: unit -> bool
      /// Add this many bytes from the window's start.
      AddHash: int -> unit
      /// 64 lowercase hex digits.
      FinishHash: unit -> string option
      /// Called once.
      Close: unit -> unit }

/// A verified installation.
[<NoEquality; NoComparison>]
type Grant =
    private
        { From: Source
          Sectors: int64
          Id: string
          /// First sector in the window, or -1.
          mutable Window: int64
          mutable Usable: bool }

// ============================================================================
// Plan
// ============================================================================

/// Printable ASCII without spaces, or "".
let private word (data: byte[]) (limit: int) : string =
    let mutable ok = data.Length > 0 && data.Length <= limit
    let mutable i = 0
    while ok && i < data.Length do
        ok <- data.[i] > 32uy && data.[i] < 127uy
        i <- i + 1
    if ok then System.String(Array.init data.Length (fun at -> char (int data.[at]))) else ""

/// 64 lowercase hex digits, or "".
let private digest (data: byte[]) : string =
    let text = word data DigestChars
    let mutable ok = text.Length = DigestChars
    let mutable i = 0
    while ok && i < text.Length do
        let c = int text.[i]
        ok <- (c >= 48 && c <= 57) || (c >= 97 && c <= 102)
        i <- i + 1
    if ok then text else ""

/// None unless every part is exact. app is the medium's whole catalog id, "nt:" included.
/// Nothing is trimmed or folded.
let plan (app: byte[]) (media: byte[]) (install: byte[]) (label: string) (exclusions: string[]) : Plan option =
    let appId = word app MaxApp
    let mediaDigest = digest media
    let installDigest = digest install
    let mutable ok =
        appId.Length > 3 && appId.Substring(0, 3) = "nt:" && mediaDigest <> "" && installDigest <> ""
        && label.Length > LabelPrefix.Length && label.Length <= MaxLabel
        && label.Substring(0, LabelPrefix.Length) = LabelPrefix
    for i = 0 to exclusions.Length - 1 do
        if exclusions.[i] = "" || exclusions.[i] = label then ok <- false
    if ok then
        Some { AppId = appId; Media = mediaDigest; Install = installDigest; Label = label; Exclusions = exclusions }
    else None

let selects (plan: Plan) (appId: string) : bool = plan.AppId = appId

// ============================================================================
// Verification
// ============================================================================

let private word32 (data: byte[]) (at: int) : int64 =
    int64 data.[at] ||| (int64 data.[at + 1] <<< 8) ||| (int64 data.[at + 2] <<< 16) ||| (int64 data.[at + 3] <<< 24)

/// The size of the installation whose header this is, in a partition of that many
/// sectors. The same checks as rgm_probe makes for an installation.
let installSectors (header: byte[]) (capacity: int64) : int64 option =
    if header.Length <> SectorBytes then None
    else
        let mutable ok = true
        for i = 0 to Magic.Length - 1 do
            if int header.[i] <> int Magic.[i] then ok <- false
        for i = HeaderBytes to SectorBytes - 1 do
            if header.[i] <> 0uy then ok <- false
        let kind = word32 header 8
        let slots = word32 header 12
        let total = word32 header 16
        let data = word32 header 20
        let flags = word32 header 24
        if ok && kind = 0L && slots <= MaxSlots && data = 1L + slots && total >= data
           && total <= capacity && total <= MaxExtra - ProfileSectors && flags <= 1L then Some total
        else None

/// Hash exactly the installation, in order. What follows it in the partition is not read.
let private hashInstall (source: Source) (sectors: int64) : string option =
    if not (source.StartHash ()) then None
    else
        let mutable at = 0L
        let mutable ok = true
        while ok && at < sectors do
            let left = sectors - at
            let count = if left < int64 WindowSectors then int left else WindowSectors
            ok <- source.Load at count
            if ok then
                source.AddHash (count * SectorBytes)
                at <- at + int64 count
        if ok then source.FinishHash () else None

let private verify (plan: Plan) (source: Source) : Result<int64, string> =
    if source.BlockBytes <> SectorBytes || source.Blocks <= 0L then Error "the game partition has the wrong geometry"
    elif not (source.Load 0L 1) then Error "the game installation could not be read"
    else
        let header = Array.zeroCreate<byte> SectorBytes
        source.Copy 0 header
        match installSectors header source.Blocks with
        | None -> Error "the game partition does not hold a whole installation"
        | Some sectors ->
            match hashInstall source sectors with
            | None -> Error "the game installation could not be read"
            | Some found when found <> plan.Install -> Error "the game installation is not the expected one"
            | Some _ -> Ok sectors

/// mediaDigest is that of the application's own medium, as NtRunner.mediaDigest gives it.
/// openSource is called only if it matches. This reads the whole installation, so call it
/// once for each application, before anything depends on this process for I/O.
let openGrant (plan: Plan) (mediaDigest: string option) (openSource: unit -> Source option) : Result<Grant, string> =
    match mediaDigest with
    | Some found when found = plan.Media ->
        match openSource () with
        | None -> Error "the game partition is unavailable"
        | Some source ->
            match verify plan source with
            | Ok sectors ->
                Ok { From = source; Sectors = sectors; Id = plan.Media + "+" + plan.Install; Window = -1L; Usable = true }
            | Error e ->
                source.Close ()
                Error e
    | _ -> Error "the game installation is for another medium"

/// Names both the exact medium and the exact installation.
let identity (grant: Grant) : string = grant.Id

/// Permanent, and harmless to repeat. Every disk made with the grant is dead at once.
let close (grant: Grant) : unit =
    if grant.Usable then
        grant.Usable <- false
        grant.Window <- -1L
        grant.From.Close ()

// ============================================================================
// Launch disks
// ============================================================================

/// sector is relative to the installation, and inside it.
let private readInstall (grant: Grant) (sector: int64) (data: byte[]) : bool =
    let first = sector - sector % int64 ServeSectors
    if grant.Window <> first then
        // A failed load may have changed the window.
        grant.Window <- -1L
        let left = grant.Sectors - first
        let count = if left < int64 ServeSectors then int left else ServeSectors
        if grant.From.Load first count then grant.Window <- first
    if grant.Window <> first then false
    else
        grant.From.Copy (int (sector - first)) data
        true

/// The device says it is writable, as a launch disk must be, but every write outside the
/// application's own disk is denied.
let private compose (grant: Grant) (own: BlockClient.Device) (live: unit -> bool) : BlockClient.Device =
    let installStart = own.Capacity + ProfileSectors
    let capacity = installStart + grant.Sectors
    let check (sector: int64) (data: byte[]) : BlockClient.BlockError option =
        if not (live ()) then Some BlockClient.Revoked
        elif isNull data || data.Length <> SectorBytes then Some BlockClient.InvalidArg
        elif sector < 0L || sector >= capacity then Some BlockClient.OutOfBounds
        else None
    { Capacity = capacity
      BlockSize = SectorBytes
      Writable = true
      IsLive = fun () -> live () && own.IsLive ()
      Read = fun sector data ->
          match check sector data with
          | Some error -> Error error
          | None ->
              if sector < own.Capacity then own.Read sector data
              elif sector < installStart then
                  for i = 0 to data.Length - 1 do data.[i] <- 0uy
                  Ok ()
              elif not (readInstall grant (sector - installStart) data) then Error BlockClient.IoError
              // The launch may have ended during the read.
              elif not (live ()) then Error BlockClient.Revoked
              else Ok ()
      Write = fun sector data ->
          match check sector data with
          | Some error -> Error error
          | None -> if sector < own.Capacity then own.Write sector data else Error BlockClient.Denied
      Flush = fun () -> if live () then own.Flush () else Error BlockClient.Revoked }

/// Append the installation to what acquire leases. The storage lease and its Release stay
/// those of acquire. If the application was selected but its installation could not be
/// verified, every launch is refused: it never runs without the game, or with another.
let attach (selected: Result<Grant, string>)
           (acquire: 'Request -> int64 -> Result<NtBranches.Lease, string>)
           (request: 'Request) (sectors: int64) : Result<NtBranches.Lease, string> =
    match selected with
    | Error e -> Error e
    | Ok grant when not grant.Usable -> Error "the game installation is closed"
    | Ok grant ->
        match acquire request sectors with
        | Error e -> Error e
        | Ok lease ->
            if lease.Disk.Capacity <> sectors || lease.Disk.BlockSize <> SectorBytes then
                // The installation would not be where the engine looks for it.
                lease.Release ()
                Error "the application disk has another size"
            else
                let live () : bool = grant.Usable && lease.Live ()
                let extended: NtBranches.Lease = { lease with Disk = compose grant lease.Disk live; Live = live }
                Ok extended

#if !HOST_TEST
// ============================================================================
// OS binding
// ============================================================================

let private log (what: string) (detail: string) : unit =
    putS "[NT-GAME] "; putS what; putS detail; nl ()

/// Empty if the file has no bytes or too many.
let private readFile (name: string) (limit: int) : byte[] =
    let file = hvFwcfgFile name
    let size = file >>> 16
    if size < 1L || size > int64 limit then Array.zeroCreate<byte> 0
    else
        fwcfgSel (int (file &&& 0xFFFFL))
        let data = Array.zeroCreate<byte> (int size)
        for i = 0 to data.Length - 1 do data.[i] <- byte (fwcfgByte ())
        data

/// A disk label as text. None if there is none, Some "" if it is invalid.
let private readLabel (name: string) : string option =
    let label = hvDiskLabel name
    if label = -1 then None
    elif label <= 0 then Some ""
    else
        let p = msgPayloadK label
        let text = System.String(Array.init (kRd8 p 0<bytes>) (fun i -> char (kRd8 p ((1 + i) * 1<bytes>))))
        msgRelease label
        Some text

/// Boot parent only, since fw_cfg has one shared cursor. Without the four files there is
/// no grant. If only some are there, or any is malformed, there is none either.
let boot () : Plan option =
    let files =
        [| "opt/fsc/nt-game/app"; "opt/fsc/nt-game/sha256"; "opt/fsc/nt-game/disk"; "opt/fsc/nt-game/install-sha256" |]
    let mutable present = 0
    for i = 0 to files.Length - 1 do
        if hvFwcfgFile files.[i] <> 0L then present <- present + 1
    if present = 0 then None
    else
        let result =
            if present <> files.Length then None
            else
                let others = [| "opt/fsc/hv/disk"; "opt/fsc/hv/disk2"; "opt/fsc/hv/cow-base"; "opt/fsc/vm/disk" |]
                let exclusions = ResizeArray<string>()
                for i = 0 to others.Length - 1 do
                    match readLabel others.[i] with
                    // plan refuses an invalid one, as it could name any partition.
                    | Some text -> exclusions.Add text
                    | None -> ()
                match readLabel files.[2] with
                | Some label ->
                    plan (readFile files.[0] MaxApp) (readFile files.[1] DigestChars)
                         (readFile files.[3] DigestChars) label (exclusions.ToArray())
                | None -> None
        match result with
        | Some found -> log "installation named for " found.AppId
        | None -> log "incomplete or invalid grant ignored" ""
        result

/// Sectors go straight from the driver to the window, and are hashed there.
let private partitionSource (backing: BdevPartition) : Source option =
    let window = bufAllocTry (WindowSectors * SectorBytes)
    let start = if window <> 0 && bufIsContig window = 1 then bufAddrPtr window else kptrNull
    let reply = if kIsNull start then 0 else ringCreate 16
    // The hash context, then the digest at 224 (CRYPTO_HASH_CTX).
    let hash = if reply = 0 then bufH 0 else cryptoCtxNew 4096
    let context = if bufRaw hash = 0 then kptrNull else bufAddrK hash
    let free () : unit =
        cryptoCtxFree hash
        if reply <> 0 then ringFree reply
        if window <> 0 then bufRelease window
    if kIsNull context then
        free ()
        None
    else
        let features = cryptoFeatures ()
        let output = kAdd context 224<bytes>
        Some
            { Blocks = bdevPartitionBlocks backing
              BlockBytes = int (bdevPartitionBlockBytes backing)
              Load = fun sector count -> bdevPartitionIo backing reply BDEV_READ sector count window 0<bytes> = 0
              Copy = fun index data ->
                  let from = kAdd start (index * SectorBytes * 1<bytes>)
                  for i = 0 to data.Length - 1 do data.[i] <- byte (kRd8 from (i * 1<bytes>))
              StartHash = fun () -> cryptoHashInitK context CRYPTO_SHA256 = DigestChars / 2
              // The update has no status: its result means nothing.
              AddHash = fun count -> cryptoHashUpdateK context start count features |> ignore
              FinishHash = fun () ->
                  if cryptoHashFinalK context output features <> DigestChars / 2 then None
                  else
                      let hexDigit (n: int) : char = if n < 10 then char (48 + n) else char (87 + n)
                      let chars = Array.zeroCreate<char> DigestChars
                      for i = 0 to DigestChars / 2 - 1 do
                          let value = kRd8 output (i * 1<bytes>)
                          chars.[i * 2] <- hexDigit (value >>> 4)
                          chars.[i * 2 + 1] <- hexDigit (value &&& 0xF)
                      Some (System.String(chars))
              Close = free }

/// openGrant over the planned partition. Waits for the storage scan, then reads the whole
/// installation. The partition itself never leaves the returned grant.
let resolve (plan: Plan) (mediaDigest: string option) : Result<Grant, string> =
    let result =
        openGrant plan mediaDigest (fun () ->
            match hvReadOnlyPartition plan.Label plan.Exclusions with
            | Some backing -> partitionSource backing
            | None -> None)
    match result with
    | Ok _ -> log "verified installation for " plan.AppId
    | Error e -> log "refused: " e
    result
#endif
