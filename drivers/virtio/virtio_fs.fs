module VirtioFs

// ============================================================================
// Guest-Side VirtIO 1.2 File System Driver (PCI 0x1AF4:0x105A, Device ID 26)
// OASIS VirtIO 1.2 §5.11 (File System Device) + FUSE 7.31 Wire Protocol.
//
// Virtqueues:
//   - hiprio   (0): FUSE_FORGET (non-blocking lookup refcount release)
//   - requestq (1): FUSE_INIT, FUSE_LOOKUP, FUSE_GETATTR, FUSE_OPEN,
//                   FUSE_OPENDIR, FUSE_CREATE, FUSE_MKDIR, FUSE_UNLINK,
//                   FUSE_RMDIR, FUSE_READ, FUSE_WRITE, FUSE_READDIR,
//                   FUSE_RELEASE, FUSE_RELEASEDIR, plus optional DAX SHM
//                   FUSE_SETUPMAPPING / FUSE_REMOVEMAPPING!
//
// Architecture compliance (os/ARCHITECTURE.md):
//   - Zero ambient authority: receives an explicit attenuated VirtioTransport.
//   - Zero globals, zero [<NoAlloc>], zero manual free/bail chains.
//   - Exposes mounted host macOS/Linux shared folders as a revocable,
//     quota-enforced VfsScope.BackingStore / VfsScope.Grant!
// ============================================================================

open VirtioRng.Transport

[<Literal>]
let VIRTIO_ID_FS = 26

[<Literal>]
let VIRTIO_PCI_DEVICE_FS = 0x105A

// Virtqueue indices (OASIS VirtIO 1.2 §5.11.2)
[<Literal>]
let Q_HIPRIO = 0

[<Literal>]
let Q_REQUEST = 1

// Device config layout (OASIS VirtIO 1.2 §5.11.4)
[<Literal>]
let VIRTIO_FS_TAG_LEN = 36

[<Literal>]
let CFG_NUM_REQUEST_QUEUES = 36

// FUSE 7.31 constants & opcodes
[<Literal>]
let FUSE_KERNEL_VERSION = 7u

[<Literal>]
let FUSE_KERNEL_MINOR_VERSION = 31u

[<Literal>]
let FUSE_ROOT_ID = 1UL

[<Literal>]
let FUSE_IN_HEADER_SIZE = 40

[<Literal>]
let FUSE_OUT_HEADER_SIZE = 16

[<Literal>]
let FUSE_LOOKUP = 1u

[<Literal>]
let FUSE_FORGET = 2u

[<Literal>]
let FUSE_GETATTR = 3u

[<Literal>]
let FUSE_MKDIR = 9u

[<Literal>]
let FUSE_UNLINK = 10u

[<Literal>]
let FUSE_RMDIR = 11u

[<Literal>]
let FUSE_OPEN = 14u

[<Literal>]
let FUSE_READ = 15u

[<Literal>]
let FUSE_WRITE = 16u

[<Literal>]
let FUSE_RELEASE = 18u

[<Literal>]
let FUSE_INIT = 26u

[<Literal>]
let FUSE_OPENDIR = 27u

[<Literal>]
let FUSE_READDIR = 28u

[<Literal>]
let FUSE_RELEASEDIR = 29u

[<Literal>]
let FUSE_CREATE = 35u

[<Literal>]
let FUSE_SETUPMAPPING = 48u

[<Literal>]
let FUSE_REMOVEMAPPING = 49u

[<Literal>]
let FUSE_SETUPMAPPING_FLAG_WRITE = 1UL

[<Literal>]
let FUSE_SETUPMAPPING_FLAG_READ = 2UL

// POSIX open/mode flags
[<Literal>]
let private O_RDONLY = 0u

[<Literal>]
let private O_WRONLY = 1u

[<Literal>]
let private O_RDWR = 2u

[<Literal>]
let private O_TRUNC = 0x200u

[<Literal>]
let private S_IFMT = 0o170000u

[<Literal>]
let private S_IFDIR = 0o040000u

[<Literal>]
let private S_IFREG = 0o100000u

[<Literal>]
let private DT_DIR = 4u

[<Literal>]
let private maxChunkBytes = 32768

// Negated Linux errnos
[<Literal>]
let private ENOENT = -2

[<Literal>]
let private EACCES = -13

[<Literal>]
let private EEXIST = -17

[<Literal>]
let private ENOTDIR = -20

[<Literal>]
let private EISDIR = -21

[<Literal>]
let private EINVAL = -22

[<Literal>]
let private ENOSPC = -28

[<Literal>]
let private EROFS = -30

[<Literal>]
let private ENOSYS = -38

[<Literal>]
let private ENOTEMPTY = -39

[<Literal>]
let private ESTALE = -116

[<Struct>]
type FuseAttr =
    { NodeId: uint64
      Size: int64
      Mode: uint32
      IsDir: bool }

type FuseDirEntry =
    { Ino: uint64
      NextOffset: uint64
      Name: string
      IsDir: bool }

[<NoEquality; NoComparison>]
type FsDevice =
    { Transport: VirtioTransport
      Tag: string
      NumRequestQueues: int
      HiprioQSize: int
      RequestQSize: int
      MaxWrite: int
      MajorVersion: uint32
      MinorVersion: uint32
      mutable NextUnique: uint64
      mutable ForgetsSent: int
      mutable DaxReads: int
      mutable DaxSupported: bool }

let private readMountTag (transport: VirtioTransport) : string =
    let raw = Array.zeroCreate<byte> VIRTIO_FS_TAG_LEN
    let mutable len = 0
    let mutable stopped = false
    while len < VIRTIO_FS_TAG_LEN && not stopped do
        let b = transport.ReadConfig8 len
        if b = 0uy then stopped <- true
        else
            raw.[len] <- b
            len <- len + 1
    if len = 0 then ""
    else
        let chars = Array.zeroCreate<char> len
        for i = 0 to len - 1 do
            chars.[i] <- char (int raw.[i])
        System.String(chars)

let private writeInHeader
    (buf: OwnedBuf)
    (totalLen: int)
    (opcode: uint32)
    (unique: uint64)
    (nodeId: uint64)
    : unit =
    bufWrite32 buf 0 (uint32 totalLen)
    bufWrite32 buf 4 opcode
    bufWrite64 buf 8 unique
    bufWrite64 buf 16 nodeId
    bufWrite32 buf 24 0u // uid
    bufWrite32 buf 28 0u // gid
    bufWrite32 buf 32 1u // pid
    bufWrite32 buf 36 0u // padding

let private nextUnique (dev: FsDevice) : uint64 =
    let u = dev.NextUnique
    dev.NextUnique <- u + 1UL
    u

type FuseResult<'T> =
    | FuseOk of 'T
    | FuseErr of int

let private transactFuse
    (transport: VirtioTransport)
    (unique: uint64)
    (reqBuf: OwnedBuf)
    (reqLen: int)
    (respBuf: OwnedBuf)
    (respCap: int)
    : FuseResult<int> =
    bufZero respBuf 0 (min FUSE_OUT_HEADER_SIZE respCap)
    match transport.Transact Q_REQUEST [| ReadSeg (reqBuf, 0, reqLen); WriteSeg (respBuf, 0, respCap) |] 1000000 with
    | None -> FuseErr -5 // EIO
    | Some (_, usedLen) ->
        if usedLen < FUSE_OUT_HEADER_SIZE then FuseErr -5
        else
            let outLen = int (bufRead32 respBuf 0)
            let err = int (bufRead32 respBuf 4)
            let outUnique = bufRead64 respBuf 8
            if outUnique <> unique || outLen < FUSE_OUT_HEADER_SIZE || outLen > respCap then
                FuseErr -5
            elif err <> 0 then
                FuseErr err
            else
                FuseOk (outLen - FUSE_OUT_HEADER_SIZE)

let private parseFuseAttr (buf: OwnedBuf) (attrOff: int) (fallbackNodeId: uint64) : FuseAttr =
    let ino = bufRead64 buf attrOff
    let size = int64 (bufRead64 buf (attrOff + 8))
    let mode = bufRead32 buf (attrOff + 52)
    let isDir = (mode &&& S_IFMT) = S_IFDIR
    { NodeId = if ino <> 0UL then ino else fallbackNodeId
      Size = max 0L size
      Mode = mode
      IsDir = isDir }

/// Initialize a guest VirtIO 1.2 FS device over an attenuated transport:
/// negotiates VERSION_1, sets up hiprio (q0) and requestq (q1), reads the 36-byte
/// mount tag, and performs the FUSE_INIT 7.31 handshake.
let init (transport: VirtioTransport) : VirtioResult<FsDevice> =
    if transport.DeviceId <> VIRTIO_ID_FS then
        Err "virtio-fs: unexpected VirtIO device ID"
    else
        match transport.NegotiateFeatures VIRTIO_F_VERSION_1 with
        | None ->
            transport.SetFailed ()
            Err "virtio-fs: VIRTIO_F_VERSION_1 negotiation failed"
        | Some _ ->
            let hiSz = transport.SetupQueue Q_HIPRIO
            let reqSz = transport.SetupQueue Q_REQUEST
            if hiSz <= 0 || reqSz <= 0 then
                transport.SetFailed ()
                Err "virtio-fs: hiprio/requestq setup failed"
            else
                transport.SetDriverOk ()
                let tag = readMountTag transport
                let numReqQ = max 1 (int (transport.ReadConfig32 CFG_NUM_REQUEST_QUEUES))
                // FUSE_INIT: fuse_in_header(40) + fuse_init_in(16) = 56 bytes
                // Reply: fuse_out_header(16) + fuse_init_out(64) = 80 bytes
                match transport.AllocBuf 56, transport.AllocBuf 80 with
                | Some req, Some resp ->
                    let unique = 1UL
                    writeInHeader req 56 FUSE_INIT unique 0UL
                    bufWrite32 req 40 FUSE_KERNEL_VERSION
                    bufWrite32 req 44 FUSE_KERNEL_MINOR_VERSION
                    bufWrite32 req 48 (uint32 maxChunkBytes) // max_readahead
                    bufWrite32 req 52 0u                     // flags
                    match transactFuse transport unique req 56 resp 80 with
                    | FuseErr _ ->
                        transport.SetFailed ()
                        Err "virtio-fs: FUSE_INIT handshake failed"
                    | FuseOk payloadLen ->
                        if payloadLen < 24 then
                            transport.SetFailed ()
                            Err "virtio-fs: truncated FUSE_INIT reply"
                        else
                            let major = bufRead32 resp 16
                            let minor = bufRead32 resp 20
                            let maxWrite =
                                if payloadLen >= 24 then
                                    let mw = int (bufRead32 resp (16 + 20))
                                    if mw > 0 then min mw maxChunkBytes else maxChunkBytes
                                else maxChunkBytes
                            if major <> FUSE_KERNEL_VERSION then
                                transport.SetFailed ()
                                Err "virtio-fs: incompatible FUSE major version"
                            else
                                Ok
                                    { Transport = transport
                                      Tag = tag
                                      NumRequestQueues = numReqQ
                                      HiprioQSize = hiSz
                                      RequestQSize = reqSz
                                      MaxWrite = maxWrite
                                      MajorVersion = major
                                      MinorVersion = minor
                                      NextUnique = 2UL
                                      ForgetsSent = 0
                                      DaxReads = 0
                                      DaxSupported = transport.ShmLen >= 4096L }
                | _ ->
                    transport.SetFailed ()
                    Err "virtio-fs: FUSE_INIT OwnedBuf alloc failed"

// ============================================================================
// Core FUSE Operations
// ============================================================================

/// Send FUSE_FORGET on `hiprio` (q0) to drop host lookup reference counts (no reply).
let forget (dev: FsDevice) (nodeId: uint64) (nlookup: uint64) : unit =
    if nodeId > FUSE_ROOT_ID && nlookup > 0UL then
        let reqLen = FUSE_IN_HEADER_SIZE + 8
        match dev.Transport.AllocBuf reqLen with
        | None -> ()
        | Some req ->
            writeInHeader req reqLen FUSE_FORGET (nextUnique dev) nodeId
            bufWrite64 req FUSE_IN_HEADER_SIZE nlookup
            match dev.Transport.Transact Q_HIPRIO [| ReadSeg (req, 0, reqLen) |] 200000 with
            | Some _ -> dev.ForgetsSent <- dev.ForgetsSent + 1
            | None -> ()

let lookup (dev: FsDevice) (parentId: uint64) (name: string) : FuseResult<FuseAttr> =
    if name.Length = 0 || name.Length > 255 then FuseErr EINVAL
    else
        let reqLen = FUSE_IN_HEADER_SIZE + name.Length + 1
        let respCap = FUSE_OUT_HEADER_SIZE + 128
        match dev.Transport.AllocBuf reqLen, dev.Transport.AllocBuf respCap with
        | Some req, Some resp ->
            let u = nextUnique dev
            writeInHeader req reqLen FUSE_LOOKUP u parentId
            bufWriteAscii req FUSE_IN_HEADER_SIZE name |> ignore
            bufWrite8 req (FUSE_IN_HEADER_SIZE + name.Length) 0uy
            match transactFuse dev.Transport u req reqLen resp respCap with
            | FuseErr e -> FuseErr e
            | FuseOk payloadLen ->
                if payloadLen < 128 then FuseErr -5
                else
                    let nodeId = bufRead64 resp FUSE_OUT_HEADER_SIZE
                    let attr = parseFuseAttr resp (FUSE_OUT_HEADER_SIZE + 40) nodeId
                    FuseOk { attr with NodeId = nodeId }
        | _ -> FuseErr -5

let getattr (dev: FsDevice) (nodeId: uint64) : FuseResult<FuseAttr> =
    let reqLen = FUSE_IN_HEADER_SIZE + 16
    let respCap = FUSE_OUT_HEADER_SIZE + 104
    match dev.Transport.AllocBuf reqLen, dev.Transport.AllocBuf respCap with
    | Some req, Some resp ->
        let u = nextUnique dev
        writeInHeader req reqLen FUSE_GETATTR u nodeId
        bufZero req FUSE_IN_HEADER_SIZE 16
        match transactFuse dev.Transport u req reqLen resp respCap with
        | FuseErr e -> FuseErr e
        | FuseOk payloadLen ->
            if payloadLen < 104 then FuseErr -5
            else FuseOk (parseFuseAttr resp (FUSE_OUT_HEADER_SIZE + 16) nodeId)
    | _ -> FuseErr -5

let private openCommon (dev: FsDevice) (opcode: uint32) (nodeId: uint64) (flags: uint32) : FuseResult<uint64> =
    let reqLen = FUSE_IN_HEADER_SIZE + 8
    let respCap = FUSE_OUT_HEADER_SIZE + 16
    match dev.Transport.AllocBuf reqLen, dev.Transport.AllocBuf respCap with
    | Some req, Some resp ->
        let u = nextUnique dev
        writeInHeader req reqLen opcode u nodeId
        bufWrite32 req FUSE_IN_HEADER_SIZE flags
        bufWrite32 req (FUSE_IN_HEADER_SIZE + 4) 0u
        match transactFuse dev.Transport u req reqLen resp respCap with
        | FuseErr e -> FuseErr e
        | FuseOk payloadLen ->
            if payloadLen < 16 then FuseErr -5
            else FuseOk (bufRead64 resp FUSE_OUT_HEADER_SIZE)
    | _ -> FuseErr -5

let openFile (dev: FsDevice) (nodeId: uint64) (flags: uint32) : FuseResult<uint64> =
    openCommon dev FUSE_OPEN nodeId flags

let openDir (dev: FsDevice) (nodeId: uint64) : FuseResult<uint64> =
    openCommon dev FUSE_OPENDIR nodeId O_RDONLY

let private releaseCommon (dev: FsDevice) (opcode: uint32) (nodeId: uint64) (fh: uint64) (flags: uint32) : unit =
    let reqLen = FUSE_IN_HEADER_SIZE + 24
    match dev.Transport.AllocBuf reqLen, dev.Transport.AllocBuf FUSE_OUT_HEADER_SIZE with
    | Some req, Some resp ->
        let u = nextUnique dev
        writeInHeader req reqLen opcode u nodeId
        bufWrite64 req FUSE_IN_HEADER_SIZE fh
        bufWrite32 req (FUSE_IN_HEADER_SIZE + 8) flags
        bufWrite32 req (FUSE_IN_HEADER_SIZE + 12) 0u
        bufWrite64 req (FUSE_IN_HEADER_SIZE + 16) 0UL
        transactFuse dev.Transport u req reqLen resp FUSE_OUT_HEADER_SIZE |> ignore
    | _ -> ()

let releaseFile (dev: FsDevice) (nodeId: uint64) (fh: uint64) : unit =
    releaseCommon dev FUSE_RELEASE nodeId fh 0u

let releaseDir (dev: FsDevice) (nodeId: uint64) (fh: uint64) : unit =
    releaseCommon dev FUSE_RELEASEDIR nodeId fh 0u

let createFile (dev: FsDevice) (parentId: uint64) (name: string) (flags: uint32) (mode: uint32) : FuseResult<struct (FuseAttr * uint64)> =
    if name.Length = 0 || name.Length > 255 then FuseErr EINVAL
    else
        let reqLen = FUSE_IN_HEADER_SIZE + 16 + name.Length + 1
        let respCap = FUSE_OUT_HEADER_SIZE + 128 + 16
        match dev.Transport.AllocBuf reqLen, dev.Transport.AllocBuf respCap with
        | Some req, Some resp ->
            let u = nextUnique dev
            writeInHeader req reqLen FUSE_CREATE u parentId
            bufWrite32 req FUSE_IN_HEADER_SIZE flags
            bufWrite32 req (FUSE_IN_HEADER_SIZE + 4) mode
            bufWrite32 req (FUSE_IN_HEADER_SIZE + 8) 0u // umask
            bufWrite32 req (FUSE_IN_HEADER_SIZE + 12) 0u
            bufWriteAscii req (FUSE_IN_HEADER_SIZE + 16) name |> ignore
            bufWrite8 req (FUSE_IN_HEADER_SIZE + 16 + name.Length) 0uy
            match transactFuse dev.Transport u req reqLen resp respCap with
            | FuseErr e -> FuseErr e
            | FuseOk payloadLen ->
                if payloadLen < 144 then FuseErr -5
                else
                    let nodeId = bufRead64 resp FUSE_OUT_HEADER_SIZE
                    let attr = parseFuseAttr resp (FUSE_OUT_HEADER_SIZE + 40) nodeId
                    let fh = bufRead64 resp (FUSE_OUT_HEADER_SIZE + 128)
                    FuseOk (struct ({ attr with NodeId = nodeId }, fh))
        | _ -> FuseErr -5

let mkdir (dev: FsDevice) (parentId: uint64) (name: string) : FuseResult<FuseAttr> =
    if name.Length = 0 || name.Length > 255 then FuseErr EINVAL
    else
        let reqLen = FUSE_IN_HEADER_SIZE + 8 + name.Length + 1
        let respCap = FUSE_OUT_HEADER_SIZE + 128
        match dev.Transport.AllocBuf reqLen, dev.Transport.AllocBuf respCap with
        | Some req, Some resp ->
            let u = nextUnique dev
            writeInHeader req reqLen FUSE_MKDIR u parentId
            bufWrite32 req FUSE_IN_HEADER_SIZE (S_IFDIR ||| 0o755u)
            bufWrite32 req (FUSE_IN_HEADER_SIZE + 4) 0u
            bufWriteAscii req (FUSE_IN_HEADER_SIZE + 8) name |> ignore
            bufWrite8 req (FUSE_IN_HEADER_SIZE + 8 + name.Length) 0uy
            match transactFuse dev.Transport u req reqLen resp respCap with
            | FuseErr e -> FuseErr e
            | FuseOk payloadLen ->
                if payloadLen < 128 then FuseErr -5
                else
                    let nodeId = bufRead64 resp FUSE_OUT_HEADER_SIZE
                    let attr = parseFuseAttr resp (FUSE_OUT_HEADER_SIZE + 40) nodeId
                    FuseOk { attr with NodeId = nodeId }
        | _ -> FuseErr -5

let private removeNamed (dev: FsDevice) (opcode: uint32) (parentId: uint64) (name: string) : FuseResult<unit> =
    if name.Length = 0 || name.Length > 255 then FuseErr EINVAL
    else
        let reqLen = FUSE_IN_HEADER_SIZE + name.Length + 1
        match dev.Transport.AllocBuf reqLen, dev.Transport.AllocBuf FUSE_OUT_HEADER_SIZE with
        | Some req, Some resp ->
            let u = nextUnique dev
            writeInHeader req reqLen opcode u parentId
            bufWriteAscii req FUSE_IN_HEADER_SIZE name |> ignore
            bufWrite8 req (FUSE_IN_HEADER_SIZE + name.Length) 0uy
            match transactFuse dev.Transport u req reqLen resp FUSE_OUT_HEADER_SIZE with
            | FuseErr e -> FuseErr e
            | FuseOk _ -> FuseOk ()
        | _ -> FuseErr -5

let unlink (dev: FsDevice) (parentId: uint64) (name: string) : FuseResult<unit> =
    removeNamed dev FUSE_UNLINK parentId name

let rmdir (dev: FsDevice) (parentId: uint64) (name: string) : FuseResult<unit> =
    removeNamed dev FUSE_RMDIR parentId name

/// Optional DAX SHM window mapping (`FUSE_SETUPMAPPING` / `FUSE_REMOVEMAPPING`).
let setupMapping (dev: FsDevice) (nodeId: uint64) (fh: uint64) (fileOff: uint64) (len: uint64) (flags: uint64) (shmOff: uint64) : FuseResult<unit> =
    let reqLen = FUSE_IN_HEADER_SIZE + 40
    match dev.Transport.AllocBuf reqLen, dev.Transport.AllocBuf FUSE_OUT_HEADER_SIZE with
    | Some req, Some resp ->
        let u = nextUnique dev
        writeInHeader req reqLen FUSE_SETUPMAPPING u nodeId
        bufWrite64 req FUSE_IN_HEADER_SIZE fh
        bufWrite64 req (FUSE_IN_HEADER_SIZE + 8) fileOff
        bufWrite64 req (FUSE_IN_HEADER_SIZE + 16) len
        bufWrite64 req (FUSE_IN_HEADER_SIZE + 24) flags
        bufWrite64 req (FUSE_IN_HEADER_SIZE + 32) shmOff
        match transactFuse dev.Transport u req reqLen resp FUSE_OUT_HEADER_SIZE with
        | FuseErr e -> FuseErr e
        | FuseOk _ -> FuseOk ()
    | _ -> FuseErr -5

let removeMapping (dev: FsDevice) (nodeId: uint64) (shmOff: uint64) (len: uint64) : FuseResult<unit> =
    let reqLen = FUSE_IN_HEADER_SIZE + 20 // count(4) + fuse_removemapping_one(16)
    match dev.Transport.AllocBuf reqLen, dev.Transport.AllocBuf FUSE_OUT_HEADER_SIZE with
    | Some req, Some resp ->
        let u = nextUnique dev
        writeInHeader req reqLen FUSE_REMOVEMAPPING u nodeId
        bufWrite32 req FUSE_IN_HEADER_SIZE 1u
        bufWrite64 req (FUSE_IN_HEADER_SIZE + 4) shmOff
        bufWrite64 req (FUSE_IN_HEADER_SIZE + 12) len
        match transactFuse dev.Transport u req reqLen resp FUSE_OUT_HEADER_SIZE with
        | FuseErr e -> FuseErr e
        | FuseOk _ -> FuseOk ()
    | _ -> FuseErr -5

/// Read bytes from an open file via DAX SHM window when advertised by the device,
/// falling back cleanly to `FUSE_READ` when SHM is absent or unsupported.
let readChunk (dev: FsDevice) (nodeId: uint64) (fh: uint64) (offset: uint64) (wantLen: int) : FuseResult<byte[]> =
    if wantLen <= 0 then FuseOk [||]
    else
        let clamped = min wantLen maxChunkBytes
        // Attempt DAX SHM direct read when available and aligned to 4 KiB window.
        let tryDax () =
            if not dev.DaxSupported || dev.Transport.ShmLen < 4096L then None
            else
                let pageStart = offset &&& ~~~4095UL
                let inPageOff = int (offset - pageStart)
                let mapLen = uint64 (((inPageOff + clamped + 4095) / 4096) * 4096)
                if int64 mapLen > dev.Transport.ShmLen then None
                else
                    match setupMapping dev nodeId fh pageStart mapLen FUSE_SETUPMAPPING_FLAG_READ 0UL with
                    | FuseOk () ->
                        let dst = Array.zeroCreate<byte> clamped
                        let copied = dev.Transport.ReadShm (int64 inPageOff) dst 0 clamped
                        removeMapping dev nodeId 0UL mapLen |> ignore
                        if copied then
                            dev.DaxReads <- dev.DaxReads + 1
                            Some (FuseOk dst)
                        else None
                    | FuseErr e when e = ENOSYS ->
                        dev.DaxSupported <- false
                        None
                    | FuseErr _ -> None
        match tryDax () with
        | Some res -> res
        | None ->
            let reqLen = FUSE_IN_HEADER_SIZE + 40
            let respCap = FUSE_OUT_HEADER_SIZE + clamped
            match dev.Transport.AllocBuf reqLen, dev.Transport.AllocBuf respCap with
            | Some req, Some resp ->
                let u = nextUnique dev
                writeInHeader req reqLen FUSE_READ u nodeId
                bufWrite64 req FUSE_IN_HEADER_SIZE fh
                bufWrite64 req (FUSE_IN_HEADER_SIZE + 8) offset
                bufWrite32 req (FUSE_IN_HEADER_SIZE + 16) (uint32 clamped)
                bufWrite32 req (FUSE_IN_HEADER_SIZE + 20) 0u
                bufWrite64 req (FUSE_IN_HEADER_SIZE + 24) 0UL
                bufWrite32 req (FUSE_IN_HEADER_SIZE + 32) 0u
                bufWrite32 req (FUSE_IN_HEADER_SIZE + 36) 0u
                match transactFuse dev.Transport u req reqLen resp respCap with
                | FuseErr e -> FuseErr e
                | FuseOk payloadLen ->
                    let out = Array.zeroCreate<byte> payloadLen
                    if payloadLen > 0 then
                        bufCopyOut resp FUSE_OUT_HEADER_SIZE out 0 payloadLen |> ignore
                    FuseOk out
            | _ -> FuseErr -5

let writeChunk (dev: FsDevice) (nodeId: uint64) (fh: uint64) (offset: uint64) (data: byte[]) (dataOff: int) (len: int) : FuseResult<int> =
    if len <= 0 then FuseOk 0
    else
        let chunk = min len dev.MaxWrite
        let reqLen = FUSE_IN_HEADER_SIZE + 40 + chunk
        let respCap = FUSE_OUT_HEADER_SIZE + 8
        match dev.Transport.AllocBuf reqLen, dev.Transport.AllocBuf respCap with
        | Some req, Some resp ->
            let u = nextUnique dev
            writeInHeader req reqLen FUSE_WRITE u nodeId
            bufWrite64 req FUSE_IN_HEADER_SIZE fh
            bufWrite64 req (FUSE_IN_HEADER_SIZE + 8) offset
            bufWrite32 req (FUSE_IN_HEADER_SIZE + 16) (uint32 chunk)
            bufWrite32 req (FUSE_IN_HEADER_SIZE + 20) 0u
            bufWrite64 req (FUSE_IN_HEADER_SIZE + 24) 0UL
            bufWrite32 req (FUSE_IN_HEADER_SIZE + 32) 0u
            bufWrite32 req (FUSE_IN_HEADER_SIZE + 36) 0u
            bufCopyIn req (FUSE_IN_HEADER_SIZE + 40) data dataOff chunk |> ignore
            match transactFuse dev.Transport u req reqLen resp respCap with
            | FuseErr e -> FuseErr e
            | FuseOk payloadLen ->
                if payloadLen < 8 then FuseErr -5
                else FuseOk (int (bufRead32 resp FUSE_OUT_HEADER_SIZE))
        | _ -> FuseErr -5

let readdir (dev: FsDevice) (nodeId: uint64) (fh: uint64) : FuseResult<FuseDirEntry[]> =
    let entries = ResizeArray<FuseDirEntry>()
    let mutable cookie = 0UL
    let mutable doneRead = false
    let mutable errCode = 0
    let readSize = 4096
    let reqLen = FUSE_IN_HEADER_SIZE + 40
    let respCap = FUSE_OUT_HEADER_SIZE + readSize
    while not doneRead && errCode = 0 do
        match dev.Transport.AllocBuf reqLen, dev.Transport.AllocBuf respCap with
        | Some req, Some resp ->
            let u = nextUnique dev
            writeInHeader req reqLen FUSE_READDIR u nodeId
            bufWrite64 req FUSE_IN_HEADER_SIZE fh
            bufWrite64 req (FUSE_IN_HEADER_SIZE + 8) cookie
            bufWrite32 req (FUSE_IN_HEADER_SIZE + 16) (uint32 readSize)
            bufWrite32 req (FUSE_IN_HEADER_SIZE + 20) 0u
            bufWrite64 req (FUSE_IN_HEADER_SIZE + 24) 0UL
            bufWrite32 req (FUSE_IN_HEADER_SIZE + 32) 0u
            bufWrite32 req (FUSE_IN_HEADER_SIZE + 36) 0u
            match transactFuse dev.Transport u req reqLen resp respCap with
            | FuseErr e -> errCode <- e
            | FuseOk payloadLen ->
                if payloadLen = 0 then
                    doneRead <- true
                else
                    let mutable pos = 0
                    let mutable advanced = false
                    while pos + 24 <= payloadLen do
                        let baseOff = FUSE_OUT_HEADER_SIZE + pos
                        let ino = bufRead64 resp baseOff
                        let nextOff = bufRead64 resp (baseOff + 8)
                        let nameLen = int (bufRead32 resp (baseOff + 16))
                        let dtype = bufRead32 resp (baseOff + 20)
                        if nameLen <= 0 || pos + 24 + nameLen > payloadLen then
                            pos <- payloadLen
                        else
                            let name = bufReadAscii resp (baseOff + 24) nameLen
                            if name <> "." && name <> ".." then
                                entries.Add
                                    { Ino = ino
                                      NextOffset = nextOff
                                      Name = name
                                      IsDir = dtype = DT_DIR }
                            cookie <- nextOff
                            advanced <- true
                            let recSize = ((24 + nameLen + 7) &&& ~~~7)
                            pos <- pos + recSize
                    if not advanced then doneRead <- true
        | _ -> errCode <- -5
    if errCode <> 0 then FuseErr errCode
    else FuseOk (entries.ToArray())

// ============================================================================
// VfsScope Backing Store Adapter (Revocable, Quota-Enforced Shared Folder)
// ============================================================================

let private mapFuseErrno (err: int) : VfsScope.ScopeError =
    match err with
    | e when e = ENOENT -> VfsScope.NotFound
    | e when e = EEXIST -> VfsScope.AlreadyExists
    | e when e = EISDIR -> VfsScope.IsDirectory
    | e when e = ENOTDIR -> VfsScope.NotDirectory
    | e when e = ENOTEMPTY -> VfsScope.NotEmpty
    | e when e = EACCES || e = EROFS -> VfsScope.Denied
    | e when e = ENOSPC -> VfsScope.QuotaExceeded
    | e when e = ESTALE -> VfsScope.Revoked
    | e when e = EINVAL -> VfsScope.InvalidPath
    | _ -> VfsScope.BackendError

/// Resolve a normalized path `segs` starting at `FUSE_ROOT_ID`, automatically
/// releasing all intermediate lookup counts via `FUSE_FORGET` on `hiprio`.
let private resolvePath (dev: FsDevice) (segs: string[]) : FuseResult<FuseAttr> =
    if segs.Length = 0 then
        getattr dev FUSE_ROOT_ID
    else
        let mutable curId = FUSE_ROOT_ID
        let mutable curAttr : FuseAttr option = None
        let mutable errCode = 0
        let mutable i = 0
        while i < segs.Length && errCode = 0 do
            match lookup dev curId segs.[i] with
            | FuseErr e ->
                if curId > FUSE_ROOT_ID then forget dev curId 1UL
                errCode <- e
            | FuseOk attr ->
                if curId > FUSE_ROOT_ID then forget dev curId 1UL
                curId <- attr.NodeId
                curAttr <- Some attr
            i <- i + 1
        if errCode <> 0 then FuseErr errCode
        else
            match curAttr with
            | Some a -> FuseOk a
            | None -> FuseErr ENOENT

let private resolveParent (dev: FsDevice) (segs: string[]) : FuseResult<struct (uint64 * string)> =
    if segs.Length = 0 then FuseErr EINVAL
    else
        let parentSegs = Array.sub segs 0 (segs.Length - 1)
        let leaf = segs.[segs.Length - 1]
        match resolvePath dev parentSegs with
        | FuseErr e -> FuseErr e
        | FuseOk parentAttr ->
            if not parentAttr.IsDir then
                if parentAttr.NodeId > FUSE_ROOT_ID then forget dev parentAttr.NodeId 1UL
                FuseErr ENOTDIR
            else
                FuseOk (struct (parentAttr.NodeId, leaf))

let private readFileRange (dev: FsDevice) (segs: string[]) (offset: int64) (len: int) : VfsScope.ScopeResult<byte[]> =
    if offset < 0L || len < 0 then VfsScope.Err VfsScope.InvalidRange
    else
        match resolvePath dev segs with
        | FuseErr e -> VfsScope.Err (mapFuseErrno e)
        | FuseOk attr ->
            if attr.IsDir then
                if attr.NodeId > FUSE_ROOT_ID then forget dev attr.NodeId 1UL
                VfsScope.Err VfsScope.IsDirectory
            elif offset >= attr.Size || len = 0 then
                if attr.NodeId > FUSE_ROOT_ID then forget dev attr.NodeId 1UL
                VfsScope.Ok [||]
            else
                let want = int (min (int64 len) (attr.Size - offset))
                let result =
                    match openFile dev attr.NodeId O_RDONLY with
                    | FuseErr e -> VfsScope.Err (mapFuseErrno e)
                    | FuseOk fh ->
                        let out = Array.zeroCreate<byte> want
                        let mutable pos = 0
                        let mutable err = 0
                        while pos < want && err = 0 do
                            match readChunk dev attr.NodeId fh (uint64 (offset + int64 pos)) (want - pos) with
                            | FuseErr e -> err <- e
                            | FuseOk chunk ->
                                if chunk.Length = 0 then pos <- want
                                else
                                    let take = min chunk.Length (want - pos)
                                    for i = 0 to take - 1 do out.[pos + i] <- chunk.[i]
                                    pos <- pos + take
                        releaseFile dev attr.NodeId fh
                        if err <> 0 then VfsScope.Err (mapFuseErrno err)
                        elif pos = want then VfsScope.Ok out
                        else VfsScope.Ok (Array.sub out 0 pos)
                if attr.NodeId > FUSE_ROOT_ID then forget dev attr.NodeId 1UL
                result

/// Expose a mounted VirtIO-FS host shared folder as a `VfsScope.BackingStore`.
let toBackingStore (dev: FsDevice) : VfsScope.BackingStore =
    { Stat = fun segs ->
          match resolvePath dev segs with
          | FuseErr e -> VfsScope.Err (mapFuseErrno e)
          | FuseOk attr ->
              if attr.NodeId > FUSE_ROOT_ID then forget dev attr.NodeId 1UL
              VfsScope.Ok
                  { Kind = if attr.IsDir then VfsScope.Dir else VfsScope.File
                    Size = if attr.IsDir then 0L else attr.Size }
      List = fun segs ->
          match resolvePath dev segs with
          | FuseErr e -> VfsScope.Err (mapFuseErrno e)
          | FuseOk dirAttr ->
              if not dirAttr.IsDir then
                  if dirAttr.NodeId > FUSE_ROOT_ID then forget dev dirAttr.NodeId 1UL
                  VfsScope.Err VfsScope.NotDirectory
              else
                  let res =
                      match openDir dev dirAttr.NodeId with
                      | FuseErr e -> VfsScope.Err (mapFuseErrno e)
                      | FuseOk fh ->
                          match readdir dev dirAttr.NodeId fh with
                          | FuseErr e ->
                              releaseDir dev dirAttr.NodeId fh
                              VfsScope.Err (mapFuseErrno e)
                          | FuseOk rawEntries ->
                              releaseDir dev dirAttr.NodeId fh
                              let out = Array.zeroCreate<VfsScope.DirEntry> rawEntries.Length
                              for i = 0 to rawEntries.Length - 1 do
                                  let e = rawEntries.[i]
                                  let sz =
                                      if e.IsDir then 0L
                                      else
                                          match lookup dev dirAttr.NodeId e.Name with
                                          | FuseOk ca ->
                                              if ca.NodeId > FUSE_ROOT_ID then forget dev ca.NodeId 1UL
                                              ca.Size
                                          | FuseErr _ -> 0L
                                  out.[i] <-
                                      { Name = e.Name
                                        Kind = if e.IsDir then VfsScope.Dir else VfsScope.File
                                        Size = sz }
                              VfsScope.Ok out
                  if dirAttr.NodeId > FUSE_ROOT_ID then forget dev dirAttr.NodeId 1UL
                  res
      ReadFile = fun segs ->
          match resolvePath dev segs with
          | FuseErr e -> VfsScope.Err (mapFuseErrno e)
          | FuseOk attr ->
              let sz = attr.Size
              let isDir = attr.IsDir
              if attr.NodeId > FUSE_ROOT_ID then forget dev attr.NodeId 1UL
              if isDir then VfsScope.Err VfsScope.IsDirectory
              elif sz > 16777216L then VfsScope.Err VfsScope.QuotaExceeded
              else readFileRange dev segs 0L (int sz)
      WriteFile = fun segs data ->
          match resolveParent dev segs with
          | FuseErr e -> VfsScope.Err (mapFuseErrno e)
          | FuseOk (struct (parentId, leaf)) ->
              let opened =
                  match lookup dev parentId leaf with
                  | FuseOk existing ->
                      if existing.IsDir then
                          if existing.NodeId > FUSE_ROOT_ID then forget dev existing.NodeId 1UL
                          FuseErr EISDIR
                      else
                          match openFile dev existing.NodeId (O_WRONLY ||| O_TRUNC) with
                          | FuseOk fh -> FuseOk (struct (existing.NodeId, fh))
                          | FuseErr e ->
                              if existing.NodeId > FUSE_ROOT_ID then forget dev existing.NodeId 1UL
                              FuseErr e
                  | FuseErr e when e = ENOENT ->
                      match createFile dev parentId leaf (O_RDWR ||| O_TRUNC) (S_IFREG ||| 0o644u) with
                      | FuseOk (struct (attr, fh)) -> FuseOk (struct (attr.NodeId, fh))
                      | FuseErr ce -> FuseErr ce
                  | FuseErr e -> FuseErr e
              let res =
                  match opened with
                  | FuseErr e -> VfsScope.Err (mapFuseErrno e)
                  | FuseOk (struct (fileNodeId, fh)) ->
                      let mutable pos = 0
                      let mutable err = 0
                      while pos < data.Length && err = 0 do
                          match writeChunk dev fileNodeId fh (uint64 pos) data pos (data.Length - pos) with
                          | FuseErr e -> err <- e
                          | FuseOk written ->
                              if written <= 0 then err <- -5
                              else pos <- pos + written
                      releaseFile dev fileNodeId fh
                      if fileNodeId > FUSE_ROOT_ID then forget dev fileNodeId 1UL
                      if err <> 0 then VfsScope.Err (mapFuseErrno err)
                      else VfsScope.Ok ()
              if parentId > FUSE_ROOT_ID then forget dev parentId 1UL
              res
      Delete = fun segs ->
          match resolveParent dev segs with
          | FuseErr e -> VfsScope.Err (mapFuseErrno e)
          | FuseOk (struct (parentId, leaf)) ->
              let res =
                  match lookup dev parentId leaf with
                  | FuseErr e -> VfsScope.Err (mapFuseErrno e)
                  | FuseOk target ->
                      let isDir = target.IsDir
                      if target.NodeId > FUSE_ROOT_ID then forget dev target.NodeId 1UL
                      let rmRes =
                          if isDir then rmdir dev parentId leaf
                          else unlink dev parentId leaf
                      match rmRes with
                      | FuseOk () -> VfsScope.Ok ()
                      | FuseErr e -> VfsScope.Err (mapFuseErrno e)
              if parentId > FUSE_ROOT_ID then forget dev parentId 1UL
              res
      Mkdir = fun segs ->
          match resolveParent dev segs with
          | FuseErr e -> VfsScope.Err (mapFuseErrno e)
          | FuseOk (struct (parentId, leaf)) ->
              let res =
                  match mkdir dev parentId leaf with
                  | FuseErr e -> VfsScope.Err (mapFuseErrno e)
                  | FuseOk created ->
                      if created.NodeId > FUSE_ROOT_ID then forget dev created.NodeId 1UL
                      VfsScope.Ok ()
              if parentId > FUSE_ROOT_ID then forget dev parentId 1UL
              res }

/// Create a `VfsScope.Provider` backed by `dev`, supporting efficient range reads
/// (via DAX SHM mapping when present, else `FUSE_READ`).
let createScopeProvider (dev: FsDevice) : VfsScope.Provider =
    VfsScope.createProviderWithReadRange (toBackingStore dev) (readFileRange dev)

/// Mount `dev` as a revocable, quota-enforced `VfsScope` capability grant.
/// Calling `VfsScope.revoke grant` or `VfsScope.retire provider` immediately revokes
/// all guest access to the shared host folder.
let mountScope
    (dev: FsDevice)
    (holder: int64)
    (rights: VfsScope.Rights)
    (byteQuota: int64)
    (entryQuota: int)
    : VfsScope.ScopeResult<VfsScope.Provider * VfsScope.Grant> =
    let provider = createScopeProvider dev
    match VfsScope.issueRootGrant provider holder "" rights byteQuota entryQuota with
    | VfsScope.Ok grant -> VfsScope.Ok (provider, grant)
    | VfsScope.Err e -> VfsScope.Err e
