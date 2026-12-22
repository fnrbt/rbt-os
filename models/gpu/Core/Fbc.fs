/// Frame buffer compression (FBC, display 9..13 "ivb" flavour, i915
/// intel_fbc.c ivb_fbc_funcs).  FBC instance n (ILK_DPFC_CONTROL 0x43208 +
/// 0x40 n) compresses the primary plane (plane 1) of pipe n.
///
/// Hardware behaviour modelled:
///   * DPFC_CTL_EN (bit 31) arms compression.  The engine compresses the
///     plane while scanning it out; the first frame after arming (or after
///     any invalidation) is fetched uncompressed and written to the CFB, and
///     from the following frame on the plane is fetched compressed.
///     ILK_DPFC_STATUS2 (0x43214) bits 11:0 report the compressed segment
///     count (one segment per plane line here, saturating), 0 while the
///     CFB is invalid -- i915's ivb_fbc_is_compressing().
///   * Invalidation (the CFB must be rebuilt): a plane register update of
///     the bound plane (a flip), the render/CPU nuke
///     MSG_FBC_REND_STATE.FBC_REND_NUKE (0x50380 + 4 n, i915 snb_fbc_nuke),
///     disabling FBC or the pipe.
/// Not modelled: the CFB contents in stolen memory, false colour, fences.
module FakeGpu.Fbc

open FakeGpu.Regs

let CTL (n: int) = 0x43208 + 0x40 * n
let STATUS2 (n: int) = 0x43214 + 0x40 * n
let REND_STATE (n: int) = 0x50380 + 4 * n
let EN = 1u <<< 31
let REND_NUKE = 1u <<< 2

let private instances (g: Gpu) = [ 0 .. g.Desc.FbcInstances - 1 ]

let private invalidate (g: Gpu) (n: int) =
    g.Pm.FbcCleanFrames.[n] <- 0
    g.Put(STATUS2 n, g.U32(STATUS2 n) &&& ~~~0xFFFu)

/// Vblank of pipe `pipe`: a frame was scanned out.
let onVblank (g: Gpu) (pipe: int) =
    if List.contains pipe (instances g) then
        let n = pipe
        let plane = 0x70180 + 0x1000 * pipe
        if g.U32(CTL n) &&& EN <> 0u && g.U32 plane &&& I915_PLANE_CTL_ENABLE <> 0u then
            let c = g.Pm.FbcCleanFrames.[n] + 1
            g.Pm.FbcCleanFrames.[n] <- c
            if c >= 2 then
                let lines = int ((g.U32(plane + 0x10) >>> 16) &&& 0xFFFFu) + 1
                g.Put(STATUS2 n, (g.U32(STATUS2 n) &&& ~~~0xFFFu) ||| uint32 (min 0xFFF lines))
        else invalidate g n

/// Register write side effects (after the write took place).
let afterWrite (g: Gpu) (reg: int) (old: uint32) (v: uint32) =
    for n in instances g do
        if reg = CTL n && (v &&& EN = 0u || old &&& EN = 0u) then invalidate g n
        elif reg = REND_STATE n && v &&& REND_NUKE <> 0u then
            g.Put(reg, v &&& ~~~REND_NUKE)          // self-clearing request
            invalidate g n
        elif reg >= 0x70180 + 0x1000 * n && reg < 0x70280 + 0x1000 * n then invalidate g n

/// STATUS2 is read-only status.
let write (g: Gpu) (reg: int) : bool =
    List.exists (fun n -> reg = STATUS2 n) (instances g)
