module GenerationRead

// Lends the userspace image of an open OS generation, and its Notes and
// compositor bundles and desktop paintings if there are any, over one Wire
// connection.
//
// A Server belongs to the proc that opened it and never leaves its heap. The
// launcher in that same proc bridges the port into a process or VM. Whoever owns
// the generation keeps it open until the server is closed.
//
// Each request and reply carries at most one buffer of at most
// GenerationPackages.MaxReadBytes. One request may be outstanding; anything
// malformed, out of turn or from another peer closes the connection. What a
// client receives is data: nothing here seals or mints code.

// Userspace and Notes. The compositor may be up to CompositImage.maxBytes.
[<Literal>]
let private MaxAssetBytes = 2097152

// Each lane holds one record of at most 16 words after its length.
[<Literal>]
let private LaneWords = 32

// The package and asset names are those of GenerationLoader.
[<Literal>]
let private UserspacePackage = "rbt-init"
[<Literal>]
let private UserspaceAsset = "init.rbu"
[<Literal>]
let private NotesPackage = "pkg-notes"
[<Literal>]
let private NotesAsset = "app.rbo"
[<Literal>]
let private CompositorPackage = "rbt-compositor"
[<Literal>]
let private CompositorAsset = "Composit.rbo"

/// The only paintings ever lent: package, then asset, which is also the public
/// name of the painting.
let private paintings : (string * string)[] =
    [| ("rbt-art-prism", "prism.rbta")
       ("rbt-art-sumi", "sumi.rbta")
       ("rbt-art-solstice", "solstice.rbta") |]

/// 1280x800 BGRA pixels, without a header or row padding.
[<Literal>]
let private PaintingBytes = 4096000

/// Every envelope starts with four little-endian int32 words.
[<Literal>]
let private HeaderBytes = 16
[<Literal>]
let private UserspaceMagic = 0x31554252 // "RBU1"
[<Literal>]
let private UserspaceVersion = 1
[<Literal>]
let private NotesMagic = 0x31504252 // "RBP1"
[<Literal>]
let private CompositorMagic = 0x31434D52 // "RMC1"

// PackageRead.Failed status words, as in GenerationPackages.
[<Literal>]
let private StatusMalformed = 1
[<Literal>]
let private StatusExhausted = 5
[<Literal>]
let private StatusLast = 6

let private role : Environment.Role = { Id = 16; Version = 1; Rights = 1 }

type Server = private {
    RequestCtl: EndpointCtl
    ReplyCtl: EndpointCtl
    ClientSend: SendEndpoint
    ClientRecv: RecvEndpoint
    Requests: RecvEndpoint
    Replies: SendEndpoint
    /// Answer a borrowed frame. None is a protocol violation.
    Answer: Wire.Frame -> Wire.Frame option
    Stop: unit -> unit
    /// Serial of the client, fixed by its first request; 0 before that.
    mutable Peer: int
    mutable Open: bool
}

// ---- buffers ----------------------------------------------------------------

let private releaseBuffer (buffer: Wire.SharedBuffer) : unit = bufRelease (WireIpc.handle buffer)

/// Copy a held buffer of exactly `length` bytes. The peer may still write to it,
/// so callers check only the copy.
let private readBuffer (buffer: Wire.SharedBuffer) (length: int) : byte[] option =
    let h = WireIpc.handle buffer
    if length < 1 || length > GenerationPackages.MaxReadBytes || bufValid h = 0 || bufLen h <> length || bufIsContig h <> 1 then None
    else
        let source = bufAtPtr h 0 length
        if kIsNull source then None else Some (Rt.bytesCopyOut source (length * 1<bytes>))

/// The caller owns the returned reference.
let private createBuffer (bytes: byte[]) : Wire.SharedBuffer option =
    if bytes.Length < 1 || bytes.Length > GenerationPackages.MaxReadBytes then None
    else
        let h = bufAlloc bytes.Length
        if h = 0 then None
        else
            let capacity = bufCap h
            let target =
                if bufIsContig h <> 1 || capacity < bytes.Length then kptrNull else bufAtPtr h 0 capacity
            if kIsNull target then
                bufRelease h
                None
            else
                // Pages are recycled, and the receiver can reach the padding.
                kZero target (capacity * 1<bytes>)
                Rt.bytesCopyIn bytes target
                Some (WireIpc.share h)

let private buffers : GenerationPackages.Buffers =
    { Read = readBuffer; Create = createBuffer; Release = releaseBuffer }

// ---- server -----------------------------------------------------------------

/// Revoke both lanes, including a client half that was never sent, and drop
/// whatever is queued. Idempotent.
let close (server: Server) : unit =
    if server.Open then
        server.Open <- false
        // If a lane can no longer be revoked, at least this side is closed.
        if not (endpointRevoke server.RequestCtl) then endpointCloseRecv server.Requests |> ignore
        if not (endpointRevoke server.ReplyCtl) then endpointCloseSend server.Replies |> ignore
        server.Stop ()

let private openServer (answer: Wire.Frame -> Wire.Frame option) (stop: unit -> unit) : Server option =
    let struct (requestCtl, requestSend, requestRecv) = endpointCreate LaneWords
    let struct (replyCtl, replySend, replyRecv) = endpointCreate LaneWords
    let created = requestCtl <> 0L<endpointctl> && replyCtl <> 0L<endpointctl>
    // Zero for pid 0, which has no serial to check a client against.
    let self = if created then endpointSenderForRecv requestRecv else 0
    if self <= 0 || endpointReceiverForSend replySend <> self then
        if requestCtl <> 0L<endpointctl> then endpointRevoke requestCtl |> ignore
        if replyCtl <> 0L<endpointctl> then endpointRevoke replyCtl |> ignore
        stop ()
        None
    else
        let server : Server =
            { RequestCtl = requestCtl; ReplyCtl = replyCtl
              ClientSend = requestSend; ClientRecv = replyRecv
              Requests = requestRecv; Replies = replySend
              Answer = answer; Stop = stop
              Peer = 0; Open = true }
        Some server

/// The peer of both lanes, or 0 if they differ, are gone or changed hands.
let private clientOf (server: Server) : int =
    let sender = endpointSenderForRecv server.Requests
    if sender <= 0 || endpointReceiverForSend server.Replies <> sender then 0
    elif server.Peer <> 0 && server.Peer <> sender then 0
    else sender

let private respond (server: Server) (client: int) (frame: Wire.Frame) : bool =
    // Storage and hashing can raise; that ends the connection like any failure.
    let reply = try server.Answer frame with ex -> None
    // Does nothing if the answer has already released the attachment.
    WireIpc.discard frame
    match reply with
    | None -> false
    | Some response ->
        let sent = WireIpc.trySend server.Replies client response
        // Sending adds a reference for the client; this drops our own.
        WireIpc.discard response
        sent

/// Serve the request whose length was just received.
let private serve (server: Server) (length: int) : unit =
    if server.Open && length <> NOT_READY then
        let client = if length < 0 then 0 else clientOf server
        let served =
            if client = 0 then false
            else
                server.Peer <- client
                match WireIpc.receive server.Requests length with
                | None -> false
                | Some frame -> respond server client frame
        if not served then close server

/// Keep only the ref of a validated package, so its bytes can be collected.
let private refOf (found: (Packages.PackageRef * byte[]) option) : Packages.PackageRef option =
    match found with
    | None -> None
    | Some (package, _) -> Some package

/// At most one scope: empty if the generation has no such valid package.
let private optionalScope (found: Packages.PackageRef option) (path: string) : GenerationPackages.PackageScope[] =
    match found with
    | None -> [||]
    | Some package ->
        let scope : GenerationPackages.PackageScope = { Package = package; Paths = [| path |] }
        [| scope |]

/// One scope per painting that the generation has. A missing or bad painting is
/// left out and never keeps the rest of the generation from being served.
let private paintingScopes (os: InstalledDeployment.OsGeneration) : GenerationPackages.PackageScope[] =
    let mutable scopes : GenerationPackages.PackageScope[] = [||]
    for i = 0 to paintings.Length - 1 do
        let (name, path) = paintings.[i]
        let found = try GenerationLoader.paintingRef os path with ex -> None
        match found with
        | Some package when package.Name = name -> scopes <- Array.append scopes (optionalScope found path)
        | _ -> ()
    scopes

/// Serve a generation's authenticated packages to one client, and return what
/// admitted them: the RBU1 image, and the refs of the Notes and compositor
/// bundles, None where absent or invalid. Paintings are lent as plain data and
/// are not reported here. GenerationLoader runs once per package,
/// and the server's scopes are exactly the packages it admitted. The server does
/// not hold the image. The generation is borrowed. None, with nothing left
/// allocated, if it is closed, its userspace image is not valid, or endpoints are
/// unavailable.
let openWithImages
    (os: InstalledDeployment.OsGeneration)
    : (Server * byte[] * Packages.PackageRef option * Packages.PackageRef option) option =
    let admitted =
        try
            match InstalledDeployment.closure os with
            | None -> None
            | Some grant ->
                match GenerationLoader.userspace os with
                | None -> None
                | Some (init, image) ->
                    let notes = refOf (GenerationLoader.notes os)
                    let compositor = refOf (GenerationLoader.compositor os)
                    let userspace : GenerationPackages.PackageScope = { Package = init; Paths = [| UserspaceAsset |] }
                    let optional = Array.append (optionalScope notes NotesAsset) (optionalScope compositor CompositorAsset)
                    let scopes = Array.append (Array.append [| userspace |] optional) (paintingScopes os)
                    // One limit covers every scope, so it is the compositor's;
                    // GenerationLoader has already held the others to smaller sizes.
                    match GenerationPackages.createServer grant scopes CompositImage.maxBytes buffers with
                    | GenerationPackages.Ok source -> Some (source, image, notes, compositor)
                    | GenerationPackages.Err _ -> None
        with ex -> None
    match admitted with
    | None -> None
    | Some (source, image, notes, compositor) ->
        let opened =
            openServer
                (fun frame -> GenerationPackages.serveFrame source WireIpc.discard frame)
                (fun () -> GenerationPackages.closeServer source)
        match opened with
        | None -> None
        | Some server -> Some (server, image, notes, compositor)

/// openWithImages for callers that need only the server.
let openPort (os: InstalledDeployment.OsGeneration) : Server option =
    match openWithImages os with
    | None -> None
    | Some (server, _, _, _) -> Some server

/// The client's end, for one Launch root. Withdrawing it closes the server.
let port (server: Server) : Launch.Port =
    { Role = role
      Channel = WireIpc.pair<unit> server.ClientSend server.ClientRecv
      Withdraw = fun () -> close server }

/// The event of the next request, and the handler for its result. Ask again after
/// every wake: a closed server has no event.
let wake (server: Server) : Event * (int -> unit) =
    let event = if server.Open then endpointRecvEvent server.Requests else Never
    (event, fun length -> serve server length)

/// Add the server to an event loop. The event yields 1 once the server is closed
/// and its source must be dropped, else 0.
let addRequests (server: Server) (events: ResizeArray<Event>) : unit =
    if server.Open then
        events.Add(Wrap(endpointRecvEvent server.Requests, fun length ->
            serve server length
            if server.Open then 0 else 1))

// ---- relay ------------------------------------------------------------------

/// Check that a reply answers the request, and copy its buffer into one of ours.
/// None if the upstream connection cannot be trusted any further.
let private relayReply (request: PackageRead.Request) (response: PackageRead.Response) : PackageRead.Response option =
    let copy (length: int) (buffer: Wire.SharedBuffer) (make: Wire.SharedBuffer -> PackageRead.Response) =
        match readBuffer buffer length with
        | None -> None
        | Some bytes ->
            match createBuffer bytes with
            | Some own -> Some (make own)
            | None -> Some (PackageRead.Failed StatusExhausted)
    match response with
    | PackageRead.Failed status ->
        if status >= StatusMalformed && status <= StatusLast then Some (PackageRead.Failed status) else None
    | PackageRead.EndOfAsset ->
        match request with
        | PackageRead.Read _ -> Some PackageRead.EndOfAsset
        | _ -> None
    | PackageRead.Resolved (length, buffer) ->
        match request with
        | PackageRead.Resolve _ -> copy length buffer (fun own -> PackageRead.Resolved (length, own))
        | _ -> None
    | PackageRead.Described (length, buffer) ->
        match request with
        | PackageRead.Manifest _ -> copy length buffer (fun own -> PackageRead.Described (length, own))
        | _ -> None
    | PackageRead.Contents (length, buffer) ->
        match request with
        | PackageRead.Read (_, _, count, _) when length <= count ->
            copy length buffer (fun own -> PackageRead.Contents (length, own))
        | _ -> None

let private askUpstream (transport: Wire.Transport) (request: PackageRead.Request) : PackageRead.Response option =
    match transport.Request (PackageRead.RequestCodec.encode request) with
    | None -> None
    | Some reply ->
        try
            match PackageRead.ResponseCodec.tryDecode reply with
            | None -> None
            | Some response -> relayReply request response
        finally
            transport.Discard reply

/// Forward one request with a private copy of its buffer.
let private forward (transport: Wire.Transport) (frame: Wire.Frame) : Wire.Frame option =
    let send (length: int) (buffer: Wire.SharedBuffer) (make: Wire.SharedBuffer -> PackageRead.Request) =
        match readBuffer buffer length with
        | None -> Some (PackageRead.Failed StatusMalformed)
        | Some bytes ->
            match createBuffer bytes with
            | None -> Some (PackageRead.Failed StatusExhausted)
            | Some own ->
                try askUpstream transport (make own)
                finally releaseBuffer own
    let response =
        match PackageRead.RequestCodec.tryDecode frame with
        | None -> None
        | Some (PackageRead.Resolve (length, buffer)) ->
            send length buffer (fun own -> PackageRead.Resolve (length, own))
        | Some (PackageRead.Manifest (length, buffer)) ->
            send length buffer (fun own -> PackageRead.Manifest (length, own))
        | Some (PackageRead.Read (length, offset, count, buffer)) ->
            send length buffer (fun own -> PackageRead.Read (length, offset, count, own))
    match response with
    | None -> None
    | Some answer -> Some (PackageRead.ResponseCodec.encode answer)

/// Lend a received connection on to one more client. The upstream server still
/// decides what is in scope. The transport is borrowed: the caller keeps it open,
/// uses it for nothing else until this server is closed, and then retires it.
/// Serving a request blocks until upstream replies. An upstream failure closes
/// this server.
let relay (transport: Wire.Transport) : Server option =
    openServer (fun frame -> forward transport frame) ignore

// ---- client -----------------------------------------------------------------

let private word (b: byte[]) (index: int) : int =
    let at = 4 * index
    int b.[at] ||| (int b.[at + 1] <<< 8) ||| (int b.[at + 2] <<< 16) ||| (int b.[at + 3] <<< 24)

/// The RBU1 check of GenerationLoader, which keeps its own private.
let private validUserspace (bytes: byte[]) : bool =
    if bytes.Length <= HeaderBytes || word bytes 0 <> UserspaceMagic || word bytes 1 <> UserspaceVersion then false
    else
        let codeLength = word bytes 2
        let entryOffset = word bytes 3
        codeLength = bytes.Length - HeaderBytes && entryOffset >= 0 && entryOffset < codeLength

/// RBP1 and RMC1: magic, then three positive lengths that fill the file exactly.
let private validBundle (magic: int) (bytes: byte[]) : bool =
    if bytes.Length <= HeaderBytes || word bytes 0 <> magic then false
    else
        let guest = word bytes 1
        let stubs = word bytes 2
        let runtime = word bytes 3
        guest > 0 && stubs > 0 && runtime > 0
        && int64 guest + int64 stubs + int64 runtime = int64 (bytes.Length - HeaderBytes)

/// A generation number: a positive int64 in canonical decimal.
let private validVersion (version: string) : bool =
    let mutable ok = version.Length >= 1 && version.Length <= 19 && version.[0] <> '0'
    let mutable i = 0
    while ok && i < version.Length do
        let c = int version.[i]
        if c < 48 || c > 57 then ok <- false
        i <- i + 1
    ok

/// The manifest check of GenerationLoader, as far as a client can see it.
/// Provenance and filtered dependencies are not reported; the digest covers the
/// latter.
let private validManifest (name: string) (path: string) (maxBytes: int) (m: GenerationPackages.PackageMetadata) : bool =
    m.Ref.Name = name
    && validVersion m.Ref.Version
    && m.Dependencies.Length = 0
    && m.Entrypoints.Length = 1
    && m.Entrypoints.[0] = path
    && m.Assets.Length = 1
    && m.Assets.[0].Path = path
    && m.Assets.[0].Size > HeaderBytes
    && m.Assets.[0].Size <= maxBytes

/// Read exactly `size` bytes; the caller has bounded it.
let private readImage
    (client: GenerationPackages.Client)
    (package: Packages.PackageRef)
    (path: string)
    (size: int)
    : byte[] option =
    let image = Array.zeroCreate<byte> size
    let mutable ok = true
    let mutable at = 0
    while ok && at < size do
        let count = min GenerationPackages.MaxReadBytes (size - at)
        match GenerationPackages.read client package path (int64 at) count with
        | GenerationPackages.Ok bytes when bytes.Length = count ->
            for i = 0 to count - 1 do
                image.[at + i] <- bytes.[i]
            at <- at + count
        | _ -> ok <- false
    if ok then Some image else None

/// Fetch the single asset `path` of package `name`, blocking on the transport.
/// The result matches the digest of the returned ref, but that ref comes from the
/// peer too: it is only as trustworthy as the connection, and gives no authority
/// to mint code. The guest must authenticate it separately.
let private receiveAsset
    (name: string)
    (path: string)
    (maxBytes: int)
    (valid: byte[] -> bool)
    (transport: Wire.Transport)
    : (Packages.PackageRef * byte[]) option =
    // Transport and hashing can raise; that is a failure like any other.
    try
        let client = GenerationPackages.createClient buffers (GenerationPackages.frameExchange transport)
        match GenerationPackages.resolve client name with
        | GenerationPackages.Err _ -> None
        | GenerationPackages.Ok package ->
            match GenerationPackages.manifest client package with
            | GenerationPackages.Err _ -> None
            | GenerationPackages.Ok metadata ->
                if not (validManifest name path maxBytes metadata) then None
                else
                    match readImage client package path metadata.Assets.[0].Size with
                    | None -> None
                    | Some image ->
                        if not (valid image) then None
                        elif Packages.singleEntrypointDigest name package.Version path image <> package.DigestHex then None
                        else Some (package, image)
    with ex -> None

// The transport is borrowed. Calls on one transport may follow each other but
// must not overlap.

/// Fetch the rbt-init RBU1 image. After None the caller should retire the transport.
let receive (transport: Wire.Transport) : (Packages.PackageRef * byte[]) option =
    receiveAsset UserspacePackage UserspaceAsset MaxAssetBytes validUserspace transport

/// Fetch the pkg-notes RBP1 bundle. None if it is absent or invalid.
let receiveNotes (transport: Wire.Transport) : (Packages.PackageRef * byte[]) option =
    receiveAsset NotesPackage NotesAsset MaxAssetBytes (validBundle NotesMagic) transport

/// Fetch the rbt-compositor RMC1 bundle. None if it is absent or invalid.
let receiveCompositor (transport: Wire.Transport) : (Packages.PackageRef * byte[]) option =
    receiveAsset CompositorPackage CompositorAsset CompositImage.maxBytes (validBundle CompositorMagic) transport

/// The manifest of a painting: one plain asset of the exact size, and nothing
/// that could be run.
let private validPainting (name: string) (path: string) (m: GenerationPackages.PackageMetadata) : bool =
    m.Ref.Name = name
    && validVersion m.Ref.Version
    && m.Dependencies.Length = 0
    && m.Entrypoints.Length = 0
    && m.Assets.Length = 1
    && m.Assets.[0].Path = path
    && m.Assets.[0].Size = PaintingBytes

/// Copy all of `bytes` to `offset` of a held buffer, which may be scattered.
let private copyToBuffer (h: int) (offset: int) (bytes: byte[]) : bool =
    let mutable ok = true
    let mutable at = 0
    while ok && at < bytes.Length do
        let count = min (bufSpan h (offset + at)) (bytes.Length - at)
        let target = if count < 1 then kptrNull else bufAtPtr h (offset + at) count
        if kIsNull target then ok <- false
        else
            for i = 0 to count - 1 do
                kWr8 target (i * 1<bytes>) (int bytes.[at + i])
            at <- at + count
    ok

/// Read a painting straight into a private buffer, one chunk at a time.
let private readPainting
    (client: GenerationPackages.Client)
    (package: Packages.PackageRef)
    (path: string)
    : FrozenBuf =
    let h = bufAllocPrivate (PaintingBytes * 1<bytes>)
    if h = 0 then noFrozenBuf
    else
        let mutable frozen = noFrozenBuf
        try
            let mutable ok = true
            let mutable at = 0
            while ok && at < PaintingBytes do
                let count = min GenerationPackages.MaxReadBytes (PaintingBytes - at)
                match GenerationPackages.read client package path (int64 at) count with
                | GenerationPackages.Ok bytes when bytes.Length = count ->
                    if copyToBuffer h at bytes then at <- at + count else ok <- false
                | _ -> ok <- false
            if ok then frozen <- bufFreeze h
        finally
            // Until it is frozen, the buffer is still ours to release.
            if frozen = noFrozenBuf then bufRelease h
        frozen

/// Fetch the painting `name`: "prism.rbta", "sumi.rbta" or "solstice.rbta". The
/// caller releases the buffer. noFrozenBuf if the name is not one of these, or the
/// painting is absent or invalid. The serving side checks the package digest; it
/// is not checked again here, so the pixels are only as trustworthy as the
/// connection.
let painting (transport: Wire.Transport) (name: string) : FrozenBuf =
    let mutable package = ""
    for i = 0 to paintings.Length - 1 do
        let (candidate, path) = paintings.[i]
        if path = name then package <- candidate
    if package = "" then noFrozenBuf
    else
        // Transport can raise; that is a failure like any other.
        try
            let client = GenerationPackages.createClient buffers (GenerationPackages.frameExchange transport)
            match GenerationPackages.resolve client package with
            | GenerationPackages.Err _ -> noFrozenBuf
            | GenerationPackages.Ok found ->
                match GenerationPackages.manifest client found with
                | GenerationPackages.Ok metadata when validPainting package name metadata ->
                    readPainting client found name
                | _ -> noFrozenBuf
        with ex -> noFrozenBuf
