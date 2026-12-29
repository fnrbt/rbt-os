#load "../os/cap_rpc.fs"
#load "../services/storage/block_lease.fs"
#load "../services/storage/block_pool.fs"
#load "../os/user_process.fs"
#load "../os/shm.fs"
#load "../os/chan.fs"
#load "../services/storage/block_cap.fs"

open System

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let expectShmOk (name: string) (r: Shm.ShmResult<'T>) : 'T =
    match r with
    | Shm.Ok v ->
        passed <- passed + 1
        v
    | Shm.Err e ->
        failed <- failed + 1
        failwithf "FAIL: %s expected Shm.Ok, got Err %A" name e

let expectShmErr (name: string) (want: Shm.ShmError) (r: Shm.ShmResult<'T>) =
    match r with
    | Shm.Err e when e = want -> passed <- passed + 1
    | other ->
        failed <- failed + 1
        printfn "FAIL: %s expected Shm.Err %A, got %A" name want other

let expectBlkOk (name: string) (r: BlockCap.BlockResult<'T>) : 'T =
    match r with
    | BlockCap.Ok v ->
        passed <- passed + 1
        v
    | BlockCap.Err e ->
        failed <- failed + 1
        failwithf "FAIL: %s expected BlockCap.Ok, got Err %A" name e

let expectBlkErr (name: string) (want: BlockCap.BlockError) (r: BlockCap.BlockResult<'T>) =
    match r with
    | BlockCap.Err e when e = want -> passed <- passed + 1
    | other ->
        failed <- failed + 1
        printfn "FAIL: %s expected BlockCap.Err %A, got %A" name want other

let makeBytes (seed: byte) (len: int) : byte[] =
    Array.init len (fun i -> byte ((int seed * 31 + i * 17 + (i >>> 8) * 7) &&& 0xFF))

let bytesEqual (a: byte[]) (aOff: int) (b: byte[]) (bOff: int) (len: int) : bool =
    let mutable ok = true
    for i = 0 to len - 1 do
        if a.[aOff + i] <> b.[bOff + i] then ok <- false
    ok

let wrU32LE (buf: byte[]) (off: int) (v: uint32) =
    buf.[off]     <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let wrI64LE (buf: byte[]) (off: int) (v: int64) =
    wrU32LE buf off (uint32 (v &&& 0xFFFFFFFFL))
    wrU32LE buf (off + 4) (uint32 ((v >>> 32) &&& 0xFFFFFFFFL))

// Helper to spawn a minimal UserProcess in HOST_TEST.
let makeTestProc (d: UserProcess.Domain) : UserProcess.UserProc =
    let codeVa = UserProcess.userWindowBase + 0x10000L
    let segs : UserProcess.SegmentSpec[] = [|
        { UserVa = codeVa; Pages = 1; Kind = UserProcess.CodeRx; InitialBytes = None }
    |]
    match UserProcess.spawn d segs codeVa UserProcess.defaultStackVa with
    | Ok p -> p
    | Error e -> failwithf "spawn failed: %A" e

// ============================================================================
// 1. Shm/1 unit tests
// ============================================================================
printfn "--- Shm/1 ---"
let root = UserProcess.createRoot 64 4
let procA = makeTestProc root
let procB = makeTestProc root

let shm1 = expectShmOk "shm create 3 pages" (Shm.create root 3 Shm.fullRights)
check "shm pageCount = 3" (Shm.pageCount shm1 = 3)
check "shm sizeBytes = 12288" (Shm.sizeBytes shm1 = 12288L)
check "shm refCount = 1" (Shm.refCount shm1 = 1)
check "shm domain budget charged" (root.UsedPages = 4 + 3) // 2 procs * 2 pages + 3 shm
let baseUsedAfterShm1 = root.UsedPages

// Unaligned cross-page write + read.
let pat1 = makeBytes 0x5Auy 5000
expectShmOk "shm cross-page write" (Shm.writeBytes shm1 3000L pat1 0 pat1.Length)
let out1 = Array.zeroCreate<byte> pat1.Length
expectShmOk "shm cross-page read" (Shm.readBytes shm1 3000L out1 0 out1.Length)
check "shm cross-page data matches" (bytesEqual pat1 0 out1 0 pat1.Length)

// framePtr checks.
let pg1 = expectShmOk "shm framePtr page 1" (Shm.framePtr shm1 1)
check "shm framePtr length 4096" (pg1.Length = 4096)
check "shm framePtr reflects write" (pg1.[0] = pat1.[1096])
expectShmErr "shm framePtr oob neg" Shm.OutOfBounds (Shm.framePtr shm1 -1)
expectShmErr "shm framePtr oob hi" Shm.OutOfBounds (Shm.framePtr shm1 3)

// Rights mask validation.
expectShmErr "shm rightsOfMask rejects unknown bit" Shm.InvalidArg (Shm.rightsOfMask 0x10)
let rOk = expectShmOk "shm rightsOfMask valid" (Shm.rightsOfMask (Shm.RightRead ||| Shm.RightSeal))
check "shm rightsOfMask bits" (rOk.CanRead && not rOk.CanWrite && rOk.CanSeal)

// Bounds checks.
expectShmErr "shm read neg offset" Shm.OutOfBounds (Shm.readBytes shm1 -1L out1 0 1)
expectShmErr "shm read past end" Shm.OutOfBounds (Shm.readBytes shm1 12280L out1 0 16)
expectShmErr "shm write past end" Shm.OutOfBounds (Shm.writeBytes shm1 12288L pat1 0 1)
expectShmErr "shm read bad dstOff" Shm.InvalidArg (Shm.readBytes shm1 0L out1 -1 1)
expectShmErr "shm write bad len" Shm.InvalidArg (Shm.writeBytes shm1 0L pat1 0 -5)
expectShmOk "shm zero-len read" (Shm.readBytes shm1 12288L [||] 0 0)
expectShmOk "shm zero-len write" (Shm.writeBytes shm1 12288L [||] 0 0)

// Attenuate read-only & cannot escalate.
let shm1Ro = expectShmOk "shm attenuateReadOnly" (Shm.attenuateReadOnly shm1)
check "shm refCount = 2 after attenuate" (Shm.refCount shm1 = 2)
expectShmOk "shm ro read ok" (Shm.readBytes shm1Ro 3000L out1 0 pat1.Length)
expectShmErr "shm ro write rejected" Shm.ReadOnly (Shm.writeBytes shm1Ro 0L pat1 0 4)
expectShmErr "shm ro seal rejected" Shm.Denied (Shm.seal shm1Ro)
let shm1RoEscalated = expectShmOk "shm attenuate no escalate" (Shm.attenuate shm1Ro Shm.fullRights)
check "shm no escalate kept ro" (not shm1RoEscalated.Rights.CanWrite && not shm1RoEscalated.Rights.CanSeal && shm1RoEscalated.Rights.CanRead)
expectShmErr "shm escalated write rejected" Shm.ReadOnly (Shm.writeBytes shm1RoEscalated 0L pat1 0 4)

// Map enforcement (strict W^X + rights + sealed).
let mapVa1 = UserProcess.userWindowBase + 0x20000000L
let mapVa2 = UserProcess.userWindowBase + 0x20010000L
let mapVa3 = UserProcess.userWindowBase + 0x20020000L
expectShmErr "shm ro map RW rejected" Shm.ReadOnly (Shm.mapInto shm1Ro procA mapVa1 0 1 UserProcess.ReadWrite)
expectShmErr "shm unsealed map RX rejected (W^X)" Shm.Denied (Shm.mapInto shm1 procA mapVa1 0 1 UserProcess.ExecRead)
ignore (expectShmOk "shm rw map RW ok" (Shm.mapInto shm1 procA mapVa1 0 2 UserProcess.ReadWrite))
ignore (expectShmOk "shm ro map RO ok" (Shm.mapInto shm1Ro procB mapVa2 0 2 UserProcess.ReadOnly))
expectShmErr "shm map oob offset" Shm.OutOfBounds (Shm.mapInto shm1 procB mapVa3 2 2 UserProcess.ReadOnly)

// Seal immutability across ALL caps sharing core (strict cross-process W^X: reject while RW mapped).
let shm1Clone = expectShmOk "shm clone" (Shm.clone shm1)
check "shm activeRwMapCount = 1 while RW mapped" (Shm.activeRwMapCount shm1 = 1)
expectShmErr "shm seal rejected while RW mapped" Shm.Denied (Shm.seal shm1)
check "unmap 1 before seal" (UserProcess.unmapSharedRegion procA mapVa1 = Ok ())
check "shm activeRwMapCount = 0 after unmap" (Shm.activeRwMapCount shm1 = 0)
expectShmOk "shm seal ok" (Shm.seal shm1)
check "shm isSealed true" (Shm.isSealed shm1 && Shm.isSealed shm1Clone && Shm.isSealed shm1Ro)
expectShmOk "shm seal idempotent" (Shm.seal shm1)
check "shm sealed effectiveRights clears Write & sets Sealed"
    ((Shm.effectiveRightsMask shm1 &&& Shm.RightWrite) = 0 &&
     (Shm.effectiveRightsMask shm1 &&& Shm.StatusSealed) <> 0 &&
     (Shm.effectiveRightsMask shm1 &&& Shm.RightRead) <> 0)
expectShmErr "shm write after seal rejected (orig)" Shm.Sealed (Shm.writeBytes shm1 0L pat1 0 4)
expectShmErr "shm write after seal rejected (clone)" Shm.Sealed (Shm.writeBytes shm1Clone 0L pat1 0 4)
expectShmErr "shm map RW after seal rejected" Shm.Sealed (Shm.mapInto shm1 procB mapVa3 0 1 UserProcess.ReadWrite)
ignore (expectShmOk "shm sealed map RX allowed" (Shm.mapInto shm1Ro procB mapVa3 0 1 UserProcess.ExecRead))
expectShmOk "shm read after seal ok" (Shm.readBytes shm1Clone 3000L out1 0 pat1.Length)
check "shm data intact after seal" (bytesEqual pat1 0 out1 0 pat1.Length)

// Unmap & dispatchRVal for Shm/1.
let (rpcSz, _) = Shm.dispatchRVal shm1 "size" CapRpc.REmpty
check "shm rpc size" (rpcSz = CapRpc.RWord 12288L)
let (rpcR, _) = Shm.dispatchRVal shm1 "rights" CapRpc.REmpty
check "shm rpc rights sealed" (match rpcR with CapRpc.RWord m -> (int m &&& Shm.StatusSealed) <> 0 && (int m &&& Shm.RightWrite) = 0 | _ -> false)
let (rpcSeal, _) = Shm.dispatchRVal shm1 "seal" CapRpc.REmpty
check "shm rpc seal ok" (rpcSeal = CapRpc.RBool true)
let (rpcAtt, rpcAttCap) = Shm.dispatchRVal shm1 "attenuate_ro" CapRpc.REmpty
check "shm rpc attenuate_ro ok" (rpcAtt = CapRpc.REmpty && rpcAttCap.IsSome)
match rpcAttCap with
| Some c ->
    check "shm rpc attenuated is RO" (not c.Rights.CanWrite && not c.Rights.CanSeal && c.Rights.CanRead)
    Shm.release c
| None -> ()
let (rpcBad, _) = Shm.dispatchRVal shm1 "size" (CapRpc.RWord 1L)
check "shm rpc bad arg" (rpcBad = CapRpc.RError 3)
let (rpcUnk, _) = Shm.dispatchRVal shm1 "nope" CapRpc.REmpty
check "shm rpc unknown" (rpcUnk = CapRpc.RError 2)

// Revoke immediately invalidates all caps; budget returns once mappings unmap.
Shm.revoke shm1
expectShmErr "shm read after revoke" Shm.Revoked (Shm.readBytes shm1Clone 0L out1 0 4)
expectShmErr "shm write after revoke" Shm.Revoked (Shm.writeBytes shm1 0L pat1 0 4)
expectShmErr "shm seal after revoke" Shm.Revoked (Shm.seal shm1)
expectShmErr "shm attenuate after revoke" Shm.Revoked (Shm.attenuateReadOnly shm1Clone)
expectShmErr "shm map after revoke" Shm.Revoked (Shm.mapInto shm1Clone procA (UserProcess.userWindowBase + 0x20030000L) 0 1 UserProcess.ReadOnly)
let (rpcRev, _) = Shm.dispatchRVal shm1Clone "size" CapRpc.REmpty
check "shm rpc revoked" (rpcRev = CapRpc.RError 5)
// Unmap remaining 2 mappings -> SharedRegion refcount hits 0 and returns 3 pages.
check "unmap 2" (UserProcess.unmapSharedRegion procB mapVa2 = Ok ())
check "unmap 3" (UserProcess.unmapSharedRegion procB mapVa3 = Ok ())
check "shm budget returned after revoke+unmap" (root.UsedPages = baseUsedAfterShm1 - 3)
// Idempotent release of all handles.
Shm.release shm1
Shm.release shm1
Shm.release shm1Ro
Shm.release shm1RoEscalated
Shm.release shm1Clone
check "shm refCount = 0 after all releases" (Shm.refCount shm1 = 0)

// Handle table isolation & transferHandle.
let usedBeforeHT = root.UsedPages
let hCap = expectShmOk "shm ht create" (Shm.create root 2 Shm.fullRights)
let ownerA = 100L
let ownerB = 200L
let hA = Shm.registerHandle ownerA hCap
check "shm ht lookup ownerA ok" (Shm.lookupHandle ownerA hA).IsSome
check "shm ht lookup ownerB denied" (Shm.lookupHandle ownerB hA).IsNone
check "shm ht close ownerB denied" (not (Shm.closeHandle ownerB hA))
expectShmErr "shm ht transfer wrong owner" Shm.NotFound (Shm.transferHandle ownerB hA ownerA)
let hB = expectShmOk "shm ht transfer A->B" (Shm.transferHandle ownerA hA ownerB)
check "shm ht old handle invalidated" (Shm.lookupHandle ownerA hA).IsNone
check "shm ht new handle owned by B" (Shm.lookupHandle ownerB hB).IsSome
check "shm ht refCount unchanged on transfer" (Shm.refCount hCap = 1)
check "shm ht close ownerB ok" (Shm.closeHandle ownerB hB)
check "shm ht double close false" (not (Shm.closeHandle ownerB hB))
check "shm ht budget returned on close" (root.UsedPages = usedBeforeHT)

// closeAllForOwner.
let c1 = expectShmOk "shm closeAll c1" (Shm.create root 1 Shm.fullRights)
let c2 = expectShmOk "shm closeAll c2" (Shm.create root 1 Shm.fullRights)
let ownerC = 300L
let hc1 = Shm.registerHandle ownerC c1
let hc2 = Shm.registerHandle ownerC c2
check "shm closeAll charged 2" (root.UsedPages = usedBeforeHT + 2)
Shm.closeAllForOwner ownerC
check "shm closeAll cleared hc1/hc2" ((Shm.lookupHandle ownerC hc1).IsNone && (Shm.lookupHandle ownerC hc2).IsNone)
check "shm closeAll budget returned" (root.UsedPages = usedBeforeHT)

// Non-canonical int64 handles must not alias a live entry after narrowing.
let forgedHandles (h: int64) : int64 list =
    [ h + 0x100000000L
      h + 0x7FFFFFFF00000000L
      h ||| Int64.MinValue
      h - 0x100000000L
      Int64.MaxValue
      Int64.MinValue
      0L
      -1L ]
let forgeOwner = 400L
let forgeH = Shm.registerHandle forgeOwner (expectShmOk "shm forge create" (Shm.create root 1 Shm.fullRights))
for f in forgedHandles forgeH do
    check (sprintf "shm forged lookup 0x%x" f) (Shm.lookupHandle forgeOwner f).IsNone
    check (sprintf "shm forged close 0x%x" f) (not (Shm.closeHandle forgeOwner f))
    expectShmErr (sprintf "shm forged transfer 0x%x" f) Shm.NotFound (Shm.transferHandle forgeOwner f 401L)
check "shm real handle survives forgeries" (Shm.lookupHandle forgeOwner forgeH).IsSome
check "shm real handle closes" (Shm.closeHandle forgeOwner forgeH)

// Seal versus RW aliases, including dual-exec and NoAccess reservations.
let sealVa1 = UserProcess.userWindowBase + 0x20040000L
let sealVa2 = UserProcess.userWindowBase + 0x20050000L
let protect va perm = UserProcess.protectPages procA va 1 perm
let unmapA va = UserProcess.unmapSharedRegion procA va
let denied : Result<unit, UserProcess.UserProcessError> = Error UserProcess.Denied

let dual = expectShmOk "dual create" (Shm.createWithDualExec root 1 Shm.fullRights true)
ignore (expectShmOk "dual map RW" (Shm.mapInto dual procA sealVa1 0 1 UserProcess.ReadWrite))
ignore (expectShmOk "dual map RX" (Shm.mapInto dual procA sealVa2 0 1 UserProcess.ExecRead))
expectShmErr "dual seal denied while RW mapped" Shm.Denied (Shm.seal dual)
check "dual RW -> NoAccess" (protect sealVa1 UserProcess.NoAccess = Ok ())
expectShmErr "dual seal denied while RW alias is parked" Shm.Denied (Shm.seal dual)
check "dual not sealed by denied attempts" (not (Shm.isSealed dual))
check "dual unmap RW" (unmapA sealVa1 = Ok ())

// JIT reservation: NoAccess -> RW -> RX stays legal but blocks seal until unmapped.
ignore (expectShmOk "dual reserve NoAccess" (Shm.mapInto dual procA sealVa1 0 1 UserProcess.NoAccess))
expectShmErr "dual seal denied while reserved" Shm.Denied (Shm.seal dual)
check "dual reservation commits RW" (protect sealVa1 UserProcess.ReadWrite = Ok ())
expectShmErr "dual seal denied after reservation commit" Shm.Denied (Shm.seal dual)
check "dual reservation flips RX" (protect sealVa1 UserProcess.ExecRead = Ok ())
check "dual unmap reservation" (unmapA sealVa1 = Ok ())
expectShmOk "dual seal with only RX mapped" (Shm.seal dual)

// A reservation made after seal can become RX but never RW.
ignore (expectShmOk "sealed reserve NoAccess" (Shm.mapInto dual procA sealVa1 0 1 UserProcess.NoAccess))
check "sealed reservation RW denied" (protect sealVa1 UserProcess.ReadWrite = denied)
check "sealed reservation RX ok" (protect sealVa1 UserProcess.ExecRead = Ok ())
expectShmOk "sealed reservation keeps seal idempotent" (Shm.seal dual)
check "sealed unmap 1" (unmapA sealVa1 = Ok ())
check "sealed unmap 2" (unmapA sealVa2 = Ok ())
Shm.release dual

// A reaped process must drop its reservation too.
let reapDual = expectShmOk "reap dual create" (Shm.createWithDualExec root 1 Shm.fullRights true)
let reapProc = makeTestProc root
ignore (expectShmOk "reap dual reserve" (Shm.mapInto reapDual reapProc sealVa1 0 1 UserProcess.NoAccess))
expectShmErr "reap dual seal denied" Shm.Denied (Shm.seal reapDual)
UserProcess.kill reapProc
expectShmOk "reap dual seal after kill" (Shm.seal reapDual)
Shm.release reapDual

// Ordinary region: a writable reservation counts as RW; read-only caps cannot escalate.
let resv = expectShmOk "resv create" (Shm.create root 1 Shm.fullRights)
let resvRo = expectShmOk "resv attenuate ro" (Shm.attenuateReadOnly resv)
let resvNone =
    expectShmOk "resv attenuate none"
        (Shm.attenuate resv { Shm.readOnlyRights with Shm.CanRead = false })
expectShmErr "resv NoAccess needs Read" Shm.Denied (Shm.mapInto resvNone procA sealVa1 0 1 UserProcess.NoAccess)
ignore (expectShmOk "resv ro NoAccess" (Shm.mapInto resvRo procA sealVa2 0 1 UserProcess.NoAccess))
check "resv ro cannot become RW" (protect sealVa2 UserProcess.ReadWrite = denied)
check "resv ro cannot become RX" (protect sealVa2 UserProcess.ExecRead = denied)
check "resv ro can become RO" (protect sealVa2 UserProcess.ReadOnly = Ok ())
ignore (expectShmOk "resv rw NoAccess" (Shm.mapInto resv procA sealVa1 0 1 UserProcess.NoAccess))
check "resv counted as RW alias" (Shm.activeRwMapCount resv = 1)
expectShmErr "resv seal denied while reserved" Shm.Denied (Shm.seal resv)
check "resv RX denied before seal" (protect sealVa1 UserProcess.ExecRead = denied)
check "resv commits RW" (protect sealVa1 UserProcess.ReadWrite = Ok ())
check "resv unmap" (unmapA sealVa1 = Ok ())
check "resv count returns to 0" (Shm.activeRwMapCount resv = 0)
expectShmOk "resv seal after unmap" (Shm.seal resv)
check "resv ro unmap" (unmapA sealVa2 = Ok ())
Shm.release resvNone
Shm.release resvRo
Shm.release resv
check "seal regressions leak no pages" (root.UsedPages = usedBeforeHT)

// ============================================================================
// 2. OsChan sidecar ShmCap transfer (0<->3 and 3<->3) + leak-free drain
// ============================================================================
printfn "--- OsChan ShmCap transfer ---"
let (end0, end3) = OsChan.createPair OsChan.EndRing0 OsChan.EndRing3 OsChan.DefaultRingBytes OsChan.DefaultCapQueueSlots
let usedBeforeChan = root.UsedPages
let shared03 = expectShmOk "chan 0->3 create shm" (Shm.create root 2 Shm.fullRights)
let msg03 = makeBytes 0x33uy 256
expectShmOk "chan 0->3 write shm" (Shm.writeBytes shared03 100L msg03 0 msg03.Length)
let shared03Ro = expectShmOk "chan 0->3 attenuate ro" (Shm.attenuateReadOnly shared03)
check "chan 0->3 sendFramedWithCap"
    (match OsChan.sendFramedWithCap end0 42u [| 1uy; 2uy; 3uy |] (OsChan.ShmCap shared03Ro) with Ok 3 -> true | _ -> false)
check "chan 0->3 PollCapPending set" ((OsChan.poll end3 &&& OsChan.PollCapPending) <> 0)
match OsChan.tryRecvFramedWithCap end3 with
| Ok (Some (42u, [| 1uy; 2uy; 3uy |], OsChan.ShmCap recvCap)) ->
    passed <- passed + 1
    let rbuf = Array.zeroCreate<byte> msg03.Length
    expectShmOk "chan 0->3 recvCap read ok" (Shm.readBytes recvCap 100L rbuf 0 rbuf.Length)
    check "chan 0->3 recvCap data matches" (bytesEqual msg03 0 rbuf 0 rbuf.Length)
    expectShmErr "chan 0->3 recvCap is RO" Shm.ReadOnly (Shm.writeBytes recvCap 0L msg03 0 4)
    Shm.release recvCap
| other ->
    failed <- failed + 1
    printfn "FAIL: chan 0->3 recv got %A" other
Shm.release shared03
check "chan 0->3 budget returned (no leak)" (root.UsedPages = usedBeforeChan)

// 3<->3 transfer via handle table + sidecar queue.
let (end3A, end3B) = OsChan.createPair OsChan.EndRing3 OsChan.EndRing3 OsChan.DefaultRingBytes OsChan.DefaultCapQueueSlots
let shared33 = expectShmOk "chan 3->3 create shm" (Shm.create root 1 Shm.fullRights)
let msg33 = makeBytes 0x77uy 128
expectShmOk "chan 3->3 write shm" (Shm.writeBytes shared33 0L msg33 0 msg33.Length)
let h3A = Shm.registerHandle 10L shared33
let h3Moved = expectShmOk "chan 3->3 transferHandle" (Shm.transferHandle 10L h3A 20L)
check "chan 3->3 sender handle gone" (Shm.lookupHandle 10L h3A).IsNone
match Shm.lookupHandle 20L h3Moved with
| None ->
    failed <- failed + 1
    printfn "FAIL: chan 3->3 lookup transferred handle"
| Some cMoved ->
    let dupForSend = expectShmOk "chan 3->3 clone for send" (Shm.clone cMoved)
    check "chan 3->3 send"
        (match OsChan.sendFramedWithCap end3A 99u [| 9uy |] (OsChan.ShmCap dupForSend) with Ok 1 -> true | _ -> false)
    Shm.closeHandle 20L h3Moved |> ignore
    match OsChan.tryRecvFramedWithCap end3B with
    | Ok (Some (99u, [| 9uy |], OsChan.ShmCap cRecv)) ->
        passed <- passed + 1
        let rb = Array.zeroCreate<byte> msg33.Length
        expectShmOk "chan 3->3 read after transfer" (Shm.readBytes cRecv 0L rb 0 rb.Length)
        check "chan 3->3 data matches" (bytesEqual msg33 0 rb 0 rb.Length)
        Shm.release cRecv
    | other ->
        failed <- failed + 1
        printfn "FAIL: chan 3->3 recv got %A" other
check "chan 3->3 budget returned (no leak)" (root.UsedPages = usedBeforeChan)

// Leak-free drop via tryRecvFramed (ignores cap).
let dropCap = expectShmOk "chan drop create" (Shm.create root 1 Shm.fullRights)
check "chan drop send"
    (match OsChan.sendFramedWithCap end0 7u [| 0xAAuy |] (OsChan.ShmCap dropCap) with Ok 1 -> true | _ -> false)
check "chan drop tryRecvFramed"
    (match OsChan.tryRecvFramed end3 with Ok (Some (7u, [| 0xAAuy |])) -> true | _ -> false)
check "chan drop released ref (no leak)" (Shm.refCount dropCap = 0 && root.UsedPages = usedBeforeChan)

// Leak-free drain via closeEnd (unreceived cap in CapQueue).
let drainCap = expectShmOk "chan drain create" (Shm.create root 1 Shm.fullRights)
check "chan drain send"
    (match OsChan.sendFramedWithCap end0 8u [| 0xBBuy |] (OsChan.ShmCap drainCap) with Ok 1 -> true | _ -> false)
OsChan.closeEnd end0
OsChan.closeEnd end3
check "chan drain released ref (no leak)" (Shm.refCount drainCap = 0 && root.UsedPages = usedBeforeChan)

// Leak-free drain via closeEnd on ReadyFrames.
let (endR0, endR1) = OsChan.createPair OsChan.EndRing0 OsChan.EndRing3 OsChan.DefaultRingBytes OsChan.DefaultCapQueueSlots
let readyCap = expectShmOk "chan ready drain create" (Shm.create root 1 Shm.fullRights)
check "chan ready drain send"
    (match OsChan.sendFramedWithCap endR0 9u [| 0xCCuy |] (OsChan.ShmCap readyCap) with Ok 1 -> true | _ -> false)
// Pump frame into endR1.ReadyFrames without popping it.
check "chan ready drain peek"
    (match OsChan.tryPeekFramedLen endR1 with Ok (Some (9u, 1)) -> true | _ -> false)
OsChan.closeEnd endR1
OsChan.closeEnd endR0
check "chan ready drain released ref (no leak)" (Shm.refCount readyCap = 0 && root.UsedPages = usedBeforeChan)

OsChan.closeEnd end3A
OsChan.closeEnd end3B

// Forged channel handles.
let chanOwner = 500L
let otherChanOwner = 501L
let struct (dynA, dynB) = OsChan.createHandlePair chanOwner OsChan.EndRing3 OsChan.EndRing3 4096
let struct (keepA, keepB) = OsChan.createHandlePair otherChanOwner OsChan.EndRing3 OsChan.EndRing3 4096
for f in forgedHandles dynA do
    check (sprintf "chan forged lookup 0x%x" f) (OsChan.lookupHandle chanOwner f).IsNone
    check (sprintf "chan forged close 0x%x" f) (not (OsChan.closeHandle chanOwner f))

let sendGrant (name: string) (ch: OsChan.ChanEnd) : Shm.ShmCap =
    let cap = expectShmOk (name + " create") (Shm.create root 1 Shm.fullRights)
    check (name + " send")
        (match OsChan.sendFramedWithCap ch 1u [| 1uy |] (OsChan.ShmCap cap) with Ok 1 -> true | _ -> false)
    cap

// Owner teardown: a queued grant, one already pumped to ReadyFrames, and a pair
// whose handles the guest closed earlier.
let dynEndA = (OsChan.lookupHandle chanOwner dynA).Value
let dynEndB = (OsChan.lookupHandle chanOwner dynB).Value
let readyGrant = sendGrant "teardown ready grant" dynEndA
check "teardown pump ready grant"
    (match OsChan.tryPeekFramedLen dynEndB with Ok (Some (1u, 1)) -> true | _ -> false)
let queuedGrant = sendGrant "teardown queued grant" dynEndA
let reverseGrant = sendGrant "teardown reverse grant" dynEndB
let struct (goneA, goneB) = OsChan.createHandlePair chanOwner OsChan.EndRing3 OsChan.EndRing3 4096
let goneEnd = (OsChan.lookupHandle chanOwner goneA).Value
check "teardown early close A" (OsChan.closeHandle chanOwner goneA)
check "teardown early close B" (OsChan.closeHandle chanOwner goneB)
check "mere close keeps lock pages" (not goneEnd.Core.Locks.Disposed)
// A registered single end: its peer lives outside the owner's table.
let (soloLocal, soloPeer) = OsChan.createPair OsChan.EndRing3 OsChan.EndRing0 4096 4
let soloH = OsChan.registerHandle chanOwner soloLocal
let soloGrant = sendGrant "teardown solo grant" soloPeer

OsChan.closeAllForOwner chanOwner
check "teardown handles gone"
    ([ dynA; dynB; goneA; goneB; soloH ] |> List.forall (fun h -> (OsChan.lookupHandle chanOwner h).IsNone))
check "teardown grants released"
    ([ readyGrant; queuedGrant; reverseGrant; soloGrant ] |> List.forall (fun c -> Shm.refCount c = 0))
check "teardown budget returned" (root.UsedPages = usedBeforeChan)
check "teardown frees pair locks" (dynEndA.Core.Locks.Disposed && goneEnd.Core.Locks.Disposed)
check "teardown keeps solo peer locks" (not soloPeer.Core.Locks.Disposed)
check "teardown solo peer sees close" ((OsChan.poll soloPeer &&& OsChan.PollClosed) <> 0)
check "teardown leaves other owner alone"
    ((OsChan.lookupHandle otherChanOwner keepA).IsSome && (OsChan.lookupHandle otherChanOwner keepB).IsSome)
check "disposed end polls closed" (OsChan.poll dynEndA = OsChan.PollClosed)
check "disposed end recv fails" (match OsChan.tryRecvFramed dynEndB with Error _ -> true | _ -> false)
OsChan.closeAllForOwner chanOwner // idempotent
OsChan.disposePair dynEndA dynEndB // idempotent across both teardown paths
OsChan.disposePair soloLocal soloPeer
check "disposePair after one end closed" soloPeer.Core.Locks.Disposed
OsChan.closeAllForOwner otherChanOwner

// disposePair on an open pair with grants queued both ways, then again.
let (dispA, dispB) = OsChan.createPair OsChan.EndRing0 OsChan.EndRing3 4096 4
let dispGrant1 = sendGrant "dispose grant A->B" dispA
let dispGrant2 = sendGrant "dispose grant B->A" dispB
OsChan.disposePair dispA dispB
OsChan.disposePair dispB dispA
check "disposePair closes and frees" (dispA.Closed && dispB.Closed && dispA.Core.Locks.Disposed)
check "disposePair releases grants" (Shm.refCount dispGrant1 = 0 && Shm.refCount dispGrant2 = 0)
check "disposePair rejects later send"
    (match OsChan.sendFramed dispA 1u [| 1uy |] with Error _ -> true | _ -> false)

// Mismatched ends are closed without freeing locks their peers still use.
let (misA, misAPeer) = OsChan.createPair OsChan.EndRing0 OsChan.EndRing3 4096 4
let (misBPeer, misB) = OsChan.createPair OsChan.EndRing0 OsChan.EndRing3 4096 4
OsChan.disposePair misA misB
check "disposePair mismatch keeps locks" (not misA.Core.Locks.Disposed && not misB.Core.Locks.Disposed)
OsChan.disposePair misA misAPeer
OsChan.disposePair misBPeer misB
check "chan teardown regressions leak no pages" (root.UsedPages = usedBeforeChan)

// ============================================================================
// 3. Block/1 unit tests (ofMemory, ofLease, ofPoolVolume, Shm I/O, CapRpc)
// ============================================================================
printfn "--- Block/1 ---"
let blkMem = expectBlkOk "blk createMemory" (BlockCap.createMemory 8 4096 BlockCap.fullRights)
let struct (tot, bs, rmask) = expectBlkOk "blk info" (BlockCap.info blkMem)
check "blk info values" (tot = 8L && bs = 4096 && rmask = BlockCap.RightMaskAll)

let blkPat = makeBytes 0x42uy 8192
expectBlkOk "blk write 2 blocks" (BlockCap.writeBlocks blkMem 2L 2 blkPat 0)
let blkOut = Array.zeroCreate<byte> 8192
expectBlkOk "blk read 2 blocks" (BlockCap.readBlocks blkMem 2L 2 blkOut 0)
check "blk direct read matches" (bytesEqual blkPat 0 blkOut 0 8192)
expectBlkOk "blk flush" (BlockCap.flush blkMem)
expectBlkErr "blk read oob" BlockCap.OutOfBounds (BlockCap.readBlocks blkMem 7L 2 blkOut 0)
expectBlkErr "blk write oob" BlockCap.OutOfBounds (BlockCap.writeBlocks blkMem -1L 1 blkPat 0)

// Zero-copy Shm/1 pool I/O & handle isolation.
let ioOwner = 777L
let otherOwner = 888L
let ioShm = expectShmOk "blk io shm create" (Shm.create root 4 Shm.fullRights)
let ioShmRo = expectShmOk "blk io shm ro" (Shm.attenuateReadOnly ioShm)
let ioShmH = Shm.registerHandle ioOwner ioShm
let ioShmRoH = Shm.registerHandle ioOwner ioShmRo

expectBlkOk "blk readIntoShm" (BlockCap.readIntoShm blkMem 2L 2 ioShm 4096L)
let shmVerify = Array.zeroCreate<byte> 8192
expectShmOk "blk verify shm bytes" (Shm.readBytes ioShm 4096L shmVerify 0 8192)
check "blk readIntoShm matches" (bytesEqual blkPat 0 shmVerify 0 8192)

// RO Shm rejected as readIntoShm target, allowed as writeFromShm source.
expectBlkErr "blk readIntoShm RO rejected" (BlockCap.ShmError Shm.ReadOnly)
    (BlockCap.readIntoShm blkMem 2L 1 ioShmRo 0L)
let srcPat = makeBytes 0x99uy 4096
expectShmOk "blk prep shm src" (Shm.writeBytes ioShm 0L srcPat 0 4096)
expectBlkOk "blk writeFromShm RO source ok" (BlockCap.writeFromShm blkMem 5L 1 ioShmRo 0L)
let check5 = Array.zeroCreate<byte> 4096
expectBlkOk "blk read back lba 5" (BlockCap.readBlocks blkMem 5L 1 check5 0)
check "blk writeFromShm RO data matches" (bytesEqual srcPat 0 check5 0 4096)

// Sealed Shm rejected as readIntoShm target, allowed as writeFromShm source.
expectShmOk "blk seal ioShm" (Shm.seal ioShm)
expectBlkErr "blk readIntoShm sealed rejected" (BlockCap.ShmError Shm.Sealed)
    (BlockCap.readIntoShm blkMem 2L 1 ioShm 0L)
expectBlkOk "blk writeFromShm sealed source ok" (BlockCap.writeFromShm blkMem 6L 1 ioShm 0L)
expectBlkOk "blk read back lba 6" (BlockCap.readBlocks blkMem 6L 1 check5 0)
check "blk writeFromShm sealed data matches" (bytesEqual srcPat 0 check5 0 4096)

// Handle isolation & bounds checks on Shm pool I/O.
let rwShm2 = expectShmOk "blk io shm2" (Shm.create root 2 Shm.fullRights)
let rwShm2H = Shm.registerHandle ioOwner rwShm2
expectBlkErr "blk readShmByHandle wrong owner" (BlockCap.ShmError Shm.NotFound)
    (BlockCap.readShmByHandle otherOwner blkMem 2L 1 rwShm2H 0L)
expectBlkErr "blk writeShmByHandle wrong owner" (BlockCap.ShmError Shm.NotFound)
    (BlockCap.writeShmByHandle otherOwner blkMem 2L 1 rwShm2H 0L)
expectBlkErr "blk readShmByHandle shm oob" (BlockCap.ShmError Shm.OutOfBounds)
    (BlockCap.readShmByHandle ioOwner blkMem 2L 2 rwShm2H 4096L)
expectBlkOk "blk readShmByHandle ok" (BlockCap.readShmByHandle ioOwner blkMem 2L 2 rwShm2H 0L)
let rw2Out = Array.zeroCreate<byte> 8192
expectShmOk "blk read rwShm2" (Shm.readBytes rwShm2 0L rw2Out 0 8192)
check "blk readShmByHandle matches" (bytesEqual blkPat 0 rw2Out 0 8192)

// CapRpc dispatchRVal tests for Block/1.
let (bInfo, _) = BlockCap.dispatchRVal ioOwner blkMem "info" CapRpc.REmpty
check "blk rpc info" (bInfo = CapRpc.RText "8|4096|7")
let (bRead, _) = BlockCap.dispatchRVal ioOwner blkMem "read" (CapRpc.RText "2:2")
check "blk rpc read matches" (match bRead with CapRpc.RBytes d -> d.Length = 8192 && bytesEqual blkPat 0 d 0 8192 | _ -> false)

let rpcWriteBuf = Array.zeroCreate<byte> (BlockCap.WriteHeaderBytes + 4096)
wrI64LE rpcWriteBuf 0 1L
wrU32LE rpcWriteBuf 8 1u
let wPat = makeBytes 0xC5uy 4096
Array.blit wPat 0 rpcWriteBuf BlockCap.WriteHeaderBytes 4096
let (bWrite, _) = BlockCap.dispatchRVal ioOwner blkMem "write" (CapRpc.RBytes rpcWriteBuf)
check "blk rpc write ok" (bWrite = CapRpc.RWord 4096L)
let (bFlush, _) = BlockCap.dispatchRVal ioOwner blkMem "flush" CapRpc.REmpty
check "blk rpc flush ok" (bFlush = CapRpc.RBool true)
let (bReadShm, _) = BlockCap.dispatchRVal ioOwner blkMem "read_shm" (CapRpc.RText (sprintf "1:1:%d:0" rwShm2H))
check "blk rpc read_shm ok" (bReadShm = CapRpc.RWord 4096L)
let rw2Check = Array.zeroCreate<byte> 4096
expectShmOk "blk rpc read_shm verify" (Shm.readBytes rwShm2 0L rw2Check 0 4096)
check "blk rpc read_shm data matches" (bytesEqual wPat 0 rw2Check 0 4096)
let (bWriteShm, _) = BlockCap.dispatchRVal ioOwner blkMem "write_shm" (CapRpc.RText (sprintf "7:1:%d:0" rwShm2H))
check "blk rpc write_shm ok" (bWriteShm = CapRpc.RWord 4096L)
let (bRead7, _) = BlockCap.dispatchRVal ioOwner blkMem "read" (CapRpc.RText "7:1")
check "blk rpc write_shm roundtrip" (match bRead7 with CapRpc.RBytes d -> bytesEqual wPat 0 d 0 4096 | _ -> false)
let (bReadShmRo, _) = BlockCap.dispatchRVal ioOwner blkMem "read_shm" (CapRpc.RText (sprintf "0:1:%d:0" ioShmRoH))
check "blk rpc read_shm RO rejected" (bReadShmRo = CapRpc.RError 5)
let (bReadShmSealed, _) = BlockCap.dispatchRVal ioOwner blkMem "read_shm" (CapRpc.RText (sprintf "0:1:%d:0" ioShmH))
check "blk rpc read_shm sealed rejected" (bReadShmSealed = CapRpc.RError 5)
let (bBadSpec, _) = BlockCap.dispatchRVal ioOwner blkMem "read_shm" (CapRpc.RText "0:1:bad")
check "blk rpc read_shm malformed" (bBadSpec = CapRpc.RError 3)
let (bUnk, _) = BlockCap.dispatchRVal ioOwner blkMem "bogus" CapRpc.REmpty
check "blk rpc unknown" (bUnk = CapRpc.RError 2)

// attenuateReadOnly & revoke on Block/1.
let (bAtt, bAttCapOpt) = BlockCap.dispatchRVal ioOwner blkMem "attenuate_ro" CapRpc.REmpty
check "blk rpc attenuate_ro" (bAtt = CapRpc.REmpty && bAttCapOpt.IsSome)
let blkRo = bAttCapOpt.Value
expectBlkErr "blk ro write rejected" BlockCap.ReadOnly (BlockCap.writeBlocks blkRo 0L 1 wPat 0)
expectBlkErr "blk ro flush rejected" BlockCap.Denied (BlockCap.flush blkRo)
expectBlkOk "blk ro read ok" (BlockCap.readBlocks blkRo 1L 1 rw2Check 0)
let (bRoWriteShm, _) = BlockCap.dispatchRVal ioOwner blkRo "write_shm" (CapRpc.RText (sprintf "0:1:%d:0" rwShm2H))
check "blk ro write_shm rejected" (bRoWriteShm = CapRpc.RError 5)
BlockCap.revoke blkMem
expectBlkErr "blk revoked read (orig)" BlockCap.Revoked (BlockCap.readBlocks blkMem 0L 1 rw2Check 0)
expectBlkErr "blk revoked read (ro)" BlockCap.Revoked (BlockCap.readBlocks blkRo 0L 1 rw2Check 0)
let (bRevInfo, _) = BlockCap.dispatchRVal ioOwner blkRo "info" CapRpc.REmpty
check "blk rpc revoked info" (bRevInfo = CapRpc.RError 5)

// BlockLease slice & BlockPool volume adapters (RAM backend, zero GPT).
let ram = BlockLease.createRamBackend 64
let cat =
    match BlockPool.formatAndOpen ram 8 with
    | BlockPool.Ok c -> c
    | BlockPool.Err e -> failwithf "formatAndOpen failed: %A" e
let volOwner =
    match BlockPool.provisionVolume cat "app/data" 4 8 with
    | BlockPool.Ok o -> o
    | BlockPool.Err e -> failwithf "provisionVolume failed: %A" e
let volSess =
    match BlockLease.delegateSession volOwner true with
    | BlockLease.Ok s -> s
    | BlockLease.Err e -> failwithf "delegateSession failed: %A" e

// Slice [1 .. 3) of the 4-block volume.
let leaseSlice = expectBlkOk "blk ofLease slice" (BlockCap.ofLease volSess 1L 2L BlockCap.fullRights)
let struct (lTot, lBs, _) = expectBlkOk "blk lease info" (BlockCap.info leaseSlice)
check "blk lease slice size" (lTot = 2L && lBs = 4096)
let sPat = makeBytes 0xE1uy 4096
expectBlkOk "blk lease write slice[1]" (BlockCap.writeBlocks leaseSlice 1L 1 sPat 0)
expectBlkErr "blk lease write past slice" BlockCap.OutOfBounds (BlockCap.writeBlocks leaseSlice 2L 1 sPat 0)
expectBlkOk "blk lease flush" (BlockCap.flush leaseSlice)

// Read back via ofPoolVolume on block 2 (1 + 1).
let poolRw = expectBlkOk "blk ofPoolVolume rw" (BlockCap.ofPoolVolume cat "app/data" true BlockCap.fullRights)
let pCheck = Array.zeroCreate<byte> 4096
expectBlkOk "blk pool read block 2" (BlockCap.readBlocks poolRw 2L 1 pCheck 0)
check "blk pool sees lease slice write" (bytesEqual sPat 0 pCheck 0 4096)

let poolRo = expectBlkOk "blk ofPoolVolume ro" (BlockCap.ofPoolVolume cat "app/data" false BlockCap.fullRights)
let struct (_, _, roMask) = expectBlkOk "blk pool ro info" (BlockCap.info poolRo)
check "blk pool ro stripped write/flush" (roMask = BlockCap.RightRead)
expectBlkErr "blk pool ro write rejected" BlockCap.ReadOnly (BlockCap.writeBlocks poolRo 0L 1 sPat 0)
expectBlkErr "blk pool ro flush rejected" BlockCap.Denied (BlockCap.flush poolRo)
expectBlkOk "blk pool ro read ok" (BlockCap.readBlocks poolRo 2L 1 pCheck 0)
check "blk pool ro data matches" (bytesEqual sPat 0 pCheck 0 4096)

// Cleanup all Shm handles and verify zero leaked pages.
Shm.closeAllForOwner ioOwner
check "all shm pages freed cleanly" (root.UsedPages = usedBeforeChan)

printfn "RESULT: %d passed, %d failed" passed failed
if failed > 0 then exit 1
