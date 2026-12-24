module Ring0Dinah

// ============================================================================
// Ring-0 Dinah runtime metadata world, [<NoAlloc>] 1-arg SysV dispatchers,
// and zero-copy Dinah <-> F# shared-heap interop loader.
//
// Zero external VM (no dinah.elf), zero marshalling protocols:
//   - All Dinah objects, strings (HeapTag.String), bytes (BytesBlock width 1),
//     lists, and F# values live on the SAME DynHeap moving-GC semispace.
//   - World metadata (selectors, templates, methods, flattened shapes, layers,
//     SlowOutBuf, UTF-16 interceptor name scratch) lives in flat native memory
//     so pic_miss / intern_extend / resolve_slow are strictly [<NoAlloc>].
//   - Compiled dual-mode: #if RBO_HOST (Linux x64 harness) and ring-0 rbt-os.
// ============================================================================

open Rbo
open DynRbo

let private metaMagic = 0x314D4E44 // "DNM1"

// Tagged value constants (matching DinahLayout.fs)
let valNull = 2L
let valVoid = 3L
let valFalse = 4L
let valTrue = 5L
let inline mkSmi (n: int64) = (n <<< 3) ||| 1L
let inline decodeSmi (v: int64) = v >>> 3
let inline isSmi (v: int64) = (v &&& 7L) = 1L

let bigIntHeader = 0x1040D
let stringTag = 1L
let slotsBlockTag = 12L

let objShapeIdOff = 8
let objFirstEnvOff = 12
let objFirstProxyOff = 16
let objLayerStride = 8

let shapeInvalid = 0
let shapeInt = 1
let shapeString = 2
let shapeBool = 3
let shapeNull = 4
let shapeUserStart = 16

let arityCountMask = 0x3FFFFFFFu
let arityRestFlag = 0x40000000u
let aritySetterFlag = 0x80000000u

let picWays = 4
let picWaysOff = 8
let picWaySize = 16
let picSlotSize = 72
let picWayProxyBit = 0x80000000u
let picWaySlowBit = 0x40000000u
let picWayOffsetMask = 0x3FFFFFFFu

let picMissRetry = 0L
let picMissSlow = 1L
let picMissNotFound = -1L
let picMissArity = -2L

// Flat native-memory DinahWorld layout (64 KiB, zero GC pointers)
// Header (128 bytes):
let private wOffSelCount = 0
let private wOffSelBytesUsed = 4
let private wOffTmplCount = 8
let private wOffMethCount = 12
let private wOffShapeCount = 16
let private wOffLayerCount = 20
let private wOffPicMissCalls = 24
let private wOffPicNormalFills = 32
let private wOffPicProxyFills = 40
let private wOffPicSlowFills = 48
let private wOffPicResOff = 56
let private wOffPicResEntry = 64

let private maxSelectors = 512
let private maxSelBytes = 8192
let private maxTemplates = 256
let private maxMethods = 2048
let private maxShapes = 512
let private maxLayers = 4096

// Offsets inside world buffer:
let private wOffSlowOut = 128                      // 32 bytes
let private wOffUtf16Scratch = 160                 // 512 bytes (256 UTF-16 code units)
let private wOffSelDir = 672                       // maxSelectors * 8 (u32 off, u32 len)
let private wOffSelData = wOffSelDir + maxSelectors * 8
let private wOffTemplates = wOffSelData + maxSelBytes // maxTemplates * 32
let private wOffMethods = wOffTemplates + maxTemplates * 32 // maxMethods * 16
let private wOffShapes = wOffMethods + maxMethods * 16 // maxShapes * 32
let private wOffLayers = wOffShapes + maxShapes * 32 // maxLayers * 8
let private worldTotalBytes = wOffLayers + maxLayers * 8

// Template record (32 bytes):
//   +0  u32 envSize
//   +4  u32 flags (bit 0 = hasProxy, bit 1 = isInterceptor)
//   +8  u32 methStart
//   +12 u32 methCount
//   +16 u64 fallbackAddr
//   +24 u32 staticShapeId
//   +28 u32 reserved
let private tmplSize = 32

// Method record (16 bytes):
//   +0 u32 worldSelId
//   +4 u32 arityFlags
//   +8 u64 entryAddr
let private methSize = 16

// Shape record (32 bytes):
//   +0  u32 templateId
//   +4  u32 layerStart
//   +8  u32 layerCount
//   +12 u32 flags (bit 0 = hasAnyProxy)
//   +16 u32 parentCount
//   +20 u32 parent0
//   +24 u32 parent1
//   +28 u32 parent2
let private shapeSize = 32

// ModCtx (40 bytes):
//   +0  u64 worldPtr
//   +8  u64 slowOutPtr
//   +16 u64 selMapPtr      (u32[selCount + 1])
//   +24 u64 tmplMapPtr     (u32[tmplCount])
//   +32 u64 shapeMapPtr    (u32[tmplCount])
let private modCtxSize = 40

#if RBO_HOST
open System
open System.Runtime.InteropServices

type private NoAllocAttribute() = inherit Attribute()

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private ReqCallbackDelegate = delegate of int64 -> int64

let private allocZero (size: int) : (int * int64) =
    let p = Marshal.AllocHGlobal size
    for i = 0 to size - 1 do Marshal.WriteByte(p, i, 0uy)
    size, int64 p
let private freeMem (handle: int) (addr: int64) =
    if addr <> 0L then Marshal.FreeHGlobal(nativeint addr)
let private memRd8 (a: int64) = int (Marshal.ReadByte(nativeint a))
let private memRd16 (a: int64) = int (uint16 (Marshal.ReadInt16(nativeint a)))
let private memRd32 (a: int64) = Marshal.ReadInt32(nativeint a)
let private memRd64 (a: int64) = Marshal.ReadInt64(nativeint a)
let private memWr8 (a: int64) (v: int) = Marshal.WriteByte(nativeint a, byte v)
let private memWr16 (a: int64) (v: int) = Marshal.WriteInt16(nativeint a, int16 v)
let private memWr32 (a: int64) (v: int) = Marshal.WriteInt32(nativeint a, v)
let private memWr64 (a: int64) (v: int64) = Marshal.WriteInt64(nativeint a, v)
type CallbackHandle = { Pin: GCHandle; Addr: int64 }
let private makeCallback (_name: string) (f: int64 -> int64) : CallbackHandle =
    let d = ReqCallbackDelegate(fun req -> f req)
    let pin = GCHandle.Alloc d
    { Pin = pin; Addr = int64 (Marshal.GetFunctionPointerForDelegate d) }
let private freeCallback (cb: CallbackHandle) =
    if cb.Pin.IsAllocated then cb.Pin.Free()
#else
open Units
open Base
open Ipc
open RtHeap
open Rt

let private allocZero (size: int) : (int * int64) =
    let aligned = align (max 4096 size) 4096
    let h = bufAllocPrivate (aligned * 1<bytes>)
    if h = 0 || bufIsContig h <> 1 then
        if h <> 0 then bufRelease h
        0, 0L
    else
        let addr = int64 (bufAddrPtr h)
        for i = 0 to size - 1 do rtDynWr8 (addr + int64 i) 0
        h, addr
let private freeMem (handle: int) (_addr: int64) =
    if handle <> 0 then bufRelease handle
let private memRd8 (a: int64) = rtDynRd8 a
let private memRd16 (a: int64) = rtDynRd16 a
let private memRd32 (a: int64) = rtDynRd32 a
let private memRd64 (a: int64) = rtDynRd64 a
let private memWr8 (a: int64) (v: int) = rtDynWr8 a v
let private memWr16 (a: int64) (v: int) = rtDynWr16 a v
let private memWr32 (a: int64) (v: int) = rtDynWr32 a v
let private memWr64 (a: int64) (v: int64) = rtDynWr64 a v
type CallbackHandle = { Code: CodePtr; Addr: int64 }
let private makeCallback (name: string) ([<NoAllocArg>] f: int64 -> int64) : CallbackHandle =
    let c = fsharpEntry1 name f
    { Code = c; Addr = int64 c }
let private freeCallback (cb: CallbackHandle) =
    fsharpEntryFree cb.Code
#endif

// ============================================================================
// [<NoAlloc>] world lookup helpers (shared by the 3 SysV callbacks)
// ============================================================================

[<NoAlloc>]
let private tmplAddr (w: int64) (tid: int) = w + int64 wOffTemplates + int64 (tid * tmplSize)
[<NoAlloc>]
let private methAddr (w: int64) (midx: int) = w + int64 wOffMethods + int64 (midx * methSize)
[<NoAlloc>]
let private shapeAddr (w: int64) (sid: int) = w + int64 wOffShapes + int64 (sid * shapeSize)
[<NoAlloc>]
let private layerAddr (w: int64) (lidx: int) = w + int64 wOffLayers + int64 (lidx * 8)

[<NoAlloc>]
let private lookupInTemplate (w: int64) (tid: int) (selId: int) (arityFlags: uint32) : int64 =
    let t = tmplAddr w tid
    let mStart = memRd32 (t + 8L)
    let mCount = memRd32 (t + 12L)
    let isSetter = (arityFlags &&& aritySetterFlag) <> 0u
    let reqCount = int (arityFlags &&& arityCountMask)
    let mutable found = 0L
    let mutable i = 0
    while i < mCount && found = 0L do
        let m = methAddr w (mStart + i)
        if memRd32 m = selId then
            let mf = uint32 (memRd32 (m + 4L))
            if ((mf &&& aritySetterFlag) <> 0u) = isSetter then
                let hasRest = (mf &&& arityRestFlag) <> 0u
                let mCountArgs = int (mf &&& arityCountMask)
                if (not hasRest && mCountArgs = reqCount) || (hasRest && reqCount >= mCountArgs) then
                    found <- m
                else
                    found <- -2L // arity mismatch
        i <- i + 1
    found

// Writes output to world header scratch slots wOffPicResOff / wOffPicResEntry
// so resolveInWorld stays strictly [<NoAlloc>] without tuples or byrefs.
// Returns:
//   code  0 = normal hit (wOffPicResOff = envByteOff, wOffPicResEntry = method entry)
//   code  1 = proxy hop (wOffPicResOff = proxyByteOff)
//   code  2 = slow dispatch (rest / interceptor / fallback)
//   code -1 = missing
//   code -2 = arity mismatch
[<NoAlloc>]
let private resolveInWorld (w: int64) (sid: int) (selId: int) (arityFlags: uint32) : int =
    let shapeCount = memRd32 (w + int64 wOffShapeCount)
    if sid <= 0 || sid >= shapeCount then -1
    else
        let s = shapeAddr w sid
        let lStart = memRd32 (s + 4L)
        let lCount = memRd32 (s + 8L)
        let isSetter = (arityFlags &&& aritySetterFlag) <> 0u
        let mutable res = -99
        let mutable i = 0
        while i < lCount && res = -99 do
            let l = layerAddr w (lStart + i)
            let tid = memRd32 l
            let lIdx = memRd32 (l + 4L)
            let m = lookupInTemplate w tid selId arityFlags
            if m = -2L then
                res <- -2
            elif m > 0L then
                let mf = uint32 (memRd32 (m + 4L))
                if (mf &&& arityRestFlag) <> 0u then
                    res <- 2
                else
                    memWr32 (w + int64 wOffPicResOff) (objFirstEnvOff + lIdx * objLayerStride)
                    memWr64 (w + int64 wOffPicResEntry) (memRd64 (m + 8L))
                    res <- 0
            else
                let t = tmplAddr w tid
                let tFlags = memRd32 (t + 4L)
                if (tFlags &&& 2) <> 0 then
                    res <- 2 // interceptor
                elif not isSetter && memRd64 (t + 16L) <> 0L then
                    res <- 2 // fallback
                elif (tFlags &&& 1) <> 0 then
                    memWr32 (w + int64 wOffPicResOff) (objFirstProxyOff + lIdx * objLayerStride)
                    res <- 1 // proxy hop
            i <- i + 1
        if res = -99 then -1 else res

[<NoAlloc>]
let private writePicWay (picSite: int64) (shapeId: int) (offsetFlags: int) (entryAddr: int64) =
    let mutable way = -1
    for i = 0 to picWays - 1 do
        if way < 0 && memRd32 (picSite + int64 (picWaysOff + i * picWaySize)) = shapeId then
            way <- i
    if way < 0 then
        for i = 0 to picWays - 1 do
            if way < 0 && memRd32 (picSite + int64 (picWaysOff + i * picWaySize)) = 0 then
                way <- i
    if way < 0 then
        let cur = memRd32 picSite
        way <- cur &&& (picWays - 1)
        memWr32 picSite ((way + 1) &&& (picWays - 1))
    let p = picSite + int64 (picWaysOff + way * picWaySize)
    memWr32 p shapeId
    memWr32 (p + 4L) offsetFlags
    memWr64 (p + 8L) entryAddr

[<NoAlloc>]
let private picMissDispatch (reqPtr: int64) : int64 =
    let modCtx = memRd64 reqPtr
    let shapeId = int (memRd64 (reqPtr + 8L))
    let picSite = memRd64 (reqPtr + 16L)
    let localSel = int (memRd64 (reqPtr + 24L))
    let arityFlags = uint32 (memRd64 (reqPtr + 32L))
    let w = memRd64 modCtx
    let selMap = memRd64 (modCtx + 16L)
    let worldSel = memRd32 (selMap + int64 (localSel * 4))
    memWr64 (w + int64 wOffPicMissCalls) (memRd64 (w + int64 wOffPicMissCalls) + 1L)
    match resolveInWorld w shapeId worldSel arityFlags with
    | 0 ->
        let off = memRd32 (w + int64 wOffPicResOff)
        let entry = memRd64 (w + int64 wOffPicResEntry)
        writePicWay picSite shapeId off entry
        memWr64 (w + int64 wOffPicNormalFills) (memRd64 (w + int64 wOffPicNormalFills) + 1L)
        picMissRetry
    | 1 ->
        let off = memRd32 (w + int64 wOffPicResOff)
        writePicWay picSite shapeId (off ||| int picWayProxyBit) 0L
        memWr64 (w + int64 wOffPicProxyFills) (memRd64 (w + int64 wOffPicProxyFills) + 1L)
        picMissRetry
    | 2 ->
        writePicWay picSite shapeId (int picWaySlowBit) 0L
        memWr64 (w + int64 wOffPicSlowFills) (memRd64 (w + int64 wOffPicSlowFills) + 1L)
        picMissSlow
    | -2 -> picMissArity
    | _ -> picMissNotFound

[<NoAlloc>]
let private internExtendDispatch (reqPtr: int64) : int64 =
    let modCtx = memRd64 reqPtr
    let hb = memRd64 (reqPtr + 8L)
    let localTid = int (memRd64 (reqPtr + 16L))
    let parentsRef = memRd64 (reqPtr + 24L)
    let w = memRd64 modCtx
    let tmplMap = memRd64 (modCtx + 24L)
    let tid = memRd32 (tmplMap + int64 (localTid * 4))
    let pAbs = hb + int64 (uint32 parentsRef)
    let pCount = memRd32 (pAbs + 4L)
    let p0 = if pCount > 0 then int (decodeSmi (int64 (memRd32 (hb + int64 (uint32 (memRd32 (pAbs + 8L))) + int64 objShapeIdOff)))) else 0
    let p1 = if pCount > 1 then int (decodeSmi (int64 (memRd32 (hb + int64 (uint32 (memRd32 (pAbs + 12L))) + int64 objShapeIdOff)))) else 0
    let p2 = if pCount > 2 then int (decodeSmi (int64 (memRd32 (hb + int64 (uint32 (memRd32 (pAbs + 16L))) + int64 objShapeIdOff)))) else 0
    let sCount = memRd32 (w + int64 wOffShapeCount)
    let mutable found = -1
    let mutable i = shapeUserStart
    while i < sCount && found < 0 do
        let s = shapeAddr w i
        if memRd32 s = tid && memRd32 (s + 16L) = pCount &&
           (pCount < 1 || memRd32 (s + 20L) = p0) &&
           (pCount < 2 || memRd32 (s + 24L) = p1) &&
           (pCount < 3 || memRd32 (s + 28L) = p2) then
            found <- i
        i <- i + 1
    let sid =
        if found >= 0 then found
        elif sCount >= maxShapes then 0
        else
            let lStart = memRd32 (w + int64 wOffLayerCount)
            let mutable lCur = lStart
            // Layer 0 = self
            let lp = layerAddr w lCur
            memWr32 lp tid
            memWr32 (lp + 4L) 0
            lCur <- lCur + 1
            let selfProxy = (memRd32 (tmplAddr w tid + 4L) &&& 1) <> 0
            let mutable sawParentProxy = false
            let mutable pi = pCount - 1
            while pi >= 0 && not sawParentProxy do
                let psid = if pi = 0 then p0 elif pi = 1 then p1 else p2
                if psid > 0 && psid < sCount then
                    let ps = shapeAddr w psid
                    if (memRd32 (ps + 12L) &&& 1) <> 0 then sawParentProxy <- true
                    if not (sawParentProxy && selfProxy) then
                        let plStart = memRd32 (ps + 4L)
                        let plCount = memRd32 (ps + 8L)
                        for j = 0 to plCount - 1 do
                            if lCur < maxLayers then
                                let srcL = layerAddr w (plStart + j)
                                let dstL = layerAddr w lCur
                                memWr32 dstL (memRd32 srcL)
                                memWr32 (dstL + 4L) (lCur - lStart)
                                lCur <- lCur + 1
                pi <- pi - 1
            let lCount = lCur - lStart
            let s = shapeAddr w sCount
            memWr32 s tid
            memWr32 (s + 4L) lStart
            memWr32 (s + 8L) lCount
            memWr32 (s + 12L) (if selfProxy || sawParentProxy then 1 else 0)
            memWr32 (s + 16L) pCount
            memWr32 (s + 20L) p0
            memWr32 (s + 24L) p1
            memWr32 (s + 28L) p2
            memWr32 (w + int64 wOffLayerCount) lCur
            memWr32 (w + int64 wOffShapeCount) (sCount + 1)
            sCount
    let totalSlots = if sid > 0 then 1 + 2 * memRd32 (shapeAddr w sid + 8L) else 1
    memWr64 (reqPtr + 32L) (int64 totalSlots)
    mkSmi (int64 sid)

[<NoAlloc>]
let private classifyRecv (hb: int64) (r: uint32) : int =
    if (r &&& 7u) = 1u then shapeInt
    elif (r &&& 7u) <> 0u then
        let rv = int64 r
        if rv = valTrue || rv = valFalse then shapeBool
        elif rv = valNull || rv = valVoid then shapeNull
        else shapeInvalid
    elif r = 0u then shapeInvalid
    else
        let abs = hb + int64 r
        let hdr = uint32 (memRd32 abs)
        if int hdr = bigIntHeader then shapeInt
        elif int64 (hdr &&& 0xFFu) = stringTag then shapeString
        elif int64 (hdr &&& 0xFFu) = slotsBlockTag then
            int (decodeSmi (int64 (memRd32 (abs + int64 objShapeIdOff))))
        else shapeInvalid

[<NoAlloc>]
let private resolveSlowDispatch (reqPtr: int64) : int64 =
    let modCtx = memRd64 reqPtr
    let hb = memRd64 (reqPtr + 8L)
    let mutable recv = uint32 (memRd64 (reqPtr + 16L))
    let rawSel = int (memRd64 (reqPtr + 24L))
    let arityFlags = uint32 (memRd64 (reqPtr + 32L))
    let isWorldSel = memRd64 (reqPtr + 40L) <> 0L
    let w = memRd64 modCtx
    let outPtr = memRd64 (modCtx + 8L)
    let worldSel =
        if isWorldSel then rawSel
        else
            let selMap = memRd64 (modCtx + 16L)
            memRd32 (selMap + int64 (rawSel * 4))
    let isSetter = (arityFlags &&& aritySetterFlag) <> 0u
    let reqCount = int (arityFlags &&& arityCountMask)
    let shapeCount = memRd32 (w + int64 wOffShapeCount)
    let mutable hops = 0
    let mutable doneFlag = false
    let mutable result = -1L
    while not doneFlag do
        let sid = classifyRecv hb recv
        if sid <= 0 || sid >= shapeCount then
            result <- -1L
            doneFlag <- true
        else
            let s = shapeAddr w sid
            let lStart = memRd32 (s + 4L)
            let lCount = memRd32 (s + 8L)
            let mutable decided = false
            let mutable i = 0
            while i < lCount && not decided do
                let l = layerAddr w (lStart + i)
                let tid = memRd32 l
                let lIdx = memRd32 (l + 4L)
                let envOff = objFirstEnvOff + lIdx * objLayerStride
                let proxyOff = objFirstProxyOff + lIdx * objLayerStride
                let m = lookupInTemplate w tid worldSel arityFlags
                if m = -2L then
                    result <- -2L
                    decided <- true
                    doneFlag <- true
                elif m > 0L then
                    let envVal =
                        if recv <> 0u && (recv &&& 7u) = 0u && int64 (uint32 (memRd32 (hb + int64 recv)) &&& 0xFFu) = slotsBlockTag then
                            int64 (uint32 (memRd32 (hb + int64 recv + int64 envOff)))
                        else valNull
                    memWr64 outPtr (memRd64 (m + 8L))
                    memWr64 (outPtr + 8L) envVal
                    memWr64 (outPtr + 16L) (int64 (uint32 (memRd32 (m + 4L))))
                    memWr64 (outPtr + 24L) (int64 recv)
                    result <- 1L
                    decided <- true
                    doneFlag <- true
                else
                    let t = tmplAddr w tid
                    let tFlags = memRd32 (t + 4L)
                    if (tFlags &&& 2) <> 0 then
                        // Interceptor: copy selector UTF-8 (ASCII) into UTF-16 scratch buffer in world.
                        let dPtr = w + int64 wOffSelDir + int64 ((worldSel - 1) * 8)
                        let sOff = memRd32 dPtr
                        let sLen = memRd32 (dPtr + 4L)
                        let copyLen = if sLen > 255 then 255 else sLen
                        let uBuf = w + int64 wOffUtf16Scratch
                        for k = 0 to copyLen - 1 do
                            memWr16 (uBuf + int64 (k * 2)) (memRd8 (w + int64 wOffSelData + int64 (sOff + k)))
                        let envVal = int64 (uint32 (memRd32 (hb + int64 recv + int64 envOff)))
                        memWr64 outPtr uBuf
                        memWr64 (outPtr + 8L) envVal
                        memWr64 (outPtr + 16L) (int64 copyLen)
                        memWr64 (outPtr + 24L) (int64 recv)
                        result <- 2L
                        decided <- true
                        doneFlag <- true
                    elif not isSetter && memRd64 (t + 16L) <> 0L then
                        let envVal =
                            if recv <> 0u && (recv &&& 7u) = 0u && int64 (uint32 (memRd32 (hb + int64 recv)) &&& 0xFFu) = slotsBlockTag then
                                int64 (uint32 (memRd32 (hb + int64 recv + int64 envOff)))
                            else valNull
                        memWr64 outPtr (memRd64 (t + 16L))
                        memWr64 (outPtr + 8L) envVal
                        memWr64 (outPtr + 16L) 0L
                        memWr64 (outPtr + 24L) (int64 recv)
                        result <- 3L
                        decided <- true
                        doneFlag <- true
                    elif (tFlags &&& 1) <> 0 then
                        hops <- hops + 1
                        if hops > 64 then
                            result <- -1L
                            doneFlag <- true
                        else
                            recv <- uint32 (memRd32 (hb + int64 recv + int64 proxyOff))
                        decided <- true
                i <- i + 1
            if not decided then
                result <- -1L
                doneFlag <- true
    ignore reqCount
    result

// ============================================================================
// World mutation & DNM1 metadata registration helpers
// ============================================================================

type ModAlloc = { Handle: int; Addr: int64 }

type DinahSession =
    { Heap: DynHeap
      WorldHandle: int
      WorldPtr: int64
      PicMissCb: CallbackHandle
      InternExtendCb: CallbackHandle
      ResolveSlowCb: CallbackHandle
      Allocs: ModAlloc option[]
      mutable AllocCount: int
      Grants: CodeGrant option[]
      mutable GrantCount: int
      mutable RtMod: DynModule option }

let private trackAlloc (s: DinahSession) (h: int) (addr: int64) =
    if s.AllocCount < s.Allocs.Length then
        s.Allocs.[s.AllocCount] <- Some { Handle = h; Addr = addr }
        s.AllocCount <- s.AllocCount + 1

let private trackGrant (s: DinahSession) (g: CodeGrant) =
    if s.GrantCount < s.Grants.Length then
        s.Grants.[s.GrantCount] <- Some g
        s.GrantCount <- s.GrantCount + 1

let private internSelectorBytes (w: int64) (utf8: byte[]) (start: int) (len: int) : int =
    let count = memRd32 (w + int64 wOffSelCount)
    let mutable found = 0
    let mutable i = 0
    while i < count && found = 0 do
        let dPtr = w + int64 wOffSelDir + int64 (i * 8)
        let sOff = memRd32 dPtr
        let sLen = memRd32 (dPtr + 4L)
        if sLen = len then
            let mutable j = 0
            while j < len && memRd8 (w + int64 wOffSelData + int64 (sOff + j)) = int utf8.[start + j] do
                j <- j + 1
            if j = len then found <- i + 1
        i <- i + 1
    if found > 0 then found
    elif count >= maxSelectors then 0
    else
        let used = memRd32 (w + int64 wOffSelBytesUsed)
        if used + len > maxSelBytes then 0
        else
            for j = 0 to len - 1 do
                memWr8 (w + int64 wOffSelData + int64 (used + j)) (int utf8.[start + j])
            let dPtr = w + int64 wOffSelDir + int64 (count * 8)
            memWr32 dPtr used
            memWr32 (dPtr + 4L) len
            memWr32 (w + int64 wOffSelBytesUsed) (used + len)
            memWr32 (w + int64 wOffSelCount) (count + 1)
            count + 1

let internSelector (s: DinahSession) (name: string) : int =
    let bytes = Array.init name.Length (fun i -> byte (int name.[i]))
    internSelectorBytes s.WorldPtr bytes 0 bytes.Length

let private addTemplateAndShape (w: int64) (envSize: int) (flags: int) (builtinSid: int) (fbAddr: int64) (methods: (int * uint32 * int64)[]) : (int * int) option =
    let tid = memRd32 (w + int64 wOffTmplCount)
    let mStart = memRd32 (w + int64 wOffMethCount)
    let lStart = memRd32 (w + int64 wOffLayerCount)
    let sid =
        if builtinSid > 0 && builtinSid < shapeUserStart then builtinSid
        else memRd32 (w + int64 wOffShapeCount)
    if tid >= maxTemplates || mStart + methods.Length > maxMethods || lStart >= maxLayers || sid >= maxShapes then None
    else
        for i = 0 to methods.Length - 1 do
            let (selId, arity, entry) = methods.[i]
            let mp = methAddr w (mStart + i)
            memWr32 mp selId
            memWr32 (mp + 4L) (int arity)
            memWr64 (mp + 8L) entry
        memWr32 (w + int64 wOffMethCount) (mStart + methods.Length)
        let tp = tmplAddr w tid
        memWr32 tp envSize
        memWr32 (tp + 4L) flags
        memWr32 (tp + 8L) mStart
        memWr32 (tp + 12L) methods.Length
        memWr64 (tp + 16L) fbAddr
        memWr32 (tp + 24L) sid
        memWr32 (w + int64 wOffTmplCount) (tid + 1)
        let lp = layerAddr w lStart
        memWr32 lp tid
        memWr32 (lp + 4L) 0
        memWr32 (w + int64 wOffLayerCount) (lStart + 1)
        let sp = shapeAddr w sid
        memWr32 sp tid
        memWr32 (sp + 4L) lStart
        memWr32 (sp + 8L) 1
        memWr32 (sp + 12L) (if (flags &&& 1) <> 0 then 1 else 0)
        memWr32 (sp + 16L) 0
        if builtinSid = 0 then
            memWr32 (w + int64 wOffShapeCount) (sid + 1)
        Some (tid, sid)

let private rdU16At (b: byte[]) (p: int) = int b.[p] ||| (int b.[p + 1] <<< 8)
let private rdU32At (b: byte[]) (p: int) = wordAt b p

// Parse DNM1 from the module's __rbt_dinah_meta .rodata symbol AFTER loading,
// allocating per-module PIC arena + ModCtx (selector & template remap tables).
let private parseMetaCounts (rboBytes: byte[]) : (int * int * int * int * string[]) option =
    match parse rboBytes true (maxDynFuncs * 8 + 8) with
    | None -> None
    | Some m ->
        let p = find m "__rbt_dinah_meta"
        if p = 0 then None
        else
            let struct (k, off, sz, _) = symbol m p
            if k <> 1 || sz < 32 then None
            else
                let b = m.Bytes
                let baseOff = m.Parts.[1].Start + off
                if rdU32At b baseOff <> metaMagic || rdU32At b (baseOff + 4) <> 1 then None
                else
                    let picCount = rdU32At b (baseOff + 8)
                    let selCount = rdU32At b (baseOff + 12)
                    let tmplCount = rdU32At b (baseOff + 16)
                    let reqCount = rdU32At b (baseOff + 20)
                    let mutable pos = baseOff + 32
                    for _ = 1 to selCount do
                        let n = rdU16At b pos
                        pos <- pos + 2 + n
                    let reqs = Array.zeroCreate<string> reqCount
                    for i = 0 to reqCount - 1 do
                        let n = rdU16At b pos
                        pos <- pos + 2
                        let chars = Array.init n (fun j -> char (int b.[pos + j]))
                        reqs.[i] <- System.String chars
                        pos <- pos + n
                    Some (picCount, selCount, tmplCount, reqCount, reqs)

let private populateModuleMeta (s: DinahSession) (modInfo: DynModule) (selMapAddr: int64) (tmplMapAddr: int64) (shapeMapAddr: int64) : bool =
    match readRodataSymbol modInfo "__rbt_dinah_meta" with
    | None -> false
    | Some (metaAddr, metaLen) when metaLen >= 32 ->
        let b = readBytes metaAddr metaLen
        if rdU32At b 0 <> metaMagic || rdU32At b 4 <> 1 then false
        else
            let selCount = rdU32At b 12
            let tmplCount = rdU32At b 16
            let reqCount = rdU32At b 20
            let mutable pos = 32
            let mutable ok = true
            for i = 1 to selCount do
                if ok then
                    let n = rdU16At b pos
                    pos <- pos + 2
                    let wSel = internSelectorBytes s.WorldPtr b pos n
                    pos <- pos + n
                    if wSel <= 0 then ok <- false
                    else memWr32 (selMapAddr + int64 (i * 4)) wSel
            for _ = 1 to reqCount do
                let n = rdU16At b pos
                pos <- pos + 2 + n
            for tid = 0 to tmplCount - 1 do
                if ok then
                    let envSize = rdU32At b pos
                    let flags = rdU32At b (pos + 4)
                    let builtinSid = if (flags &&& 4) <> 0 then rdU32At b (pos + 8) else 0
                    let mCount = rdU32At b (pos + 12)
                    let fbOff = rdU32At b (pos + 16)
                    pos <- pos + 20
                    let fbAddr = if (flags &&& 8) <> 0 then modInfo.TextBase + int64 fbOff else 0L
                    let methods = Array.zeroCreate<int * uint32 * int64> mCount
                    for j = 0 to mCount - 1 do
                        let localSel = rdU32At b pos
                        let arity = uint32 (rdU32At b (pos + 4))
                        let mOff = rdU32At b (pos + 8)
                        pos <- pos + 12
                        let wSel = memRd32 (selMapAddr + int64 (localSel * 4))
                        methods.[j] <- (wSel, arity, modInfo.TextBase + int64 mOff)
                    match addTemplateAndShape s.WorldPtr envSize (flags &&& 3) builtinSid fbAddr methods with
                    | Some (wTid, wSid) ->
                        memWr32 (tmplMapAddr + int64 (tid * 4)) wTid
                        memWr32 (shapeMapAddr + int64 (tid * 4)) wSid
                    | None -> ok <- false
            ok
    | _ -> false

// ============================================================================
// Public Ring-0 Dinah Session API
// ============================================================================

let openSession (semispaceBytes: int) (permReserveBytes: int) (stubsRbo: byte[]) (runtimeRbo: byte[]) (dinahRuntimeRbo: byte[]) : DinahSession option =
    match openHeap semispaceBytes permReserveBytes stubsRbo runtimeRbo with
    | None -> None
    | Some heap ->
        let (wh, wPtr) = allocZero worldTotalBytes
        if wPtr = 0L then
            closeHeap heap
            None
        else
            memWr32 (wPtr + int64 wOffShapeCount) shapeUserStart
            let cbMiss = makeCallback "dinah_miss" picMissDispatch
            let cbExtend = makeCallback "dinah_extend" internExtendDispatch
            let cbSlow = makeCallback "dinah_slow" resolveSlowDispatch
            let regOk =
                registerNativeSymbol heap "dinah_rt_pic_miss" cbMiss.Addr &&
                registerNativeSymbol heap "dinah_rt_intern_extend" cbExtend.Addr &&
                registerNativeSymbol heap "dinah_rt_resolve_slow" cbSlow.Addr
            if not regOk then
                freeCallback cbMiss; freeCallback cbExtend; freeCallback cbSlow
                freeMem wh wPtr
                closeHeap heap
                None
            else
                let sess =
                    { Heap = heap
                      WorldHandle = wh
                      WorldPtr = wPtr
                      PicMissCb = cbMiss
                      InternExtendCb = cbExtend
                      ResolveSlowCb = cbSlow
                      Allocs = Array.create 64 None
                      AllocCount = 0
                      Grants = Array.create 32 None
                      GrantCount = 0
                      RtMod = None }
                match parseMetaCounts dinahRuntimeRbo with
                | None ->
                    freeCallback cbMiss; freeCallback cbExtend; freeCallback cbSlow
                    freeMem wh wPtr
                    closeHeap heap
                    None
                | Some (picCount, selCount, tmplCount, _, _) ->
                    let picBytes = max 64 (picCount * picSlotSize)
                    let (picH, picAddr) = allocZero picBytes
                    let (mcH, mcAddr) = allocZero modCtxSize
                    let (smH, smAddr) = allocZero (max 16 ((selCount + 1) * 4))
                    let (tmH, tmAddr) = allocZero (max 16 (tmplCount * 4))
                    let (shH, shAddr) = allocZero (max 16 (tmplCount * 4))
                    trackAlloc sess picH picAddr
                    trackAlloc sess mcH mcAddr
                    trackAlloc sess smH smAddr
                    trackAlloc sess tmH tmAddr
                    trackAlloc sess shH shAddr
                    memWr64 mcAddr wPtr
                    memWr64 (mcAddr + 8L) (wPtr + int64 wOffSlowOut)
                    memWr64 (mcAddr + 16L) smAddr
                    memWr64 (mcAddr + 24L) tmAddr
                    memWr64 (mcAddr + 32L) shAddr
                    let patches = [ ("__rbt_dinah_pic_base", picAddr); ("__rbt_dinah_mod_ctx", mcAddr) ]
                    match loadModule heap "DinahRuntime" dinahRuntimeRbo patches false with
                    | None ->
#if RBO_HOST
                        eprintfn "[Ring0Dinah] openSession: loadModule DinahRuntime failed"
#endif
                        freeCallback cbMiss; freeCallback cbExtend; freeCallback cbSlow
                        for i = 0 to sess.AllocCount - 1 do
                            match sess.Allocs.[i] with Some a -> freeMem a.Handle a.Addr | None -> ()
                        freeMem wh wPtr
                        closeHeap heap
                        None
                    | Some rtMod ->
                        sess.RtMod <- Some rtMod
                        if populateModuleMeta sess rtMod smAddr tmAddr shAddr then
                            Some sess
                        else
                            freeCallback cbMiss; freeCallback cbExtend; freeCallback cbSlow
                            for i = 0 to sess.AllocCount - 1 do
                                match sess.Allocs.[i] with Some a -> freeMem a.Handle a.Addr | None -> ()
                            freeMem wh wPtr
                            closeHeap heap
                            None

let loadFSharpLibrary (s: DinahSession) (name: string) (fsharpRbo: byte[]) : DynModule option =
    loadModule s.Heap name fsharpRbo [] true

let registerHostObject (s: DinahSession) (methods: (string * int * int64)[]) : int64 =
    let entries = Array.init methods.Length (fun i ->
        let (selName, arity, addr) = methods.[i]
        internSelector s selName, uint32 arity, addr)
    match addTemplateAndShape s.WorldPtr 0 0 0 0L entries with
    | None -> valNull
    | Some (_tid, sid) ->
        match s.RtMod with
        | None -> valNull
        | Some rtMod ->
            setRoot s.Heap 0 (mkSmi (int64 sid))
            if callMain s.Heap (rtMod.TextBase + int64 rtMod.EntryOff) then getRoot s.Heap 0
            else valNull

let private makeRootGetters (s: DinahSession) (bindings: (string * int64)[]) : (string * int * int64)[] option =
    if bindings.Length = 0 then Some [||]
    else
        let stubStride = 16
        let total = bindings.Length * stubStride
        match allocExecCode total with
        | None -> None
        | Some (grant, baseAddr) ->
            let rootsBase = rootsBaseAddr s.Heap
            for i = 0 to bindings.Length - 1 do
                let slot = i + 1
                setRoot s.Heap slot (snd bindings.[i])
                let slotAddr = rootsBase + int64 slot * 8L
                let p = baseAddr + int64 (i * stubStride)
                // movabs rax, slotAddr (48 B8 <u64>); mov rax, [rax] (48 8B 00); ret (C3)
                memWr8 p 0x48
                memWr8 (p + 1L) 0xB8
                memWr64 (p + 2L) slotAddr
                memWr8 (p + 10L) 0x48
                memWr8 (p + 11L) 0x8B
                memWr8 (p + 12L) 0x00
                memWr8 (p + 13L) 0xC3
            match sealExecCode grant total with
            | None -> None
            | Some sealed ->
                trackGrant s sealed
                Some (Array.init bindings.Length (fun i ->
                    (fst bindings.[i], 0, baseAddr + int64 (i * stubStride))))

let loadAndRunUnit (s: DinahSession) (name: string) (dinahUnitRbo: byte[]) (bindings: (string * int64)[]) : int64 option =
    match parseMetaCounts dinahUnitRbo with
    | None -> None
    | Some (picCount, selCount, tmplCount, _, _) ->
        let picBytes = max 64 (picCount * picSlotSize)
        let (picH, picAddr) = allocZero picBytes
        let (mcH, mcAddr) = allocZero modCtxSize
        let (smH, smAddr) = allocZero (max 16 ((selCount + 1) * 4))
        let (tmH, tmAddr) = allocZero (max 16 (tmplCount * 4))
        let (shH, shAddr) = allocZero (max 16 (tmplCount * 4))
        trackAlloc s picH picAddr
        trackAlloc s mcH mcAddr
        trackAlloc s smH smAddr
        trackAlloc s tmH tmAddr
        trackAlloc s shH shAddr
        memWr64 mcAddr s.WorldPtr
        memWr64 (mcAddr + 8L) (s.WorldPtr + int64 wOffSlowOut)
        memWr64 (mcAddr + 16L) smAddr
        memWr64 (mcAddr + 24L) tmAddr
        memWr64 (mcAddr + 32L) shAddr
        let patches = [ ("__rbt_dinah_pic_base", picAddr); ("__rbt_dinah_mod_ctx", mcAddr) ]
        match loadModule s.Heap name dinahUnitRbo patches false with
        | None -> None
        | Some unitMod ->
            if not (populateModuleMeta s unitMod smAddr tmAddr shAddr) then None
            else
                let provOpt =
                    if bindings.Length = 1 && fst bindings.[0] = "$provider" then
                        Some (snd bindings.[0])
                    else
                        match makeRootGetters s bindings with
                        | None -> None
                        | Some methods -> Some (registerHostObject s methods)
                match provOpt with
                | None -> None
                | Some prov ->
                    setRoot s.Heap 0 prov
                    if callMain s.Heap (unitMod.TextBase + int64 unitMod.EntryOff) then
                        Some (getRoot s.Heap 0)
                    else None

let runUnitWithProvider (s: DinahSession) (name: string) (dinahUnitRbo: byte[]) (providerObj: int64) : int64 option =
    loadAndRunUnit s name dinahUnitRbo [| ("$provider", providerObj) |]

let readString (s: DinahSession) (raw: int64) : string =
    if raw <> 0L && (raw &&& 7L) = 0L then
        let abs = s.Heap.HeapBase + int64 (uint32 raw)
        let hdr = uint32 (memRd32 abs)
        if int64 (hdr &&& 0xFFu) = stringTag then
            let len = int (hdr >>> 8)
            let chars = Array.init len (fun i -> char (memRd16 (abs + 4L + int64 (i * 2))))
            System.String chars
        else ""
    else ""

let readSmi (raw: int64) : int64 =
    if isSmi raw then decodeSmi raw else 0L

let picStats (s: DinahSession) : struct (int64 * int64 * int64 * int64) =
    struct (memRd64 (s.WorldPtr + int64 wOffPicMissCalls),
            memRd64 (s.WorldPtr + int64 wOffPicNormalFills),
            memRd64 (s.WorldPtr + int64 wOffPicProxyFills),
            memRd64 (s.WorldPtr + int64 wOffPicSlowFills))

let closeSession (s: DinahSession) =
    closeHeap s.Heap
    freeCallback s.PicMissCb
    freeCallback s.InternExtendCb
    freeCallback s.ResolveSlowCb
    for i = 0 to s.GrantCount - 1 do
        match s.Grants.[i] with
        | Some g -> freeExecCode g
        | None -> ()
    s.GrantCount <- 0
    for i = 0 to s.AllocCount - 1 do
        match s.Allocs.[i] with
        | Some a -> freeMem a.Handle a.Addr
        | None -> ()
    s.AllocCount <- 0
    freeMem s.WorldHandle s.WorldPtr
