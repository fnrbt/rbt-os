module GenerationPackages

// Scoped read-only package service and client.
//
// A server lends exact package refs and exact asset paths out of one
// Packages.ClosureGrant. It cannot enumerate, look up a digest or reveal that
// anything outside its scope exists: all of those are the same Denied.
// Create one server per connection. Calls on a server must not overlap.
//
// Payload layouts (little endian, canonical ASCII, no trailing bytes):
//   name     = 1..64 name characters
//   ref      = u8 nameLength, u8 versionLength, name, version, 64 hex digits
//   target   = ref, u16 pathLength, path
//   metadata = u8 format (1), ref,
//              u16 assetCount, { i32 size, u16 pathLength, path }*,
//              u16 entrypointCount, { u16 assetIndex }*,
//              u16 dependencyCount, { ref }*

// Process links carry at most 15 pages per buffer; VM links use the same limit.
// Requests are at most MaxTargetBytes, replies at most one of these two.
[<Literal>]
let MaxReadBytes = 61440

[<Literal>]
let MaxMetadataBytes = 61440

[<Literal>]
let MaxPackages = 256

[<Literal>]
let MaxAssets = 1024

[<Literal>]
let MaxPathBytes = 1024

[<Literal>]
let private MaxNameBytes = 64

[<Literal>]
let private MaxVersionBytes = 32

[<Literal>]
let private DigestBytes = 64

[<Literal>]
let private MaxRefBytes = 162

[<Literal>]
let private MaxTargetBytes = 1188

[<Literal>]
let private MetadataFormat = 1

type ReadError =
    | Malformed     // invalid argument or noncanonical encoding
    | Denied        // outside the scope, whether or not it exists
    | Revoked       // the grant or connection is no longer live
    | OutOfRange    // offset is past the end of the asset
    | Exhausted     // a size limit or buffer allocation was exceeded
    | Unavailable   // the package store failed
    | Disconnected  // the transport produced no valid reply
    | BadReply      // the reply does not answer the request

type ReadResult<'T> =
    | Ok of 'T
    | Err of ReadError

/// Buffer access for one side of one connection.
type Buffers = {
    /// Copy a buffer of exactly this many bytes, else None. Borrows the reference.
    Read: Wire.SharedBuffer -> int -> byte[] option
    /// Copy bytes into a new buffer. The caller owns the returned reference.
    Create: byte[] -> Wire.SharedBuffer option
    /// Release one owned reference.
    Release: Wire.SharedBuffer -> unit
}

/// One exact package and the only asset paths a client may see in it.
type PackageScope = {
    Package: Packages.PackageRef
    Paths: string[]
}

type PackageMetadata = {
    Ref: Packages.PackageRef
    Assets: Packages.AssetInfo[]
    Entrypoints: string[]
    Dependencies: Packages.PackageRef[]
}

// ---------------------------------------------------------------------------
// Bytes and canonical text
// ---------------------------------------------------------------------------

let private get16 (b: byte[]) (off: int) : int =
    int b.[off] ||| (int b.[off + 1] <<< 8)

let private put16 (b: byte[]) (off: int) (v: int) : unit =
    b.[off] <- byte (v &&& 0xFF)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFF)

let private get32 (b: byte[]) (off: int) : int =
    get16 b off ||| (get16 b (off + 2) <<< 16)

let private put32 (b: byte[]) (off: int) (v: int) : unit =
    put16 b off (v &&& 0xFFFF)
    put16 b (off + 2) ((v >>> 16) &&& 0xFFFF)

/// The text must already be ASCII. Returns the next offset.
let private putText (b: byte[]) (off: int) (s: string) : int =
    let mutable i = 0
    while i < s.Length do
        b.[off + i] <- byte (int s.[i])
        i <- i + 1
    off + s.Length

let private isAscii (s: string) : bool =
    let mutable ok = true
    let mutable i = 0
    while ok && i < s.Length do
        if int s.[i] > 127 then ok <- false
        i <- i + 1
    ok

// Halving keeps the copying for a long path well below quadratic.
let rec private getText (b: byte[]) (off: int) (len: int) : string =
    if len <= 0 then ""
    elif len = 1 then string (char (int b.[off]))
    else
        let half = len / 2
        getText b off half + getText b (off + half) (len - half)

/// Compare a checked range with a complete array.
let private sameBytes (b: byte[]) (off: int) (len: int) (expected: byte[]) : bool =
    if len <> expected.Length then false
    else
        let mutable same = true
        let mutable i = 0
        while same && i < len do
            if b.[off + i] <> expected.[i] then same <- false
            i <- i + 1
        same

let private sameText (b: byte[]) (off: int) (len: int) (expected: string) : bool =
    if len <> expected.Length then false
    else
        let mutable same = true
        let mutable i = 0
        while same && i < len do
            if int b.[off + i] <> int expected.[i] then same <- false
            i <- i + 1
        same

let private sameRef (a: Packages.PackageRef) (b: Packages.PackageRef) : bool =
    a.Name = b.Name && a.Version = b.Version && a.DigestHex = b.DigestHex

let private isDots (b: byte[]) (off: int) (len: int) : bool =
    (len = 1 && int b.[off] = 46) || (len = 2 && int b.[off] = 46 && int b.[off + 1] = 46)

let private validName (b: byte[]) (off: int) (len: int) : bool =
    if len < 1 || len > MaxNameBytes || isDots b off len then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < len do
            let c = int b.[off + i]
            let allowed =
                (c >= 48 && c <= 57) || (c >= 65 && c <= 90) || (c >= 97 && c <= 122)
                || c = 45 || c = 46 || c = 95
            if not allowed then ok <- false
            i <- i + 1
        ok

let private validVersion (b: byte[]) (off: int) (len: int) : bool =
    if len < 1 || len > MaxVersionBytes then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < len do
            let c = int b.[off + i]
            if c < 33 || c > 126 || c = 47 || c = 92 then ok <- false
            i <- i + 1
        ok

let private validDigest (b: byte[]) (off: int) : bool =
    let mutable ok = true
    let mutable i = 0
    while ok && i < DigestBytes do
        let c = int b.[off + i]
        if not ((c >= 48 && c <= 57) || (c >= 97 && c <= 102)) then ok <- false
        i <- i + 1
    ok

/// The same relative path rules as the package store.
let private validPath (b: byte[]) (off: int) (len: int) : bool =
    if len < 1 || len > MaxPathBytes then false
    else
        let mutable ok = true
        let mutable depth = 0
        let mutable start = 0
        let mutable i = 0
        while ok && i <= len do
            // The end of the path closes the final segment, like a separator.
            let c = if i = len then 47 else int b.[off + i]
            if c = 47 then
                let size = i - start
                depth <- depth + 1
                if size < 1 || size > VfsScope.maxSegmentLen || depth > VfsScope.maxPathDepth
                   || isDots b (off + start) size then
                    ok <- false
                start <- i + 1
            elif c < 32 || c > 126 || c = 92 then ok <- false
            i <- i + 1
        ok

// ---------------------------------------------------------------------------
// References and metadata
// ---------------------------------------------------------------------------

let private refSize (r: Packages.PackageRef) : int =
    2 + r.Name.Length + r.Version.Length + DigestBytes

/// The reference must already be valid. Returns the next offset.
let private putRef (b: byte[]) (off: int) (r: Packages.PackageRef) : int =
    b.[off] <- byte r.Name.Length
    b.[off + 1] <- byte r.Version.Length
    let version = putText b (off + 2) r.Name
    let digest = putText b version r.Version
    putText b digest r.DigestHex

/// Returns the offset after a canonical reference, or -1.
let private refEnd (b: byte[]) (off: int) : int =
    if off < 0 || off > b.Length - 2 then -1
    else
        let name = off + 2
        let nameLen = int b.[off]
        let versionLen = int b.[off + 1]
        if b.Length - name < nameLen + versionLen + DigestBytes then -1
        else
            let version = name + nameLen
            let digest = version + versionLen
            if validName b name nameLen && validVersion b version versionLen && validDigest b digest then
                digest + DigestBytes
            else -1

/// Only for an offset accepted by refEnd.
let private getRef (b: byte[]) (off: int) : Packages.PackageRef =
    let nameLen = int b.[off]
    let versionLen = int b.[off + 1]
    let version = off + 2 + nameLen
    let digest = version + versionLen
    { Name = getText b (off + 2) nameLen
      Version = getText b version versionLen
      DigestHex = getText b digest DigestBytes }

let private encodeRef (r: Packages.PackageRef) : byte[] =
    let b = Array.zeroCreate<byte> (refSize r)
    putRef b 0 r |> ignore
    b

let private encodeMetadata (m: PackageMetadata) : ReadResult<byte[]> =
    // Callers bound every count and path, so this sum cannot overflow.
    let mutable size = 1 + refSize m.Ref + 6 + 2 * m.Entrypoints.Length
    let mutable i = 0
    while i < m.Assets.Length do
        size <- size + 6 + m.Assets.[i].Path.Length
        i <- i + 1
    i <- 0
    while i < m.Dependencies.Length do
        size <- size + refSize m.Dependencies.[i]
        i <- i + 1
    if size > MaxMetadataBytes then Err Exhausted
    else
        let b = Array.zeroCreate<byte> size
        b.[0] <- byte MetadataFormat
        let mutable pos = putRef b 1 m.Ref
        put16 b pos m.Assets.Length
        pos <- pos + 2
        i <- 0
        while i < m.Assets.Length do
            put32 b pos m.Assets.[i].Size
            put16 b (pos + 4) m.Assets.[i].Path.Length
            pos <- putText b (pos + 6) m.Assets.[i].Path
            i <- i + 1
        put16 b pos m.Entrypoints.Length
        pos <- pos + 2
        i <- 0
        while i < m.Entrypoints.Length do
            let mutable index = 0
            while m.Assets.[index].Path <> m.Entrypoints.[i] do index <- index + 1
            put16 b pos index
            pos <- pos + 2
            i <- i + 1
        put16 b pos m.Dependencies.Length
        pos <- pos + 2
        i <- 0
        while i < m.Dependencies.Length do
            pos <- putRef b pos m.Dependencies.[i]
            i <- i + 1
        Ok b

let private decodeMetadata (b: byte[]) : PackageMetadata option =
    let first = if b.Length < 1 || int b.[0] <> MetadataFormat then -1 else refEnd b 1
    if first < 0 then None
    else
        let mutable ok = true
        let mutable pos = first
        let mutable count = 0
        // Check each count against the bytes left before allocating for it.
        if b.Length - pos < 2 then ok <- false
        else
            count <- get16 b pos
            pos <- pos + 2
            if count > MaxAssets || count > (b.Length - pos) / 7 then ok <- false
        let assets = Array.zeroCreate<Packages.AssetInfo> (if ok then count else 0)
        let mutable i = 0
        while ok && i < assets.Length do
            if b.Length - pos < 6 then ok <- false
            else
                let size = get32 b pos
                let len = get16 b (pos + 4)
                pos <- pos + 6
                if size < 0 || len > b.Length - pos || not (validPath b pos len) then ok <- false
                else
                    assets.[i] <- ({ Path = getText b pos len; Size = size } : Packages.AssetInfo)
                    pos <- pos + len
            i <- i + 1
        count <- 0
        if ok then
            if b.Length - pos < 2 then ok <- false
            else
                count <- get16 b pos
                pos <- pos + 2
                if count > assets.Length || count > (b.Length - pos) / 2 then ok <- false
        let entrypoints = Array.zeroCreate<string> (if ok then count else 0)
        i <- 0
        while ok && i < entrypoints.Length do
            let index = get16 b pos
            if index >= assets.Length then ok <- false
            else entrypoints.[i] <- assets.[index].Path
            pos <- pos + 2
            i <- i + 1
        count <- 0
        if ok then
            if b.Length - pos < 2 then ok <- false
            else
                count <- get16 b pos
                pos <- pos + 2
                if count > MaxPackages || count > (b.Length - pos) / (4 + DigestBytes) then ok <- false
        let dependencies = Array.zeroCreate<Packages.PackageRef> (if ok then count else 0)
        i <- 0
        while ok && i < dependencies.Length do
            let next = refEnd b pos
            if next < 0 then ok <- false
            else
                dependencies.[i] <- getRef b pos
                pos <- next
            i <- i + 1
        if not ok || pos <> b.Length then None
        else
            Some ({ Ref = getRef b 1
                    Assets = assets
                    Entrypoints = entrypoints
                    Dependencies = dependencies } : PackageMetadata)

// ---------------------------------------------------------------------------
// Status words
// ---------------------------------------------------------------------------

let private statusOf (e: ReadError) : int =
    match e with
    | Malformed -> 1
    | Denied -> 2
    | Revoked -> 3
    | OutOfRange -> 4
    | Exhausted -> 5
    | Unavailable | Disconnected | BadReply -> 6

let private errorOf (status: int) : ReadError =
    match status with
    | 1 -> Malformed
    | 2 -> Denied
    | 3 -> Revoked
    | 4 -> OutOfRange
    | 5 -> Exhausted
    | 6 -> Unavailable
    | _ -> BadReply

let private storeError (e: Packages.PackageError) : ReadError =
    match e with
    | Packages.Revoked -> Revoked
    | Packages.QuotaExceeded -> Exhausted
    | Packages.Denied | Packages.NotFound | Packages.InvalidName
    | Packages.InvalidAsset | Packages.UntrustedForNative -> Denied
    | _ -> Unavailable

/// Check the claimed length before asking the connection to copy anything.
let private readExact (buffers: Buffers) (buffer: Wire.SharedBuffer) (length: int) (limit: int) : byte[] option =
    if length < 1 || length > limit then None
    else
        match buffers.Read buffer length with
        | Some bytes when bytes.Length = length -> Some bytes
        | _ -> None

// ---------------------------------------------------------------------------
// Server
// ---------------------------------------------------------------------------

type private Entry = {
    Ref: Packages.PackageRef
    RefBytes: byte[]
    Assets: Packages.AssetInfo[]
    Metadata: byte[]
}

type Server = private {
    Grant: Packages.ClosureGrant
    Entries: Entry[]
    Buffers: Buffers
    mutable Closed: bool
    // At most one whole asset, never handed out. -1 means empty.
    mutable CachedEntry: int
    mutable CachedAsset: int
    mutable CachedBytes: byte[]
}

let private dropCache (server: Server) : unit =
    server.CachedEntry <- -1
    server.CachedAsset <- -1
    server.CachedBytes <- [||]

let private hasRef (scopes: PackageScope[]) (r: Packages.PackageRef) : bool =
    let mutable found = false
    let mutable i = 0
    while not found && i < scopes.Length do
        if sameRef scopes.[i].Package r then found <- true
        i <- i + 1
    found

/// Mark the requested paths among the package's verified assets.
let private selectAssets (paths: string[]) (assets: Packages.AssetInfo[]) (maxAssetBytes: int) : ReadResult<Packages.AssetInfo[]> =
    let chosen = Array.zeroCreate<bool> assets.Length
    let mutable error : ReadError option = None
    let mutable count = 0
    let mutable i = 0
    while error.IsNone && i < paths.Length do
        let path = paths.[i]
        if isNull path || path.Length > MaxPathBytes then error <- Some Malformed
        else
            let mutable found = -1
            let mutable j = 0
            while found < 0 && j < assets.Length do
                if assets.[j].Path = path then found <- j
                j <- j + 1
            if found < 0 then error <- Some Denied
            elif chosen.[found] then error <- Some Malformed
            elif assets.[found].Size > maxAssetBytes then error <- Some Exhausted
            else
                chosen.[found] <- true
                count <- count + 1
        i <- i + 1
    match error with
    | Some e -> Err e
    | None ->
        let out = Array.zeroCreate<Packages.AssetInfo> count
        let mutable next = 0
        i <- 0
        while i < assets.Length do
            if chosen.[i] then
                out.[next] <- assets.[i]
                next <- next + 1
            i <- i + 1
        Ok out

let private hasPath (assets: Packages.AssetInfo[]) (path: string) : bool =
    let mutable found = false
    let mutable i = 0
    while not found && i < assets.Length do
        if assets.[i].Path = path then found <- true
        i <- i + 1
    found

let private filterEntrypoints (assets: Packages.AssetInfo[]) (all: string[]) : string[] =
    let keep = Array.zeroCreate<string> all.Length
    let mutable count = 0
    let mutable i = 0
    while i < all.Length do
        if hasPath assets all.[i] then
            keep.[count] <- all.[i]
            count <- count + 1
        i <- i + 1
    Array.sub keep 0 count

let private filterDependencies (scopes: PackageScope[]) (all: Packages.PackageRef[]) : Packages.PackageRef[] =
    let keep = Array.zeroCreate<Packages.PackageRef> all.Length
    let mutable count = 0
    let mutable i = 0
    while i < all.Length do
        if hasRef scopes all.[i] then
            keep.[count] <- all.[i]
            count <- count + 1
        i <- i + 1
    Array.sub keep 0 count

let private createEntry (grant: Packages.ClosureGrant) (scopes: PackageScope[]) (scope: PackageScope) (maxAssetBytes: int) : ReadResult<Entry> =
    match Packages.resolveRef grant scope.Package with
    | Packages.Err e -> Err (storeError e)
    | Packages.Ok view ->
        match Packages.manifest view with
        | Packages.Err e -> Err (storeError e)
        | Packages.Ok full ->
            match selectAssets scope.Paths full.Assets maxAssetBytes with
            | Err e -> Err e
            | Ok assets ->
                let dependencies = filterDependencies scopes full.Dependencies
                if dependencies.Length > MaxPackages then Err Exhausted
                else
                    let visible : PackageMetadata =
                        { Ref = full.Ref
                          Assets = assets
                          Entrypoints = filterEntrypoints assets full.Entrypoints
                          Dependencies = dependencies }
                    match encodeMetadata visible with
                    | Err e -> Err e
                    | Ok metadata ->
                        Ok { Ref = full.Ref
                             RefBytes = encodeRef full.Ref
                             Assets = assets
                             Metadata = metadata }

/// Attenuate a closure grant for one connection. Every ref must match the
/// closure exactly and every path must exist, else nothing is created.
/// maxAssetBytes bounds each lent asset and therefore the server's cache.
let createServer (grant: Packages.ClosureGrant) (scopes: PackageScope[]) (maxAssetBytes: int) (buffers: Buffers) : ReadResult<Server> =
    if isNull scopes || scopes.Length < 1 || scopes.Length > MaxPackages || maxAssetBytes < 0 then Err Malformed
    else
        // Work from a private copy; later changes by the caller have no effect.
        let own = Array.sub scopes 0 scopes.Length
        let mutable error : ReadError option = None
        let mutable i = 0
        while error.IsNone && i < own.Length do
            let scope = own.[i]
            if not (Packages.isValidRef scope.Package) || isNull scope.Paths || scope.Paths.Length > MaxAssets then
                error <- Some Malformed
            else
                let mutable j = 0
                while j < i do
                    if own.[j].Package.Name = scope.Package.Name then error <- Some Malformed
                    j <- j + 1
            i <- i + 1
        let entries = Array.zeroCreate<Entry> own.Length
        i <- 0
        while error.IsNone && i < own.Length do
            match createEntry grant own own.[i] maxAssetBytes with
            | Ok entry -> entries.[i] <- entry
            | Err e -> error <- Some e
            i <- i + 1
        match error with
        | Some e -> Err e
        | None ->
            Ok { Grant = grant
                 Entries = entries
                 Buffers = buffers
                 Closed = false
                 CachedEntry = -1
                 CachedAsset = -1
                 CachedBytes = [||] }

/// Refuse all later requests and free the cached asset.
let closeServer (server: Server) : unit =
    server.Closed <- true
    dropCache server

/// Fails once the grant is revoked or the package is uninstalled.
let private liveView (server: Server) (index: int) : ReadResult<Packages.PackageView> =
    match Packages.resolveRef server.Grant server.Entries.[index].Ref with
    | Packages.Ok view -> Ok view
    | Packages.Err e ->
        dropCache server
        Err (storeError e)

let private findRef (server: Server) (b: byte[]) (len: int) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < server.Entries.Length do
        if sameBytes b 0 len server.Entries.[i].RefBytes then found <- i
        i <- i + 1
    found

let private findName (server: Server) (b: byte[]) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < server.Entries.Length do
        if sameText b 0 b.Length server.Entries.[i].Ref.Name then found <- i
        i <- i + 1
    found

let private findPath (entry: Entry) (b: byte[]) (off: int) (len: int) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < entry.Assets.Length do
        if sameText b off len entry.Assets.[i].Path then found <- i
        i <- i + 1
    found

let private fail (e: ReadError) : PackageRead.Response = PackageRead.Failed (statusOf e)

let private serveResolve (server: Server) (b: byte[]) : PackageRead.Response =
    if not (validName b 0 b.Length) then fail Malformed
    else
        let index = findName server b
        if index < 0 then fail Denied
        else
            match liveView server index with
            | Err e -> fail e
            | Ok _ ->
                let bytes = server.Entries.[index].RefBytes
                match server.Buffers.Create (Array.sub bytes 0 bytes.Length) with
                | Some buffer -> PackageRead.Resolved (bytes.Length, buffer)
                | None -> fail Exhausted

let private serveManifest (server: Server) (b: byte[]) : PackageRead.Response =
    if refEnd b 0 <> b.Length then fail Malformed
    else
        let index = findRef server b b.Length
        if index < 0 then fail Denied
        else
            match liveView server index with
            | Err e -> fail e
            | Ok _ ->
                let bytes = server.Entries.[index].Metadata
                match server.Buffers.Create (Array.sub bytes 0 bytes.Length) with
                | Some buffer -> PackageRead.Described (bytes.Length, buffer)
                | None -> fail Exhausted

/// Ensure the cache holds this asset. The caller has just checked the view.
let private loadAsset (server: Server) (view: Packages.PackageView) (index: int) (asset: int) : ReadError option =
    if server.CachedEntry = index && server.CachedAsset = asset then None
    else
        // Free the old asset first so that two are never retained together.
        dropCache server
        let info = server.Entries.[index].Assets.[asset]
        match Packages.openAsset view info.Path with
        | Packages.Err e -> Some (storeError e)
        | Packages.Ok bytes ->
            if bytes.Length <> info.Size then Some Unavailable
            else
                server.CachedBytes <- bytes
                server.CachedEntry <- index
                server.CachedAsset <- asset
                None

let private serveRead (server: Server) (b: byte[]) (offset: int64) (count: int) : PackageRead.Response =
    let refLen = refEnd b 0
    if refLen < 0 || b.Length - refLen < 2 then fail Malformed
    else
        let path = refLen + 2
        let pathLen = get16 b refLen
        if pathLen <> b.Length - path || not (validPath b path pathLen)
           || offset < 0L || count < 1 || count > MaxReadBytes then
            fail Malformed
        else
            let index = findRef server b refLen
            let asset = if index < 0 then -1 else findPath server.Entries.[index] b path pathLen
            if asset < 0 then fail Denied
            else
                match liveView server index with
                | Err e -> fail e
                | Ok view ->
                    let size = int64 server.Entries.[index].Assets.[asset].Size
                    if offset > size then fail OutOfRange
                    elif offset = size then PackageRead.EndOfAsset
                    else
                        match loadAsset server view index asset with
                        | Some e -> fail e
                        | None ->
                            // Subtract rather than add: offset is at most size here.
                            let left = size - offset
                            let take = if int64 count < left then count else int left
                            match server.Buffers.Create (Array.sub server.CachedBytes (int offset) take) with
                            | Some buffer -> PackageRead.Contents (take, buffer)
                            | None -> fail Exhausted

/// Answer one request. The request buffer is borrowed; the caller owns the
/// reference in the response. This is also the exchange for a local client.
let handle (server: Server) (request: PackageRead.Request) : PackageRead.Response =
    if server.Closed then fail Revoked
    else
        match request with
        | PackageRead.Resolve (length, buffer) ->
            match readExact server.Buffers buffer length MaxNameBytes with
            | Some bytes -> serveResolve server bytes
            | None -> fail Malformed
        | PackageRead.Manifest (length, buffer) ->
            match readExact server.Buffers buffer length MaxRefBytes with
            | Some bytes -> serveManifest server bytes
            | None -> fail Malformed
        | PackageRead.Read (length, offset, count, buffer) ->
            match readExact server.Buffers buffer length MaxTargetBytes with
            | Some bytes -> serveRead server bytes offset count
            | None -> fail Malformed

// ---------------------------------------------------------------------------
// Client
// ---------------------------------------------------------------------------

/// Borrows the request buffer. The caller owns the reference in the response.
/// None means that the connection cannot be used again.
type Exchange = PackageRead.Request -> PackageRead.Response option

type Client = private {
    Pool: Buffers
    Exchange: Exchange
}

let createClient (buffers: Buffers) (exchange: Exchange) : Client =
    { Pool = buffers; Exchange = exchange }

/// Connect a client in the same heap, with the same payloads as any transport.
/// The client's buffers must be able to read those of the server.
let localExchange (server: Server) : Exchange =
    fun request -> Some (handle server request)

let private call (client: Client) (payload: byte[]) (request: Wire.SharedBuffer -> PackageRead.Request) : ReadResult<PackageRead.Response> =
    match client.Pool.Create payload with
    | None -> Err Exhausted
    | Some buffer ->
        let response = client.Exchange (request buffer)
        client.Pool.Release buffer
        match response with
        | Some r -> Ok r
        | None -> Err Disconnected

let private takeReply (client: Client) (buffer: Wire.SharedBuffer) (length: int) (limit: int) : byte[] option =
    let bytes = readExact client.Pool buffer length limit
    client.Pool.Release buffer
    bytes

/// Any response other than the expected one.
let private refused (client: Client) (response: PackageRead.Response) : ReadError =
    match response with
    | PackageRead.Failed status -> errorOf status
    | PackageRead.EndOfAsset -> BadReply
    | PackageRead.Resolved (_, buffer) ->
        client.Pool.Release buffer
        BadReply
    | PackageRead.Described (_, buffer) ->
        client.Pool.Release buffer
        BadReply
    | PackageRead.Contents (_, buffer) ->
        client.Pool.Release buffer
        BadReply

/// Find the exact reference lent under this name.
let resolve (client: Client) (name: string) : ReadResult<Packages.PackageRef> =
    if isNull name || name.Length < 1 || name.Length > MaxNameBytes || not (isAscii name) then Err Malformed
    else
        let payload = Array.zeroCreate<byte> name.Length
        putText payload 0 name |> ignore
        if not (validName payload 0 payload.Length) then Err Malformed
        else
            match call client payload (fun buffer -> PackageRead.Resolve (payload.Length, buffer)) with
            | Err e -> Err e
            | Ok (PackageRead.Resolved (length, buffer)) ->
                match takeReply client buffer length MaxRefBytes with
                | Some bytes when refEnd bytes 0 = bytes.Length ->
                    let found = getRef bytes 0
                    if found.Name = name then Ok found else Err BadReply
                | _ -> Err BadReply
            | Ok other -> Err (refused client other)

/// Describe the visible part of a package. Filtered items are not reported.
let manifest (client: Client) (package: Packages.PackageRef) : ReadResult<PackageMetadata> =
    if not (Packages.isValidRef package) then Err Malformed
    else
        let payload = encodeRef package
        match call client payload (fun buffer -> PackageRead.Manifest (payload.Length, buffer)) with
        | Err e -> Err e
        | Ok (PackageRead.Described (length, buffer)) ->
            match takeReply client buffer length MaxMetadataBytes with
            | None -> Err BadReply
            | Some bytes ->
                match decodeMetadata bytes with
                | Some metadata when sameRef metadata.Ref package -> Ok metadata
                | _ -> Err BadReply
        | Ok other -> Err (refused client other)

/// Read 1..MaxReadBytes bytes. The result is shorter than count only at the
/// end of the asset, and empty exactly when offset is its size.
let read (client: Client) (package: Packages.PackageRef) (path: string) (offset: int64) (count: int) : ReadResult<byte[]> =
    if not (Packages.isValidRef package) || isNull path || path.Length < 1 || path.Length > MaxPathBytes
       || not (isAscii path) || offset < 0L || count < 1 || count > MaxReadBytes then
        Err Malformed
    else
        let refLen = refSize package
        let payload = Array.zeroCreate<byte> (refLen + 2 + path.Length)
        putRef payload 0 package |> ignore
        put16 payload refLen path.Length
        putText payload (refLen + 2) path |> ignore
        if not (validPath payload (refLen + 2) path.Length) then Err Malformed
        else
            match call client payload (fun buffer -> PackageRead.Read (payload.Length, offset, count, buffer)) with
            | Err e -> Err e
            | Ok PackageRead.EndOfAsset -> Ok [||]
            | Ok (PackageRead.Contents (length, buffer)) ->
                match takeReply client buffer length count with
                | Some bytes -> Ok bytes
                | None -> Err BadReply
            | Ok other -> Err (refused client other)

// ---------------------------------------------------------------------------
// Frames. These need the bindings that protocolgen adds to PackageRead.
// ---------------------------------------------------------------------------

#if RBT || PACKAGE_READ_CODECS
/// Answer one received frame, consuming its attachment through discard. Send
/// the reply, then discard it to release the server's own reference. None is
/// a protocol violation: close the connection.
let serveFrame (server: Server) (discard: Wire.Frame -> unit) (frame: Wire.Frame) : Wire.Frame option =
    let reply =
        match PackageRead.RequestCodec.tryDecode frame with
        | Some request -> Some (PackageRead.ResponseCodec.encode (handle server request))
        | None -> None
    discard frame
    reply

/// Use a process or VM transport, such as WireIpc.transport, for a client.
let frameExchange (transport: Wire.Transport) : Exchange =
    fun request ->
        match transport.Request (PackageRead.RequestCodec.encode request) with
        | None -> None
        | Some frame ->
            match PackageRead.ResponseCodec.tryDecode frame with
            | Some response -> Some response
            | None ->
                transport.Discard frame
                None
#endif
