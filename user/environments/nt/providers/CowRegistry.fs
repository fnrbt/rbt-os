/// Pure-F# Per-Profile Virtual CoW Registry for rbt_nt.dll.
///
/// Architecture:
/// - 100% pure F# compiled directly by rbtc (zero C production code).
/// - Small metadata, registry keys, names, and small values (<= InlineBlobThreshold bytes)
///   live as typed F# values in rbt_nt.dll's unified managed heap.
/// - Large binary/value blobs (> InlineBlobThreshold bytes) and bulk snapshot buffers stay
///   strictly OFF-HEAP (raw unmanaged memory via registered VirtualAlloc/PAL callbacks, an
///   unmanaged slab with deterministic free-list reuse, or Marshal.AllocHGlobal under HOST_TEST)
///   and are deterministically freed on overwrite, delete, key removal, or store disposal.
/// - Read-only synthetic provider view synthesized from granted fragments (XAudio2, DirectInput8,
///   DirectSound, DirectX, Winsock catalog, Windows NT CurrentVersion 10.0).
/// - Isolated per-app CoW overlay with tombstones, opaque recreated keys, capability enforcement
///   on sensitive system keys (Run, RunOnce, Image File Execution Options, KnownDLLs, Services),
///   and deterministic FNV-1a checksummed off-heap snapshot streaming for NtProfile / CowFS.
module CowRegistry

open Win10Core

#if HOST_TEST
open System.Runtime.InteropServices
#endif

// ============================================================================
// Win32 Registry constants
// ============================================================================

[<Literal>]
let HkeyClassesRoot = 0x80000000L
[<Literal>]
let HkeyCurrentUser = 0x80000001L
[<Literal>]
let HkeyLocalMachine = 0x80000002L
[<Literal>]
let HkeyUsers = 0x80000003L

[<Literal>]
let RegNone = 0u
[<Literal>]
let RegSz = 1u
[<Literal>]
let RegExpandSz = 2u
[<Literal>]
let RegBinary = 3u
[<Literal>]
let RegDword = 4u
[<Literal>]
let RegMultiSz = 7u
[<Literal>]
let RegQword = 11u

[<Literal>]
let RegCreatedNewKey = 1
[<Literal>]
let RegOpenedExistingKey = 2

[<Literal>]
let RegSuccess = 0L
[<Literal>]
let RegFileNotFound = 2L
[<Literal>]
let RegAccessDenied = 5L
[<Literal>]
let RegInvalidHandle = 6L
[<Literal>]
let RegNotEnoughMemory = 8L
[<Literal>]
let RegInvalidParameter = 87L
[<Literal>]
let RegMoreData = 234L
[<Literal>]
let RegNoMoreItems = 259L
[<Literal>]
let RegKeyDeleted = 1018L

// SAM access masks
[<Literal>]
let KeyQueryValue = 0x0001L
[<Literal>]
let KeySetValue = 0x0002L
[<Literal>]
let KeyCreateSubKey = 0x0004L
[<Literal>]
let KeyEnumerateSubKeys = 0x0008L
[<Literal>]
let KeyRead = 0x20019L
[<Literal>]
let KeyWrite = 0x20006L
[<Literal>]
let KeyAllAccess = 0xF003FL
[<Literal>]
let DeleteRight = 0x10000L
[<Literal>]
let WriteMask = 0x00010006L // KEY_SET_VALUE | KEY_CREATE_SUB_KEY | DELETE

[<Literal>]
let MaxRegPathChars = 4096
[<Literal>]
let MaxRegValueBytes = 1048576

/// Values up to 256 bytes remain inline in the unified F# heap; larger blobs are
/// stored strictly off-heap in raw unmanaged memory and deterministically freed.
[<Literal>]
let InlineBlobThreshold = 256

// Snapshot binary header: "RBTR" (little-endian 0x52544252)
[<Literal>]
let SnapshotMagic = 0x52544252u
[<Literal>]
let SnapshotVersion = 1u

// ============================================================================
// Off-Heap Large Blob Allocator (VirtualAlloc/PAL callback, slab, or HOST_TEST)
// ============================================================================

type private FreeBlock =
    { mutable Addr: int64
      mutable Size: int64
      mutable Active: bool }

let mutable private offHeapAllocFn = 0L  // int64 (bytes: int64) -> addr (0 on failure)
let mutable private offHeapFreeFn = 0L   // int64 (addr: int64, bytes: int64) -> status
let mutable private offHeapSlabBase = 0L
let mutable private offHeapSlabSize = 0L
let mutable private offHeapSlabCursor = 0L
let mutable private slabFreeList : FreeBlock[] =
    Array.init 32 (fun _ -> { Addr = 0L; Size = 0L; Active = false })

let mutable private liveOffHeapAllocations = 0
let mutable private liveOffHeapTotalBytes = 0L

let liveOffHeapCount () : int = liveOffHeapAllocations
let liveOffHeapBytes () : int64 = liveOffHeapTotalBytes

let private align16 (n: int64) : int64 = (n + 15L) &&& (-16L)

let offHeapAlloc (byteLen: int) : int64 =
    if byteLen <= 0 then 0L
    else
        let size = align16 (int64 byteLen)
        let addr =
            if offHeapAllocFn <> 0L then
                callRaw1 offHeapAllocFn size
            elif offHeapSlabBase <> 0L then
                // First-fit from deterministic free list
                let mutable found = 0L
                let mutable i = 0
                while i < slabFreeList.Length && found = 0L do
                    let blk = slabFreeList.[i]
                    if blk.Active && blk.Size >= size then
                        found <- blk.Addr
                        if blk.Size = size then
                            blk.Active <- false
                            blk.Addr <- 0L
                            blk.Size <- 0L
                        else
                            blk.Addr <- blk.Addr + size
                            blk.Size <- blk.Size - size
                    i <- i + 1
                if found <> 0L then found
                elif offHeapSlabCursor + size <= offHeapSlabSize then
                    let a = offHeapSlabBase + offHeapSlabCursor
                    offHeapSlabCursor <- offHeapSlabCursor + size
                    a
                else 0L
            else
#if HOST_TEST
                int64 (Marshal.AllocHGlobal(int size))
#else
                0L
#endif
        if addr <> 0L then
            liveOffHeapAllocations <- liveOffHeapAllocations + 1
            liveOffHeapTotalBytes <- liveOffHeapTotalBytes + int64 byteLen
        addr

let offHeapFree (addr: int64) (byteLen: int) : unit =
    if addr <> 0L && byteLen > 0 then
        let size = align16 (int64 byteLen)
        if offHeapFreeFn <> 0L then
            callRaw2 offHeapFreeFn addr size |> ignore
        elif offHeapSlabBase <> 0L && addr >= offHeapSlabBase && addr < offHeapSlabBase + offHeapSlabSize then
            let mutable slot = -1
            let mutable i = 0
            while i < slabFreeList.Length && slot < 0 do
                if not slabFreeList.[i].Active then slot <- i
                i <- i + 1
            if slot < 0 then
                let oldLen = slabFreeList.Length
                let grown = Array.init (oldLen * 2) (fun idx ->
                    if idx < oldLen then slabFreeList.[idx]
                    else { Addr = 0L; Size = 0L; Active = false })
                slabFreeList <- grown
                slot <- oldLen
            slabFreeList.[slot].Active <- true
            slabFreeList.[slot].Addr <- addr
            slabFreeList.[slot].Size <- size
        else
#if HOST_TEST
            Marshal.FreeHGlobal(nativeint addr)
#else
            ()
#endif
        if liveOffHeapAllocations > 0 then
            liveOffHeapAllocations <- liveOffHeapAllocations - 1
        if liveOffHeapTotalBytes >= int64 byteLen then
            liveOffHeapTotalBytes <- liveOffHeapTotalBytes - int64 byteLen
        else
            liveOffHeapTotalBytes <- 0L

let private copyNativeBytes (dst: int64) (src: int64) (count: int) : unit =
    let mutable i = 0
    while i + 8 <= count do
        ptrWrite64 (dst + int64 i) (ptrRead64 (src + int64 i))
        i <- i + 8
    while i < count do
        ptrWrite8 (dst + int64 i) (ptrRead8 (src + int64 i))
        i <- i + 1

let private copyManagedToNative (dst: int64) (src: byte[]) (count: int) : unit =
    let mutable i = 0
    while i < count do
        ptrWrite8 (dst + int64 i) (int src.[i])
        i <- i + 1

let private copyNativeToManaged (src: int64) (count: int) : byte[] =
    let dst = Array.zeroCreate<byte> count
    let mutable i = 0
    while i < count do
        dst.[i] <- byte (ptrRead8 (src + int64 i) &&& 0xFF)
        i <- i + 1
    dst

// ============================================================================
// Pure-F# string & UTF-16LE helpers (zero BCL dependency for rbtc compatibility)
// ============================================================================

let private upperCharCode (c: int) : int =
    if c >= 97 && c <= 122 then c - 32 else c

let private foldAscii (s: string) : string =
    let n = s.Length
    let chars = Array.zeroCreate<char> n
    let mutable i = 0
    while i < n do
        let code = int s.[i]
        chars.[i] <- char (upperCharCode code)
        i <- i + 1
    System.String(chars)

let private compareOrdinal (a: string) (b: string) : int =
    let na = a.Length
    let nb = b.Length
    let lim = if na < nb then na else nb
    let mutable i = 0
    let mutable cmp = 0
    while i < lim && cmp = 0 do
        let ca = int a.[i]
        let cb = int b.[i]
        if ca < cb then cmp <- -1
        elif ca > cb then cmp <- 1
        i <- i + 1
    if cmp <> 0 then cmp
    elif na < nb then -1
    elif na > nb then 1
    else 0

let private startsWith (s: string) (prefix: string) : bool =
    if prefix.Length > s.Length then false
    else
        let mutable i = 0
        let mutable ok = true
        while i < prefix.Length && ok do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

let private substring (s: string) (start: int) (length: int) : string =
    if length <= 0 then ""
    else
        let chars = Array.zeroCreate<char> length
        let mutable i = 0
        while i < length do
            chars.[i] <- s.[start + i]
            i <- i + 1
        System.String(chars)

let private lastBackslash (s: string) : int =
    let mutable i = s.Length - 1
    let mutable pos = -1
    while i >= 0 && pos < 0 do
        if s.[i] = '\\' then pos <- i
        i <- i - 1
    pos

let private parentOf (path: string) : string =
    let pos = lastBackslash path
    if pos < 0 then "" else substring path 0 pos

let private leafOf (path: string) : string =
    let pos = lastBackslash path
    if pos < 0 then path else substring path (pos + 1) (path.Length - pos - 1)

let private stringToUtf16LeBytes (s: string) (includeNull: bool) : byte[] =
    let count = s.Length + (if includeNull then 1 else 0)
    let buf = Array.zeroCreate<byte> (count * 2)
    let mutable i = 0
    while i < s.Length do
        let u = int s.[i]
        buf.[2 * i] <- byte (u &&& 0xFF)
        buf.[2 * i + 1] <- byte ((u >>> 8) &&& 0xFF)
        i <- i + 1
    buf

let private dwordBytes (v: uint32) : byte[] =
    [| byte (v &&& 0xFFu)
       byte ((v >>> 8) &&& 0xFFu)
       byte ((v >>> 16) &&& 0xFFu)
       byte ((v >>> 24) &&& 0xFFu) |]

let private cloneBytes (src: byte[]) : byte[] =
    let dst = Array.zeroCreate<byte> src.Length
    let mutable i = 0
    while i < src.Length do
        dst.[i] <- src.[i]
        i <- i + 1
    dst

let private readUtf16String (ptr: int64) : string =
    if ptr = 0L then ""
    else
        let mutable len = 0
        while len < MaxRegPathChars && ptrRead16 (ptr + int64 len * 2L) <> 0 do
            len <- len + 1
        let chars = Array.zeroCreate<char> len
        let mutable i = 0
        while i < len do
            chars.[i] <- char (ptrRead16 (ptr + int64 i * 2L))
            i <- i + 1
        System.String(chars)

let private writeUtf16ToPtr (ptr: int64) (s: string) : unit =
    let mutable i = 0
    while i < s.Length do
        ptrWrite16 (ptr + int64 i * 2L) (int s.[i])
        i <- i + 1
    ptrWrite16 (ptr + int64 s.Length * 2L) 0

/// Normalizes a relative subkey path: strips leading/trailing backslashes and collapses repeats.
/// Returns None if the path contains invalid NUL or exceeds length limits.
let private normalizeSubKey (raw: string) : string option =
    if raw.Length > MaxRegPathChars then None
    else
        let chars = Array.zeroCreate<char> raw.Length
        let mutable outLen = 0
        let mutable prevSlash = true
        let mutable valid = true
        let mutable i = 0
        while i < raw.Length && valid do
            let c = raw.[i]
            if c = '\000' then
                valid <- false
            elif c = '\\' || c = '/' then
                if not prevSlash then
                    chars.[outLen] <- '\\'
                    outLen <- outLen + 1
                    prevSlash <- true
            else
                chars.[outLen] <- c
                outLen <- outLen + 1
                prevSlash <- false
            i <- i + 1
        if not valid then None
        else
            if outLen > 0 && chars.[outLen - 1] = '\\' then
                outLen <- outLen - 1
            if outLen = 0 then Some ""
            else
                let trimmed = Array.zeroCreate<char> outLen
                let mutable j = 0
                while j < outLen do
                    trimmed.[j] <- chars.[j]
                    j <- j + 1
                Some (System.String(trimmed))

let private combinePath (basePath: string) (subKey: string) : string =
    if subKey.Length = 0 then basePath
    elif basePath.Length = 0 then subKey
    else basePath + "\\" + subKey

// ============================================================================
// Domain types (with hybrid Inline / OffHeap value payload)
// ============================================================================

type CapabilityPolicy =
    | DenySensitive
    | AppPrivateVirtualize

type ProviderGrants =
    { EnableXAudio2: bool
      EnableDirectInput8: bool
      EnableDirectSound: bool
      EnableWinsock: bool
      EnableDirectX: bool }

let defaultGrants : ProviderGrants =
    { EnableXAudio2 = true
      EnableDirectInput8 = true
      EnableDirectSound = true
      EnableWinsock = true
      EnableDirectX = true }

type OffHeapBlob =
    { Addr: int64
      Length: int
      mutable Freed: bool }

type ValuePayload =
    | Inline of byte[]
    | OffHeap of OffHeapBlob

type RegValue =
    { Name: string
      FoldedName: string
      RegType: uint32
      Payload: ValuePayload }

let payloadLength (payload: ValuePayload) : int =
    match payload with
    | Inline bytes -> bytes.Length
    | OffHeap blob -> blob.Length

let isOffHeapPayload (payload: ValuePayload) : bool =
    match payload with
    | OffHeap _ -> true
    | Inline _ -> false

let private releasePayload (payload: ValuePayload) : unit =
    match payload with
    | Inline _ -> ()
    | OffHeap blob ->
        if not blob.Freed then
            blob.Freed <- true
            offHeapFree blob.Addr blob.Length

let private payloadFromNativePtr (srcPtr: int64) (byteLen: int) : ValuePayload option =
    if byteLen <= InlineBlobThreshold then
        if byteLen = 0 then Some (Inline [||])
        else Some (Inline (copyNativeToManaged srcPtr byteLen))
    else
        let addr = offHeapAlloc byteLen
        if addr = 0L then None
        else
            copyNativeBytes addr srcPtr byteLen
            Some (OffHeap { Addr = addr; Length = byteLen; Freed = false })

let private payloadFromBytes (data: byte[]) : ValuePayload option =
    if data.Length <= InlineBlobThreshold then
        Some (Inline (cloneBytes data))
    else
        let addr = offHeapAlloc data.Length
        if addr = 0L then None
        else
            copyManagedToNative addr data data.Length
            Some (OffHeap { Addr = addr; Length = data.Length; Freed = false })

let copyPayloadToNative (payload: ValuePayload) (dstPtr: int64) : unit =
    match payload with
    | Inline bytes -> copyManagedToNative dstPtr bytes bytes.Length
    | OffHeap blob -> copyNativeBytes dstPtr blob.Addr blob.Length

let payloadToManagedBytes (payload: ValuePayload) : byte[] =
    match payload with
    | Inline bytes -> cloneBytes bytes
    | OffHeap blob -> copyNativeToManaged blob.Addr blob.Length

type ProviderKey =
    { DisplayPath: string
      FoldedPath: string
      ParentFolded: string
      LeafName: string
      mutable Values: RegValue[]
      mutable ValueCount: int }

type OverlayKey =
    { DisplayPath: string
      FoldedPath: string
      ParentFolded: string
      LeafName: string
      mutable Opaque: bool
      mutable VolatilePrivate: bool
      mutable Values: RegValue[]
      mutable ValueCount: int
      mutable ValueTombstones: string[]
      mutable ValueTombstoneCount: int }

type OpenHandle =
    { mutable Active: bool
      mutable Handle: int64
      mutable DisplayPath: string
      mutable FoldedPath: string
      mutable Access: int64 }

type RegistryStore =
    { Grants: ProviderGrants
      mutable Policy: CapabilityPolicy
      mutable ProviderKeys: ProviderKey[]
      mutable ProviderKeyCount: int
      mutable OverlayKeys: OverlayKey[]
      mutable OverlayKeyCount: int
      mutable KeyTombstones: string[]
      mutable KeyTombstoneCount: int
      mutable Handles: OpenHandle[]
      mutable NextHandleId: int64
      mutable DeniedWriteCount: int }

let private releaseOverlayKey (ok: OverlayKey) : unit =
    let mutable i = 0
    while i < ok.ValueCount do
        releasePayload ok.Values.[i].Payload
        i <- i + 1
    ok.ValueCount <- 0

/// Deterministically frees every off-heap blob held by a RegistryStore's overlay.
let disposeStore (store: RegistryStore) : unit =
    let mutable i = 0
    while i < store.OverlayKeyCount do
        releaseOverlayKey store.OverlayKeys.[i]
        i <- i + 1
    store.OverlayKeyCount <- 0
    store.KeyTombstoneCount <- 0
    let mutable h = 0
    while h < store.Handles.Length do
        store.Handles.[h].Active <- false
        h <- h + 1

// ============================================================================
// Sensitive system key policy
// ============================================================================

let private sensitivePrefixes : string[] =
    [| "HKLM\\SOFTWARE\\MICROSOFT\\WINDOWS\\CURRENTVERSION\\RUN"
       "HKLM\\SOFTWARE\\MICROSOFT\\WINDOWS\\CURRENTVERSION\\RUNONCE"
       "HKLM\\SOFTWARE\\MICROSOFT\\WINDOWS NT\\CURRENTVERSION\\IMAGE FILE EXECUTION OPTIONS"
       "HKLM\\SYSTEM\\CURRENTCONTROLSET\\CONTROL\\SESSION MANAGER\\KNOWNDLLS"
       "HKLM\\SYSTEM\\CURRENTCONTROLSET\\SERVICES"
       "HKCU\\SOFTWARE\\MICROSOFT\\WINDOWS\\CURRENTVERSION\\RUN"
       "HKCU\\SOFTWARE\\MICROSOFT\\WINDOWS\\CURRENTVERSION\\RUNONCE" |]

let isSensitivePath (foldedPath: string) : bool =
    let mutable i = 0
    let mutable hit = false
    while i < sensitivePrefixes.Length && not hit do
        let p = sensitivePrefixes.[i]
        if foldedPath = p || (foldedPath.Length > p.Length && startsWith foldedPath p && foldedPath.[p.Length] = '\\') then
            hit <- true
        i <- i + 1
    hit

// ============================================================================
// Synthetic Read-Only Provider Synthesis (from granted fragments)
// ============================================================================

let private findProviderKey (store: RegistryStore) (foldedPath: string) : int =
    let mutable i = 0
    let mutable found = -1
    while i < store.ProviderKeyCount && found < 0 do
        if store.ProviderKeys.[i].FoldedPath = foldedPath then found <- i
        i <- i + 1
    found

let rec private ensureProviderPath (store: RegistryStore) (displayPath: string) : int =
    let folded = foldAscii displayPath
    let existing = findProviderKey store folded
    if existing >= 0 then existing
    else
        let parentDisp = parentOf displayPath
        if parentDisp.Length > 0 then
            ensureProviderPath store parentDisp |> ignore
        let idx = store.ProviderKeyCount
        if idx = store.ProviderKeys.Length then
            let grown = Array.zeroCreate<ProviderKey> (store.ProviderKeys.Length * 2)
            let mutable i = 0
            while i < idx do
                grown.[i] <- store.ProviderKeys.[i]
                i <- i + 1
            store.ProviderKeys <- grown
        store.ProviderKeys.[idx] <-
            { DisplayPath = displayPath
              FoldedPath = folded
              ParentFolded = foldAscii parentDisp
              LeafName = leafOf displayPath
              Values = Array.zeroCreate<RegValue> 4
              ValueCount = 0 }
        store.ProviderKeyCount <- idx + 1
        idx

let private putProviderValue (store: RegistryStore) (displayPath: string) (name: string) (regType: uint32) (data: byte[]) : unit =
    let kIdx = ensureProviderPath store displayPath
    let key = store.ProviderKeys.[kIdx]
    let foldedName = foldAscii name
    let mutable i = 0
    let mutable found = -1
    while i < key.ValueCount && found < 0 do
        if key.Values.[i].FoldedName = foldedName then found <- i
        i <- i + 1
    let v = { Name = name; FoldedName = foldedName; RegType = regType; Payload = Inline (cloneBytes data) }
    if found >= 0 then
        key.Values.[found] <- v
    else
        if key.ValueCount = key.Values.Length then
            let grown = Array.zeroCreate<RegValue> (key.Values.Length * 2)
            let mutable j = 0
            while j < key.ValueCount do
                grown.[j] <- key.Values.[j]
                j <- j + 1
            key.Values <- grown
        key.Values.[key.ValueCount] <- v
        key.ValueCount <- key.ValueCount + 1

let private putProviderSz (store: RegistryStore) (path: string) (name: string) (text: string) : unit =
    putProviderValue store path name RegSz (stringToUtf16LeBytes text true)

let private putProviderDword (store: RegistryStore) (path: string) (name: string) (value: uint32) : unit =
    putProviderValue store path name RegDword (dwordBytes value)

let private addClsid (store: RegistryStore) (clsid: string) (description: string) (dllPath: string) : unit =
    let hkcrKey = "HKCR\\CLSID\\" + clsid
    let hklmKey = "HKLM\\SOFTWARE\\Classes\\CLSID\\" + clsid
    putProviderSz store hkcrKey "" description
    putProviderSz store (hkcrKey + "\\InprocServer32") "" dllPath
    putProviderSz store (hkcrKey + "\\InprocServer32") "ThreadingModel" "Both"
    putProviderSz store hklmKey "" description
    putProviderSz store (hklmKey + "\\InprocServer32") "" dllPath
    putProviderSz store (hklmKey + "\\InprocServer32") "ThreadingModel" "Both"

let private synthesizeProvider (store: RegistryStore) : unit =
    ensureProviderPath store "HKCR" |> ignore
    ensureProviderPath store "HKCU" |> ignore
    ensureProviderPath store "HKLM" |> ignore
    ensureProviderPath store "HKU" |> ignore
    ensureProviderPath store "HKCU\\Software" |> ignore
    ensureProviderPath store "HKU\\.DEFAULT" |> ignore

    // Windows NT CurrentVersion (Win10 22H2 / 10.0.19045)
    let ntCv = "HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion"
    putProviderSz store ntCv "ProductName" "Windows 10 Pro"
    putProviderSz store ntCv "CurrentVersion" "10.0"
    putProviderDword store ntCv "CurrentMajorVersionNumber" 10u
    putProviderDword store ntCv "CurrentMinorVersionNumber" 0u
    putProviderSz store ntCv "CurrentBuild" "19045"
    putProviderSz store ntCv "CurrentBuildNumber" "19045"
    putProviderSz store ntCv "DisplayVersion" "22H2"
    putProviderSz store ntCv "EditionID" "Professional"
    putProviderSz store ntCv "SystemRoot" "C:\\Windows"

    // Sensitive system containers (read-only view; writes obey capability policy)
    ensureProviderPath store "HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run" |> ignore
    ensureProviderPath store "HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Image File Execution Options" |> ignore
    putProviderSz store "HKLM\\SYSTEM\\CurrentControlSet\\Control\\Session Manager\\KnownDLLs" "kernel32" "kernel32.dll"
    putProviderSz store "HKLM\\SYSTEM\\CurrentControlSet\\Control\\Session Manager\\KnownDLLs" "ntdll" "ntdll.dll"

    if store.Grants.EnableDirectX then
        let dx = "HKLM\\SOFTWARE\\Microsoft\\DirectX"
        putProviderSz store dx "Version" "4.09.00.0904"
        putProviderValue store dx "InstalledVersion" RegBinary [| 0uy; 0uy; 0uy; 9uy; 0uy; 0uy; 0uy; 0uy |]

    if store.Grants.EnableXAudio2 then
        addClsid store "{5a508685-a254-4fba-9b82-9a24b00306af}" "XAudio2 2.7" "C:\\Windows\\System32\\xaudio2_7.dll"
    if store.Grants.EnableDirectInput8 then
        addClsid store "{25e609e4-b259-11cf-bfc7-444553540000}" "DirectInput8" "C:\\Windows\\System32\\dinput8.dll"
    if store.Grants.EnableDirectSound then
        addClsid store "{47d4d946-62e8-11cf-93bc-444553540000}" "DirectSound" "C:\\Windows\\System32\\dsound.dll"
        addClsid store "{3901cc3f-84b5-4fa4-ba35-aa8172b8a09b}" "DirectSound8" "C:\\Windows\\System32\\dsound.dll"

    if store.Grants.EnableWinsock then
        let ws = "HKLM\\SYSTEM\\CurrentControlSet\\Services\\WinSock2\\Parameters"
        putProviderSz store ws "WinSock_Registry_Version" "2.0"
        let proto = ws + "\\Protocol_Catalog9"
        putProviderDword store proto "Num_Catalog_Entries" 2u
        putProviderSz store (proto + "\\Catalog_Entries64\\000000000001") "ProtocolName" "MSAFD Tcpip [TCP/IP]"
        putProviderSz store (proto + "\\Catalog_Entries64\\000000000001") "LibraryPath" "C:\\Windows\\System32\\rbttcp.dll"
        putProviderSz store (proto + "\\Catalog_Entries64\\000000000002") "ProtocolName" "MSAFD Tcpip [UDP/IP]"
        putProviderSz store (proto + "\\Catalog_Entries64\\000000000002") "LibraryPath" "C:\\Windows\\System32\\rbttcp.dll"
        let ns = ws + "\\NameSpace_Catalog5"
        putProviderDword store ns "Num_Catalog_Entries" 1u
        putProviderSz store (ns + "\\Catalog_Entries64\\000000000001") "DisplayString" "Tcpip"

let createStore (grants: ProviderGrants) (policy: CapabilityPolicy) : RegistryStore =
    let store =
        { Grants = grants
          Policy = policy
          ProviderKeys = Array.zeroCreate<ProviderKey> 64
          ProviderKeyCount = 0
          OverlayKeys = Array.zeroCreate<OverlayKey> 32
          OverlayKeyCount = 0
          KeyTombstones = Array.zeroCreate<string> 16
          KeyTombstoneCount = 0
          Handles = Array.init 64 (fun _ -> { Active = false; Handle = 0L; DisplayPath = ""; FoldedPath = ""; Access = 0L })
          NextHandleId = 0x10000L
          DeniedWriteCount = 0 }
    synthesizeProvider store
    store

// ============================================================================
// Overlay lookup, tombstone, and CoW mutation mechanics
// ============================================================================

let private findOverlayKey (store: RegistryStore) (foldedPath: string) : int =
    let mutable i = 0
    let mutable found = -1
    while i < store.OverlayKeyCount && found < 0 do
        if store.OverlayKeys.[i].FoldedPath = foldedPath then found <- i
        i <- i + 1
    found

let private isExactTombstone (store: RegistryStore) (foldedPath: string) : int =
    let mutable i = 0
    let mutable found = -1
    while i < store.KeyTombstoneCount && found < 0 do
        if store.KeyTombstones.[i] = foldedPath then found <- i
        i <- i + 1
    found

let private isKeyTombstoned (store: RegistryStore) (foldedPath: string) : bool =
    let mutable i = 0
    let mutable hit = false
    while i < store.KeyTombstoneCount && not hit do
        let t = store.KeyTombstones.[i]
        if foldedPath = t || (foldedPath.Length > t.Length && startsWith foldedPath t && foldedPath.[t.Length] = '\\') then
            hit <- true
        i <- i + 1
    hit

let private hasOpaqueAncestor (store: RegistryStore) (foldedPath: string) : bool =
    let mutable i = 0
    let mutable hit = false
    while i < store.OverlayKeyCount && not hit do
        let ok = store.OverlayKeys.[i]
        if ok.Opaque && foldedPath.Length > ok.FoldedPath.Length
           && startsWith foldedPath ok.FoldedPath && foldedPath.[ok.FoldedPath.Length] = '\\' then
            hit <- true
        i <- i + 1
    hit

let private isProviderVisible (store: RegistryStore) (foldedPath: string) : bool =
    if isKeyTombstoned store foldedPath then false
    elif hasOpaqueAncestor store foldedPath then false
    else
        let oIdx = findOverlayKey store foldedPath
        if oIdx >= 0 && store.OverlayKeys.[oIdx].Opaque then false
        else findProviderKey store foldedPath >= 0

let private keyExists (store: RegistryStore) (foldedPath: string) : bool =
    if isKeyTombstoned store foldedPath then false
    elif findOverlayKey store foldedPath >= 0 then true
    else isProviderVisible store foldedPath

let private addKeyTombstone (store: RegistryStore) (foldedPath: string) : unit =
    if isExactTombstone store foldedPath < 0 then
        if store.KeyTombstoneCount = store.KeyTombstones.Length then
            let grown = Array.zeroCreate<string> (store.KeyTombstones.Length * 2)
            let mutable i = 0
            while i < store.KeyTombstoneCount do
                grown.[i] <- store.KeyTombstones.[i]
                i <- i + 1
            store.KeyTombstones <- grown
        store.KeyTombstones.[store.KeyTombstoneCount] <- foldedPath
        store.KeyTombstoneCount <- store.KeyTombstoneCount + 1

let private removeKeyTombstone (store: RegistryStore) (foldedPath: string) : bool =
    let idx = isExactTombstone store foldedPath
    if idx < 0 then false
    else
        let last = store.KeyTombstoneCount - 1
        store.KeyTombstones.[idx] <- store.KeyTombstones.[last]
        store.KeyTombstones.[last] <- ""
        store.KeyTombstoneCount <- last
        true

let private removeOverlayKeyAt (store: RegistryStore) (idx: int) : unit =
    if idx >= 0 && idx < store.OverlayKeyCount then
        releaseOverlayKey store.OverlayKeys.[idx]
        let last = store.OverlayKeyCount - 1
        store.OverlayKeys.[idx] <- store.OverlayKeys.[last]
        store.OverlayKeyCount <- last

let private makeOverlayKey (displayPath: string) (folded: string) (opaque: bool) (volatilePrivate: bool) : OverlayKey =
    let parentDisp = parentOf displayPath
    { DisplayPath = displayPath
      FoldedPath = folded
      ParentFolded = foldAscii parentDisp
      LeafName = leafOf displayPath
      Opaque = opaque
      VolatilePrivate = volatilePrivate
      Values = Array.zeroCreate<RegValue> 4
      ValueCount = 0
      ValueTombstones = Array.zeroCreate<string> 4
      ValueTombstoneCount = 0 }

let rec private ensureOverlayKey (store: RegistryStore) (displayPath: string) (volatilePrivate: bool) : int =
    let folded = foldAscii displayPath
    let existing = findOverlayKey store folded
    if existing >= 0 then
        if volatilePrivate then store.OverlayKeys.[existing].VolatilePrivate <- true
        existing
    else
        let parentDisp = parentOf displayPath
        if parentDisp.Length > 0 then
            let parentFolded = foldAscii parentDisp
            if not (keyExists store parentFolded) then
                ensureOverlayKey store parentDisp volatilePrivate |> ignore
        let wasTombstoned = removeKeyTombstone store folded
        let hadProvider = findProviderKey store folded >= 0
        let opaque = wasTombstoned && hadProvider
        let idx = store.OverlayKeyCount
        if idx = store.OverlayKeys.Length then
            let grown = Array.zeroCreate<OverlayKey> (store.OverlayKeys.Length * 2)
            let mutable i = 0
            while i < idx do
                grown.[i] <- store.OverlayKeys.[i]
                i <- i + 1
            store.OverlayKeys <- grown
        store.OverlayKeys.[idx] <- makeOverlayKey displayPath folded opaque volatilePrivate
        store.OverlayKeyCount <- idx + 1
        idx

let private isValueTombstoned (ok: OverlayKey) (foldedName: string) : bool =
    let mutable i = 0
    let mutable hit = false
    while i < ok.ValueTombstoneCount && not hit do
        if ok.ValueTombstones.[i] = foldedName then hit <- true
        i <- i + 1
    hit

let private addValueTombstone (ok: OverlayKey) (foldedName: string) : unit =
    if not (isValueTombstoned ok foldedName) then
        if ok.ValueTombstoneCount = ok.ValueTombstones.Length then
            let grown = Array.zeroCreate<string> (ok.ValueTombstones.Length * 2)
            let mutable i = 0
            while i < ok.ValueTombstoneCount do
                grown.[i] <- ok.ValueTombstones.[i]
                i <- i + 1
            ok.ValueTombstones <- grown
        ok.ValueTombstones.[ok.ValueTombstoneCount] <- foldedName
        ok.ValueTombstoneCount <- ok.ValueTombstoneCount + 1

let private removeValueTombstone (ok: OverlayKey) (foldedName: string) : unit =
    let mutable i = 0
    while i < ok.ValueTombstoneCount do
        if ok.ValueTombstones.[i] = foldedName then
            let last = ok.ValueTombstoneCount - 1
            ok.ValueTombstones.[i] <- ok.ValueTombstones.[last]
            ok.ValueTombstones.[last] <- ""
            ok.ValueTombstoneCount <- last
        else
            i <- i + 1

let private setOverlayPayload (ok: OverlayKey) (name: string) (regType: uint32) (payload: ValuePayload) : unit =
    let folded = foldAscii name
    removeValueTombstone ok folded
    let mutable i = 0
    let mutable found = -1
    while i < ok.ValueCount && found < 0 do
        if ok.Values.[i].FoldedName = folded then found <- i
        i <- i + 1
    let v = { Name = name; FoldedName = folded; RegType = regType; Payload = payload }
    if found >= 0 then
        releasePayload ok.Values.[found].Payload
        ok.Values.[found] <- v
    else
        if ok.ValueCount = ok.Values.Length then
            let grown = Array.zeroCreate<RegValue> (ok.Values.Length * 2)
            let mutable j = 0
            while j < ok.ValueCount do
                grown.[j] <- ok.Values.[j]
                j <- j + 1
            ok.Values <- grown
        ok.Values.[ok.ValueCount] <- v
        ok.ValueCount <- ok.ValueCount + 1

let private removeOverlayValue (ok: OverlayKey) (foldedName: string) : bool =
    let mutable i = 0
    let mutable found = -1
    while i < ok.ValueCount && found < 0 do
        if ok.Values.[i].FoldedName = foldedName then found <- i
        i <- i + 1
    if found < 0 then false
    else
        releasePayload ok.Values.[found].Payload
        let last = ok.ValueCount - 1
        ok.Values.[found] <- ok.Values.[last]
        ok.ValueCount <- last
        true

let private lookupValue (store: RegistryStore) (foldedPath: string) (valueName: string) : RegValue option =
    if isKeyTombstoned store foldedPath then None
    else
        let foldedName = foldAscii valueName
        let oIdx = findOverlayKey store foldedPath
        let mutable resolved : RegValue option = None
        let mutable stopProvider = false
        if oIdx >= 0 then
            let ok = store.OverlayKeys.[oIdx]
            let mutable i = 0
            while i < ok.ValueCount && resolved.IsNone do
                if ok.Values.[i].FoldedName = foldedName then
                    resolved <- Some ok.Values.[i]
                i <- i + 1
            if resolved.IsNone && (ok.Opaque || isValueTombstoned ok foldedName) then
                stopProvider <- true
        if resolved.IsSome || stopProvider || hasOpaqueAncestor store foldedPath then
            resolved
        else
            let pIdx = findProviderKey store foldedPath
            if pIdx < 0 then None
            else
                let pk = store.ProviderKeys.[pIdx]
                let mutable i = 0
                while i < pk.ValueCount && resolved.IsNone do
                    if pk.Values.[i].FoldedName = foldedName then
                        resolved <- Some pk.Values.[i]
                    i <- i + 1
                resolved

// Deterministic insertion sort by folded key
let private sortPairs (items: (string * 'T)[]) (count: int) : (string * 'T)[] =
    let res = Array.zeroCreate<string * 'T> count
    let mutable i = 0
    while i < count do
        res.[i] <- items.[i]
        i <- i + 1
    let mutable a = 1
    while a < count do
        let cur = res.[a]
        let curKey = fst cur
        let mutable b = a - 1
        while b >= 0 && compareOrdinal (fst res.[b]) curKey > 0 do
            res.[b + 1] <- res.[b]
            b <- b - 1
        res.[b + 1] <- cur
        a <- a + 1
    res

let private sortStrings (items: string[]) (count: int) : string[] =
    let res = Array.zeroCreate<string> count
    let mutable i = 0
    while i < count do
        res.[i] <- items.[i]
        i <- i + 1
    let mutable a = 1
    while a < count do
        let cur = res.[a]
        let mutable b = a - 1
        while b >= 0 && compareOrdinal res.[b] cur > 0 do
            res.[b + 1] <- res.[b]
            b <- b - 1
        res.[b + 1] <- cur
        a <- a + 1
    res

/// Returns all visible immediate subkeys of `foldedPath` in deterministic sorted order.
let listSubKeys (store: RegistryStore) (foldedPath: string) : string[] =
    if isKeyTombstoned store foldedPath then [||]
    else
        let cap = store.ProviderKeyCount + store.OverlayKeyCount + 1
        let pairs = Array.zeroCreate<string * string> cap
        let mutable count = 0
        let containsFolded (f: string) : bool =
            let mutable k = 0
            let mutable hit = false
            while k < count && not hit do
                if fst pairs.[k] = f then hit <- true
                k <- k + 1
            hit
        let mutable i = 0
        while i < store.OverlayKeyCount do
            let ok = store.OverlayKeys.[i]
            if ok.ParentFolded = foldedPath && not (isKeyTombstoned store ok.FoldedPath) then
                if not (containsFolded ok.FoldedPath) then
                    pairs.[count] <- (ok.FoldedPath, ok.LeafName)
                    count <- count + 1
            i <- i + 1
        let oIdx = findOverlayKey store foldedPath
        let opaqueHere = (oIdx >= 0 && store.OverlayKeys.[oIdx].Opaque) || hasOpaqueAncestor store foldedPath
        if not opaqueHere then
            let mutable j = 0
            while j < store.ProviderKeyCount do
                let pk = store.ProviderKeys.[j]
                if pk.ParentFolded = foldedPath && not (isKeyTombstoned store pk.FoldedPath) then
                    if not (containsFolded pk.FoldedPath) then
                        pairs.[count] <- (pk.FoldedPath, pk.LeafName)
                        count <- count + 1
                j <- j + 1
        let sorted = sortPairs pairs count
        Array.init count (fun idx -> snd sorted.[idx])

/// Returns all visible values of `foldedPath` in deterministic sorted order.
let listValues (store: RegistryStore) (foldedPath: string) : RegValue[] =
    if isKeyTombstoned store foldedPath then [||]
    else
        let oIdx = findOverlayKey store foldedPath
        let pIdx = findProviderKey store foldedPath
        let cap =
            (if oIdx >= 0 then store.OverlayKeys.[oIdx].ValueCount else 0)
            + (if pIdx >= 0 then store.ProviderKeys.[pIdx].ValueCount else 0)
            + 1
        let pairs = Array.zeroCreate<string * RegValue> cap
        let mutable count = 0
        let containsName (f: string) : bool =
            let mutable k = 0
            let mutable hit = false
            while k < count && not hit do
                if fst pairs.[k] = f then hit <- true
                k <- k + 1
            hit
        if oIdx >= 0 then
            let ok = store.OverlayKeys.[oIdx]
            let mutable i = 0
            while i < ok.ValueCount do
                let v = ok.Values.[i]
                pairs.[count] <- (v.FoldedName, v)
                count <- count + 1
                i <- i + 1
        let opaqueHere = (oIdx >= 0 && store.OverlayKeys.[oIdx].Opaque) || hasOpaqueAncestor store foldedPath
        if not opaqueHere && pIdx >= 0 then
            let pk = store.ProviderKeys.[pIdx]
            let mutable j = 0
            while j < pk.ValueCount do
                let v = pk.Values.[j]
                let tomb = oIdx >= 0 && isValueTombstoned store.OverlayKeys.[oIdx] v.FoldedName
                if not tomb && not (containsName v.FoldedName) then
                    pairs.[count] <- (v.FoldedName, v)
                    count <- count + 1
                j <- j + 1
        let sorted = sortPairs pairs count
        Array.init count (fun idx -> snd sorted.[idx])

// ============================================================================
// Handle resolution & management
// ============================================================================

let private predefinedRootPath (hKey: int64) : string option =
    let low = hKey &&& 0xFFFFFFFFL
    let high = (hKey >>> 32) &&& 0xFFFFFFFFL
    if high <> 0L && high <> 0xFFFFFFFFL then None
    elif low = HkeyClassesRoot then Some "HKCR"
    elif low = HkeyCurrentUser then Some "HKCU"
    elif low = HkeyLocalMachine then Some "HKLM"
    elif low = HkeyUsers then Some "HKU"
    else None

let private resolveHandle (store: RegistryStore) (hKey: int64) : (string * string * int64) option =
    match predefinedRootPath hKey with
    | Some root -> Some (root, root, KeyAllAccess)
    | None ->
        let mutable i = 0
        let mutable found = -1
        while i < store.Handles.Length && found < 0 do
            let slot = store.Handles.[i]
            if slot.Active && slot.Handle = hKey then found <- i
            i <- i + 1
        if found >= 0 then
            let s = store.Handles.[found]
            Some (s.DisplayPath, s.FoldedPath, s.Access)
        else
            None

let private allocHandle (store: RegistryStore) (displayPath: string) (foldedPath: string) (access: int64) : int64 =
    let mutable slot = -1
    let mutable i = 0
    while i < store.Handles.Length && slot < 0 do
        if not store.Handles.[i].Active then slot <- i
        i <- i + 1
    if slot < 0 then
        let oldLen = store.Handles.Length
        let grown = Array.init (oldLen * 2) (fun idx ->
            if idx < oldLen then store.Handles.[idx]
            else { Active = false; Handle = 0L; DisplayPath = ""; FoldedPath = ""; Access = 0L })
        store.Handles <- grown
        slot <- oldLen
    let id = store.NextHandleId
    store.NextHandleId <- id + 1L
    store.Handles.[slot].Active <- true
    store.Handles.[slot].Handle <- id
    store.Handles.[slot].DisplayPath <- displayPath
    store.Handles.[slot].FoldedPath <- foldedPath
    store.Handles.[slot].Access <- access
    id

// ============================================================================
// Core Registry Operations
// ============================================================================

let private checkWritePolicy (store: RegistryStore) (foldedPath: string) : (bool * bool) =
    if isSensitivePath foldedPath then
        match store.Policy with
        | DenySensitive ->
            store.DeniedWriteCount <- store.DeniedWriteCount + 1
            (false, false)
        | AppPrivateVirtualize ->
            (true, true)
    else
        (true, false)

let openKeyCore (store: RegistryStore) (hKey: int64) (subKeyRaw: string) (samDesired: int64) : int64 * int64 =
    match resolveHandle store hKey with
    | None -> (RegInvalidHandle, 0L)
    | Some (baseDisp, _, _) ->
        match normalizeSubKey subKeyRaw with
        | None -> (RegInvalidParameter, 0L)
        | Some subKey ->
            let targetDisp = combinePath baseDisp subKey
            let targetFolded = foldAscii targetDisp
            let wantsWrite = (samDesired &&& WriteMask) <> 0L
            if wantsWrite && isSensitivePath targetFolded && store.Policy = DenySensitive then
                store.DeniedWriteCount <- store.DeniedWriteCount + 1
                (RegAccessDenied, 0L)
            elif not (keyExists store targetFolded) then
                (RegFileNotFound, 0L)
            else
                let access = if samDesired = 0L then KeyRead else samDesired
                let handle = allocHandle store targetDisp targetFolded access
                (RegSuccess, handle)

let createKeyCore (store: RegistryStore) (hKey: int64) (subKeyRaw: string) (samDesired: int64) : int64 * int64 * int =
    match resolveHandle store hKey with
    | None -> (RegInvalidHandle, 0L, 0)
    | Some (baseDisp, _, _) ->
        match normalizeSubKey subKeyRaw with
        | None -> (RegInvalidParameter, 0L, 0)
        | Some subKey ->
            let targetDisp = combinePath baseDisp subKey
            let targetFolded = foldAscii targetDisp
            let (allowed, volatilePriv) = checkWritePolicy store targetFolded
            if not allowed then
                (RegAccessDenied, 0L, 0)
            else
                let existed = keyExists store targetFolded
                ensureOverlayKey store targetDisp volatilePriv |> ignore
                let access = if samDesired = 0L then KeyAllAccess else samDesired
                let handle = allocHandle store targetDisp targetFolded access
                let disp = if existed then RegOpenedExistingKey else RegCreatedNewKey
                (RegSuccess, handle, disp)

let queryValueCore (store: RegistryStore) (hKey: int64) (valueName: string) : int64 * RegValue option =
    match resolveHandle store hKey with
    | None -> (RegInvalidHandle, None)
    | Some (_, foldedPath, _) ->
        if not (keyExists store foldedPath) then (RegKeyDeleted, None)
        else
            match lookupValue store foldedPath valueName with
            | None -> (RegFileNotFound, None)
            | Some v -> (RegSuccess, Some v)

let private setValuePayloadCore (store: RegistryStore) (hKey: int64) (valueName: string) (regType: uint32) (payload: ValuePayload) : int64 =
    match resolveHandle store hKey with
    | None ->
        releasePayload payload
        RegInvalidHandle
    | Some (dispPath, foldedPath, access) ->
        if (access &&& (KeySetValue ||| KeyWrite)) = 0L && (access &&& KeyAllAccess) <> KeyAllAccess then
            releasePayload payload
            RegAccessDenied
        elif not (keyExists store foldedPath) then
            releasePayload payload
            RegKeyDeleted
        else
            let (allowed, volatilePriv) = checkWritePolicy store foldedPath
            if not allowed then
                releasePayload payload
                RegAccessDenied
            else
                let idx = ensureOverlayKey store dispPath volatilePriv
                setOverlayPayload store.OverlayKeys.[idx] valueName regType payload
                RegSuccess

let setValueFromNativeCore (store: RegistryStore) (hKey: int64) (valueName: string) (regType: uint32) (srcPtr: int64) (byteLen: int) : int64 =
    if byteLen < 0 || byteLen > MaxRegValueBytes || (byteLen > 0 && srcPtr = 0L) then RegInvalidParameter
    else
        // Validate handle & policy before allocating off-heap memory.
        match resolveHandle store hKey with
        | None -> RegInvalidHandle
        | Some (_, foldedPath, access) ->
            if (access &&& (KeySetValue ||| KeyWrite)) = 0L && (access &&& KeyAllAccess) <> KeyAllAccess then
                RegAccessDenied
            elif not (keyExists store foldedPath) then
                RegKeyDeleted
            elif isSensitivePath foldedPath && store.Policy = DenySensitive then
                store.DeniedWriteCount <- store.DeniedWriteCount + 1
                RegAccessDenied
            else
                match payloadFromNativePtr srcPtr byteLen with
                | None -> RegNotEnoughMemory
                | Some payload -> setValuePayloadCore store hKey valueName regType payload

let setValueCore (store: RegistryStore) (hKey: int64) (valueName: string) (regType: uint32) (data: byte[]) : int64 =
    if data.Length > MaxRegValueBytes then RegInvalidParameter
    else
        match resolveHandle store hKey with
        | None -> RegInvalidHandle
        | Some (_, foldedPath, access) ->
            if (access &&& (KeySetValue ||| KeyWrite)) = 0L && (access &&& KeyAllAccess) <> KeyAllAccess then
                RegAccessDenied
            elif not (keyExists store foldedPath) then
                RegKeyDeleted
            elif isSensitivePath foldedPath && store.Policy = DenySensitive then
                store.DeniedWriteCount <- store.DeniedWriteCount + 1
                RegAccessDenied
            else
                match payloadFromBytes data with
                | None -> RegNotEnoughMemory
                | Some payload -> setValuePayloadCore store hKey valueName regType payload

let deleteValueCore (store: RegistryStore) (hKey: int64) (valueName: string) : int64 =
    match resolveHandle store hKey with
    | None -> RegInvalidHandle
    | Some (dispPath, foldedPath, access) ->
        if (access &&& (KeySetValue ||| KeyWrite)) = 0L && (access &&& KeyAllAccess) <> KeyAllAccess then
            RegAccessDenied
        elif not (keyExists store foldedPath) then
            RegKeyDeleted
        else
            let (allowed, volatilePriv) = checkWritePolicy store foldedPath
            if not allowed then RegAccessDenied
            else
                match lookupValue store foldedPath valueName with
                | None -> RegFileNotFound
                | Some _ ->
                    let foldedName = foldAscii valueName
                    let idx = ensureOverlayKey store dispPath volatilePriv
                    let ok = store.OverlayKeys.[idx]
                    removeOverlayValue ok foldedName |> ignore
                    if not ok.Opaque && not (hasOpaqueAncestor store foldedPath) then
                        let pIdx = findProviderKey store foldedPath
                        if pIdx >= 0 then
                            let pk = store.ProviderKeys.[pIdx]
                            let mutable i = 0
                            let mutable inProv = false
                            while i < pk.ValueCount && not inProv do
                                if pk.Values.[i].FoldedName = foldedName then inProv <- true
                                i <- i + 1
                            if inProv then addValueTombstone ok foldedName
                    RegSuccess

let deleteKeyCore (store: RegistryStore) (hKey: int64) (subKeyRaw: string) : int64 =
    match resolveHandle store hKey with
    | None -> RegInvalidHandle
    | Some (baseDisp, _, _) ->
        match normalizeSubKey subKeyRaw with
        | None -> RegInvalidParameter
        | Some subKey ->
            let targetDisp = combinePath baseDisp subKey
            let targetFolded = foldAscii targetDisp
            if targetFolded = "HKCR" || targetFolded = "HKCU" || targetFolded = "HKLM" || targetFolded = "HKU" then
                RegAccessDenied
            else
                let (allowed, _) = checkWritePolicy store targetFolded
                if not allowed then RegAccessDenied
                elif not (keyExists store targetFolded) then RegFileNotFound
                else
                    let children = listSubKeys store targetFolded
                    if children.Length > 0 then RegAccessDenied
                    else
                        let oIdx = findOverlayKey store targetFolded
                        if oIdx >= 0 then removeOverlayKeyAt store oIdx
                        if findProviderKey store targetFolded >= 0 && not (hasOpaqueAncestor store targetFolded) then
                            addKeyTombstone store targetFolded
                        RegSuccess

let closeKeyCore (store: RegistryStore) (hKey: int64) : int64 =
    match predefinedRootPath hKey with
    | Some _ -> RegSuccess
    | None ->
        let mutable i = 0
        let mutable found = -1
        while i < store.Handles.Length && found < 0 do
            if store.Handles.[i].Active && store.Handles.[i].Handle = hKey then found <- i
            i <- i + 1
        if found < 0 then RegInvalidHandle
        else
            store.Handles.[found].Active <- false
            store.Handles.[found].Handle <- 0L
            store.Handles.[found].DisplayPath <- ""
            store.Handles.[found].FoldedPath <- ""
            store.Handles.[found].Access <- 0L
            RegSuccess

// ============================================================================
// Off-Heap Deterministic Snapshot Streaming (Zero Bulk GC Heap Buffers)
// ============================================================================

type private NativeWriter =
    { Base: int64
      Capacity: int
      mutable Pos: int
      mutable Hash: uint32
      MeasureOnly: bool
      mutable Overflow: bool }

let private nwWriteByte (w: NativeWriter) (b: int) : unit =
    let u = b &&& 0xFF
    if not w.MeasureOnly then
        if w.Pos + 1 > w.Capacity then w.Overflow <- true
        else ptrWrite8 (w.Base + int64 w.Pos) u
    w.Hash <- (w.Hash ^^^ uint32 u) * 16777619u
    w.Pos <- w.Pos + 1

let private nwWriteU32 (w: NativeWriter) (v: uint32) : unit =
    nwWriteByte w (int (v &&& 0xFFu))
    nwWriteByte w (int ((v >>> 8) &&& 0xFFu))
    nwWriteByte w (int ((v >>> 16) &&& 0xFFu))
    nwWriteByte w (int ((v >>> 24) &&& 0xFFu))

let private nwWriteStringUtf16 (w: NativeWriter) (s: string) : unit =
    nwWriteU32 w (uint32 (s.Length * 2))
    let mutable i = 0
    while i < s.Length do
        let u = int s.[i]
        nwWriteByte w (u &&& 0xFF)
        nwWriteByte w ((u >>> 8) &&& 0xFF)
        i <- i + 1

let private nwWritePayload (w: NativeWriter) (payload: ValuePayload) : unit =
    let len = payloadLength payload
    nwWriteU32 w (uint32 len)
    match payload with
    | Inline bytes ->
        let mutable i = 0
        while i < len do
            nwWriteByte w (int bytes.[i])
            i <- i + 1
    | OffHeap blob ->
        let mutable i = 0
        while i < len do
            nwWriteByte w (ptrRead8 (blob.Addr + int64 i))
            i <- i + 1

let private streamSnapshot (store: RegistryStore) (w: NativeWriter) : unit =
    nwWriteU32 w SnapshotMagic
    nwWriteU32 w SnapshotVersion

    // 1. Key tombstones in canonical sorted order
    let sortedTombs = sortStrings store.KeyTombstones store.KeyTombstoneCount
    nwWriteU32 w (uint32 sortedTombs.Length)
    let mutable t = 0
    while t < sortedTombs.Length do
        nwWriteStringUtf16 w sortedTombs.[t]
        t <- t + 1

    // 2. Persistent overlay keys (excluding VolatilePrivate) sorted by FoldedPath
    let persistentPairs = Array.zeroCreate<string * OverlayKey> (store.OverlayKeyCount + 1)
    let mutable pCount = 0
    let mutable k = 0
    while k < store.OverlayKeyCount do
        let ok = store.OverlayKeys.[k]
        if not ok.VolatilePrivate then
            persistentPairs.[pCount] <- (ok.FoldedPath, ok)
            pCount <- pCount + 1
        k <- k + 1
    let sortedKeys = sortPairs persistentPairs pCount
    nwWriteU32 w (uint32 pCount)
    let mutable i = 0
    while i < pCount do
        let ok = snd sortedKeys.[i]
        nwWriteStringUtf16 w ok.DisplayPath
        nwWriteByte w (if ok.Opaque then 1 else 0)
        let vPairs = Array.init ok.ValueCount (fun idx -> (ok.Values.[idx].FoldedName, ok.Values.[idx]))
        let sortedVals = sortPairs vPairs ok.ValueCount
        nwWriteU32 w (uint32 ok.ValueCount)
        let mutable vi = 0
        while vi < ok.ValueCount do
            let v = snd sortedVals.[vi]
            nwWriteStringUtf16 w v.Name
            nwWriteU32 w v.RegType
            nwWritePayload w v.Payload
            vi <- vi + 1
        let sortedVTombs = sortStrings ok.ValueTombstones ok.ValueTombstoneCount
        nwWriteU32 w (uint32 sortedVTombs.Length)
        let mutable vti = 0
        while vti < sortedVTombs.Length do
            nwWriteStringUtf16 w sortedVTombs.[vti]
            vti <- vti + 1
        i <- i + 1

    // Footer: FNV-1a checksum of all preceding bytes
    let checksum = w.Hash
    if not w.MeasureOnly then
        if w.Pos + 4 > w.Capacity then w.Overflow <- true
        else
            ptrWrite8 (w.Base + int64 w.Pos) (int (checksum &&& 0xFFu))
            ptrWrite8 (w.Base + int64 (w.Pos + 1)) (int ((checksum >>> 8) &&& 0xFFu))
            ptrWrite8 (w.Base + int64 (w.Pos + 2)) (int ((checksum >>> 16) &&& 0xFFu))
            ptrWrite8 (w.Base + int64 (w.Pos + 3)) (int ((checksum >>> 24) &&& 0xFFu))
    w.Pos <- w.Pos + 4

/// Computes the exact deterministic byte length of the overlay snapshot without allocating.
let measureOverlaySnapshot (store: RegistryStore) : int =
    let w = { Base = 0L; Capacity = 0; Pos = 0; Hash = 2166136261u; MeasureOnly = true; Overflow = false }
    streamSnapshot store w
    w.Pos

/// Streams the deterministic, FNV-1a checksummed overlay snapshot directly into caller-owned
/// off-heap unmanaged memory (`dstAddr`, `capacity`). Returns bytes written on success, or
/// `-requiredBytes` if `dstAddr = 0` or `capacity` is too small. Zero bulk GC heap allocations!
let serializeOverlayToBuffer (store: RegistryStore) (dstAddr: int64) (capacity: int) : int =
    let needed = measureOverlaySnapshot store
    if dstAddr = 0L || capacity < needed then -needed
    else
        let w = { Base = dstAddr; Capacity = capacity; Pos = 0; Hash = 2166136261u; MeasureOnly = false; Overflow = false }
        streamSnapshot store w
        if w.Overflow then -needed else w.Pos

type private NativeReader =
    { Base: int64
      Limit: int
      mutable Pos: int
      mutable Bad: bool }

let private nrReadByte (r: NativeReader) : byte =
    if r.Bad || r.Pos + 1 > r.Limit then
        r.Bad <- true
        0uy
    else
        let b = byte (ptrRead8 (r.Base + int64 r.Pos) &&& 0xFF)
        r.Pos <- r.Pos + 1
        b

let private nrReadU32 (r: NativeReader) : uint32 =
    if r.Bad || r.Pos + 4 > r.Limit then
        r.Bad <- true
        0u
    else
        let b0 = uint32 (ptrRead8 (r.Base + int64 r.Pos) &&& 0xFF)
        let b1 = uint32 (ptrRead8 (r.Base + int64 (r.Pos + 1)) &&& 0xFF)
        let b2 = uint32 (ptrRead8 (r.Base + int64 (r.Pos + 2)) &&& 0xFF)
        let b3 = uint32 (ptrRead8 (r.Base + int64 (r.Pos + 3)) &&& 0xFF)
        r.Pos <- r.Pos + 4
        b0 ||| (b1 <<< 8) ||| (b2 <<< 16) ||| (b3 <<< 24)

let private nrReadStringUtf16 (r: NativeReader) : string =
    let byteLen = int (nrReadU32 r)
    if r.Bad || byteLen < 0 || byteLen > MaxRegPathChars * 2 || (byteLen &&& 1) <> 0 || r.Pos + byteLen > r.Limit then
        r.Bad <- true
        ""
    else
        let n = byteLen / 2
        let chars = Array.zeroCreate<char> n
        let mutable i = 0
        while i < n do
            let u = ptrRead16 (r.Base + int64 (r.Pos + 2 * i)) &&& 0xFFFF
            chars.[i] <- char u
            i <- i + 1
        r.Pos <- r.Pos + byteLen
        System.String(chars)

let private nrReadPayload (r: NativeReader) : ValuePayload option =
    let len = int (nrReadU32 r)
    if r.Bad || len < 0 || len > MaxRegValueBytes || r.Pos + len > r.Limit then
        r.Bad <- true
        None
    else
        let srcPtr = r.Base + int64 r.Pos
        r.Pos <- r.Pos + len
        let payload = payloadFromNativePtr srcPtr len
        if payload.IsNone then r.Bad <- true
        payload

let private fnv1aNative (addr: int64) (length: int) : uint32 =
    let mutable h = 2166136261u
    let mutable i = 0
    while i < length do
        h <- (h ^^^ uint32 (ptrRead8 (addr + int64 i) &&& 0xFF)) * 16777619u
        i <- i + 1
    h

/// Restores an overlay snapshot directly from caller-owned off-heap memory (`srcAddr`, `length`).
/// Large values (> InlineBlobThreshold) go straight into off-heap allocations without ever
/// touching the managed GC heap. Frees partial off-heap allocations cleanly on any error.
let deserializeOverlayFromBuffer (grants: ProviderGrants) (policy: CapabilityPolicy) (srcAddr: int64) (length: int) : Result<RegistryStore, string> =
    if srcAddr = 0L || length < 12 then Error "snapshot too short"
    else
        let payloadLen = length - 4
        let expectedCsum =
            uint32 (ptrRead8 (srcAddr + int64 payloadLen) &&& 0xFF)
            ||| (uint32 (ptrRead8 (srcAddr + int64 (payloadLen + 1)) &&& 0xFF) <<< 8)
            ||| (uint32 (ptrRead8 (srcAddr + int64 (payloadLen + 2)) &&& 0xFF) <<< 16)
            ||| (uint32 (ptrRead8 (srcAddr + int64 (payloadLen + 3)) &&& 0xFF) <<< 24)
        let actualCsum = fnv1aNative srcAddr payloadLen
        if actualCsum <> expectedCsum then Error "snapshot checksum mismatch"
        else
            let r = { Base = srcAddr; Limit = payloadLen; Pos = 0; Bad = false }
            let magic = nrReadU32 r
            let ver = nrReadU32 r
            if magic <> SnapshotMagic || ver <> SnapshotVersion then Error "invalid snapshot header"
            else
                let store = createStore grants policy
                let tombCount = int (nrReadU32 r)
                if r.Bad || tombCount < 0 || tombCount > 65536 then
                    disposeStore store
                    Error "invalid tombstone count"
                else
                    let mutable ti = 0
                    while ti < tombCount && not r.Bad do
                        let path = nrReadStringUtf16 r
                        if not r.Bad then addKeyTombstone store (foldAscii path)
                        ti <- ti + 1
                    let keyCount = int (nrReadU32 r)
                    if r.Bad || keyCount < 0 || keyCount > 65536 then
                        disposeStore store
                        Error "invalid key count"
                    else
                        let mutable ki = 0
                        while ki < keyCount && not r.Bad do
                            let dispPath = nrReadStringUtf16 r
                            let opaqueByte = nrReadByte r
                            let folded = foldAscii dispPath
                            let ok = makeOverlayKey dispPath folded (opaqueByte <> 0uy) false
                            let vCount = int (nrReadU32 r)
                            if r.Bad || vCount < 0 || vCount > 65536 then r.Bad <- true
                            else
                                let mutable vi = 0
                                while vi < vCount && not r.Bad do
                                    let vName = nrReadStringUtf16 r
                                    let vType = nrReadU32 r
                                    match nrReadPayload r with
                                    | Some payload when not r.Bad -> setOverlayPayload ok vName vType payload
                                    | Some payload -> releasePayload payload
                                    | None -> r.Bad <- true
                                    vi <- vi + 1
                            let vtCount = int (nrReadU32 r)
                            if r.Bad || vtCount < 0 || vtCount > 65536 then r.Bad <- true
                            else
                                let mutable vti = 0
                                while vti < vtCount && not r.Bad do
                                    let vtName = nrReadStringUtf16 r
                                    if not r.Bad then addValueTombstone ok (foldAscii vtName)
                                    vti <- vti + 1
                            if not r.Bad then
                                let idx = store.OverlayKeyCount
                                if idx = store.OverlayKeys.Length then
                                    let grown = Array.zeroCreate<OverlayKey> (store.OverlayKeys.Length * 2)
                                    let mutable c = 0
                                    while c < idx do
                                        grown.[c] <- store.OverlayKeys.[c]
                                        c <- c + 1
                                    store.OverlayKeys <- grown
                                store.OverlayKeys.[idx] <- ok
                                store.OverlayKeyCount <- idx + 1
                            else
                                releaseOverlayKey ok
                            ki <- ki + 1
                        if r.Bad || r.Pos <> payloadLen then
                            disposeStore store
                            Error "malformed snapshot payload"
                        else
                            Ok store

// ============================================================================
// Process-Active Default Profile Store + Win32 ABI & Off-Heap Hook Exports
// ============================================================================

let mutable private activeStore : RegistryStore = createStore defaultGrants DenySensitive

let getActiveStore () : RegistryStore = activeStore
let setActiveStore (store: RegistryStore) : unit = activeStore <- store
let resetActiveStore (grants: ProviderGrants) (policy: CapabilityPolicy) : unit =
    disposeStore activeStore
    activeStore <- createStore grants policy

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_reg_set_offheap_alloc")>]
#endif
let setOffHeapAllocator (allocFn: int64) (freeFn: int64) : int64 =
    offHeapAllocFn <- allocFn
    offHeapFreeFn <- freeFn
    0L

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_reg_set_offheap_slab")>]
#endif
let setOffHeapSlab (baseAddr: int64) (size: int64) : int64 =
    if baseAddr <= 0L || size <= 0L then -1L
    else
        offHeapSlabBase <- baseAddr
        offHeapSlabSize <- size
        offHeapSlabCursor <- 0L
        let mutable i = 0
        while i < slabFreeList.Length do
            slabFreeList.[i].Active <- false
            i <- i + 1
        0L

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_reg_serialize_snapshot")>]
#endif
let regSerializeSnapshot (dstAddr: int64) (capacity: int64) : int64 =
    int64 (serializeOverlayToBuffer activeStore dstAddr (int capacity))

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_reg_deserialize_snapshot")>]
#endif
let regDeserializeSnapshot (srcAddr: int64) (length: int64) : int64 =
    match deserializeOverlayFromBuffer activeStore.Grants activeStore.Policy srcAddr (int length) with
    | Ok restored ->
        disposeStore activeStore
        activeStore <- restored
        RegSuccess
    | Error _ -> RegInvalidParameter

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegOpenKeyExW")>]
#endif
let regOpenKeyExW (hKey: int64) (lpSubKey: int64) (_ulOptions: int64) (samDesired: int64) (phkResult: int64) : int64 =
    if phkResult = 0L then RegInvalidParameter
    else
        let subKey = readUtf16String lpSubKey
        let (status, handle) = openKeyCore activeStore hKey subKey (samDesired &&& 0xFFFFFFFFL)
        if status = RegSuccess then ptrWrite64 phkResult handle
        status

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegCreateKeyExW")>]
#endif
let regCreateKeyExW (hKey: int64) (lpSubKey: int64) (_reserved: int64) (_lpClass: int64) (_dwOptions: int64)
                    (samDesired: int64) (_lpSecurityAttributes: int64) (phkResult: int64) (lpdwDisposition: int64) : int64 =
    if phkResult = 0L then RegInvalidParameter
    else
        let subKey = readUtf16String lpSubKey
        let (status, handle, disp) = createKeyCore activeStore hKey subKey (samDesired &&& 0xFFFFFFFFL)
        if status = RegSuccess then
            ptrWrite64 phkResult handle
            if lpdwDisposition <> 0L then ptrWrite32 lpdwDisposition disp
        status

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegQueryValueExW")>]
#endif
let regQueryValueExW (hKey: int64) (lpValueName: int64) (lpReserved: int64) (lpType: int64) (lpData: int64) (lpcbData: int64) : int64 =
    if lpReserved <> 0L || (lpData <> 0L && lpcbData = 0L) then RegInvalidParameter
    else
        let name = readUtf16String lpValueName
        let (status, result) = queryValueCore activeStore hKey name
        if status <> RegSuccess then status
        else
            match result with
            | None -> RegFileNotFound
            | Some v ->
                if lpType <> 0L then ptrWrite32 lpType (int v.RegType)
                let needed = payloadLength v.Payload
                if lpData = 0L then
                    if lpcbData <> 0L then ptrWrite32 lpcbData needed
                    RegSuccess
                else
                    let cap = ptrRead32 lpcbData
                    ptrWrite32 lpcbData needed
                    if cap < needed then RegMoreData
                    else
                        copyPayloadToNative v.Payload lpData
                        RegSuccess

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegSetValueExW")>]
#endif
let regSetValueExW (hKey: int64) (lpValueName: int64) (reserved: int64) (dwType: int64) (lpData: int64) (cbData: int64) : int64 =
    let byteLen = int (cbData &&& 0xFFFFFFFFL)
    if reserved <> 0L || byteLen < 0 || byteLen > MaxRegValueBytes || (byteLen > 0 && lpData = 0L) then
        RegInvalidParameter
    else
        let name = readUtf16String lpValueName
        setValueFromNativeCore activeStore hKey name (uint32 (dwType &&& 0xFFFFFFFFL)) lpData byteLen

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegDeleteValueW")>]
#endif
let regDeleteValueW (hKey: int64) (lpValueName: int64) : int64 =
    let name = readUtf16String lpValueName
    deleteValueCore activeStore hKey name

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegDeleteKeyW")>]
#endif
let regDeleteKeyW (hKey: int64) (lpSubKey: int64) : int64 =
    if lpSubKey = 0L then RegInvalidParameter
    else
        let subKey = readUtf16String lpSubKey
        deleteKeyCore activeStore hKey subKey

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegEnumKeyExW")>]
#endif
let regEnumKeyExW (hKey: int64) (dwIndex: int64) (lpName: int64) (lpcchName: int64) (lpReserved: int64)
                  (lpClass: int64) (lpcchClass: int64) (lpftLastWriteTime: int64) : int64 =
    if lpReserved <> 0L || lpName = 0L || lpcchName = 0L then RegInvalidParameter
    else
        match resolveHandle activeStore hKey with
        | None -> RegInvalidHandle
        | Some (_, foldedPath, _) ->
            if not (keyExists activeStore foldedPath) then RegKeyDeleted
            else
                let idx = int (dwIndex &&& 0xFFFFFFFFL)
                let children = listSubKeys activeStore foldedPath
                if idx < 0 || idx >= children.Length then RegNoMoreItems
                else
                    let name = children.[idx]
                    let cap = ptrRead32 lpcchName
                    if cap <= name.Length then
                        ptrWrite32 lpcchName name.Length
                        RegMoreData
                    else
                        writeUtf16ToPtr lpName name
                        ptrWrite32 lpcchName name.Length
                        if lpClass <> 0L && lpcchClass <> 0L then
                            if ptrRead32 lpcchClass > 0 then ptrWrite16 lpClass 0
                            ptrWrite32 lpcchClass 0
                        if lpftLastWriteTime <> 0L then
                            ptrWrite64 lpftLastWriteTime DefaultFileTimeEpoch
                        RegSuccess

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegEnumValueW")>]
#endif
let regEnumValueW (hKey: int64) (dwIndex: int64) (lpValueName: int64) (lpcchValueName: int64) (lpReserved: int64)
                  (lpType: int64) (lpData: int64) (lpcbData: int64) : int64 =
    if lpReserved <> 0L || lpValueName = 0L || lpcchValueName = 0L || (lpData <> 0L && lpcbData = 0L) then
        RegInvalidParameter
    else
        match resolveHandle activeStore hKey with
        | None -> RegInvalidHandle
        | Some (_, foldedPath, _) ->
            if not (keyExists activeStore foldedPath) then RegKeyDeleted
            else
                let idx = int (dwIndex &&& 0xFFFFFFFFL)
                let values = listValues activeStore foldedPath
                if idx < 0 || idx >= values.Length then RegNoMoreItems
                else
                    let v = values.[idx]
                    let nameCap = ptrRead32 lpcchValueName
                    let needed = payloadLength v.Payload
                    if nameCap <= v.Name.Length then
                        ptrWrite32 lpcchValueName v.Name.Length
                        if lpType <> 0L then ptrWrite32 lpType (int v.RegType)
                        if lpcbData <> 0L then ptrWrite32 lpcbData needed
                        RegMoreData
                    else
                        writeUtf16ToPtr lpValueName v.Name
                        ptrWrite32 lpcchValueName v.Name.Length
                        if lpType <> 0L then ptrWrite32 lpType (int v.RegType)
                        if lpData = 0L then
                            if lpcbData <> 0L then ptrWrite32 lpcbData needed
                            RegSuccess
                        else
                            let dataCap = ptrRead32 lpcbData
                            ptrWrite32 lpcbData needed
                            if dataCap < needed then RegMoreData
                            else
                                copyPayloadToNative v.Payload lpData
                                RegSuccess

#if !HOST_TEST
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegCloseKey")>]
#endif
let regCloseKey (hKey: int64) : int64 =
    closeKeyCore activeStore hKey
