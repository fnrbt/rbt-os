[<AutoOpen>]
module Vfs

// ============================================================================
// VFS — Capability-based Virtual Filesystem
// ============================================================================

// Permission bits
let PERM_READ   = 1
let PERM_WRITE  = 2
let PERM_CREATE = 4
let PERM_DELETE = 8
let PERM_ALL    = 15

// Inode types (mirror JFS)
let VFS_TYPE_FILE = 1
let VFS_TYPE_DIR  = 2

// VFS adds a mount id to the JFS range request. Data or a grant follows
// this 24-byte header; the offset is always an int64, even on 32-bit builds.
let vfsRangeHeader m op mount ino (offset: int64) flags =
    msgWriteI32 m 0 op
    msgWriteI32 m 4 mount
    msgWriteI32 m 8 ino
    kWr64 (msgPayloadK m) 12<bytes> offset
    msgWriteI32 m 20 flags

// Both connect requests share one reply: [1][pad][reqRing:i64][respRing:i64],
// or [0]. The second kind of connection can only ever carry FS_DOCUMENTS.
let private VFS_CONNECT = 14
let private VFS_CONNECT_DOCUMENTS = 22

// vfsRun: VFS process
// fsReqRing/fsRespRing: rings to backend FS (JFS)
// vfsReqRing/bootRespRing: boot client pair; its first reply is the backend's
//   ready status (1 = serving, otherwise this process exits)
// vfsMem: 6 pre-allocated contiguous pages:
//   page 0: cap tables (capRootInos, capLabelCounts, capLabelOffsets)
//   page 1: mount tables + scratch area
//   page 2-3: label string buffer (8KB)
//   page 4: path parse buffer
//   page 5: data buffer
let mutable vfsCopied = 0   // bytes copied on the legacy VFS_READ path

let vfsRun (fsReqRing: int) (fsRespRing: int) (vfsReqRing: int) (bootRespRing: int) (vfsMem: KPtr) =
    putS "[VFS] enter\n"

    // --- Memory layout ---
    // Page 0: cap tables
    let capRootInos    = vfsMem              // 64 * 4 = 256 bytes
    let capLabelCounts = kAdd vfsMem 256<bytes>        // 64 * 4 = 256 bytes
    let capLabelOffsets = kAdd vfsMem 512<bytes>       // 64 * 4 = 256 bytes
    // Page 1: mount tables + scratch
    let mountPids      = kAdd vfsMem 4096<bytes>       // 32 * 4 = 128 bytes
    let mountCapIdxs   = kAdd vfsMem ((4096 + 128) * 1<bytes>) // 32 * 4 = 128 bytes
    let vfsScratch     = kAdd vfsMem ((4096 + 256) * 1<bytes>) // rest of page 1
    // Pages 2-3: label string buffer
    let capLabelBuf    = kAdd vfsMem ((2 * 4096) * 1<bytes>)   // 8192 bytes
    // Page 4: path parse buffer
    let pathBuf        = kAdd vfsMem ((4 * 4096) * 1<bytes>)
    // Page 5: data buffer
    let dataBuf        = kAdd vfsMem ((5 * 4096) * 1<bytes>)

    // Slot zero is the boot pair. Rebuild the receive choice only when a
    // client connects; the Wrap identifies the response ring for each request.
    // Three catalogs with five private stores each, one external document.
    // Delegated document connections have slots of their own. Slots fill in
    // connection order; clientLane gives each its number within its class.
    let clientReq = Array.zeroCreate fsDocumentLanes
    let clientResp = Array.zeroCreate clientReq.Length
    let clientLane = Array.zeroCreate<int> clientReq.Length
    clientReq.[0] <- vfsReqRing
    clientResp.[0] <- bootRespRing
    let mutable clientCount = 1
    let mutable ordinaryCount = 1
    let mutable delegatedCount = 0
    let mutable slot = 0
    let rec clientEvent i =
        let e = Wrap (Recv clientReq.[i], fun msg -> slot <- i; msg)
        if i + 1 = clientCount then e else Choose (e, clientEvent (i + 1))
    let mutable requests = clientEvent 0

    let mutable capCount = 0
    let mutable mountCount = 0
    let mutable capLabelBufOff = 0

    // --- FS backend IPC helpers ---

    let fsCall (msg: int) =
        if ringTryWriteWake fsReqRing msg = 1 then sync (Recv fsRespRing) 0
        else
            msgRelease msg
            0

    let fsLookup (dirIno: int) (nameAddr: KPtr) (nameLen: int) =
        let req = msgAlloc (12 + nameLen)
        if req = 0 then -1
        else
        msgWriteI32 req 0 1  // FS_LOOKUP
        msgWriteI32 req 4 dirIno
        msgWriteI32 req 8 nameLen
        let rp = kAdd (msgPayloadK req) 12<bytes>
        kCopy rp nameAddr (nameLen * 1<bytes>)
        let resp = fsCall req
        if resp <= 0 then -1
        else
        let status = msgReadI32 resp 0
        let ino = if status = 1 then msgReadI32 resp 4 else -1
        msgRelease resp
        ino

    // FS_READ returns the data in a buf: [status][bytesRead][bufHandle].
    // Returns the handle (owned by the caller) or 0; fsReadLen = bytes.
    let mutable fsReadLen = 0
    let fsReadH (ino: int) (offset: int64) (len: int) : int =
        fsReadLen <- 0
        let req = msgAlloc 20
        if req = 0 then 0
        else
        msgWriteI32 req 0 2  // FS_READ
        msgWriteI32 req 4 ino
        kWr64 (msgPayloadK req) 8<bytes> offset
        msgWriteI32 req 16 len
        let resp = fsCall req
        if resp <= 0 then 0
        else
            let status = msgReadI32 resp 0
            let n = if status = 1 then msgReadI32 resp 4 else 0
            let h = if status = 1 then msgReadI32 resp 8 else 0
            msgRelease resp
            if status = 1 && h <> 0 && bufTakeFrom h (ringReaderSerial fsReqRing) = 1 then
                fsReadLen <- n
                h
            else 0

    let vfsStatus (replyRing: int) (status: int) =
        let m = msgAlloc 4
        if m > 0 then
            msgWriteI32 m 0 status
            fsSendReply replyRing m

    // Handle reads transfer ownership. Legacy reads copy into the reply.
    let vfsReadReply (replyRing: int) (ino: int) (offset: int64) (flags: int) =
        let h = fsReadH ino offset (flags &&& (FS_HANDLE_MODE - 1))
        let n = fsReadLen
        if flags &&& FS_HANDLE_MODE <> 0 then fsSendReadReply replyRing h n
        elif h = 0 then vfsStatus replyRing 0
        else
            let r = msgAlloc (8 + n)
            if r > 0 then
                msgWriteI32 r 0 1
                msgWriteI32 r 4 n
                let dst = kAdd (msgPayloadK r) 8<bytes>
                let mutable off = 0
                let mutable ok = true
                while ok && off < n do
                    let k = min (bufSpan h off) (n - off)
                    let src = if k > 0 then bufAtPtr h off k else kptrNull
                    if kIsNull src then ok <- false
                    else
                        kCopy (kAdd dst (off * 1<bytes>)) src (k * 1<bytes>)
                        off <- off + k
                vfsCopied <- vfsCopied + off
                if not ok then
                    msgRelease r
                    vfsStatus replyRing 0
                else fsSendReply replyRing r
            else vfsStatus replyRing 0
            bufRelease h

    let fsWriteResult (resp: int) =
        if resp <= 0 then -1
        else
            let written = if msgReadI32 resp 0 = 1 then msgReadI32 resp 4 else -1
            msgRelease resp
            written

    // Consumes h in handle mode, including on allocation or send failure.
    let fsWrite (ino: int) (offset: int64) (dataAddr: KPtr) (h: int) (len: int) =
        let req = msgAlloc (if h <> 0 then 24 else 20 + len)
        if req = 0 then
            if h <> 0 then bufRelease h
            -1
        else
            msgWriteI32 req 0 3  // FS_WRITE
            msgWriteI32 req 4 ino
            kWr64 (msgPayloadK req) 8<bytes> offset
            if h <> 0 then
                msgWriteI32 req 16 (len ||| FS_HANDLE_MODE)
                msgWriteI32 req 20 h
                if fsTrySendBufMsg fsReqRing req h = 1 then fsWriteResult (sync (Recv fsRespRing) 0)
                else
                    msgRelease req
                    bufRelease h
                    -1
            else
                msgWriteI32 req 16 len
                kCopy (kAdd (msgPayloadK req) 20<bytes>) dataAddr (len * 1<bytes>)
                fsWriteResult (fsCall req)

    let fsCreate (dirIno: int) (nameAddr: KPtr) (nameLen: int) (typ: int) =
        let req = msgAlloc (16 + nameLen)
        if req = 0 then -1
        else
        msgWriteI32 req 0 4  // FS_CREATE
        msgWriteI32 req 4 dirIno
        msgWriteI32 req 8 nameLen
        msgWriteI32 req 12 typ
        let rp = kAdd (msgPayloadK req) 16<bytes>
        kCopy rp nameAddr (nameLen * 1<bytes>)
        let resp = fsCall req
        if resp <= 0 then -1
        else
        let status = msgReadI32 resp 0
        let ino = if status = 1 then msgReadI32 resp 4 else -1
        msgRelease resp
        ino

    let fsDelete op (dirIno: int) (nameAddr: KPtr) (nameLen: int) =
        let req = msgAlloc (12 + nameLen)
        if req = 0 then 0
        else
        msgWriteI32 req 0 op  // FS_DELETE or FS_RMDIR
        msgWriteI32 req 4 dirIno
        msgWriteI32 req 8 nameLen
        let rp = kAdd (msgPayloadK req) 12<bytes>
        kCopy rp nameAddr (nameLen * 1<bytes>)
        let resp = fsCall req
        if resp <= 0 then 0
        else
        let status = msgReadI32 resp 0
        msgRelease resp
        status

    // Trusted root operations have the same payload as JFS, with an extra
    // mount id. Strip it before forwarding; never relay a non-root request.
    let rootMutation replyRing msg op size mountId =
        let sender = ringReaderSerial replyRing
        let h = if op = FS_PUT_AT && size >= 20 then msgReadI32 msg 16 else 0
        let held = h <> 0 && sender > 0 && bufTakeFrom h sender = 1
        let valid =
            if op = FS_PUT_AT then held && size > 20 && size <= 275 && msgReadI32 msg 12 = size - 20
            elif op = FS_TRUNCATE then size = 20
            elif op = FS_SYNC then size = 8
            else size >= 30 && size <= 538
        let req = if mountId = 0 && valid then msgAlloc (size - 4) else 0
        if req <> 0 then
            msgWriteI32 req 0 op
            if size > 8 then
                kCopy (kAdd (msgPayloadK req) 4<bytes>) (kAdd (msgPayloadK msg) 8<bytes>) ((size - 8) * 1<bytes>)
        msgRelease msg
        let result =
            if req = 0 then
                if held then bufRelease h
                0
            elif not held then fsCall req
            elif fsTrySendBufMsg fsReqRing req h = 1 then sync (Recv fsRespRing) 0
            else
                msgRelease req
                bufRelease h
                0
        if result > 0 then fsSendReply replyRing result
        else vfsStatus replyRing 0

    // Consumes msg. The lane's registered reader is the authenticated sender,
    // and the only process that may receive this reply.
    let documentsCall lane replyRing msg size mountId =
        let sender = ringReaderSerial replyRing
        let framed = size = fsDocumentsBytes
        // Take the grant of a mis-sized frame too, so refusing it frees the buf.
        let h = if size >= 12 then msgReadI32 msg 8 else 0
        let claimed = if framed then msgReadI32 msg 20 else 0
        let held = h <> 0 && bufTakeFrom h sender = 1
        if not held && claimed > 0 && claimed <> sender && procSerialAlive claimed <> 1 then
            // Sent by an exited process before the lane was rebound. A reply
            // would answer the new reader's next request instead.
            if h <> 0 && bufTakeFrom h claimed = 1 then bufRelease h
            msgRelease msg
        else
            let refuse m =
                if ringReaderSerial replyRing = sender then
                    msgWriteI32 m 0 0
                    fsSendReply replyRing m
                else msgRelease m
            let n = if held then bufLen h else 0
            let valid =
                held && framed && mountId = 0 && bufRefs h = 1 && procSerialAlive sender = 1 &&
                n > 0 && n <= MountedDocuments.maxFrame && msgReadI32 msg 12 = n
            if valid then
                msgWriteI32 msg 16 lane
                msgWriteI32 msg 20 sender
            let backend = ringReaderSerial fsReqRing
            if not valid || fsTrySendBufTo fsReqRing backend msg h <> 1 then
                if held then bufRelease h
                refuse msg
            else
                let r = fsAwaitReply fsRespRing backend
                if r <= 0 then
                    if ringReaderSerial replyRing = sender then vfsStatus replyRing 0
                else
                    let answered = msgSize r = fsDocumentsBytes && msgReadI32 r 0 = 1
                    let out = if answered then msgReadI32 r 8 else 0
                    let owned = out <> 0 && bufTakeFrom out backend = 1
                    let length = if owned then bufLen out else 0
                    let whole =
                        owned && bufRefs out = 1 && length > 0 &&
                        length <= MountedDocuments.maxFrame && msgReadI32 r 4 = length
                    if not whole || fsTrySendBufTo replyRing sender r out <> 1 then
                        if owned then bufRelease out
                        refuse r

    // Consumes msg, a request a document-only connection may not make. Free a
    // buf only if this sender granted it: any other handle it names is not its own.
    let refuseDelegated replyRing msg op size =
        let at =
            if op = FS_PUT then 12
            elif op = FS_PUT_AT then 16
            elif op = 3 && size >= 24 && msgReadI32 msg 20 &&& FS_HANDLE_MODE <> 0 then 24
            else 0
        let h = if at <> 0 && size >= at + 4 then msgReadI32 msg at else 0
        if h <> 0 && bufTakeFrom h (ringReaderSerial replyRing) = 1 then bufRelease h
        msgRelease msg
        vfsStatus replyRing 0

    // Consumes msg. Each class of connection has its own limit, so neither can
    // use up the other's slots.
    let connectClient replyRing msg delegated =
        let free = if delegated then delegatedCount < fsDelegatedLanes else ordinaryCount < fsOrdinaryLanes
        let resp = msgAlloc 24
        if resp > 0 then
            let rq = if free then ringCreate 16 else 0
            let rs = if rq <> 0 then ringCreate 16 else 0
            if rs = 0 then
                if rq <> 0 then ringFree rq
                msgWriteI32 resp 0 0
                msgWriteI32 resp 4 0
                msgWriteI64 resp 8 0
                msgWriteI64 resp 16 0
                fsSendReply replyRing resp
            else
                ringSetReader rq
                msgWriteI32 resp 0 1
                msgWriteI32 resp 4 0
                msgWriteI64 resp 8 rq
                msgWriteI64 resp 16 rs
                if ringTryWriteWake replyRing resp = 1 then
                    clientReq.[clientCount] <- rq
                    clientResp.[clientCount] <- rs
                    if delegated then
                        clientLane.[clientCount] <- fsOrdinaryLanes + delegatedCount
                        delegatedCount <- delegatedCount + 1
                    else
                        clientLane.[clientCount] <- ordinaryCount
                        ordinaryCount <- ordinaryCount + 1
                    clientCount <- clientCount + 1
                    requests <- clientEvent 0
                else
                    ringFree rs
                    ringFree rq
                    msgRelease resp
        msgRelease msg

    // Caller owns [status][count][next cookie][264-byte entries...].
    let fsList (dirIno: int) cookie =
        let req = msgAlloc 12
        if req = 0 then 0
        else
        msgWriteI32 req 0 8  // FS_LIST
        msgWriteI32 req 4 dirIno
        msgWriteI32 req 8 cookie
        fsCall req

    // fsStat: returns response msg (caller must release). Payload: [status][type][size]
    let fsStat (ino: int) =
        let req = msgAlloc 8
        if req = 0 then 0
        else
        msgWriteI32 req 0 9  // FS_STAT
        msgWriteI32 req 4 ino
        fsCall req

    let fsGetxattr (ino: int) (keyAddr: KPtr) (keyLen: int) (valBuf: KPtr) (valCap: int) =
        if keyLen < 0 || keyLen > 256 || valCap < 0 then -1
        else
        let req = msgAlloc (12 + keyLen)
        if req = 0 then -1
        else
        msgWriteI32 req 0 10  // FS_GETXATTR
        msgWriteI32 req 4 ino
        msgWriteI32 req 8 keyLen
        let rp = kAdd (msgPayloadK req) 12<bytes>
        kCopy rp keyAddr (keyLen * 1<bytes>)
        let resp = fsCall req
        if resp <= 0 then -1
        else
        let respSize = msgSize resp
        let status = if respSize >= 8 then msgReadI32 resp 0 else 0
        if status <> 1 then
            msgRelease resp
            -1
        else
        let valLen = msgReadI32 resp 4
        if valLen < 0 || valLen > valCap || valLen > respSize - 8 then
            msgRelease resp
            -1
        else
        let rp2 = kAdd (msgPayloadK resp) 8<bytes>
        kCopy valBuf rp2 (valLen * 1<bytes>)
        msgRelease resp
        valLen

    let fsSetxattr (ino: int) (keyAddr: KPtr) (keyLen: int) (valAddr: KPtr) (valLen: int) =
        if keyLen < 0 || valLen < 0 || keyLen + valLen > 512 then 0
        else
        let req = msgAlloc (16 + keyLen + valLen)
        if req = 0 then 0
        else
        msgWriteI32 req 0 11  // FS_SETXATTR
        msgWriteI32 req 4 ino
        msgWriteI32 req 8 keyLen
        msgWriteI32 req 12 valLen
        let rp = kAdd (msgPayloadK req) 16<bytes>
        kCopy rp keyAddr (keyLen * 1<bytes>)
        let mutable j = 0
        while j < valLen do
            kWr8 rp ((keyLen + j) * 1<bytes>) (kRd8 valAddr (j * 1<bytes>))
            j <- j + 1
        let resp = fsCall req
        if resp <= 0 then 0
        else
        let status = msgReadI32 resp 0
        msgRelease resp
        status

    // fsListxattr: returns response msg (caller must release). Payload: [status][count][entries...]
    let fsListxattr (ino: int) =
        let req = msgAlloc 8
        if req = 0 then 0
        else
        msgWriteI32 req 0 13  // FS_LISTXATTR
        msgWriteI32 req 4 ino
        fsCall req

    // --- Permission checking ---

    // checkPerm: check if capIdx grants requiredBits on targetIno
    // Returns 1 if permitted, 0 if denied
    let checkPerm (capIdx: int) (targetIno: int) (requiredBits: int) =
        if capIdx < 0 || capIdx >= capCount then 0
        else
        let lc = kRd32 capLabelCounts ((capIdx * 4) * 1<bytes>)
        if lc = 0 then 1  // root cap, no restrictions
        else
        let mutable effective = PERM_ALL
        let mutable li = 0
        let mutable off = kRd32 capLabelOffsets ((capIdx * 4) * 1<bytes>)
        let mutable valid = true
        while valid && li < lc do
            if off < 0 || off >= 8192 then
                valid <- false
            else
                let labelLen = kRd8 capLabelBuf (off * 1<bytes>)
                if labelLen <= 0 || labelLen > 126 || off + 1 + labelLen > 8192 then
                    valid <- false
                else
                    // Build key "p:" + label in vfsScratch (0..127)
                    kWr8 vfsScratch 0<bytes> 112  // 'p'
                    kWr8 vfsScratch 1<bytes> 58  // ':'
                    let mutable ci = 0
                    while ci < labelLen do
                        kWr8 vfsScratch ((2 + ci) * 1<bytes>) (kRd8 capLabelBuf ((off + 1 + ci) * 1<bytes>))
                        ci <- ci + 1
                    let valLen = fsGetxattr targetIno vfsScratch (2 + labelLen) (kAdd vfsScratch 128<bytes>) 128
                    if valLen > 0 then
                        let p = kRd8 vfsScratch 128<bytes>
                        effective <- effective &&& p
                    off <- off + 1 + labelLen
                    li <- li + 1
        if valid && (effective &&& requiredBits) = requiredBits then 1 else 0

    // --- Path resolution ---
    // Resolve path starting from rootIno, component by component
    // pathAddr/pathLen: path string bytes
    // Returns inode or -1
    let vfsResolvePath (rootIno: int) (pathAddr: KPtr) (pathLen: int) =
        let mutable ino = rootIno
        let mutable pos = 0
        let mutable ok = 1
        // Skip leading '/'
        if pathLen > 0 && kRd8 pathAddr 0<bytes> = 47 then
            pos <- 1
        while pos < pathLen && ok = 1 do
            let mutable cLen = 0
            while cLen <= 255 && pos + cLen < pathLen && kRd8 pathAddr ((pos + cLen) * 1<bytes>) <> 47 do
                kWr8 pathBuf (cLen * 1<bytes>) (kRd8 pathAddr ((pos + cLen) * 1<bytes>))
                cLen <- cLen + 1
            if cLen > 255 then ok <- 0
            elif cLen > 0 then
                let found = fsLookup ino pathBuf cLen
                if found < 0 then ok <- 0
                else ino <- found
            pos <- pos + cLen + 1
        if ok = 1 then ino else -1

    // --- Inherit xattrs from parent on create ---
    // Copy all p:* xattrs from parentIno to childIno
    let inheritPerms (parentIno: int) (childIno: int) =
        let resp = fsListxattr parentIno
        if resp > 0 then
            let respSize = msgSize resp
            let status = if respSize >= 8 then msgReadI32 resp 0 else 0
            if status = 1 then
                let payloadBytes = respSize - 8
                let count = msgReadI32 resp 4
                let rp = kAdd (msgPayloadK resp) 8<bytes>
                let mutable pos = 0
                let mutable ci = 0
                while ci < count && pos + 2 <= payloadBytes do
                    let kl = kRd8 rp (pos * 1<bytes>)
                    let vl = kRd8 rp ((pos + 1) * 1<bytes>)
                    if pos + 2 + kl + vl > payloadBytes then
                        ci <- count
                    else
                        // Check if key starts with "p:" (112, 58)
                        if kl >= 2 && kRd8 rp ((pos + 2) * 1<bytes>) = 112 && kRd8 rp ((pos + 3) * 1<bytes>) = 58 then
                            // Copy this p:* xattr to child
                            // Key is at rp+pos+2, val at rp+pos+2+kl
                            let _ = fsSetxattr childIno (kAdd rp ((pos + 2) * 1<bytes>)) kl (kAdd rp ((pos + 2 + kl) * 1<bytes>)) vl
                            ()
                        pos <- pos + 2 + kl + vl
                        ci <- ci + 1
            msgRelease resp

    // --- Propagate permissions down subtree ---
    // After SET_PERM on a dir, AND bits into all descendants
    let rec propagatePerm (dirIno: int) (labelKeyAddr: KPtr) (labelKeyLen: int) (bits: int) =
        let mutable cookie = 0
        let mutable more = true
        while more do
            let resp = fsList dirIno cookie
            more <- false
            if resp > 0 && msgReadI32 resp 0 = 1 then
                let count = msgReadI32 resp 4
                cookie <- msgReadI32 resp 8
                more <- cookie <> 0
                let rp = kAdd (msgPayloadK resp) 12<bytes>
                let mutable ei = 0
                while ei < count do
                    let entOff = ei * 264
                    let childIno = kRd32 rp (entOff * 1<bytes>)
                    let childType = kRd16 rp ((entOff + 4) * 1<bytes>)
                    let childNameLen = kRd16 rp ((entOff + 6) * 1<bytes>) &&& 0xFFFF
                    // Skip "." and ".."
                    let b0 = kRd8 rp ((entOff + 8) * 1<bytes>)
                    let isDot = if childNameLen = 1 && b0 = 46 then 1 else 0
                    let isDotDot = if childNameLen = 2 && b0 = 46 && kRd8 rp ((entOff + 9) * 1<bytes>) = 46 then 1 else 0
                    if isDot = 0 && isDotDot = 0 then
                        // Read child's current perm
                        let mutable childBits = PERM_ALL
                        let vl = fsGetxattr childIno labelKeyAddr labelKeyLen (kAdd vfsScratch 256<bytes>) 256
                        if vl > 0 then
                            childBits <- kRd8 vfsScratch 256<bytes>
                        let newBits = childBits &&& bits
                        kWr8 vfsScratch 256<bytes> newBits
                        let _ = fsSetxattr childIno labelKeyAddr labelKeyLen (kAdd vfsScratch 256<bytes>) 1
                        // Recurse into subdirs
                        if childType = VFS_TYPE_DIR then
                            propagatePerm childIno labelKeyAddr labelKeyLen newBits
                    ei <- ei + 1
            if resp > 0 then msgRelease resp

    // --- Create root capability (no labels = full access) ---
    kWr32 capRootInos 0<bytes> 1  // root inode = 1
    kWr32 capLabelCounts 0<bytes> 0  // no labels
    kWr32 capLabelOffsets 0<bytes> 0
    capCount <- 1
    // Create root mount (mountId=0, capIdx=0, pid=0)
    kWr32 mountPids 0<bytes> 0
    kWr32 mountCapIdxs 0<bytes> 0
    mountCount <- 1

    putS "[VFS] root cap OK\n"

    // Wait for FS backend ready signal
    bufCapStrict ()
    ringSetReader fsRespRing
    ringSetReader vfsReqRing
    let fsReady = sync (Recv fsRespRing) 0
    putS "[VFS] fs ready="
    putd fsReady
    putS "\n"

    // --- VFS dispatch loop ---
    // Client request: [op:4][mountId:4][...params...]
    // Response: [status:4][...data...]
    ringTryWriteWake bootRespRing fsReady |> ignore
    let mutable vfsRunning = fsReady
    if vfsRunning = 1 then putS "[VFS] dispatch loop\n"
    while vfsRunning = 1 do
        let reqMsg = sync requests 0
        if reqMsg > 0 then
            let vfsRespRing = clientResp.[slot]
            let senderSerial = ringReaderSerial vfsRespRing
            let size = msgSize reqMsg
            let op = if size >= 4 then msgReadI32 reqMsg 0 else 0
            let mountId = if size >= 8 then msgReadI32 reqMsg 4 else -1
            let mountOwner = if mountId >= 0 && mountId < mountCount then kRd32 mountPids ((mountId * 4) * 1<bytes>) else -1
            let mountValid =
                mountId >= 0 && mountId < mountCount &&
                (mountOwner = 0 || (senderSerial > 0 && mountOwner = senderSerial))
            let lane = clientLane.[slot]
            // First: a document-only connection reaches no other operation.
            if lane >= fsOrdinaryLanes && op <> FS_DOCUMENTS then refuseDelegated vfsRespRing reqMsg op size
            elif op = VFS_CONNECT || op = VFS_CONNECT_DOCUMENTS then
                connectClient vfsRespRing reqMsg (op = VFS_CONNECT_DOCUMENTS)
            elif op = FS_GET then
                // The backend reuses the request as its reply. Preserve the
                // distinction between a missing name and a failed read.
                if mountId <> 0 then
                    msgWriteI32 reqMsg 0 0
                    fsSendReply vfsRespRing reqMsg
                else
                    let r = fsCall reqMsg
                    if r <= 0 then vfsStatus vfsRespRing 0
                    elif msgReadI32 r 0 <> 1 then fsSendReply vfsRespRing r
                    else
                        let h = msgReadI32 r 8
                        let held = bufTakeFrom h (ringReaderSerial fsReqRing) = 1
                        if not held || fsTrySendBufMsg vfsRespRing r h <> 1 then
                            if held then bufRelease h
                            msgWriteI32 r 0 0
                            fsSendReply vfsRespRing r
            elif op = FS_PUT then
                // Whole-file replacement is only for the private root mount.
                // Forward the name and grant in one request, serializing
                // lookup/create with the replacement across connected clients.
                let h = if size >= 16 then msgReadI32 reqMsg 12 else 0
                let held = h <> 0 && senderSerial > 0 && bufTakeFrom h senderSerial = 1
                if held && mountId = 0 && fsTrySendBufMsg fsReqRing reqMsg h = 1 then
                    let result = sync (Recv fsRespRing) 0
                    if result > 0 then fsSendReply vfsRespRing result
                    else vfsStatus vfsRespRing 0
                else
                    if held then bufRelease h
                    msgRelease reqMsg
                    vfsStatus vfsRespRing 0
            elif op = FS_PUT_AT || op = FS_RENAME || op = FS_TRUNCATE || op = FS_SYNC then
                rootMutation vfsRespRing reqMsg op size mountId
            elif op = FS_DOCUMENTS then documentsCall lane vfsRespRing reqMsg size mountId
            elif op = 3 then
                // Take the write grant even for an invalid mount so a rejected
                // request cannot leave a pending grant behind.
                let written =
                    if size < 24 then -1
                    else
                        let ino = msgReadI32 reqMsg 8
                        let offset = kRd64 (msgPayloadK reqMsg) 12<bytes>
                        let flags = msgReadI32 reqMsg 20
                        let len = flags &&& (FS_HANDLE_MODE - 1)
                        let handleMode = flags &&& FS_HANDLE_MODE <> 0
                        let h =
                            if handleMode && size >= 28 then
                                let wh = msgReadI32 reqMsg 24
                                if wh <> 0 && senderSerial > 0 && bufTakeFrom wh senderSerial = 1 then wh else 0
                            else 0
                        let validData = if handleMode then h <> 0 && len <= bufLen h else len <= size - 24
                        let permitted =
                            mountValid && validData && flags >= 0 && offset >= 0L && offset <= 0x7FFFFFFFFFFFFFFFL - int64 len
                            && checkPerm (kRd32 mountCapIdxs ((mountId * 4) * 1<bytes>)) ino PERM_WRITE = 1
                        if permitted then
                            let dataAddr = if handleMode then kptrNull else msgAtK reqMsg 24 len
                            fsWrite ino offset dataAddr h len
                        else
                            if h <> 0 then bufRelease h
                            -1
                let resp = msgAlloc 8
                if resp > 0 then
                    msgWriteI32 resp 0 (if written >= 0 then 1 else 0)
                    msgWriteI32 resp 4 (if written >= 0 then written else 0)
                    fsSendReply vfsRespRing resp
                msgRelease reqMsg
            elif not mountValid then
                vfsStatus vfsRespRing 0
                msgRelease reqMsg
            else
            let capIdx = kRd32 mountCapIdxs ((mountId * 4) * 1<bytes>)
            let rootIno = kRd32 capRootInos ((capIdx * 4) * 1<bytes>)
            if op = 1 && size >= 12 then
                // VFS_LOOKUP: [op][mountId][pathLen][path...]
                let pathLen = msgReadI32 reqMsg 8
                let pathAddr = kAdd (msgPayloadK reqMsg) 12<bytes>
                let ino = if pathLen < 0 || pathLen > size - 12 then -1 else vfsResolvePath rootIno pathAddr pathLen
                let resp = msgAlloc 8
                if resp > 0 then
                    if ino >= 0 then
                        let ok = checkPerm capIdx ino PERM_READ
                        if ok = 1 then
                            msgWriteI32 resp 0 1
                            msgWriteI32 resp 4 ino
                        else
                            msgWriteI32 resp 0 0
                            msgWriteI32 resp 4 0
                    else
                        msgWriteI32 resp 0 0
                        msgWriteI32 resp 4 0
                    fsSendReply vfsRespRing resp
                msgRelease reqMsg

            else if op = 2 && size >= 24 then
                let ino = msgReadI32 reqMsg 8
                let offset = kRd64 (msgPayloadK reqMsg) 12<bytes>
                let flags = msgReadI32 reqMsg 20
                if offset >= 0L && flags >= 0 && checkPerm capIdx ino PERM_READ = 1 then vfsReadReply vfsRespRing ino offset flags
                else vfsStatus vfsRespRing 0
                msgRelease reqMsg

            else if op = 4 && size >= 20 then
                // VFS_CREATE: [op][mountId][dirIno][nameLen][type][name...]
                let dirIno = msgReadI32 reqMsg 8
                let nameLen = msgReadI32 reqMsg 12
                let typ = msgReadI32 reqMsg 16
                let nameAddr = kAdd (msgPayloadK reqMsg) 20<bytes>
                let ok = if nameLen <= 0 || nameLen > 255 || nameLen > size - 20 then 0 else checkPerm capIdx dirIno PERM_CREATE
                if ok = 1 then
                    let ino = fsCreate dirIno nameAddr nameLen typ
                    if ino >= 0 then
                        inheritPerms dirIno ino
                    let resp = msgAlloc 8
                    if resp > 0 then
                        msgWriteI32 resp 0 (if ino >= 0 then 1 else 0)
                        msgWriteI32 resp 4 (if ino >= 0 then ino else 0)
                        fsSendReply vfsRespRing resp
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        fsSendReply vfsRespRing resp
                msgRelease reqMsg

            else if (op = 5 || op = 8) && size >= 16 then
                // VFS_DELETE/VFS_RMDIR: [op][mountId][dirIno][nameLen][name...]
                let dirIno = msgReadI32 reqMsg 8
                let nameLen = msgReadI32 reqMsg 12
                let nameAddr = kAdd (msgPayloadK reqMsg) 16<bytes>
                let ok = if nameLen <= 0 || nameLen > 255 || nameLen > size - 16 then 0 else checkPerm capIdx dirIno PERM_DELETE
                if ok = 1 then
                    let res = fsDelete (if op = 8 then 7 else 5) dirIno nameAddr nameLen
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 res
                        fsSendReply vfsRespRing resp
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        fsSendReply vfsRespRing resp
                msgRelease reqMsg

            else if op = 6 && size >= 16 then
                // VFS_LIST: [op][mountId][dirIno][cookie]
                let dirIno = msgReadI32 reqMsg 8
                let ok = checkPerm capIdx dirIno PERM_READ
                if ok = 1 then
                    let resp = fsList dirIno (msgReadI32 reqMsg 12)
                    if resp > 0 then fsSendReply vfsRespRing resp
                    else vfsStatus vfsRespRing 0
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        fsSendReply vfsRespRing resp
                msgRelease reqMsg

            else if op = 7 && size >= 12 then
                // VFS_STAT: [op][mountId][ino]
                let ino = msgReadI32 reqMsg 8
                let ok = checkPerm capIdx ino PERM_READ
                if ok = 1 then
                    let resp = fsStat ino
                    if resp > 0 then
                        fsSendReply vfsRespRing resp
                    else
                        vfsStatus vfsRespRing 0
                else
                    vfsStatus vfsRespRing 0
                msgRelease reqMsg

            else if op = 10 && size >= 16 then
                // VFS_DEFINE_SHARE: [op][mountId][dirIno][nameLen][name...]
                let dirIno = msgReadI32 reqMsg 8
                let nameLen = msgReadI32 reqMsg 12
                let nameAddr = kAdd (msgPayloadK reqMsg) 16<bytes>
                let ok =
                    if nameLen <= 0 || nameLen > 126 || nameLen > size - 16 then 0
                    else checkPerm capIdx dirIno PERM_WRITE
                if ok = 1 then
                    // Build key "s:" + name
                    kWr8 vfsScratch 512<bytes> 115  // 's'
                    kWr8 vfsScratch 513<bytes> 58   // ':'
                    let mutable si = 0
                    while si < nameLen do
                        kWr8 vfsScratch ((514 + si) * 1<bytes>) (kRd8 nameAddr (si * 1<bytes>))
                        si <- si + 1
                    // Set xattr with empty value (valLen=0)
                    let _ = fsSetxattr dirIno (kAdd vfsScratch 512<bytes>) (2 + nameLen) (kAdd vfsScratch 512<bytes>) 0
                    vfsStatus vfsRespRing 1
                else
                    vfsStatus vfsRespRing 0
                msgRelease reqMsg

            else if op = 11 && size >= 20 then
                // VFS_SET_PERM: [op][mountId][ino][nameLen][bits][name...]
                let ino = msgReadI32 reqMsg 8
                let nameLen = msgReadI32 reqMsg 12
                let bits = msgReadI32 reqMsg 16
                let nameAddr = kAdd (msgPayloadK reqMsg) 20<bytes>
                let ok =
                    if nameLen <= 0 || nameLen > 126 || nameLen > size - 20 then 0
                    else checkPerm capIdx ino PERM_WRITE
                if ok = 1 then
                    // Build key "p:" + name
                    kWr8 vfsScratch 512<bytes> 112  // 'p'
                    kWr8 vfsScratch 513<bytes> 58   // ':'
                    let mutable si = 0
                    while si < nameLen do
                        kWr8 vfsScratch ((514 + si) * 1<bytes>) (kRd8 nameAddr (si * 1<bytes>))
                        si <- si + 1
                    let labelKeyAddr = kAdd vfsScratch 512<bytes>
                    let labelKeyLen = 2 + nameLen
                    // Write perm byte
                    kWr8 vfsScratch 640<bytes> bits
                    let _ = fsSetxattr ino labelKeyAddr labelKeyLen (kAdd vfsScratch 640<bytes>) 1
                    // If directory, propagate to descendants
                    let statResp = fsStat ino
                    if statResp > 0 then
                        let sst = msgReadI32 statResp 0
                        if sst = 1 then
                            let typ = msgReadI32 statResp 4
                            if typ = VFS_TYPE_DIR then
                                propagatePerm ino labelKeyAddr labelKeyLen bits
                        msgRelease statResp
                    vfsStatus vfsRespRing 1
                else
                    vfsStatus vfsRespRing 0
                msgRelease reqMsg

            else if op = 12 && size >= 16 then
                // VFS_MAKE_CAP: [op][mountId][dirIno][nameLen][name...]
                let dirIno = msgReadI32 reqMsg 8
                let nameLen = msgReadI32 reqMsg 12
                let nameAddr = kAdd (msgPayloadK reqMsg) 16<bytes>
                let ok =
                    if nameLen <= 0 || nameLen > 126 || nameLen > size - 16 || capLabelBufOff + 1 + nameLen > 8192 then 0
                    else checkPerm capIdx dirIno PERM_READ
                if ok = 1 then
                    // Walk up ".." to find s:NAME definition
                    kWr8 vfsScratch 512<bytes> 115  // 's'
                    kWr8 vfsScratch 513<bytes> 58   // ':'
                    let mutable si = 0
                    while si < nameLen do
                        kWr8 vfsScratch ((514 + si) * 1<bytes>) (kRd8 nameAddr (si * 1<bytes>))
                        si <- si + 1
                    let sKeyLen = 2 + nameLen
                    let sKeyAddr = kAdd vfsScratch 512<bytes>
                    // Search from dirIno upward
                    let mutable searchIno = dirIno
                    let mutable found = 0
                    let mutable depth = 0
                    while found = 0 && depth < 64 do
                        let vl = fsGetxattr searchIno sKeyAddr sKeyLen (kAdd vfsScratch 640<bytes>) 60
                        if vl >= 0 then
                            found <- 1
                        else
                            // Go up: lookup ".."
                            kWr8 vfsScratch 700<bytes> 46  // '.'
                            kWr8 vfsScratch 701<bytes> 46  // '.'
                            let parentIno = fsLookup searchIno (kAdd vfsScratch 700<bytes>) 2
                            if parentIno < 0 || parentIno = searchIno then
                                depth <- 64  // stop
                            else
                                searchIno <- parentIno
                        depth <- depth + 1
                    if found = 1 && capCount < 64 && capLabelBufOff + 1 + nameLen <= 8192 then
                        let ci = capCount
                        kWr32 capRootInos ((ci * 4) * 1<bytes>) dirIno
                        kWr32 capLabelCounts ((ci * 4) * 1<bytes>) 1
                        kWr32 capLabelOffsets ((ci * 4) * 1<bytes>) capLabelBufOff
                        // Store label: [len][chars...]
                        kWr8 capLabelBuf (capLabelBufOff * 1<bytes>) nameLen
                        let mutable li = 0
                        while li < nameLen do
                            kWr8 capLabelBuf ((capLabelBufOff + 1 + li) * 1<bytes>) (kRd8 nameAddr (li * 1<bytes>))
                            li <- li + 1
                        capLabelBufOff <- capLabelBufOff + 1 + nameLen
                        capCount <- capCount + 1
                        let resp = msgAlloc 8
                        if resp > 0 then
                            msgWriteI32 resp 0 1
                            msgWriteI32 resp 4 ci
                            fsSendReply vfsRespRing resp
                    else
                        vfsStatus vfsRespRing 0
                else
                    vfsStatus vfsRespRing 0
                msgRelease reqMsg

            else if op = 13 && size >= 12 then
                // VFS_MOUNT: [op][mountId][capId]
                let capId = msgReadI32 reqMsg 8
                if capId >= 0 && capId < capCount && mountCount < 32 then
                    let mi = mountCount
                    let owner = if senderSerial > 0 then senderSerial else 0
                    kWr32 mountPids ((mi * 4) * 1<bytes>) owner
                    kWr32 mountCapIdxs ((mi * 4) * 1<bytes>) capId
                    mountCount <- mountCount + 1
                    let resp = msgAlloc 8
                    if resp > 0 then
                        msgWriteI32 resp 0 1
                        msgWriteI32 resp 4 mi
                        fsSendReply vfsRespRing resp
                else
                    vfsStatus vfsRespRing 0
                msgRelease reqMsg

            else
                vfsStatus vfsRespRing 0
                msgRelease reqMsg

let vfsCall (rq: int) (rs: int) (msg: int) =
    if ringTryWriteWake rq msg = 1 then sync (Recv rs) 0
    else
        msgRelease msg
        0

let vfsFlush (call: int -> int) =
    let m = msgAlloc 8
    if m = 0 then false
    else
        msgWriteI32 m 0 FS_SYNC
        msgWriteI32 m 4 0
        let r = call m
        if r <= 0 then false
        else
            let ok = msgReadI32 r 0 = 1
            msgRelease r
            ok

let private vfsConnectAs (op: int) (rq: int) (rs: int) =
    let msg = msgAlloc 4
    if msg = 0 then struct (0, 0)
    else
        msgWriteI32 msg 0 op
        let r = vfsCall rq rs msg
        if r <= 0 then struct (0, 0)
        else
            let pair =
                if msgReadI32 r 0 = 1 then struct (msgReadI64 r 8, msgReadI64 r 16)
                else struct (0, 0)
            msgRelease r
            pair

let vfsConnect (rq: int) (rs: int) = vfsConnectAs VFS_CONNECT rq rs

// A connection on which VFS accepts FS_DOCUMENTS and refuses everything else.
let vfsConnectDocuments (rq: int) (rs: int) = vfsConnectAs VFS_CONNECT_DOCUMENTS rq rs

let private vfsTestByte i = 65 + i % 26

let private vfsTestHWrite (rq: int) (rs: int) (mountId: int) (ino: int) (offset: int64) (n: int) =
    let m = msgAlloc 28
    if m = 0 then -2
    else
        let h = bufAlloc n
        if h = 0 then
            msgRelease m
            -2
        else
            let mutable i = 0
            while i < n do
                bufWr8 h i (vfsTestByte (i + mountId + 1))
                i <- i + 1
            bufSetLen h n
            vfsRangeHeader m 3 mountId ino offset (n ||| FS_HANDLE_MODE)
            msgWriteI32 m 24 h
            if fsTrySendBufMsg rq m h <> 1 then
                msgRelease m
                bufRelease h
                -2
            else
                let r = sync (Recv rs) 0
                if r <= 0 then -2
                else
                    let w = if msgReadI32 r 0 = 1 then msgReadI32 r 4 else -1
                    msgRelease r
                    // Both accepted and rejected writes consume the grant.
                    if bufValid h = 0 then w else -2

let private vfsTestHRead (rq: int) (rs: int) (ino: int) offset (n: int) =
    let m = msgAlloc 24
    if m = 0 then struct (-1, false)
    else
        vfsRangeHeader m 2 0 ino offset (n ||| FS_HANDLE_MODE)
        let r = vfsCall rq rs m
        if r <= 0 then struct (-1, false)
        else
            let ok = msgReadI32 r 0 = 1
            let got = if ok then msgReadI32 r 4 else -1
            let h = if ok then msgReadI32 r 8 else 0
            msgRelease r
            if h = 0 || bufTake h <> 1 then struct (got, false)
            else
                let mutable matches = got = n && bufLen h = n
                let mutable i = 0
                while matches && i < n do
                    matches <- bufRd8 h i = vfsTestByte (i + 1)
                    i <- i + 1
                bufRelease h
                struct (got, matches)

// The low word aliases the first byte. A truncated offset must fail the
// size check, even if reading through the same broken encoding succeeds.
let private vfsTestSparse rq rs ino =
    let offset = 0x100000000L
    if vfsTestHWrite rq rs 0 ino offset 1 <> 1 then false
    else
        let m = msgAlloc 12
        let mutable ok = false
        if m <> 0 then
            msgWriteI32 m 0 7 // VFS_STAT
            msgWriteI32 m 4 0
            msgWriteI32 m 8 ino
            let r = vfsCall rq rs m
            if r > 0 then
                ok <- msgReadI32 r 0 = 1 && msgSize r >= 16 && kRd64 (msgPayloadK r) 8<bytes> = offset + 1L
                msgRelease r
        let struct (_, matches) = vfsTestHRead rq rs ino offset 1
        let t = msgAlloc 20
        if t = 0 then false
        else
            msgWriteI32 t 0 FS_TRUNCATE
            msgWriteI32 t 4 0
            msgWriteI32 t 8 ino
            kWr64 (msgPayloadK t) 12<bytes> 1014L
            let r = vfsCall rq rs t
            let restored = r > 0 && msgReadI32 r 0 = 1
            if r > 0 then msgRelease r
            ok && matches && restored

// Exercise both grant directions over a dedicated pair. A rejected write
// must consume the grant too, without modifying the file.
let vfsTestHandles (bootReq: int) (bootResp: int) (ino: int) =
    bufCapStrict ()
    let struct (rq, rs) = vfsConnect bootReq bootResp
    let connected = rq > 0 && rs > 0 && rq <> bootReq && rs <> bootResp
    let mutable w = -1
    let mutable r = -1
    let mutable matches = false
    let mutable denied = false
    if connected then
        ringSetReader rs
        w <- vfsTestHWrite rq rs 0 ino 14L 1000
        denied <- vfsTestHWrite rq rs -1 ino 14L 1 = -1
                  && vfsTestHWrite rq rs 0 ino 0x7FFFFFFFFFFFFFFEL 2 = -1
        let struct (got, ok) = vfsTestHRead rq rs ino 14L 1000
        r <- got
        matches <- ok && vfsTestSparse rq rs ino
    putS "[VFS-T] connect="
    putd (if connected then 1 else 0)
    putS " hwrite="
    putd w
    putS " hread="
    putd r
    putS " match="
    putd (if matches then 1 else 0)
    putS " deny="
    putd (if denied then 1 else 0)
    nl ()
