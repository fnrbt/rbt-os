module VfsTransport

// Blob/1 and Vfs/1 CapRpc adapters over VfsScope grants. The core lives in
// lib/storage/VfsScope.fs. Every operation rechecks grant liveness there.

#if CAPRPC_HOST && !RBT
open CapRpc
#endif
open VfsScope

#if RBT || BLOB_HOST || CAPRPC_HOST
let private mapScopeErrToBlob (e: ScopeError) : Blob.BlobError =
    match e with
    | Revoked -> Blob.Revoked
    | NotFound -> Blob.NotFound
    | Denied -> Blob.Denied
    | InvalidPath | IsDirectory | NotDirectory -> Blob.InvalidArg
    | _ -> Blob.BackendError

/// Open a regular file as a non-RAM-pinned read-only Blob/1 capability bound
/// to this grant. Revoking the grant or retiring the provider immediately
/// invalidates the returned Blob and all slices derived from it.
let openReadBlob (grant: Grant) (path: string) : ScopeResult<Blob.Blob> =
    if not (isLive grant) then Err Revoked
    else
        match validatePath false path with
        | Err e -> Err e
        | Ok _ ->
            match stat grant path with
            | Err e -> Err e
            | Ok s when s.Kind = Dir -> Err IsDirectory
            | Ok s ->
                let ct = "application/octet-stream"
                // stat and readRange recheck grant liveness on every call.
                let statFn () =
                    match stat grant path with
                    | Err e -> Blob.Err (mapScopeErrToBlob e)
                    | Ok cur when cur.Kind = Dir -> Blob.Err Blob.InvalidArg
                    | Ok cur -> Blob.Ok ({ Size = cur.Size; DigestHex = ""; ContentType = ct; ReadOnly = true } : Blob.BlobStat)
                let readAt (offset: int64) (len: int) =
                    match readRange grant path offset len with
                    | Ok bytes -> Blob.Ok bytes
                    | Err e -> Blob.Err (mapScopeErrToBlob e)
                match Blob.createWithHooks s.Size ct statFn None readAt with
                | Blob.Ok b -> Ok b
                | Blob.Err _ -> Err BackendError
#endif

#if RBT || CAPRPC_HOST
[<Literal>]
let rightRead = 1L

[<Literal>]
let rightWrite = 2L

[<Literal>]
let maxRpcOpenFds = 64

[<Literal>]
let maxRpcReadBytes = 65536

[<Literal>]
let maxRpcWriteBytes = 65536

type private RpcFdEntry = {
    mutable Fd: int64
    mutable Path: string
    mutable Rights: int64
    mutable Open: bool
}

let private mapScopeErrToCapRpc (e: ScopeError) : int =
    match e with
    // A definite refusal: unsupported, or a failed precondition.
    | Revoked | Denied | AlreadyExists | Unsupported | Changed | Conflict -> CapRpc.denied
    | NotFound -> CapRpc.unknown
    | QuotaExceeded | EntryLimitExceeded -> CapRpc.exhausted
    | InvalidPath | IsDirectory | NotDirectory | NotEmpty | InvalidRange -> CapRpc.badType
    // Uncertain may have committed, so it must not read as a refusal.
    | BackendError | Uncertain | Closed -> CapRpc.closed

#if CAPRPC_HOST && !RBT
let private vfsInt64ToDec (v: int64) : string =
    if v = 0L then "0"
    else
        let mutable n = if v < 0L then -v else v
        let buf = Array.zeroCreate<byte> 24
        let mutable i = 24
        while n > 0L && i > 0 do
            i <- i - 1
            buf.[i] <- byte (48L + (n % 10L))
            n <- n / 10L
        if v < 0L && i > 0 then
            i <- i - 1
            buf.[i] <- 45uy
        let mutable s = ""
        let mutable j = i
        while j < 24 do
            s <- s + string (char (int buf.[j]))
            j <- j + 1
        s

let private vfsParseOffsetLen (s: string) : (int64 * int64) option =
    if isNull s || s.Length = 0 then None
    else
        let mutable colon = -1
        let mutable i = 0
        while i < s.Length && colon < 0 do
            if s.[i] = ':' then colon <- i
            i <- i + 1
        if colon <= 0 || colon >= s.Length - 1 then None
        else
            let parsePart startIdx endIdx =
                let mutable v = 0L
                let mutable ok = endIdx > startIdx
                let mutable k = startIdx
                while ok && k < endIdx do
                    let c = int s.[k]
                    if c < 48 || c > 57 then ok <- false
                    else
                        let d = int64 (c - 48)
                        if v > (0x7FFFFFFFFFFFFFFFL - d) / 10L then ok <- false
                        else v <- v * 10L + d
                    k <- k + 1
                if ok then Some v else None
            match parsePart 0 colon, parsePart (colon + 1) s.Length with
            | Some off, Some len -> Some (off, len)
            | _ -> None

let private mapBlobErrToCapRpc (e: Blob.BlobError) : int =
    match e with
    | Blob.Revoked | Blob.Denied -> CapRpc.denied
    | Blob.InvalidArg | Blob.OutOfRange -> CapRpc.badType
    | Blob.NotFound -> CapRpc.unknown
    | Blob.BackendError | Blob.Corrupt -> CapRpc.closed

let rec private blobToCapRpc (blob: Blob.Blob) : CapRpc.Value =
    CapRpc.service "Blob/1" [|
        CapRpc.methodOf 2 "size" CapRpc.emptyKind CapRpc.wordKind (fun _ ->
            match Blob.size blob with
            | Blob.Ok sz -> CapRpc.Word sz
            | Blob.Err e -> CapRpc.Error (mapBlobErrToCapRpc e))
        CapRpc.methodOf 3 "stat" CapRpc.emptyKind CapRpc.textKind (fun _ ->
            match Blob.stat blob with
            | Blob.Ok s ->
                let ro = if s.ReadOnly then "1" else "0"
                CapRpc.Text (vfsInt64ToDec s.Size + "|" + s.DigestHex + "|" + s.ContentType + "|" + ro)
            | Blob.Err e -> CapRpc.Error (mapBlobErrToCapRpc e))
        CapRpc.methodOf 4 "digest" CapRpc.emptyKind CapRpc.textKind (fun _ ->
            match Blob.digest blob with
            | Blob.Ok d -> CapRpc.Text (d.Algorithm + ":" + d.Hex)
            | Blob.Err e -> CapRpc.Error (mapBlobErrToCapRpc e))
        CapRpc.methodOf 5 "read" CapRpc.textKind CapRpc.bytesKind (fun arg ->
            match arg with
            | CapRpc.Text spec ->
                match vfsParseOffsetLen spec with
                | None -> CapRpc.Error CapRpc.badType
                | Some (off, len64) ->
                    if len64 < 0L || len64 > int64 Blob.MaxRpcReadBytes then
                        CapRpc.Error CapRpc.badType
                    else
                        match Blob.read blob off (int len64) with
                        | Blob.Ok bytes ->
                            let fb = CapRpc.freezeBytes bytes
                            if fb = noFrozenBuf then CapRpc.Error CapRpc.exhausted
                            else CapRpc.Bytes fb
                        | Blob.Err e -> CapRpc.Error (mapBlobErrToCapRpc e)
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 6 "slice" CapRpc.textKind CapRpc.objectKind (fun arg ->
            match arg with
            | CapRpc.Text spec ->
                match vfsParseOffsetLen spec with
                | None -> CapRpc.Error CapRpc.badType
                | Some (off, len64) ->
                    match Blob.slice blob off len64 with
                    | Blob.Ok sub -> blobToCapRpc sub
                    | Blob.Err e -> CapRpc.Error (mapBlobErrToCapRpc e)
            | _ -> CapRpc.Error CapRpc.badType)
    |]
#else
let private blobToCapRpc (blob: Blob.Blob) : CapRpc.Value =
    Blob.capRpcService blob
#endif

/// Expose a VfsScope.Grant as a capability-scoped "Vfs/1" CapRpc service.
/// Methods:
///   2  "open"      (Tuple[Text path; Word rights] -> Word fd)
///   3  "read"      (Tuple[Word fd; Word offset; Word len] -> Bytes)
///   4  "write"     (Tuple[Word fd; Word offset; Bytes data] -> Word written)
///   5  "stat"      (Text path -> Record{ is_dir; size })
///   6  "close"     (Word fd -> Empty)
///   7  "unlink"    (Text path -> Empty)
///   8  "mkdir"     (Text path -> Empty)
///   9  "list"      (Text path -> List[Record{ name; is_dir; size }])
///   10 "revoke"    (Empty -> Empty)
///   11 "rename"    (Tuple[Text oldPath; Text newPath] -> Empty)
///   12 "truncate"  (Tuple[Word fd; Word newSize] -> Empty)
///   13 "open_blob" (Text path -> Object "Blob/1")
let capRpcService (grant: Grant) : CapRpc.Value =
    let fds = ResizeArray<RpcFdEntry>(16)
    let mutable nextFd = 1L
    let mutable localRevoked = false

    let closeAllFds () : unit =
        for i = 0 to fds.Count - 1 do
            let e = fds.[i]
            if e.Open then
                e.Open <- false
                e.Fd <- 0L
                e.Path <- ""
                e.Rights <- 0L

    let ensureLive () : bool =
        if localRevoked || not (isLive grant) then
            closeAllFds ()
            false
        else
            true

    let findFd (fd: int64) : int =
        if fd <= 0L then -1
        else
            let mutable i = 0
            let mutable found = -1
            while i < fds.Count && found < 0 do
                let e = fds.[i]
                if e.Open && e.Fd = fd then found <- i
                i <- i + 1
            found

    let openCount () : int =
        let mutable n = 0
        let mutable i = 0
        while i < fds.Count do
            if fds.[i].Open then n <- n + 1
            i <- i + 1
        n

    let allocFd (path: string) (rights: int64) : int64 =
        if openCount () >= maxRpcOpenFds then -1L
        else
            let fd = nextFd
            if nextFd < 0x7FFFFFFFFFFFFFFEL then
                nextFd <- nextFd + 1L
            let mutable freeIdx = -1
            let mutable i = 0
            while i < fds.Count && freeIdx < 0 do
                if not fds.[i].Open then freeIdx <- i
                i <- i + 1
            let entry = { Fd = fd; Path = path; Rights = rights; Open = true }
            if freeIdx >= 0 then fds.[freeIdx] <- entry
            else fds.Add entry
            fd

    let onDrop () : unit =
        localRevoked <- true
        closeAllFds ()

    CapRpc.serviceWithDrop "Vfs/1" onDrop [|
        CapRpc.methodOf 2 "open" CapRpc.tupleKind CapRpc.wordKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Tuple items when items.Length = 2 ->
                    match items.[0], items.[1] with
                    | CapRpc.Text path, CapRpc.Word rights ->
                        if rights <= 0L || (rights &&& (~~~(rightRead ||| rightWrite))) <> 0L then
                            CapRpc.Error CapRpc.badType
                        elif (rights &&& rightWrite) <> 0L && grantRights grant <> ReadWrite then
                            CapRpc.Error CapRpc.denied
                        else
                            match validatePath false path with
                            | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                            | Ok _ ->
                                if openCount () >= maxRpcOpenFds then
                                    CapRpc.Error CapRpc.exhausted
                                else
                                    let existsRes =
                                        match stat grant path with
                                        | Ok st ->
                                            if st.Kind = Dir then Err IsDirectory
                                            else Ok ()
                                        | Err NotFound ->
                                            if (rights &&& rightWrite) <> 0L then
                                                write grant path [||]
                                            else
                                                Err NotFound
                                        | Err e -> Err e
                                    match existsRes with
                                    | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                                    | Ok () ->
                                        let fd = allocFd path rights
                                        if fd <= 0L then CapRpc.Error CapRpc.exhausted
                                        else CapRpc.Word fd
                    | _ -> CapRpc.Error CapRpc.badType
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 3 "read" CapRpc.tupleKind CapRpc.bytesKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Tuple items when items.Length = 3 ->
                    match items.[0], items.[1], items.[2] with
                    | CapRpc.Word fd, CapRpc.Word offset, CapRpc.Word len64 ->
                        if fd <= 0L || offset < 0L || len64 < 0L || len64 > int64 maxRpcReadBytes then
                            CapRpc.Error CapRpc.badType
                        else
                            let slot = findFd fd
                            if slot < 0 then CapRpc.Error CapRpc.unknown
                            elif (fds.[slot].Rights &&& rightRead) = 0L then CapRpc.Error CapRpc.denied
                            else
                                match readRange grant fds.[slot].Path offset (int len64) with
                                | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                                | Ok data ->
                                    let fb = CapRpc.freezeBytes data
                                    if fb = noFrozenBuf then CapRpc.Error CapRpc.exhausted
                                    else CapRpc.Bytes fb
                    | _ -> CapRpc.Error CapRpc.badType
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 4 "write" CapRpc.tupleKind CapRpc.wordKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Tuple items when items.Length = 3 ->
                    match items.[0], items.[1], items.[2] with
                    | CapRpc.Word fd, CapRpc.Word offset, CapRpc.Bytes fb ->
                        if fd <= 0L || offset < 0L then
                            CapRpc.Error CapRpc.badType
                        else
                            let slot = findFd fd
                            if slot < 0 then CapRpc.Error CapRpc.unknown
                            elif (fds.[slot].Rights &&& rightWrite) = 0L then CapRpc.Error CapRpc.denied
                            else
                                match CapRpc.frozenToBytes fb with
                                | None -> CapRpc.Error CapRpc.badType
                                | Some payload when payload.Length > maxRpcWriteBytes ->
                                    CapRpc.Error CapRpc.badType
                                | Some payload when offset > 0x7FFFFFFFFFFFFFFFL - int64 payload.Length ->
                                    CapRpc.Error CapRpc.exhausted
                                | Some payload ->
                                    match writeRange grant fds.[slot].Path offset payload with
                                    | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                                    | Ok written -> CapRpc.Word (int64 written)
                    | _ -> CapRpc.Error CapRpc.badType
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 5 "stat" CapRpc.textKind CapRpc.recordKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Text path ->
                    match stat grant path with
                    | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                    | Ok st ->
                        CapRpc.Record [|
                            ("is_dir", CapRpc.Bool (st.Kind = Dir))
                            ("size", CapRpc.Word st.Size)
                        |]
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 6 "close" CapRpc.wordKind CapRpc.emptyKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Word fd ->
                    if fd <= 0L then CapRpc.Error CapRpc.badType
                    else
                        let slot = findFd fd
                        if slot < 0 then CapRpc.Error CapRpc.unknown
                        else
                            let e = fds.[slot]
                            e.Open <- false
                            e.Fd <- 0L
                            e.Path <- ""
                            e.Rights <- 0L
                            CapRpc.Empty
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 7 "unlink" CapRpc.textKind CapRpc.emptyKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Text path ->
                    match delete grant path with
                    | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                    | Ok () -> CapRpc.Empty
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 8 "mkdir" CapRpc.textKind CapRpc.emptyKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Text path ->
                    match mkdir grant path with
                    | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                    | Ok () -> CapRpc.Empty
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 9 "list" CapRpc.textKind CapRpc.listKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Text path ->
                    match list grant path with
                    | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                    | Ok entries ->
                        let out = Array.zeroCreate<CapRpc.Value> entries.Length
                        let mutable i = 0
                        while i < entries.Length do
                            let e = entries.[i]
                            out.[i] <- CapRpc.Record [|
                                ("name", CapRpc.Text e.Name)
                                ("is_dir", CapRpc.Bool (e.Kind = Dir))
                                ("size", CapRpc.Word e.Size)
                            |]
                            i <- i + 1
                        CapRpc.List out
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 10 "revoke" CapRpc.emptyKind CapRpc.emptyKind (fun _ ->
            localRevoked <- true
            closeAllFds ()
            revoke grant
            CapRpc.Empty)

        CapRpc.methodOf 11 "rename" CapRpc.tupleKind CapRpc.emptyKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Tuple items when items.Length = 2 ->
                    match items.[0], items.[1] with
                    | CapRpc.Text oldPath, CapRpc.Text newPath ->
                        match rename grant oldPath newPath with
                        | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                        | Ok () ->
                            for i = 0 to fds.Count - 1 do
                                let fd = fds.[i]
                                if fd.Open && fd.Path = oldPath then fd.Path <- newPath
                            CapRpc.Empty
                    | _ -> CapRpc.Error CapRpc.badType
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 12 "truncate" CapRpc.tupleKind CapRpc.emptyKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Tuple items when items.Length = 2 ->
                    match items.[0], items.[1] with
                    | CapRpc.Word fd, CapRpc.Word newSize ->
                        if fd <= 0L || newSize < 0L then CapRpc.Error CapRpc.badType
                        else
                            let slot = findFd fd
                            if slot < 0 then CapRpc.Error CapRpc.unknown
                            elif (fds.[slot].Rights &&& rightWrite) = 0L then CapRpc.Error CapRpc.denied
                            else
                                match truncate grant fds.[slot].Path newSize with
                                | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                                | Ok () -> CapRpc.Empty
                    | _ -> CapRpc.Error CapRpc.badType
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 13 "open_blob" CapRpc.textKind CapRpc.objectKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Text path ->
                    match openReadBlob grant path with
                    | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                    | Ok blob -> blobToCapRpc blob
                | _ -> CapRpc.Error CapRpc.badType)
    |]
#endif
