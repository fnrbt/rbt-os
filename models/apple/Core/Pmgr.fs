namespace FakeApple

open System.Collections.Generic

/// Apple PMGR (Power Manager) + CPU RVBAR/START SMP Bringup + Apple Watchdog stub.
type ApplePmgrModel(host: IHost) =
    let regs = Dictionary<uint64, uint32>()
    let rvbar = Array.zeroCreate<uint64> 16
    let mutable psTransitions = 0UL
    let mutable resetsAsserted = 0UL
    let mutable cpuStarts = 0UL

    // Custom PMGR CPU bringup region at offset 0x13000..0x130FF:
    //   +0x13000 + cpu*8 : RVBAR_LO / RVBAR_HI (64-bit entry address)
    //   +0x13080         : CPU_START bitmask (writing bit N starts CPU N at rvbar[N])
    let cpuCtlBase = 0x13000UL

    member _.PsTransitions = psTransitions
    member _.ResetsAsserted = resetsAsserted
    member _.CpuStarts = cpuStarts

    member _.Read(off: uint64) : uint64 =
        if off >= cpuCtlBase && off < cpuCtlBase + 0x80UL then
            let idx = int ((off - cpuCtlBase) >>> 3)
            if (off &&& 4UL) = 0UL then rvbar.[idx] &&& 0xFFFFFFFFUL
            else rvbar.[idx] >>> 32
        else
            match regs.TryGetValue(off) with
            | true, v -> uint64 v
            | false, _ ->
                // Default power domains active (PS_ACTUAL = 0xF, PS_TARGET = 0xF -> 0xFF)
                0xFFUL

    member _.Write(off: uint64, value: uint64) =
        let v = uint32 (value &&& 0xFFFFFFFFUL)
        if off >= cpuCtlBase && off < cpuCtlBase + 0x80UL then
            let idx = int ((off - cpuCtlBase) >>> 3)
            if (off &&& 4UL) = 0UL then
                rvbar.[idx] <- (rvbar.[idx] &&& 0xFFFFFFFF00000000UL) ||| uint64 v
            else
                rvbar.[idx] <- (rvbar.[idx] &&& 0x00000000FFFFFFFFUL) ||| (uint64 v <<< 32)
        elif off = cpuCtlBase + 0x80UL then
            for cpu in 1 .. host.NumCpus - 1 do
                if (v &&& (1u <<< cpu)) <> 0u then
                    cpuStarts <- cpuStarts + 1UL
                    host.StartCpu(cpu, rvbar.[cpu])
        else
            let target = v &&& 0xFu
            let resetBit = v &&& 0x80000000u
            let devDis = v &&& (1u <<< 10)
            let autoEn = v &&& (1u <<< 28)
            let minSt = v &&& 0x000F0000u
            if resetBit <> 0u then resetsAsserted <- resetsAsserted + 1UL
            psTransitions <- psTransitions + 1UL
            // Immediately reflect PS_TARGET into PS_ACTUAL [7:4]
            let next = resetBit ||| autoEn ||| minSt ||| devDis ||| (target <<< 4) ||| target
            regs.[off] <- next

/// Minimal Apple Watchdog (`apple,t8103-wdt`) stub so Linux `apple_wdt` probes cleanly.
type AppleWdtModel() =
    let mutable wdtTime = 0u
    let mutable wdtCmp = 0xFFFFFFFFu
    let mutable wdtCtrl = 0u

    member _.Read(off: uint64) : uint64 =
        match off with
        | 0x10UL -> uint64 wdtTime
        | 0x14UL -> uint64 wdtCmp
        | 0x1CUL -> uint64 wdtCtrl
        | _ -> 0UL

    member _.Write(off: uint64, value: uint64) =
        let v = uint32 (value &&& 0xFFFFFFFFUL)
        match off with
        | 0x10UL -> wdtTime <- v
        | 0x14UL -> wdtCmp <- v
        | 0x1CUL -> wdtCtrl <- v
        | _ -> ()
