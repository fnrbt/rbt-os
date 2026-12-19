/// MTL Type-C AUX interrupts reach the display master through SDE.
module FakeGpu.Pica

let IMR = 0x16FE54
let private IIR = 0x16FE58
let private IER = 0x16FE5C
let private SDE_PICA = 1u <<< 31

let isAuxCtl reg =
    reg >= 0x16F210 && reg <= 0x16F810 && (reg - 0x16F210) % 0x200 = 0

/// A/B retain their legacy offsets and do not route interrupts via PICA.
let isXelpdpAuxCtl reg = reg = 0x64010 || reg = 0x64110 || isAuxCtl reg

// Both levels have independent W1C latches. i915 disables PICA_IER
// while acknowledging the child and parent, then restores it.
let private propagate (g: Gpu) =
    if g.U32 IIR &&& g.U32 IER <> 0u && g.U32 0xC4004 &&& SDE_PICA = 0u then
        g.Put(0xC4008, g.U32 0xC4008 ||| SDE_PICA)
        Irq.updateLine g

let write (g: Gpu) reg value =
    if reg = IIR then
        Irq.iirWrite g reg value
        true
    elif reg = IER then
        g.Put(reg, value)
        propagate g
        true
    else false

/// XELPDP_AUX_TC(1..4) occupy bits 8..11.
let auxDone (g: Gpu) (ctl: int) =
    let bit = 1u <<< (8 + (ctl - 0x16F210) / 0x200)
    if g.U32 IMR &&& bit = 0u then
        g.Put(IIR, g.U32 IIR ||| bit)
        propagate g
