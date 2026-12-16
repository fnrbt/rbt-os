[<AutoOpen>]
module PciCompat

// ============================================================================
// Temporary (bus, dev, fn) MSI-X API, moved out of pci.fs (RB8 pci.fs port S3)
// and rewritten over the layer (hw.fs config space, addr.fs MMIO). New code uses
// dev.fs msixOn / msixSetVector / msixMaskEntry on a Bdf. Each function goes
// when its last caller moves; the RC-COMPAT tag names those callers' tracks
// (scripts/check_hw_abstraction.sh counts the tags; the count only goes down).
// ============================================================================

let mutable msixLastTableBase = 0
let mutable msixLastTableSize = 0

let msixCfg (capOff: int) (n: int) : int<regoff> = (capOff + n) * 1<regoff>

// Enable MSI-X on a PCI device. Sets msixLastTableBase/Size (table address from
// the BAR's low dword, as before). Leaves the function mask SET: call msixUnmask
// after configuring entries.
// RC-COMPAT: net.fs (N2/V), igc.fs (RB6/I), xhci.fs (U)
let msixEnable (bus: int) (dev: int) (func: int) (capOff: int) =
    let b = bdfOf bus dev func
    let msgCtrl = pciRd16 b (msixCfg capOff 2)
    msixLastTableSize <- (msgCtrl &&& 0x7FF) + 1
    let tableOffBir = pciRd32 b (msixCfg capOff 4)
    let barVal = pciRd32 b ((0x10 + (tableOffBir &&& 7) * 4) * 1<regoff>) &&& ~~~0xF
    msixLastTableBase <- barVal + (tableOffBir &&& ~~~7)
    pciWr16 b (msixCfg capOff 2) (msgCtrl ||| 0xC000)   // enable (bit 15) + function mask (bit 14)

// Configure one 16-byte MSI-X table entry: LAPIC 0xFEE00000, the vector, unmasked.
// RC-COMPAT: net.fs (N2/V), igc.fs (RB6/I), xhci.fs (U)
let msixSetEntry (tableBase: int) (index: int) (vector: int) =
    let e = mmioOf (int64 (tableBase + index * 16))
    mmioWr32 e 0 (0xFEE <<< 20)
    mmioWr32 e 4 0
    mmioWr32 e 8 vector
    mmioWr32 e 12 0

// Clear the function mask to start delivering interrupts.
// RC-COMPAT: net.fs (N2/V), igc.fs (RB6/I), xhci.fs (U)
let msixUnmask (bus: int) (dev: int) (func: int) (capOff: int) =
    let b = bdfOf bus dev func
    let msgCtrl = pciRd16 b (msixCfg capOff 2)
    pciWr16 b (msixCfg capOff 2) ((msgCtrl ||| 0x8000) &&& ~~~0x4000)
