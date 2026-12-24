module DinahCmsHost

// ============================================================================
// Dinah CMS Native Host Adapter for rbt-os (over DinahShell)
//
// Wires the minimal capability world required by user/dinah/cms/rbt_cms.dinah:
//   - "net"     -> NetText/1  (backed by NetCap.NetBackend / NetEndpoint)
//   - "content" -> ContentStore/1 (read-only view over VfsScope / Packages /
//                  packed read-only bundle)
//   - "log"     -> Log/1      (structured line logger)
//
// Triggered on rbt-os via fw_cfg opt/fsc/dinah-cms=1.
// Zero ambient authority: the Dinah unit never sees raw descriptors,
// filesystem roots, or kernel pointers.
// ============================================================================

open DinahShell

type ContentEntry = {
    Kind: char // 'P' = post markdown, 'M' = media asset
    Path: string
    Data: byte[]
}

type ContentStore = {
    ListPosts: unit -> string[]
    ReadPost: string -> string option
    ReadMedia: string -> byte[] option
    StatMedia: string -> int option
}

#if HOST_TEST
let private utf8ToBytes (s: string) = System.Text.Encoding.UTF8.GetBytes s
let private utf8FromBytes (data: byte[]) = System.Text.Encoding.UTF8.GetString data
let private hostLog (s: string) = printfn "[DINAH-CMS] %s" s
let bootRequested () = false
#else
let private utf8ToBytes (s: string) =
    let n = int (strByteLen s)
    let out = Array.zeroCreate<byte> n
    for i = 0 to n - 1 do out.[i] <- byte (strByteAt s i)
    out
let private utf8FromBytes (data: byte[]) =
    let len = data.Length
    if len <= 0 then ""
    else
        let h = bufAllocPrivate (len * 1<bytes>)
        if h = 0 then ""
        else
            let p = bufAtPtr h 0 len
            for i = 0 to len - 1 do kWr8 p (i * 1<bytes>) (int data.[i])
            let s = strFromBytes p (len * 1<bytes>)
            bufRelease h
            s
let private hostLog (s: string) =
    putS "[DINAH-CMS] "
    putS s
    nl ()
let bootRequested () =
    let key = fwcfgFind "opt/fsc/dinah-cms"
    if key = 0 then false
    else
        fwcfgSel key
        fwcfgByte () = int '1'
#endif

// ============================================================================
// Read-only bundle loader (matches user/dinah/cms/build.sh format)
//   Header: "RDCMS001" (8B) + entryCount (u32le)
//   Entry:  kind (1B: 'P'/'M') + pathLen (u16le) + path + dataLen (u32le) + data
// ============================================================================

let private readU16Le (buf: byte[]) (off: int) =
    int buf.[off] ||| (int buf.[off + 1] <<< 8)

let private readU32Le (buf: byte[]) (off: int) =
    int buf.[off]
    ||| (int buf.[off + 1] <<< 8)
    ||| (int buf.[off + 2] <<< 16)
    ||| (int buf.[off + 3] <<< 24)

let loadContentBundle (raw: byte[]) : ContentStore option =
    if raw.Length < 12 then None
    elif raw.[0] <> byte 'R' || raw.[1] <> byte 'D' || raw.[2] <> byte 'C' || raw.[3] <> byte 'M'
         || raw.[4] <> byte 'S' || raw.[5] <> byte '0' || raw.[6] <> byte '0' || raw.[7] <> byte '1' then
        None
    else
        let count = readU32Le raw 8
        let mutable off = 12
        let mutable ok = count >= 0 && count <= 1024
        let entries = ResizeArray<ContentEntry>()
        let mutable i = 0
        while ok && i < count do
            if off + 7 > raw.Length then ok <- false
            else
                let kind = char raw.[off]
                let pathLen = readU16Le raw (off + 1)
                off <- off + 3
                if off + pathLen + 4 > raw.Length then ok <- false
                else
                    let pathBuf = Array.zeroCreate<byte> pathLen
                    for j = 0 to pathLen - 1 do pathBuf.[j] <- raw.[off + j]
                    let path = utf8FromBytes pathBuf
                    off <- off + pathLen
                    let dataLen = readU32Le raw off
                    off <- off + 4
                    if dataLen < 0 || off + dataLen > raw.Length then ok <- false
                    else
                        let data = Array.zeroCreate<byte> dataLen
                        for j = 0 to dataLen - 1 do data.[j] <- raw.[off + j]
                        off <- off + dataLen
                        if kind = 'P' || kind = 'M' then
                            entries.Add { Kind = kind; Path = path; Data = data }
                        else
                            ok <- false
            i <- i + 1
        if not ok then None
        else
            let find kind path =
                let mutable idx = 0
                let mutable found : byte[] option = None
                while idx < entries.Count && found.IsNone do
                    let e = entries.[idx]
                    if e.Kind = kind && e.Path = path then found <- Some e.Data
                    idx <- idx + 1
                found
            Some {
                ListPosts = fun () ->
                    let names = ResizeArray<string>()
                    for e in entries do
                        if e.Kind = 'P' then names.Add e.Path
                    names.ToArray ()
                ReadPost = fun slug ->
                    match find 'P' slug with
                    | Some bytes -> Some (utf8FromBytes bytes)
                    | None -> None
                ReadMedia = fun relPath -> find 'M' relPath
                StatMedia = fun relPath ->
                    match find 'M' relPath with
                    | Some bytes -> Some bytes.Length
                    | None -> None
            }

// Strict relative path check enforced at host boundary as defense in depth.
let private isSafeRelPath (p: string) =
    if p.Length = 0 || p.[0] = '/' || p.[p.Length - 1] = '/' then false
    else
        let mutable ok = true
        let mutable start = 0
        for i = 0 to p.Length do
            let atEnd = i = p.Length
            let ch = if atEnd then '/' else p.[i]
            if not atEnd && (ch = '\\' || ch = ':' || int ch < 32 || int ch = 127) then
                ok <- false
            if ch = '/' then
                let segLen = i - start
                if segLen = 0 then ok <- false
                elif segLen = 1 && p.[start] = '.' then ok <- false
                elif segLen = 2 && p.[start] = '.' && p.[start + 1] = '.' then ok <- false
                start <- i + 1
        ok

let contentService (store: ContentStore) : Value =
    service "ContentStore/1" [|
        methodOf 2 "listPosts" emptyKind textKind (fun _ ->
            let posts = store.ListPosts ()
            let mutable joined = ""
            for i = 0 to posts.Length - 1 do
                if i > 0 then joined <- joined + "\n"
                joined <- joined + posts.[i]
            Text joined)
        methodOf 3 "readPost" textKind textKind (fun arg ->
            match arg with
            | Text slug when isSafeRelPath slug ->
                match store.ReadPost slug with
                | Some md -> Text md
                | None -> Err errUnknown
            | Text _ -> Err errDenied
            | _ -> Err errBadType)
        methodOf 4 "readMedia" textKind bytesKind (fun arg ->
            match arg with
            | Text rel when isSafeRelPath rel ->
                match store.ReadMedia rel with
                | Some data -> Bytes data
                | None -> Err errUnknown
            | Text _ -> Err errDenied
            | _ -> Err errBadType)
        methodOf 5 "statMedia" textKind wordKind (fun arg ->
            match arg with
            | Text rel when isSafeRelPath rel ->
                match store.StatMedia rel with
                | Some size -> Word (int64 size)
                | None -> Err errUnknown
            | Text _ -> Err errDenied
            | _ -> Err errBadType)
    |]

let logService (writeLine: string -> unit) : Value =
    service "Log/1" [|
        methodOf 2 "write" textKind wordKind (fun arg ->
            match arg with
            | Text msg ->
                writeLine msg
                Word 0L
            | _ -> Err errBadType)
    |]

#if !HOST_TEST
// Wrap a read-only VfsScope.BackingStore as ContentStore.
let storeOfVfs (vfs: VfsScope.BackingStore) : ContentStore =
    let splitPath (p: string) = p.Split([| '/' |])
    {
        ListPosts = fun () ->
            match vfs.List [| "posts" |] with
            | VfsScope.Ok entries ->
                let names = ResizeArray<string>()
                for e in entries do
                    if e.Kind = VfsScope.File then
                        if e.Name.EndsWith ".md" then
                            names.Add (e.Name.Substring(0, e.Name.Length - 3))
                        else
                            names.Add e.Name
                names.ToArray ()
            | VfsScope.Err _ -> [||]
        ReadPost = fun slug ->
            if not (isSafeRelPath slug) then None
            else
                match vfs.ReadFile [| "posts"; slug + ".md" |] with
                | VfsScope.Ok data -> Some (utf8FromBytes data)
                | VfsScope.Err _ ->
                    match vfs.ReadFile [| "posts"; slug |] with
                    | VfsScope.Ok data -> Some (utf8FromBytes data)
                    | VfsScope.Err _ -> None
        ReadMedia = fun relPath ->
            if not (isSafeRelPath relPath) then None
            else
                let parts = splitPath ("media/" + relPath)
                match vfs.ReadFile parts with
                | VfsScope.Ok data -> Some data
                | VfsScope.Err _ -> None
        StatMedia = fun relPath ->
            if not (isSafeRelPath relPath) then None
            else
                let parts = splitPath ("media/" + relPath)
                match vfs.Stat parts with
                | VfsScope.Ok st when st.Kind = VfsScope.File -> Some (int st.Size)
                | _ -> None
    }
#endif

let private connService (backend: NetCap.NetBackend) (sockId: int64) : Value =
    let mutable closed = false
    let closeSock () =
        if not closed then
            closed <- true
            backend.TcpClose sockId
    service "Conn/1" [|
        methodOf 2 "recv" wordKind bytesKind (fun arg ->
            if closed then Err errClosed
            else
                match arg with
                | Word maxLen when maxLen >= 0L && maxLen <= int64 NetCap.maxRecvBytes ->
                    match backend.TcpRecv sockId (int maxLen) with
                    | NetCap.Ok (Some data) -> Bytes data
                    | NetCap.Ok None -> Bytes [||]
                    | NetCap.Err code -> Err (int64 code)
                | _ -> Err errBadType)
        methodOf 3 "send" bytesKind wordKind (fun arg ->
            if closed then Err errClosed
            else
                match arg with
                | Bytes data ->
                    match backend.TcpSend sockId data with
                    | NetCap.Ok n -> Word (int64 n)
                    | NetCap.Err code -> Err (int64 code)
                | _ -> Err errBadType)
        methodOf 4 "close" emptyKind wordKind (fun _ ->
            closeSock ()
            Word 0L)
    |]

let private listenerService (backend: NetCap.NetBackend) (listenId: int64) : Value =
    let mutable closed = false
    let closeListener () =
        if not closed then
            closed <- true
            backend.TcpClose listenId
    service "Listener/1" [|
        methodOf 2 "accept" emptyKind objectKind (fun _ ->
            if closed then Err errClosed
            else
                match backend.TcpAccept listenId with
                | NetCap.Ok (Some accepted) -> connService backend accepted.Handle
                | NetCap.Ok None -> Err errUnknown
                | NetCap.Err code -> Err (int64 code))
        methodOf 3 "close" emptyKind wordKind (fun _ ->
            closeListener ()
            Word 0L)
    |]

let netTextService (backend: NetCap.NetBackend) : Value =
    service "NetText/1" [|
        methodOf 2 "listen" wordKind objectKind (fun arg ->
            match arg with
            | Word port when port >= 1L && port <= 65535L ->
                match backend.TcpListen (int port) with
                | NetCap.Ok id -> listenerService backend id
                | NetCap.Err code -> Err (int64 code)
            | _ -> Err errBadType)
    |]

let buildEnvironment (backend: NetCap.NetBackend) (store: ContentStore) (writeLine: string -> unit) : Value =
    let netCap = netTextService backend
    let contentCap = contentService store
    let logCap = logService writeLine
    environment [| "net"; "content"; "log" |] (fun name ->
        if name = "net" then netCap
        elif name = "content" then contentCap
        elif name = "log" then logCap
        else Err errDenied)

let bootProbe () : bool =
    let store : ContentStore = {
        ListPosts = fun () -> [| "hello-rbt-os" |]
        ReadPost = fun slug ->
            if slug = "hello-rbt-os" then Some "---\ntitle: Hi\ndate: 2026-12-01\n---\nHello"
            else None
        ReadMedia = fun rel ->
            if rel = "badge.svg" then Some (utf8ToBytes "<svg/>")
            else None
        StatMedia = fun rel ->
            if rel = "badge.svg" then Some 6 else None
    }
    let mutable logged = 0
    let fakeNet : NetCap.NetBackend = {
        TcpListen = fun _ -> NetCap.Ok 1L
        TcpAccept = fun _ -> NetCap.Ok None
        TcpRecv = fun _ _ -> NetCap.Ok None
        TcpSend = fun _ d -> NetCap.Ok d.Length
        TcpClose = fun _ -> ()
        TcpPoll = fun _ _ -> 0
        Status = fun () -> NetCap.Ok { LocalIp = 0u; GatewayIp = 0u; Configured = false; LinkMbps = 0 }
        CloseAll = fun () -> ()
    }
    let env = buildEnvironment fakeNet store (fun _ -> logged <- logged + 1)
    let buf, scratch = createArrayScratch ()
    let session = createSession scratch env
    let inlineText (s: string) =
        let raw = utf8ToBytes s
        scratch.WriteSlice 0 raw 0 raw.Length |> ignore
        int64 raw.Length
    let struct (contentH, cRc) = session.Call 0L (3L ||| flagText) (inlineText "content")
    let struct (len, lRc) = session.Call contentH (5L ||| flagText) (inlineText "badge.svg")
    let struct (_, travRc) = session.Call contentH (4L ||| flagText) (inlineText "../secret")
    session.Call contentH 1L 0L |> ignore
    let struct (logH, lgRc) = session.Call 0L (3L ||| flagText) (inlineText "log")
    session.Call logH (2L ||| flagText) (inlineText "probe") |> ignore
    session.Call logH 1L 0L |> ignore
    let ok =
        buf.Length > 0 && cRc = errOk && lRc = errOk && len = 6L &&
        travRc = errDenied && lgRc = errOk && logged = 1 &&
        session.LiveCount () = 0
    if ok then hostLog "probe PASS" else hostLog "probe FAIL"
    ok
