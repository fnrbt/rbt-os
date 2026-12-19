module RbtLayerHw

open RbtLayerTest

// Compile the PCI/I/O path; do not change host bridge or UART state for this check.
let hwTypeCheckOnly (x: Bdf) =
    pciEnable x true false true
    pciIntxDisable x
    ioWr8 (ioPortOf 0x3F8) 1<regoff> (ioRd8 (ioPortOf 0x3F8) 5<regoff> + pciRd32 x 0<regoff> + int (pciCapFind x 0x11))
    dmaWmb ()

let check () =
    timeSetTscPerUs 1000L
    let m = mmioOf (int64 (layerScratch 160<bytes>))
    regWr32 m 0x10<regoff> 0x12345678
    testInt "A" (regRd32 m 0x10<regoff>)
    regWr64Halves m 0x20<regoff> 0x1_0000_0002L
    testInt "B" (regRd32 m 0x20<regoff> * 10 + regRd32 m 0x24<regoff>)
    testInt "C" (if regRd64Halves m 0x20<regoff> = 0x1_0000_0002L then 1 else 0)
    regWrDmaFlagsHalves m 0x28<regoff> (dmaOfDevice 0x2_0000_1000L) 8
    testInt "D" (regRd32 m 0x28<regoff> + regRd32 m 0x2C<regoff>)
    testInt "E" (regRd32 (regSub m 0x10<regoff>) 0<regoff>)
    regWr32 m 0x30<regoff> 5
    testInt "F" (if waitMatched (regWait32 m 0x30<regoff> 7 5 (deadlineInMs 100L<ms>)) then 1 else 0)
    testInt "G" (if waitTimedOut (regWait32 m 0x30<regoff> 7 6 (deadlineInUs 300L<us>)) then 1 else 0)
    regWr32 m 0x34<regoff> -1
    testInt "H" (if waitDeviceGone (regWait32 m 0x34<regoff> 1 0 (deadlineInMs 100L<ms>)) then 1 else 0)
    regWr32 m 0x40<regoff> 0x0201
    regWr32 m 0x48<regoff> 0x0003
    testInt "I" (int (regFindExtCap m 0x40<regoff> 3) + int (regFindExtCap m 0x40<regoff> 9))
    let b = bdfOf 3 17 5
    testInt "J" (bdfBus b * 10000 + bdfDev b * 10 + bdfFn b)

let main () = runLayerTest check
