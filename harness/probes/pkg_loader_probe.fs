module PkgLoaderProbe

// ============================================================================
// Capability-isolated Packages/1 multi-language closure & loader probe.
//
// Zero ambient authority: no filesystem, no network, no top-level mutable
// state. All storage is an ephemeral RAM-backed BlockLease pool owned locally
// inside the probe.
//
// Dual-target:
//   - Host FSI:  dotnet fsi --define:RBO_HOST --define:VFS_SCOPE_HOST --define:HOST_TEST
//   - Kernel:    rbtc --kernel --define ADDR64 --define RBT
//                called on KVM via PkgLoaderProbe.bootProbe ()
//
// Demonstrates:
//   1. Content-addressed multi-asset staging/commit/bind with SHA-256
//      verification, canonical ordering, and provenance separation
//      (TrustedManagedRbo vs UntrustedArtifact).
//   2. Explicit denial of:
//      (a) native ring-0 load of UntrustedArtifact (Err UntrustedForNative)
//      (b) path traversal asset paths (Err InvalidAsset)
//      (c) resolving a package outside the caller's ClosureGrant (Err Denied)
//      (d) mutating committed package assets (asReadOnlyVfs Denied, caller
//          buffer mutation isolation, backing bit-flip -> Err CorruptStore)
//      (e) atomic profile closure switch & rollback (bindProfile v1 -> v2 -> v1)
//          plus immediate revocation (revokeProfileGrants -> Err Revoked).
//   3. Four read-only FrozenBuf loader adapters parsed strictly from granted
//      Packages/1 immutable closures:
//      - .NET TPA / AssemblyLoadContext closure (tpa.list + PE/CLR check)
//      - Python pure-wheel zipimport / MetaPathFinder closure (ZIP + purelib)
//      - Erlang .beam code-server closure (IFF FOR1/BEAM + AtU8 module match)
//      - JVM .jar ClassLoader closure (ZIP + MANIFEST.MF + 0xCAFEBABE check)
// ============================================================================

#if HOST_TEST
let private putS (s: string) = printf "%s" s
let private putd (v: int) = printf "%d" v
let private nl () = printfn ""

// Host-test twin of kernel immutable FrozenBuf: owns a private cloned byte[].
type FrozenAsset = private { Data: byte[]; mutable Released: bool }

let private freezeBytes (src: byte[]) : FrozenAsset option =
    let copy = Array.zeroCreate<byte> src.Length
    let mutable i = 0
    while i < src.Length do
        copy.[i] <- src.[i]
        i <- i + 1
    Some { Data = copy; Released = false }

let private frozenLen (fb: FrozenAsset) : int =
    if fb.Released then 0 else fb.Data.Length

let private frozenCopy (fb: FrozenAsset) : byte[] option =
    if fb.Released then None
    else
        let copy = Array.zeroCreate<byte> fb.Data.Length
        let mutable i = 0
        while i < fb.Data.Length do
            copy.[i] <- fb.Data.[i]
            i <- i + 1
        Some copy

let private frozenRelease (fb: FrozenAsset) : unit =
    fb.Released <- true
#else
// Kernel path wraps asset bytes into immutable refcounted FrozenBuf grants.
type FrozenAsset = private { Buf: FrozenBuf; Len: int }

let private freezeBytes (src: byte[]) : FrozenAsset option =
    if src.Length <= 0 then None
    else
        let h = bufAllocPrivate (src.Length * 1<bytes>)
        if h = 0 then None
        else
            Rt.bytesCopyIn src (bufAddrPtr h)
            let fb = bufFreeze h
            if fb = noFrozenBuf then
                bufRelease h
                None
            else
                Some { Buf = fb; Len = src.Length }

let private frozenLen (fb: FrozenAsset) : int =
    if fb.Buf = noFrozenBuf then 0 else bufFrozenLength fb.Buf

let private frozenCopy (fb: FrozenAsset) : byte[] option =
    if fb.Buf = noFrozenBuf then None
    else bufFrozenBytes fb.Buf fb.Len

let private frozenRelease (fb: FrozenAsset) : unit =
    if fb.Buf <> noFrozenBuf then
        bufFrozenRelease fb.Buf
#endif

// ============================================================================
// Pure byte / ASCII / binary header helpers (zero System.* dependencies)
// ============================================================================

let private asciiBytes (s: string) : byte[] =
    let out = Array.zeroCreate<byte> s.Length
    let mutable i = 0
    while i < s.Length do
        out.[i] <- byte (int s.[i])
        i <- i + 1
    out

let private asciiSlice (buf: byte[]) (off: int) (len: int) : string =
    let mutable s = ""
    let mutable i = 0
    while i < len do
        s <- s + string (char (int buf.[off + i]))
        i <- i + 1
    s

let private bytesEqual (a: byte[]) (b: byte[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < a.Length do
            if a.[i] <> b.[i] then ok <- false
            i <- i + 1
        ok

let private rdU16LE (buf: byte[]) (off: int) : int =
    int buf.[off] ||| (int buf.[off + 1] <<< 8)

let private rdU32LE (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private rdU32BE (buf: byte[]) (off: int) : uint32 =
    (uint32 buf.[off] <<< 24)
    ||| (uint32 buf.[off + 1] <<< 16)
    ||| (uint32 buf.[off + 2] <<< 8)
    ||| uint32 buf.[off + 3]

let private wrU16LE (buf: byte[]) (off: int) (v: int) : unit =
    buf.[off] <- byte (v &&& 0xFF)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFF)

let private wrU32LE (buf: byte[]) (off: int) (v: uint32) : unit =
    buf.[off] <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private wrU32BE (buf: byte[]) (off: int) (v: uint32) : unit =
    buf.[off] <- byte ((v >>> 24) &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 3] <- byte (v &&& 0xFFu)

let private startsWith (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < prefix.Length do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

let private endsWith (s: string) (suffix: string) : bool =
    if s.Length < suffix.Length then false
    else
        let start = s.Length - suffix.Length
        let mutable ok = true
        let mutable i = 0
        while ok && i < suffix.Length do
            if s.[start + i] <> suffix.[i] then ok <- false
            i <- i + 1
        ok

let private containsSubstr (hay: string) (needle: string) : bool =
    if needle.Length = 0 then true
    elif hay.Length < needle.Length then false
    else
        let limit = hay.Length - needle.Length
        let mutable found = false
        let mutable i = 0
        while not found && i <= limit do
            let mutable eq = true
            let mutable j = 0
            while eq && j < needle.Length do
                if hay.[i + j] <> needle.[j] then eq <- false
                j <- j + 1
            if eq then found <- true
            i <- i + 1
        found

let private indexOfChar (s: string) (ch: char) (fromIdx: int) : int =
    let mutable found = -1
    let mutable i = fromIdx
    while found < 0 && i < s.Length do
        if s.[i] = ch then found <- i
        i <- i + 1
    found

let private replaceChar (s: string) (oldCh: char) (newCh: char) : string =
    let mutable out = ""
    let mutable i = 0
    while i < s.Length do
        let c = s.[i]
        out <- out + string (if c = oldCh then newCh else c)
        i <- i + 1
    out

let private toLowerAscii (s: string) : string =
    let mutable out = ""
    let mutable i = 0
    while i < s.Length do
        let c = int s.[i]
        if c >= 65 && c <= 90 then
            out <- out + string (char (c + 32))
        else
            out <- out + string s.[i]
        i <- i + 1
    out

let private isSafeArchivePath (path: string) : bool =
    if path.Length = 0 then false
    elif path.[0] = '/' || path.[0] = '\\' then false
    else
        let mutable ok = true
        let mutable segStart = 0
        let mutable i = 0
        while ok && i <= path.Length do
            if i = path.Length || path.[i] = '/' || path.[i] = '\\' then
                if i < path.Length && path.[i] = '\\' then
                    ok <- false
                else
                    let segLen = i - segStart
                    if segLen = 0 then
                        // Allow single trailing '/' only for directory entries.
                        if i < path.Length then ok <- false
                    else
                        let seg = path.Substring(segStart, segLen)
                        if seg = "." || seg = ".." then ok <- false
                segStart <- i + 1
            else
                let c = int path.[i]
                if c < 32 || c >= 127 then ok <- false
            i <- i + 1
        ok

let private isNativeExt (path: string) : bool =
    let low = toLowerAscii path
    endsWith low ".so"
    || endsWith low ".pyd"
    || endsWith low ".dylib"
    || endsWith low ".jnilib"
    || endsWith low ".dll"
    || containsSubstr low ".so."

let private subBytes (src: byte[]) (off: int) (len: int) : byte[] =
    let out = Array.zeroCreate<byte> len
    let mutable i = 0
    while i < len do
        out.[i] <- src.[off + i]
        i <- i + 1
    out

let private copyInto (src: byte[]) (dst: byte[]) (dstOff: int) : unit =
    let mutable i = 0
    while i < src.Length do
        dst.[dstOff + i] <- src.[i]
        i <- i + 1

// ============================================================================
// Pure-F# minimal ZIP parser (STORE method 0) over immutable byte arrays
// Used by both Python pure-wheel zipimport and JVM .jar ClassLoader adapters.
// ============================================================================

type ZipEntry = {
    Name: string
    Method: int
    DataOff: int
    DataLen: int
}

type LoaderError =
    | PackageErr of Packages.PackageError
    | FreezeFailed
    | BadFormat of string
    | TraversalRejected of string
    | NativeCodeRejected of string
    | EntryNotFound of string
    | ModuleMismatch of string
    | MissingManifest

type LoaderResult<'T> =
    | LoadOk of 'T
    | LoadErr of LoaderError

// Find End-of-Central-Directory (PK\x05\x06) scanning backwards from tail.
let private findZipEocd (zip: byte[]) : int =
    if zip.Length < 22 then -1
    else
        let minOff = if zip.Length > 65557 then zip.Length - 65557 else 0
        let mutable pos = zip.Length - 22
        let mutable found = -1
        while found < 0 && pos >= minOff do
            if zip.[pos] = 0x50uy && zip.[pos + 1] = 0x4Buy && zip.[pos + 2] = 0x05uy && zip.[pos + 3] = 0x06uy then
                found <- pos
            else
                pos <- pos - 1
        found

let parseZipStore (zip: byte[]) : LoaderResult<ZipEntry[]> =
    let eocd = findZipEocd zip
    if eocd < 0 then
        LoadErr (BadFormat "missing ZIP EOCD signature")
    else
        let totalEntries = rdU16LE zip (eocd + 10)
        let cdSize = int64 (rdU32LE zip (eocd + 12))
        let cdOff = int64 (rdU32LE zip (eocd + 16))
        if totalEntries < 0 || totalEntries > 1024 then
            LoadErr (BadFormat "ZIP entry count out of bounds")
        elif cdOff < 0L || cdSize < 0L || cdOff + cdSize > int64 zip.Length then
            LoadErr (BadFormat "ZIP central directory out of bounds")
        else
            let entries = Array.zeroCreate<ZipEntry> totalEntries
            let mutable pos = int cdOff
            let cdEnd = int (cdOff + cdSize)
            let mutable idx = 0
            let mutable errOpt : LoaderError option = None
            while idx < totalEntries && errOpt.IsNone do
                if pos > cdEnd - 46 then
                    errOpt <- Some (BadFormat "truncated ZIP central directory record")
                elif rdU32LE zip pos <> 0x02014B50u then
                    errOpt <- Some (BadFormat "bad ZIP central directory magic")
                else
                    let meth = rdU16LE zip (pos + 10)
                    let compSize = int64 (rdU32LE zip (pos + 20))
                    let uncompSize = int64 (rdU32LE zip (pos + 24))
                    let nameLen = rdU16LE zip (pos + 28)
                    let extraLen = rdU16LE zip (pos + 30)
                    let commentLen = rdU16LE zip (pos + 32)
                    let localOff = int64 (rdU32LE zip (pos + 42))
                    if pos + 46 + nameLen + extraLen + commentLen > cdEnd then
                        errOpt <- Some (BadFormat "ZIP central directory entry overflows")
                    else
                        let name = asciiSlice zip (pos + 46) nameLen
                        if not (isSafeArchivePath name) then
                            errOpt <- Some (TraversalRejected name)
                        elif localOff < 0L || localOff > int64 (zip.Length - 30) then
                            errOpt <- Some (BadFormat "ZIP local header out of bounds")
                        elif rdU32LE zip (int localOff) <> 0x04034B50u then
                            errOpt <- Some (BadFormat "bad ZIP local header magic")
                        else
                            let lhOff = int localOff
                            let lhNameLen = rdU16LE zip (lhOff + 26)
                            let lhExtraLen = rdU16LE zip (lhOff + 28)
                            let dataOff = int64 lhOff + 30L + int64 lhNameLen + int64 lhExtraLen
                            if meth <> 0 then
                                errOpt <- Some (BadFormat "only STORE (method 0) supported in probe ZIP reader")
                            elif compSize <> uncompSize || dataOff < 0L || dataOff + compSize > int64 zip.Length then
                                errOpt <- Some (BadFormat "ZIP member payload out of bounds")
                            else
                                entries.[idx] <- {
                                    Name = name
                                    Method = meth
                                    DataOff = int dataOff
                                    DataLen = int compSize
                                }
                                pos <- pos + 46 + nameLen + extraLen + commentLen
                                idx <- idx + 1
            match errOpt with
            | Some e -> LoadErr e
            | None -> LoadOk entries

// Build a deterministic STORE (method 0) ZIP archive in memory (for tests/probe).
let buildZipStore (members: (string * byte[])[]) : byte[] =
    let mutable localTotal = 0
    let mutable cdTotal = 0
    let localOffs = Array.zeroCreate<int> members.Length
    let mutable i = 0
    while i < members.Length do
        let (name, data) = members.[i]
        localOffs.[i] <- localTotal
        localTotal <- localTotal + 30 + name.Length + data.Length
        cdTotal <- cdTotal + 46 + name.Length
        i <- i + 1
    let buf = Array.zeroCreate<byte> (localTotal + cdTotal + 22)
    let mutable pos = 0
    i <- 0
    while i < members.Length do
        let (name, data) = members.[i]
        wrU32LE buf pos 0x04034B50u
        wrU16LE buf (pos + 4) 20
        wrU16LE buf (pos + 8) 0 // STORE
        wrU32LE buf (pos + 18) (uint32 data.Length)
        wrU32LE buf (pos + 22) (uint32 data.Length)
        wrU16LE buf (pos + 26) name.Length
        copyInto (asciiBytes name) buf (pos + 30)
        copyInto data buf (pos + 30 + name.Length)
        pos <- pos + 30 + name.Length + data.Length
        i <- i + 1
    let cdStart = pos
    i <- 0
    while i < members.Length do
        let (name, data) = members.[i]
        wrU32LE buf pos 0x02014B50u
        wrU16LE buf (pos + 4) 20
        wrU16LE buf (pos + 6) 20
        wrU16LE buf (pos + 10) 0 // STORE
        wrU32LE buf (pos + 20) (uint32 data.Length)
        wrU32LE buf (pos + 24) (uint32 data.Length)
        wrU16LE buf (pos + 28) name.Length
        wrU32LE buf (pos + 42) (uint32 localOffs.[i])
        copyInto (asciiBytes name) buf (pos + 46)
        pos <- pos + 46 + name.Length
        i <- i + 1
    let cdSize = pos - cdStart
    wrU32LE buf pos 0x06054B50u
    wrU16LE buf (pos + 8) members.Length
    wrU16LE buf (pos + 10) members.Length
    wrU32LE buf (pos + 12) (uint32 cdSize)
    wrU32LE buf (pos + 16) (uint32 cdStart)
    buf

// ============================================================================
// Synthetic binary payload builders (minimal valid PE/IL, BEAM, JVM .class)
// ============================================================================

/// Minimal valid PE32+ image carrying a non-zero CLR COMDescriptor directory (#14)
/// when `isManagedClr = true`, or a pure native PE32+ DLL when `false`.
let makeSyntheticPeDll (isManagedClr: bool) : byte[] =
    let buf = Array.zeroCreate<byte> 512
    // DOS header ("MZ") + e_lfanew = 0x80
    buf.[0] <- 0x4Duy; buf.[1] <- 0x5Auy
    wrU32LE buf 0x3C 0x80u
    // PE\0\0 signature
    buf.[0x80] <- 0x50uy; buf.[0x81] <- 0x45uy
    // COFF header (20 bytes at 0x84): machine=x64 (0x8664), SizeOfOptionalHeader=240 (0xF0) at 0x94
    wrU16LE buf 0x84 0x8664
    wrU16LE buf 0x94 0xF0
    // Optional header PE32+ (magic=0x020B at 0x84 + 20 = 0x98)
    wrU16LE buf 0x98 0x020B
    // NumberOfRvaAndSizes at OptHdr + 108 = 0x98 + 108 = 0x104
    wrU32LE buf 0x104 16u
    // DataDirectory[14] (COMDescriptor / CLR header) at OptHdr + 112 + 14*8 = 0x178
    if isManagedClr then
        wrU32LE buf 0x178 0x2000u // RVA
        wrU32LE buf 0x17C 72u     // Size
    buf

/// Minimal valid Erlang OTP IFF FOR1/BEAM binary with AtU8, Code, ExpT chunks.
let makeSyntheticBeam (moduleName: string) : byte[] =
    let modLen = moduleName.Length
    // AtU8 chunk payload: 4-byte BE atom count (1) + 1-byte len + ascii name
    let atPayloadLen = 5 + modLen
    let atPadded = (atPayloadLen + 3) &&& (~~~3)
    // Code chunk payload: 20 bytes (subsize=16, iset=0, maxop=180, labels=1, funs=1)
    let codePayloadLen = 20
    // ExpT chunk payload: 4 bytes count=0
    let expPayloadLen = 4
    let bodyLen = 4 + (8 + atPadded) + (8 + codePayloadLen) + (8 + expPayloadLen)
    let buf = Array.zeroCreate<byte> (8 + bodyLen)
    copyInto (asciiBytes "FOR1") buf 0
    wrU32BE buf 4 (uint32 bodyLen)
    copyInto (asciiBytes "BEAM") buf 8
    let mutable p = 12
    copyInto (asciiBytes "AtU8") buf p
    wrU32BE buf (p + 4) (uint32 atPayloadLen)
    wrU32BE buf (p + 8) 1u // 1 atom
    buf.[p + 12] <- byte modLen
    copyInto (asciiBytes moduleName) buf (p + 13)
    p <- p + 8 + atPadded
    copyInto (asciiBytes "Code") buf p
    wrU32BE buf (p + 4) (uint32 codePayloadLen)
    wrU32BE buf (p + 8) 16u
    wrU32BE buf (p + 16) 180u
    p <- p + 8 + codePayloadLen
    copyInto (asciiBytes "ExpT") buf p
    wrU32BE buf (p + 4) (uint32 expPayloadLen)
    wrU32BE buf (p + 8) 0u
    buf

/// Minimal valid JVM classfile header (0xCAFEBABE, minor=0, major=65 = Java 21).
let makeSyntheticJvmClass (majorVer: int) (tag: byte) : byte[] =
    let buf = Array.zeroCreate<byte> 16
    wrU32BE buf 0 0xCAFEBABEu
    buf.[4] <- 0uy; buf.[5] <- 0uy
    buf.[6] <- byte ((majorVer >>> 8) &&& 0xFF)
    buf.[7] <- byte (majorVer &&& 0xFF)
    buf.[8] <- 0uy; buf.[9] <- 1uy // constant_pool_count = 1
    buf.[10] <- tag
    buf

// ============================================================================
// Adapter 1: .NET TPA / AssemblyLoadContext closure over Packages/1 FrozenBuf
// ============================================================================

type DotNetTpaEntry = {
    AssemblyName: string
    AssetPath: string
    Image: FrozenAsset
}

type DotNetTpaClosure = {
    Entries: DotNetTpaEntry[]
}

let private validateManagedPeDll (bytes: byte[]) : LoaderResult<unit> =
    if bytes.Length < 0x180 then
        LoadErr (BadFormat "PE image too short")
    elif bytes.[0] <> 0x4Duy || bytes.[1] <> 0x5Auy then
        LoadErr (BadFormat "missing MZ header")
    else
        let peOff = int (rdU32LE bytes 0x3C)
        if peOff < 0 || peOff > bytes.Length - 0x100 then
            LoadErr (BadFormat "PE offset out of bounds")
        elif bytes.[peOff] <> 0x50uy || bytes.[peOff + 1] <> 0x45uy || bytes.[peOff + 2] <> 0uy || bytes.[peOff + 3] <> 0uy then
            LoadErr (BadFormat "missing PE signature")
        else
            let optOff = peOff + 24
            let magic = rdU16LE bytes optOff
            let ddOff = if magic = 0x020B then optOff + 112 elif magic = 0x010B then optOff + 96 else -1
            if ddOff < 0 || ddOff + 15 * 8 > bytes.Length then
                LoadErr (BadFormat "unsupported PE optional header")
            else
                // Data directory 14 = CLR / COMDescriptor header (must be non-zero for pure managed IL).
                let clrRva = rdU32LE bytes (ddOff + 14 * 8)
                let clrSize = rdU32LE bytes (ddOff + 14 * 8 + 4)
                if clrRva = 0u || clrSize = 0u then
                    LoadErr (NativeCodeRejected "PE DLL has no CLR header (pure native binary)")
                else
                    LoadOk ()

let loadDotNetTpaClosure (view: Packages.PackageView) (tpaManifestPath: string) : LoaderResult<DotNetTpaClosure> =
    match Packages.openAsset view tpaManifestPath with
    | Packages.Err e -> LoadErr (PackageErr e)
    | Packages.Ok raw ->
        let text = asciiSlice raw 0 raw.Length
        let entries = ResizeArray<DotNetTpaEntry>()
        let mutable errOpt : LoaderError option = None
        let mutable pos = 0
        while pos < text.Length && errOpt.IsNone do
            let nlIdx = indexOfChar text '\n' pos
            let lineEnd = if nlIdx < 0 then text.Length else nlIdx
            let rawLine = text.Substring(pos, lineEnd - pos)
            let line = if rawLine.Length > 0 && rawLine.[rawLine.Length - 1] = '\r' then rawLine.Substring(0, rawLine.Length - 1) else rawLine
            pos <- lineEnd + 1
            if line.Length > 0 && not (startsWith line "#") then
                let eq = indexOfChar line '=' 0
                if eq <= 0 || eq >= line.Length - 1 then
                    errOpt <- Some (BadFormat "malformed tpa.list line")
                else
                    let asmName = line.Substring(0, eq)
                    let relPath = line.Substring(eq + 1, line.Length - eq - 1)
                    if not (isSafeArchivePath relPath) then
                        errOpt <- Some (TraversalRejected relPath)
                    elif endsWith (toLowerAscii relPath) ".so" || endsWith (toLowerAscii relPath) ".dylib" then
                        errOpt <- Some (NativeCodeRejected relPath)
                    else
                        match Packages.openAsset view relPath with
                        | Packages.Err e -> errOpt <- Some (PackageErr e)
                        | Packages.Ok dllBytes ->
                            match validateManagedPeDll dllBytes with
                            | LoadErr e -> errOpt <- Some e
                            | LoadOk () ->
                                match freezeBytes dllBytes with
                                | None -> errOpt <- Some FreezeFailed
                                | Some fb ->
                                    entries.Add { AssemblyName = asmName; AssetPath = relPath; Image = fb }
        match errOpt with
        | Some e ->
            let mutable k = 0
            while k < entries.Count do
                frozenRelease entries.[k].Image
                k <- k + 1
            LoadErr e
        | None ->
            let arr = Array.zeroCreate<DotNetTpaEntry> entries.Count
            let mutable k = 0
            while k < entries.Count do
                arr.[k] <- entries.[k]
                k <- k + 1
            LoadOk { Entries = arr }

let resolveDotNetAssembly (closure: DotNetTpaClosure) (assemblyName: string) : LoaderResult<byte[]> =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < closure.Entries.Length do
        if closure.Entries.[i].AssemblyName = assemblyName then found <- i
        i <- i + 1
    if found < 0 then LoadErr (EntryNotFound assemblyName)
    else
        match frozenCopy closure.Entries.[found].Image with
        | None -> LoadErr FreezeFailed
        | Some data -> LoadOk data

let releaseDotNetTpa (closure: DotNetTpaClosure) : unit =
    let mutable i = 0
    while i < closure.Entries.Length do
        frozenRelease closure.Entries.[i].Image
        i <- i + 1

// ============================================================================
// Adapter 2: Python pure-wheel zipimport / MetaPathFinder over FrozenBuf
// ============================================================================

type PyWheelFinder = {
    Archive: FrozenAsset
    Entries: ZipEntry[]
}

let openPyPureWheel (view: Packages.PackageView) (wheelAssetPath: string) (requirePure: bool) : LoaderResult<PyWheelFinder> =
    match Packages.openAsset view wheelAssetPath with
    | Packages.Err e -> LoadErr (PackageErr e)
    | Packages.Ok raw ->
        match parseZipStore raw with
        | LoadErr e -> LoadErr e
        | LoadOk entries ->
            let mutable foundWheelMeta = false
            let mutable isPureLib = false
            let mutable nativeHit = ""
            let mutable i = 0
            while i < entries.Length do
                let e = entries.[i]
                if requirePure && isNativeExt e.Name then
                    nativeHit <- e.Name
                if endsWith e.Name ".dist-info/WHEEL" then
                    foundWheelMeta <- true
                    let meta = asciiSlice raw e.DataOff e.DataLen
                    if containsSubstr meta "Root-Is-Purelib: true" then
                        isPureLib <- true
                i <- i + 1
            if nativeHit.Length > 0 then
                LoadErr (NativeCodeRejected nativeHit)
            elif not foundWheelMeta then
                LoadErr MissingManifest
            elif requirePure && not isPureLib then
                LoadErr (NativeCodeRejected "WHEEL metadata is not Root-Is-Purelib: true")
            else
                match freezeBytes raw with
                | None -> LoadErr FreezeFailed
                | Some fb -> LoadOk { Archive = fb; Entries = entries }

let pyZipImportModule (finder: PyWheelFinder) (dottedName: string) : LoaderResult<byte[]> =
    if dottedName.Length = 0 || containsSubstr dottedName ".." || containsSubstr dottedName "/" then
        LoadErr (TraversalRejected dottedName)
    else
        let relBase = replaceChar dottedName '.' '/'
        let candMod = relBase + ".py"
        let candPkg = relBase + "/__init__.py"
        let mutable foundIdx = -1
        let mutable i = 0
        while foundIdx < 0 && i < finder.Entries.Length do
            let name = finder.Entries.[i].Name
            if name = candMod || name = candPkg then foundIdx <- i
            i <- i + 1
        if foundIdx < 0 then LoadErr (EntryNotFound dottedName)
        else
            match frozenCopy finder.Archive with
            | None -> LoadErr FreezeFailed
            | Some bytes ->
                let e = finder.Entries.[foundIdx]
                LoadOk (subBytes bytes e.DataOff e.DataLen)

let releasePyWheel (finder: PyWheelFinder) : unit =
    frozenRelease finder.Archive

// ============================================================================
// Adapter 3: Erlang .beam code-server closure over FrozenBuf
// ============================================================================

type BeamModule = {
    ModuleName: string
    Image: FrozenAsset
}

let private parseBeamHeader (raw: byte[]) : LoaderResult<string> =
    if raw.Length < 12 then
        LoadErr (BadFormat "BEAM file truncated")
    elif asciiSlice raw 0 4 <> "FOR1" || asciiSlice raw 8 4 <> "BEAM" then
        LoadErr (BadFormat "missing FOR1/BEAM header")
    else
        let formLen = int64 (rdU32BE raw 4)
        if formLen < 4L || 8L + formLen > int64 raw.Length then
            LoadErr (BadFormat "BEAM FOR1 length out of bounds")
        else
            let limit = 8 + int formLen
            let mutable pos = 12
            let mutable atomName = ""
            let mutable hasCode = false
            let mutable errOpt : LoaderError option = None
            while pos <= limit - 8 && errOpt.IsNone do
                let tag = asciiSlice raw pos 4
                let chunkLen = int64 (rdU32BE raw (pos + 4))
                let dataOff = pos + 8
                let padded = (chunkLen + 3L) &&& (~~~3L)
                if chunkLen < 0L || int64 dataOff + padded > int64 limit then
                    errOpt <- Some (BadFormat "BEAM chunk out of bounds")
                else
                    if tag = "AtU8" || tag = "Atom" then
                        if chunkLen >= 5L then
                            let atomCount = int (rdU32BE raw dataOff)
                            if atomCount >= 1 then
                                let nameLen = int raw.[dataOff + 4]
                                if nameLen > 0 && 5 + nameLen <= int chunkLen then
                                    atomName <- asciiSlice raw (dataOff + 5) nameLen
                    elif tag = "Code" then
                        if chunkLen >= 16L then hasCode <- true
                    pos <- dataOff + int padded
            match errOpt with
            | Some e -> LoadErr e
            | None when not hasCode -> LoadErr (BadFormat "BEAM missing Code chunk")
            | None when atomName.Length = 0 -> LoadErr (BadFormat "BEAM missing module atom")
            | None -> LoadOk atomName

let loadBeamModule (view: Packages.PackageView) (expectedModName: string) (assetPath: string) : LoaderResult<BeamModule> =
    match Packages.openAsset view assetPath with
    | Packages.Err e -> LoadErr (PackageErr e)
    | Packages.Ok raw ->
        match parseBeamHeader raw with
        | LoadErr e -> LoadErr e
        | LoadOk actualMod ->
            if actualMod <> expectedModName then
                LoadErr (ModuleMismatch actualMod)
            else
                match freezeBytes raw with
                | None -> LoadErr FreezeFailed
                | Some fb -> LoadOk { ModuleName = actualMod; Image = fb }

let releaseBeamModule (bm: BeamModule) : unit =
    frozenRelease bm.Image

// ============================================================================
// Adapter 4: JVM .jar ClassLoader closure over FrozenBuf
// ============================================================================

type JvmJarLoader = {
    Archive: FrozenAsset
    Entries: ZipEntry[]
}

let openJvmJar (view: Packages.PackageView) (jarAssetPath: string) (requirePureBytecode: bool) : LoaderResult<JvmJarLoader> =
    match Packages.openAsset view jarAssetPath with
    | Packages.Err e -> LoadErr (PackageErr e)
    | Packages.Ok raw ->
        match parseZipStore raw with
        | LoadErr e -> LoadErr e
        | LoadOk entries ->
            let mutable hasManifest = false
            let mutable nativeHit = ""
            let mutable i = 0
            while i < entries.Length do
                let name = entries.[i].Name
                if name = "META-INF/MANIFEST.MF" then hasManifest <- true
                if requirePureBytecode && isNativeExt name then
                    nativeHit <- name
                i <- i + 1
            if nativeHit.Length > 0 then
                LoadErr (NativeCodeRejected nativeHit)
            elif not hasManifest then
                LoadErr MissingManifest
            else
                match freezeBytes raw with
                | None -> LoadErr FreezeFailed
                | Some fb -> LoadOk { Archive = fb; Entries = entries }

let jvmLoadClass (loader: JvmJarLoader) (className: string) : LoaderResult<byte[]> =
    if className.Length = 0 || containsSubstr className ".." then
        LoadErr (TraversalRejected className)
    else
        let target = (replaceChar className '.' '/') + ".class"
        let mutable foundIdx = -1
        let mutable i = 0
        while foundIdx < 0 && i < loader.Entries.Length do
            if loader.Entries.[i].Name = target then foundIdx <- i
            i <- i + 1
        if foundIdx < 0 then LoadErr (EntryNotFound target)
        else
            match frozenCopy loader.Archive with
            | None -> LoadErr FreezeFailed
            | Some bytes ->
                let e = loader.Entries.[foundIdx]
                if e.DataLen < 10 then
                    LoadErr (BadFormat "JVM classfile truncated")
                else
                    let cls = subBytes bytes e.DataOff e.DataLen
                    let magic = rdU32BE cls 0
                    let major = (int cls.[6] <<< 8) ||| int cls.[7]
                    if magic <> 0xCAFEBABEu then
                        LoadErr (BadFormat "JVM classfile bad magic (expected 0xCAFEBABE)")
                    elif major < 45 || major > 70 then
                        LoadErr (BadFormat "JVM classfile major version out of range")
                    else
                        LoadOk cls

let releaseJvmJar (loader: JvmJarLoader) : unit =
    frozenRelease loader.Archive

// ============================================================================
// Self-contained probe runner (callable on both host FSI and KVM bootProbe)
// ============================================================================

type ProbeSummary = {
    Passed: int
    Failed: int
}

// Inspectable RAM backend so denial (d) can flip a single bit and confirm
// Packages/1 SHA-256 verification returns Err CorruptStore.
let private makeInspectableBackend (totalBlocks: int) : struct (BlockLease.BlockBackend * byte[][]) =
    let blocks = Array.init totalBlocks (fun _ -> Array.zeroCreate<byte> BlockLease.BlockSize)
    let copyBlk (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) =
        let mutable i = 0
        while i < BlockLease.BlockSize do
            dst.[dstOff + i] <- src.[srcOff + i]
            i <- i + 1
    let backend : BlockLease.BlockBackend =
        { TotalBlocks = int64 totalBlocks
          ReadBlock = fun blk dst dstOff ->
              if blk < 0L || blk >= int64 totalBlocks || dstOff < 0 || dstOff > dst.Length - BlockLease.BlockSize then
                  false
              else
                  copyBlk blocks.[int blk] 0 dst dstOff
                  true
          WriteBlock = fun blk src srcOff ->
              if blk < 0L || blk >= int64 totalBlocks || srcOff < 0 || srcOff > src.Length - BlockLease.BlockSize then
                  false
              else
                  copyBlk src srcOff blocks.[int blk] 0
                  true
          Flush = fun () -> true }
    struct (backend, blocks)

#if RBT
let private runTrustedRboChecks (minter: RboMinter) (grant: Packages.ClosureGrant) (vCore: Packages.PackageView) (vUntrusted: Packages.PackageView) (record: string -> bool -> unit) : unit =
    let expected = asciiBytes "SYNTH-RBO-HEADER-V1"

    // 1. Boot-once enforcement: second call to rboMintAuthority () MUST return None.
    record "trustedRbo: second rboMintAuthority() returns None" (Option.isNone (rboMintAuthority ()))

    // 2. Plain FrozenBuf cannot be relabelled as TrustedRbo over IPC/CapRpc.
    let struct (_, tx, rx) = endpointCreate 8
    let plainH = bufAllocPrivate (expected.Length * 1<bytes>)
    let plainRejected =
        if plainH = 0 then false
        else
            Rt.bytesCopyIn expected (bufAddrPtr plainH)
            let plainFb = bufFreeze plainH
            if plainFb = noFrozenBuf then
                bufRelease plainH
                false
            else
                let sent = bufFrozenSend4 tx CapRpc.trustedCodeKind 0 plainFb 0
                let tag = if sent then sync (endpointRecvEvent rx) 0 else -1
                let struct (status, _, handle, _) = if tag >= 0 then endpointTryRead3 rx else struct (0, 0, 0, 0)
                let forged = status = 1 && tag = CapRpc.trustedCodeKind && Option.isNone (rboReceive rx handle)
                bufFrozenRelease plainFb
                forged
    record "trustedRbo: plain FrozenBuf rejected by rboReceive" plainRejected

    // 3. UntrustedArtifact view rejected by requireTrustedRboHandle.
    let untrustedDenied =
        match Packages.requireTrustedRboHandle minter vUntrusted "plugin.rbo" with
        | Packages.Err Packages.UntrustedForNative -> true
        | Packages.Ok rbo -> rboRelease rbo; false
        | _ -> false
    record "trustedRbo: requireTrustedRboHandle rejects UntrustedArtifact" untrustedDenied

    // 4. Genuine TrustedRbo survives rboSend/rboReceive, rejects replay and boxReceive,
    //    and works through RootEnv.packagesClosureService (CapRpc.trustedCodeKind) + PkgAppHost.loadTrusted.
    match Packages.requireTrustedRboHandle minter vCore "core.rbo" with
    | Packages.Err _ -> record "trustedRbo: requireTrustedRboHandle core.rbo" false
    | Packages.Ok rbo ->
        let readOk =
            rboLength rbo = expected.Length &&
            (match rboReadBytes rbo with Some b -> bytesEqual b expected | None -> false)
        record "trustedRbo: mint & rboReadBytes match" readOk

        let ipcOk =
            if not (rboSend tx CapRpc.trustedCodeKind rbo) then false
            else
                let tag = sync (endpointRecvEvent rx) 0
                let struct (status, _, handle, _) = endpointTryRead3 rx
                if status <> 1 || tag <> CapRpc.trustedCodeKind then false
                else
                    match rboReceive rx handle with
                    | None -> false
                    | Some rbo2 ->
                        let matchOk =
                            match rboReadBytes rbo2 with Some b -> bytesEqual b expected | None -> false
                        let replayBlocked = Option.isNone (rboReceive rx handle)
                        rboRelease rbo2
                        matchOk && replayBlocked
        record "trustedRbo: rboSend/rboReceive round-trip & no replay" ipcOk

        let boxRejected =
            if not (rboSend tx CapRpc.moduleKind rbo) then false
            else
                let tag = sync (endpointRecvEvent rx) 0
                let struct (status, _, handle, _) = endpointTryRead3 rx
                status = 1 && tag = CapRpc.moduleKind && Option.isNone (boxReceive rx handle)
        record "trustedRbo: TrustedRbo rejected by boxReceive" boxRejected

        let svc = RootEnv.packagesClosureService minter grant
        let capRpcOk =
            match CapRpc.byName svc "resolve" (CapRpc.Text "core-native") with
            | CapRpc.Capability _ as viewSvc ->
                match CapRpc.byName viewSvc "requireTrustedRbo" (CapRpc.Text "core.rbo") with
                | CapRpc.TrustedCode capRbo as v ->
                    let ok =
                        CapRpc.kind v = CapRpc.trustedCodeKind &&
                        (match rboReadBytes capRbo with Some b -> bytesEqual b expected | None -> false)
                    rboRelease capRbo
                    ok
                | _ -> false
            | _ -> false
        let capRpcDenied =
            match CapRpc.byName svc "resolve" (CapRpc.Text "third-party") with
            | CapRpc.Capability _ as viewSvc ->
                match CapRpc.byName viewSvc "requireTrustedRbo" (CapRpc.Text "plugin.rbo") with
                | CapRpc.Error code -> code = CapRpc.denied
                | CapRpc.TrustedCode capRbo -> rboRelease capRbo; false
                | _ -> false
            | _ -> false
        record "trustedRbo: CapRpc Packages/1 returns TrustedCode & denies untrusted" (capRpcOk && capRpcDenied)

        // Synthetic non-RBP1 bytes must be cleanly rejected by loadTrusted without crashing.
        let loadGateOk = Option.isNone (PkgAppHost.loadTrusted rbo)
        record "trustedRbo: PkgAppHost.loadTrusted rejects non-RBP1 synthetic payload cleanly" loadGateOk

        rboRelease rbo

    endpointCloseSend tx |> ignore
    endpointCloseRecv rx |> ignore

let private runAllWithMinter (minterOpt: RboMinter option) : ProbeSummary =
#else
let runAll () : ProbeSummary =
#endif
    let mutable passed = 0
    let mutable failed = 0
    let record (label: string) (cond: bool) =
        if cond then
            passed <- passed + 1
        else
            failed <- failed + 1
            putS "[PKG-LOADER-PROBE] FAIL: "
            putS label
            nl ()

    let struct (backend, rawBlocks) = makeInspectableBackend 256
    match Packages.createStore backend 16 with
    | Packages.Err _ ->
        record "createStore" false
        { Passed = passed; Failed = failed }
    | Packages.Ok store ->
        // --------------------------------------------------------------------
        // 1. Multi-asset staging, canonical SHA-256 digest & provenance check
        // --------------------------------------------------------------------
        let rboPayload = asciiBytes "SYNTH-RBO-HEADER-V1"
        let assetCfg = asciiBytes "mode=immutable\n"
        let st1 =
            match Packages.beginStage store "core-native" "1.0.0" Packages.TrustedManagedRbo [||] [| "core.rbo" |] with
            | Packages.Ok s -> Some s
            | Packages.Err _ -> None
        let refCore1 =
            match st1 with
            | None -> record "beginStage core-native v1" false; None
            | Some s ->
                let okAdd1 = match Packages.addAsset s "cfg/app.ini" assetCfg with Packages.Ok () -> true | _ -> false
                let okAdd2 = match Packages.addAsset s "core.rbo" rboPayload with Packages.Ok () -> true | _ -> false
                // Mutate caller buffer after addAsset: committed copy MUST be unaffected.
                rboPayload.[0] <- byte 'X'
                record "addAsset core-native v1" (okAdd1 && okAdd2)
                match Packages.commitStage s with
                | Packages.Ok r -> Some r
                | Packages.Err _ -> record "commitStage core-native v1" false; None

        // Canonical asset ordering -> inserting in reverse yields identical SHA-256 digest.
        let refCoreCanonical =
            match Packages.beginStage store "core-native" "1.0.0" Packages.TrustedManagedRbo [||] [| "core.rbo" |] with
            | Packages.Err _ -> None
            | Packages.Ok s ->
                ignore (Packages.addAsset s "core.rbo" (asciiBytes "SYNTH-RBO-HEADER-V1"))
                ignore (Packages.addAsset s "cfg/app.ini" assetCfg)
                match Packages.commitStage s with
                | Packages.Ok r -> Some r
                | Packages.Err _ -> None
        record "canonical SHA-256 digest order-independent"
            (match refCore1, refCoreCanonical with Some a, Some b -> a.DigestHex = b.DigestHex | _ -> false)

        // Conflicting provenance with identical digest MUST be rejected (Err Denied).
        let provConflictDenied =
            match Packages.beginStage store "core-native" "1.0.0" Packages.UntrustedArtifact [||] [| "core.rbo" |] with
            | Packages.Err _ -> false
            | Packages.Ok s ->
                ignore (Packages.addAsset s "core.rbo" (asciiBytes "SYNTH-RBO-HEADER-V1"))
                ignore (Packages.addAsset s "cfg/app.ini" assetCfg)
                match Packages.commitStage s with
                | Packages.Err Packages.Denied -> true
                | _ -> false
        record "conflicting provenance rejected (Err Denied)" provConflictDenied

        // Stage core-native v2 for atomic switch & rollback test.
        let refCore2 =
            match Packages.beginStage store "core-native" "2.0.0" Packages.TrustedManagedRbo [||] [| "core.rbo" |] with
            | Packages.Err _ -> None
            | Packages.Ok s ->
                ignore (Packages.addAsset s "core.rbo" (asciiBytes "SYNTH-RBO-HEADER-V2"))
                match Packages.commitStage s with
                | Packages.Ok r -> Some r
                | Packages.Err _ -> None

        // Stage an untrusted package (also carrying a file named "plugin.rbo").
        let refUntrusted =
            match Packages.beginStage store "third-party" "0.1.0" Packages.UntrustedArtifact [||] [| "plugin.rbo" |] with
            | Packages.Err _ -> None
            | Packages.Ok s ->
                ignore (Packages.addAsset s "plugin.rbo" (asciiBytes "UNTRUSTED-BYTES"))
                match Packages.commitStage s with
                | Packages.Ok r -> Some r
                | Packages.Err _ -> None

        // Stage a secret package NOT bound into the app's closure grant.
        let refSecret =
            match Packages.beginStage store "secret-vault" "1.0.0" Packages.UntrustedArtifact [||] [| "key.txt" |] with
            | Packages.Err _ -> None
            | Packages.Ok s ->
                ignore (Packages.addAsset s "key.txt" (asciiBytes "DO-NOT-LEAK"))
                match Packages.commitStage s with
                | Packages.Ok r -> Some r
                | Packages.Err _ -> None

        // --------------------------------------------------------------------
        // 2. Stage multi-language runtime packages (UntrustedArtifact)
        // --------------------------------------------------------------------
        let refDotNet =
            match Packages.beginStage store "dotnet-app" "1.0.0" Packages.UntrustedArtifact [||] [| "tpa.list" |] with
            | Packages.Err _ -> None
            | Packages.Ok s ->
                ignore (Packages.addAsset s "tpa.list" (asciiBytes "# TPA closure\nApp.Core=lib/App.Core.dll\n"))
                ignore (Packages.addAsset s "lib/App.Core.dll" (makeSyntheticPeDll true))
                ignore (Packages.addAsset s "tpa-native.list" (asciiBytes "NativeLib=lib/NativeLib.dll\n"))
                ignore (Packages.addAsset s "lib/NativeLib.dll" (makeSyntheticPeDll false))
                match Packages.commitStage s with
                | Packages.Ok r -> Some r
                | Packages.Err _ -> None

        let goodWhl =
            buildZipStore
                [| "demo_pkg/__init__.py", asciiBytes "VALUE = 42\n"
                   "demo_pkg/hello.py", asciiBytes "def greet(): return 'from-whl'\n"
                   "demo_pkg-1.0.dist-info/WHEEL", asciiBytes "Wheel-Version: 1.0\nRoot-Is-Purelib: true\nTag: py3-none-any\n" |]
        let badNativeWhl =
            buildZipStore
                [| "evil_ext/__init__.py", asciiBytes ""
                   "evil_ext/_speedups.cpython-314-x86_64-linux-gnu.so", asciiBytes "\x7FELF"
                   "evil_ext-1.0.dist-info/WHEEL", asciiBytes "Wheel-Version: 1.0\nRoot-Is-Purelib: false\n" |]
        let badTraversalWhl =
            buildZipStore
                [| "../escape.py", asciiBytes "pwn\n"
                   "bad-1.0.dist-info/WHEEL", asciiBytes "Wheel-Version: 1.0\nRoot-Is-Purelib: true\n" |]

        let refPy =
            match Packages.beginStage store "py-app" "1.0.0" Packages.UntrustedArtifact [||] [| "demo_pkg.whl" |] with
            | Packages.Err _ -> None
            | Packages.Ok s ->
                ignore (Packages.addAsset s "demo_pkg.whl" goodWhl)
                ignore (Packages.addAsset s "evil_native.whl" badNativeWhl)
                ignore (Packages.addAsset s "evil_trav.whl" badTraversalWhl)
                match Packages.commitStage s with
                | Packages.Ok r -> Some r
                | Packages.Err _ -> None

        let refBeam =
            match Packages.beginStage store "erl-app" "1.0.0" Packages.UntrustedArtifact [||] [| "demo_srv.beam" |] with
            | Packages.Err _ -> None
            | Packages.Ok s ->
                ignore (Packages.addAsset s "demo_srv.beam" (makeSyntheticBeam "demo_srv"))
                ignore (Packages.addAsset s "wrong_mod.beam" (makeSyntheticBeam "impostor"))
                match Packages.commitStage s with
                | Packages.Ok r -> Some r
                | Packages.Err _ -> None

        let goodJar =
            buildZipStore
                [| "META-INF/MANIFEST.MF", asciiBytes "Manifest-Version: 1.0\nMain-Class: demo.Main\n"
                   "demo/Main.class", makeSyntheticJvmClass 65 0x42uy |]
        let badNativeJar =
            buildZipStore
                [| "META-INF/MANIFEST.MF", asciiBytes "Manifest-Version: 1.0\n"
                   "native/libjni.so", asciiBytes "\x7FELF"
                   "demo/Main.class", makeSyntheticJvmClass 65 0x42uy |]

        let refJvm =
            match Packages.beginStage store "jvm-app" "1.0.0" Packages.UntrustedArtifact [||] [| "demo.jar" |] with
            | Packages.Err _ -> None
            | Packages.Ok s ->
                ignore (Packages.addAsset s "demo.jar" goodJar)
                ignore (Packages.addAsset s "native.jar" badNativeJar)
                match Packages.commitStage s with
                | Packages.Ok r -> Some r
                | Packages.Err _ -> None

        match refCore1, refCore2, refUntrusted, refSecret, refDotNet, refPy, refBeam, refJvm with
        | Some rC1, Some rC2, Some rUnt, Some rSec, Some rDot, Some rPy, Some rBeam, Some rJvm ->
            // Bind secret-vault only to an admin profile so GC won't drop it.
            ignore (Packages.bindProfile store "vault-only" [| rSec |])

            // Bind app profile v1 (does NOT include secret-vault).
            let gen1 =
                match Packages.bindProfile store "app" [| rC1; rUnt; rDot; rPy; rBeam; rJvm |] with
                | Packages.Ok g -> g
                | Packages.Err _ -> -1L
            record "bindProfile app v1" (gen1 = 1L)

            match Packages.delegateClosure store "app" with
            | Packages.Err _ -> record "delegateClosure v1" false
            | Packages.Ok grantV1 ->
                // Denial (a): native ring-0 load of UntrustedArtifact
                match Packages.resolve grantV1 "third-party" with
                | Packages.Err _ -> record "resolve third-party" false
                | Packages.Ok vUnt ->
                    let deniedNative =
                        match Packages.requireTrustedRbo vUnt "plugin.rbo" with
                        | Packages.Err Packages.UntrustedForNative -> true
                        | _ -> false
                    record "denial(a): requireTrustedRbo blocks UntrustedArtifact" deniedNative

                // Trusted core-native passes requireTrustedRbo and keeps original unmutated bytes.
                match Packages.resolve grantV1 "core-native" with
                | Packages.Err _ -> record "resolve core-native v1" false
                | Packages.Ok vCore1 ->
                    let trustedOk =
                        match Packages.requireTrustedRbo vCore1 "core.rbo" with
                        | Packages.Ok b -> bytesEqual b (asciiBytes "SYNTH-RBO-HEADER-V1")
                        | _ -> false
                    record "trusted core-native v1 requireTrustedRbo + mutation isolation" trustedOk

                    // Denial (b): path traversal rejected on openAsset & staging
                    let travOpen1 = match Packages.openAsset vCore1 "../secret-vault/key.txt" with Packages.Err Packages.InvalidAsset -> true | _ -> false
                    let travOpen2 = match Packages.openAsset vCore1 "/etc/passwd" with Packages.Err Packages.InvalidAsset -> true | _ -> false
                    let travOpen3 = match Packages.openAsset vCore1 "cfg\\app.ini" with Packages.Err Packages.InvalidAsset -> true | _ -> false
                    let travOpen4 = match Packages.openAsset vCore1 "./core.rbo" with Packages.Err Packages.InvalidAsset -> true | _ -> false
                    let travStage =
                        match Packages.beginStage store "bad-trav" "1.0.0" Packages.UntrustedArtifact [||] [||] with
                        | Packages.Ok bs ->
                            match Packages.addAsset bs "a/../b" (asciiBytes "x") with
                            | Packages.Err Packages.InvalidAsset -> true
                            | _ -> false
                        | _ -> false
                    record "denial(b): path traversal rejected" (travOpen1 && travOpen2 && travOpen3 && travOpen4 && travStage)

                    // Denial (d): mutating committed package assets via asReadOnlyVfs rejected
                    let roBacking = Packages.asReadOnlyVfs vCore1
                    let roProv = VfsScope.createProvider roBacking
                    let roWriteDenied =
                        match VfsScope.issueRootGrant roProv 1L "" VfsScope.ReadWrite 65536L 16 with
                        | VfsScope.Err _ -> false
                        | VfsScope.Ok vg ->
                            let w = match VfsScope.write vg "evil.txt" (asciiBytes "x") with VfsScope.Err VfsScope.Denied -> true | _ -> false
                            let d = match VfsScope.delete vg "core.rbo" with VfsScope.Err VfsScope.Denied -> true | _ -> false
                            let m = match VfsScope.mkdir vg "dir" with VfsScope.Err VfsScope.Denied -> true | _ -> false
                            w && d && m
                    record "denial(d): asReadOnlyVfs denies write/delete/mkdir" roWriteDenied

#if RBT
                    match minterOpt with
                    | Some minter ->
                        match Packages.resolve grantV1 "third-party" with
                        | Packages.Ok vUnt2 -> runTrustedRboChecks minter grantV1 vCore1 vUnt2 record
                        | Packages.Err _ -> record "trustedRbo: resolve third-party" false
                    | None -> ()
#endif

                // Denial (c): reading a package outside ClosureGrant
                let outOfClosure =
                    match Packages.resolve grantV1 "secret-vault" with
                    | Packages.Err Packages.Denied -> true
                    | _ -> false
                record "denial(c): out-of-closure resolve denied" outOfClosure

                // ------------------------------------------------------------
                // 3. Exercise all 4 FrozenBuf language loader adapters
                // ------------------------------------------------------------
                match Packages.resolve grantV1 "dotnet-app" with
                | Packages.Err _ -> record "resolve dotnet-app" false
                | Packages.Ok vDot ->
                    let managedOk =
                        match loadDotNetTpaClosure vDot "tpa.list" with
                        | LoadErr _ -> false
                        | LoadOk tpa ->
                            let okAsm = match resolveDotNetAssembly tpa "App.Core" with LoadOk b -> b.Length = 512 | _ -> false
                            let missAsm = match resolveDotNetAssembly tpa "System.Private.Unlisted" with LoadErr (EntryNotFound _) -> true | _ -> false
                            releaseDotNetTpa tpa
                            okAsm && missAsm
                    let nativeBlocked =
                        match loadDotNetTpaClosure vDot "tpa-native.list" with
                        | LoadErr (NativeCodeRejected _) -> true
                        | _ -> false
                    record "adapter(.NET): TPA/ALC managed closure ok, native PE denied" (managedOk && nativeBlocked)

                match Packages.resolve grantV1 "py-app" with
                | Packages.Err _ -> record "resolve py-app" false
                | Packages.Ok vPy ->
                    let pyOk =
                        match openPyPureWheel vPy "demo_pkg.whl" true with
                        | LoadErr _ -> false
                        | LoadOk finder ->
                            let okMod =
                                match pyZipImportModule finder "demo_pkg.hello" with
                                | LoadOk b -> bytesEqual b (asciiBytes "def greet(): return 'from-whl'\n")
                                | _ -> false
                            let okPkg =
                                match pyZipImportModule finder "demo_pkg" with
                                | LoadOk b -> bytesEqual b (asciiBytes "VALUE = 42\n")
                                | _ -> false
                            let badTrav =
                                match pyZipImportModule finder "../escape" with
                                | LoadErr (TraversalRejected _) -> true
                                | _ -> false
                            releasePyWheel finder
                            okMod && okPkg && badTrav
                    let pyNativeBlocked =
                        match openPyPureWheel vPy "evil_native.whl" true with
                        | LoadErr (NativeCodeRejected _) -> true
                        | _ -> false
                    let pyTravBlocked =
                        match openPyPureWheel vPy "evil_trav.whl" true with
                        | LoadErr (TraversalRejected _) -> true
                        | _ -> false
                    record "adapter(Python): pure-wheel zipimport ok, .so & ../ denied" (pyOk && pyNativeBlocked && pyTravBlocked)

                match Packages.resolve grantV1 "erl-app" with
                | Packages.Err _ -> record "resolve erl-app" false
                | Packages.Ok vBeam ->
                    let beamOk =
                        match loadBeamModule vBeam "demo_srv" "demo_srv.beam" with
                        | LoadOk bm ->
                            let lenOk = frozenLen bm.Image > 12
                            releaseBeamModule bm
                            lenOk
                        | LoadErr _ -> false
                    let beamMismatch =
                        match loadBeamModule vBeam "demo_srv" "wrong_mod.beam" with
                        | LoadErr (ModuleMismatch "impostor") -> true
                        | _ -> false
                    record "adapter(Erlang): .beam FOR1/AtU8 ok, impostor rejected" (beamOk && beamMismatch)

                match Packages.resolve grantV1 "jvm-app" with
                | Packages.Err _ -> record "resolve jvm-app" false
                | Packages.Ok vJvm ->
                    let jvmOk =
                        match openJvmJar vJvm "demo.jar" true with
                        | LoadErr _ -> false
                        | LoadOk loader ->
                            let clsOk =
                                match jvmLoadClass loader "demo.Main" with
                                | LoadOk b -> b.Length = 16 && b.[0] = 0xCAuy && b.[1] = 0xFEuy && b.[2] = 0xBAuy && b.[3] = 0xBEuy
                                | _ -> false
                            let clsMiss =
                                match jvmLoadClass loader "java.lang.Unsafe" with
                                | LoadErr (EntryNotFound _) -> true
                                | _ -> false
                            releaseJvmJar loader
                            clsOk && clsMiss
                    let jvmNativeBlocked =
                        match openJvmJar vJvm "native.jar" true with
                        | LoadErr (NativeCodeRejected _) -> true
                        | _ -> false
                    record "adapter(JVM): .jar ClassLoader 0xCAFEBABE ok, JNI .so denied" (jvmOk && jvmNativeBlocked)

                // ------------------------------------------------------------
                // 4. Denial (e): Atomic profile switch (v1->v2), rollback (v2->v1),
                //    and immediate grant revocation
                // ------------------------------------------------------------
                let gen2 =
                    match Packages.bindProfile store "app" [| rC2; rUnt; rDot; rPy; rBeam; rJvm |] with
                    | Packages.Ok g -> g
                    | Packages.Err _ -> -1L
                let v2Ok =
                    match Packages.delegateClosure store "app" with
                    | Packages.Ok grantV2 ->
                        match Packages.resolve grantV2 "core-native" with
                        | Packages.Ok view2 ->
                            match Packages.requireTrustedRbo view2 "core.rbo" with
                            | Packages.Ok b -> bytesEqual b (asciiBytes "SYNTH-RBO-HEADER-V2")
                            | _ -> false
                        | _ -> false
                    | _ -> false
                // Rollback to v1
                let gen3 =
                    match Packages.bindProfile store "app" [| rC1; rUnt; rDot; rPy; rBeam; rJvm |] with
                    | Packages.Ok g -> g
                    | Packages.Err _ -> -1L
                let rollbackOk =
                    match Packages.delegateClosure store "app" with
                    | Packages.Ok grantV3 ->
                        match Packages.resolve grantV3 "core-native" with
                        | Packages.Ok view3 ->
                            match Packages.requireTrustedRbo view3 "core.rbo" with
                            | Packages.Ok b -> bytesEqual b (asciiBytes "SYNTH-RBO-HEADER-V1")
                            | _ -> false
                        | _ -> false
                    | _ -> false
                // Revoke immediately kills stale grants
                Packages.revokeProfileGrants store "app"
                let revokedOk =
                    match Packages.resolve grantV1 "core-native" with
                    | Packages.Err Packages.Revoked -> true
                    | _ -> false
                record "denial(e): atomic switch v1->v2, rollback v2->v1, revoke" (gen2 > gen1 && gen3 > gen2 && v2Ok && rollbackOk && revokedOk)

            // ----------------------------------------------------------------
            // 5. Bit-flip tamper check caught by SHA-256 verification
            // ----------------------------------------------------------------
            let needle = asciiBytes "SYNTH-RBO-HEADER-V1"
            let mutable flipped = false
            let mutable bi = 0
            while not flipped && bi < rawBlocks.Length do
                let blk = rawBlocks.[bi]
                let mutable off = 0
                while not flipped && off <= blk.Length - needle.Length do
                    let mutable eq = true
                    let mutable k = 0
                    while eq && k < needle.Length do
                        if blk.[off + k] <> needle.[k] then eq <- false
                        k <- k + 1
                    if eq then
                        blk.[off] <- blk.[off] ^^^ 0x01uy
                        flipped <- true
                    off <- off + 1
                bi <- bi + 1
            let tamperDetected =
                if not flipped then false
                else
                    match Packages.delegateClosure store "app" with
                    | Packages.Err _ -> false
                    | Packages.Ok g ->
                        match Packages.resolve g "core-native" with
                        | Packages.Err _ -> false
                        | Packages.Ok view ->
                            match Packages.openAsset view "core.rbo" with
                            | Packages.Err Packages.CorruptStore -> true
                            | _ -> false
            record "denial(d+): single bit-flip rejected as CorruptStore" tamperDetected
        | _ ->
            record "stage all probe packages" false

        { Passed = passed; Failed = failed }

#if RBT
let runAll () : ProbeSummary = runAllWithMinter None

let bootProbeWithMinter (minter: RboMinter) : unit =
    putS "[PKG-LOADER-PROBE] starting...\n"
    let s = runAllWithMinter (Some minter)
    putS "[PKG-LOADER-PROBE] passed="
    putd s.Passed
    putS " failed="
    putd s.Failed
    nl ()
    if s.Failed = 0 then
        putS "[PKG-LOADER-PROBE] ALL PASS\n"
    else
        putS "[PKG-LOADER-PROBE] FAIL\n"
#endif

let bootProbe () : unit =
    putS "[PKG-LOADER-PROBE] starting...\n"
    let s = runAll ()
    putS "[PKG-LOADER-PROBE] passed="
    putd s.Passed
    putS " failed="
    putd s.Failed
    nl ()
    if s.Failed = 0 then
        putS "[PKG-LOADER-PROBE] ALL PASS\n"
    else
        putS "[PKG-LOADER-PROBE] FAIL\n"
