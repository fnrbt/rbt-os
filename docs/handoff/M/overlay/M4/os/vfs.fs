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

// Event over the request rings of all VFS clients; the chosen one's slot
// goes to cur.[0].
let rec vfsClientEvent (reqs: int[]) (cur: int[]) (n: int) : Event =
    vfsClientEv reqs cur 0 n
and vfsClientEv (reqs: int[]) (cur: int[]) (i: int) (n: int) : Event =
    let e = Wrap (Recv reqs.[i], fun m -> cur.[0] <- i; m)
    if i >= n - 1 then e else Choose (e, vfsClientEv reqs cur (i + 1) n)

let vfsProc (fsReqRing: int) (fsRespRing: int) (vfsReqRing: int) (vfsRespRing: int) (vfsMem: int) =
    putS "[VFS] enter\n"

    // --- Memory layout ---
    // Page 0: cap tables
    let capRootInos    = vfsMem              // 64 * 4 = 256 bytes
    let capLabelCounts = vfsMem + 256        // 64 * 4 = 256 bytes
    let capLabelOffsets = vfsMem + 512       // 64 * 4 = 256 bytes
    // Page 1: mount tables + scratch
    let mountPids      = vfsMem + 4096       // 32 * 4 = 128 bytes
    let mountCapIdxs   = vfsMem + 4096 + 128 // 32 * 4 = 128 bytes
    let vfsScratch     = vfsMem + 4096 + 256 // rest of page 1
    // Pages 2-3: label string buffer
    let capLabelBuf    = vfsMem + 2 * 4096   // 8192 bytes
    // Page 4: path parse buffer
    let pathBuf        = vfsMem + 4 * 4096
    // Page 5: data buffer
    let dataBuf        = vfsMem + 5 * 4096

    // Client ring pairs (VFS_CONNECT): slot 0 = the boot pair; the request
    // being served came from slot vfsCur.[0]; replies go to its resp ring.
    let vfsCliReq = Array.zeroCreate 9
    let vfsCliResp = Array.zeroCreate 9
    let vfsCur = Array.zeroCreate 1
    vfsCliReq.[0] <- vfsReqRing
    vfsCliResp.[0] <- vfsRespRing
    let mutable vfsCliCount = 1
    let vfsRespOf () = vfsCliResp.[vfsCur.[0]]

    let mutable capCount = 0
    let mutable mountCount = 0
    let mutable capLabelBufOff = 0

    // --- FS backend IPC helpers ---

    let fsLookup (dirIno: int) (nameAddr: int) (nameLen: int) =
        let req = msgAlloc (12 + nameLen)
        if req = 0 then -1
        else
        msgWriteI32 req 0 1  // FS_LOOKUP
        msgWriteI32 req 4 dirIno
        msgWriteI32 req 8 nameLen
        let rp = msgPayload req + 12
        let mutable i = 0
        while i < nameLen do
            ptrWrite8 (rp + i) (ptrRead8 (nameAddr + i))
            i <- i + 1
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
        let _ = ringTryWriteWake fsReqRing req
        let resp = sync (Recv fsRespRing) 0
        if resp <= 0 then 0
        else
        let status = msgReadI32 resp 0
        let n = msgReadI32 resp 4
        let h = msgReadI32 resp 8
        msgRelease resp
        if h <> 0 then
            let _ = bufTake h
            ()
        if status <> 1 then
            if h <> 0 then bufRelease h
            0
        else
            fsReadLen <- n
            h

    // VFS_READ reply. len bit 30 set = handle mode: [1][n][bufHandle], zero
    // copy, the client owns the handle. Otherwise the legacy reply
    // [1][n][data...]: one copy out of the buf (counted in vfsCopied).
    let vfsReadResp (ino: int) (offset: int) (len: int) : int =
        let hm = (len >>> 30) &&& 1
        let h = fsReadH ino offset (len &&& 0x3FFFFFFF)
        if h = 0 then 0
        else
            let n = fsReadLen
            if hm = 1 then
                let _ = jfsGiveReader (vfsRespOf ()) h
                let r = msgAlloc 12
                if r > 0 then
                    msgWriteI32 r 0 1
                    msgWriteI32 r 4 n
                    msgWriteI32 r 8 h
                else bufRelease h
                r
            else
                let r = msgAlloc (8 + n)
                if r > 0 then
                    msgWriteI32 r 0 1
                    msgWriteI32 r 4 n
                    memCopy (msgPayload r + 8) (bufAddr h) n
                    vfsCopied <- vfsCopied + n
                bufRelease h
                r

    let fsWrite (ino: int) (offset: int) (dataAddr: int) (len: int) =
        let req = msgAlloc (16 + len)
        if req = 0 then -1
        else
        msgWriteI32 req 0 3  // FS_WRITE
        msgWriteI32 req 4 ino
        msgWriteI32 req 8 offset
        msgWriteI32 req 12 len
        let rp = msgPayload req + 16
        let mutable i = 0
        while i < len do
            ptrWrite8 (rp + i) (ptrRead8 (dataAddr + i))
            i <- i + 1
        let _ = ringTryWriteWake fsReqRing req
        let resp = sync (Recv fsRespRing) 0
        if resp <= 0 then -1
        else
        let status = msgReadI32 resp 0
        let written = if status = 1 then msgReadI32 resp 4 else -1
        msgRelease resp
        written

    // FS_WRITE handle mode: [3][ino][offset][len|1<<30][bufHandle]; the buf
    // is given to the FS proc (reader of fsReqRing), which releases it.
    let fsWriteH (ino: int) (offset: int) (h: int) (len: int) =
        let req = msgAlloc 20
        if req = 0 then
            bufRelease h
            -1
        else
        msgWriteI32 req 0 3
        msgWriteI32 req 4 ino
        msgWriteI32 req 8 offset
        msgWriteI32 req 12 (len ||| (1 <<< 30))
        msgWriteI32 req 16 h
        let _ = jfsGiveReader fsReqRing h
        let _ = ringTryWriteWake fsReqRing req
        let resp = sync (Recv fsRespRing) 0
        if resp <= 0 then -1
        else
        let status = msgReadI32 resp 0
        let written = if status = 1 then msgReadI32 resp 4 else -1
        msgRelease resp
        written

    let fsCreate (dirIno: int) (nameAddr: int) (nameLen: int) (typ: int) =
        let req = msgAlloc (16 + nameLen)
        if req = 0 then -1
        else
        msgWriteI32 req 0 4  // FS_CREATE
        msgWriteI32 req 4 dirIno
        msgWriteI32 req 8 nameLen
        msgWriteI32 req 12 typ
        let rp = msgPayload req + 16
        let mutable i = 0
        while i < nameLen do
            ptrWrite8 (rp + i) (ptrRead8 (nameAddr + i))
            i <- i + 1
        let _ = ringTryWriteWake fsReqRing req
        let resp = sync (Recv fsRespRing) 0
        if resp <= 0 then -1
        else
        let status = msgReadI32 resp 0
        let ino = if status = 1 then msgReadI32 resp 4 else -1
        msgRelease resp
        ino

    let fsDelete (dirIno: int) (nameAddr: int) (nameLen: int) =
        let req = msgAlloc (12 + nameLen)
        if req = 0 then 0
        else
        msgWriteI32 req 0 5  // FS_DELETE
        msgWriteI32 req 4 dirIno
        msgWriteI32 req 8 nameLen
        let rp = msgPayload req + 12
        let mutable i = 0
        while i < nameLen do
            ptrWrite8 (rp + i) (ptrRead8 (nameAddr + i))
            i <- i + 1
        let _ = ringTryWriteWake fsReqRing req
        let resp = sync (Recv fsRespRing) 0
        if resp <= 0 then 0
        else
        let status = msgReadI32 resp 0
        msgRelease resp
        status

    let fsMkdir (dirIno: int) (nameAddr: int) (nameLen: int) =
        let req = msgAlloc (12 + nameLen)
        if req = 0 then -1
        else
        msgWriteI32 req 0 6  // FS_MKDIR
        msgWriteI32 req 4 dirIno
        msgWriteI32 req 8 nameLen
        let rp = msgPayload req + 12
        let mutable i = 0
        while i < nameLen do
            ptrWrite8 (rp + i) (ptrRead8 (nameAddr + i))
            i <- i + 1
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

    let fsGetxattr (ino: int) (keyAddr: int) (keyLen: int) (valBuf: int) =
        let req = msgAlloc (12 + keyLen)
        if req = 0 then -1
        else
        msgWriteI32 req 0 10  // FS_GETXATTR
        msgWriteI32 req 4 ino
        msgWriteI32 req 8 keyLen
        let rp = msgPayload req + 12
        let mutable i = 0
        while i < keyLen do
            ptrWrite8 (rp + i) (ptrRead8 (keyAddr + i))
            i <- i + 1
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
        let rp2 = msgPayload resp + 8
        let mutable vi = 0
        while vi < valLen do
            ptrWrite8 (valBuf + vi) (ptrRead8 (rp2 + vi))
            vi <- vi + 1
        msgRelease resp
        valLen

    let fsSetxattr (ino: int) (keyAddr: int) (keyLen: int) (valAddr: int) (valLen: int) =
        let req = msgAlloc (16 + keyLen + valLen)
        if req = 0 then 0
        else
        msgWriteI32 req 0 11  // FS_SETXATTR
        msgWriteI32 req 4 ino
        msgWriteI32 req 8 keyLen
        msgWriteI32 req 12 valLen
        let rp = msgPayload req + 16
        let mutable i = 0
        while i < keyLen do
            ptrWrite8 (rp + i) (ptrRead8 (keyAddr + i))
            i <- i + 1
        let mutable j = 0
        while j < valLen do
            ptrWrite8 (rp + keyLen + j) (ptrRead8 (valAddr + j))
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
        let lc = ptrRead32 (capLabelCounts + capIdx * 4)
        if lc = 0 then 1  // root cap, no restrictions
        else
        let mutable effective = PERM_ALL
        let mutable li = 0
        let mutable off = ptrRead32 (capLabelOffsets + capIdx * 4)
        while li < lc do
            let labelLen = ptrRead8 (capLabelBuf + off)
            // Build key "p:" + label in vfsScratch
            ptrWrite8 vfsScratch 112  // 'p'
            ptrWrite8 (vfsScratch + 1) 58  // ':'
            let mutable ci = 0
            while ci < labelLen do
                ptrWrite8 (vfsScratch + 2 + ci) (ptrRead8 (capLabelBuf + off + 1 + ci))
                ci <- ci + 1
            let valLen = fsGetxattr targetIno vfsScratch (2 + labelLen) (vfsScratch + 128)
            if valLen > 0 then
                let p = ptrRead8 (vfsScratch + 128)
                effective <- effective &&& p
            off <- off + 1 + labelLen
            li <- li + 1
        if (effective &&& requiredBits) = requiredBits then 1 else 0

    // --- Path resolution ---
    // Resolve path starting from rootIno, component by component
    // pathAddr/pathLen: path string bytes
    // Returns inode or -1
    let vfsResolvePath (rootIno: int) (pathAddr: int) (pathLen: int) =
        let mutable ino = rootIno
        let mutable pos = 0
        let mutable ok = 1
        // Skip leading '/'
        if pathLen > 0 && ptrRead8 pathAddr = 47 then
            pos <- 1
        while pos < pathLen && ok = 1 do
            let mutable cLen = 0
            while pos + cLen < pathLen && ptrRead8 (pathAddr + pos + cLen) <> 47 do
                ptrWrite8 (pathBuf + cLen) (ptrRead8 (pathAddr + pos + cLen))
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
                let rp = msgPayload resp + 8
                let mutable pos = 0
                let mutable ci = 0
                while ci < count do
                    let kl = ptrRead8 (rp + pos)
                    let vl = ptrRead8 (rp + pos + 1)
                    // Check if key starts with "p:" (112, 58)
                    if kl >= 2 && ptrRead8 (rp + pos + 2) = 112 && ptrRead8 (rp + pos + 3) = 58 then
                        // Copy this p:* xattr to child
                        // Key is at rp+pos+2, val at rp+pos+2+kl
                        let _ = fsSetxattr childIno (rp + pos + 2) kl (rp + pos + 2 + kl) vl
                        ()
                    pos <- pos + 2 + kl + vl
                    ci <- ci + 1
            msgRelease resp

    // --- Propagate permissions down subtree ---
    // After SET_PERM on a dir, AND bits into all descendants
    let rec propagatePerm (dirIno: int) (labelKeyAddr: int) (labelKeyLen: int) (bits: int) =
        let resp = fsList dirIno
        if resp > 0 then
            let status = msgReadI32 resp 0
            if status = 1 then
                let count = msgReadI32 resp 4
                let rp = msgPayload resp + 8
                let mutable ei = 0
                while ei < count do
                    let entOff = ei * 64
                    let childIno = ptrRead32 (rp + entOff)
                    let childType = ptrRead16 (rp + entOff + 4)
                    let childNameLen = ptrRead16 (rp + entOff + 6) &&& 0xFFFF
                    // Skip "." and ".."
                    let b0 = ptrRead8 (rp + entOff + 8)
                    let isDot = if childNameLen = 1 && b0 = 46 then 1 else 0
                    let isDotDot = if childNameLen = 2 && b0 = 46 && ptrRead8 (rp + entOff + 9) = 46 then 1 else 0
                    if isDot = 0 && isDotDot = 0 then
                        // Read child's current perm
                        let mutable childBits = PERM_ALL
                        let vl = fsGetxattr childIno labelKeyAddr labelKeyLen (vfsScratch + 256)
                        if vl > 0 then
                            childBits <- ptrRead8 (vfsScratch + 256)
                        let newBits = childBits &&& bits
                        ptrWrite8 (vfsScratch + 256) newBits
                        let _ = fsSetxattr childIno labelKeyAddr labelKeyLen (vfsScratch + 256) 1
                        // Recurse into subdirs
                        if childType = VFS_TYPE_DIR then
                            propagatePerm childIno labelKeyAddr labelKeyLen newBits
                    ei <- ei + 1
            msgRelease resp

    // --- Create root capability (no labels = full access) ---
    ptrWrite32 (capRootInos + 0) 1  // root inode = 1
    ptrWrite32 (capLabelCounts + 0) 0  // no labels
    ptrWrite32 (capLabelOffsets + 0) 0
    capCount <- 1
    // Create root mount (mountId=0, capIdx=0, pid=0)
    ptrWrite32 (mountPids + 0) 0
    ptrWrite32 (mountCapIdxs + 0) 0
    mountCount <- 1

    putS "[VFS] root cap OK\n"

    // Wait for FS backend ready signal
    let fsReady = sync (Recv fsRespRing) 0
    putS "[VFS] fs ready="
    putd fsReady
    putS "\n"

    // --- VFS dispatch loop ---
    // Client request: [op:4][mountId:4][...params...]
    // Response: [status:4][...data...]
    bufCapStrict ()               // converted (track M): violations are denied
    ringSetReader fsRespRing      // bufs the FS proc returns are ours
    ringSetReader vfsReqRing      // clients give write bufs to the VFS
    putS "[VFS] dispatch loop\n"
    let mutable vfsRunning = 1
    while vfsRunning = 1 do
        let reqMsg = sync (vfsClientEvent vfsCliReq vfsCur vfsCliCount) 0
        if reqMsg > 0 then
            let op = msgReadI32 reqMsg 0
            let mountId = msgReadI32 reqMsg 4
            if op = 14 then
                // VFS_CONNECT: [op] -> [1][reqRing][respRing] (a fresh pair for
                // the caller; it registers as reader of respRing), [0] if full
                let resp = msgAlloc 24
                if resp > 0 then
                    let nq = if vfsCliCount < 9 then ringCreate 16 else 0
                    let ns = if nq <> 0 then ringCreate 16 else 0
                    if nq <> 0 && ns <> 0 then
                        vfsCliReq.[vfsCliCount] <- nq
                        vfsCliResp.[vfsCliCount] <- ns
                        vfsCliCount <- vfsCliCount + 1
                        msgWriteI32 resp 0 1
                        ptrWrite64 (msgPayload resp + 8) nq
                        ptrWrite64 (msgPayload resp + 16) ns
                    else
                        msgWriteI32 resp 0 0
                    let _ = ringTryWriteWake (vfsRespOf ()) resp
                    ()
                msgRelease reqMsg
            // Validate mount
            elif mountId < 0 || mountId >= mountCount then
                let resp = msgAlloc 4
                if resp > 0 then
                    msgWriteI32 resp 0 0
                    let _ = ringTryWriteWake (vfsRespOf ()) resp
                    ()
                msgRelease reqMsg
            else
            let capIdx = ptrRead32 (mountCapIdxs + mountId * 4)
            let rootIno = ptrRead32 (capRootInos + capIdx * 4)
            if op = 1 then
                // VFS_LOOKUP: [op][mountId][pathLen][path...]
                let pathLen = msgReadI32 reqMsg 8
                let pathAddr = msgPayload reqMsg + 12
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
                    let _ = ringTryWriteWake (vfsRespOf ()) resp
                    ()
                msgRelease reqMsg

            else if op = 2 then
                // VFS_READ: [op][mountId][ino][offset][len]
                let ino = msgReadI32 reqMsg 8
                let offset = msgReadI32 reqMsg 12
                let len = msgReadI32 reqMsg 16
                let ok = checkPerm capIdx ino PERM_READ
                let resp = if ok = 1 then vfsReadResp ino offset len else 0
                if ok = 1 && resp > 0 then
                    let _ = ringTryWriteWake (vfsRespOf ()) resp
                    ()
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                msgRelease reqMsg

            else if op = 3 then
                // VFS_WRITE: [op][mountId][ino][offset][len][data...]
                let ino = msgReadI32 reqMsg 8
                let offset = msgReadI32 reqMsg 12
                let len0 = msgReadI32 reqMsg 16
                let len = len0 &&& 0x3FFFFFFF
                let hmode = (len0 >>> 30) &&& 1
                let wh = if hmode = 1 then msgReadI32 reqMsg 20 else 0
                if hmode = 1 then
                    let _ = bufTake wh
                    ()
                let dataAddr = msgPayload reqMsg + 20
                let ok = checkPerm capIdx ino PERM_WRITE
                if ok = 0 && hmode = 1 then bufRelease wh
                if ok = 1 then
                    let written = if hmode = 1 then fsWriteH ino offset wh len else fsWrite ino offset dataAddr len
                    let resp = msgAlloc 8
                    if resp > 0 then
                        msgWriteI32 resp 0 (if written >= 0 then 1 else 0)
                        msgWriteI32 resp 4 (if written >= 0 then written else 0)
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                msgRelease reqMsg

            else if op = 4 then
                // VFS_CREATE: [op][mountId][dirIno][nameLen][type][name...]
                let dirIno = msgReadI32 reqMsg 8
                let nameLen = msgReadI32 reqMsg 12
                let typ = msgReadI32 reqMsg 16
                let nameAddr = msgPayload reqMsg + 20
                let ok = checkPerm capIdx dirIno PERM_CREATE
                if ok = 1 then
                    let ino = fsCreate dirIno nameAddr nameLen typ
                    if ino >= 0 then
                        inheritPerms dirIno ino
                    let resp = msgAlloc 8
                    if resp > 0 then
                        msgWriteI32 resp 0 (if ino >= 0 then 1 else 0)
                        msgWriteI32 resp 4 (if ino >= 0 then ino else 0)
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                msgRelease reqMsg

            else if op = 5 then
                // VFS_DELETE: [op][mountId][dirIno][nameLen][name...]
                let dirIno = msgReadI32 reqMsg 8
                let nameLen = msgReadI32 reqMsg 12
                let nameAddr = msgPayload reqMsg + 16
                let ok = checkPerm capIdx dirIno PERM_DELETE
                if ok = 1 then
                    let res = fsDelete dirIno nameAddr nameLen
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 res
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                msgRelease reqMsg

            else if op = 6 then
                // VFS_LIST: [op][mountId][dirIno]
                let dirIno = msgReadI32 reqMsg 8
                let ok = checkPerm capIdx dirIno PERM_READ
                if ok = 1 then
                    let resp = fsList dirIno
                    if resp > 0 then
                        // Forward backend response directly
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                msgRelease reqMsg

            else if op = 7 then
                // VFS_STAT: [op][mountId][ino]
                let ino = msgReadI32 reqMsg 8
                let ok = checkPerm capIdx ino PERM_READ
                if ok = 1 then
                    let resp = fsStat ino
                    if resp > 0 then
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                msgRelease reqMsg

            else if op = 10 then
                // VFS_DEFINE_SHARE: [op][mountId][dirIno][nameLen][name...]
                let dirIno = msgReadI32 reqMsg 8
                let nameLen = msgReadI32 reqMsg 12
                let nameAddr = msgPayload reqMsg + 16
                let ok = checkPerm capIdx dirIno PERM_WRITE
                if ok = 1 then
                    // Build key "s:" + name
                    ptrWrite8 (vfsScratch + 512) 115  // 's'
                    ptrWrite8 (vfsScratch + 513) 58   // ':'
                    let mutable si = 0
                    while si < nameLen do
                        ptrWrite8 (vfsScratch + 514 + si) (ptrRead8 (nameAddr + si))
                        si <- si + 1
                    // Set xattr with empty value (valLen=0)
                    let _ = fsSetxattr dirIno (vfsScratch + 512) (2 + nameLen) (vfsScratch + 512) 0
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 1
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                msgRelease reqMsg

            else if op = 11 then
                // VFS_SET_PERM: [op][mountId][ino][nameLen][bits][name...]
                let ino = msgReadI32 reqMsg 8
                let nameLen = msgReadI32 reqMsg 12
                let bits = msgReadI32 reqMsg 16
                let nameAddr = msgPayload reqMsg + 20
                let ok = checkPerm capIdx ino PERM_WRITE
                if ok = 1 then
                    // Build key "p:" + name
                    ptrWrite8 (vfsScratch + 512) 112  // 'p'
                    ptrWrite8 (vfsScratch + 513) 58   // ':'
                    let mutable si = 0
                    while si < nameLen do
                        ptrWrite8 (vfsScratch + 514 + si) (ptrRead8 (nameAddr + si))
                        si <- si + 1
                    let labelKeyAddr = vfsScratch + 512
                    let labelKeyLen = 2 + nameLen
                    // Write perm byte
                    ptrWrite8 (vfsScratch + 640) bits
                    let _ = fsSetxattr ino labelKeyAddr labelKeyLen (vfsScratch + 640) 1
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
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                msgRelease reqMsg

            else if op = 12 then
                // VFS_MAKE_CAP: [op][mountId][dirIno][nameLen][name...]
                let dirIno = msgReadI32 reqMsg 8
                let nameLen = msgReadI32 reqMsg 12
                let nameAddr = msgPayload reqMsg + 16
                let ok = checkPerm capIdx dirIno PERM_READ
                if ok = 1 then
                    // Walk up ".." to find s:NAME definition
                    ptrWrite8 (vfsScratch + 512) 115  // 's'
                    ptrWrite8 (vfsScratch + 513) 58   // ':'
                    let mutable si = 0
                    while si < nameLen do
                        ptrWrite8 (vfsScratch + 514 + si) (ptrRead8 (nameAddr + si))
                        si <- si + 1
                    let sKeyLen = 2 + nameLen
                    let sKeyAddr = vfsScratch + 512
                    // Search from dirIno upward
                    let mutable searchIno = dirIno
                    let mutable found = 0
                    let mutable depth = 0
                    while found = 0 && depth < 64 do
                        let vl = fsGetxattr searchIno sKeyAddr sKeyLen (vfsScratch + 640)
                        if vl >= 0 then
                            found <- 1
                        else
                            // Go up: lookup ".."
                            ptrWrite8 (vfsScratch + 700) 46  // '.'
                            ptrWrite8 (vfsScratch + 701) 46  // '.'
                            let parentIno = fsLookup searchIno (vfsScratch + 700) 2
                            if parentIno < 0 || parentIno = searchIno then
                                depth <- 64  // stop
                            else
                                searchIno <- parentIno
                        depth <- depth + 1
                    if found = 1 && capCount < 64 then
                        let ci = capCount
                        ptrWrite32 (capRootInos + ci * 4) dirIno
                        ptrWrite32 (capLabelCounts + ci * 4) 1
                        ptrWrite32 (capLabelOffsets + ci * 4) capLabelBufOff
                        // Store label: [len][chars...]
                        ptrWrite8 (capLabelBuf + capLabelBufOff) nameLen
                        let mutable li = 0
                        while li < nameLen do
                            ptrWrite8 (capLabelBuf + capLabelBufOff + 1 + li) (ptrRead8 (nameAddr + li))
                            li <- li + 1
                        capLabelBufOff <- capLabelBufOff + 1 + nameLen
                        capCount <- capCount + 1
                        let resp = msgAlloc 8
                        if resp > 0 then
                            msgWriteI32 resp 0 1
                            msgWriteI32 resp 4 ci
                            let _ = ringTryWriteWake (vfsRespOf ()) resp
                            ()
                    else
                        let resp = msgAlloc 4
                        if resp > 0 then
                            msgWriteI32 resp 0 0
                            let _ = ringTryWriteWake (vfsRespOf ()) resp
                            ()
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                msgRelease reqMsg

            else if op = 13 then
                // VFS_MOUNT: [op][mountId][capId]
                let capId = msgReadI32 reqMsg 8
                if capId >= 0 && capId < capCount && mountCount < 32 then
                    let mi = mountCount
                    ptrWrite32 (mountPids + mi * 4) 0
                    ptrWrite32 (mountCapIdxs + mi * 4) capId
                    mountCount <- mountCount + 1
                    let resp = msgAlloc 8
                    if resp > 0 then
                        msgWriteI32 resp 0 1
                        msgWriteI32 resp 4 mi
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                else
                    let resp = msgAlloc 4
                    if resp > 0 then
                        msgWriteI32 resp 0 0
                        let _ = ringTryWriteWake (vfsRespOf ()) resp
                        ()
                msgRelease reqMsg

            else
                let resp = msgAlloc 4
                if resp > 0 then
                    msgWriteI32 resp 0 0
                    let _ = ringTryWriteWake (vfsRespOf ()) resp
                    ()
                msgRelease reqMsg
        () // end while iteration

// ---------------------------------------------------------------------------
// Client-side test of the handle paths (track M): VFS_CONNECT gives this proc
// its own ring pair; on it, a 1000-byte handle-mode VFS_WRITE at offset 14
// (the buf is given to the VFS, which passes it on to the FS proc) and a
// handle-mode VFS_READ of the same range (the reply buf is given to us).
// Prints "[VFS-T] connect=1 hwrite=1000 hread=1000 match=1".
let mutable vfsTestPair = 0   // scratch page (int words only)

let vfsTxn (req: int) (resp: int) (m: int) : int =
    let _ = ringTryWriteWake req m
    sync (Recv resp) 0

let vfsTestConnect (req: int) (resp: int) : int =
    let m = msgAlloc 8
    if m = 0 then 0
    else
        msgWriteI32 m 0 14
        msgWriteI32 m 4 0
        let r = vfsTxn req resp m
        if r <= 0 then 0
        else
            let ok = msgReadI32 r 0
            let pair = if ok = 1 then msgPayload r + 8 else 0
            if pair <> 0 then
                ptrWrite64 (vfsTestPair) (ptrRead64 pair)
                ptrWrite64 (vfsTestPair + 8) (ptrRead64 (pair + 8))
            msgRelease r
            ok

let vfsTestHWrite (req: int) (resp: int) (ino: int) (n: int) : int =
    let h = bufAlloc n
    if h = 0 then -1
    else
        let mutable i = 0
        while i < n do
            bufWr8 h i (65 + (i % 26))
            i <- i + 1
        bufSetLen h n
        let _ = bufGiveTo h (ringReaderSerial req)
        let m = msgAlloc 24
        if m = 0 then -1
        else
            msgWriteI32 m 0 3
            msgWriteI32 m 4 0
            msgWriteI32 m 8 ino
            msgWriteI32 m 12 14
            msgWriteI32 m 16 (n ||| (1 <<< 30))
            msgWriteI32 m 20 h
            let r = vfsTxn req resp m
            if r <= 0 then -1
            else
                let w = if msgReadI32 r 0 = 1 then msgReadI32 r 4 else -1
                msgRelease r
                w

let vfsTestHRead (req: int) (resp: int) (ino: int) (n: int) : int =
    let m = msgAlloc 20
    if m = 0 then -1
    else
        msgWriteI32 m 0 2
        msgWriteI32 m 4 0
        msgWriteI32 m 8 ino
        msgWriteI32 m 12 14
        msgWriteI32 m 16 (n ||| (1 <<< 30))
        let r = vfsTxn req resp m
        if r <= 0 then -1
        else
            let st = msgReadI32 r 0
            let got = if st = 1 then msgReadI32 r 4 else -1
            let h = if st = 1 then msgReadI32 r 8 else 0
            msgRelease r
            if h <> 0 then
                let _ = bufTake h
                let mutable bad = 0
                let mutable i = 0
                while i < got do
                    if bufRd8 h i <> 65 + (i % 26) then bad <- bad + 1
                    i <- i + 1
                ptrWrite64 (vfsTestPair + 16) bad
                bufRelease h
            got

let vfsTestHandles (req0: int) (resp0: int) (ino: int) =
    vfsTestPair <- pageAlloc ()
    let c = if vfsTestPair <> 0 then vfsTestConnect req0 resp0 else 0
    let req = if c = 1 then ptrRead64 vfsTestPair else req0
    let resp = if c = 1 then ptrRead64 (vfsTestPair + 8) else resp0
    ringSetReader resp
    let w = vfsTestHWrite req resp ino 1000
    ptrWrite64 (vfsTestPair + 16) -1
    let r = vfsTestHRead req resp ino 1000
    let bad = ptrRead64 (vfsTestPair + 16)
    putS "[VFS-T] connect="
    putd c
    putS " hwrite="
    putd w
    putS " hread="
    putd r
    putS " match="
    putd (if r = 1000 && bad = 0 then 1 else 0)
    nl ()
