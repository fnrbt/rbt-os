module DriverLoader

// ============================================================================
// Non-special Ring-0 On-Demand Pure-PIC v4 Driver Loader (`driver-loader`).
//
// Obeys os/ARCHITECTURE.md strictly:
//   - Zero ambient authority: holds ONLY an attenuated read-only ModuleStore
//     (scoped to ESP:/drivers/* via FwPort), a HardwareInventory snapshot,
//     DynRbo Pure-PIC v4 loader capabilities, and explicit control channels.
//   - Zero top-level mutable globals; all state lives inside DriverLoaderService.
//   - Zero [<NoAlloc>]; idiomatic F# DUs, records, and pattern matching.
//   - Fail-closed SHA-256 verification and Pure-PIC v4 (0 .text relocs) checks.
//   - Shared immutable CodeImage `.text`/`.rodata` across multiple instances,
//     with per-instance private RELRO `.got` + tiny Cheney heap, and clean
//     hot-unload / restart with zero leaked pages.
// ============================================================================

open Rbo
open DynRbo

#if !RBO_HOST
open Units
open Base
open Ipc
open RtHeap
#endif

// ----------------------------------------------------------------------------
// Typed F# Domain Model
// ----------------------------------------------------------------------------

type DeviceMatch =
    | PciId of vendor: uint16 * device: uint16
    | PciClass of cls: byte * sub: byte * progIf: byte option
    | UsbClass of cls: byte * sub: byte
    | AcpiHid of string
    | Platform of string

type DriverManifestEntry =
    { Name: string
      ActorId: int
      RboPath: string
      ExpectedSha256: string option
      Matches: DeviceMatch list
      HeapBytes: int
      BootCritical: bool }

type RuntimeImageSpec =
    { Role: string
      RboPath: string
      ExpectedSha256: string option }

type ParsedManifest =
    { Stubs: RuntimeImageSpec option
      Runtime: RuntimeImageSpec option
      Drivers: DriverManifestEntry list }

type PciDeviceFact =
    { Bus: int
      Dev: int
      Fn: int
      Vendor: uint16
      Device: uint16
      ClassCode: byte
      SubClass: byte
      ProgIf: byte }

type UsbDeviceFact =
    { Vendor: uint16
      Product: uint16
      ClassCode: byte
      SubClass: byte
      Protocol: byte }

type HardwareInventory =
    { PciDevices: PciDeviceFact list
      UsbDevices: UsbDeviceFact list
      AcpiHids: string list
      Platforms: string list }

type ModuleStore =
    { ReadFile: string -> byte[] option
      HashSha256Hex: byte[] -> string }

type LoadError =
    | InvalidPath of string
    | MissingModule of string
    | MissingDigest of string
    | DigestMismatch of name: string * expected: string * actual: string
    | InvalidPurePic of string
    | RuntimeUnavailable of string
    | NotLoaded of int
    | ManifestParseError of string
    | HeapOpenFailed of string
    | InitFailed of string

type LoadedDriver =
    { Entry: DriverManifestEntry
      Image: DynRbo.CodeImage
      TextBytes: int
      RodataBytes: int
      GotSlots: int
      RawBytes: int }

type ActiveInstance =
    { InstanceId: int
      ActorId: int
      DriverName: string
      Heap: DynRbo.DynHeap
      Module: DynRbo.DynModule
      EntryPoint: int64
      RecordSlot: int64
      ContextSlot: int64 }

type DriverLoaderService =
    { Store: ModuleStore
      Inventory: HardwareInventory
      RequireSha256: bool
      Log: string -> unit
      mutable StubsSpec: RuntimeImageSpec option
      mutable RuntimeSpec: RuntimeImageSpec option
      mutable StubsImage: DynRbo.CodeImage option
      mutable RuntimeImage: DynRbo.CodeImage option
      mutable Manifest: DriverManifestEntry list
      mutable Loaded: LoadedDriver list
      mutable Instances: ActiveInstance list
      mutable NextInstanceId: int
      mutable SkippedCount: int
      mutable SkippedNames: string list }

// ----------------------------------------------------------------------------
// Freestanding ASCII / Hex / Path Validation Helpers (zero heavy BCL deps)
// ----------------------------------------------------------------------------

let private toLowerAscii (c: char) : char =
    let code = int c
    if code >= 65 && code <= 90 then char (code + 32) else c

let private equalsIgnoreCase (a: string) (b: string) : bool =
    if a.Length <> b.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < a.Length do
            if toLowerAscii a.[i] <> toLowerAscii b.[i] then ok <- false
            i <- i + 1
        ok

let private startsWithAscii (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < prefix.Length do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

let private endsWithAscii (s: string) (suffix: string) : bool =
    if s.Length < suffix.Length then false
    else
        let off = s.Length - suffix.Length
        let mutable ok = true
        let mutable i = 0
        while ok && i < suffix.Length do
            if s.[off + i] <> suffix.[i] then ok <- false
            i <- i + 1
        ok

let private trimAscii (s: string) : string =
    let mutable lo = 0
    let mutable hi = s.Length
    while lo < hi && (s.[lo] = ' ' || s.[lo] = '\t' || s.[lo] = '\r' || s.[lo] = '\n') do
        lo <- lo + 1
    while hi > lo && (s.[hi - 1] = ' ' || s.[hi - 1] = '\t' || s.[hi - 1] = '\r' || s.[hi - 1] = '\n') do
        hi <- hi - 1
    if lo = 0 && hi = s.Length then s
    elif lo >= hi then ""
    else s.Substring(lo, hi - lo)

let private splitChar (sep: char) (s: string) : string list =
    let mutable acc = []
    let mutable start = 0
    let mutable i = 0
    while i <= s.Length do
        if i = s.Length || s.[i] = sep then
            if i > start then
                acc <- s.Substring(start, i - start) :: acc
            start <- i + 1
        i <- i + 1
    List.rev acc

let private splitLines (s: string) : string list =
    let mutable acc = []
    let mutable start = 0
    let mutable i = 0
    while i <= s.Length do
        if i = s.Length || s.[i] = '\n' then
            let endIdx = if i > start && s.[i - 1] = '\r' then i - 1 else i
            acc <- s.Substring(start, endIdx - start) :: acc
            start <- i + 1
        i <- i + 1
    List.rev acc

let private hexNibble (c: char) : int =
    let n = int c
    if n >= 48 && n <= 57 then n - 48
    elif n >= 97 && n <= 102 then n - 87
    elif n >= 65 && n <= 70 then n - 55
    else -1

let private parseHexInt (s: string) (maxDigits: int) : int option =
    if s.Length = 0 || s.Length > maxDigits then None
    else
        let mutable v = 0
        let mutable ok = true
        let mutable i = 0
        while ok && i < s.Length do
            let d = hexNibble s.[i]
            if d < 0 then ok <- false
            else v <- (v <<< 4) ||| d
            i <- i + 1
        if ok then Some v else None

let private parseDecInt (s: string) : int option =
    if s.Length = 0 || s.Length > 10 then None
    else
        let mutable v = 0L
        let mutable ok = true
        let mutable i = 0
        while ok && i < s.Length do
            let d = int s.[i] - 48
            if d < 0 || d > 9 then ok <- false
            else v <- v * 10L + int64 d
            i <- i + 1
        if ok && v <= 2147483647L then Some (int v) else None

let isValidSha256Hex (s: string) : bool =
    if s.Length <> 64 then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < 64 do
            let n = int s.[i]
            if not ((n >= 48 && n <= 57) || (n >= 97 && n <= 102)) then ok <- false
            i <- i + 1
        ok

let private hexOfInt64 (v: int64) : string =
    let digits = "0123456789abcdef"
    let chars = Array.zeroCreate<char> 16
    for i = 0 to 15 do
        let shift = (15 - i) * 4
        let nib = int ((v >>> shift) &&& 0xFL)
        chars.[i] <- digits.[nib]
    let mutable first = 0
    while first < 15 && chars.[first] = '0' do first <- first + 1
    let outLen = 16 - first
    let trimmed = Array.zeroCreate<char> outLen
    for i = 0 to outLen - 1 do trimmed.[i] <- chars.[first + i]
    System.String(trimmed)

/// Strict path containment check: only `drivers/<safe-name>.rbo` or `drivers/manifest.txt`.
/// Rejects leading '/', '\', '..', empty components, and non-ASCII/control characters.
let isSafeDriverPath (path: string) : bool =
    if path.Length < 10 || path.Length > 128 then false
    elif not (startsWithAscii path "drivers/") then false
    elif not (endsWithAscii path ".rbo" || path = "drivers/manifest.txt") then false
    else
        let mutable ok = true
        let mutable i = 8
        let mutable prevDot = false
        while ok && i < path.Length do
            let c = path.[i]
            let n = int c
            let allowed =
                (n >= 97 && n <= 122) || (n >= 65 && n <= 90) || (n >= 48 && n <= 57) ||
                c = '.' || c = '-' || c = '_'
            if not allowed then ok <- false
            elif c = '.' && prevDot then ok <- false
            prevDot <- c = '.'
            i <- i + 1
        ok && path.[8] <> '.'

// ----------------------------------------------------------------------------
// Manifest Parsing (`drivers/manifest.txt`)
// ----------------------------------------------------------------------------

let parseDeviceMatch (token: string) : DeviceMatch option =
    let parts = splitChar ':' token
    match parts with
    | [ "pci"; vidS; didS ] ->
        match parseHexInt vidS 4, parseHexInt didS 4 with
        | Some v, Some d -> Some (PciId (uint16 v, uint16 d))
        | _ -> None
    | [ "pciclass"; cS; sS; "*" ] ->
        match parseHexInt cS 2, parseHexInt sS 2 with
        | Some c, Some s -> Some (PciClass (byte c, byte s, None))
        | _ -> None
    | [ "pciclass"; cS; sS; pS ] ->
        match parseHexInt cS 2, parseHexInt sS 2, parseHexInt pS 2 with
        | Some c, Some s, Some p -> Some (PciClass (byte c, byte s, Some (byte p)))
        | _ -> None
    | [ "usbclass"; cS; sS ] ->
        match parseHexInt cS 2, parseHexInt sS 2 with
        | Some c, Some s -> Some (UsbClass (byte c, byte s))
        | _ -> None
    | [ "acpi"; hid ] when hid.Length > 0 -> Some (AcpiHid hid)
    | [ "platform"; p ] when p.Length > 0 -> Some (Platform p)
    | _ -> None

let private splitKeyValue (tok: string) : (string * string) option =
    let mutable eq = -1
    let mutable i = 0
    while i < tok.Length && eq < 0 do
        if tok.[i] = '=' then eq <- i
        i <- i + 1
    if eq <= 0 || eq >= tok.Length - 1 then None
    else Some (tok.Substring(0, eq), tok.Substring(eq + 1, tok.Length - eq - 1))

let parseManifest (text: string) : Result<ParsedManifest, LoadError> =
    let mutable stubsSpec : RuntimeImageSpec option = None
    let mutable runtimeSpec : RuntimeImageSpec option = None
    let mutable driversRev : DriverManifestEntry list = []
    let mutable err : LoadError option = None
    let lines = splitLines text
    let rec loop remaining =
        match remaining with
        | [] -> ()
        | rawLine :: rest when err.IsNone ->
            let line = trimAscii rawLine
            if line.Length = 0 || line.[0] = '#' then
                loop rest
            else
                let tokens = splitChar ' ' line
                match tokens with
                | "RUNTIME" :: role :: rboPath :: kvTokens ->
                    if (role <> "stubs" && role <> "runtime") || not (isSafeDriverPath rboPath) then
                        err <- Some (ManifestParseError ("invalid RUNTIME entry: " + line))
                    else
                        let mutable digest : string option = None
                        let mutable badKv = false
                        for kv in kvTokens do
                            match splitKeyValue kv with
                            | Some ("sha256", hex) when isValidSha256Hex hex -> digest <- Some hex
                            | _ -> badKv <- true
                        if badKv then
                            err <- Some (ManifestParseError ("bad RUNTIME field: " + line))
                        else
                            let spec = { Role = role; RboPath = rboPath; ExpectedSha256 = digest }
                            if role = "stubs" then stubsSpec <- Some spec
                            else runtimeSpec <- Some spec
                | "DRIVER" :: name :: kvTokens ->
                    let mutable actorId = -1
                    let mutable rboPath = ""
                    let mutable heapBytes = 524288
                    let mutable bootCritical = false
                    let mutable digest : string option = None
                    let mutable matches : DeviceMatch list = []
                    let mutable badKv = false
                    for kv in kvTokens do
                        match splitKeyValue kv with
                        | Some ("actor", v) ->
                            match parseDecInt v with
                            | Some n when n > 0 -> actorId <- n
                            | _ -> badKv <- true
                        | Some ("path", v) when isSafeDriverPath v -> rboPath <- v
                        | Some ("heap", v) ->
                            match parseDecInt v with
                            | Some n when n >= 65536 && n <= 16777216 -> heapBytes <- n
                            | _ -> badKv <- true
                        | Some ("boot", "1") -> bootCritical <- true
                        | Some ("boot", "0") -> bootCritical <- false
                        | Some ("sha256", hex) when isValidSha256Hex hex -> digest <- Some hex
                        | Some ("match", mList) ->
                            let specs = splitChar ',' mList
                            let mutable mRev = []
                            for sp in specs do
                                match parseDeviceMatch sp with
                                | Some dm -> mRev <- dm :: mRev
                                | None -> badKv <- true
                            matches <- List.rev mRev
                        | _ -> badKv <- true
                    if badKv || name.Length = 0 || actorId <= 0 || rboPath.Length = 0 then
                        err <- Some (ManifestParseError ("invalid DRIVER entry: " + line))
                    else
                        let entry =
                            { Name = name
                              ActorId = actorId
                              RboPath = rboPath
                              ExpectedSha256 = digest
                              Matches = matches
                              HeapBytes = heapBytes
                              BootCritical = bootCritical }
                        driversRev <- entry :: driversRev
                | _ ->
                    err <- Some (ManifestParseError ("unknown manifest directive: " + line))
                loop rest
        | _ -> ()
    loop lines
    match err with
    | Some e -> Error e
    | None ->
        Ok { Stubs = stubsSpec; Runtime = runtimeSpec; Drivers = List.rev driversRev }

// ----------------------------------------------------------------------------
// Hardware Match Engine (with Specificity Ranking)
// ----------------------------------------------------------------------------

let private matchPciFact (dev: PciDeviceFact) (m: DeviceMatch) : int option =
    match m with
    | PciId (v, d) when dev.Vendor = v && dev.Device = d -> Some 100
    | PciClass (c, s, Some p) when dev.ClassCode = c && dev.SubClass = s && dev.ProgIf = p -> Some 80
    | PciClass (c, s, None) when dev.ClassCode = c && dev.SubClass = s -> Some 60
    | _ -> None

let private hasAnyPciMatch (devs: PciDeviceFact list) (m: DeviceMatch) : int option =
    let rec go best rem =
        match rem with
        | [] -> best
        | d :: tail ->
            let next =
                match matchPciFact d m, best with
                | Some s, Some b -> Some (if s > b then s else b)
                | Some s, None -> Some s
                | None, b -> b
            go next tail
    go None devs

let private hasAnyUsbMatch (devs: UsbDeviceFact list) (cls: byte) (sub: byte) : bool =
    let rec go rem =
        match rem with
        | [] -> false
        | d :: tail ->
            if d.ClassCode = cls && d.SubClass = sub then true
            else go tail
    go devs

let private containsIgnoreCase (items: string list) (target: string) : bool =
    let rec go rem =
        match rem with
        | [] -> false
        | x :: tail -> if equalsIgnoreCase x target then true else go tail
    go items

/// Evaluate specificity of a single DeviceMatch against HardwareInventory.
/// Specificity order: PciId (100) > PciClass+progIf (80) > PciClass (60) >
/// UsbClass (50) > AcpiHid (40) > Platform (30).
let matchDeviceSpecificity (inv: HardwareInventory) (m: DeviceMatch) : int option =
    match m with
    | PciId _ | PciClass _ -> hasAnyPciMatch inv.PciDevices m
    | UsbClass (cls, sub) ->
        if hasAnyUsbMatch inv.UsbDevices cls sub then Some 50 else None
    | AcpiHid hid ->
        if containsIgnoreCase inv.AcpiHids hid then Some 40 else None
    | Platform p ->
        if containsIgnoreCase inv.Platforms p then Some 30 else None

/// Returns highest matching specificity for an entry, or None if no hardware matches.
let matchEntry (inv: HardwareInventory) (entry: DriverManifestEntry) : int option =
    let rec go best rem =
        match rem with
        | [] -> best
        | m :: tail ->
            let next =
                match matchDeviceSpecificity inv m, best with
                | Some s, Some b -> Some (if s > b then s else b)
                | Some s, None -> Some s
                | None, b -> b
            go next tail
    go None entry.Matches

/// Select the highest-specificity driver entry matching a specific PCI device.
let selectBestPciDriver (entries: DriverManifestEntry list) (dev: PciDeviceFact) : DriverManifestEntry option =
    let scoreEntry (entry: DriverManifestEntry) : int option =
        let rec go best rem =
            match rem with
            | [] -> best
            | m :: tail ->
                let next =
                    match matchPciFact dev m, best with
                    | Some s, Some b -> Some (if s > b then s else b)
                    | Some s, None -> Some s
                    | None, b -> b
                go next tail
        go None entry.Matches
    let rec pick bestScore bestEntry rem =
        match rem with
        | [] -> bestEntry
        | e :: tail ->
            match scoreEntry e with
            | Some s when s > bestScore -> pick s (Some e) tail
            | _ -> pick bestScore bestEntry tail
    pick -1 None entries

// ----------------------------------------------------------------------------
// Fail-Closed Module Verification & Shared CodeImage Loader
// ----------------------------------------------------------------------------

let createService (store: ModuleStore) (inventory: HardwareInventory) (requireSha256: bool) (logFn: string -> unit) : DriverLoaderService =
    { Store = store
      Inventory = inventory
      RequireSha256 = requireSha256
      Log = logFn
      StubsSpec = None
      RuntimeSpec = None
      StubsImage = None
      RuntimeImage = None
      Manifest = []
      Loaded = []
      Instances = []
      NextInstanceId = 1
      SkippedCount = 0
      SkippedNames = [] }

let private verifyAndSealImage
    (svc: DriverLoaderService)
    (name: string)
    (rboPath: string)
    (expectedSha256: string option)
    : Result<DynRbo.CodeImage * int, LoadError> =
    if not (isSafeDriverPath rboPath) then
        Error (InvalidPath rboPath)
    else
        match expectedSha256 with
        | None when svc.RequireSha256 -> Error (MissingDigest name)
        | Some hex when not (isValidSha256Hex hex) -> Error (MissingDigest name)
        | _ ->
            match svc.Store.ReadFile rboPath with
            | None -> Error (MissingModule rboPath)
            | Some bytes ->
                let actualHex = svc.Store.HashSha256Hex bytes
                match expectedSha256 with
                | Some expected when actualHex <> expected ->
                    Error (DigestMismatch (name, expected, actualHex))
                | _ ->
                    match DynRbo.createCodeImage bytes with
                    | None -> Error (InvalidPurePic rboPath)
                    | Some img -> Ok (img, bytes.Length)

let private ensureRuntimeImages (svc: DriverLoaderService) : Result<DynRbo.CodeImage * DynRbo.CodeImage, LoadError> =
    match svc.StubsImage, svc.RuntimeImage with
    | Some s, Some r -> Ok (s, r)
    | _ ->
        match svc.StubsSpec, svc.RuntimeSpec with
        | Some sSpec, Some rSpec ->
            match verifyAndSealImage svc "driver-stubs" sSpec.RboPath sSpec.ExpectedSha256 with
            | Error e -> Error e
            | Ok (sImg, _) ->
                match verifyAndSealImage svc "driver-runtime" rSpec.RboPath rSpec.ExpectedSha256 with
                | Error e ->
                    DynRbo.releaseCodeImage sImg
                    Error e
                | Ok (rImg, _) ->
                    svc.StubsImage <- Some sImg
                    svc.RuntimeImage <- Some rImg
                    Ok (sImg, rImg)
        | _ -> Error (RuntimeUnavailable "manifest missing RUNTIME stubs/runtime entries")

let private findLoadedByActor (svc: DriverLoaderService) (actorId: int) : LoadedDriver option =
    let rec go (rem: LoadedDriver list) =
        match rem with
        | [] -> None
        | d :: tail -> if d.Entry.ActorId = actorId then Some d else go tail
    go svc.Loaded

let private findManifestByActor (svc: DriverLoaderService) (actorId: int) : DriverManifestEntry option =
    let rec go (rem: DriverManifestEntry list) =
        match rem with
        | [] -> None
        | e :: tail -> if e.ActorId = actorId then Some e else go tail
    go svc.Manifest

let private loadEntryImage (svc: DriverLoaderService) (entry: DriverManifestEntry) : Result<LoadedDriver, LoadError> =
    match ensureRuntimeImages svc with
    | Error e -> Error e
    | Ok _ ->
        match verifyAndSealImage svc entry.Name entry.RboPath entry.ExpectedSha256 with
        | Error e ->
            svc.Log ("[DRV-LOAD] REJECT " + entry.Name + " (" + entry.RboPath + ")")
            Error e
        | Ok (img, rawLen) ->
            let loaded =
                { Entry = entry
                  Image = img
                  TextBytes = DynRbo.codeImageTextLen img
                  RodataBytes = DynRbo.codeImageRoLen img
                  GotSlots = DynRbo.codeImageGotCount img
                  RawBytes = rawLen }
            svc.Loaded <- loaded :: svc.Loaded
            svc.Log
                ("[DRV-LOAD] loaded " + entry.Name + ".rbo shared-.text=0x"
                 + hexOfInt64 (DynRbo.codeImageBackingId img)
                 + " text=" + string loaded.TextBytes
                 + " rodata=" + string loaded.RodataBytes
                 + " got=" + string loaded.GotSlots
                 + " actor=" + string entry.ActorId)
            Ok loaded

/// Probe hardware inventory against a parsed manifest and load ONLY matching
/// non-boot-critical Pure-PIC v4 `.rbo` driver modules into shared CodeImages.
let probeAndLoadEntries (svc: DriverLoaderService) (parsed: ParsedManifest) : Result<int * int, LoadError> =
    svc.StubsSpec <- parsed.Stubs
    svc.RuntimeSpec <- parsed.Runtime
    svc.Manifest <- parsed.Drivers
    let mutable loadedCount = 0
    let mutable skippedCount = 0
    for entry in parsed.Drivers do
        if entry.BootCritical then
            svc.Log ("[DRV-LOAD] boot-critical " + entry.Name + " (in core image)")
        else
            match matchEntry svc.Inventory entry with
            | None ->
                skippedCount <- skippedCount + 1
                svc.SkippedCount <- svc.SkippedCount + 1
                svc.SkippedNames <- entry.Name :: svc.SkippedNames
                svc.Log ("[DRV-LOAD] skip " + entry.Name + " (no matching hardware)")
            | Some _ ->
                match loadEntryImage svc entry with
                | Ok _ -> loadedCount <- loadedCount + 1
                | Error _ -> ()
    Ok (loadedCount, skippedCount)

let probeAndLoadFromManifest (svc: DriverLoaderService) (manifestPath: string) : Result<int * int, LoadError> =
    if not (isSafeDriverPath manifestPath) then Error (InvalidPath manifestPath)
    else
        match svc.Store.ReadFile manifestPath with
        | None -> Error (MissingModule manifestPath)
        | Some rawBytes ->
            let chars = Array.zeroCreate<char> rawBytes.Length
            for i = 0 to rawBytes.Length - 1 do
                chars.[i] <- char (int rawBytes.[i])
            let text = System.String(chars)
            match parseManifest text with
            | Error e -> Error e
            | Ok parsed -> probeAndLoadEntries svc parsed

/// Instantiate a loaded Pure-PIC v4 driver into a fresh isolated DynHeap
/// sharing the immutable `.text`/`.rodata` CodeImages with a private RELRO `.got`.
let openActorInstance (svc: DriverLoaderService) (actorId: int) : Result<ActiveInstance, LoadError> =
    match findLoadedByActor svc actorId with
    | None -> Error (NotLoaded actorId)
    | Some drv ->
        match svc.StubsImage, svc.RuntimeImage with
        | Some sImg, Some rImg ->
            let semi = max 131072 drv.Entry.HeapBytes
            match DynRbo.openHeapFromImages semi DynRbo.defaultPermReserve sImg rImg with
            | None -> Error (HeapOpenFailed drv.Entry.Name)
            | Some heap ->
                match DynRbo.loadCodeImage heap drv.Entry.Name drv.Image [] true with
                | None ->
                    DynRbo.closeHeap heap
                    Error (InitFailed drv.Entry.Name)
                | Some modInfo ->
                    if DynRbo.getRoot heap 0 = 0L then
                        DynRbo.closeHeap heap
                        Error (InitFailed (drv.Entry.Name + ": missing root 0 closure"))
                    else
                        let id = svc.NextInstanceId
                        svc.NextInstanceId <- id + 1
                        let inst =
                            { InstanceId = id
                              ActorId = actorId
                              DriverName = drv.Entry.Name
                              Heap = heap
                              Module = modInfo
                              EntryPoint = heap.ClosureEntryAddr
                              RecordSlot = DynRbo.heapRecordSlot heap
                              ContextSlot = DynRbo.heapContextSlot heap }
                        svc.Instances <- inst :: svc.Instances
                        Ok inst
        | _ -> Error (RuntimeUnavailable "runtime images not loaded")

let callActorInstance (inst: ActiveInstance) (word: int64) : int64 option =
    DynRbo.callClosure inst.Heap 0 word 0L

/// Stop and tear down one active driver instance: closes its DynHeap, unmaps its
/// private RELRO `.got`, triggers cleaner teardown, and drops CodeImage refcounts.
let closeActorInstance (svc: DriverLoaderService) (instanceId: int) : bool =
    let rec remove (acc: ActiveInstance list) (rem: ActiveInstance list) =
        match rem with
        | [] -> None, List.rev acc
        | inst :: tail when inst.InstanceId = instanceId -> Some inst, (List.rev acc) @ tail
        | inst :: tail -> remove (inst :: acc) tail
    match remove [] svc.Instances with
    | None, _ -> false
    | Some inst, rest ->
        svc.Instances <- rest
        DynRbo.closeHeap inst.Heap
        true

/// Hot-unload a driver module: stops all active instances for `actorId`, unmaps
/// their private GOTs/heaps, and drops the loader's CodeImage reference (refs -> 0).
let unloadDriver (svc: DriverLoaderService) (actorId: int) : Result<int, LoadError> =
    let rec split (matching: ActiveInstance list) (keep: ActiveInstance list) (rem: ActiveInstance list) =
        match rem with
        | [] -> matching, List.rev keep
        | inst :: tail when inst.ActorId = actorId -> split (inst :: matching) keep tail
        | inst :: tail -> split matching (inst :: keep) tail
    let toClose, kept = split [] [] svc.Instances
    svc.Instances <- kept
    let mutable closed = 0
    for inst in toClose do
        DynRbo.closeHeap inst.Heap
        closed <- closed + 1
    let rec removeLoaded (acc: LoadedDriver list) (rem: LoadedDriver list) =
        match rem with
        | [] -> None, List.rev acc
        | d :: tail when d.Entry.ActorId = actorId -> Some d, (List.rev acc) @ tail
        | d :: tail -> removeLoaded (d :: acc) tail
    match removeLoaded [] svc.Loaded with
    | None, _ -> Error (NotLoaded actorId)
    | Some drv, rest ->
        svc.Loaded <- rest
        DynRbo.releaseCodeImage drv.Image
        svc.Log ("[DRV-LOAD] unloaded " + drv.Entry.Name + " actor=" + string actorId + " closed=" + string closed + " refs=0")
        Ok closed

/// Clean hot-restart: unloads any existing instances/image for `actorId` and
/// reloads + re-verifies SHA-256 + re-seals the Pure-PIC v4 `.rbo` from ModuleStore.
let reloadDriver (svc: DriverLoaderService) (actorId: int) : Result<LoadedDriver, LoadError> =
    match findManifestByActor svc actorId with
    | None -> Error (NotLoaded actorId)
    | Some entry ->
        if (findLoadedByActor svc actorId).IsSome then
            unloadDriver svc actorId |> ignore
        loadEntryImage svc entry

/// Query driver status: (state: 0=absent/skipped, 1=loaded; activeInstances; textBytes; gotSlots).
let queryDriver (svc: DriverLoaderService) (actorId: int) : struct (int * int * int * int) =
    let mutable active = 0
    for inst in svc.Instances do
        if inst.ActorId = actorId then active <- active + 1
    match findLoadedByActor svc actorId with
    | Some drv -> struct (1, active, drv.TextBytes, drv.GotSlots)
    | None -> struct (0, active, 0, 0)

/// Tear down every active instance and release every cached CodeImage (0 leaked pages).
let shutdownService (svc: DriverLoaderService) : unit =
    for inst in svc.Instances do
        DynRbo.closeHeap inst.Heap
    svc.Instances <- []
    for drv in svc.Loaded do
        DynRbo.releaseCodeImage drv.Image
    svc.Loaded <- []
    match svc.StubsImage with
    | Some img ->
        DynRbo.releaseCodeImage img
        svc.StubsImage <- None
    | None -> ()
    match svc.RuntimeImage with
    | Some img ->
        DynRbo.releaseCodeImage img
        svc.RuntimeImage <- None
    | None -> ()

// ----------------------------------------------------------------------------
// Freestanding Ring-0 Kernel Service Integration (Non-Special Process)
// ----------------------------------------------------------------------------

#if !RBO_HOST

/// Explicit read-only path allowlist granted to `driver-loader`'s attenuated FwPort.
let driverStoreAllowList : string[] =
    [| "drivers/manifest.txt"
       "drivers/driver-stubs.rbo"
       "drivers/driver-runtime.rbo"
       "drivers/driver-buttons.rbo"
       "drivers/driver-virtio-gpu.rbo"
       "drivers/driver-ps2.rbo"
       "drivers/driver-usb-hid.rbo"
       "drivers/driver-touchpad.rbo"
       "drivers/driver-intel-display.rbo"
       "drivers/driver-amd-display.rbo"
       "drivers/driver-vnet.rbo"
       "drivers/driver-hda.rbo"
       "drivers/driver-ec.rbo"
       "drivers/driver-rtw88.rbo"
       "drivers/driver-usb-nic.rbo" |]

let private makeFwModuleStore (fwCli: FwClient) : ModuleStore =
    let readFile (path: string) : byte[] option =
        let h = fwLoad fwCli path 20000000
        if h <= 0 then None
        else
            let len = bufLen h
            if len <= 0 || len > DynRbo.maxModuleBytes then
                bufRelease h
                None
            else
                let out = Array.zeroCreate<byte> len
                let mutable off = 0
                let mutable ok = true
                while ok && off < len do
                    let span = bufSpan h off
                    let take = min (len - off) span
                    let src = if take > 0 then bufAtPtr h off take else kptrNull
                    if kIsNull src then ok <- false
                    else
                        for i = 0 to take - 1 do
                            out.[off + i] <- byte (kRd8 src (i * 1<bytes>))
                        off <- off + take
                bufRelease h
                if ok then Some out else None
    { ReadFile = readFile
      HashSha256Hex = fun bytes -> Sha256Stream.hashHex bytes }

let private handleBrokerRequest (svc: DriverLoaderService) (broker: KPtr) : bool =
    if kIsNull broker then false
    elif kRd64 broker 8<bytes> <> rtDynBrokerStatePending then false
    else
        let op = kRd64 broker 16<bytes>
        let arg = kRd64 broker 24<bytes>
        if op = rtDynBrokerOpOpen then
            match openActorInstance svc (int arg) with
            | Ok inst ->
                svc.Log ("[DRV-LOAD] open " + inst.DriverName + " actor=" + string inst.ActorId + " inst=" + string inst.InstanceId)
                kWr64 broker 32<bytes> 1L
                kWr64 broker 40<bytes> (int64 inst.InstanceId)
                kWr64 broker 48<bytes> inst.EntryPoint
                kWr64 broker 56<bytes> inst.RecordSlot
                kWr64 broker 64<bytes> inst.ContextSlot
            | Error _ ->
                kWr64 broker 32<bytes> 0L
                kWr64 broker 40<bytes> 0L
                kWr64 broker 48<bytes> 0L
                kWr64 broker 56<bytes> 0L
                kWr64 broker 64<bytes> 0L
        elif op = rtDynBrokerOpClose then
            let ok = closeActorInstance svc (int arg)
            kWr64 broker 32<bytes> (if ok then 1L else 0L)
            kWr64 broker 40<bytes> 0L
            kWr64 broker 48<bytes> 0L
            kWr64 broker 56<bytes> 0L
            kWr64 broker 64<bytes> 0L
        else
            kWr64 broker 32<bytes> 0L
        dmaWmb ()
        kWr64 broker 8<bytes> rtDynBrokerStateReply
        true

let private handleControlChannel (svc: DriverLoaderService) (rx: RecvEndpoint) (tx: SendEndpoint) : unit =
    let length = trySync (endpointRecvEvent rx)
    if length >= 12 then
        let sender = endpointSenderForRecv rx
        match WireIpc.receive rx length with
        | None -> ()
        | Some frame ->
            match DriverLoaderProto.RequestCodec.tryDecode frame with
            | None -> WireIpc.discard frame
            | Some req ->
                let reply =
                    match req with
                    | DriverLoaderProto.OpenActor actorId ->
                        match openActorInstance svc actorId with
                        | Ok inst -> DriverLoaderProto.Opened (inst.InstanceId, inst.EntryPoint, inst.RecordSlot, inst.ContextSlot)
                        | Error _ -> DriverLoaderProto.Status (1, svc.Loaded.Length, svc.SkippedCount)
                    | DriverLoaderProto.CloseActor instId ->
                        let ok = closeActorInstance svc instId
                        DriverLoaderProto.Status ((if ok then 0 else 1), svc.Loaded.Length, svc.SkippedCount)
                    | DriverLoaderProto.UnloadDriver actorId ->
                        match unloadDriver svc actorId with
                        | Ok _ -> DriverLoaderProto.Status (0, svc.Loaded.Length, svc.SkippedCount)
                        | Error _ -> DriverLoaderProto.Status (1, svc.Loaded.Length, svc.SkippedCount)
                    | DriverLoaderProto.ReloadDriver actorId ->
                        match reloadDriver svc actorId with
                        | Ok _ -> DriverLoaderProto.Status (0, svc.Loaded.Length, svc.SkippedCount)
                        | Error _ -> DriverLoaderProto.Status (1, svc.Loaded.Length, svc.SkippedCount)
                    | DriverLoaderProto.QueryDriver actorId ->
                        let struct (st, active, textB, gotS) = queryDriver svc actorId
                        DriverLoaderProto.DriverInfo (actorId, st, active, textB, gotS)
                WireIpc.trySend tx sender (DriverLoaderProto.ReplyCodec.encode reply) |> ignore

let private driverLoaderProc (fwPort: FwPort, inventory: HardwareInventory, broker: KPtr, ctlRx: RecvEndpoint, ctlTx: SendEndpoint) =
    bufCapStrict ()
    let logFn (msg: string) = putS msg; nl ()
    let fwCli = fwClientOpen fwPort
    let store = makeFwModuleStore fwCli
    let svc = createService store inventory true logFn
    match probeAndLoadFromManifest svc "drivers/manifest.txt" with
    | Ok (loadedCount, skippedCount) ->
        putS "[DRV-LOAD] ready loaded="
        putd loadedCount
        putS " skipped="
        putd skippedCount
        nl ()
        if not (kIsNull broker) then
            kWr64 broker 72<bytes> (int64 (selfPid ()))
            dmaWmb ()
            kWr64 broker 88<bytes> 1L
        // Serve dynamic actor open/close and control-plane hot-unload/restart requests.
        while true do
            let handled = handleBrokerRequest svc broker
            if ctlRx <> 0L<recvendpoint> then
                handleControlChannel svc ctlRx ctlTx
            if not handled then
                syncUntil Never (deadlineInMs 2L<ms>) |> ignore
    | Error err ->
        putS "[DRV-LOAD] no dynamic manifest available; dynamic actors disabled\n"
        if not (kIsNull broker) then
            kWr64 broker 88<bytes> 2L
            kWr64 broker 8<bytes> rtDynBrokerStateOffline
        fwClosePort fwPort

/// Spawn the non-special Ring-0 `driver-loader` process with explicit attenuated
/// dependencies (read-only FwPort scoped to `drivers/*`, hardware inventory,
/// off-heap actor broker page, and optional control channel).
let startService
    (fwPort: FwPort)
    (inventory: HardwareInventory)
    (broker: KPtr)
    (ctlRx: RecvEndpoint)
    (ctlTx: SendEndpoint)
    : ProcIdentity =
    let wire child =
        match fwMovePort fwPort child false with
        | Some movedFw when fwPortValid movedFw ->
            let rx = if ctlRx <> 0L<recvendpoint> then endpointMoveRecv ctlRx child false else 0L<recvendpoint>
            let tx = if ctlTx <> 0L<sendendpoint> then endpointMoveSend ctlTx child false else 0L<sendendpoint>
            Some (movedFw, inventory, broker, rx, tx)
        | _ -> None
    spawnWithEndpointWiring "driver-loader" 0 (heapSize 4194304L<bytes>) 65536L<bytes> wire driverLoaderProc
#endif
