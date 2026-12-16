[<AutoOpen>]
module GtMain

// GT proc request loop, start-up and the client call helpers (track J3);
// split from gt_proc.fs so gt_comp.fs (compositor ops) sits in between.

let gtA (m: int) (i: int) = msgReadI32 m (4 + 4 * i)
let gtA64 (m: int) (i: int) = (msgReadI32 m (4 + 4 * i)) ||| ((msgReadI32 m (8 + 4 * i)) <<< 32)

let gtDoExec (m: int) =
    let cid = gtA m 0
    let eng = gtA m 1
    if gtCliOk cid = 0 || eng < 0 || eng > 1 then -1
    else
    let bos : int[] = Array.zeroCreate 6
    bos.[0] <- gtA m 2
    let n = gtA m 5
    let mutable k = 0
    while k < n && k < 5 do
        bos.[k + 1] <- gtA m (6 + k)
        k <- k + 1
    let mutable ok = 1
    k <- 0
    while k <= n && k < 6 do
        if boValid bos.[k] = 0 then ok <- 0
        k <- k + 1
    if ok = 0 then -1
    else gtSubmitBatch gtCliCtx.[cid * 2 + eng] (gtA64 m 3) bos (if n + 1 > 6 then 6 else n + 1)

let gtDoFill (m: int) =
    let bo = gtA m 0
    if boValid bo = 0 || boIsChunked bo = 1 then -1
    else
    let bas = boDmaAddr bo (gtA m 1)
    gtBlitFill bas (boSize bo - gtA m 1) (gtA m 2) (gtA m 3) (gtA m 4) (gtA m 5) (gtA m 6) (gtA m 7) (boCache bo) bo

let gtDoCopy (m: int) =
    let sbo = gtA m 0
    let dbo = gtA m 5
    if boValid sbo = 0 || boValid dbo = 0 || boIsChunked sbo = 1 || boIsChunked dbo = 1 then -1
    else
    let s = boDmaAddr sbo (gtA m 1)
    let d = boDmaAddr dbo (gtA m 6)
    gtBlitCopy s (boSize sbo - gtA m 1) (gtA m 2) (gtA m 3) (gtA m 4) d (boSize dbo - gtA m 6) (gtA m 7) (gtA m 8) (gtA m 9) (gtA m 10) (gtA m 11) sbo dbo

let gtHandleOld (m: int) =
    let op = msgReadI32 m 0
    let ring = msgReadI64 m 56
    let mutable r = 0
    let mutable r2 = 0
    let mutable deferred = 0
    if op = GT_OPEN then r <- gtCliOpen ()
    elif op = GT_BO_NEW then
        let dev = if gtA m 3 > 0 then gtA m 3 else gtDev
        r <- if gtCliOk (gtA m 0) = 1 && (gdCopyKind dev) = 1 then boCreate gtDevOps dev (gtA m 1) (gtA m 2) else 0
        if r > 0 then gtBoAdopt (gtA m 0) r
    elif op = GT_BO_MAP then
        let va = gtCliMap (gtA m 0) (gtA m 1)
        r <- va &&& gpuM32
        r2 <- va >>> 32
    elif op = GT_BO_UNMAP then r <- gtCliUnmap (gtA m 0) (gtA m 1)
    elif op = GT_EXEC then r <- gtDoExec m
    elif op = GT_FILL then r <- gtDoFill m
    elif op = GT_COPY then r <- gtDoCopy m
    elif op = GT_FILL_PHYS then
        r <- gtBlitFill (gtA64 m 0) (gtA m 2 * 1024) (gtA m 3) (gtA m 4) (gtA m 5) (gtA m 6) (gtA m 7) (gtA m 8) (if gtA m 9 = 1 then BO_CACHE_UC else BO_CACHE_WB) 0
    elif op = GT_WAIT then
        let f = gtA m 0
        gtSvc ()                        // faults / retire before answering
        if gpuFenceDone f = 1 then r <- gtFenceStatus f
        else
            gtAddWaiter f ring
            deferred <- 1
    elif op = GT_CLOSE then
        let cid = gtA m 0
        if gtCliOk cid = 0 then r <- 0
        else
            gtCloseCid.[cid] <- 1
            gtCloseRing.[cid] <- ring
            deferred <- 1
    elif op = GT_STATS then
        gtStatsPrint ()
        r <- 1
    elif op = GT_BO_MIGRATE then r <- boMigrate gtDevOps (gtA m 0) (gtA m 1)
    elif op = GT_BO_INFO then
        let b = gtA m 0
        r <- boField b boOCur ||| (boRefs b <<< 8) ||| (boField b boOPins <<< 16)
    elif op = GT_TEST_FAULT then
        gtsInjectFault <- gtsTestKnob
        r <- gtsTestKnob
    elif op = GT_SET_HANG_US then
        gtHangUs <- gtA m 0
        r <- 1
    else r <- 0
    msgRelease m
    if deferred = 0 then gtReply ring r r2

// Typed compositor requests (kinds 0x03xx, gt_comp.fs) or the original
// int-slot protocol (ops 1..14).
let gtHandle (m: int) =
    let kind = gtMsgKind m
    if kind >= 0x0300 && kind < 0x0400 then
        gtsServe m
        msgRelease m
    else gtHandleOld m

let gtProcMain () =
    gpuDevSetOwner gtDev (getMyPid ())
    gtInit ()
    // ADL-P (i915 default: GuC submission): firmware from the ESP
    if gtUp = 1 && gtInfo.Guc = 1 then gtGucBringUp "i915/adlp_guc_70.bin" "i915/tgl_huc.bin"
    if gtWantIrq = 1 && gtUp = 1 then gtIrqArm ()
    putS "[GT-P] started irq="
    putd gtIrqOn
    nl ()
    let req = gtReqRing
    let flag = gtIrqFlag
    let mutable running = 1
    while running = 1 do
        // Without the GT interrupt (or while it is not armed) poll every
        // 100 us while the GPU has work; block otherwise.
        let busy = gtAnyBusy () ||| gtsQBusy () ||| (if gtGuc = 1 then gucPending () else 0)
        // With the GT interrupt armed the poll is only a safety net.
        let tmo = if busy = 1 || gtWaitN > 0 then gtUs (if gtIrqOn = 1 then 2000 else 100) else 0
        let m = sync (Choose(Recv req, Wrap(WaitFlag flag, fun _ -> 1))) tmo
        if m > 1 then gtHandle m
        if m = 1 then gtIrqs <- gtIrqs + 1
        gtSvc ()
        gtsQPollAll ()
        if gtGuc = 1 then gucService ()     // parts queued just now go to the GuC
        gtWaitersPoll ()

// Assemble the GT ISR handshake (gt_intel.fs gtEmitIsrGt) into its own page.
let gtIsrBytesBuild () =
    let pg = pageAlloc ()
    if pg <> 0 then
        let save = intelEmitP
        intelEmitP <- pg
        gtEmitIsrGt ()
        let n = intelEmitP - pg
        intelEmitP <- save
        if n > 0 && n <= 2048 then
            intelIsrExtraAddr <- pg
            intelIsrExtraLen <- n

// Start the GT owner proc (Intel GPU bound).
let gtStart () =
    if intelBar0 <> 0 && gtProcPid < 0 then
        // generic BO layer (tables only) + this device
        gpuBoInit ()
        gtDev <- gpuDevRegister GPU_DEV_IGPU_INTEL GPU_DF_SYS_COHERENT
        gdSetCopyKind gtDev (1)
        gtReqRing <- ringCreate 64
        let pg = pageAlloc ()
        if pg <> 0 && gtReqRing <> 0 then
            memzero pg 4096
            gtIrqFlag <- pg
            gtIrqFlagPage <- pg
            // GT interrupt: our handshake bytes (position independent) go
            // into a page of ours as data; J's stub builder copies them into
            // the MSI stub (intelIsrExtraAddr/Len, no closure crosses procs).
            // Armed by the GT proc after bring-up.
            gtIsrBytesBuild ()
            gtWantIrq <- if intelIsrExtraLen > 0 then intelRebuildIsr () else 0
            gtProcPid <- spawnWith 0 0 50 (fun () -> gtProcMain ())
            putS "[GT] owner proc pid="
            putd gtProcPid
            nl ()

// ============================================================================
// Client side (any proc).  Each client proc owns a reply ring.
// ============================================================================
let gtcRingNew () = ringCreate 16
let gtSx32 (v: int) = (v <<< 32) >>> 32

let gtcCall (rr: int) (op: int) (args: int[]) (n: int) =
    let m = msgAlloc 64
    if m <= 0 || gtReqRing = 0 then -1
    else
    msgWriteI32 m 0 op
    let mutable i = 0
    while i < 13 do
        msgWriteI32 m (4 + 4 * i) (if i < n then args.[i] else 0)
        i <- i + 1
    msgWriteI64 m 56 rr
    if ringTryWriteWake gtReqRing m <> 1 then
        msgRelease m
        -1
    else
    let resp = sync (Recv rr) 0
    let v = gtSx32 (msgReadI32 resp 0)
    msgRelease resp
    v

let gtcCall2 (rr: int) (op: int) (args: int[]) (n: int) (hiOut: int[]) =
    let m = msgAlloc 64
    if m <= 0 || gtReqRing = 0 then -1
    else
    msgWriteI32 m 0 op
    let mutable i = 0
    while i < 13 do
        msgWriteI32 m (4 + 4 * i) (if i < n then args.[i] else 0)
        i <- i + 1
    msgWriteI64 m 56 rr
    if ringTryWriteWake gtReqRing m <> 1 then
        msgRelease m
        -1
    else
    let resp = sync (Recv rr) 0
    let v = msgReadI32 resp 0
    hiOut.[0] <- msgReadI32 resp 4
    msgRelease resp
    v
