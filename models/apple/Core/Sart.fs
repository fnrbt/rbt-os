namespace FakeApple

/// Apple SART (Simple Address Resolution Table) DMA allowlist filter.
/// Supports SARTv2 (M1 T8103: `apple,t8103-sart`) and SARTv3 (M2/M3: `apple,t6000-sart`).
type AppleSartModel(profile: SocProfile) =
    let isV3 = profile = SocProfile.M2_T8112
    let cfg = Array.zeroCreate<uint32> 16
    let paddr = Array.zeroCreate<uint32> 16
    let sizeV3 = Array.zeroCreate<uint32> 16
    let mutable allowedCount = 0UL

    member _.AllowedRegionsCount =
        let mutable n = 0
        for i in 0 .. 15 do
            let flags = if isV3 then cfg.[i] else cfg.[i] >>> 24
            if flags <> 0u then n <- n + 1
        n

    member _.AddEvents = allowedCount

    member _.IsAllowed(addr: uint64, len: uint64) : bool =
        let mutable ok = false
        for i in 0 .. 15 do
            if not ok then
                let flags, baseAddr, sz =
                    if isV3 then
                        cfg.[i], uint64 paddr.[i] <<< 12, uint64 sizeV3.[i] <<< 12
                    else
                        cfg.[i] >>> 24, uint64 paddr.[i] <<< 12, uint64 (cfg.[i] &&& 0xFFFFFFu) <<< 12
                if flags <> 0u && addr >= baseAddr && addr + len <= baseAddr + sz then
                    ok <- true
        ok

    member _.Read(off: uint64) : uint64 =
        if off < 0x40UL then uint64 cfg.[int (off >>> 2)]
        elif off < 0x80UL then uint64 paddr.[int ((off - 0x40UL) >>> 2)]
        elif isV3 && off < 0xC0UL then uint64 sizeV3.[int ((off - 0x80UL) >>> 2)]
        else 0UL

    member _.Write(off: uint64, value: uint64) =
        let v = uint32 (value &&& 0xFFFFFFFFUL)
        if off < 0x40UL then
            let idx = int (off >>> 2)
            cfg.[idx] <- v
            let flags = if isV3 then v else v >>> 24
            if flags <> 0u then allowedCount <- allowedCount + 1UL
        elif off < 0x80UL then
            paddr.[int ((off - 0x40UL) >>> 2)] <- v
        elif isV3 && off < 0xC0UL then
            sizeV3.[int ((off - 0x80UL) >>> 2)] <- v
