module VolumeStore

open VfsScope

// ============================================================================
// Single-owner trusted VFS connection. Only the scoped service sees this
// mount; its clients receive leases, never rings or inode numbers.
// ============================================================================
let volumeProvider (volume: RootVolume.Volume) : Provider =
    let struct (fsReqRing, fsRespRing) = RootVolume.connectionRings volume
    let call msg = vfsCall fsReqRing fsRespRing msg

    let copyName m off (name: string) n =
        strCopyBytes name (kAdd (msgPayloadK m) (off * 1<bytes>)) (n * 1<bytes>) |> ignore

    let resolvePrefix (segs: string[]) count =
        if count = 0 then 1
        else
            let mutable len = count - 1
            for i = 0 to count - 1 do len <- len + int (strByteLen segs.[i])
            let m = msgAlloc (12 + len)
            if m = 0 then -1
            else
                msgWriteI32 m 0 1 // VFS_LOOKUP
                msgWriteI32 m 4 0
                msgWriteI32 m 8 len
                let mutable pos = 12
                for i = 0 to count - 1 do
                    if i > 0 then
                        kWr8 (msgPayloadK m) (pos * 1<bytes>) 47
                        pos <- pos + 1
                    let n = int (strByteLen segs.[i])
                    copyName m pos segs.[i] n
                    pos <- pos + n
                let r = call m
                if r <= 0 then -1
                else
                    let ino = if msgReadI32 r 0 = 1 then msgReadI32 r 4 else 0
                    msgRelease r
                    ino

    let resolve (segs: string[]) = resolvePrefix segs segs.Length
    let parentOf (segs: string[]) = resolvePrefix segs (segs.Length - 1)

    let statIno ino : ScopeResult<Stat> =
        let m = msgAlloc 12
        if m = 0 then Err BackendError
        else
            msgWriteI32 m 0 7 // VFS_STAT
            msgWriteI32 m 4 0
            msgWriteI32 m 8 ino
            let r = call m
            if r <= 0 then Err BackendError
            else
                let st = msgReadI32 r 0
                let typ = if st = 1 then msgReadI32 r 4 else 0
                let sz = if st = 1 && msgSize r >= 16 then kRd64 (msgPayloadK r) 8<bytes> else -1L
                msgRelease r
                if st <> 1 then Err NotFound
                elif sz < 0L then Err BackendError
                elif typ = jfsTypeDir then Ok { Kind = Dir; Size = sz }
                elif typ = jfsTypeFile then Ok { Kind = File; Size = sz }
                else Err BackendError

    let statPath (segs: string[]) =
        let ino = resolve segs
        if ino < 0 then Err BackendError
        elif ino = 0 then Err NotFound
        else statIno ino

    let listPath (segs: string[]) : ScopeResult<DirEntry[]> =
        let dirIno = resolve segs
        if dirIno <= 0 then Err NotFound
        else
            match statIno dirIno with
            | Err e -> Err e
            | Ok s when s.Kind <> Dir -> Err NotDirectory
            | Ok _ ->
                let entries = ResizeArray<DirEntry>()
                let mutable cookie = 0
                let mutable more = true
                let mutable ok = true
                while more && ok do
                    let m = msgAlloc 16
                    if m = 0 then ok <- false
                    else
                        msgWriteI32 m 0 6 // VFS_LIST
                        msgWriteI32 m 4 0
                        msgWriteI32 m 8 dirIno
                        msgWriteI32 m 12 cookie
                        let r = call m
                        if r <= 0 then ok <- false
                        else
                            if msgSize r < 12 || msgReadI32 r 0 <> 1 then ok <- false
                            else
                                let count = msgReadI32 r 4
                                let next = msgReadI32 r 8
                                more <- next <> 0
                                ok <- count >= 0 && count <= (msgSize r - 12) / 264 && (not more || next <> cookie)
                                cookie <- next
                                let mutable i = 0
                                while ok && i < count do
                                    let p = kAdd (msgPayloadK r) ((12 + i * 264) * 1<bytes>)
                                    let ino = kRd32 p 0<bytes>
                                    let typ = kRd16 p 4<bytes>
                                    let n = kRd16 p 6<bytes>
                                    if n <= 0 || n > maxSegmentLen then ok <- false
                                    else
                                        let name = strFromBytes (kAdd p 8<bytes>) (n * 1<bytes>)
                                        if name <> "." && name <> ".." then
                                            if typ = jfsTypeDir then entries.Add { Name = name; Kind = Dir; Size = 0L }
                                            elif typ <> jfsTypeFile then ok <- false
                                            else
                                                match statIno ino with
                                                | Ok cs when cs.Kind = File -> entries.Add { Name = name; Kind = File; Size = cs.Size }
                                                | _ -> ok <- false
                                    i <- i + 1
                            msgRelease r
                if ok then Ok (entries.ToArray()) else Err BackendError

    // Keep only one transfer grant at a time, irrespective of file size.
    let readWindow ino (offset: int64) want =
        let data = Array.zeroCreate<byte> want
        let mutable pos = 0
        let mutable ok = true
        ringSetReader fsRespRing
        while ok && pos < want do
            let n = min 65536 (want - pos)
            let m = msgAlloc 24
            if m = 0 then ok <- false
            else
                vfsRangeHeader m 2 0 ino (offset + int64 pos) (n ||| FS_HANDLE_MODE)
                let r = call m
                if r <= 0 then ok <- false
                else
                    let success = msgSize r >= 12 && msgReadI32 r 0 = 1
                    let got = if success then msgReadI32 r 4 else 0
                    let h = if success then msgReadI32 r 8 else 0
                    msgRelease r
                    if h = 0 || bufTakeFrom h (ringReaderSerial fsReqRing) <> 1 then ok <- false
                    else
                        ok <- got > 0 && got <= n && got <= bufLen h
                        let mutable off = 0
                        while ok && off < got do
                            let span = min (got - off) (bufSpan h off)
                            if span <= 0 then ok <- false
                            else
                                let src = bufAtPtr h off span
                                for j = 0 to span - 1 do
                                    data.[pos + off + j] <- byte (kRd8 src (j * 1<bytes>))
                                off <- off + span
                        bufRelease h
                        pos <- pos + off
        if ok then Ok data else Err BackendError

    let readPath (segs: string[]) offset len =
        let ino = resolve segs
        if ino <= 0 then Err NotFound
        else
            match statIno ino with
            | Err e -> Err e
            | Ok s when s.Kind = Dir -> Err IsDirectory
            | Ok s when offset > s.Size -> Err BackendError
            | Ok s ->
                let want = if len < 0 then s.Size else min (int64 len) (s.Size - offset)
                if want > int64 jfsPutLimit then Err BackendError
                else readWindow ino offset (int want)

    // Both PUT_AT and positional writes transfer an exclusive grant.
    let sendData m handleOffset (data: byte[]) start len =
        if m = 0 then Err BackendError
        else
            let h = bufAlloc (max 1 len)
            if h = 0 then
                msgRelease m
                Err BackendError
            else
                if len = data.Length && bufIsContig h = 1 then Rt.bytesCopyIn data (bufAddrPtr h)
                else
                    let mutable off = 0
                    while off < len do
                        let span = min (len - off) (bufSpan h off)
                        let dst = bufAtPtr h off span
                        for i = 0 to span - 1 do kWr8 dst (i * 1<bytes>) (int data.[start + off + i])
                        off <- off + span
                bufSetLen h len
                msgWriteI32 m handleOffset h
                let rangeWrite = msgReadI32 m 0 = 3
                if fsTrySendBufMsg fsReqRing m h <> 1 then
                    bufRelease h
                    msgRelease m
                    Err BackendError
                else
                    let r = sync (Recv fsRespRing) 0
                    if r <= 0 then Err BackendError
                    else
                        let written =
                            if msgReadI32 r 0 <> 1 then -1
                            elif rangeWrite then msgReadI32 r 4
                            else len
                        msgRelease r
                        if written < 0 || written > len then Err BackendError else Ok written

    let writePath (segs: string[]) (data: byte[]) : ScopeResult<unit> =
        if data.Length > jfsPutLimit then Err BackendError
        else
            let dirIno = parentOf segs
            if dirIno <= 0 then Err NotFound
            else
                let name = segs.[segs.Length - 1]
                let n = int (strByteLen name)
                let m = msgAlloc (20 + n)
                if m <> 0 then
                    msgWriteI32 m 0 FS_PUT_AT
                    msgWriteI32 m 4 0
                    msgWriteI32 m 8 dirIno
                    msgWriteI32 m 12 n
                    copyName m 20 name n
                match sendData m 16 data 0 data.Length with
                | Ok _ -> Ok ()
                | Err e -> Err e

    let deletePath (segs: string[]) : ScopeResult<unit> =
        if segs.Length = 0 then Err InvalidPath
        else
            let name = segs.[segs.Length - 1]
            let dirIno = parentOf segs
            if dirIno <= 0 then Err NotFound
            else
                let targetIno = resolve segs
                if targetIno <= 0 then Err NotFound
                else
                    match statIno targetIno with
                    | Err e -> Err e
                    | Ok s ->
                        let op = if s.Kind = Dir then 8 else 5 // VFS_RMDIR / VFS_DELETE
                        let n = int (strByteLen name)
                        let m = msgAlloc (16 + n)
                        if m = 0 then Err BackendError
                        else
                            msgWriteI32 m 0 op
                            msgWriteI32 m 4 0
                            msgWriteI32 m 8 dirIno
                            msgWriteI32 m 12 n
                            copyName m 16 name n
                            let r = call m
                            if r <= 0 then Err BackendError
                            else
                                let ok = msgReadI32 r 0 = 1
                                msgRelease r
                                if ok then Ok ()
                                elif s.Kind = Dir then Err NotEmpty
                                else Err BackendError

    let mkdirPath (segs: string[]) : ScopeResult<unit> =
        if segs.Length = 0 then Err AlreadyExists
        else
            let name = segs.[segs.Length - 1]
            let dirIno = parentOf segs
            if dirIno <= 0 then Err NotFound
            else
                let n = int (strByteLen name)
                let m = msgAlloc (20 + n)
                if m = 0 then Err BackendError
                else
                    msgWriteI32 m 0 4 // VFS_CREATE
                    msgWriteI32 m 4 0
                    msgWriteI32 m 8 dirIno
                    msgWriteI32 m 12 n
                    msgWriteI32 m 16 VFS_TYPE_DIR
                    copyName m 20 name n
                    let r = call m
                    if r <= 0 then Err BackendError
                    else
                        let ok = msgReadI32 r 0 = 1
                        msgRelease r
                        if ok then Ok () else Err BackendError

    let status m =
        let r = call m
        if r <= 0 then Err BackendError
        else
            let ok = msgReadI32 r 0 = 1
            msgRelease r
            if ok then Ok () else Err BackendError

    let renamePath replace (src: string[]) (dst: string[]) =
        let oldDir = parentOf src
        let newDir = parentOf dst
        if oldDir <= 0 || newDir <= 0 then Err NotFound
        else
            let oldName = src.[src.Length - 1]
            let newName = dst.[dst.Length - 1]
            let a = int (strByteLen oldName)
            let b = int (strByteLen newName)
            let m = msgAlloc (28 + a + b)
            if m = 0 then Err BackendError
            else
                msgWriteI32 m 0 FS_RENAME
                msgWriteI32 m 4 0
                msgWriteI32 m 8 oldDir
                msgWriteI32 m 12 newDir
                msgWriteI32 m 16 a
                msgWriteI32 m 20 b
                msgWriteI32 m 24 replace
                copyName m 28 oldName a
                copyName m (28 + a) newName b
                status m

    let truncatePath segs size =
        let ino = resolve segs
        if ino <= 0 then Err NotFound
        else
            let m = msgAlloc 20
            if m = 0 then Err BackendError
            else
                msgWriteI32 m 0 FS_TRUNCATE
                msgWriteI32 m 4 0
                msgWriteI32 m 8 ino
                kWr64 (msgPayloadK m) 12<bytes> size
                status m

    let writeAt segs offset (data: byte[]) =
        let ino = resolve segs
        if ino <= 0 then Err NotFound
        else
            let mutable written = 0
            let mutable more = true
            while more && written < data.Length do
                let n = min 65536 (data.Length - written)
                let m = msgAlloc 28
                if m <> 0 then vfsRangeHeader m 3 0 ino (offset + int64 written) (n ||| FS_HANDLE_MODE)
                match sendData m 24 data written n with
                | Err _ -> more <- false
                | Ok k ->
                    written <- written + k
                    more <- k = n
            if written = 0 then Err BackendError else Ok written

    let store =
        { Stat = statPath
          List = listPath
          ReadFile = (fun segs -> readPath segs 0L -1)
          WriteFile = writePath
          Delete = deletePath
          Mkdir = mkdirPath }
    createDurableProvider store (renamePath 0) truncatePath readPath writeAt (renamePath 1) (fun () -> RootVolume.flush volume)
