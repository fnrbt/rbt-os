/// GEN11 display interrupt hierarchy, hardware semantics:
///   event -> ISR;  IIR |= event & ~IMR  (IMR gates the latch)
///   unit pending = IIR & IER            (IER gates propagation)
///   DISPLAY_INT_CTL status bits = pending units (live, read-only)
///   GFX_MSTR_IRQ.DISPLAY = INT_CTL.ENABLE && any unit pending (live)
///   interrupt output = MSTR.MASTER_IRQ && MSTR.DISPLAY; MSI on 0->1.
module FakeGpu.Irq

open FakeGpu.Regs

let private pending (g: Gpu) (iir: int) (ier: int) = (g.U32 iir &&& g.U32 ier) <> 0u

let pipePending (g: Gpu) (pipe: int) =
    pending g (I915_GEN8_DE_PIPE_IIR pipe) (I915_GEN8_DE_PIPE_IER pipe)

/// DISPLAY_INT_CTL status bits (23:16).
let intCtlStatus (g: Gpu) =
    let mutable s = 0u
    for p in 0..3 do
        if pipePending g p then s <- s ||| I915_GEN11_DE_PIPE_BIT p
    if pending g I915_DE_PORT_IIR I915_DE_PORT_IER then s <- s ||| (1u <<< 20)
    if pending g I915_DE_HPD_IIR I915_DE_HPD_IER then s <- s ||| (1u <<< 21)
    if pending g I915_DE_MISC_IIR I915_DE_MISC_IER then s <- s ||| (1u <<< 22)
    if pending g 0xC4008 0xC400C then s <- s ||| (1u <<< 23)       // SDE (PCH)
    s

let intCtlRead (g: Gpu) =
    (g.U32 I915_GEN11_DISPLAY_INT_CTL &&& I915_GEN11_DE_INT_CTL_ENABLE_BIT) ||| intCtlStatus g

let displayPending (g: Gpu) =
    g.U32 I915_GEN11_DISPLAY_INT_CTL &&& I915_GEN11_DE_INT_CTL_ENABLE_BIT <> 0u && intCtlStatus g <> 0u

/// GT interrupt banks with a pending engine bit (GFX_MSTR_IRQ bits 1:0).
let gtBanks (g: Gpu) =
    (if g.U32 0x190018 <> 0u then 1u else 0u) ||| (if g.U32 0x19001C <> 0u then 2u else 0u)

/// Graphics 12.10+ (DG1, DG2 and MTL alike; i915 picks dg1_irq_handler by
/// GRAPHICS_VER_FULL >= 12.10, not by discrete-ness): the master enable moved up a level to
/// DG1_MSTR_TILE_INTR (bit 31 = DG1_MSTR_IRQ, bit 0 = tile 0 pending);
/// GFX_MSTR_IRQ is then a pure status register (i915 dg1_irq_handler acks it
/// by writing back what it read, dg1_irq_reset writes ~0).
let DG1_MSTR_TILE_INTR = 0x190008
let private DG1_MSTR_IRQ = 0x80000000u

/// The master unit interrupt (DG1_MSTR_TILE_INTR) is in use.
let masterUnit (g: Gpu) = g.Desc.IsDgfx || g.Desc.GraphicsVer >= 1210

let unitPending (g: Gpu) = displayPending g || gtBanks g <> 0u

let mstrRead (g: Gpu) =
    (if masterUnit g then 0u else g.U32 I915_GEN11_GFX_MSTR_IRQ &&& I915_GEN11_MASTER_IRQ_BIT)
    ||| (if displayPending g then I915_GEN11_DISPLAY_IRQ_BIT else 0u)
    ||| gtBanks g

/// DG1_MSTR_TILE_INTR read: the enable plus the live tile-0 level.
let tileRead (g: Gpu) =
    (g.U32 DG1_MSTR_TILE_INTR &&& DG1_MSTR_IRQ) ||| (if unitPending g then 1u else 0u)

/// Re-evaluate the interrupt output; fire an MSI on a rising edge.
let updateLine (g: Gpu) =
    let enabled =
        if masterUnit g then g.U32 DG1_MSTR_TILE_INTR &&& DG1_MSTR_IRQ <> 0u
        else g.U32 I915_GEN11_GFX_MSTR_IRQ &&& I915_GEN11_MASTER_IRQ_BIT <> 0u
    let level = enabled && unitPending g
    if level && not g.IrqLine then
        g.IrqCount <- g.IrqCount + 1L
        g.TriggerIrq()
    g.IrqLine <- level

/// A pipe event (VBLANK, FLIP_DONE, DSB_INT ...).  Returns the bits latched.
let pipeEvent (g: Gpu) (pipe: int) (bits: uint32) =
    let latched = bits &&& ~~~(g.U32(I915_GEN8_DE_PIPE_IMR pipe))
    if latched <> 0u then
        let r = I915_GEN8_DE_PIPE_IIR pipe
        g.Put(r, g.U32 r ||| latched)
        updateLine g
    latched

/// IIR write: write-1-to-clear exactly the written bits.
let iirWrite (g: Gpu) (reg: int) (v: uint32) =
    g.Put(reg, g.U32 reg &&& ~~~v)
    updateLine g

/// Only the enable bit of INT_CTL / MSTR is writable.
let intCtlWrite (g: Gpu) (v: uint32) =
    g.Put(I915_GEN11_DISPLAY_INT_CTL, v &&& I915_GEN11_DE_INT_CTL_ENABLE_BIT)
    updateLine g

let mstrWrite (g: Gpu) (v: uint32) =
    if not (masterUnit g) then g.Put(I915_GEN11_GFX_MSTR_IRQ, v &&& I915_GEN11_MASTER_IRQ_BIT)
    updateLine g

/// DG1_MSTR_TILE_INTR write: only the enable is writable (the tile bits are
/// levels; writing them back is the ack and changes nothing).
let tileWrite (g: Gpu) (v: uint32) =
    g.Put(DG1_MSTR_TILE_INTR, v &&& DG1_MSTR_IRQ)
    updateLine g
