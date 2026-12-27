/// Hardware lint (`--hw-lint`): flag display programming that real ADL-S
/// hardware rejects or mis-scans, even where this model tolerates it.  Each
/// (rule, register) is reported once:
///     [vfio-fakegpu] HWLINT <rule>: <detail>
/// Rules are limited to constraints i915 itself honours (cited per rule), so a
/// clean i915 run produces no lint.
module FakeGpu.Lint

open FakeGpu.Regs

let report (g: Gpu) (rule: string) (reg: int) (detail: string) =
    if g.Opts.HwLint && g.LintSeen.Add(rule + "@" + reg.ToString("x")) then
        g.Log("[vfio-fakegpu] HWLINT " + rule + ": " + detail)
        g.Emit("hwlint", [ "rule", box rule; "reg", box reg; "detail", box detail ])

let private h32 (v: uint32) = "0x" + v.ToString("x8")
let private hreg (r: int) = "0x" + r.ToString("x5")

let private planeOf (reg: int) =
    if reg >= 0x70180 && reg < 0x74000 && (reg &&& 0xFFF) >= 0x180 && (reg &&& 0xFFF) < 0x580 then
        let rel = (reg &&& 0xFFF) - 0x180
        Some((reg - 0x70000) / 0x1000, rel / 0x100, 0x180 + rel % 0x100)
    else None

/// Pipe B/C/D register blocks (pipe/plane/DSB, transcoder, pipe interrupts)
/// and the power well each lives in.  ADL-S uses tgl_power_wells_main
/// (intel_display_power_map.c): PW_3 = pipe/transcoder B (hsw.idx
/// ICL_PW_CTL_IDX_PW_3 = 2), PW_4 = pipe C (idx 3), PW_5 = pipe D
/// (TGL_PW_CTL_IDX_PW_5 = 4).  Pipe A is in PW_1 (always on under DMC).
let private wellOfPipeReg (reg: int) =
    let pipeIn (lo: int) (stride: int) (span: int) =
        [ 1; 2; 3 ] |> List.tryFind (fun p -> reg >= lo + p * stride && reg < lo + p * stride + span)
    match pipeIn 0x70000 0x1000 0x1000 with
    | Some p -> Some p
    | None ->
        match pipeIn 0x60000 0x1000 0x1000 with
        | Some p -> Some p
        | None -> pipeIn 0x44400 0x10 0x10

/// Checks on every register write (before it takes effect).
let onWrite (g: Gpu) (reg: int) (old: uint32) (v: uint32) =
    if g.Opts.HwLint then
        // Power: MMIO to a powered-down well is dropped by hardware (reads
        // return 0).  i915 only touches these blocks under the matching power
        // domain reference (intel_display_power_get / *_if_enabled).
        let adlp = g.Desc.PowerWells = Platform.XelpdWells || g.Desc.PowerWells = Platform.XelpdpWells
        match (if adlp && reg >= 0x70000 && reg < 0x71000 then Some 0 else wellOfPipeReg reg) with
        | Some pipe when adlp ->
            // ADL-P xelpd_power_wells_main: PW_A..PW_D (XELPD_PW_CTL_IDX_PW_A = 5)
            // hold pipes A..D, pipe A included.
            let idx = 5 + pipe
            let state = g.U32 0x45404 &&& (1u <<< (2 * idx))
            if state = 0u then
                report g "mmio_power_well_off" reg
                    $"write {hreg reg}={h32 v} while PW_{pipeName pipe} is powered down"
        | Some pipe ->
            let idx, well = if g.Desc.PowerWells = Platform.SklWells then 15, 2 else pipe + 1, pipe + 2
            let state = g.U32 0x45404 &&& (1u <<< (2 * idx))
            if state = 0u then
                report g "mmio_power_well_off" reg
                    $"write {hreg reg}={h32 v} while PW_{well} (pipe {pipeName pipe}) is powered down"
        | None -> ()
        match planeOf reg with
        | Some(pipe, plane, off) when off = 0x180 && v &&& 0xECu <> 0u ->
            // PLANE_CTL (skl_universal_plane_regs.h): on display 12 bits 3:2
            // and 7:5 are reserved (ALPHA_MASK 5:4 is pre-GLK; bit 4 is
            // MEDIA_DECOMPRESSION on TGL+).
            report g "reserved_bits" reg $"PLANE_CTL {pipeName pipe}{plane + 1} {h32 v}: reserved bits {h32 (v &&& 0xECu)}"
        | Some(pipe, plane, off) when off = 0x180 && (let t = (v >>> 10) &&& 7u in t = 2u || t = 3u || t = 6u || t = 7u) ->
            // PLANE_CTL_TILED_MASK 12:10: 0 linear, 1 X, 4 Y, 5 Yf/4; others reserved.
            report g "reserved_bits" reg $"PLANE_CTL {pipeName pipe}{plane + 1} {h32 v}: reserved tiling mode {(v >>> 10) &&& 7u}"
        | Some(pipe, plane, off) when off = 0x27C && v &&& 0xE000E000u <> 0u ->
            // PLANE_BUF_CFG: START 12:0, END 28:16 (PLANE_BUF_*_MASK).
            report g "reserved_bits" reg $"PLANE_BUF_CFG {pipeName pipe}{plane + 1} {h32 v}: reserved bits {h32 (v &&& 0xE000E000u)}"
        | Some(pipe, plane, off) when off = 0x188 && v &&& 0xFFFFF000u <> 0u ->
            // PLANE_STRIDE: display 12 field is 11:0 (PLANE_STRIDE__MASK
            // REG_GENMASK(11, 0); 13:0 only on XE_LPD+).
            report g "reserved_bits" reg $"PLANE_STRIDE {pipeName pipe}{plane + 1} {h32 v}: bits 31:12 are reserved"
        | Some(pipe, plane, off) when off = 0x19C && v &&& 0xFF8u <> 0u ->
            // PLANE_SURF holds a 4K-aligned GGTT address in 31:12; 11:3 are
            // reserved (tgl_plane_min_alignment: >= 4K).
            report g "plane_surf_unaligned" reg $"PLANE_SURF {pipeName pipe}{plane + 1} {h32 v}: surface not 4 KiB aligned"
        | _ -> ()
        // Interrupt identity registers are write-1-to-clear: writing ones
        // for bits that are not set does nothing (informational).  i915
        // writes the value it just read, or all-ones at reset.
        if I915_W1C_IIRS.Contains reg && v <> 0xFFFFFFFFu && (v &&& ~~~old) <> 0u then
            report g "iir_clear_unset_bits" reg $"IIR {hreg reg} write {h32 v} clears bits that are not set ({h32 (v &&& ~~~old)}) [info]"

/// GGTT PTE write (gen8_ggtt_pte_encode: addr | PRESENT [| LM]); bits 11:2
/// are reserved for GGTT on display 12 (PAT bits 53:52 are MTL+ only).
let onPte (g: Gpu) (page: int64) (pte: uint64) =
    if g.Opts.HwLint && pte &&& 1UL <> 0UL then
        let hi = pte >>> 46
        let reservedHi = if g.Desc.GraphicsVer >= 1270 then hi &&& ~~~0xC0UL else hi
        if pte &&& 0xFFCUL <> 0UL || reservedHi <> 0UL then
            report g "ggtt_pte_reserved_bits" (int page)
                ("GGTT PTE page 0x" + page.ToString("x") + " = 0x" + pte.ToString("x16") + ": reserved bits set")

let private bppOf (ctl: uint32) =
    // PLANE_CTL format (SKL encoding in 27:24; bit 23 is the ICL+ LSB)
    match (ctl >>> 24) &&& 0xFu with
    | 0u -> Some 2         // YUV 4:2:2 packed
    | 2u -> Some 4         // XRGB 2101010
    | 4u -> Some 4         // XRGB 8888
    | 6u -> Some 8         // XRGB 16161616F
    | 14u -> Some 2        // RGB 565
    | _ -> None            // planar / indexed / other: not checked

/// PLANE_SURF value of the last arm per (pipe, plane).
let private armedSurf = System.Collections.Generic.Dictionary<struct (int * int), uint32>()

/// PLANE_SURF write (arming a flip).
let onSurfArm (g: Gpu) (pipe: int) (plane: int) (v: uint32) =
    if g.Opts.HwLint then
        let ps = g.Pipes.[pipe]
        let ctlReg = 0x70180 + pipe * 0x1000 + plane * 0x100
        let surfReg = ctlReg + 0x1C
        let ctl = g.U32 ctlReg
        let name = pipeName pipe + string (plane + 1)
        // Render/media-compressed surfaces need 16K (tgl_plane_min_alignment).
        if ctl &&& ((1u <<< 15) ||| (1u <<< 4)) <> 0u && v &&& 0x3000u <> 0u then
            report g "plane_surf_unaligned" surfReg $"PLANE_SURF {name} {h32 v}: compressed surface needs 16 KiB alignment"
        if ctl &&& I915_PLANE_CTL_ENABLE <> 0u && not ps.Enabled then
            // Planes are enabled only on an enabled pipe (the i915 commit
            // sequence enables the transcoder before arming planes).
            report g "plane_on_disabled_pipe" surfReg $"plane {name} armed enabled while pipe {pipeName pipe} is off"
        let key = struct (pipe, plane)
        let pending = match armedSurf.TryGetValue key with | true, s -> s | _ -> v
        // A pending update that only re-armed the surface already on screen
        // (i915 PSR2 selective-fetch and legacy cursor commits re-arm the
        // planes in the damaged area and do not wait for flip_done) loses
        // nothing when overwritten.
        let rearm = pending &&& I915_PLANE_SURF_ADDR_MASK = (g.U32(I915_PLANE_SURFLIVE pipe plane) &&& I915_PLANE_SURF_ADDR_MASK)
        if ps.Enabled && ctl &&& I915_PLANE_CTL_ASYNC_FLIP = 0u && ps.PendingFlips.Contains plane && not rearm then
            // A sync flip latches once per vblank: a second PLANE_SURF write
            // before it completes overwrites the first (i915 waits for
            // flip_done / uses vblank evasion so this never happens).
            report g "flip_while_pending" surfReg $"PLANE_SURF {name} rewritten ({h32 v}) before the previous flip latched"
        armedSurf.[key] <- v

/// TRANSCONF disable: planes must be disabled first (i915
/// intel_crtc_disable_planes before crtc_disable).
let onPipeOff (g: Gpu) (pipe: int) =
    if g.Opts.HwLint then
        for plane in 0..6 do
            let ctlReg = 0x70180 + pipe * 0x1000 + plane * 0x100
            if g.U32 ctlReg &&& I915_PLANE_CTL_ENABLE <> 0u then
                report g "pipe_off_with_plane_on" ctlReg $"pipe {pipeName pipe} disabled while plane {pipeName pipe}{plane + 1} is still enabled"

/// A plane update latched on a running pipe: validate what will be scanned out.
let onScanout (g: Gpu) (pipe: int) (plane: int) =
    if g.Opts.HwLint then
        let b = 0x70180 + pipe * 0x1000 + plane * 0x100
        let ctl = g.U32 b
        if ctl &&& I915_PLANE_CTL_ENABLE <> 0u then
            let name = pipeName pipe + string (plane + 1)
            let tile = ctl &&& I915_PLANE_CTL_TILED_MASK
            let strideBytes = int64 (g.U32(b + 0x8) &&& I915_PLANE_STRIDE_MASK) * int64 (strideUnitForTile tile)
            let pos = g.U32(b + 0xC)
            let size = g.U32(b + 0x10)
            let offs = g.U32(b + 0x24)
            let w = int64 (size &&& 0xFFFFu) + 1L
            let h = int64 (size >>> 16) + 1L
            let ox, oy = int64 (offs &&& 0xFFFFu), int64 (offs >>> 16)
            // PIPESRC: width-1 in 31:16, height-1 in 15:0
            let src = g.U32(0x6001C + pipe * 0x1000)
            let srcW, srcH = int64 (src >>> 16) + 1L, int64 (src &&& 0xFFFFu) + 1L
            if src <> 0u && (int64 (pos &&& 0xFFFFu) + w > srcW || int64 (pos >>> 16) + h > srcH) then
                // skl_check_plane_surface / intel_atomic_plane_check_clipping
                // keep the plane inside the pipe source rectangle.
                report g "plane_exceeds_pipesrc" (b + 0x10)
                    $"plane {name} {w}x{h} at ({pos &&& 0xFFFFu},{pos >>> 16}) exceeds PIPESRC {srcW}x{srcH}"
            if g.U32(b + 0xFC) = 0u then
                // PLANE_BUF_CFG = 0 means no DDB blocks (skl_ddb_entry_write
                // writes 0 for an empty entry); an enabled plane without DDB
                // underruns immediately on hardware.
                report g "plane_no_ddb" (b + 0xFC) $"plane {name} enabled with no DDB allocation (PLANE_BUF_CFG=0)"
            match bppOf ctl with
            | Some bpp when tile = 0u && strideBytes < (ox + w) * int64 bpp ->
                // skl_check_main_surface: stride must cover width * cpp.
                report g "stride_too_small" (b + 0x8)
                    $"plane {name} stride {strideBytes} B < width {ox + w} x {bpp} B"
            | _ -> ()
            if strideBytes > 0L then
                let rows = match tile with 0x400u -> 8L | 0x1000u | 0x1400u -> 32L | _ -> 1L
                let rowsUsed = (oy + h + rows - 1L) / rows * rows
                let surf = int64 (g.U32(I915_PLANE_SURFLIVE pipe plane) &&& I915_PLANE_SURF_ADDR_MASK)
                // Only the pages the engine fetches for the visible window
                // (Dpt.fetchSpan: panning inside a larger fb leaves the rest
                // alone), through the DPT for display-13 tiled surfaces.
                let dpt = Dpt.usesDpt g ctl
                let cpp = defaultArg (bppOf ctl |> Option.map int64) 4L
                let firstByte, lastByte = Dpt.fetchSpan tile strideBytes cpp ox oy w h
                let first, last = firstByte / 4096L, lastByte / 4096L
                let mutable missing = -1L
                let mutable pg = first
                while missing < 0L && pg <= last do
                    match Dpt.surfacePage g dpt surf pg with
                    | Ok _ -> ()
                    | Error why ->
                        // GGTT page: the surface page's, or the one holding its DPT entry.
                        missing <- (if dpt then (surf + 8L * pg) / 4096L else surf / 4096L + pg)
                        if dpt then g.Log("[vfio-fakegpu] i915 dpt: plane " + name + " " + why)
                    pg <- pg + 1L
                if missing >= 0L then
                    // The display engine faults (DE fault / underrun) on an
                    // invalid GGTT PTE inside the scanout range.
                    report g "scanout_ggtt_unmapped" (b + 0x1C)
                        ("plane " + name + " scans out GGTT page 0x" + missing.ToString("x") + " which has no valid PTE"
                         + $" (surf 0x{surf:x} stride {strideBytes} rows {rowsUsed} oy {oy} tile 0x{tile:x} pages 0x{first:x}-0x{last:x})")
