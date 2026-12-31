module Fonts

// ============================================================================
// Capability-isolated OS font provider ("Fonts/1").
//
// Zero ambient filesystem access and zero browser/UI knowledge. Callers hold
// an explicit Fonts.View bound to a FilterPolicy that can only be monotonically
// attenuated (narrowed) or revoked. Handles start at 3 so they never collide
// with legacy PCF bitmap handles 1/2.
//
// Boot pack format ("RBTF" v1, little-endian; built by scripts/mk_font_pack.py):
//   Header (12B): "RBTF" | version=1 (u32) | count (u32)
//   Entry: generic (u8) | italic (u8) | weight (u16) | familyLen (u16) | pad (u16)
//          | dataLen (u32) | familyUtf8 | ttfBytes
// ============================================================================

open Units
open Base
open Page
open Ipc
open HvBoot

[<Literal>]
let private MagicRbtf = 0x46544252 // "RBTF" little-endian

[<Literal>]
let private PackVersion = 1

[<Literal>]
let private MaxFaces = 64

[<Literal>]
let private MaxFaceBytes = 2097152

[<Literal>]
let private MaxBootPackPages = 2048 // 8 MiB

[<Literal>]
let private MaxBootPackBytes = 8388608

[<Literal>]
let private FirstHandle = 3

type GenericFamily =
    | SansSerif
    | Serif
    | Monospace
    | Other

type FontInfo =
    { Handle: int
      Family: string
      Generic: GenericFamily
      Weight: int
      Italic: bool
      Size: int }

type FilterPolicy =
    { AllowedGenerics: GenericFamily list option
      AllowedFamilies: string list option
      MaxWeight: int option
      AllowItalic: bool }

type private Entry =
    { Info: FontInfo
      Offset: int }

type Catalog =
    private
        { Pack: FrozenBuf
          Entries: Entry[]
          FaceSlabs: FrozenBuf[] }

/// Zero-copy read-only slab view of an allowed font face.
/// Carries a retained FrozenBuf reference + byte range — ZERO payload copies.
type FaceSlab =
    { Buffer: FrozenBuf
      Offset: int
      Length: int
      Info: FontInfo }

type View =
    private
        { Catalog: Catalog
          Policy: FilterPolicy
          mutable Revoked: bool }

let allowAll : FilterPolicy =
    { AllowedGenerics = None
      AllowedFamilies = None
      MaxWeight = None
      AllowItalic = true }

let filterByGenerics (generics: GenericFamily list) : FilterPolicy =
    { AllowedGenerics = Some generics
      AllowedFamilies = None
      MaxWeight = None
      AllowItalic = true }

let filterByFamilies (families: string list) : FilterPolicy =
    { AllowedGenerics = None
      AllowedFamilies = Some families
      MaxWeight = None
      AllowItalic = true }

let private lowerAscii (c: char) : char =
    if c >= 'A' && c <= 'Z' then char (int c + 32) else c

let private strEqCI (a: string) (b: string) : bool =
    if a.Length <> b.Length then false
    else
        let mutable same = true
        let mutable i = 0
        while same && i < a.Length do
            if lowerAscii a.[i] <> lowerAscii b.[i] then same <- false
            i <- i + 1
        same

let private bytesToStr (bytes: byte[]) (len: int) : string =
    if len <= 0 then ""
    else
        let tmp = pageAllocK ()
        if kIsNull tmp then ""
        else
            let n = min len 4095
            for i = 0 to n - 1 do
                kWr8 tmp (i * 1<bytes>) (int bytes.[i])
            let s = strFromBytes tmp (n * 1<bytes>)
            pageFreeK tmp
            s

let private intToDec (v: int) : string =
    if v = 0 then "0"
    else
        let mutable n = if v < 0 then -v else v
        let buf = Array.zeroCreate<byte> 16
        let mutable i = 16
        while n > 0 && i > 0 do
            i <- i - 1
            buf.[i] <- byte (48 + (n % 10))
            n <- n / 10
        if v < 0 && i > 0 then
            i <- i - 1
            buf.[i] <- 45uy
        let len = 16 - i
        let out = Array.zeroCreate<byte> len
        for j = 0 to len - 1 do out.[j] <- buf.[i + j]
        bytesToStr out len

let private strNormalizeFamily (raw: string) : string =
    let mutable lo = 0
    let mutable hi = raw.Length
    while lo < hi && (raw.[lo] = ' ' || raw.[lo] = '\t' || raw.[lo] = '"' || raw.[lo] = '\'') do
        lo <- lo + 1
    while hi > lo && (raw.[hi - 1] = ' ' || raw.[hi - 1] = '\t' || raw.[hi - 1] = '"' || raw.[hi - 1] = '\'') do
        hi <- hi - 1
    let n = hi - lo
    let buf = Array.zeroCreate<byte> n
    for i = 0 to n - 1 do buf.[i] <- byte (int (lowerAscii raw.[lo + i]) &&& 0x7F)
    bytesToStr buf n

let private endsWithCI (s: string) (suffix: string) : bool =
    if s.Length < suffix.Length then false
    else
        let start = s.Length - suffix.Length
        let mutable same = true
        let mutable i = 0
        while same && i < suffix.Length do
            if lowerAscii s.[start + i] <> lowerAscii suffix.[i] then same <- false
            i <- i + 1
        same

let private rdU8 (pack: FrozenBuf) (off: int) : int =
    bufFrozenRd8 pack (off * 1<bytes>)

let private rdU16 (pack: FrozenBuf) (off: int) : int =
    rdU8 pack off ||| (rdU8 pack (off + 1) <<< 8)

let private rdI32 (pack: FrozenBuf) (off: int) : int =
    rdU8 pack off
    ||| (rdU8 pack (off + 1) <<< 8)
    ||| (rdU8 pack (off + 2) <<< 16)
    ||| (rdU8 pack (off + 3) <<< 24)

let private genericOfTag (tag: int) : GenericFamily =
    match tag with
    | 0 -> SansSerif
    | 1 -> Serif
    | 2 -> Monospace
    | _ -> Other

let private genericTag (g: GenericFamily) : int =
    match g with
    | SansSerif -> 0
    | Serif -> 1
    | Monospace -> 2
    | Other -> 3

let private readUtf8Ascii (pack: FrozenBuf) (off: int) (len: int) : string =
    let buf = Array.zeroCreate<byte> len
    for i = 0 to len - 1 do
        buf.[i] <- byte (rdU8 pack (off + i))
    bytesToStr buf len

let readBootPack () : FrozenBuf =
    let struct (pg, pgSize) = fwBootPages "opt/fsc/fonts" (MaxBootPackPages * 1<pages>)
    if pg <> noFrozenBuf then pg
    elif pgSize = -1<bytes> then fwBootObject "opt/fsc/fonts" MaxBootPackBytes
    else noFrozenBuf

let openCatalog (pack: FrozenBuf) : Catalog option =
    if pack = noFrozenBuf then None
    else
        let total = bufFrozenLength pack
        if total < 12 || rdI32 pack 0 <> MagicRbtf || rdI32 pack 4 <> PackVersion then None
        else
            let count = rdI32 pack 8
            if count < 1 || count > MaxFaces then None
            else
                let entries = Array.zeroCreate<Entry> count
                let mutable pos = 12
                let mutable valid = true
                let mutable i = 0
                while valid && i < count do
                    if total - pos < 12 then valid <- false
                    else
                        let gen = genericOfTag (rdU8 pack pos)
                        let italic = rdU8 pack (pos + 1) <> 0
                        let weight = rdU16 pack (pos + 2)
                        let famLen = rdU16 pack (pos + 4)
                        let dataLen = rdI32 pack (pos + 8)
                        pos <- pos + 12
                        if famLen < 1 || famLen > 256 || famLen > total - pos ||
                           dataLen < 12 || dataLen > MaxFaceBytes then
                            valid <- false
                        else
                            let family = readUtf8Ascii pack pos famLen
                            pos <- pos + famLen
                            if dataLen > total - pos then valid <- false
                            else
                                let info =
                                    { Handle = FirstHandle + i
                                      Family = family
                                      Generic = gen
                                      Weight = weight
                                      Italic = italic
                                      Size = dataLen }
                                entries.[i] <- { Info = info; Offset = pos }
                                pos <- pos + dataLen
                    i <- i + 1
                if valid then
                    Some { Pack = pack; Entries = entries; FaceSlabs = Array.create count noFrozenBuf }
                else None

let private listContainsGeneric (xs: GenericFamily list) (g: GenericFamily) : bool =
    let t = genericTag g
    let mutable found = false
    let mutable rest = xs
    while not found && not rest.IsEmpty do
        if genericTag rest.Head = t then found <- true
        rest <- rest.Tail
    found

let private listContainsFamily (xs: string list) (name: string) : bool =
    let mutable found = false
    let mutable rest = xs
    while not found && not rest.IsEmpty do
        if strEqCI rest.Head name then found <- true
        rest <- rest.Tail
    found

let grant (catalog: Catalog) (policy: FilterPolicy) : View =
    { Catalog = catalog; Policy = policy; Revoked = false }

let attenuate (view: View) (extra: FilterPolicy) : View =
    let generics =
        match view.Policy.AllowedGenerics, extra.AllowedGenerics with
        | None, b -> b
        | a, None -> a
        | Some a, Some b -> Some (a |> List.filter (fun g -> listContainsGeneric b g))
    let families =
        match view.Policy.AllowedFamilies, extra.AllowedFamilies with
        | None, b -> b
        | a, None -> a
        | Some a, Some b -> Some (a |> List.filter (fun f -> listContainsFamily b f))
    let maxWeight =
        match view.Policy.MaxWeight, extra.MaxWeight with
        | None, b -> b
        | a, None -> a
        | Some a, Some b -> Some (min a b)
    { Catalog = view.Catalog
      Policy =
        { AllowedGenerics = generics
          AllowedFamilies = families
          MaxWeight = maxWeight
          AllowItalic = view.Policy.AllowItalic && extra.AllowItalic }
      Revoked = view.Revoked }

let revoke (view: View) : unit =
    view.Revoked <- true

let isRevoked (view: View) : bool =
    view.Revoked

let private isAllowed (view: View) (info: FontInfo) : bool =
    if view.Revoked then false
    else
        let genOk =
            match view.Policy.AllowedGenerics with
            | None -> true
            | Some gs -> listContainsGeneric gs info.Generic
        let famOk =
            match view.Policy.AllowedFamilies with
            | None -> true
            | Some fs -> listContainsFamily fs info.Family
        let weightOk =
            match view.Policy.MaxWeight with
            | None -> true
            | Some mw -> info.Weight <= mw
        let italicOk = view.Policy.AllowItalic || not info.Italic
        genOk && famOk && weightOk && italicOk

let list (view: View) : FontInfo[] =
    if view.Revoked then [||]
    else
        let out = ResizeArray<FontInfo>()
        for i = 0 to view.Catalog.Entries.Length - 1 do
            let info = view.Catalog.Entries.[i].Info
            if isAllowed view info then out.Add info
        out.ToArray()

let private scoreFace (targetFamily: string) (targetGeneric: GenericFamily option) (weight: int) (italic: bool) (info: FontInfo) : int =
    let tier =
        if targetFamily <> "" && strEqCI info.Family targetFamily then 3
        elif (match targetGeneric with Some g -> genericTag g = genericTag info.Generic | None -> false) then 2
        else 1
    let italicBonus = if info.Italic = italic then 1 else 0
    let sansFallback = if tier = 1 && genericTag info.Generic = genericTag SansSerif then 1 else 0
    let weightDist = abs (info.Weight - weight)
    tier * 100000 + sansFallback * 10000 + italicBonus * 2000 + max 0 (1999 - weightDist)

let private classifyGeneric (norm: string) : GenericFamily option =
    match norm with
    | "sans-serif" | "system-ui" | "ui-sans-serif" | "-apple-system" | "blinkmacsystemfont"
    | "segoe ui" | "roboto" | "arial" | "helvetica" | "helvetica neue"
    | "noto sans" | "liberation sans" | "dejavu sans" -> Some SansSerif
    | "serif" | "ui-serif" | "times" | "times new roman" | "georgia"
    | "liberation serif" | "dejavu serif" -> Some Serif
    | "monospace" | "ui-monospace" | "courier" | "courier new" | "consolas"
    | "menlo" | "monaco" | "sfmono-regular" | "liberation mono" | "dejavu sans mono" -> Some Monospace
    | _ -> None

let defaultFace (view: View) : FontInfo option =
    if view.Revoked then None
    else
        let mutable best : FontInfo option = None
        let mutable bestScore = -1
        for i = 0 to view.Catalog.Entries.Length - 1 do
            let info = view.Catalog.Entries.[i].Info
            if isAllowed view info then
                let s = scoreFace "" (Some SansSerif) 400 false info
                if s > bestScore then
                    bestScore <- s
                    best <- Some info
        best

let matchQuery (view: View) (family: string) (weight: int) (italic: bool) : FontInfo option =
    if view.Revoked then None
    else
        let norm = strNormalizeFamily family
        let gen = classifyGeneric norm
        let mutable best : FontInfo option = None
        let mutable bestScore = -1
        for i = 0 to view.Catalog.Entries.Length - 1 do
            let info = view.Catalog.Entries.[i].Info
            if isAllowed view info then
                let s = scoreFace norm gen weight italic info
                if s > bestScore then
                    bestScore <- s
                    best <- Some info
        best

/// Desktop UI face: upright Inter 400/600 when the view allows it, otherwise
/// the default family's regular or its closest match to 700. Callers attenuate
/// `view` to sans-serif; this never widens it.
let desktopFace (view: View) (bold: bool) : FontInfo option =
    match matchQuery view "Inter" (if bold then 600 else 400) false with
    | Some info when strEqCI info.Family "Inter" && not info.Italic -> Some info
    | _ ->
        match defaultFace view with
        | Some regular when bold -> matchQuery view regular.Family 700 false
        | regular -> regular

let matchSpec(view: View) (spec: string) : FontInfo option =
    let mutable s = spec
    let mutable italic = false
    let mutable weight = 400
    if endsWithCI s ":italic" then
        italic <- true
        s <- s.Substring(0, s.Length - 7)
    if endsWithCI s ":bold" then
        weight <- 700
        s <- s.Substring(0, s.Length - 5)
    matchQuery view s weight italic

let private findAllowedEntryIndex (view: View) (handle: int) : int =
    if view.Revoked then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < view.Catalog.Entries.Length && found < 0 do
            let e = view.Catalog.Entries.[i]
            if e.Info.Handle = handle && isAllowed view e.Info then
                found <- i
            i <- i + 1
        found

let private findAllowedEntry (view: View) (handle: int) : Entry option =
    let idx = findAllowedEntryIndex view handle
    if idx < 0 then None else Some view.Catalog.Entries.[idx]

let private isUnfilteredPolicy (p: FilterPolicy) : bool =
    p.AllowedGenerics.IsNone && p.AllowedFamilies.IsNone && p.MaxWeight.IsNone && p.AllowItalic

/// Return a retained read-only FrozenBuf containing ONLY the requested font face.
/// Materialized at most once per face directly from the boot pack via bulk `bufFrozenCopyOut`
/// (zero managed byte[], zero scalar kRd8/kWr8 loops) and cached for 0-copy reuse thereafter.
let openFaceFrozen (view: View) (handle: int) : FrozenBuf =
    let idx = findAllowedEntryIndex view handle
    if idx < 0 then noFrozenBuf
    else
        let cached = view.Catalog.FaceSlabs.[idx]
        if cached <> noFrozenBuf then
            if bufFrozenRetain cached then cached else noFrozenBuf
        else
            let e = view.Catalog.Entries.[idx]
            let len = e.Info.Size
            let h = bufAllocPrivate (max 1 len * 1<bytes>)
            if h = 0 then noFrozenBuf
            else
                let mutable ok = true
                let mutable off = 0
                while ok && off < len do
                    let n = min (len - off) (bufSpan h off)
                    let p = bufAtPtr h off n
                    if kIsNull p || not (bufFrozenCopyOut view.Catalog.Pack ((e.Offset + off) * 1<bytes>) p (n * 1<bytes>)) then
                        ok <- false
                    off <- off + n
                if not ok then
                    bufRelease h
                    noFrozenBuf
                else
                    bufSetLen h len
                    let frozen = bufFreeze h
                    if frozen = noFrozenBuf then
                        bufRelease h
                        noFrozenBuf
                    else
                        view.Catalog.FaceSlabs.[idx] <- frozen
                        if bufFrozenRetain frozen then frozen else noFrozenBuf

/// Map an allowed font face as a zero-copy read-only slab.
/// Unfiltered views map directly onto the boot pack FrozenBuf (0 copies even on first call);
/// attenuated views map onto the face's isolated cached RO FrozenBuf (0 copies on repeat,
/// zero cross-face data exposure). Caller releases with `releaseFaceSlab`.
let openFaceSlab (view: View) (handle: int) : FaceSlab option =
    match findAllowedEntry view handle with
    | None -> None
    | Some e ->
        if isUnfilteredPolicy view.Policy then
            if bufFrozenRetain view.Catalog.Pack then
                Some { Buffer = view.Catalog.Pack; Offset = e.Offset; Length = e.Info.Size; Info = e.Info }
            else None
        else
            let frozen = openFaceFrozen view handle
            if frozen = noFrozenBuf then None
            else Some { Buffer = frozen; Offset = 0; Length = e.Info.Size; Info = e.Info }

let releaseFaceSlab (slab: FaceSlab) : unit =
    bufFrozenRelease slab.Buffer

/// Open an allowed font face as a non-RAM-pinned read-only Blob/1 capability.
/// Reads directly from the boot pack FrozenBuf via extent-at-a-time `bufFrozenSliceBytes`
/// without temporary `bufAllocPrivate` bounce buffers or per-byte `kRd8` loops.
/// Revoking `view` immediately invalidates the returned Blob and all slices derived from it.
let openFaceBlob (view: View) (handle: int) : Blob.Blob option =
    match findAllowedEntry view handle with
    | None -> None
    | Some e ->
        let ct = "font/ttf"
        let total = int64 e.Info.Size
        let baseOff = e.Offset
        let statFn () =
            if view.Revoked || not (isAllowed view e.Info) then Blob.Err Blob.Revoked
            else Blob.Ok ({ Size = total; DigestHex = ""; ContentType = ct; ReadOnly = true } : Blob.BlobStat)
        let readAt (offset: int64) (len: int) =
            if view.Revoked || not (isAllowed view e.Info) then Blob.Err Blob.Revoked
            elif len = 0 then Blob.Ok [||]
            else
                match bufFrozenSliceBytes view.Catalog.Pack (baseOff + int offset) len with
                | Some out -> Blob.Ok out
                | None -> Blob.Err Blob.BackendError
        match Blob.createWithHooks total ct statFn None readAt with
        | Blob.Ok blob -> Some blob
        | Blob.Err _ -> None

let readSlice (view: View) (handle: int) (offset: int) (maxLen: int) : (byte[] * int) option =
    if offset < 0 || maxLen < 0 then None
    else
        match findAllowedEntry view handle with
        | None -> None
        | Some e ->
            match openFaceBlob view handle with
            | None -> None
            | Some blob ->
                match Blob.read blob (int64 offset) maxLen with
                | Blob.Ok bytes -> Some (bytes, e.Info.Size)
                | Blob.Err _ -> None

let readFace (view: View) (handle: int) : byte[] option =
    match readSlice view handle 0 MaxFaceBytes with
    | Some (bytes, _) -> Some bytes
    | None -> None

/// Largest face that a managed guest accepts, as in ShellWire.MaxFaceBytes.
[<Literal>]
let private MaxUiFaceBytes = 524288

/// The raw files of upright Inter 400 and 600, for managed guests. None unless the
/// view allows both of exactly these faces and each is at most 512 KiB: unlike
/// desktopFace, this never substitutes another face. The caller owns the copies.
let uiFaces (view: View) : (byte[] * byte[]) option =
    let inter =
        attenuate view
            { AllowedGenerics = Some [SansSerif]
              AllowedFamilies = Some ["Inter"]
              MaxWeight = Some 600
              AllowItalic = false }
    let find (weight: int) : FontInfo option =
        match matchQuery inter "Inter" weight false with
        | Some info when info.Weight = weight && info.Size <= MaxUiFaceBytes -> Some info
        | _ -> None
    match find 400, find 600 with
    | Some (regular: FontInfo), Some (semibold: FontInfo) ->
        let regularBytes : byte[] option = readFace inter regular.Handle
        let semiboldBytes : byte[] option = readFace inter semibold.Handle
        match regularBytes, semiboldBytes with
        | Some (r: byte[]), Some (s: byte[]) when r.Length = regular.Size && s.Length = semibold.Size -> Some (r, s)
        | _ -> None
    | _ -> None

// Report what was actually opened, not just the catalog's preferred match.
let logSelection (role: string) (selected: FontInfo option) (fallback: string) =
    putS "[FONT] "; putS role
    match selected with
    | Some info ->
        putS " family="; putS info.Family
        putS " weight="; putd info.Weight
        if info.Italic then putS " italic"
        putS " handle="; putd info.Handle
    | None ->
        putS " fallback="; putS fallback
    nl ()

let private formatInfo (info: FontInfo) : string =
    intToDec info.Handle + "|" + info.Family + "|" + intToDec info.Weight + "|" + (if info.Italic then "1" else "0")

let formatList (view: View) : string =
    let items = list view
    let mutable s = ""
    for i = 0 to items.Length - 1 do
        if i > 0 then s <- s + "\n"
        s <- s + formatInfo items.[i]
    s

let formatMatch (view: View) (spec: string) : string =
    match matchSpec view spec with
    | Some info -> formatInfo info
    | None -> ""

let formatMatchBytes (view: View) (specBytes: byte[]) : string =
    formatMatch view (bytesToStr specBytes specBytes.Length)

let freezeBytes (data: byte[]) : FrozenBuf =
    let len = data.Length
    let h = bufAllocPrivate (max 1 len * 1<bytes>)
    if h = 0 then noFrozenBuf
    else
        let mutable off = 0
        while off < len do
            let n = min (len - off) (bufSpan h off)
            let p = bufAtPtr h off n
            kCopyArrayBytes p data off n
            off <- off + n
        bufSetLen h len
        let frozen = bufFreeze h
        if frozen = noFrozenBuf then bufRelease h
        frozen

let capRpcService (view: View) : CapRpc.Value =
    CapRpc.service "Fonts/1" [|
        CapRpc.methodOf 2 "default" CapRpc.emptyKind CapRpc.wordKind (fun _ ->
            if view.Revoked then CapRpc.Error CapRpc.denied
            else
                match defaultFace view with
                | Some info -> CapRpc.Word (int64 info.Handle)
                | None -> CapRpc.Word 0L)
        CapRpc.methodOf 3 "match" CapRpc.textKind CapRpc.textKind (fun arg ->
            if view.Revoked then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Text spec -> CapRpc.Text (formatMatch view spec)
                | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 4 "list" CapRpc.emptyKind CapRpc.textKind (fun _ ->
            if view.Revoked then CapRpc.Error CapRpc.denied
            else CapRpc.Text (formatList view))
        CapRpc.methodOf 5 "read" CapRpc.wordKind CapRpc.bytesKind (fun arg ->
            if view.Revoked then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Word h ->
                    // Zero-copy RO FrozenBuf slab (cached per face; 0 byte[] copies!)
                    let frozen = openFaceFrozen view (int h)
                    if frozen = noFrozenBuf then CapRpc.Error CapRpc.denied
                    else CapRpc.Bytes frozen
                | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 6 "open" CapRpc.wordKind CapRpc.objectKind (fun arg ->
            if view.Revoked then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Word h ->
                    match openFaceBlob view (int h) with
                    | Some blob -> Blob.capRpcService blob
                    | None -> CapRpc.Error CapRpc.denied
                | _ -> CapRpc.Error CapRpc.badType)
    |]

/// The raw file of upright JetBrains Mono 400, for managed guests that edit text.
/// None unless the view allows exactly this face and it is at most 512 KiB; like
/// uiFaces, this never substitutes another face. The caller owns the copy.
let monoFace (view: View) : byte[] option =
    let mono =
        attenuate view
            { AllowedGenerics = Some [Monospace]
              AllowedFamilies = Some ["JetBrains Mono"]
              MaxWeight = Some 400
              AllowItalic = false }
    match matchQuery mono "JetBrains Mono" 400 false with
    | Some (info: FontInfo) when info.Weight = 400 && info.Size <= MaxUiFaceBytes ->
        let data : byte[] option = readFace mono info.Handle
        match data with
        | Some (bytes: byte[]) when bytes.Length = info.Size -> data
        | _ -> None
    | _ -> None
