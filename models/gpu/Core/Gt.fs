/// GT register interface: the Gen11+ GT interrupt hierarchy (GT_INTR_DW,
/// IIR selector / identity handshake), the engines' MMIO (Execlists.fs:
/// ELSQ, MI_MODE, CSB pointer, live ring/timestamp registers), GDRST engine
/// and GT reset, self-clearing TLB / AUX-table invalidation registers and
/// the CS timestamp clock configuration.  Execution: Cs.fs (command
/// streamer), Blt.fs (2D), Ppgtt.fs (GGTT/PPGTT translation).
module FakeGpu.Gt

open System
open FakeGpu.Regs
open FakeGpu.Cs

let GT_RENDER_USER_INTERRUPT = Cs.GT_RENDER_USER_INTERRUPT
let GT_CONTEXT_SWITCH_INTERRUPT = Cs.GT_CONTEXT_SWITCH_INTERRUPT

let private GT_INTR_DW (bank: int) = 0x190018 + 4 * bank
let private INTR_IDENTITY (bank: int) = 0x190060 + 4 * bank
let private IIR_SELECTOR (bank: int) = 0x190070 + 4 * bank
/// GEN6_GDRST: domain reset request bits, cleared by hardware when done.
let private GDRST = 0x941C
// On MTL, GRDOM_FULL is local to the addressed GT. The rings still
// occupy the common MMIO map, so pass only that GT's domains to reset.
let private engineDomains media =
    Cs.mtlEngines |> Array.fold (fun mask e -> if Cs.mediaEngine e = media then mask ||| e.ResetBit else mask) 0u
let private primaryDomains = engineDomains false
let private mediaDomains = engineDomains true

let private resetDomains (g: Gpu) (media: bool) (v: uint32) =
    let engines =
        if not g.Desc.HasMediaGt then v
        else
            let domains = if media then mediaDomains else primaryDomains
            if v &&& 1u <> 0u then domains else v &&& domains
    if engines <> 0u then Execlists.reset g engines
    Guc.onGdrst g media v

/// RPM_CONFIG0: crystal 19.2 MHz (bits 5:3 = 1), CTC shift 3 (bits 2:1):
/// CS timestamp = 19.2 MHz, as on Alder Lake.
let private RPM_CONFIG0 = 0xD00
let private RPM_CONFIG0_VALUE = (1u <<< 3) ||| (3u <<< 1)
/// GEN12_*_TLB_INV_CR (GFX 0xCED8, VD 0xCEDC, VE 0xCEE0, BLT 0xCEE4,
/// COMPCTX 0xCF04): writing BIT(instance) requests an invalidation; the bit
/// reads back set until the invalidation completes, then clears. VD/VE/
/// COMPCTX are masked registers on Gen12, GFX/BLT are not (i915
/// intel_engine_init_tlb_invalidation). Completion takes TLB_INV_NS of
/// device time whatever the engine state: the TLBs are flushed even when
/// the engine is idle.
// Xe-LPM+ moves VD/VE to the media GSI. Its GSC request uses bit 1
// of the register at the same relative offset as GT0's COMPCTX.
let private tlbInv (g: Gpu) (reg: int) =
    if g.Desc.GraphicsVer = 900 then
        // GEN8_RTCR, M1TCR, BTCR, VTCR. KBL GT2 has no second VCS.
        reg = 0x4260 || reg = 0x4264 || reg = 0x426C || reg = 0x4270
    else match reg with
         | 0xCED8 | 0xCEE4 | 0xCF04 -> true
         | 0xCEDC | 0xCEE0 -> not g.Desc.HasMediaGt
         | 0x38CEDC | 0x38CEE0 | 0x38CF04 -> g.Desc.HasMediaGt
         | _ -> false
let TLB_INV_NS = 1000L
/// Per Gpu: register -> (pending request bits, completion time).
let private tlbPending =
    System.Runtime.CompilerServices.ConditionalWeakTable<Gpu, Collections.Generic.Dictionary<int, struct (uint32 * int64)>>()
let private tlbOf (g: Gpu) = tlbPending.GetValue(g, fun _ -> Collections.Generic.Dictionary())
let private tlbRead (g: Gpu) (reg: int) =
    match (tlbOf g).TryGetValue reg with
    | true, struct (bits, due) when g.CurNs < due -> bits
    | true, _ -> (tlbOf g).Remove reg |> ignore; 0u
    | _ -> 0u
// gen12_emit_aux_table_inv issues LRI + SEMAPHORE_WAIT_TOKEN with the
// GT's GSI offset already included. The ring itself is not relocated.
let private auxRegs split engines =
    let regs = Collections.Generic.HashSet<int>()
    for e: Cs.EngineDef in engines do
        if e.AuxInv >= 0 then
            let gsi = if split && Cs.mediaEngine e then MTL_MEDIA_GSI else 0
            regs.Add(gsi + e.AuxInv) |> ignore
    regs
let private auxAdl = auxRegs false Cs.adlEngines
let private auxDg2 = auxRegs false Cs.dg2Engines
let private auxMtl = auxRegs true Cs.mtlEngines
let private auxInvOf (g: Gpu) =
    if g.Desc.HasMediaGt then auxMtl
    elif g.Desc.GraphicsVer >= 1255 then auxDg2
    else auxAdl

/// Masked GT registers outside the engines' own handlers (i915 programs
/// them with _MASKED_BIT_ENABLE / wa_masked_*): GEN12_CS_DEBUG_MODE2,
/// GEN9_CS_DEBUG_MODE1, CACHE_MODE_0_GEN7, CACHE_MODE_1, GEN7_GT_MODE.
let private maskedRegs = Collections.Generic.HashSet [ 0x20D8; 0x20EC; 0x7000; 0x7004; 0x7008 ]
// i915 gen9_init_indirectctx_bb and gen9_ctx_workarounds_init masked LRIs.
let private gen9MaskedRegs =
    Collections.Generic.HashSet [ 0x7014; 0x2088; 0x2090; 0xE194; 0xE4F0; 0xE188; 0x7300; 0xE184; 0xE180; 0x2580; 0xE100 ]

let private fenceLogs = System.Runtime.CompilerServices.ConditionalWeakTable<Gpu, int ref>()

/// Engine interrupt (see Cs.raise).
let raise (g: Gpu) (idx: int) (bits: uint32) = Cs.raise g idx bits

let poll (g: Gpu) =
    Guc.poll g
    Execlists.poll g
let nextDue (g: Gpu) = min (Execlists.nextDue g) (Guc.nextDue g)

/// GT register write; false if not a GT register handled here.
let write (g: Gpu) (reg: int) (v: uint32) : bool =
    // Xe-LP slice, DSS and EU-pair fuses are read-only.
    if g.Desc.GraphicsVer = 900 && (reg = 0x9120 || (reg >= 0x9134 && reg <= 0x913C)) then true
    elif g.Desc.GraphicsVer = 900 && reg >= I915_GEN8_GT_IMR && reg <= I915_GEN8_GT_IER + 0x30 then
        match reg &&& 15 with
        | 8 -> Irq.iirWrite g reg v; true
        | 4 | 12 ->
            g.Put(reg, v)
            Irq.updateLine g
            true
        | _ -> false
    elif g.Desc.GraphicsVer = 1200 && reg >= 0x9134 && reg <= 0x913C then true
    elif g.Desc.HasMediaGt &&
         (reg = GU_CNTL_PROTECTED || reg = Gsc.FWSTS1 || reg = Gsc.FWSTS5
          || (reg >= 0x9114 && reg <= 0x9148)
          || (reg >= MTL_MEDIA_GSI + 0x9114 && reg <= MTL_MEDIA_GSI + 0x9148)) then true
    elif reg = GT_INTR_DW 0 || reg = GT_INTR_DW 1 then
        let bank = (reg - 0x190018) / 4
        // W1C; a bit stays set while its engine still has unclaimed bits.
        let mutable nv = g.U32 reg &&& ~~~v
        let engines = Cs.enginesOf g
        for i in 0 .. engines.Length - 1 do
            if engines.[i].Bank = bank && g.GtPending.[i] <> 0u then nv <- nv ||| (1u <<< engines.[i].Bit)
        if bank = 0 && g.GtPending.[Guc.PENDING_IDX] <> 0u then nv <- nv ||| (1u <<< Guc.INTR_BIT)
        if bank = 0 && g.Desc.HasMediaGt && g.GtPending.[Guc.MEDIA_PENDING_IDX] <> 0u then
            nv <- nv ||| (1u <<< Guc.MEDIA_INTR_BIT)
        g.Put(reg, nv)
        Irq.updateLine g
        true
    elif reg = IIR_SELECTOR 0 || reg = IIR_SELECTOR 1 then
        let bank = (reg - 0x190070) / 4
        g.Put(reg, v)
        let bit = if v = 0u then -1 else Numerics.BitOperations.TrailingZeroCount v
        let engines = Cs.enginesOf g
        let ident =
            match engines |> Array.tryFindIndex (fun e -> e.Bank = bank && e.Bit = bit) with
            | Some i ->
                let e = engines.[i]
                let bits = g.GtPending.[i]
                g.GtPending.[i] <- 0u
                (1u <<< 31) ||| (uint32 e.Inst <<< 20) ||| (uint32 e.Class <<< 16) ||| (bits &&& 0xFFFFu)
            | None when bank = 0 && (bit = Guc.INTR_BIT || (g.Desc.HasMediaGt && bit = Guc.MEDIA_INTR_BIT)) ->
                // OTHER class, instance 0 = GuC, 16 = media GuC.
                let slot, inst = if bit = Guc.MEDIA_INTR_BIT then Guc.MEDIA_PENDING_IDX, 16u else Guc.PENDING_IDX, 0u
                let bits = g.GtPending.[slot]
                g.GtPending.[slot] <- 0u
                (1u <<< 31) ||| (inst <<< 20) ||| (4u <<< 16) ||| (bits &&& 0xFFFFu)
            | None -> if bit >= 0 then 1u <<< 31 else 0u
        g.Put(INTR_IDENTITY bank, ident)
        true
    elif reg = INTR_IDENTITY 0 || reg = INTR_IDENTITY 1 then
        g.Put(reg, g.U32 reg &&& ~~~(v &&& (1u <<< 31)))
        true
    elif reg = GDRST || (g.Desc.HasMediaGt && reg = MTL_MEDIA_GSI + GDRST) then
        if v <> 0u then resetDomains g (reg <> GDRST) v
        g.Put(reg, 0u)                                   // reset completes at once
        true
    elif tlbInv g reg then
        let bits = if g.Desc.GraphicsVer = 900 then v &&& 1u elif reg = 0xCED8 || reg = 0xCEE4 then v else v &&& (v >>> 16)
        if bits <> 0u then
            (Execlists.state g).Mem.InvalidateTlb()
            let pend = tlbRead g reg
            (tlbOf g).[reg] <- struct (pend ||| bits, g.CurNs + TLB_INV_NS)
        g.Put(reg, 0u)
        true
    elif g.Desc.GraphicsVer >= 1200 && (auxInvOf g).Contains reg then
        g.Put(reg, 0u)                                   // AUX table invalidation done
        true
    elif reg >= Aperture.FENCE_BASE && reg < Aperture.FENCE_BASE + 8 * Aperture.FENCE_COUNT then
        // FENCE_REG_GEN6_LO/HI: plain storage; the aperture detiler reads them.
        g.Put(reg, v)
        if reg &&& 4 = 0 && v &&& 1u <> 0u && fenceLogs.GetValue(g, fun _ -> ref 0).Value < 16 then
            let n = fenceLogs.GetValue(g, fun _ -> ref 0)
            n.Value <- n.Value + 1
            let hi = g.U32(reg + 4)
            let i = (reg - Aperture.FENCE_BASE) / 8
            let y = if v &&& 2u <> 0u then "Y" else "X"
            g.Log($"[vfio-fakegpu] i915 gt fence {i}: 0x{v &&& 0xFFFFF000u:x}..0x{(hi &&& 0xFFFFF000u) + 0xFFFu:x} {y} pitch {((hi &&& 0xFFFu) + 1u) * 128u}")
        true
    elif maskedRegs.Contains reg || (g.Desc.GraphicsVer = 900 && gen9MaskedRegs.Contains reg) then
        // Masked registers: bits 31:16 select which of 15:0 the write changes.
        let mask = v >>> 16
        g.Put(reg, ((g.U32 reg &&& ~~~mask) ||| (v &&& mask)) &&& 0xFFFFu)
        true
    elif reg = Cs.BCS_SWCTRL then Execlists.write g 1 reg v
    elif g.Desc.GraphicsVer >= 1200 && Guc.write g reg v then true
    else
        match Execlists.engineAt g reg with
        | Some idx -> Execlists.write g idx reg v
        | None -> false

/// Live GT register reads.
let read (g: Gpu) (reg: int) : uint32 option =
    if g.Desc.GraphicsVer = 900 && reg = RPM_CONFIG0 then None
    elif reg = RPM_CONFIG0 || (g.Desc.HasMediaGt && reg = MTL_MEDIA_GSI + RPM_CONFIG0) then Some RPM_CONFIG0_VALUE
    elif reg = Guc.GUC_STATUS || (g.Desc.HasMediaGt && reg = MTL_MEDIA_GSI + Guc.GUC_STATUS) then Guc.read g reg
    elif tlbInv g reg then Some (tlbRead g reg)
    else
        match Execlists.engineAt g reg with
        | Some idx -> Execlists.read g idx reg
        | None -> None

/// Device reset (FLR / model reset): all engines idle, no contexts.
let reset (g: Gpu) =
    (tlbOf g).Clear()
    Execlists.reset g 1u
    Guc.reset g
