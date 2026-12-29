[<AutoOpen>]
module UserCpu

// Each AP needs a private TSS: the processor marks its descriptor busy on LTR,
// and IST1 must point to a stack belonging only to that CPU. Returns the TSS.
let umCpuSetup (rsp0: KPtr) (reloadCs: bool) : KPtr =
    let pg = pageAllocK ()
    let df = pageAllocContiguousK 16
    if pg = kptrNull || df = kptrNull then
        kernelPanic "ring-3 AP descriptor allocation failed"
        kptrNull
    else
        kZero pg 4096<bytes>
        // The selector layout matches the BSP's ring-3 GDT.
        kWr16 pg 8<bytes> 0xFFFF
        kWr8 pg 13<bytes> 0x9B
        kWr8 pg 14<bytes> 0xAF
        kWr16 pg 16<bytes> 0xFFFF
        kWr8 pg 21<bytes> 0x93
        kWr8 pg 22<bytes> 0xCF
        kWr16 pg 24<bytes> 0xFFFF
        kWr8 pg 29<bytes> 0xF3
        kWr8 pg 30<bytes> 0xCF
        kWr16 pg 32<bytes> 0xFFFF
        kWr8 pg 37<bytes> 0xFB
        kWr8 pg 38<bytes> 0xAF
        let tss = kAdd pg 256<bytes>
        kWrPtr tss 4<bytes> rsp0
        kWrPtr tss 36<bytes> (kAdd df (16 * 4096 * 1<bytes>))
        kWr16 tss 102<bytes> 104
        let a = int64 tss
        kWr16 pg 40<bytes> 103
        kWr16 pg 42<bytes> (int (a &&& 0xFFFFL))
        kWr8 pg 44<bytes> (int ((a >>> 16) &&& 0xFFL))
        kWr8 pg 45<bytes> 0x89
        kWr8 pg 47<bytes> (int ((a >>> 24) &&& 0xFFL))
        kWr32 pg 48<bytes> (int (a >>> 32))
        kWr16 pg 128<bytes> 63
        kWrPtr pg 130<bytes> pg
        if reloadCs then
            let code = pageAllocK ()
            if code = kptrNull then kernelPanic "ring-3 GDT entry allocation failed"
            descriptorActivateGdt code (kAdd pg 128<bytes>)
            pageFreeK code
        else descriptorLoadGdt (kAdd pg 128<bytes>)
        descriptorLoadTask 0x28
        tss

// RSP0 stays null, which user code must never run with, until the AP builds a
// ring-3 gate of its own (proc.fs supervisionApPrepare).
let umApCpuSetup () : KPtr = umCpuSetup kptrNull false

// Called on the BSP with interrupts disabled, before installing IDT gates.
let umBspCpuSetup (rsp0: KPtr) = umCpuSetup rsp0 true |> ignore
