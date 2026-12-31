namespace FakeApple

open System
open System.Collections.Generic

/// Apple DART 16 KB IOMMU Model supporting BOTH:
///   - M1 T8020 (`apple,t8103-dart`, 32-bit IAS -> 36-bit OAS, 16 streams, 4 TTBRs/stream, APPLE_DART PTE)
///   - M2/M3 T8110 (`apple,t8110-dart`, 36-bit IAS -> 42-bit OAS, 64 streams, 1 TTBR/stream, APPLE_DART2 PTE)
/// Performs real 16 KB L1/L2 page-table walks in guest RAM, caches in a real per-stream TLB
/// invalidated ONLY on explicit TLB invalidate commands, and traps/raises IRQ on faults.
type AppleDartModel(host: IHost, raiseFaultIrq: bool -> unit) =
    let isT8110 = host.Profile = SocProfile.M2_T8112
    let pageShift = 14 // 16 KB pages
    let pageSize = 1UL <<< pageShift
    let pageMask = pageSize - 1UL
    let numStreams = if isT8110 then 64 else 16
    let ttbrCount = if isT8110 then 1 else 4

    let mutable streamsEnabled = Array.create 8 0u
    let tcr = Array.zeroCreate<uint32> 256
    let ttbr = Array.init 256 (fun _ -> Array.zeroCreate<uint32> 4)
    let mutable configLock = 0u
    let mutable streamSelect = Array.zeroCreate<uint32> 8
    let mutable errorReg = 0u
    let mutable errorMask = 0u
    let mutable errorAddr = 0UL
    let mutable errorStreams = Array.zeroCreate<uint32> 8

    // Software TLB: (sid, vpn) -> (physBase, canRead, canWrite)
    let tlb = Dictionary<uint64, struct(uint64 * bool * bool)>()
    let pteBuf = Array.zeroCreate<byte> 8

    // Stats
    let mutable translations = 0UL
    let mutable tlbHits = 0UL
    let mutable tlbMisses = 0UL
    let mutable tlbInvalidations = 0UL
    let mutable faults = 0UL
    let mutable bypassOps = 0UL

    let isStreamEnabled (sid: int) =
        let w = sid >>> 5
        let bit = 1u <<< (sid &&& 31)
        (streamsEnabled.[w] &&& bit) <> 0u

    let recordFault (sid: int) (iova: uint64) (code: uint32) =
        faults <- faults + 1UL
        errorAddr <- iova
        if isT8110 then
            errorReg <- 0x80000000u ||| ((uint32 sid &&& 0xFFu) <<< 20) ||| (code &&& 0x7FFFu)
            errorStreams.[sid >>> 5] <- errorStreams.[sid >>> 5] ||| (1u <<< (sid &&& 31))
            if errorMask = 0u then raiseFaultIrq true
        else
            errorReg <- 0x80000000u ||| ((uint32 sid &&& 0xFu) <<< 24) ||| (code &&& 0xFFFu)
            raiseFaultIrq true

    let flushSid (sid: int) =
        let toRemove = ResizeArray<uint64>()
        let prefix = uint64 sid <<< 48
        for kv in tlb do
            if (kv.Key &&& 0xFFFF000000000000UL) = prefix then
                toRemove.Add(kv.Key)
        for k in toRemove do tlb.Remove(k) |> ignore

    let readPte (paddr: uint64) : uint64 option =
        if host.DmaRead(paddr, pteBuf, 0, 8) then Some (Bytes.rdU64 pteBuf 0)
        else None

    member _.Translations = translations
    member _.TlbHits = tlbHits
    member _.TlbMisses = tlbMisses
    member _.TlbInvalidations = tlbInvalidations
    member _.Faults = faults
    member _.BypassOps = bypassOps

    /// Translate a device DMA IOVA on stream `sid` to a physical address.
    member _.Translate(sid: int, iova: uint64, isWrite: bool) : uint64 option =
        if sid < 0 || sid >= numStreams then
            recordFault 0 iova 1u
            None
        else
            let t = tcr.[sid]
            let isBypass =
                if isT8110 then (t &&& 2u) <> 0u // DART_T8110_TCR_BYPASS_DART
                else (t &&& (1u <<< 8)) <> 0u    // DART_T8020_TCR_BYPASS_DART
            let isTranslate =
                if isT8110 then (t &&& 1u) <> 0u // DART_T8110_TCR_TRANSLATE_ENABLE
                else (t &&& (1u <<< 7)) <> 0u    // DART_T8020_TCR_TRANSLATE_ENABLE

            if isBypass then
                bypassOps <- bypassOps + 1UL
                Some iova
            elif not isTranslate || not (isStreamEnabled sid) then
                recordFault sid iova (if isT8110 then 1u else 1u) // NO_TTBR / disabled
                None
            else
                translations <- translations + 1UL
                let vpn = iova >>> pageShift
                let key = (uint64 sid <<< 48) ||| (vpn &&& 0xFFFFFFFFFFFFUL)
                match tlb.TryGetValue(key) with
                | true, struct(pBase, canR, canW) ->
                    tlbHits <- tlbHits + 1UL
                    if (isWrite && not canW) || (not isWrite && not canR) then
                        let code =
                            if isT8110 then (if isWrite then 1u <<< 4 else 1u <<< 5)
                            else (if isWrite then 1u <<< 3 else 1u <<< 4)
                        recordFault sid iova code
                        None
                    else
                        Some (pBase ||| (iova &&& pageMask))
                | false, _ ->
                    tlbMisses <- tlbMisses + 1UL
                    // 16 KB DART walk: TTBR[0] -> L1 (index = (iova >> 25) & 0x7FF) -> L2 (index = (iova >> 14) & 0x7FF)
                    let rawTtbr = ttbr.[sid].[0]
                    let ttbrValid =
                        if isT8110 then (rawTtbr &&& 1u) <> 0u
                        else (rawTtbr &&& 0x80000000u) <> 0u
                    if not ttbrValid then
                        recordFault sid iova 1u // NO_TTBR
                        None
                    else
                        let l1Table =
                            if isT8110 then (uint64 (rawTtbr >>> 2)) <<< 14
                            else (uint64 (rawTtbr &&& 0x7FFFFFFFu)) <<< 12
                        let l1Idx = (iova >>> 25) &&& 0x7FFUL
                        match readPte (l1Table + l1Idx * 8UL) with
                        | None ->
                            recordFault sid iova (if isT8110 then 1u <<< 2 else 1u <<< 1) // NO_PMD
                            None
                        | Some l1Pte when (l1Pte &&& 1UL) = 0UL ->
                            recordFault sid iova (if isT8110 then 1u <<< 2 else 1u <<< 1)
                            None
                        | Some l1Pte ->
                            let l2Table =
                                if isT8110 then (l1Pte &&& 0x3FFFFFFC00UL) <<< 4
                                else l1Pte &&& 0xFFFFFF000UL
                            let l2Idx = (iova >>> 14) &&& 0x7FFUL
                            match readPte (l2Table + l2Idx * 8UL) with
                            | None ->
                                recordFault sid iova (if isT8110 then 1u <<< 3 else 1u <<< 2) // NO_PTE
                                None
                            | Some l2Pte when (l2Pte &&& 1UL) = 0UL ->
                                recordFault sid iova (if isT8110 then 1u <<< 3 else 1u <<< 2)
                                None
                            | Some l2Pte ->
                                let pBase, canR, canW =
                                    if isT8110 then
                                        let pb = (l2Pte &&& 0x3FFFFFFC00UL) <<< 4
                                        let nr = (l2Pte &&& (1UL <<< 3)) <> 0UL
                                        let nw = (l2Pte &&& (1UL <<< 2)) <> 0UL
                                        pb, not nr, not nw
                                    else
                                        let pb = l2Pte &&& 0xFFFFFF000UL
                                        let nr = (l2Pte &&& (1UL <<< 8)) <> 0UL
                                        let nw = (l2Pte &&& (1UL <<< 7)) <> 0UL
                                        pb, not nr, not nw
                                tlb.[key] <- struct(pBase, canR, canW)
                                if (isWrite && not canW) || (not isWrite && not canR) then
                                    let code =
                                        if isT8110 then (if isWrite then 1u <<< 4 else 1u <<< 5)
                                        else (if isWrite then 1u <<< 3 else 1u <<< 4)
                                    recordFault sid iova code
                                    None
                                else
                                    Some (pBase ||| (iova &&& pageMask))

    member _.Read(off: uint64) : uint64 =
        match off with
        | 0x00UL -> uint64 (uint32 pageShift <<< 24) // DART_PARAMS1
        | 0x04UL -> 1UL // DART_PARAMS2: BYPASS_SUPPORT
        | _ when not isT8110 ->
            match off with
            | 0x20UL -> 0UL // STREAM_COMMAND (never busy)
            | 0x34UL -> uint64 streamSelect.[0]
            | 0x40UL -> uint64 errorReg
            | 0x50UL -> errorAddr &&& 0xFFFFFFFFUL
            | 0x54UL -> errorAddr >>> 32
            | 0x60UL -> uint64 configLock
            | 0xFCUL -> uint64 streamsEnabled.[0]
            | o when o >= 0x100UL && o < 0x140UL ->
                uint64 tcr.[int ((o - 0x100UL) >>> 2)]
            | o when o >= 0x200UL && o < 0x300UL ->
                let idx = int ((o - 0x200UL) >>> 2)
                uint64 ttbr.[idx / 4].[idx % 4]
            | _ -> 0UL
        | _ -> // T8110
            match off with
            | 0x08UL -> // DART_T8110_PARAMS3: PA=42, VA=36, VER=2.0
                (42UL <<< 24) ||| (36UL <<< 16) ||| (2UL <<< 8)
            | 0x0CUL -> // DART_T8110_PARAMS4: NUM_CLIENTS=1, NUM_SIDS=64
                (1UL <<< 16) ||| uint64 numStreams
            | 0x80UL -> 0UL // TLB_CMD (never busy)
            | 0x100UL -> uint64 errorReg
            | 0x104UL -> uint64 errorMask
            | 0x170UL -> errorAddr &&& 0xFFFFFFFFUL
            | 0x174UL -> errorAddr >>> 32
            | o when o >= 0x1C0UL && o < 0x1E0UL ->
                uint64 errorStreams.[int ((o - 0x1C0UL) >>> 2)]
            | 0x200UL -> uint64 configLock
            | o when o >= 0xC00UL && o < 0xC20UL ->
                uint64 streamsEnabled.[int ((o - 0xC00UL) >>> 2)]
            | o when o >= 0x1000UL && o < 0x1400UL ->
                let sid = int ((o - 0x1000UL) >>> 2)
                if sid < numStreams then uint64 tcr.[sid] else 0UL
            | o when o >= 0x1400UL && o < 0x1800UL ->
                let sid = int ((o - 0x1400UL) >>> 2)
                if sid < numStreams then uint64 ttbr.[sid].[0] else 0UL
            | _ -> 0UL

    member _.Write(off: uint64, value: uint64) =
        let v = uint32 (value &&& 0xFFFFFFFFUL)
        if not isT8110 then
            match off with
            | 0x20UL -> // DART_T8020_STREAM_COMMAND
                if (v &&& (1u <<< 20)) <> 0u then // INVALIDATE
                    tlbInvalidations <- tlbInvalidations + 1UL
                    let sel = streamSelect.[0]
                    for s in 0 .. numStreams - 1 do
                        if (sel &&& (1u <<< s)) <> 0u then flushSid s
            | 0x34UL -> streamSelect.[0] <- v
            | 0x40UL -> // W1C error
                errorReg <- errorReg &&& (~~~v)
                if (errorReg &&& 0x80000000u) = 0u then raiseFaultIrq false
            | 0x60UL -> configLock <- configLock ||| v
            | 0xFCUL -> streamsEnabled.[0] <- v
            | o when o >= 0x100UL && o < 0x140UL ->
                let sid = int ((o - 0x100UL) >>> 2)
                if sid < numStreams then tcr.[sid] <- v
            | o when o >= 0x200UL && o < 0x300UL ->
                let idx = int ((o - 0x200UL) >>> 2)
                let sid = idx / 4
                let slot = idx % 4
                if sid < numStreams then ttbr.[sid].[slot] <- v
            | _ -> ()
        else
            match off with
            | 0x80UL -> // DART_T8110_TLB_CMD
                let op = (v >>> 8) &&& 7u
                let sid = int (v &&& 0xFFu)
                tlbInvalidations <- tlbInvalidations + 1UL
                if op = 0u then tlb.Clear()
                elif op = 1u && sid < numStreams then flushSid sid
            | 0x100UL ->
                errorReg <- errorReg &&& (~~~v)
                if (errorReg &&& 0x80000000u) = 0u then raiseFaultIrq false
            | 0x104UL -> errorMask <- v
            | o when o >= 0x1C0UL && o < 0x1E0UL ->
                let w = int ((o - 0x1C0UL) >>> 2)
                errorStreams.[w] <- errorStreams.[w] &&& (~~~v)
            | 0x200UL -> configLock <- configLock ||| v
            | 0x204UL -> configLock <- configLock &&& (~~~v)
            | o when o >= 0xC00UL && o < 0xC20UL ->
                let w = int ((o - 0xC00UL) >>> 2)
                streamsEnabled.[w] <- streamsEnabled.[w] ||| v
            | o when o >= 0xC20UL && o < 0xC40UL ->
                let w = int ((o - 0xC20UL) >>> 2)
                streamsEnabled.[w] <- streamsEnabled.[w] &&& (~~~v)
            | o when o >= 0x1000UL && o < 0x1400UL ->
                let sid = int ((o - 0x1000UL) >>> 2)
                if sid < numStreams then tcr.[sid] <- v
            | o when o >= 0x1400UL && o < 0x1800UL ->
                let sid = int ((o - 0x1400UL) >>> 2)
                if sid < numStreams then ttbr.[sid].[0] <- v
            | _ -> ()
