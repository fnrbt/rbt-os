module RbtPkg.Rpk1Format

open System
open System.Buffers.Binary
open System.Collections.Generic
open System.Security.Cryptography
open System.Text

// ============================================================================
// Exact binary encoder/decoder/verifier for rbt-os Packages/1 RPK1 bundles
// and RPKI catalog indexes.
//
// Matches:
//   - user/packages/packages.fs       (computePackageDigest, validateAssetPath)
//   - os/pal_probe.fs      (provisionRuntimePackage, buildPkgCatalog)
//   - services/storage/vfs_scope.fs      (maxSegmentLen = 255, maxPathDepth = 32)
//   - user/libc/rbt_musl_crt0.c (RPKI header + RBT_PKG_INDEX_HASH_HI/LO)
// ============================================================================

[<Literal>]
let Rpk1MagicStr = "RPK1"

[<Literal>]
let RpkiMagicStr = "RPKI"

[<Literal>]
let MaxRpkAssets = 64

[<Literal>]
let MaxRpkBytes = 33554432 // 32 MiB cap (os/pal_probe.fs: maxRpkBytes)

[<Literal>]
let MaxVfsPathBytes = 256 // os/pal_probe.fs: maxVfsPathBytes

[<Literal>]
let MaxRpkiPathBytes = 255 // rbt_musl_crt0.c: plen < RBT_POSIX_PATH_MAX (256)

[<Literal>]
let MaxSegmentLen = 255 // services/storage/vfs_scope.fs: maxSegmentLen

[<Literal>]
let MaxPathDepth = 32 // services/storage/vfs_scope.fs: maxPathDepth

[<Literal>]
let MaxRpkiBufferBytes = 16384 // rbt_musl_crt0.c: RBT_PKG_INDEX_MAX_BUF

/// Reserved lookup key in os/pal_probe.fs and user/libc/rbt_musl_crt0.c ("RPK1IDX1").
let IndexHashHi: uint64 = 0x52504B3149445831UL

/// Reserved lookup key low word in os/pal_probe.fs and user/libc/rbt_musl_crt0.c.
let IndexHashLo: uint64 = 0x0000000000000001UL

[<Literal>]
let DefaultPackageName = "pal-runtime"

[<Literal>]
let DefaultPackageVersion = "1.0.0"

let private rpk1MagicBytes = [| 0x52uy; 0x50uy; 0x4Buy; 0x31uy |] // "RPK1"
let private rpkiMagicBytes = [| 0x52uy; 0x50uy; 0x4Buy; 0x49uy |] // "RPKI"

type RpkAsset = {
    Path: string
    Data: byte[]
}

type RpkAssetDigest = {
    Path: string
    Size: int64
    Sha256Hex: string
    HashHi: uint64
    HashLo: uint64
}

type RpkiEntry = {
    Path: string
    HashHi: uint64
    HashLo: uint64
    Size: int64
}

type RpkBundle = {
    Assets: RpkAsset[]
}

/// Ordinal ASCII comparison matching user/packages/packages.fs: compareAscii.
let compareAscii (a: string) (b: string) : int =
    let na = a.Length
    let nb = b.Length
    let limit = if na < nb then na else nb
    let mutable i = 0
    let mutable cmp = 0
    while cmp = 0 && i < limit do
        let ca = int a.[i]
        let cb = int b.[i]
        if ca < cb then cmp <- -1
        elif ca > cb then cmp <- 1
        i <- i + 1
    if cmp <> 0 then cmp
    elif na < nb then -1
    elif na > nb then 1
    else 0

/// Lowercase FIPS 180-4 SHA-256 hex digest.
let sha256Hex (data: byte[]) : string =
    let hash = SHA256.HashData(data)
    Convert.ToHexStringLower(hash)

/// Compute (hashHi, hashLo) matching os/pal_probe.fs:
///   parseHexI64 digest 0, parseHexI64 digest 16
/// which is the first 16 bytes of SHA-256 interpreted as two big-endian uint64 values.
let sha256ToHashPair (data: byte[]) : uint64 * uint64 =
    let hash = SHA256.HashData(data)
    let hi = BinaryPrimitives.ReadUInt64BigEndian(hash.AsSpan(0, 8))
    let lo = BinaryPrimitives.ReadUInt64BigEndian(hash.AsSpan(8, 8))
    (hi, lo)

/// Extract (hashHi, hashLo) from a 64-char SHA-256 hex digest.
let digestHexToHashPair (digestHex: string) : Result<uint64 * uint64, string> =
    if isNull digestHex || digestHex.Length <> 64 then
        Error "SHA-256 hex digest must be 64 characters"
    else
        try
            let bytes = Convert.FromHexString(digestHex.AsSpan(0, 32))
            let hi = BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(0, 8))
            let lo = BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(8, 8))
            Ok (hi, lo)
        with ex ->
            Error (sprintf "Invalid SHA-256 hex digest: %s" ex.Message)

let describeAsset (asset: RpkAsset) : RpkAssetDigest =
    let hash = SHA256.HashData(asset.Data)
    let hi = BinaryPrimitives.ReadUInt64BigEndian(hash.AsSpan(0, 8))
    let lo = BinaryPrimitives.ReadUInt64BigEndian(hash.AsSpan(8, 8))
    {
        Path = asset.Path
        Size = int64 asset.Data.Length
        Sha256Hex = Convert.ToHexStringLower(hash)
        HashHi = hi
        HashLo = lo
    }

/// Strictly validate a relative asset path identically to
/// user/packages/packages.fs:validateAssetPath and os/pal_probe.fs:validateVfsPathBytes.
let validateAssetPath (path: string) : Result<unit, string> =
    if isNull path || path.Length = 0 then
        Error "Asset path must not be empty"
    elif path.Length > MaxVfsPathBytes then
        Error (sprintf "Asset path exceeds %d bytes: '%s'" MaxVfsPathBytes path)
    elif path.Length > MaxRpkiPathBytes then
        Error (sprintf "Asset path exceeds RPKI max length %d bytes: '%s'" MaxRpkiPathBytes path)
    elif path.[0] = '/' then
        Error (sprintf "Asset path must not start with '/': '%s'" path)
    elif path.[path.Length - 1] = '/' then
        Error (sprintf "Asset path must not end with '/': '%s'" path)
    else
        let n = path.Length
        let mutable segCount = 0
        let mutable pos = 0
        let mutable err: string option = None
        while err.IsNone && pos < n do
            let start = pos
            while err.IsNone && pos < n && path.[pos] <> '/' do
                let c = int path.[pos]
                if c < 32 || c >= 127 || c = 92 then
                    err <- Some (sprintf "Asset path contains invalid character (0x%02X): '%s'" c path)
                pos <- pos + 1
            if err.IsNone then
                let segLen = pos - start
                if segLen <= 0 then
                    err <- Some (sprintf "Asset path contains empty segment: '%s'" path)
                elif segLen > MaxSegmentLen then
                    err <- Some (sprintf "Asset path segment exceeds %d bytes: '%s'" MaxSegmentLen path)
                else
                    let seg = path.Substring(start, segLen)
                    if seg = "." || seg = ".." then
                        err <- Some (sprintf "Asset path contains forbidden segment '%s': '%s'" seg path)
                    else
                        segCount <- segCount + 1
                        if segCount > MaxPathDepth then
                            err <- Some (sprintf "Asset path exceeds max depth %d: '%s'" MaxPathDepth path)
                if err.IsNone && pos < n then
                    pos <- pos + 1
                    if pos >= n || path.[pos] = '/' then
                        err <- Some (sprintf "Asset path contains empty/trailing segment: '%s'" path)
        match err with
        | Some msg -> Error msg
        | None when segCount = 0 -> Error (sprintf "Asset path has no segments: '%s'" path)
        | None -> Ok ()

/// Sort assets canonically by ASCII path and validate uniqueness, paths, and bounds.
let normalizeAssets (assets: RpkAsset[]) : Result<RpkAsset[], string> =
    if isNull assets || assets.Length = 0 then
        Error "RPK1 bundle must contain at least 1 asset"
    elif assets.Length > MaxRpkAssets then
        Error (sprintf "RPK1 bundle exceeds max asset count %d (got %d)" MaxRpkAssets assets.Length)
    else
        let copy = Array.copy assets
        Array.Sort(copy, fun a b -> compareAscii a.Path b.Path)
        let seen = HashSet<string>(StringComparer.Ordinal)
        let mutable err: string option = None
        let mutable i = 0
        while err.IsNone && i < copy.Length do
            let a = copy.[i]
            if isNull a.Data then
                err <- Some (sprintf "Asset '%s' has null data" a.Path)
            else
                match validateAssetPath a.Path with
                | Error m -> err <- Some m
                | Ok () ->
                    if not (seen.Add(a.Path)) then
                        err <- Some (sprintf "Duplicate asset path '%s'" a.Path)
                    elif a.Data.Length > MaxRpkBytes then
                        err <- Some (sprintf "Asset '%s' exceeds max size %d bytes" a.Path MaxRpkBytes)
            i <- i + 1
        match err with
        | Some msg -> Error msg
        | None -> Ok copy

let private sha256UpdateU32LE (inc: IncrementalHash) (v: uint32) : unit =
    let mutable tmp = Array.zeroCreate<byte> 4
    BinaryPrimitives.WriteUInt32LittleEndian(tmp.AsSpan(), v)
    inc.AppendData(tmp)

let private sha256UpdateAscii (inc: IncrementalHash) (s: string) : unit =
    sha256UpdateU32LE inc (uint32 s.Length)
    let bytes = Encoding.ASCII.GetBytes(s)
    inc.AppendData(bytes)

/// Compute the canonical Packages/1 SHA-256 package digest matching
/// user/packages/packages.fs:computePackageDigest byte-for-byte.
let computePackageDigest (name: string) (version: string) (assets: RpkAsset[]) : Result<string, string> =
    match normalizeAssets assets with
    | Error m -> Error m
    | Ok sorted ->
        use inc = IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
        sha256UpdateAscii inc "RBTPKG1"
        sha256UpdateAscii inc name
        sha256UpdateAscii inc version
        sha256UpdateU32LE inc 0u // deps count
        sha256UpdateU32LE inc 0u // entrypoints count
        sha256UpdateU32LE inc (uint32 sorted.Length)
        for a in sorted do
            sha256UpdateAscii inc a.Path
            sha256UpdateU32LE inc (uint32 a.Data.Length)
            if a.Data.Length > 0 then
                inc.AppendData(a.Data)
        Ok (Convert.ToHexStringLower(inc.GetHashAndReset()))

/// Encode an RPK1 bundle deterministically (canonically sorted by ASCII path).
/// Exact wire format matches os/pal_probe.fs:provisionRuntimePackage with zero trailing bytes.
let encodeRpk1 (assets: RpkAsset[]) : Result<byte[], string> =
    match normalizeAssets assets with
    | Error m -> Error m
    | Ok sorted ->
        let mutable total = 8L
        for a in sorted do
            total <- total + 4L + int64 a.Path.Length + 4L + int64 a.Data.Length
        if total > int64 MaxRpkBytes then
            Error (sprintf "RPK1 bundle size %d exceeds max %d bytes" total MaxRpkBytes)
        else
            let out = Array.zeroCreate<byte> (int total)
            Array.Copy(rpk1MagicBytes, 0, out, 0, 4)
            BinaryPrimitives.WriteUInt32LittleEndian(out.AsSpan(4, 4), uint32 sorted.Length)
            let mutable pos = 8
            for a in sorted do
                let pathLen = a.Path.Length
                BinaryPrimitives.WriteUInt32LittleEndian(out.AsSpan(pos, 4), uint32 pathLen)
                pos <- pos + 4
                let written = Encoding.ASCII.GetBytes(a.Path, 0, pathLen, out, pos)
                pos <- pos + written
                BinaryPrimitives.WriteUInt32LittleEndian(out.AsSpan(pos, 4), uint32 a.Data.Length)
                pos <- pos + 4
                if a.Data.Length > 0 then
                    Buffer.BlockCopy(a.Data, 0, out, pos, a.Data.Length)
                    pos <- pos + a.Data.Length
            Ok out

/// Decode and strictly validate an RPK1 bundle byte-for-byte against
/// os/pal_probe.fs:provisionRuntimePackage rules.
let decodeRpk1 (rpk: byte[]) : Result<RpkBundle, string> =
    if isNull rpk || rpk.Length < 8 || rpk.Length > MaxRpkBytes then
        Error (sprintf "RPK1 bundle size out of bounds (got %d, valid 8..%d)" (if isNull rpk then 0 else rpk.Length) MaxRpkBytes)
    elif rpk.[0] <> rpk1MagicBytes.[0] || rpk.[1] <> rpk1MagicBytes.[1] || rpk.[2] <> rpk1MagicBytes.[2] || rpk.[3] <> rpk1MagicBytes.[3] then
        Error "RPK1 bad magic (expected 'RPK1')"
    else
        let countU = BinaryPrimitives.ReadUInt32LittleEndian(rpk.AsSpan(4, 4))
        if countU = 0u || countU > uint32 MaxRpkAssets then
            Error (sprintf "RPK1 invalid asset count %u (valid 1..%d)" countU MaxRpkAssets)
        else
            let count = int countU
            let assets = Array.zeroCreate<RpkAsset> count
            let seen = HashSet<string>(StringComparer.Ordinal)
            let mutable pos = 8
            let mutable err: string option = None
            let mutable i = 0
            while err.IsNone && i < count do
                if pos > rpk.Length - 4 then
                    err <- Some (sprintf "RPK1 truncated nameLen at asset %d" i)
                else
                    let nameLenU = BinaryPrimitives.ReadUInt32LittleEndian(rpk.AsSpan(pos, 4))
                    pos <- pos + 4
                    if nameLenU = 0u || nameLenU > uint32 MaxVfsPathBytes || int nameLenU > rpk.Length - pos then
                        err <- Some (sprintf "RPK1 invalid asset name length %u at asset %d" nameLenU i)
                    else
                        let nameLen = int nameLenU
                        // Verify all path bytes are strict printable ASCII before decoding
                        let mutable nonAscii = false
                        let mutable k = 0
                        while not nonAscii && k < nameLen do
                            let b = rpk.[pos + k]
                            if b < 32uy || b >= 127uy then
                                nonAscii <- true
                            k <- k + 1
                        if nonAscii then
                            err <- Some (sprintf "RPK1 non-ASCII or control byte in path at asset %d" i)
                        else
                            let pathStr = Encoding.ASCII.GetString(rpk, pos, nameLen)
                            pos <- pos + nameLen
                            match validateAssetPath pathStr with
                            | Error m -> err <- Some (sprintf "RPK1 invalid asset path at index %d: %s" i m)
                            | Ok () ->
                                if not (seen.Add(pathStr)) then
                                    err <- Some (sprintf "RPK1 duplicate asset path '%s'" pathStr)
                                elif pos > rpk.Length - 4 then
                                    err <- Some (sprintf "RPK1 truncated dataLen for '%s'" pathStr)
                                else
                                    let dataLenU = BinaryPrimitives.ReadUInt32LittleEndian(rpk.AsSpan(pos, 4))
                                    pos <- pos + 4
                                    if dataLenU > uint32 MaxRpkBytes || int dataLenU > rpk.Length - pos then
                                        err <- Some (sprintf "RPK1 invalid asset data length %u for '%s'" dataLenU pathStr)
                                    else
                                        let dataLen = int dataLenU
                                        let dataBuf = Array.zeroCreate<byte> dataLen
                                        if dataLen > 0 then
                                            Buffer.BlockCopy(rpk, pos, dataBuf, 0, dataLen)
                                            pos <- pos + dataLen
                                        assets.[i] <- { Path = pathStr; Data = dataBuf }
                i <- i + 1
            match err with
            | Some msg -> Error msg
            | None when pos <> rpk.Length ->
                Error (sprintf "RPK1 trailing bytes detected (parsed %d, file length %d)" pos rpk.Length)
            | None ->
                Ok { Assets = assets }

/// Encode an RPKI catalog index matching os/pal_probe.fs:buildPkgCatalog
/// and user/libc/rbt_musl_crt0.c:rbt_crt_mount_pkg byte-for-byte.
let encodeRpkiIndex (assets: RpkAsset[]) : Result<byte[], string> =
    if isNull assets || assets.Length > MaxRpkAssets then
        Error (sprintf "RPKI invalid asset count (max %d)" MaxRpkAssets)
    else
        let mutable total = 8
        let mutable err: string option = None
        let entries = Array.zeroCreate<RpkiEntry> assets.Length
        let seen = HashSet<string>(StringComparer.Ordinal)
        let mutable i = 0
        while err.IsNone && i < assets.Length do
            let a = assets.[i]
            match validateAssetPath a.Path with
            | Error m -> err <- Some m
            | Ok () ->
                if not (seen.Add(a.Path)) then
                    err <- Some (sprintf "RPKI duplicate asset path '%s'" a.Path)
                else
                    let hi, lo = sha256ToHashPair a.Data
                    entries.[i] <- {
                        Path = a.Path
                        HashHi = hi
                        HashLo = lo
                        Size = int64 a.Data.Length
                    }
                    total <- total + 4 + a.Path.Length + 24
            i <- i + 1
        match err with
        | Some msg -> Error msg
        | None when total > MaxRpkiBufferBytes ->
            Error (sprintf "RPKI index size %d exceeds crt0 buffer %d bytes" total MaxRpkiBufferBytes)
        | None ->
            let out = Array.zeroCreate<byte> total
            Array.Copy(rpkiMagicBytes, 0, out, 0, 4)
            BinaryPrimitives.WriteUInt32LittleEndian(out.AsSpan(4, 4), uint32 entries.Length)
            let mutable pos = 8
            for e in entries do
                BinaryPrimitives.WriteUInt32LittleEndian(out.AsSpan(pos, 4), uint32 e.Path.Length)
                pos <- pos + 4
                pos <- pos + Encoding.ASCII.GetBytes(e.Path, 0, e.Path.Length, out, pos)
                BinaryPrimitives.WriteUInt64LittleEndian(out.AsSpan(pos, 8), e.HashHi)
                BinaryPrimitives.WriteUInt64LittleEndian(out.AsSpan(pos + 8, 8), e.HashLo)
                BinaryPrimitives.WriteInt64LittleEndian(out.AsSpan(pos + 16, 8), e.Size)
                pos <- pos + 24
            Ok out

/// Decode and validate an RPKI catalog index buffer byte-for-byte.
let decodeRpkiIndex (raw: byte[]) : Result<RpkiEntry[], string> =
    if isNull raw || raw.Length < 8 || raw.Length > MaxRpkiBufferBytes then
        Error (sprintf "RPKI buffer size out of bounds (got %d, valid 8..%d)" (if isNull raw then 0 else raw.Length) MaxRpkiBufferBytes)
    elif raw.[0] <> rpkiMagicBytes.[0] || raw.[1] <> rpkiMagicBytes.[1] || raw.[2] <> rpkiMagicBytes.[2] || raw.[3] <> rpkiMagicBytes.[3] then
        Error "RPKI bad magic (expected 'RPKI')"
    else
        let countU = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(4, 4))
        if countU > uint32 MaxRpkAssets then
            Error (sprintf "RPKI entry count %u exceeds max %d" countU MaxRpkAssets)
        else
            let count = int countU
            let entries = Array.zeroCreate<RpkiEntry> count
            let seen = HashSet<string>(StringComparer.Ordinal)
            let mutable pos = 8
            let mutable err: string option = None
            let mutable i = 0
            while err.IsNone && i < count do
                if pos > raw.Length - 4 then
                    err <- Some (sprintf "RPKI truncated pathLen at entry %d" i)
                else
                    let plenU = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(pos, 4))
                    pos <- pos + 4
                    if plenU = 0u || plenU > uint32 MaxRpkiPathBytes || int plenU > raw.Length - pos - 24 then
                        err <- Some (sprintf "RPKI invalid path length %u at entry %d" plenU i)
                    else
                        let plen = int plenU
                        let pathStr = Encoding.ASCII.GetString(raw, pos, plen)
                        pos <- pos + plen
                        match validateAssetPath pathStr with
                        | Error m -> err <- Some (sprintf "RPKI invalid path at entry %d: %s" i m)
                        | Ok () ->
                            if not (seen.Add(pathStr)) then
                                err <- Some (sprintf "RPKI duplicate entry path '%s'" pathStr)
                            else
                                let hi = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(pos, 8))
                                let lo = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(pos + 8, 8))
                                let sz = BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(pos + 16, 8))
                                pos <- pos + 24
                                if sz < 0L || sz > int64 MaxRpkBytes then
                                    err <- Some (sprintf "RPKI invalid size %d for '%s'" sz pathStr)
                                else
                                    entries.[i] <- { Path = pathStr; HashHi = hi; HashLo = lo; Size = sz }
                i <- i + 1
            match err with
            | Some msg -> Error msg
            | None when pos <> raw.Length ->
                Error (sprintf "RPKI trailing bytes detected (parsed %d, length %d)" pos raw.Length)
            | None ->
                Ok entries

/// Verify that an RPK1 bundle's decoded assets match an RPKI index byte-for-byte
/// (entry count, paths, order, sizes, and 128-bit SHA-256 hash pairs).
let verifyBundleAgainstIndex (bundle: RpkBundle) (rpkiRaw: byte[]) : Result<unit, string> =
    match decodeRpkiIndex rpkiRaw with
    | Error m -> Error m
    | Ok entries ->
        if bundle.Assets.Length <> entries.Length then
            Error (sprintf "RPKI entry count mismatch: bundle has %d, index has %d" bundle.Assets.Length entries.Length)
        else
            let mutable err: string option = None
            let mutable i = 0
            while err.IsNone && i < entries.Length do
                let a = bundle.Assets.[i]
                let e = entries.[i]
                if a.Path <> e.Path then
                    err <- Some (sprintf "RPKI path mismatch at entry %d: bundle='%s', index='%s'" i a.Path e.Path)
                elif int64 a.Data.Length <> e.Size then
                    err <- Some (sprintf "RPKI size mismatch for '%s': bundle=%d, index=%d" a.Path a.Data.Length e.Size)
                else
                    let hi, lo = sha256ToHashPair a.Data
                    if hi <> e.HashHi || lo <> e.HashLo then
                        err <- Some (sprintf "RPKI SHA-256 mismatch for '%s': bundle=%016x%016x, index=%016x%016x" a.Path hi lo e.HashHi e.HashLo)
                i <- i + 1
            match err with
            | Some msg -> Error msg
            | None -> Ok ()

/// Check whether an asset path looks like a native ELF binary that should be audited.
let isElfAssetPath (path: string) : bool =
    let lower = path.ToLowerInvariant()
    lower.EndsWith(".so") || lower.Contains(".so.") || lower.EndsWith(".elf")
