namespace FakeApple

open System

/// Apple Interrupt Controller (AICv1 for M1 T8103, AICv2 for M2/M3 T8112/T8122)
/// plus Apple IMP-DEF Fast-IPI & PMC system registers.
type AppleAicModel(host: IHost) =
    let isV2 = host.Profile = SocProfile.M2_T8112
    let maxCpus = max 1 (min 16 host.NumCpus)
    let nrDie = if isV2 then 2 else 1
    let maxDie = if isV2 then 2 else 1
    let nrIrq = if isV2 then 1024 else 896
    let maxIrq = 1024
    let maskWords = maxIrq / 32

    // Per-die IRQ state (each die has up to 1024 IRQs)
    let hwState = Array.init nrDie (fun _ -> Array.zeroCreate<uint32> maskWords)
    let swState = Array.init nrDie (fun _ -> Array.zeroCreate<uint32> maskWords)
    let masked  = Array.init nrDie (fun _ -> Array.create maskWords 0xFFFFFFFFu)
    let targetCpu = Array.init nrDie (fun _ -> Array.create maxIrq 1u) // default CPU 0

    // Legacy AICv1 IPI state (bit 0 = OTHER, bit 31 = SELF)
    let ipiPending = Array.zeroCreate<uint32> maxCpus
    let ipiMasked  = Array.create maxCpus 0x80000001u

    // Apple Fast-IPI & IMP-DEF sysregs per CPU
    let fastIpiPending = Array.zeroCreate<bool> maxCpus
    let vmTmrFiqEna = Array.zeroCreate<uint64> maxCpus
    let ipiCr = Array.zeroCreate<uint64> maxCpus
    let pmcr0 = Array.zeroCreate<uint64> maxCpus
    let upmcr0 = Array.zeroCreate<uint64> maxCpus

    // AIC2 config register
    let mutable aic2Config = 1u // AIC2_CONFIG_ENABLE
    let mutable aic1Config = 0u

    // Stats
    let mutable hwIrqsDelivered = 0UL
    let mutable fastIpisSent = 0UL
    let mutable legacyIpisSent = 0UL

    // AICv2 per-die register layout starting at 0x2000:
    //   IRQ_CFG:  maxIrq * 4          (0x1000)
    //   SW_SET:   (maxIrq/32) * 4     (0x80)
    //   SW_CLR:   (maxIrq/32) * 4     (0x80)
    //   MASK_SET: (maxIrq/32) * 4     (0x80)
    //   MASK_CLR: (maxIrq/32) * 4     (0x80)
    //   HW_STATE: (maxIrq/32) * 4     (0x80)
    let v2IrqCfgOff = 0x2000UL
    let v2SwSetOff  = uint64 (maxIrq * 4)
    let v2SwClrOff  = v2SwSetOff + uint64 (maskWords * 4)
    let v2MaskSetOff = v2SwClrOff + uint64 (maskWords * 4)
    let v2MaskClrOff = v2MaskSetOff + uint64 (maskWords * 4)
    let v2HwStateOff = v2MaskClrOff + uint64 (maskWords * 4)
    let v2DieStride  = v2HwStateOff + uint64 (maskWords * 4) // 0x1280

    let clampCpu (cpu: int) =
        if cpu < 0 then 0
        elif cpu >= maxCpus then 0
        else cpu

    let updateCpuIrq (cpu: int) =
        let c = clampCpu cpu
        let cpuBit = 1u <<< c
        let mutable pending = false
        if not isV2 then
            if (ipiPending.[c] &&& (~~~ipiMasked.[c])) <> 0u then
                pending <- true
        if not pending then
            let mutable d = 0
            while d < nrDie && not pending do
                let mutable w = 0
                while w < maskWords && not pending do
                    let active = (hwState.[d].[w] ||| swState.[d].[w]) &&& (~~~masked.[d].[w])
                    if active <> 0u then
                        let mutable b = 0
                        while b < 32 && not pending do
                            if (active &&& (1u <<< b)) <> 0u then
                                let irq = (w <<< 5) + b
                                if irq < nrIrq then
                                    if isV2 then
                                        // AIC2 routes IRQs across enabled CPUs (prefer CPU 0 or matching target)
                                        let tgt = int (targetCpu.[d].[irq] &&& 0xFu)
                                        if tgt = c || (tgt >= maxCpus && c = 0) then
                                            pending <- true
                                    else
                                        if (targetCpu.[d].[irq] &&& cpuBit) <> 0u || (targetCpu.[d].[irq] = 0u && c = 0) then
                                            pending <- true
                            b <- b + 1
                    w <- w + 1
                d <- d + 1
        host.SetCpuIrq(c, pending)

    let updateAllCpuIrqs () =
        for c in 0 .. maxCpus - 1 do
            updateCpuIrq c

    let readEventForCpu (cpu: int) : uint32 =
        let c = clampCpu cpu
        let cpuBit = 1u <<< c
        // Check legacy AICv1 IPI first
        if not isV2 then
            let eff = ipiPending.[c] &&& (~~~ipiMasked.[c])
            if (eff &&& 0x80000000u) <> 0u then
                ipiMasked.[c] <- ipiMasked.[c] ||| 0x80000000u
                updateCpuIrq c
                (4u <<< 16) ||| 2u // AIC_EVENT_TYPE_IPI | AIC_EVENT_IPI_SELF
            elif (eff &&& 1u) <> 0u then
                ipiMasked.[c] <- ipiMasked.[c] ||| 1u
                updateCpuIrq c
                (4u <<< 16) ||| 1u // AIC_EVENT_TYPE_IPI | AIC_EVENT_IPI_OTHER
            else
                // Scan HW/SW IRQs
                let mutable found = 0u
                let mutable w = 0
                while w < maskWords && found = 0u do
                    let active = (hwState.[0].[w] ||| swState.[0].[w]) &&& (~~~masked.[0].[w])
                    if active <> 0u then
                        let mutable b = 0
                        while b < 32 && found = 0u do
                            let bit = 1u <<< b
                            if (active &&& bit) <> 0u then
                                let irq = (w <<< 5) + b
                                if irq < nrIrq && ((targetCpu.[0].[irq] &&& cpuBit) <> 0u || (targetCpu.[0].[irq] = 0u && c = 0)) then
                                    // Auto-mask on event read (real AIC behavior!)
                                    masked.[0].[w] <- masked.[0].[w] ||| bit
                                    hwIrqsDelivered <- hwIrqsDelivered + 1UL
                                    found <- (1u <<< 16) ||| uint32 irq
                            b <- b + 1
                    w <- w + 1
                updateAllCpuIrqs ()
                found
        else
            let mutable found = 0u
            let mutable d = 0
            while d < nrDie && found = 0u do
                let mutable w = 0
                while w < maskWords && found = 0u do
                    let active = (hwState.[d].[w] ||| swState.[d].[w]) &&& (~~~masked.[d].[w])
                    if active <> 0u then
                        let mutable b = 0
                        while b < 32 && found = 0u do
                            let bit = 1u <<< b
                            if (active &&& bit) <> 0u then
                                let irq = (w <<< 5) + b
                                let tgt = int (targetCpu.[d].[irq] &&& 0xFu)
                                if irq < nrIrq && (tgt = c || (tgt >= maxCpus && c = 0)) then
                                    masked.[d].[w] <- masked.[d].[w] ||| bit
                                    hwIrqsDelivered <- hwIrqsDelivered + 1UL
                                    found <- (uint32 d <<< 24) ||| (1u <<< 16) ||| uint32 irq
                            b <- b + 1
                    w <- w + 1
                d <- d + 1
            updateAllCpuIrqs ()
            found

    member _.HwIrqsDelivered = hwIrqsDelivered
    member _.FastIpisSent = fastIpisSent
    member _.IsV2 = isV2

    member _.SetHwIrq(die: int, irq: int, level: bool) =
        if die >= 0 && die < nrDie && irq >= 0 && irq < nrIrq then
            let w = irq >>> 5
            let bit = 1u <<< (irq &&& 31)
            let prev = (hwState.[die].[w] &&& bit) <> 0u
            if prev <> level then
                if level then hwState.[die].[w] <- hwState.[die].[w] ||| bit
                else hwState.[die].[w] <- hwState.[die].[w] &&& (~~~bit)
                updateAllCpuIrqs ()

    member _.ReadEvent() : uint64 =
        uint64 (readEventForCpu (host.CurrentCpu()))

    member _.Read(off: uint64) : uint64 =
        let curCpu = clampCpu (host.CurrentCpu())
        if not isV2 then
            match off with
            | 0x0004UL -> uint64 nrIrq // AIC_INFO
            | 0x0010UL -> uint64 aic1Config
            | 0x2000UL -> uint64 curCpu // AIC_WHOAMI
            | 0x2004UL -> uint64 (readEventForCpu curCpu) // AIC_EVENT
            | o when o >= 0x3000UL && o < 0x4000UL ->
                let idx = int ((o - 0x3000UL) >>> 2)
                if idx < maxIrq then uint64 targetCpu.[0].[idx] else 0UL
            | o when o >= 0x4000UL && o < 0x4080UL ->
                uint64 swState.[0].[int ((o - 0x4000UL) >>> 2)]
            | o when o >= 0x4100UL && o < 0x4180UL ->
                uint64 masked.[0].[int ((o - 0x4100UL) >>> 2)]
            | o when o >= 0x4200UL && o < 0x4280UL ->
                uint64 hwState.[0].[int ((o - 0x4200UL) >>> 2)]
            | _ -> 0UL
        else
            match off with
            | 0x0000UL -> 2UL // AIC2_VERSION
            | 0x0004UL -> uint64 (uint32 nrIrq ||| (uint32 (nrDie - 1) <<< 24)) // AIC2_INFO1
            | 0x0008UL -> 0UL // AIC2_INFO2
            | 0x000CUL -> uint64 (uint32 maxIrq ||| (uint32 maxDie <<< 24)) // AIC2_INFO3
            | 0x0014UL -> uint64 aic2Config
            | o when o >= v2IrqCfgOff ->
                let rel = o - v2IrqCfgOff
                let die = int (rel / v2DieStride)
                let doff = rel % v2DieStride
                if die >= 0 && die < nrDie then
                    if doff < v2SwSetOff then
                        uint64 targetCpu.[die].[int (doff >>> 2)]
                    elif doff < v2SwClrOff then
                        uint64 swState.[die].[int ((doff - v2SwSetOff) >>> 2)]
                    elif doff < v2MaskSetOff then
                        0UL
                    elif doff < v2MaskClrOff then
                        uint64 masked.[die].[int ((doff - v2MaskSetOff) >>> 2)]
                    elif doff < v2HwStateOff then
                        0UL
                    else
                        uint64 hwState.[die].[int ((doff - v2HwStateOff) >>> 2)]
                else 0UL
            | _ -> 0UL

    member _.Write(off: uint64, value: uint64) =
        let v = uint32 (value &&& 0xFFFFFFFFUL)
        let curCpu = clampCpu (host.CurrentCpu())
        if not isV2 then
            match off with
            | 0x0010UL -> aic1Config <- v
            | 0x2008UL -> // AIC_IPI_SEND
                if (v &&& 0x80000000u) <> 0u then
                    ipiPending.[curCpu] <- ipiPending.[curCpu] ||| 0x80000000u
                    legacyIpisSent <- legacyIpisSent + 1UL
                    updateCpuIrq curCpu
                for c in 0 .. maxCpus - 1 do
                    if (v &&& (1u <<< c)) <> 0u then
                        ipiPending.[c] <- ipiPending.[c] ||| 1u
                        legacyIpisSent <- legacyIpisSent + 1UL
                        updateCpuIrq c
            | 0x200CUL -> // AIC_IPI_ACK
                ipiPending.[curCpu] <- ipiPending.[curCpu] &&& (~~~v)
                updateCpuIrq curCpu
            | 0x2024UL -> // AIC_IPI_MASK_SET
                ipiMasked.[curCpu] <- ipiMasked.[curCpu] ||| v
                updateCpuIrq curCpu
            | 0x2028UL -> // AIC_IPI_MASK_CLR
                ipiMasked.[curCpu] <- ipiMasked.[curCpu] &&& (~~~v)
                updateCpuIrq curCpu
            | o when o >= 0x3000UL && o < 0x4000UL ->
                let idx = int ((o - 0x3000UL) >>> 2)
                if idx < maxIrq then
                    targetCpu.[0].[idx] <- v
                    updateAllCpuIrqs ()
            | o when o >= 0x4000UL && o < 0x4080UL ->
                let w = int ((o - 0x4000UL) >>> 2)
                swState.[0].[w] <- swState.[0].[w] ||| v
                updateAllCpuIrqs ()
            | o when o >= 0x4080UL && o < 0x4100UL ->
                let w = int ((o - 0x4080UL) >>> 2)
                swState.[0].[w] <- swState.[0].[w] &&& (~~~v)
                updateAllCpuIrqs ()
            | o when o >= 0x4100UL && o < 0x4180UL ->
                let w = int ((o - 0x4100UL) >>> 2)
                masked.[0].[w] <- masked.[0].[w] ||| v
                updateAllCpuIrqs ()
            | o when o >= 0x4180UL && o < 0x4200UL ->
                let w = int ((o - 0x4180UL) >>> 2)
                masked.[0].[w] <- masked.[0].[w] &&& (~~~v)
                updateAllCpuIrqs ()
            | o when o >= 0x5000UL && o < 0x6000UL ->
                let c = int ((o - 0x5000UL) >>> 7)
                let sub = (o - 0x5000UL) &&& 0x7FUL
                if c >= 0 && c < maxCpus then
                    match sub with
                    | 0x08UL -> ipiPending.[c] <- ipiPending.[c] ||| v; updateCpuIrq c
                    | 0x0CUL -> ipiPending.[c] <- ipiPending.[c] &&& (~~~v); updateCpuIrq c
                    | 0x24UL -> ipiMasked.[c] <- ipiMasked.[c] ||| v; updateCpuIrq c
                    | 0x28UL -> ipiMasked.[c] <- ipiMasked.[c] &&& (~~~v); updateCpuIrq c
                    | _ -> ()
            | _ -> ()
        else
            match off with
            | 0x0010UL -> () // AIC2_RESET
            | 0x0014UL -> aic2Config <- v
            | o when o >= v2IrqCfgOff ->
                let rel = o - v2IrqCfgOff
                let die = int (rel / v2DieStride)
                let doff = rel % v2DieStride
                if die >= 0 && die < nrDie then
                    if doff < v2SwSetOff then
                        targetCpu.[die].[int (doff >>> 2)] <- v
                    elif doff < v2SwClrOff then
                        let w = int ((doff - v2SwSetOff) >>> 2)
                        swState.[die].[w] <- swState.[die].[w] ||| v
                    elif doff < v2MaskSetOff then
                        let w = int ((doff - v2SwClrOff) >>> 2)
                        swState.[die].[w] <- swState.[die].[w] &&& (~~~v)
                    elif doff < v2MaskClrOff then
                        let w = int ((doff - v2MaskSetOff) >>> 2)
                        masked.[die].[w] <- masked.[die].[w] ||| v
                    elif doff < v2HwStateOff then
                        let w = int ((doff - v2MaskClrOff) >>> 2)
                        masked.[die].[w] <- masked.[die].[w] &&& (~~~v)
                    updateAllCpuIrqs ()
            | _ -> ()

    member _.SysRegRead(cpu: int, regId: uint32) : uint64 =
        let c = clampCpu cpu
        match regId with
        | SysRegId.IpiSr -> if fastIpiPending.[c] then 1UL else 0UL
        | SysRegId.VmTmrFiq -> vmTmrFiqEna.[c]
        | SysRegId.IpiCr -> ipiCr.[c]
        | SysRegId.Pmcr0 -> pmcr0.[c]
        | SysRegId.Upmcr0 -> upmcr0.[c]
        | SysRegId.Upmsr -> 0UL
        | _ -> 0UL

    member _.SysRegWrite(cpu: int, regId: uint32, value: uint64) =
        let c = clampCpu cpu
        match regId with
        | SysRegId.IpiRrLocal ->
            let targetIdx = int (value &&& 0xFFUL)
            // Keep same cluster (cluster = c / 4, idx = c % 4)
            let cluster = c / 4
            let dst = cluster * 4 + targetIdx
            if dst >= 0 && dst < maxCpus then
                fastIpiPending.[dst] <- true
                fastIpisSent <- fastIpisSent + 1UL
                host.SetCpuFiq(dst, true)
        | SysRegId.IpiRrGlobal ->
            let targetIdx = int (value &&& 0xFFUL)
            let cluster = int ((value >>> 16) &&& 0xFFUL)
            let dst = cluster * 4 + targetIdx
            if dst >= 0 && dst < maxCpus then
                fastIpiPending.[dst] <- true
                fastIpisSent <- fastIpisSent + 1UL
                host.SetCpuFiq(dst, true)
        | SysRegId.IpiSr ->
            if (value &&& 1UL) <> 0UL then
                fastIpiPending.[c] <- false
                host.SetCpuFiq(c, false)
        | SysRegId.VmTmrFiq -> vmTmrFiqEna.[c] <- value
        | SysRegId.IpiCr -> ipiCr.[c] <- value
        | SysRegId.Pmcr0 -> pmcr0.[c] <- value
        | SysRegId.Upmcr0 -> upmcr0.[c] <- value
        | _ -> ()
