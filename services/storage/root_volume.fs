module RootVolume

// Kept by the boot composer and its trusted storage services. Never publish
// the connection, partition number or an inode to an application.
[<Struct>]
type Volume = private { Request: int; Reply: int }

let private connection req reply =
    if req = 0 || reply = 0 then None
    else Some { Request = req; Reply = reply }

// Called once from a scheduled boot process, after storageInitOutWired.
let mount () : Volume option =
    if not rootEnvEnabled || bdevCount = 0 then None
    else
        let limit = deadlineInMs 10000L<ms>
        if not (partWaitScan limit) then None
        else
            cpuMfence ()
            let pi = partFind PART_ROOT_JFS 0
            if pi < 0 || partFind PART_ROOT_JFS 1 >= 0 || partWritable pi <> 1 then None
            else
                let struct (req, reply) = storageOpenJfs pi
                connection req reply

// A connection is single-client. Fork before passing it to another process;
// the recipient registers its own reply reader when it asks for a buffer.
let fork (volume: Volume) : Volume option =
    let struct (req, reply) = vfsConnect volume.Request volume.Reply
    connection req reply

// Trusted scoped-provider adapter only; the Grant never contains raw rings.
let connectionRings (volume: Volume) = struct (volume.Request, volume.Reply)

let flush (volume: Volume) = vfsFlush (vfsCall volume.Request volume.Reply)

let private nameLength (name: string) =
    let n = int (strByteLen name)
    let mutable valid = n > 0 && n <= 255 && name <> "." && name <> ".."
    let mutable i = 0
    while valid && i < n do
        let c = strByteAt name i
        valid <- c >= 32 && c < 127 && c <> 47
        i <- i + 1
    if valid then n else 0

// None means absent, never a failed read: a service may create its defaults
// only on proven absence. In particular, don't reset a persisted grant list
// to its first-boot policy on an I/O error.
// On success the caller owns one buffer reference. Larger resources need
// not be materialized in the installer's managed heap.
let readBuffer (volume: Volume) (name: string) : int option =
    let n = nameLength name
    if n = 0 then failwith "root: invalid name"
    let m = msgAlloc (12 + n)
    if m = 0 then failwith "root: no read request"
    ringSetReader volume.Reply
    msgWriteI32 m 0 FS_GET
    msgWriteI32 m 4 0
    msgWriteI32 m 8 n
    vfsCopyIn m 12 name n
    let r = vfsCall volume.Request volume.Reply m
    if r <= 0 then failwith "root: no read reply"
    let status = msgReadI32 r 0
    let h = if status = 1 then msgReadI32 r 8 else 0
    msgRelease r
    if status = FS_ABSENT then None
    elif h = 0 || bufTakeFrom h (ringReaderSerial volume.Request) <> 1 then failwith "root: file read failed"
    else Some h

let read (volume: Volume) (name: string) : byte[] option =
    match readBuffer volume name with
    | None -> None
    | Some h ->
        let data = bufFreeze h
        if data = noFrozenBuf then
            bufRelease h
            failwith "root: file ownership"
        else
            let bytes = bufFrozenBytes data (bufFrozenLength data)
            bufFrozenRelease data
            match bytes with
            | Some _ -> bytes
            | None -> failwith "root: file copy failed"

// Consumes the caller's exclusive, transferable buffer even on failure.
let private put volume name n h =
    let m = if n = 0 || bufLen h > jfsPutLimit then 0 else msgAlloc (16 + n)
    if m = 0 then
        bufRelease h
        false
    else
        msgWriteI32 m 0 FS_PUT
        msgWriteI32 m 4 0
        msgWriteI32 m 8 n
        msgWriteI32 m 12 h
        vfsCopyIn m 16 name n
        if fsTrySendBufMsg volume.Request m h <> 1 then
            bufRelease h
            msgRelease m
            false
        else
            let r = sync (Recv volume.Reply) 0
            if r <= 0 then false
            else
                let ok = msgReadI32 r 0 = 1
                msgRelease r
                ok

let writeBuffer (volume: Volume) (name: string) (h: int) =
    h <> 0 && put volume name (nameLength name) h

let write (volume: Volume) (name: string) (bytes: byte[]) : bool =
    let n = nameLength name
    let len = bytes.Length
    if n = 0 || len > jfsPutLimit then false
    else
        let h = bufAlloc len
        if h = 0 then false
        else
            if bufIsContig h = 1 then Rt.bytesCopyIn bytes (bufAddrPtr h)
            else
                let mutable off = 0
                while off < len do
                    let span = min (len - off) (bufSpan h off)
                    let dst = bufAtPtr h off span
                    for i = 0 to span - 1 do kWr8 dst (i * 1<bytes>) (int bytes.[off + i])
                    off <- off + span
            put volume name n h

// Only the trusted boot provider calls this, before opening any application
// routes. Publish the exact bytes checked by the loader; never accept a
// package or a target name from a client.
let installResource volume validate =
    match readBuffer volume "Composit.rbo.new" with
    | None -> false
    | Some h ->
        if validate h then writeBuffer volume "Composit.rbo" h
        else
            bufRelease h
            false
