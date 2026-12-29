/// The powerbox over CapRpc. Apps get "Powerbox/1"; only the trusted desktop host
/// gets "PowerboxHost/1". Both ends use the portable types of Powerbox,
/// PowerboxService and VfsScope.
///
///   Powerbox/1      holder, request(kind) -> Ticket/1
///   Ticket/1        poll -> OpenFile/1 | FixedBlob/1 | Document/1 | SaveTarget/1 | Folder/1
///   Document/1      holder, size, read, rights, edit -> Draft/1, delegate -> Document/1
///   SaveTarget/1    holder, begin -> Draft/1
///   PowerboxHost/1  client -> Powerbox/1 (once), next -> Prompt/1
///
/// Every object is its own capability: no call names a provider, ticket or prompt.
/// Dropping one closes it, and dropping the root closes the connection. Arguments
/// and replies are Empty, Word, Text, Bytes or one object, so the same services work
/// over primitive endpoints and serveChan. Structured data is RVal1 inside Bytes.
///
/// Buffers: a service only borrows its argument and gives its reply away. A client
/// releases its own argument after the call, and the reply once copied.
module PowerboxRpc

open CapRpc
open VfsScope

// ---------------------------------------------------------------- wire codes
// Apart from CapRpc's own codes (1 to 5), which report a failure of the call itself.
let private pendingCode = 100
let private cancelledCode = 101
let private unchangedCode = 102

let private errorCode (error: ScopeError) : int =
    match error with
    | Revoked -> 110
    | InvalidPath -> 111
    | Denied -> 112
    | QuotaExceeded -> 113
    | EntryLimitExceeded -> 114
    | NotFound -> 115
    | AlreadyExists -> 116
    | IsDirectory -> 117
    | NotDirectory -> 118
    | NotEmpty -> 119
    | BackendError -> 120
    | Unsupported -> 121
    | Changed -> 122
    | Conflict -> 123
    | Uncertain -> 124
    | Closed -> 125
    | InvalidRange -> 126

let private errorOf (code: int) : ScopeError option =
    if code = 110 then Some Revoked
    elif code = 111 then Some InvalidPath
    elif code = 112 then Some Denied
    elif code = 113 then Some QuotaExceeded
    elif code = 114 then Some EntryLimitExceeded
    elif code = 115 then Some NotFound
    elif code = 116 then Some AlreadyExists
    elif code = 117 then Some IsDirectory
    elif code = 118 then Some NotDirectory
    elif code = 119 then Some NotEmpty
    elif code = 120 then Some BackendError
    elif code = 121 then Some Unsupported
    elif code = 122 then Some Changed
    elif code = 123 then Some Conflict
    elif code = 124 then Some Uncertain
    elif code = 125 then Some Closed
    elif code = 126 then Some InvalidRange
    else None

let private kindCode (wanted: Powerbox.Kind) : int64 =
    match wanted with
    | Powerbox.OpenFile -> 0L
    | Powerbox.Import -> 1L
    | Powerbox.OpenDocument -> 2L
    | Powerbox.EditDocument -> 3L
    | Powerbox.SaveAs -> 4L
    | Powerbox.OpenFolder -> 5L

let private kindOf (code: int64) : Powerbox.Kind option =
    if code = 0L then Some Powerbox.OpenFile
    elif code = 1L then Some Powerbox.Import
    elif code = 2L then Some Powerbox.OpenDocument
    elif code = 3L then Some Powerbox.EditDocument
    elif code = 4L then Some Powerbox.SaveAs
    elif code = 5L then Some Powerbox.OpenFolder
    else None

let private rightsCode (rights: Rights) : int64 =
    match rights with
    | ReadOnly -> 0L
    | ReadWrite -> 1L

let private rightsOf (code: int64) : Rights option =
    if code = 0L then Some ReadOnly
    elif code = 1L then Some ReadWrite
    else None

let private capabilityBits (caps: DocumentCapabilities) : int64 =
    (if caps.OpenFile then 1L else 0L)
    ||| (if caps.ImportBlob then 2L else 0L)
    ||| (if caps.ReadDocument then 4L else 0L)
    ||| (if caps.EditDocument then 8L else 0L)
    ||| (if caps.CreateTarget then 16L else 0L)
    ||| (if caps.ReplaceTarget then 32L else 0L)

let private capabilitiesOf (bits: int64) : DocumentCapabilities =
    { OpenFile = (bits &&& 1L) <> 0L
      ImportBlob = (bits &&& 2L) <> 0L
      ReadDocument = (bits &&& 4L) <> 0L
      EditDocument = (bits &&& 8L) <> 0L
      CreateTarget = (bits &&& 16L) <> 0L
      ReplaceTarget = (bits &&& 32L) <> 0L }

#if !HOST_TEST || CAPRPC_HOST

// ---------------------------------------------------------------- limits
/// File data per call. Clients split longer reads and writes.
let private maxChunk = 65536
/// A chunk with its offset and RVal1 framing.
let private maxWritePayload = 65536 + 64
/// maxPathDepth segments of maxSegmentLen bytes, with separators.
let private maxPathBytes = 8192
let private maxPathPayload = 8192 + 64
/// Offsets, lengths, holders and rights.
let private maxSmallPayload = 64
/// A directory listing or a prompt's labels.
let private maxListPayload = 4194304

let private maxInt64 = 0x7FFFFFFFFFFFFFFFL

// ---------------------------------------------------------------- interfaces
let private op (id: int) (name: string) (input: int) (output: int) : CapRpc.Signature =
    { Name = name; Id = id; Input = input; Output = output }

let private holderOp = op 2 "holder" CapRpc.emptyKind CapRpc.wordKind
let private sizeOp = op 3 "size" CapRpc.emptyKind CapRpc.wordKind
let private readOp = op 4 "read" CapRpc.bytesKind CapRpc.bytesKind

let private requestOp = op 3 "request" CapRpc.wordKind CapRpc.objectKind
let private pollOp = op 2 "poll" CapRpc.emptyKind CapRpc.objectKind

let private rightsOp = op 5 "rights" CapRpc.emptyKind CapRpc.wordKind
let private editOp = op 6 "edit" CapRpc.emptyKind CapRpc.objectKind
let private delegateOp = op 7 "delegate" CapRpc.bytesKind CapRpc.objectKind

let private writeOp = op 5 "write" CapRpc.bytesKind CapRpc.emptyKind
let private truncateOp = op 6 "truncate" CapRpc.wordKind CapRpc.emptyKind
let private commitOp = op 7 "commit" CapRpc.emptyKind CapRpc.emptyKind

let private beginOp = op 3 "begin" CapRpc.emptyKind CapRpc.objectKind

let private statOp = op 3 "stat" CapRpc.textKind CapRpc.bytesKind
let private listOp = op 5 "list" CapRpc.textKind CapRpc.bytesKind

let private infoOp = op 2 "info" CapRpc.emptyKind CapRpc.bytesKind
let private browseOp = op 3 "list" CapRpc.bytesKind CapRpc.bytesKind
let private capabilitiesOp = op 4 "capabilities" CapRpc.bytesKind CapRpc.wordKind
let private previewOp = op 5 "previewReplacement" CapRpc.bytesKind CapRpc.emptyKind
let private chooseOp = op 6 "choose" CapRpc.bytesKind CapRpc.emptyKind
let private dismissOp = op 7 "dismiss" CapRpc.emptyKind CapRpc.emptyKind

let private clientOp = op 2 "client" CapRpc.emptyKind CapRpc.objectKind
let private nextOp = op 3 "next" CapRpc.emptyKind CapRpc.objectKind

/// Both ends use the same table, so a service cannot drift from what clients verify.
type private Interface = { Title: string; Ops: CapRpc.Signature[] }

let private powerboxInterface : Interface = { Title = "Powerbox/1"; Ops = [| holderOp; requestOp |] }
let private ticketInterface : Interface = { Title = "Ticket/1"; Ops = [| pollOp |] }
let private fileInterface : Interface = { Title = "OpenFile/1"; Ops = [| holderOp; sizeOp; readOp |] }
let private blobInterface : Interface = { Title = "FixedBlob/1"; Ops = [| holderOp; sizeOp; readOp |] }
let private documentInterface : Interface =
    { Title = "Document/1"; Ops = [| holderOp; sizeOp; readOp; rightsOp; editOp; delegateOp |] }
let private draftInterface : Interface =
    { Title = "Draft/1"; Ops = [| sizeOp; readOp; writeOp; truncateOp; commitOp |] }
let private targetInterface : Interface = { Title = "SaveTarget/1"; Ops = [| holderOp; beginOp |] }
let private folderInterface : Interface = { Title = "Folder/1"; Ops = [| holderOp; statOp; readOp; listOp |] }
let private promptInterface : Interface =
    { Title = "Prompt/1"; Ops = [| infoOp; browseOp; capabilitiesOp; previewOp; chooseOp; dismissOp |] }
let private hostInterface : Interface = { Title = "PowerboxHost/1"; Ops = [| clientOp; nextOp |] }

// ---------------------------------------------------------------- payloads
let private pack (payload: CapRpc.RVal) : CapRpc.Value =
    match CapRpc.encodeRVal1 payload with
    | Result.Error _ -> CapRpc.Error CapRpc.exhausted
    | Result.Ok raw ->
        let frozen = CapRpc.freezeBytes raw
        if frozen = noFrozenBuf then CapRpc.Error CapRpc.exhausted else CapRpc.Bytes frozen

/// Copy a borrowed buffer, checking its length before anything is allocated.
let private thaw (limit: int) (frozen: CapRpc.Value) : byte[] option =
    match frozen with
    | CapRpc.Bytes data ->
        let length = CapRpc.byteLength data
        if length < 0 || length > limit then None else CapRpc.frozenToBytes data
    | _ -> None

let private unpack (raw: byte[]) : CapRpc.RVal option =
    match CapRpc.decodeRVal1 raw with
    | Result.Ok payload -> Some payload
    | Result.Error _ -> None

/// The fields of a tuple of exactly `count`, or an empty array.
let private fields (count: int) (payload: CapRpc.RVal) : CapRpc.RVal[] =
    match payload with
    | CapRpc.RTuple items when items.Length = count -> items
    | _ -> [||]

let private packEntries (entries: DirEntry[]) : CapRpc.Value =
    let items = Array.zeroCreate<CapRpc.RVal> entries.Length
    let mutable i = 0
    while i < entries.Length do
        let entry : DirEntry = entries.[i]
        items.[i] <- CapRpc.RTuple [| CapRpc.RText entry.Name; CapRpc.RBool (entry.Kind = Dir); CapRpc.RWord entry.Size |]
        i <- i + 1
    pack (CapRpc.RList items)

let private entriesOf (payload: CapRpc.RVal) : ScopeResult<DirEntry[]> =
    match payload with
    | CapRpc.RList items ->
        let entries = Array.zeroCreate<DirEntry> items.Length
        let mutable valid = true
        let mutable i = 0
        while valid && i < items.Length do
            let parts = fields 3 items.[i]
            if parts.Length <> 3 then valid <- false
            else
                match parts.[0], parts.[1], parts.[2] with
                | CapRpc.RText name, CapRpc.RBool isDir, CapRpc.RWord size when size >= 0L ->
                    let entry : DirEntry = { Name = name; Kind = (if isDir then Dir else File); Size = size }
                    entries.[i] <- entry
                | _ -> valid <- false
            i <- i + 1
        if valid then Ok entries else Err BackendError
    | _ -> Err BackendError

// ================================================================ service side
let private fail (error: ScopeError) : CapRpc.Value = CapRpc.Error (errorCode error)
let private malformed : CapRpc.Value = CapRpc.Error CapRpc.badType

let private unitResult (result: ScopeResult<unit>) : CapRpc.Value =
    match result with
    | Ok () -> CapRpc.Empty
    | Err e -> fail e

let private wordResult (result: ScopeResult<int64>) : CapRpc.Value =
    match result with
    | Ok number -> CapRpc.Word number
    | Err e -> fail e

let private entriesResult (result: ScopeResult<DirEntry[]>) : CapRpc.Value =
    match result with
    | Err e -> fail e
    | Ok entries ->
        match packEntries entries with
        | CapRpc.Bytes frozen when CapRpc.byteLength frozen > maxListPayload ->
            CapRpc.releaseBytes frozen
            fail EntryLimitExceeded
        | reply -> reply

let private withWord (run: int64 -> CapRpc.Value) (arg: CapRpc.Value) : CapRpc.Value =
    match arg with
    | CapRpc.Word number -> run number
    | _ -> malformed

let private withPath (run: string -> CapRpc.Value) (arg: CapRpc.Value) : CapRpc.Value =
    match arg with
    | CapRpc.Text path -> if path.Length > maxPathBytes then fail InvalidPath else run path
    | _ -> malformed

/// Decode a bounded tuple of `count` fields.
let private withFields (limit: int) (count: int) (run: CapRpc.RVal[] -> CapRpc.Value) (arg: CapRpc.Value) : CapRpc.Value =
    match thaw limit arg with
    | None -> malformed
    | Some raw ->
        match unpack raw with
        | None -> malformed
        | Some payload ->
            let items = fields count payload
            if items.Length = count then run items else malformed

let private serveRange (read: int64 -> int -> ScopeResult<byte[]>) (offset: int64) (length: int64) : CapRpc.Value =
    if offset < 0L || length < 0L || length > int64 maxChunk then fail InvalidRange
    else
        match read offset (int length) with
        | Err e -> fail e
        | Ok data when int64 data.Length > length -> fail BackendError
        | Ok data ->
            let frozen = CapRpc.freezeBytes data
            if frozen = noFrozenBuf then CapRpc.Error CapRpc.exhausted else CapRpc.Bytes frozen

let private serveRead (read: int64 -> int -> ScopeResult<byte[]>) (arg: CapRpc.Value) : CapRpc.Value =
    withFields maxSmallPayload 2 (fun items ->
        match items.[0], items.[1] with
        | CapRpc.RWord offset, CapRpc.RWord length -> serveRange read offset length
        | _ -> malformed) arg

type private Export = { mutable Live: bool }

let private newExport () : Export = { Live = true }

/// Serve `runs` as the methods of `face`, in the same order. The first drop runs
/// `close`. After a drop, or once `export` is retired, every method answers Closed.
let private serve (export: Export) (face: Interface) (close: unit -> unit) (runs: (CapRpc.Value -> CapRpc.Value)[]) : CapRpc.Value =
    let methods =
        Array.init face.Ops.Length (fun i ->
            let run = runs.[i]
            let entry : CapRpc.Method =
                { Signature = face.Ops.[i]
                  Run = (fun arg -> if export.Live then run arg else fail Closed) }
            entry)
    // Separate from Live: a retired export still has to close what it owns.
    let dropped : Export = newExport ()
    CapRpc.serviceWithDrop face.Title (fun () ->
        if dropped.Live then
            dropped.Live <- false
            export.Live <- false
            close ()) methods

let private serveReader (face: Interface) (holder: int64) (size: unit -> ScopeResult<int64>) (read: int64 -> int -> ScopeResult<byte[]>) (close: unit -> unit) : CapRpc.Value =
    serve (newExport ()) face close [|
        (fun _ -> CapRpc.Word holder)
        (fun _ -> wordResult (size ()))
        (fun arg -> serveRead read arg)
    |]

let private serveWrite (draft: Draft) (items: CapRpc.RVal[]) : CapRpc.Value =
    match items.[0], items.[1] with
    | CapRpc.RWord offset, CapRpc.RBytes data ->
        if offset < 0L || data.Length > maxChunk || offset > maxInt64 - int64 data.Length then fail InvalidRange
        else unitResult (VfsScope.writeDraft draft offset data)
    | _ -> malformed

let private serveDraft (draft: Draft) : CapRpc.Value =
    serve (newExport ()) draftInterface (fun () -> VfsScope.abortDraft draft) [|
        (fun _ -> wordResult (VfsScope.draftSize draft))
        (fun arg -> serveRead (fun offset length -> VfsScope.readDraft draft offset length) arg)
        (fun arg -> withFields maxWritePayload 2 (fun items -> serveWrite draft items) arg)
        (fun arg ->
            withWord (fun length ->
                if length < 0L then fail InvalidRange
                else unitResult (VfsScope.truncateDraft draft length)) arg)
        (fun _ -> unitResult (VfsScope.commitDraft draft))
    |]

let private draftResult (result: ScopeResult<Draft>) : CapRpc.Value =
    match result with
    | Ok draft -> serveDraft draft
    | Err e -> fail e

let rec private serveDocument (document: Document) : CapRpc.Value =
    // VfsScope decides whether the document may be delegated with these rights.
    let delegateTo (items: CapRpc.RVal[]) : CapRpc.Value =
        match items.[0], items.[1] with
        | CapRpc.RWord holder, CapRpc.RWord code ->
            match rightsOf code with
            | None -> malformed
            | Some rights ->
                match VfsScope.delegateDocument document holder rights with
                | Ok child -> serveDocument child
                | Err e -> fail e
        | _ -> malformed
    serve (newExport ()) documentInterface (fun () -> VfsScope.closeDocument document) [|
        (fun _ -> CapRpc.Word (VfsScope.documentHolder document))
        (fun _ -> wordResult (VfsScope.documentSize document))
        (fun arg -> serveRead (fun offset length -> VfsScope.readDocument document offset length) arg)
        (fun _ -> CapRpc.Word (rightsCode (VfsScope.documentRights document)))
        (fun _ -> draftResult (VfsScope.beginDraft document))
        (fun arg -> withFields maxSmallPayload 2 delegateTo arg)
    |]

let private serveTarget (target: SaveTarget) : CapRpc.Value =
    serve (newExport ()) targetInterface (fun () -> VfsScope.closeSaveTarget target) [|
        (fun _ -> CapRpc.Word (VfsScope.saveTargetHolder target))
        (fun _ -> draftResult (VfsScope.beginSave target))
    |]

/// Read-only by construction: there is no method that writes.
let private serveFolder (grant: Grant) : CapRpc.Value =
    let stat (path: string) : CapRpc.Value =
        match VfsScope.stat grant path with
        | Err e -> fail e
        | Ok info -> pack (CapRpc.RTuple [| CapRpc.RBool (info.Kind = Dir); CapRpc.RWord info.Size |])
    let read (items: CapRpc.RVal[]) : CapRpc.Value =
        match items.[0], items.[1], items.[2] with
        | CapRpc.RText path, CapRpc.RWord offset, CapRpc.RWord length ->
            serveRange (fun at count -> VfsScope.readRange grant path at count) offset length
        | _ -> malformed
    serve (newExport ()) folderInterface (fun () -> VfsScope.revoke grant) [|
        (fun _ -> CapRpc.Word (VfsScope.grantHolder grant))
        (fun arg -> withPath stat arg)
        (fun arg -> withFields maxPathPayload 3 read arg)
        (fun arg -> withPath (fun path -> entriesResult (VfsScope.list grant path)) arg)
    |]

let private serveSelection (selection: Powerbox.Selection) : CapRpc.Value =
    match selection with
    | Powerbox.SelectedFile file ->
        serveReader fileInterface (VfsScope.openFileHolder file)
            (fun () -> VfsScope.openFileSize file)
            (fun offset length -> VfsScope.readOpenFile file offset length)
            (fun () -> VfsScope.closeOpenFile file)
    | Powerbox.Imported blob ->
        serveReader blobInterface (VfsScope.blobHolder blob)
            (fun () -> VfsScope.blobSize blob)
            (fun offset length -> VfsScope.readBlob blob offset length)
            (fun () -> VfsScope.closeBlob blob)
    | Powerbox.SelectedDocument document -> serveDocument document
    | Powerbox.SelectedTarget target -> serveTarget target
    | Powerbox.SelectedFolder grant -> serveFolder grant

// Cancelling a ticket whose selection was delivered does nothing, so a drop is safe.
let private serveTicket (ticket: Powerbox.Ticket) : CapRpc.Value =
    serve (newExport ()) ticketInterface (fun () -> Powerbox.cancel ticket) [|
        (fun _ ->
            match Powerbox.poll ticket with
            | Powerbox.Pending -> CapRpc.Error pendingCode
            | Powerbox.Cancelled -> CapRpc.Error cancelledCode
            | Powerbox.Failed e -> fail e
            | Powerbox.Granted selection -> serveSelection selection)
    |]

/// Export one connection to its app. Dropping it, or losing its route, closes the client.
let service (client: Powerbox.Client) : CapRpc.Value =
    let request (code: int64) : CapRpc.Value =
        match kindOf code with
        | None -> malformed
        | Some wanted ->
            match Powerbox.request client wanted with
            | Ok ticket -> serveTicket ticket
            | Err e -> fail e
    serve (newExport ()) powerboxInterface (fun () -> Powerbox.close client) [|
        (fun _ -> CapRpc.Word (Powerbox.holder client))
        (fun arg -> withWord request arg)
    |]

let private servePrompt (export: Export) (prompt: PowerboxService.Prompt) : CapRpc.Value =
    let info () : CapRpc.Value =
        let labels = PowerboxService.sources prompt
        let items = Array.init labels.Length (fun i -> CapRpc.RText labels.[i])
        pack (CapRpc.RTuple [|
            CapRpc.RText (PowerboxService.requester prompt)
            CapRpc.RWord (kindCode (PowerboxService.kind prompt))
            CapRpc.RList items
        |])
    let located (run: int -> string -> CapRpc.Value) (arg: CapRpc.Value) : CapRpc.Value =
        withFields maxPathPayload 2 (fun items ->
            match items.[0], items.[1] with
            | CapRpc.RWord source, CapRpc.RText path when source >= 0L && source <= 0x7FFFFFFFL ->
                run (int source) path
            | _ -> malformed) arg
    let choose (items: CapRpc.RVal[]) : CapRpc.Value =
        match items.[0], items.[1], items.[2] with
        | CapRpc.RWord source, CapRpc.RText path, CapRpc.RBool replace when source >= 0L && source <= 0x7FFFFFFFL ->
            unitResult (PowerboxService.choose prompt (int source) path replace)
        | _ -> malformed
    // A dropped prompt is not dismissed: the request waits, and next offers it again.
    serve export promptInterface (fun () -> ()) [|
        (fun _ -> info ())
        (fun arg -> located (fun source path -> entriesResult (PowerboxService.list prompt source path)) arg)
        (fun arg ->
            located (fun source path ->
                match PowerboxService.capabilities prompt source path with
                | Ok caps -> CapRpc.Word (capabilityBits caps)
                | Err e -> fail e) arg)
        (fun arg -> located (fun source path -> unitResult (PowerboxService.previewReplacement prompt source path)) arg)
        (fun arg -> withFields maxPathPayload 3 choose arg)
        (fun _ ->
            PowerboxService.dismiss prompt
            CapRpc.Empty)
    |]

type private ServedPrompt = { Asked: PowerboxService.Prompt; Port: Export }

type private HostState = {
    mutable ClientTaken: bool
    mutable Offered: ServedPrompt option
}

let private retireOffered (state: HostState) : unit =
    match state.Offered with
    | Some offered ->
        state.Offered <- None
        offered.Port.Live <- false
    | None -> ()

/// For the trusted chooser host only, never an app. Creates a desktop over exactly
/// `sources` and one connection for the authenticated `requester`. Dropping the
/// capability shuts the desktop down.
let hostService (sources: (string * Grant)[]) (requester: string) : CapRpc.Value =
    let desktop = PowerboxService.create sources
    let host = PowerboxService.localHost desktop requester
    let state : HostState = { ClientTaken = false; Offered = None }
    // The connection has one owner: dropping its capability closes it.
    let takeClient () : CapRpc.Value =
        if state.ClientTaken then fail Closed
        else
            state.ClientTaken <- true
            service host.Client
    // At most one prompt is exported. While the host still holds it, polling again
    // answers "unchanged" instead of exporting it once more. This host has a single
    // connection with at most one open request, so an offered prompt that still
    // waits is the one Next returned.
    let next () : CapRpc.Value =
        match host.Next () with
        | None ->
            retireOffered state
            CapRpc.Error pendingCode
        | Some prompt ->
            let held =
                match state.Offered with
                | Some offered -> offered.Port.Live && PowerboxService.awaitingLocal offered.Asked
                | None -> false
            if held then CapRpc.Error unchangedCode
            else
                retireOffered state
                let export = newExport ()
                state.Offered <- Some { Asked = prompt; Port = export }
                servePrompt export prompt
    let close () : unit =
        retireOffered state
        host.Close ()
        PowerboxService.shutdown desktop
    serve (newExport ()) hostInterface close [|
        (fun _ -> takeClient ())
        (fun _ -> next ())
    |]

// ================================================================ client side
/// Release whatever a value carries, whether or not it was expected.
let rec private discard (value: CapRpc.Value) : unit =
    match value with
    | CapRpc.Bytes frozen -> CapRpc.releaseBytes frozen
    | CapRpc.Capability _ -> CapRpc.release value |> ignore
#if !HOST_TEST
    | CapRpc.Remote _ -> CapRpc.release value |> ignore
    | CapRpc.Handoff channel -> CapRpc.release (CapRpc.root channel) |> ignore
    | CapRpc.Image image -> boxRelease image
    | CapRpc.TrustedCode code -> rboRelease code
#endif
    | CapRpc.Tuple items | CapRpc.List items ->
        let mutable i = 0
        while i < items.Length do
            discard items.[i]
            i <- i + 1
    | CapRpc.Record entries ->
        let mutable i = 0
        while i < entries.Length do
            let (_, item) = entries.[i]
            discard item
            i <- i + 1
    | _ -> ()

/// A delivered folder. Revoking a grant calls nobody, so the remote object behind it
/// is released later: Keep does that, and returns false, once the grant is dead.
type private FolderLink = { Keep: unit -> bool }

/// One connection. The client inside a host session is a route within the host's.
type private Route = {
    Root: CapRpc.Value
    Parent: Route option
    mutable Open: bool
    mutable Folders: FolderLink[]
}

let rec private routeOpen (route: Route) : bool =
    if not route.Open then false
    else
        match route.Parent with
        | Some parent -> routeOpen parent
        | None -> true

/// Whether the transport beneath still carries calls. It outlives a nested route,
/// whose objects would otherwise stay exported until the whole session ends.
let rec private transportOpen (route: Route) : bool =
    match route.Parent with
    | Some parent -> transportOpen parent
    | None -> route.Open

let private sweepFolders (route: Route) : unit =
    if route.Folders.Length > 0 then
        route.Folders <- Array.filter (fun (link: FolderLink) -> link.Keep ()) route.Folders

let private disconnect (route: Route) : unit =
    if route.Open then
        let reachable = routeOpen route
        route.Open <- false
        if reachable then discard route.Root

// After a lost reply a late one could answer the wrong call, so the whole
// transport is given up, not just this object.
let rec private abandon (route: Route) : unit =
    match route.Parent with
    | Some parent ->
        route.Open <- false
        abandon parent
    | None -> disconnect route

/// One remote object. Once it is released nothing is sent, and once its route is
/// closed nothing but that release.
type private Handle = {
    Route: Route
    Target: CapRpc.Value
    mutable Held: bool
}

let private usable (handle: Handle) : bool = handle.Held && routeOpen handle.Route

let private letGo (handle: Handle) : unit =
    if handle.Held then
        let reachable = transportOpen handle.Route
        handle.Held <- false
        if reachable then discard handle.Target

let private send (handle: Handle) (id: int) (arg: CapRpc.Value) : CapRpc.Value =
    if not (usable handle) then fail Closed
    else
        let reply = CapRpc.invoke handle.Target id arg
        match reply with
        | CapRpc.Error code when code = CapRpc.closed -> abandon handle.Route
        | _ -> ()
        reply

let private ask (handle: Handle) (verb: CapRpc.Signature) (arg: CapRpc.Value) : CapRpc.Value =
    send handle verb.Id arg

let private askPacked (handle: Handle) (verb: CapRpc.Signature) (payload: CapRpc.RVal) : CapRpc.Value =
    if not (usable handle) then fail Closed
    else
        match pack payload with
        | CapRpc.Bytes frozen as arg ->
            let reply = ask handle verb arg
            CapRpc.releaseBytes frozen
            reply
        // Nothing was sent, so this must not read as a lost reply.
        | _ -> fail BackendError

let private failure (code: int) : ScopeError =
    match errorOf code with
    | Some e -> e
    | None ->
        if code = CapRpc.closed || code = CapRpc.unknown then Closed
        elif code = CapRpc.denied then Denied
        else BackendError

/// For a reply of the wrong shape. An error keeps its meaning.
let private refuse (reply: CapRpc.Value) : ScopeError =
    match reply with
    | CapRpc.Error code -> failure code
    | _ ->
        discard reply
        BackendError

let private unitReply (reply: CapRpc.Value) : ScopeResult<unit> =
    match reply with
    | CapRpc.Empty -> Ok ()
    | _ -> Err (refuse reply)

/// The reply to a call that must not be repeated. Unless the service itself
/// answered, or never ran the call, the outcome is unknown.
let private finalReply (reply: CapRpc.Value) : ScopeResult<unit> =
    match reply with
    | CapRpc.Empty -> Ok ()
    | CapRpc.Error code ->
        match errorOf code with
        | Some e -> Err e
        | None -> if code = CapRpc.unknown then Err Closed else Err Uncertain
    | _ ->
        discard reply
        Err Uncertain

let private wordReply (reply: CapRpc.Value) : ScopeResult<int64> =
    match reply with
    | CapRpc.Word number -> Ok number
    | _ -> Err (refuse reply)

let private sizeReply (reply: CapRpc.Value) : ScopeResult<int64> =
    match wordReply reply with
    | Ok size when size < 0L -> Err BackendError
    | result -> result

let private bytesReply (limit: int) (reply: CapRpc.Value) : ScopeResult<byte[]> =
    match reply with
    | CapRpc.Bytes frozen ->
        let data = thaw limit reply
        CapRpc.releaseBytes frozen
        match data with
        | Some raw -> Ok raw
        | None -> Err BackendError
    | _ -> Err (refuse reply)

let private packedReply (limit: int) (reply: CapRpc.Value) : ScopeResult<CapRpc.RVal> =
    match bytesReply limit reply with
    | Err e -> Err e
    | Ok raw ->
        match unpack raw with
        | Some payload -> Ok payload
        | None -> Err BackendError

let private entriesReply (reply: CapRpc.Value) : ScopeResult<DirEntry[]> =
    match packedReply maxListPayload reply with
    | Ok payload -> entriesOf payload
    | Err e -> Err e

// ---------------------------------------------------------------- attaching
let private sameSignature (a: CapRpc.Signature) (b: CapRpc.Signature) : bool =
    a.Id = b.Id && a.Input = b.Input && a.Output = b.Output && a.Name = b.Name

/// Check the interface name and every method once, before the object is used.
let private verify (handle: Handle) (face: Interface) : ScopeResult<unit> =
    match send handle 0 (CapRpc.Word -1L) with
    | CapRpc.Text name when name = face.Title ->
        let mutable result : ScopeResult<unit> = Ok ()
        let mutable i = 0
        while i < face.Ops.Length do
            match send handle 0 (CapRpc.Word (int64 i)) with
            | CapRpc.Description found when sameSignature found face.Ops.[i] -> i <- i + 1
            | CapRpc.Description _ ->
                result <- Err Unsupported
                i <- face.Ops.Length
            | other ->
                result <- Err (refuse other)
                i <- face.Ops.Length
        result
    | CapRpc.Text _ -> Err Unsupported
    | other -> Err (refuse other)

/// Take ownership of an object returned on `route`; it is released on any failure.
let private attach (route: Route) (reply: CapRpc.Value) (face: Interface) : ScopeResult<Handle> =
    if CapRpc.kind reply <> CapRpc.objectKind then Err (refuse reply)
    else
        let handle : Handle = { Route = route; Target = reply; Held = true }
        // Closed from inside the call: the object still has to go.
        if not (routeOpen route) then
            discard reply
            Err Closed
        else
            match verify handle face with
            | Ok () -> Ok handle
            | Err e ->
                letGo handle
                Err e

/// Take ownership of a capability that is a connection of its own.
let private openRoute (parent: Route option) (root: CapRpc.Value) (face: Interface) : ScopeResult<Handle> =
    if CapRpc.kind root <> CapRpc.objectKind then Err (refuse root)
    else
        let route : Route = { Root = root; Parent = parent; Open = true; Folders = [||] }
        let handle : Handle = { Route = route; Target = root; Held = true }
        match verify handle face with
        | Ok () -> Ok handle
        | Err e ->
            disconnect route
            Err e

/// Require one word of metadata to be exactly what was asked for. The object is let
/// go otherwise, so one issued to another holder or with other rights is never used.
let private confirm (handle: Handle) (verb: CapRpc.Signature) (expected: int64) : ScopeResult<unit> =
    match wordReply (ask handle verb CapRpc.Empty) with
    | Ok number when number = expected -> Ok ()
    | Ok _ ->
        letGo handle
        Err BackendError
    | Err e ->
        letGo handle
        Err e

// ---------------------------------------------------------------- file data
/// Read a window in chunks. The first chunk lets the service judge the offset; only
/// a longer window asks for the size, so `length` alone never sizes an allocation.
let private readWindow
    (size: unit -> ScopeResult<int64>)
    (chunk: int64 -> int -> ScopeResult<byte[]>)
    (offset: int64)
    (length: int)
    : ScopeResult<byte[]> =
    if offset < 0L || length < 0 then Err InvalidRange
    else
        match chunk offset (min length maxChunk) with
        | Err e -> Err e
        | Ok first when length <= maxChunk || first.Length < maxChunk -> Ok first
        | Ok first ->
            match size () with
            | Err e -> Err e
            | Ok total ->
                let available = max (total - offset) (int64 first.Length)
                let want = if available < int64 length then int available else length
                let out = Array.zeroCreate<byte> want
                Array.blit first 0 out 0 first.Length
                let mutable at = first.Length
                let mutable more = true
                let mutable failed : ScopeError option = None
                while more && at < want do
                    match chunk (offset + int64 at) (min (want - at) maxChunk) with
                    | Err e ->
                        failed <- Some e
                        more <- false
                    | Ok part ->
                        if part.Length = 0 then more <- false
                        else
                            Array.blit part 0 out at part.Length
                            at <- at + part.Length
                match failed with
                | Some e -> Err e
                | None -> if at = want then Ok out else Ok (Array.sub out 0 at)

let private sizeOf (handle: Handle) : ScopeResult<int64> = sizeReply (ask handle sizeOp CapRpc.Empty)

let private readFrom (handle: Handle) (offset: int64) (length: int) : ScopeResult<byte[]> =
    readWindow
        (fun () -> sizeOf handle)
        (fun at count ->
            bytesReply count (askPacked handle readOp (CapRpc.RTuple [| CapRpc.RWord at; CapRpc.RWord (int64 count) |])))
        offset length

let private writeChunk (handle: Handle) (offset: int64) (data: byte[]) : ScopeResult<unit> =
    unitReply (askPacked handle writeOp (CapRpc.RTuple [| CapRpc.RWord offset; CapRpc.RBytes data |]))

/// A write that fails part way aborts the draft, so a later commit cannot publish
/// half of it.
let private writeTo (handle: Handle) (offset: int64) (data: byte[]) : ScopeResult<unit> =
    if offset < 0L || offset > maxInt64 - int64 data.Length then Err InvalidRange
    elif data.Length <= maxChunk then writeChunk handle offset data
    else
        let mutable result : ScopeResult<unit> = Ok ()
        let mutable at = 0
        let mutable more = true
        while more && at < data.Length do
            let count = min (data.Length - at) maxChunk
            match writeChunk handle (offset + int64 at) (Array.sub data at count) with
            | Ok () -> at <- at + count
            | Err e ->
                result <- Err e
                more <- false
                if at > 0 then letGo handle
        result

// ---------------------------------------------------------------- objects
let private attachDraft (route: Route) (reply: CapRpc.Value) : ScopeResult<Draft> =
    match attach route reply draftInterface with
    | Err e -> Err e
    | Ok handle ->
        let truncate (length: int64) : ScopeResult<unit> =
            if length < 0L then Err InvalidRange
            else unitReply (ask handle truncateOp (CapRpc.Word length))
        // Published or unknown is final. After any other error the service decides
        // whether the draft can still be used.
        let commit () : ScopeResult<unit> =
            let result = finalReply (ask handle commitOp CapRpc.Empty)
            match result with
            | Ok () | Err Uncertain -> letGo handle
            | Err _ -> ()
            result
        Ok (VfsScope.proxyDraft
                (fun () -> sizeOf handle)
                (fun offset length -> readFrom handle offset length)
                (fun offset data -> writeTo handle offset data)
                truncate
                (fun () -> letGo handle)
                commit)

/// `holder` and `rights` are what was requested, by selection or by delegation.
let rec private attachDocument (route: Route) (holder: int64) (rights: Rights) (reply: CapRpc.Value) : ScopeResult<Document> =
    match attach route reply documentInterface with
    | Err e -> Err e
    | Ok handle ->
        match confirm handle holderOp holder with
        | Err e -> Err e
        | Ok () ->
            match confirm handle rightsOp (rightsCode rights) with
            | Err e -> Err e
            | Ok () ->
                let delegateTo (child: int64) (wanted: Rights) : ScopeResult<Document> =
                    attachDocument route child wanted
                        (askPacked handle delegateOp
                            (CapRpc.RTuple [| CapRpc.RWord child; CapRpc.RWord (rightsCode wanted) |]))
                Ok (VfsScope.proxyDocument holder rights
                        (fun () -> sizeOf handle)
                        (fun offset length -> readFrom handle offset length)
                        (fun () -> attachDraft route (ask handle editOp CapRpc.Empty))
                        delegateTo
                        (fun () -> letGo handle))

let private attachTarget (route: Route) (holder: int64) (reply: CapRpc.Value) : ScopeResult<SaveTarget> =
    match attach route reply targetInterface with
    | Err e -> Err e
    | Ok handle ->
        match confirm handle holderOp holder with
        | Err e -> Err e
        | Ok () ->
            Ok (VfsScope.proxySaveTarget holder
                    (fun () -> attachDraft route (ask handle beginOp CapRpc.Empty))
                    (fun () -> letGo handle))

let private attachFile (route: Route) (holder: int64) (reply: CapRpc.Value) : ScopeResult<OpenFile> =
    match attach route reply fileInterface with
    | Err e -> Err e
    | Ok handle ->
        match confirm handle holderOp holder with
        | Err e -> Err e
        | Ok () ->
            Ok (VfsScope.proxyOpenFile holder
                    (fun () -> sizeOf handle)
                    (fun offset length -> readFrom handle offset length)
                    (fun () -> letGo handle))

let private attachBlob (route: Route) (holder: int64) (reply: CapRpc.Value) : ScopeResult<FixedBlob> =
    match attach route reply blobInterface with
    | Err e -> Err e
    | Ok handle ->
        match confirm handle holderOp holder with
        | Err e -> Err e
        | Ok () ->
            Ok (VfsScope.proxyBlob holder
                    (fun () -> sizeOf handle)
                    (fun offset length -> readFrom handle offset length)
                    (fun () -> letGo handle))

let private joinPath (segments: string[]) : string =
    let mutable path = ""
    let mutable i = 0
    while i < segments.Length do
        path <- if i = 0 then segments.[i] else path + "/" + segments.[i]
        i <- i + 1
    path

/// A folder is an ordinary read-only grant over a provider that calls the service.
/// The service checks its own grant on every call. Once it answers Revoked or Closed
/// the grant here is dead too; until then isLive costs no call.
let private attachFolder (route: Route) (holder: int64) (reply: CapRpc.Value) : ScopeResult<Grant> =
    match attach route reply folderInterface with
    | Err e -> Err e
    | Ok handle ->
        let noteRevoked (e: ScopeError) : unit =
            match e with
            | Revoked | Closed -> letGo handle
            | _ -> ()
        let stat (segments: string[]) : ScopeResult<Stat> =
            match packedReply maxSmallPayload (ask handle statOp (CapRpc.Text (joinPath segments))) with
            | Err e ->
                noteRevoked e
                Err e
            | Ok payload ->
                let items = fields 2 payload
                if items.Length <> 2 then Err BackendError
                else
                    match items.[0], items.[1] with
                    | CapRpc.RBool isDir, CapRpc.RWord size when size >= 0L ->
                        let info : Stat = { Kind = (if isDir then Dir else File); Size = size }
                        Ok info
                    | _ -> Err BackendError
        let list (segments: string[]) : ScopeResult<DirEntry[]> =
            match entriesReply (ask handle listOp (CapRpc.Text (joinPath segments))) with
            | Err e ->
                noteRevoked e
                Err e
            | result -> result
        let chunk (path: string) (offset: int64) (count: int) : ScopeResult<byte[]> =
            let window = CapRpc.RTuple [| CapRpc.RText path; CapRpc.RWord offset; CapRpc.RWord (int64 count) |]
            match bytesReply count (askPacked handle readOp window) with
            | Err e ->
                noteRevoked e
                Err e
            | result -> result
        let sizeAt (segments: string[]) : ScopeResult<int64> =
            match stat segments with
            | Err e -> Err e
            | Ok info -> if info.Kind = Dir then Err IsDirectory else Ok info.Size
        let readRange (segments: string[]) (offset: int64) (length: int) : ScopeResult<byte[]> =
            let path = joinPath segments
            readWindow (fun () -> sizeAt segments) (fun at count -> chunk path at count) offset length
        let readFile (segments: string[]) : ScopeResult<byte[]> =
            match sizeAt segments with
            | Err e -> Err e
            | Ok size when size > 0x7FFFFFC7L -> Err BackendError
            | Ok size ->
                match readRange segments 0L (int size) with
                | Ok data when int64 data.Length <> size -> Err Changed
                | result -> result
        let store : BackingStore =
            { Stat = stat
              List = list
              ReadFile = readFile
              WriteFile = (fun _ _ -> Err Denied)
              Delete = (fun _ -> Err Denied)
              Mkdir = (fun _ -> Err Denied) }
        match confirm handle holderOp holder with
        | Err e -> Err e
        | Ok () ->
            let provider =
                VfsScope.withLiveness (fun () -> usable handle) (VfsScope.createProviderWithReadRange store readRange)
            // Quotas only limit growth, which a read-only grant never has.
            match VfsScope.issueRootGrant provider holder "" ReadOnly maxInt64 0x7FFFFFFF with
            | Ok grant ->
                let keep () : bool =
                    if VfsScope.isLive grant then true
                    else
                        letGo handle
                        false
                let link : FolderLink = { Keep = keep }
                route.Folders <- Array.append route.Folders [| link |]
                Ok grant
            | Err e ->
                letGo handle
                Err e

/// The interface and rights must match the kind that was asked for, and the holder
/// must be the client that asked.
let private attachSelection (route: Route) (holder: int64) (wanted: Powerbox.Kind) (reply: CapRpc.Value) : Powerbox.Outcome =
    match wanted with
    | Powerbox.OpenFile ->
        match attachFile route holder reply with
        | Ok file -> Powerbox.Granted (Powerbox.SelectedFile file)
        | Err e -> Powerbox.Failed e
    | Powerbox.Import ->
        match attachBlob route holder reply with
        | Ok blob -> Powerbox.Granted (Powerbox.Imported blob)
        | Err e -> Powerbox.Failed e
    | Powerbox.OpenDocument | Powerbox.EditDocument ->
        let rights = if wanted = Powerbox.EditDocument then ReadWrite else ReadOnly
        match attachDocument route holder rights reply with
        | Ok document -> Powerbox.Granted (Powerbox.SelectedDocument document)
        | Err e -> Powerbox.Failed e
    | Powerbox.SaveAs ->
        match attachTarget route holder reply with
        | Ok target -> Powerbox.Granted (Powerbox.SelectedTarget target)
        | Err e -> Powerbox.Failed e
    | Powerbox.OpenFolder ->
        match attachFolder route holder reply with
        | Ok grant -> Powerbox.Granted (Powerbox.SelectedFolder grant)
        | Err e -> Powerbox.Failed e

// ---------------------------------------------------------------- app client
type private Progress =
    | Waiting
    | Withdrawn
    | Finished

type private TicketState = { mutable Progress: Progress }

let private pollTicket (handle: Handle) (holder: int64) (wanted: Powerbox.Kind) (state: TicketState) : Powerbox.Outcome =
    match state.Progress with
    | Finished -> Powerbox.Failed Closed
    | Withdrawn ->
        state.Progress <- Finished
        Powerbox.Cancelled
    | Waiting ->
        let reply = ask handle pollOp CapRpc.Empty
        match state.Progress with
        | Waiting ->
            match reply with
            | CapRpc.Error code when code = pendingCode -> Powerbox.Pending
            | _ ->
                state.Progress <- Finished
                let outcome =
                    match reply with
                    | CapRpc.Error code when code = cancelledCode -> Powerbox.Cancelled
                    | _ -> attachSelection handle.Route holder wanted reply
                // The selection is an object of its own and outlives its ticket.
                letGo handle
                outcome
        | _ ->
            // Cancelled from inside the call, so the selection is not wanted.
            state.Progress <- Finished
            discard reply
            Powerbox.Cancelled

let private cancelTicket (handle: Handle) (state: TicketState) : unit =
    match state.Progress with
    | Waiting ->
        state.Progress <- Withdrawn
        letGo handle
    | _ -> ()

let private requestOver (connection: Handle) (holder: int64) (wanted: Powerbox.Kind) : ScopeResult<Powerbox.Ticket> =
    sweepFolders connection.Route
    match attach connection.Route (ask connection requestOp (CapRpc.Word (kindCode wanted))) ticketInterface with
    | Err e -> Err e
    | Ok handle ->
        let state : TicketState = { Progress = Waiting }
        Ok (Powerbox.makeTicket (fun () -> pollTicket handle holder wanted state) (fun () -> cancelTicket handle state))

let private clientOver (parent: Route option) (root: CapRpc.Value) : ScopeResult<Powerbox.Client> =
    match openRoute parent root powerboxInterface with
    | Err e -> Err e
    | Ok connection ->
        let close () : unit =
            disconnect connection.Route
            // Every folder is dead now, so this releases them all.
            sweepFolders connection.Route
        match wordReply (ask connection holderOp CapRpc.Empty) with
        | Err e ->
            close ()
            Err e
        | Ok holder -> Ok (Powerbox.makeClient holder (fun wanted -> requestOver connection holder wanted) close)

/// Use a "Powerbox/1" capability, which is owned from here on: it is released on
/// failure, and otherwise when the client is closed.
let client (capability: CapRpc.Value) : ScopeResult<Powerbox.Client> = clientOver None capability

// ---------------------------------------------------------------- trusted host
let private sourceLabels (payload: CapRpc.RVal) : string[] option =
    match payload with
    | CapRpc.RList items ->
        let labels = Array.create items.Length ""
        let mutable valid = true
        let mutable i = 0
        while valid && i < items.Length do
            match items.[i] with
            | CapRpc.RText label -> labels.[i] <- label
            | _ -> valid <- false
            i <- i + 1
        if valid then Some labels else None
    | _ -> None

let private promptOver (handle: Handle) (requester: string) (wanted: Powerbox.Kind) (labels: string[]) : PowerboxService.Prompt =
    let located (verb: CapRpc.Signature) (source: int) (path: string) : CapRpc.Value =
        if source < 0 then fail NotFound
        elif path.Length > maxPathBytes then fail InvalidPath
        else askPacked handle verb (CapRpc.RTuple [| CapRpc.RWord (int64 source); CapRpc.RText path |])
    let capabilities (source: int) (path: string) : ScopeResult<DocumentCapabilities> =
        match wordReply (located capabilitiesOp source path) with
        | Ok bits -> Ok (capabilitiesOf bits)
        | Err e -> Err e
    let choose (source: int) (path: string) (replace: bool) : ScopeResult<unit> =
        if source < 0 then Err NotFound
        elif path.Length > maxPathBytes then Err InvalidPath
        else
            finalReply
                (askPacked handle chooseOp
                    (CapRpc.RTuple [| CapRpc.RWord (int64 source); CapRpc.RText path; CapRpc.RBool replace |]))
    let dismiss () : unit =
        discard (ask handle dismissOp CapRpc.Empty)
        letGo handle
    PowerboxService.proxyPrompt requester wanted labels
        (fun source path -> entriesReply (located browseOp source path))
        capabilities
        (fun source path -> unitReply (located previewOp source path))
        choose
        dismiss

let private attachPrompt (handle: Handle) : ScopeResult<PowerboxService.Prompt> =
    match packedReply maxListPayload (ask handle infoOp CapRpc.Empty) with
    | Err e -> Err e
    | Ok payload ->
        let items = fields 3 payload
        if items.Length <> 3 then Err BackendError
        else
            match items.[0], items.[1] with
            | CapRpc.RText requester, CapRpc.RWord code ->
                match kindOf code, sourceLabels items.[2] with
                | Some wanted, Some labels -> Ok (promptOver handle requester wanted labels)
                | _ -> Err BackendError
            | _ -> Err BackendError

type private ShownPrompt = { View: PowerboxService.Prompt; Link: Handle }

type private HostView = { mutable Shown: ShownPrompt option }

let private dropShown (view: HostView) : unit =
    match view.Shown with
    | Some shown ->
        view.Shown <- None
        letGo shown.Link
    | None -> ()

/// The same Prompt is returned until the desktop moves on, as it is locally.
let private nextOver (session: Handle) (view: HostView) : PowerboxService.Prompt option =
    match ask session nextOp CapRpc.Empty with
    | CapRpc.Error code when code = unchangedCode ->
        match view.Shown with
        | Some shown when shown.Link.Held -> Some shown.View
        | _ -> None
    | reply ->
        dropShown view
        match attach session.Route reply promptInterface with
        | Err _ -> None
        | Ok handle ->
            match attachPrompt handle with
            | Ok prompt ->
                view.Shown <- Some { View = prompt; Link = handle }
                Some prompt
            | Err _ ->
                letGo handle
                None

/// Use a "PowerboxHost/1" capability, which is owned from here on. Closing Client
/// ends the app's connection; Close ends the whole session, including Client.
let host (capability: CapRpc.Value) : ScopeResult<PowerboxService.Host> =
    match openRoute None capability hostInterface with
    | Err e -> Err e
    | Ok session ->
        match clientOver (Some session.Route) (ask session clientOp CapRpc.Empty) with
        | Err e ->
            disconnect session.Route
            Err e
        | Ok app ->
            let view : HostView = { Shown = None }
            let result : PowerboxService.Host =
                { Client = app
                  Next = (fun () -> nextOver session view)
                  Close = (fun () -> disconnect session.Route) }
            Ok result

#endif
