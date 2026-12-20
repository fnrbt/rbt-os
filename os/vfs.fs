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

// vfsProc: VFS process
// fsReqRing/fsRespRing: rings to backend FS (JFS)
// vfsReqRing/vfsRespRing: rings from client processes
// vfsMem: 6 pre-allocated contiguous pages:
//   page 0: cap tables (capRootInos, capLabelCounts, capLabelOffsets)
//   page 1: mount tables + scratch area
//   page 2-3: label string buffer (8KB)
//   page 4: path parse buffer
//   page 5: data buffer
let mutable vfsCopied = 0   // bytes copied on the legacy VFS_READ path

let vfsRun (notifyBoot: bool) (fsReqRing: int) (fsRespRing: int) (vfsReqRing: int) (bootRespRing: int) (vfsMem: KPtr) =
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
    let clientReq = Array.zeroCreate 19
    let clientResp = Array.zeroCreate clientReq.Length
    clientReq.[0] <- vfsReqRing
    clientResp.[0] <- bootRespRing
    let mutable clientCount = 1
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
        let _ = ringTryWriteWake fsReqRing req
        let resp = sync (Recv fsRespRing) 0
        if resp <= 0 then -1
        else
        let status = msgReadI32 resp 0
        let ino = if status = 1 then msgReadI32 resp 4 else -1
        msgRelease resp
        ino

    // FS_READ returns the data in a buf: [status][bytesRead][bufHandle].
    // Returns the handle (owned by the caller) or 0; fsReadLen = bytes.
    let mutable fsReadLen = 0
    let fsReadH (ino: int) (offset: int) (len: int) : int =
        fsReadLen <- 0
        let req = msgAlloc 16
        if req = 0 then 0
        else
        msgWriteI32 req 0 2  // FS_READ
        msgWriteI32 req 4 ino
        msgWriteI32 req 8 offset
        msgWriteI32 req 12 len
        let resp = fsCall req
        if resp <= 0 then 0
        else
            let status = msgReadI32 resp 0
            let n = msgReadI32 resp 4
            let h = msgReadI32 resp 8
            msgRelease resp
            if status = 1 && h <> 0 && bufTake h = 1 then
                fsReadLen <- n
                h
            else 0

    let vfsStatus (replyRing: int) (status: int) =
        let m = msgAlloc 4
        if m > 0 then
            msgWriteI32 m 0 status
            fsSendReply replyRing m

    // Handle reads transfer ownership. Legacy reads copy into the reply.
    let vfsReadReply (replyRing: int) (ino: int) (offset: int) (flags: int) =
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
            bufRelease h

    let fsWriteResult (resp: int) =
        if resp <= 0 then -1
        else
            let written = if msgReadI32 resp 0 = 1 then msgReadI32 resp 4 else -1
            msgRelease resp
            written

    // Consumes h in handle mode, including on allocation or send failure.
    let fsWrite (ino: int) (offset: int) (dataAddr: KPtr) (h: int) (len: int) =
        let req = msgAlloc (if h <> 0 then 20 else 16 + len)
        if req = 0 then
            if h <> 0 then bufRelease h
            -1
        else
            msgWriteI32 req 0 3  // FS_WRITE
            msgWriteI32 req 4 ino
            msgWriteI32 req 8 offset
            if h <> 0 then
                msgWriteI32 req 12 (len ||| FS_HANDLE_MODE)
                msgWriteI32 req 16 h
                if fsTrySendBufMsg fsReqRing req h = 1 then fsWriteResult (sync (Recv fsRespRing) 0)
                else
                    msgRelease req
                    bufRelease h
                    -1
            else
                msgWriteI32 req 12 len
                kCopy (kAdd (msgPayloadK req) 16<bytes>) dataAddr (len * 1<bytes>)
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
        let _ = ringTryWriteWake fsReqRing req
        let resp = sync (Recv fsRespRing) 0
        if resp <= 0 then -1
        else
        let status = msgReadI32 resp 0
        let ino = if status = 1 then msgReadI32 resp 4 else -1
        msgRelease resp
        ino

    let fsDelete (dirIno: int) (nameAddr: KPtr) (nameLen: int) =
        let req = msgAlloc (12 + nameLen)
        if req = 0 then 0
        else
        msgWriteI32 req 0 5  // FS_DELETE
        msgWriteI32 req 4 dirIno
        msgWriteI32 req 8 nameLen
        let rp = kAdd (msgPayloadK req) 12<bytes>
        kCopy rp nameAddr (nameLen * 1<bytes>)
        let _ = ringTryWriteWake fsReqRing req
        let resp = sync (Recv fsRespRing) 0
        if resp <= 0 then 0
        else
        let status = msgReadI32 resp 0
        msgRelease resp
        status

    let fsMkdir (dirIno: int) (nameAddr: KPtr) (nameLen: int) =
        let req = msgAlloc (12 + nameLen)
        if req = 0 then -1
        else
        msgWriteI32 req 0 6  // FS_MKDIR
        msgWriteI32 req 4 dirIno
        msgWriteI32 req 8 nameLen
        let rp = kAdd (msgPayloadK req) 12<bytes>
        kCopy rp nameAddr (nameLen * 1<bytes>)
        let _ = ringTryWriteWake fsReqRing req
        let resp = sync (Recv fsRespRing) 0
        if resp <= 0 then -1
        else
        let status = msgReadI32 resp 0
        let ino = if status = 1 then msgReadI32 resp 4 else -1
        msgRelease resp
        ino

    // fsList: returns response msg (caller must release). Payload: [status][count][entries...]
    let fsList (dirIno: int) =
        let req = msgAlloc 8
        if req = 0 then 0
        else
        msgWriteI32 req 0 8  // FS_LIST
        msgWriteI32 req 4 dirIno
        let _ = ringTryWriteWake fsReqRing req
        sync (Recv fsRespRing) 0

    // fsStat: returns response msg (caller must release). Payload: [status][type][size]
    let fsStat (ino: int) =
        let req = msgAlloc 8
        if req = 0 then 0
        else
        msgWriteI32 req 0 9  // FS_STAT
        msgWriteI32 req 4 ino
        let _ = ringTryWriteWake fsReqRing req
        sync (Recv fsRespRing) 0

    let fsGetxattr (ino: int) (keyAddr: KPtr) (keyLen: int) (valBuf: KPtr) =
        let req = msgAlloc (12 + keyLen)
        if req = 0 then -1
        else
        msgWriteI32 req 0 10  // FS_GETXATTR
        msgWriteI32 req 4 ino
        msgWriteI32 req 8 keyLen
        let rp = kAdd (msgPayloadK req) 12<bytes>
        kCopy rp keyAddr (keyLen * 1<bytes>)
        let _ = ringTryWriteWake fsReqRing req
        let resp = sync (Recv fsRespRing) 0
        if resp <= 0 then -1
        else
        let status = msgReadI32 resp 0
        if status <> 1 then
            msgRelease resp
            -1
        else
        let valLen = msgReadI32 resp 4
        let rp2 = kAdd (msgPayloadK resp) 8<bytes>
        kCopy valBuf rp2 (valLen * 1<bytes>)
        msgRelease resp
        valLen

    let fsSetxattr (ino: int) (keyAddr: KPtr) (keyLen: int) (valAddr: KPtr) (valLen: int) =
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
        let _ = ringTryWriteWake fsReqRing req
        let resp = sync (Recv fsRespRing) 0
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
        let _ = ringTryWriteWake fsReqRing req
        sync (Recv fsRespRing) 0

    // --- Permission checking ---

    // checkPerm: check if capIdx grants requiredBits on targetIno
    // Returns 1 if permitted, 0 if denied
    let checkPerm (capIdx: int) (targetIno: int) (requiredBits: int) =
        let lc = kRd32 capLabelCounts ((capIdx * 4) * 1<bytes>)
        if lc = 0 then 1  // root cap, no restrictions
        else
        let mutable effective = PERM_ALL
        let mutable li = 0
        let mutable off = kRd32 capLabelOffsets ((capIdx * 4) * 1<bytes>)
        while li < lc do
            let labelLen = kRd8 capLabelBuf (off * 1<bytes>)
            // Build key "p:" + label in vfsScratch
            kWr8 vfsScratch 0<bytes> 112  // 'p'
            kWr8 vfsScratch 1<bytes> 58  // ':'
            let mutable ci = 0
            while ci < labelLen do
                kWr8 vfsScratch ((2 + ci) * 1<bytes>) (kRd8 capLabelBuf ((off + 1 + ci) * 1<bytes>))
                ci <- ci + 1
            let valLen = fsGetxattr targetIno vfsScratch (2 + labelLen) (kAdd vfsScratch 128<bytes>)
            if valLen > 0 then
                let p = kRd8 vfsScratch 128<bytes>
                effective <- effective &&& p
            off <- off + 1 + labelLen
            li <- li + 1
        if (effective &&& requiredBits) = requiredBits then 1 else 0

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
            while pos + cLen < pathLen && kRd8 pathAddr ((pos + cLen) * 1<bytes>) <> 47 do
                kWr8 pathBuf (cLen * 1<bytes>) (kRd8 pathAddr ((pos + cLen) * 1<bytes>))
                cLen <- cLen + 1
            if cLen > 0 then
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
            let status = msgReadI32 resp 0
            if status = 1 then
                let count = msgReadI32 resp 4
                let rp = kAdd (msgPayloadK resp) 8<bytes>
                let mutable pos = 0
                let mutable ci = 0
                while ci < count do
                    let kl = kRd8 rp (pos * 1<bytes>)
                    let vl = kRd8 rp ((pos + 1) * 1<bytes>)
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
        let resp = fsList dirIno
        if resp > 0 then
            let status = msgReadI32 resp 0
            if status = 1 then
                let count = msgReadI32 resp 4
                let rp = kAdd (msgPayloadK resp) 8<bytes>
                let mutable ei = 0
                while ei < count do
                    let entOff = ei * 64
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
                        let vl = fsGetxattr childIno labelKeyAddr labelKeyLen (kAdd vfsScratch 256<bytes>)
                        if vl > 0 then
                            childBits <- kRd8 vfsScratch 256<bytes>
                        let newBits = childBits &&& bits
                        kWr8 vfsScratch 256<bytes> newBits
                        let _ = fsSetxattr childIno labelKeyAddr labelKeyLen (kAdd vfsScratch 256<bytes>) 1
                        // Recurse into subdirs
                        if childType = VFS_TYPE_DIR then
                            propagatePerm childIno labelKeyAddr labelKeyLen newBits
                    ei <- ei + 1
            msgRelease resp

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
    if notifyBoot then ringTryWriteWake bootRespRing fsReady |> ignore
    let mutable vfsRunning = fsReady
    if vfsRunning = 1 then putS "[VFS] dispatch loop\n"
    while vfsRunning = 1 do
        let reqMsg = sync requests 0
        if reqMsg > 0 then
            let vfsRespRing = clientResp.[slot]
            let size = msgSize reqMsg
            let op = if size >= 4 then msgReadI32 reqMsg 0 else 0
            let mountId = if size >= 8 then msgReadI32 reqMsg 4 else -1
            let mountValid = mountId >= 0 && mountId < mountCount
            if op = 14 then
                // VFS_CONNECT: [op] -> [1][pad][reqRing:i64][respRing:i64],
                // or [0] when no slot or pair can be allocated.
                let resp = msgAlloc 24
                if resp > 0 then
                    let rq = if clientCount < clientReq.Length then ringCreate 16 else 0
                    let rs = if rq <> 0 then ringCreate 16 else 0
                    if rs = 0 then
                        if rq <> 0 then ringFree rq
                        msgWriteI32 resp 0 0
                        msgWriteI32 resp 4 0
                        msgWriteI64 resp 8 0
                        msgWriteI64 resp 16 0
                        fsSendReply vfsRespRing resp
                    else
                        ringSetReader rq
                        msgWriteI32 resp 0 1
                        msgWriteI32 resp 4 0
                        msgWriteI64 resp 8 rq
                        msgWriteI64 resp 16 rs
                        if ringTryWriteWake vfsRespRing resp = 1 then
                            clientReq.[clientCount] <- rq
                            clientResp.[clientCount] <- rs
                            clientCount <- clientCount + 1
                            requests <- clientEvent 0
                        else
                            ringFree rs
                            ringFree rq
                            msgRelease resp
                msgRelease reqMsg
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
                let held = h <> 0 && bufTakeGrant h = 1
                if held && mountId = 0 && fsTrySendBufMsg fsReqRing reqMsg h = 1 then
                    let result = sync (Recv fsRespRing) 0
                    if result > 0 then fsSendReply vfsRespRing result
                    else vfsStatus vfsRespRing 0
                else
                    if held then bufRelease h
                    msgRelease reqMsg
                    vfsStatus vfsRespRing 0
            elif op = 3 then
                // Take the write grant even for an invalid mount so a rejected
                // request cannot leave a pending grant behind.
                let written =
                    if size < 20 then -1
                    else
                        let ino = msgReadI32 reqMsg 8
                        let offset = msgReadI32 reqMsg 12
                        let flags = msgReadI32 reqMsg 16
                        let len = flags &&& (FS_HANDLE_MODE - 1)
                        let handleMode = flags &&& FS_HANDLE_MODE <> 0
                        let h =
                            if handleMode && size >= 24 then
                                let wh = msgReadI32 reqMsg 20
                                if wh <> 0 && bufTake wh = 1 then wh else 0
                            else 0
                        let validData = if handleMode then h <> 0 && len <= bufLen h else len <= size - 20
                        let permitted =
                            mountValid && validData && flags >= 0 && offset >= 0 && offset <= 0x7FFFFFFF - len
                            && checkPerm (kRd32 mountCapIdxs ((mountId * 4) * 1<bytes>)) ino PERM_WRITE = 1
                        if permitted then
                            let dataAddr = if handleMode then kptrNull else msgAtK reqMsg 20 len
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
            if op = 1 then
                // VFS_LOOKUP: [op][mountId][pathLen][path...]
                let pathLen = msgReadI32 reqMsg 8
                let pathAddr = kAdd (msgPayloadK reqMsg) 12<bytes>
                let ino = vfsResolvePath rootIno pathAddr pathLen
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

            else if op = 2 then
                // VFS_READ: [op][mountId][ino][offset][len]
                let ino = msgReadI32 reqMsg 8
                let offset = msgReadI32 reqMsg 12
                let len = msgReadI32 reqMsg 16
                if checkPerm capIdx ino PERM_READ = 1 then vfsReadReply vfsRespRing ino offset len
                else vfsStatus vfsRespRing 0
                msgRelease reqMsg

            else if op = 4 then
                // VFS_CREATE: [op][mountId][dirIno][nameLen][type][name...]
                let dirIno = msgReadI32 reqMsg 8
                let nameLen = msgReadI32 reqMsg 12
                let typ = msgReadI32 reqMsg 16
                let nameAddr = kAdd (msgPayloadK reqMsg) 20<bytes>
                let ok = checkPerm capIdx dirIno PERM_CREATE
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

            else if op = 5 then
                // VFS_DELETE: [op][mountId][dirIno][nameLen][name...]
                let dirIno = msgReadI32 reqMsg 8
                let nameLen = msgReadI32 reqMsg 12
                let nameAddr = kAdd (msgPayloadK reqMsg) 16<bytes>
                let ok = checkPerm capIdx dirIno PERM_DELETE
                if ok = 1 then
                    let res = fsDelete dirIno nameAddr nameLen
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

            else if op = 6 then
                // VFS_LIST: [op][mountId][dirIno]
                let dirIno = msgReadI32 reqMsg 8
                let ok = checkPerm capIdx dirIno PERM_READ
                if ok = 1 then
                    let resp = fsList dirIno
                    if resp > 0 then
                        // Forward backend response directly
                        fsSendReply vfsRespRing resp
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        fsSendReply vfsRespRing resp
                msgRelease reqMsg

            else if op = 7 then
                // VFS_STAT: [op][mountId][ino]
                let ino = msgReadI32 reqMsg 8
                let ok = checkPerm capIdx ino PERM_READ
                if ok = 1 then
                    let resp = fsStat ino
                    if resp > 0 then
                        fsSendReply vfsRespRing resp
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        fsSendReply vfsRespRing resp
                msgRelease reqMsg

            else if op = 10 then
                // VFS_DEFINE_SHARE: [op][mountId][dirIno][nameLen][name...]
                let dirIno = msgReadI32 reqMsg 8
                let nameLen = msgReadI32 reqMsg 12
                let nameAddr = kAdd (msgPayloadK reqMsg) 16<bytes>
                let ok = checkPerm capIdx dirIno PERM_WRITE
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
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 1
                        fsSendReply vfsRespRing resp
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        fsSendReply vfsRespRing resp
                msgRelease reqMsg

            else if op = 11 then
                // VFS_SET_PERM: [op][mountId][ino][nameLen][bits][name...]
                let ino = msgReadI32 reqMsg 8
                let nameLen = msgReadI32 reqMsg 12
                let bits = msgReadI32 reqMsg 16
                let nameAddr = kAdd (msgPayloadK reqMsg) 20<bytes>
                let ok = checkPerm capIdx ino PERM_WRITE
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
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 1
                        fsSendReply vfsRespRing resp
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        fsSendReply vfsRespRing resp
                msgRelease reqMsg

            else if op = 12 then
                // VFS_MAKE_CAP: [op][mountId][dirIno][nameLen][name...]
                let dirIno = msgReadI32 reqMsg 8
                let nameLen = msgReadI32 reqMsg 12
                let nameAddr = kAdd (msgPayloadK reqMsg) 16<bytes>
                let ok = checkPerm capIdx dirIno PERM_READ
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
                        let vl = fsGetxattr searchIno sKeyAddr sKeyLen (kAdd vfsScratch 640<bytes>)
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
                    if found = 1 && capCount < 64 then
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
                        let resp = msgAlloc 4
                        if resp > 0 then
                            msgWriteI32 resp 0 0
                            fsSendReply vfsRespRing resp
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        fsSendReply vfsRespRing resp
                msgRelease reqMsg

            else if op = 13 then
                // VFS_MOUNT: [op][mountId][capId]
                let capId = msgReadI32 reqMsg 8
                if capId >= 0 && capId < capCount && mountCount < 32 then
                    let mi = mountCount
                    kWr32 mountPids ((mi * 4) * 1<bytes>) 0
                    kWr32 mountCapIdxs ((mi * 4) * 1<bytes>) capId
                    mountCount <- mountCount + 1
                    let resp = msgAlloc 8
                    if resp > 0 then
                        msgWriteI32 resp 0 1
                        msgWriteI32 resp 4 mi
                        fsSendReply vfsRespRing resp
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        fsSendReply vfsRespRing resp
                msgRelease reqMsg

            else
                vfsStatus vfsRespRing 0
                msgRelease reqMsg

// USB boot clients already issue requests while the backend is starting.
let vfsProc fsReq fsResp vReq vResp mem = vfsRun false fsReq fsResp vReq vResp mem

let vfsCall (rq: int) (rs: int) (msg: int) =
    if ringTryWriteWake rq msg = 1 then sync (Recv rs) 0
    else
        msgRelease msg
        0

let vfsConnect (rq: int) (rs: int) =
    let msg = msgAlloc 4
    if msg = 0 then struct (0, 0)
    else
        msgWriteI32 msg 0 14
        let r = vfsCall rq rs msg
        if r <= 0 then struct (0, 0)
        else
            let pair =
                if msgReadI32 r 0 = 1 then struct (msgReadI64 r 8, msgReadI64 r 16)
                else struct (0, 0)
            msgRelease r
            pair

let private vfsTestByte i = 65 + i % 26

let private vfsTestHWrite (rq: int) (rs: int) (mountId: int) (ino: int) (offset: int) (n: int) =
    let m = msgAlloc 24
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
            msgWriteI32 m 0 3
            msgWriteI32 m 4 mountId
            msgWriteI32 m 8 ino
            msgWriteI32 m 12 offset
            msgWriteI32 m 16 (n ||| FS_HANDLE_MODE)
            msgWriteI32 m 20 h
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

let private vfsTestHRead (rq: int) (rs: int) (ino: int) (n: int) =
    let m = msgAlloc 20
    if m = 0 then struct (-1, false)
    else
        msgWriteI32 m 0 2
        msgWriteI32 m 4 0
        msgWriteI32 m 8 ino
        msgWriteI32 m 12 14
        msgWriteI32 m 16 (n ||| FS_HANDLE_MODE)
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
        w <- vfsTestHWrite rq rs 0 ino 14 1000
        denied <- vfsTestHWrite rq rs -1 ino 14 1 = -1
                  && vfsTestHWrite rq rs 0 ino ((12 + 128 + 128 * 128) * 512 - 1) 2 = -1
        let struct (got, ok) = vfsTestHRead rq rs ino 1000
        r <- got
        matches <- ok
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
