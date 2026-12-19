module RbtLayerPcieFlr

open RbtLayerTest

let require ok why = if not ok then kernelPanic why

// Only this fixture inspects MSI-X registers directly. Production routing goes
// through Dev, and the pending bit is produced by a real masked NVMe interrupt.
let msixBlock b (reg: int<regoff>) =
    let loc = pciRd32 b reg
    regSub (barMap (pciBarOf b (loc &&& 7))) ((loc &&& ~~~7) * 1<regoff>)

let requireCleanTable table n =
    let mutable i = 0
    while i < n do
        let e = regSub table ((i * 16) * 1<regoff>)
        require (regRd32 e 0<regoff> = 0 && regRd32 e 4<regoff> = 0 &&
                 regRd32 e 8<regoff> = 0 && regRd32 e 12<regoff> = 1) "stale MSI-X table entry"
        i <- i + 1

let nvmeReady m ready =
    let r = regWait32 m 0x1C<regoff> 3 (if ready then 1 else 0) (deadlineInMs 1000L<ms>)
    require (waitMatched r) "NVMe did not reach requested ready state"

let nvmeStart m sq cq =
    regWr32 m 0x14<regoff> 0
    nvmeReady m false
    regWr32 m 0x24<regoff> 0x00010001 // two entries per queue
    regWrDmaHalves m 0x28<regoff> (dmaBufDma sq)
    regWrDmaHalves m 0x30<regoff> (dmaBufDma cq)
    regWr32 m 0x14<regoff> 0x00460001 // IOCQES=4, IOSQES=6, EN=1
    nvmeReady m true

let identify m sq cq buf entry cid =
    let s = ringSlotK sq 64<bytes> entry
    let c = ringSlotK cq 16<bytes> entry
    kZero (dmaBufK buf) 4096<bytes>
    kWr32 s 0<bytes> ((cid <<< 16) ||| 6)
    kWr64 s 24<bytes> (int64 (dmaBufDma buf))
    kWr32 s 40<bytes> 1 // CNS: Identify Controller
    dmaWmb ()
    let next = (entry + 1) &&& 1
    regWr32 m 0x1000<regoff> next
    let until = deadlineInMs 1000L<ms>
    let mutable status = kRd16 c 14<bytes>
    while status &&& 1 = 0 && not (deadlinePassed until) do
        cpuRelax ()
        status <- kRd16 c 14<bytes>
    dmaRmb ()
    require (status = 1 && kRd16 c 12<bytes> = cid) "NVMe Identify did not complete successfully"
    let serial = "FLRFIXTURE"
    for i in 0 .. 9 do
        require (kRd8 (dmaBufK buf) ((4 + i) * 1<bytes>) = strByteAt serial i) "NVMe Identify serial mismatch"
    regWr32 m 0x1004<regoff> next

let requireIrq w =
    let until = deadlineInMs 1000L<ms>
    while irqWaitCount w = 0 && not (deadlinePassed until) do cpuRelax ()
    require (irqWaitCount w = 1) "expected one MSI-X delivery"

let check () =
    picDisable ()
    let ecam = acpiInit ()
    let cf8 = fwcfgFind "opt/fsc/flr-cf8" <> 0
    if cf8 then hwSetEcam (paddrOf 0L) 0
    require (pciHasEcam () <> cf8) "wrong config access mode"
    procInit (int (procPitTicks () / 10000L<tsc>))
    hwEnableInterrupts ()

    let root = bdfOf 0 1 0
    let nv = bdfOf 1 0 0
    let gone = bdfOf 1 1 0
    require (pciRd32 nv 0<regoff> = 0x00101B36) "NVMe function missing behind root port"
    require (pcieHasFlr nv && not (pcieHasFlr root)) "wrong FLR capabilities"
    if cf8 then
        require (pciRd32 root 0x100<regoff> = -1) "CF8 reached extended configuration space"
    else
        match ecam with
        | Some window ->
            match pciEcamFunction window root with
            | Some cfg ->
                require (configFindExtendedCapability cfg 1 <> 0<regoff> &&
                         configFindExtendedCapability cfg 0xFFFE = 0<regoff>) "extended capability lookup"
            | None -> require false "no ECAM grant for the root"
        | None -> require false "no ECAM window"
    let rootCmd = pciRd16 root 4<regoff>
    let rootBuses = pciRd32 root 0x18<regoff>
    require (pcieFunctionReset root = pcieFlrUnsupported && pcieFunctionReset gone = pcieFlrNoResponse &&
             pciRd16 root 4<regoff> = rootCmd && pciRd32 root 0x18<regoff> = rootBuses) "reset escaped endpoint scope"

    pciEnable nv true false false
    pciIntxDisable nv
    let bar = pciBarOf nv 0
    let phys = barPhys bar
    let mmio = barMap bar
    require (regRd32 mmio 4<regoff> &&& 0xF = 0) "unexpected NVMe doorbell stride"
    let cap = pciCapFind nv 0x11
    let tableReg = cap + 4<regoff>
    let bir = pciRd32 nv tableReg &&& 7
    require (bir = (if cf8 then 4 else 0)) "unexpected MSI-X table BAR"
    let tableBar = pciBarOf nv bir
    let tableBarCfg = (0x10 + 4 * bir) * 1<regoff>
    let lo = pciRd32 nv tableBarCfg
    let wide = barIs64 tableBar
    let hi = if wide then pciRd32 nv (tableBarCfg + 4<regoff>) else 0
    let cmd = pciRd16 nv 4<regoff>
    // Simulate an unassigned table BAR, with no outstanding device work.
    pciWr16 nv 4<regoff> (cmd &&& ~~~2)
    pciWr32 nv tableBarCfg 0
    if wide then pciWr32 nv (tableBarCfg + 4<regoff>) 0
    pciWr16 nv 4<regoff> cmd
    require (barPhys tableBar = paddrOf 0L && not (msixOn nv) &&
             pciRd16 nv (cap + 2<regoff>) &&& 0xC000 = 0x4000) "unassigned MSI-X BAR was not rejected"
    pciWr16 nv 4<regoff> (cmd &&& ~~~2)
    pciWr32 nv tableBarCfg lo
    if wide then pciWr32 nv (tableBarCfg + 4<regoff>) hi
    pciWr16 nv 4<regoff> cmd
    let n = msixCount nv
    require (n = 9 && msixOn nv) "NVMe MSI-X initialization"
    let table = msixBlock nv tableReg
    let pba = msixBlock nv (cap + 8<regoff>)
    let oldIrq = irqWaitAlloc ()
    msixSetVector nv 0 (irqWaitVector oldIrq) bspLapicId
    msixSetVector nv (n - 1) (irqWaitVector oldIrq) bspLapicId
    msixMaskEntry nv (n - 1) true
    let tail = regSub table ((n - 1) * 16 * 1<regoff>)
    regWr32 tail 4<regoff> 1
    require (regRd32 tail 4<regoff> = 1 && regRd32 tail 8<regoff> = int (irqWaitVector oldIrq)) "MSI-X poison missing"
    require (msixReset nv && pciRd16 nv (cap + 2<regoff>) &&& 0xC000 = 0x4000) "MSI-X reset did not disable delivery"
    requireCleanTable table n
    require (msixOn nv) "MSI-X reinitialization"
    msixSetVector nv 0 (irqWaitVector oldIrq) bspLapicId
    msixSetVector nv (n - 1) (irqWaitVector oldIrq) bspLapicId

    pciEnable nv true false true
    let sq = dmaPages 1<pages>
    let cq = dmaPages 1<pages>
    let buf = dmaPages 1<pages>
    nvmeStart mmio sq cq
    identify mmio sq cq buf 0 1
    requireIrq oldIrq
    msixMaskEntry nv 0 true
    identify mmio sq cq buf 1 2
    require (regRd32 pba 0<regoff> &&& 1 = 1 && irqWaitCount oldIrq = 1) "no pending masked MSI-X interrupt"
    // The device is still enabled; both commands are complete and retired.
    // Keep the old DMA buffers mapped until FLR returns and test new queues.
    let result = pcieFunctionReset nv
    testInt "FLR_RESULT" (int result)
    require (result = pcieFlrComplete) "NVMe FLR failed"
    require (pciRd16 nv 4<regoff> &&& 0x407 = 0x400 && barPhys bar = phys &&
             pciRd16 nv (cap + 2<regoff>) &&& 0xC000 = 0x4000) "FLR did not preserve BARs and isolate the function"
    pciEnable nv true false false
    require (regRd32 mmio 0x14<regoff> &&& 1 = 0 && regRd32 mmio 0x1C<regoff> &&& 1 = 0) "NVMe controller was not reset"
    requireCleanTable table n
    require (regRd32 pba 0<regoff> &&& 1 = 0) "FLR left a pending MSI-X interrupt"

    let newIrq = irqWaitAlloc ()
    require (msixOn nv) "MSI-X enable after FLR"
    msixSetVector nv 0 (irqWaitVector newIrq) bspLapicId
    require (irqWaitCount newIrq = 0 && irqWaitCount oldIrq = 1) "stale route interrupted after FLR"
    pciEnable nv true false true
    let sq2 = dmaPages 1<pages>
    let cq2 = dmaPages 1<pages>
    nvmeStart mmio sq2 cq2
    identify mmio sq2 cq2 buf 0 3
    requireIrq newIrq
    require (irqWaitCount oldIrq = 1) "old vector was signaled after recovery"
    regWr32 mmio 0x14<regoff> 0
    nvmeReady mmio false
    require (msixReset nv) "MSI-X teardown failed"
    pciWr16 nv 4<regoff> (pciRd16 nv 4<regoff> &&& ~~~7)
    dmaFree cq2
    dmaFree sq2
    dmaFree buf
    dmaFree cq
    dmaFree sq
    putS "[NATIVE FLR] "
    putS (if cf8 then "cf8" else "ecam")
    putS ": clean MSI-X and NVMe Identify IRQ recovered\n"

let main () = runLayerTest check
