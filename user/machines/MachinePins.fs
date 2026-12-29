module MachinePins

// ============================================================================
// Pinned machine apps: launch-only launcher items owned by the parent.
//
// A saved pin is only a selector: provider, machine, generation and entry. It
// grants nothing. refresh binds it to the one approved pin with the same
// selector, and binds nothing if there is no such pin or more than one.
//
// The owner says which provider tokens denote durable grants. A pin of any other
// provider lasts for this session only: it is never written to or read from disk.
//
// Each bound pin has its own runner, app and launcher item. The item's id is
// never given to another selector, so a stale request cannot open something else.
// ============================================================================

/// Not a legal app id, so it cannot match another app's catalog item.
[<Literal>]
let private IdPrefix = "/pin/"

/// Not under any app's or profile's volume names.
[<Literal>]
let VolumeName = "/machine-pins"

[<Literal>]
let private Requirement = "MachinePin/1"
[<Literal>]
let private Profile = "default"

/// Limits the launcher items, the saved pins and the session pins, each alone.
[<Literal>]
let private MaxPins = 32
/// The most a length byte in a saved entry can hold; see putLength.
[<Literal>]
let private MaxSelectorText = 256
[<Literal>]
let private MaxLabel = 256

type private Selector =
    { Provider: int64
      Machine: string
      Generation: int64
      Entry: string }

type private Binding =
    { Target: Selector
      Id: string
      AppId: string
      Runner: AppRunner.Runner<unit, unit>
      /// Latest approved pin for Target. The runner reads it at each launch.
      Current: MachineProtocol.Pin ref }

type State =
    private
        { Publish: string -> string -> bool
          Withdraw: string -> unit
          Log: string -> unit
          Pool: BlockPool.Catalog option
          IsDurable: int64 -> bool
          /// The saved pins could not be read. None is bound or written.
          Unreadable: bool
          Registry: AppRunner.Registry<unit, unit>
          mutable Available: MachineProtocol.Pin[]
          /// Selections that are on disk, all of durable providers.
          mutable Saved: Selector[]
          /// Selections that are never written.
          mutable Session: Selector[]
          mutable Live: Binding[]
          mutable Serial: int
          mutable Closed: bool }

// ---- Selectors --------------------------------------------------------------

let private selectorOf (pin: MachineProtocol.Pin) : Selector =
    { Provider = pin.Provider
      Machine = pin.Machine
      Generation = pin.Generation
      Entry = pin.Entry }

/// The same entry of the same machine, in any generation.
let private samePlace (a: Selector) (b: Selector) : bool =
    a.Provider = b.Provider && a.Machine = b.Machine && a.Entry = b.Entry

let private same (a: Selector) (b: Selector) : bool =
    a.Generation = b.Generation && samePlace a b

let private validText (text: string) : bool =
    let mutable ok = text.Length > 0 && text.Length <= MaxSelectorText
    let mutable i = 0
    while ok && i < text.Length do
        let c = int text.[i]
        if c < 32 || c > 126 then ok <- false
        i <- i + 1
    ok

let private validSelector (s: Selector) : bool =
    s.Generation > 0L && validText s.Machine && validText s.Entry

/// A label may hold any text that cannot forge a log line.
let private validLabel (label: string) : bool =
    let mutable ok = label.Length > 0 && label.Length <= MaxLabel
    let mutable i = 0
    while ok && i < label.Length do
        let c = int label.[i]
        if c < 32 || c = 127 then ok <- false
        i <- i + 1
    ok

let private findSelector (items: Selector[]) (wanted: Selector) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < items.Length do
        if same items.[i] wanted then found <- i
        i <- i + 1
    found

let private findLive (state: State) (wanted: Selector) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < state.Live.Length do
        if same state.Live.[i].Target wanted then found <- i
        i <- i + 1
    found

/// Index of the only approved pin with this selector, or -1.
let private findApproved (state: State) (wanted: Selector) : int =
    let mutable found = -1
    let mutable matches = 0
    if validSelector wanted then
        for i = 0 to state.Available.Length - 1 do
            if same (selectorOf state.Available.[i]) wanted then
                found <- i
                matches <- matches + 1
    if matches = 1 && validLabel state.Available.[found].Label then found else -1

let private without (items: Selector[]) (index: int) : Selector[] =
    let kept = ResizeArray<Selector>()
    for i = 0 to items.Length - 1 do
        if i <> index then kept.Add items.[i]
    kept.ToArray()

let private onlyDurable (isDurable: int64 -> bool) (items: Selector[]) : Selector[] =
    let kept = ResizeArray<Selector>()
    for i = 0 to items.Length - 1 do
        if isDurable items.[i].Provider then kept.Add items.[i]
    kept.ToArray()

/// Whether a new pin of this provider is saved.
let private persists (state: State) (provider: int64) : bool =
    state.Pool.IsSome && state.IsDurable provider

let private isSelected (state: State) (wanted: Selector) : bool =
    findSelector state.Session wanted >= 0
    || (findSelector state.Saved wanted >= 0 && persists state wanted.Provider)

/// False if the selector is stale: no approved pin has it, not even ambiguously.
let private isListed (state: State) (wanted: Selector) : bool =
    let mutable found = false
    for i = 0 to state.Available.Length - 1 do
        if same (selectorOf state.Available.[i]) wanted then found <- true
    found

// ---- Saved block ------------------------------------------------------------
// One 4 KiB block, little-endian:
//   +0 u32 magic, +4 u32 version, +8 u32 bytes used from +0, +12 u32 count
//   +16 entries: i64 provider, i64 generation, u8 machine length,
//       u8 entry length, machine, entry (printable ASCII)
//       A length is 1 to 256, and 256 is stored as 0.
//   +4092 u32 CRC-32 of bytes 0..4091
// A block of zeros was provisioned but never written, and holds no pins.

[<Literal>]
let private Magic = 0x4E504252u // "RBPN"
[<Literal>]
let private Version = 1u
[<Literal>]
let private HeaderBytes = 16
[<Literal>]
let private EntryBytes = 18
[<Literal>]
let private CrcOffset = 4092

let private crc32 (buf: byte[]) (len: int) : uint32 =
    let mutable crc = 0xFFFFFFFFu
    let mutable i = 0
    while i < len do
        crc <- crc ^^^ uint32 buf.[i]
        let mutable bit = 0
        while bit < 8 do
            if (crc &&& 1u) <> 0u then crc <- (crc >>> 1) ^^^ 0xEDB88320u
            else crc <- crc >>> 1
            bit <- bit + 1
        i <- i + 1
    crc ^^^ 0xFFFFFFFFu

let private putU32 (buf: byte[]) (off: int) (v: uint32) : unit =
    for i = 0 to 3 do
        buf.[off + i] <- byte ((v >>> (8 * i)) &&& 0xFFu)

let private getU32 (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private putI64 (buf: byte[]) (off: int) (v: int64) : unit =
    putU32 buf off (uint32 (v &&& 0xFFFFFFFFL))
    putU32 buf (off + 4) (uint32 ((v >>> 32) &&& 0xFFFFFFFFL))

let private getI64 (buf: byte[]) (off: int) : int64 =
    int64 (getU32 buf off) ||| (int64 (getU32 buf (off + 4)) <<< 32)

let private putText (buf: byte[]) (off: int) (text: string) : unit =
    for i = 0 to text.Length - 1 do
        buf.[off + i] <- byte (int text.[i])

let private getText (buf: byte[]) (off: int) (len: int) : string =
    let mutable text = ""
    for i = 0 to len - 1 do
        text <- text + string (char (int buf.[off + i]))
    text

let private putLength (buf: byte[]) (off: int) (len: int) : unit =
    buf.[off] <- byte (len &&& 0xFF)

let private getLength (buf: byte[]) (off: int) : int =
    let len = int buf.[off]
    if len = 0 then MaxSelectorText else len

let private encodedSize (items: Selector[]) : int =
    let mutable size = HeaderBytes
    for i = 0 to items.Length - 1 do
        size <- size + EntryBytes + items.[i].Machine.Length + items.[i].Entry.Length
    size

/// None if the selectors do not fit in one block.
let private encode (items: Selector[]) : byte[] option =
    let size = encodedSize items
    if size > CrcOffset then None
    else
        let block = Array.zeroCreate<byte> BlockLease.BlockSize
        putU32 block 0 Magic
        putU32 block 4 Version
        putU32 block 8 (uint32 size)
        putU32 block 12 (uint32 items.Length)
        let mutable at = HeaderBytes
        for i = 0 to items.Length - 1 do
            let item = items.[i]
            putI64 block at item.Provider
            putI64 block (at + 8) item.Generation
            putLength block (at + 16) item.Machine.Length
            putLength block (at + 17) item.Entry.Length
            putText block (at + EntryBytes) item.Machine
            putText block (at + EntryBytes + item.Machine.Length) item.Entry
            at <- at + EntryBytes + item.Machine.Length + item.Entry.Length
        putU32 block CrcOffset (crc32 block CrcOffset)
        Some block

let private isBlank (block: byte[]) : bool =
    let mutable blank = true
    let mutable i = 0
    while blank && i < block.Length do
        if block.[i] <> 0uy then blank <- false
        i <- i + 1
    blank

/// None if any part of the block is not exactly what encode writes.
let private decode (block: byte[]) : Selector[] option =
    if isBlank block then Some [||]
    elif getU32 block 0 <> Magic || getU32 block 4 <> Version
         || getU32 block CrcOffset <> crc32 block CrcOffset
         || getU32 block 8 > uint32 CrcOffset || getU32 block 12 > uint32 MaxPins then None
    else
        let size = int (getU32 block 8)
        let count = int (getU32 block 12)
        let items = ResizeArray<Selector>()
        let mutable ok = true
        let mutable at = HeaderBytes
        while ok && items.Count < count do
            if at + EntryBytes > size then ok <- false
            else
                let machineLen = getLength block (at + 16)
                let entryLen = getLength block (at + 17)
                let next = at + EntryBytes + machineLen + entryLen
                if next > size then ok <- false
                else
                    let item : Selector =
                        { Provider = getI64 block at
                          Machine = getText block (at + EntryBytes) machineLen
                          Generation = getI64 block (at + 8)
                          Entry = getText block (at + EntryBytes + machineLen) entryLen }
                    if validSelector item && findSelector (items.ToArray()) item < 0 then
                        items.Add item
                        at <- next
                    else ok <- false
        if ok && at = size then Some (items.ToArray()) else None

// ---- Volume -----------------------------------------------------------------

/// A session on the pin volume, if it is exactly one block.
let private openSession (owner: BlockLease.OwnerGrant) (writable: bool) : BlockLease.SessionGrant option =
    match BlockLease.delegateSession owner writable with
    | BlockLease.Err _ -> None
    | BlockLease.Ok session ->
        match BlockLease.capacity session with
        | BlockLease.Ok blocks when blocks = 1 -> Some session
        | _ -> None

/// None if saved pins may exist but cannot be read.
let private load (pool: BlockPool.Catalog) : Selector[] option =
    match BlockPool.openOwner pool VolumeName with
    | BlockPool.Err BlockPool.NotFound -> Some [||]
    | BlockPool.Err _ -> None
    | BlockPool.Ok owner ->
        match openSession owner false with
        | None -> None
        | Some session ->
            let block = Array.zeroCreate<byte> BlockLease.BlockSize
            match BlockLease.readBlock session 0 block 0 with
            | BlockLease.Ok () -> decode block
            | BlockLease.Err _ -> None

let private writeSaved (pool: BlockPool.Catalog) (block: byte[]) : bool =
    let volume =
        match BlockPool.openOwner pool VolumeName with
        | BlockPool.Err BlockPool.NotFound -> BlockPool.provisionVolume pool VolumeName 1 1
        | found -> found
    match volume with
    | BlockPool.Err _ -> false
    | BlockPool.Ok owner ->
        match openSession owner true with
        | None -> false
        | Some session ->
            match BlockLease.writeBlock session 0 block 0 with
            | BlockLease.Err _ -> false
            | BlockLease.Ok () ->
                match BlockLease.flush session with
                | BlockLease.Ok () -> true
                | BlockLease.Err _ -> false

/// Save and adopt a new durable selection. On Error the selection in memory is
/// unchanged, but a failed flush may still have reached the disk.
let private commit (state: State) (wanted: Selector[]) : Result<unit, string> =
    let next = onlyDurable state.IsDurable wanted
    match state.Pool with
    | None -> Error "The pins could not be saved."
    | Some pool ->
        match encode next with
        | None -> Error "There is no room to save another pin."
        | Some block ->
            if writeSaved pool block then
                state.Saved <- next
                state.Log "[PINS] saved"
                Ok ()
            else Error "The pins could not be saved."

// ---- Bindings ---------------------------------------------------------------

let private start (current: MachineProtocol.Pin ref) (request: AppRunner.LaunchRequest) : AppRunner.ArResult<unit> =
    if not (request.IsCurrent ()) then AppRunner.Err "pin is no longer current"
    else
        let pin = current.Value
        match pin.Open () with
        | Error e -> AppRunner.Err e
        | Ok _ ->
            // Opening can start the machine, and so refresh or revoke this pin.
            if request.IsCurrent () then
                // The machine owns the opened app; nothing is left to clean up.
                request.Release ()
                AppRunner.Ok ()
            else AppRunner.Err "pin was revoked while opening"

/// Install and publish one approved pin under a new id. False leaves nothing.
let private bind (state: State) (pin: MachineProtocol.Pin) : bool =
    state.Serial <- state.Serial + 1
    let serial = string state.Serial
    let id = IdPrefix + serial
    let appId = "machine-pin-" + serial
    let current = ref pin
    let runner : AppRunner.Runner<unit, unit> =
        AppRunner.createRunner Requirement
            (fun (manifest: AppRunner.AppManifest) -> AppRunner.Ok manifest)
            (fun (request: AppRunner.LaunchRequest) (_window: unit) -> start current request)
    // The real label is only for display; the registry does not need it.
    let manifest : AppRunner.AppManifest =
        { AppId = appId
          Name = "Machine pin"
          Requirement = Requirement
          ArtifactRef = "machine-pin"
          PackageVersion = None
          DeclaredCaps = [||]
          OriginAllowlist = [||]
          MinimalChrome = false }
    let installed =
        match AppRunner.registerApp state.Registry runner manifest with
        | AppRunner.Err _ -> false
        | AppRunner.Ok _ ->
            match AppRunner.createProfileWithPolicy state.Registry appId Profile "Default" [||] "off" with
            | AppRunner.Err _ -> false
            | AppRunner.Ok _ -> true
    if installed && state.Publish id pin.Label then
        let binding : Binding =
            { Target = selectorOf pin
              Id = id
              AppId = appId
              Runner = runner
              Current = current }
        let count = state.Live.Length
        let next = Array.create (count + 1) binding
        for i = 0 to count - 1 do
            next.[i] <- state.Live.[i]
        state.Live <- next
        true
    else
        AppRunner.revokeRunner runner
        AppRunner.uninstallApp state.Registry appId |> ignore
        false

/// Revoke before withdrawing, so a queued request already fails.
let private unbind (state: State) (binding: Binding) : unit =
    let kept = ResizeArray<Binding>()
    for i = 0 to state.Live.Length - 1 do
        if state.Live.[i].Id <> binding.Id then kept.Add state.Live.[i]
    state.Live <- kept.ToArray()
    AppRunner.revokeRunner binding.Runner
    AppRunner.uninstallApp state.Registry binding.AppId |> ignore
    state.Withdraw binding.Id

let private unbindRemoved (state: State) (binding: Binding) : unit =
    unbind state binding
    state.Log ("[PINS] removed " + binding.Current.Value.Label)

/// Same selector, so the id stays. False if the new label cannot be published.
let private update (state: State) (binding: Binding) (pin: MachineProtocol.Pin) : bool =
    let relabel = binding.Current.Value.Label <> pin.Label
    binding.Current.Value <- pin
    if relabel then
        state.Withdraw binding.Id
        state.Publish binding.Id pin.Label
    else true

// ---- Pins service -----------------------------------------------------------

let private contains (state: State) (pin: MachineProtocol.Pin) : bool =
    not state.Closed && isSelected state (selectorOf pin)

/// `items` plus `wanted`. An unbound selector for an older generation of the
/// same entry is replaced: that generation is gone.
let private selectionWith (state: State) (items: Selector[]) (wanted: Selector) : Selector[] =
    let next = ResizeArray<Selector>()
    for i = 0 to items.Length - 1 do
        let item = items.[i]
        if not (samePlace item wanted) || findLive state item >= 0 then next.Add item
    next.Add wanted
    next.ToArray()

/// Drop stale selectors, oldest first, but only as many as it takes to fit.
let private makeRoom (state: State) (durable: bool) (items: Selector[]) : Selector[] =
    let mutable kept = items
    let mutable i = 0
    while i < kept.Length && (kept.Length > MaxPins || (durable && encodedSize kept > CrcOffset)) do
        if isListed state kept.[i] then i <- i + 1
        else kept <- without kept i
    kept

let private add (state: State) (submitted: MachineProtocol.Pin) : Result<string, string> =
    let wanted = selectorOf submitted
    let approved = findApproved state wanted
    let inSession = findSelector state.Session wanted >= 0
    let durable = not inSession && persists state wanted.Provider
    if state.Closed then Error "Pinning is unavailable."
    elif state.Unreadable && durable then Error "The saved pins could not be read, so pinning is off."
    elif approved < 0 then Error "This app cannot be pinned."
    elif findLive state wanted >= 0 then Ok "Already pinned."
    else
        // Only the approved pin is ever opened, never the submitted one.
        let pin = state.Available.[approved]
        let selected = isSelected state wanted
        let current = if durable then state.Saved else state.Session
        let next =
            if selected then current
            else makeRoom state durable (selectionWith state current wanted)
        if next.Length > MaxPins || state.Live.Length >= MaxPins then Error "There are too many pins."
        elif not (bind state pin) then Error "The pin could not be added to the launcher."
        else
            let saved : Result<unit, string> =
                if selected then Ok ()
                elif durable then commit state next
                else
                    state.Session <- next
                    Ok ()
            match saved with
            | Error e ->
                let index = findLive state wanted
                if index >= 0 then unbind state state.Live.[index]
                Error e
            | Ok () ->
                state.Log ("[PINS] added " + pin.Label)
                Ok (if durable then "Pinned." else "Pinned for this session only.")

let private unbindDeselected (state: State) (wanted: Selector) : unit =
    let live = findLive state wanted
    if live >= 0 then unbindRemoved state state.Live.[live]
    else state.Log "[PINS] removed (unavailable)"

/// Also removes a selected pin that is not bound at the moment.
let private remove (state: State) (pin: MachineProtocol.Pin) : Result<string, string> =
    let wanted = selectorOf pin
    let index = findSelector state.Session wanted
    if state.Closed then Error "Pinning is unavailable."
    elif index >= 0 then
        state.Session <- without state.Session index
        unbindDeselected state wanted
        Ok "Unpinned for this session only."
    elif state.Unreadable && persists state wanted.Provider then
        Error "The saved pins could not be read, so pinning is off."
    elif not (isSelected state wanted) then Error "This app is not pinned."
    else
        match commit state (without state.Saved (findSelector state.Saved wanted)) with
        | Error e -> Error e
        | Ok () ->
            unbindDeselected state wanted
            Ok "Unpinned."

// ---- Public API -------------------------------------------------------------

/// publish takes an id and a label, and returns false if it added nothing.
/// withdraw takes an id. log takes one line without its newline. Nothing is
/// published until the first refresh. isDurable says whether a provider token
/// denotes the same grant in every session; other tokens must return false.
let createWith (publish: string -> string -> bool) (withdraw: string -> unit) (log: string -> unit)
               (pool: BlockPool.Catalog option) (isDurable: int64 -> bool) : State =
    let saved =
        match pool with
        | None -> Some [||]
        | Some catalog -> load catalog
    let selected =
        match saved with
        | Some items -> onlyDurable isDurable items
        | None ->
            log "[PINS] saved pins are unreadable; only session pins work"
            [||]
    { Publish = publish
      Withdraw = withdraw
      Log = log
      Pool = pool
      IsDurable = isDurable
      Unreadable = saved.IsNone
      Registry = AppRunner.createRegistry ()
      Available = [||]
      Saved = selected
      Session = [||]
      Live = [||]
      Serial = 0
      Closed = false }

let service (state: State) : MachineProtocol.Pins =
    { Contains = (fun (pin: MachineProtocol.Pin) -> contains state pin)
      Add = (fun (pin: MachineProtocol.Pin) -> add state pin)
      Remove = (fun (pin: MachineProtocol.Pin) -> remove state pin) }

let private restore (state: State) (items: Selector[]) : unit =
    for i = 0 to items.Length - 1 do
        let wanted = items.[i]
        if state.Live.Length < MaxPins && findLive state wanted < 0 then
            let approved = findApproved state wanted
            if approved >= 0 && bind state state.Available.[approved] then
                state.Log ("[PINS] restored " + state.Available.[approved].Label)

/// Replace the approved pins. Call at boot and after every machine change with
/// the complete current set. A pin that is no longer approved is unbound, but
/// stays selected and is bound again, under a new id, if its exact selector
/// returns, unless a later pin needed its room. A saved pin whose provider is no
/// longer durable is dropped, and leaves the disk at the next save.
let refresh (state: State) (available: MachineProtocol.Pin[]) : unit =
    if not state.Closed then
        state.Available <- (if available.Length = 0 then [||] else Array.sub available 0 available.Length)
        state.Saved <- onlyDurable state.IsDurable state.Saved
        // Revoke first. unbind replaces state.Live, so walk the old array.
        let live = state.Live
        for i = 0 to live.Length - 1 do
            let approved = findApproved state live.[i].Target
            if approved < 0 || not (isSelected state live.[i].Target)
               || not (update state live.[i] state.Available.[approved]) then
                unbindRemoved state live.[i]
        restore state state.Saved
        restore state state.Session

/// Open the pin with this exact catalog id. True only if its app was opened.
let activate (state: State) (profileId: string) : bool =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < state.Live.Length do
        if state.Live.[i].Id = profileId then found <- i
        i <- i + 1
    if state.Closed || found < 0 then false
    else
        let binding = state.Live.[found]
        // Pins have no window of their own; the registry only needs a legal size.
        match AppRunner.launch state.Registry binding.AppId Profile 1 1 () with
        | AppRunner.Ok () ->
            state.Log ("[PINS] launched " + binding.Current.Value.Label)
            true
        | AppRunner.Err _ ->
            state.Log ("[PINS] could not open " + binding.Current.Value.Label)
            false

/// Permanent and idempotent. Withdraws every item; saved pins stay saved.
let close (state: State) : unit =
    if not state.Closed then
        state.Closed <- true
        let live = state.Live
        for i = 0 to live.Length - 1 do
            unbind state live.[i]
        state.Available <- [||]

#if !HOST_TEST
/// Call in the process that owns `srv` and `durablePool`, and use the result only
/// there. See createWith for isDurable.
let create (srv: AppManager.Server) (durablePool: BlockPool.Catalog option)
           (isDurable: int64 -> bool) : State =
    let publish (id: string) (label: string) : bool =
        let info : AppManager.ProfileInfo =
            { Id = id
              Label = label
              Badge = "Machine"
              DefaultW = 0
              DefaultH = 0
              WindowFactory = false }
        AppManager.addActivationItem srv info
    let withdraw (id: string) : unit = AppManager.removeActivationItem srv id
    let log (line: string) : unit =
        putS line
        putS "\n"
    createWith publish withdraw log durablePool isDurable
#endif
