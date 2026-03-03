[<AutoOpen>]
module Pci

// ============================================================================
// PIC — 8259 Programmable Interrupt Controller
// ============================================================================

let picDisable () =
    // Remap first (so spurious IRQs don't hit exception vectors)
    portOut8 0x20 0x11; ioWait ()
    portOut8 0xA0 0x11; ioWait ()
    portOut8 0x21 32;   ioWait ()
    portOut8 0xA1 40;   ioWait ()
    portOut8 0x21 0x04; ioWait ()
    portOut8 0xA1 0x02; ioWait ()
    portOut8 0x21 0x01; ioWait ()
    portOut8 0xA1 0x01; ioWait ()
    // Mask ALL IRQs on both PICs
    portOut8 0x21 0xFF
    portOut8 0xA1 0xFF

// ============================================================================
// PCI configuration space access
// ============================================================================

let pciAddr (bus: int) (dev: int) (func: int) (offset: int) =
    (1 <<< 31) ||| (bus <<< 16) ||| (dev <<< 11) ||| (func <<< 8) ||| (offset &&& 0xFC)

let pciRead32 (bus: int) (dev: int) (func: int) (offset: int) =
    portOut32 0xCF8 (pciAddr bus dev func offset)
    portIn32 0xCFC

let pciWrite32 (bus: int) (dev: int) (func: int) (offset: int) (value: int) =
    portOut32 0xCF8 (pciAddr bus dev func offset)
    portOut32 0xCFC value

let pciRead8 (bus: int) (dev: int) (func: int) (offset: int) =
    let dword = pciRead32 bus dev func (offset &&& 0xFC)
    let shift = (offset &&& 3) * 8
    (dword >>> shift) &&& 0xFF

let pciRead16 (bus: int) (dev: int) (func: int) (offset: int) =
    let dword = pciRead32 bus dev func (offset &&& 0xFC)
    let shift = (offset &&& 2) * 8
    (dword >>> shift) &&& 0xFFFF

let pciWrite16 (bus: int) (dev: int) (func: int) (offset: int) (value: int) =
    let dword = pciRead32 bus dev func (offset &&& 0xFC)
    let shift = (offset &&& 2) * 8
    let mask = ~~~(0xFFFF <<< shift)
    let newDword = (dword &&& mask) ||| ((value &&& 0xFFFF) <<< shift)
    pciWrite32 bus dev func (offset &&& 0xFC) newDword

let pciEnableBusMaster (bus: int) (dev: int) (func: int) =
    let cmd = pciRead32 bus dev func 0x04
    pciWrite32 bus dev func 0x04 (cmd ||| (1 <<< 2))

// Walk PCI capability list, return config-space offset of capId, or 0 if not found
let pciFindCap (bus: int) (dev: int) (func: int) (capId: int) =
    let status = pciRead16 bus dev func 0x06
    if status &&& 0x10 = 0 then 0
    else
        let mutable ptr = pciRead8 bus dev func 0x34 &&& 0xFC
        let mutable found = 0
        let mutable safety = 48
        while ptr <> 0 && found = 0 && safety > 0 do
            let id = pciRead8 bus dev func ptr
            if id = capId then found <- ptr
            else
                ptr <- pciRead8 bus dev func (ptr + 1) &&& 0xFC
            safety <- safety - 1
        found

// ============================================================================
// MSI-X support
// ============================================================================

let mutable msixLastTableBase = 0
let mutable msixLastTableSize = 0

// Enable MSI-X on a PCI device. Sets msixLastTableBase/Size.
// Leaves function mask SET — call msixUnmask after configuring entries.
let msixEnable (bus: int) (dev: int) (func: int) (capOff: int) =
    let msgCtrl = pciRead16 bus dev func (capOff + 2)
    msixLastTableSize <- (msgCtrl &&& 0x7FF) + 1
    let tableOffBir = pciRead32 bus dev func (capOff + 4)
    let bir = tableOffBir &&& 7
    let tableOff = tableOffBir &&& ~~~7
    let barOff = 0x10 + bir * 4
    let barVal = pciRead32 bus dev func barOff &&& ~~~0xF
    msixLastTableBase <- barVal + tableOff
    // Enable MSI-X (bit 15) + function mask (bit 14)
    pciWrite16 bus dev func (capOff + 2) (msgCtrl ||| 0xC000)

// MSI-X table entry layout (16 bytes)
[<Struct>]
type MsixEntry = {
    mutable msgAddrLo: int
    mutable msgAddrHi: int
    mutable msgData: int
    mutable vectorCtrl: int
}

// Configure one MSI-X table entry: target LAPIC, given vector, unmasked
let msixSetEntry (tableBase: int) (index: int) (vector: int) =
    let mutable e = structAt<MsixEntry> (tableBase + index * 16)
    e.msgAddrLo <- 0xFEE <<< 20  // 0xFEE00000
    e.msgAddrHi <- 0
    e.msgData <- vector
    e.vectorCtrl <- 0  // unmasked

// Clear function mask to start delivering interrupts
let msixUnmask (bus: int) (dev: int) (func: int) (capOff: int) =
    let msgCtrl = pciRead16 bus dev func (capOff + 2)
    pciWrite16 bus dev func (capOff + 2) ((msgCtrl ||| 0x8000) &&& ~~~0x4000)

// Scan PCI bus 0 and print all devices
let pciScan () =
    let mutable dev = 0
    while dev < 32 do
        let mutable func = 0
        let mutable skipRest = 0
        while func < 8 && skipRest = 0 do
            let id = pciRead32 0 dev func 0x00
            let vid = id &&& 0xFFFF
            let did = (id >>> 16) &&& 0xFFFF
            if vid <> 0xFFFF then
                putS "  "
                putx16 vid; putc 58; putx16 did  // vid:did
                let classCode = pciRead32 0 dev func 0x08
                let baseClass = (classCode >>> 24) &&& 0xFF
                let subClass = (classCode >>> 16) &&& 0xFF
                putS " cl="
                putx8 baseClass; putc 46; putx8 subClass  // class.subclass
                putS " dev="
                putd dev; putc 46; putd func
                let bar0 = pciRead32 0 dev func 0x10 &&& ~~~3
                if bar0 <> 0 then
                    putS " bar0="
                    putx32 bar0
                nl ()
                // Check multi-function
                if func = 0 then
                    let hdr = pciRead32 0 dev 0 0x0C
                    if (hdr >>> 16) &&& 0x80 = 0 then skipRest <- 1
            else
                if func = 0 then skipRest <- 1
            func <- func + 1
        dev <- dev + 1
