/// Display Microcontroller (DMC, formerly CSR): the firmware-driven engine
/// that runs the display C-state (DC5/DC6) entry/exit and the pipe DMC
/// event handlers.  The model does not execute DMC microcode; it keeps the
/// storage the driver loads (program SRAM and the DMC MMIO registers, see
/// i915 intel_dmc.c dmc_load_program / dmc_load_mmio) and implements the
/// firmware's documented effects in PowerMgmt.fs.
///
/// Storage (intel_dmc_regs.h, firmware headers of adls_dmc_ver2_01 and
/// adlp_dmc 2.20):
///   main DMC program  0x80000..0x8EFFF (start_mmioaddr 0x80000)
///   main DMC MMIO     0x8F000..0x8FFFF (SSP base 0x8F074, HTP 0x8F004,
///                     event handlers EVT_HTP 0x8F004+4n / EVT_CTL 0x8F034+4n)
///   display 12 pipe A DMC: program 0x90000, MMIO 0x92000..0x93FFF
///   display 13 pipe DMCs: programs A 0x90000, B 0x98000, C 0x52000,
///                     D 0x59000; MMIO 0x5F000 + 0x400 * pipe
///   DMC debug counters TGL_DMC_DEBUG_DC5_COUNT 0x101084,
///                     TGL_DMC_DEBUG_DC6_COUNT 0x101088, TGL_DMC_DEBUG3 0x101090
///
/// EVT_CTL: DMC_EVT_CTL_ENABLE (bit 31) cannot be cleared once set (i915
/// dmc_evt_ctl_disable relies on this and disables a handler by giving it
/// the FALSE event instead).
module FakeGpu.Dmc

open FakeGpu.Regs

let DC_STATE_EN = 0x45504
let DC_STATE_EN_UPTO_DC5 = 1u <<< 0
let DC_STATE_EN_UPTO_DC6 = 2u
let DC_STATE_EN_DC9 = 1u <<< 3
let DC_STATE_EN_DC3CO = 1u <<< 30
let DMC_SSP_BASE = 0x8F074
let DMC_HTP_SKL = 0x8F004
let DMC_DEBUG_DC5_COUNT = 0x101084
let DMC_DEBUG_DC6_COUNT = 0x101088
let DMC_DEBUG3 = 0x101090
let EVT_CTL_ENABLE = 1u <<< 31

let displayVer (g: Gpu) = g.Desc.DisplayVer

/// Main DMC program RAM and MMIO block.
let isMain (reg: int) = reg >= 0x80000 && reg < 0x90000

/// Pipe DMC MMIO block base of pipe (0..3).
let pipeMmioBase (g: Gpu) (pipe: int) =
    if displayVer g >= 13 then 0x5F000 + 0x400 * pipe else 0x92000 + 0x400 * pipe

/// Pipe DMC program windows and MMIO blocks.
let isPipeDmc (g: Gpu) (reg: int) =
    if displayVer g >= 13 then
        (reg >= 0x90000 && reg < 0xA0000) || (reg >= 0x52000 && reg < 0x54000)
        || (reg >= 0x59000 && reg < 0x5B000) || (reg >= 0x5F000 && reg < 0x60000)
    else reg >= 0x90000 && reg < 0x98000

/// Display 14+ and discrete parts keep the DMC debug counters in the DG1
/// block (intel_dmc.c intel_dmc_debugfs_status_show): DG1_DMC_DEBUG_DC5_COUNT
/// 0x134154, DG1_DMC_DEBUG3 (DC3CO count) 0x13415C; there is no DC6 counter.
let DG1_DMC_DEBUG_DC5_COUNT = 0x134154
let DG1_DMC_DEBUG3 = 0x13415C
let private dg1Counters (g: Gpu) = g.Desc.DisplayVer >= 14 || g.Desc.IsDgfx

let isDebugCounter (g: Gpu) (reg: int) =
    if dg1Counters g then reg = DG1_DMC_DEBUG_DC5_COUNT || reg = DG1_DMC_DEBUG3
    else reg = DMC_DEBUG_DC5_COUNT || reg = DMC_DEBUG_DC6_COUNT || reg = DMC_DEBUG3

/// One of the event handler control registers (8 per DMC).
let private isEvtCtl (g: Gpu) (reg: int) =
    let inBlock b = reg >= b + 0x34 && reg < b + 0x34 + 8 * 4
    inBlock 0x8F000 || List.exists (fun p -> inBlock (pipeMmioBase g p)) [ 0 .. 3 ]

/// The main DMC firmware has been loaded and has a stack and handler table.
let mainLoaded (g: Gpu) =
    g.U32 0x80000 <> 0u && g.U32 DMC_SSP_BASE <> 0u && g.U32 DMC_HTP_SKL <> 0u

let private log (g: Gpu) (s: string) = g.Log("[vfio-fakegpu] i915 dmc " + s)

/// Register write in the DMC storage.  Returns false if `reg` is not DMC.
let write (g: Gpu) (reg: int) (old: uint32) (v: uint32) : bool =
    if isDebugCounter g reg then true             // firmware variables: not host-writable
    elif isMain reg || isPipeDmc g reg then
        let v = if isEvtCtl g reg then v ||| (old &&& EVT_CTL_ENABLE) else v
        g.Put(reg, v)
        if not g.Pm.MainLoadedLogged && isMain reg && mainLoaded g then
            g.Pm.MainLoadedLogged <- true
            log g ("main firmware loaded: program[0]=0x" + (g.U32 0x80000).ToString("x8")
                   + " ssp=0x" + (g.U32 DMC_SSP_BASE).ToString("x8") + " htp=0x" + (g.U32 DMC_HTP_SKL).ToString("x8"))
        true
    else false

/// Live read of DMC registers (debug counters).
let read (g: Gpu) (reg: int) : uint32 option =
    if dg1Counters g then
        if reg = DG1_DMC_DEBUG_DC5_COUNT then Some g.Pm.Dc5Count
        elif reg = DG1_DMC_DEBUG3 then Some 0u
        else None
    elif reg = DMC_DEBUG_DC5_COUNT then Some g.Pm.Dc5Count
    elif reg = DMC_DEBUG_DC6_COUNT then Some g.Pm.Dc6Count
    elif reg = DMC_DEBUG3 then Some 0u
    else None

let private clearRange (g: Gpu) (lo: int) (hi: int) =
    // SparseMem: only pages that were ever written hold data.
    for page in Seq.toArray g.Bar0.PageNumbers do
        let b = int page * 4096
        if b + 4096 > lo && b < hi then
            for off in max lo b .. 4 .. min hi (b + 4096) - 4 do
                if g.U32 off <> 0u then g.Put(off, 0u)

/// PG0 power loss (DC9): every DMC RAM and register is gone, including the
/// firmware's own variables (the debug counters).
let losePg0 (g: Gpu) =
    clearRange g 0x80000 0x90000
    if displayVer g >= 13 then
        clearRange g 0x90000 0xA0000
        clearRange g 0x52000 0x54000
        clearRange g 0x59000 0x5B000
        clearRange g 0x5F000 0x60000
    else clearRange g 0x90000 0x98000
    g.Pm.Dc5Count <- 0u
    g.Pm.Dc6Count <- 0u
    g.Pm.MainLoadedLogged <- false

/// PG1 power loss in DC6, as far as the main DMC does not restore it:
/// display 12 (TGL family) loses the pipe DMC (program and registers);
/// display 13 (ADL-P) keeps pipe A/B DMC (main DMC saves/restores them)
/// but loses the pipe C/D DMC registers (i915 need_pipedmc_load_mmio).
let losePg1 (g: Gpu) =
    if displayVer g >= 13 then clearRange g (pipeMmioBase g 2) 0x60000
    else clearRange g 0x90000 0x98000
