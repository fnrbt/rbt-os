# Wave set G5/1216-062029-3423367

- status: PENDING (queued); never gated
- submitted: 2026-12-16 06:20:29
- base baseline: 582ef65193a00086
- --after: G5h
- files: 7 changed

## Description

G5 (Gen12 3D model, fakegpu/Core): CCS, HiZ, compressed textures, cube maps, depth-write fix, lint for unimplemented state.
- RenderCcs.fs (new): AUX-TT walk (GFX_AUX_TABLE_BASE_ADDR 0x4200; L3 47:36, L2 35:24, L1 23:16, 1 CCS byte per 256 B). RT writes honour the fast-clear, ambiguate, partial-resolve and full-resolve ops and keep CCS state (clear / compressed / uncompressed). The sampler returns CLEAR_COLOR for clear blocks; the converted clear value goes to ClearValueAddr+16.
- HiZ (3DSTATE_HIER_DEPTH_BUFFER): records fast-cleared 8x4 blocks. A cleared block reads as the *current* CLEAR_PARAMS depth, because iris changes the clear value without a new WM_HZ_OP. Writes and depth resolves fill cleared blocks; HiZ resolve drops the marks. Partial clears are pixel-exact.
- RenderTexc.fs (new): ETC1, ETC2 (incl. T/H/planar, PTA, EAC RGBA8), EAC R11/RG11 (signed too), BC1-BC5. ADL samples these natively (isl_format.c). BC6H/BC7/FXT1/ASTC are not decoded yet and lint tex_format_<name>.
- Cube maps: slices = 6*Depth; seamless filtering (SAMPLER_STATE dw1 bit0) re-projects texels that fall off a face onto the neighbouring face.
- Depth writes happen with the depth test off, as blorp's slow depth clear needs (test off, write on).
- Unimplemented state raises HWLINT gt_unimplemented_state, so no gap stays silent: sample_mask, vf_component_packing, stipple, primitive_replication, rt_aux, ccs_without_aux_table, non-CCS tex aux, sampler_aniso, undecodable texture formats. fakegpu/RENDER_GAPS.md lists every gap.
- Tests: testTexc gives known answers for ETC1 and BC1.
Evidence on this tree, all Linux strict verdict PASS with HWLINT 0:
- Mesa iris vs llvmpipe (multi mesa): 17/17 PASS.
- deqp smoke list: 264/268. The remaining 4 are depth_stencil_clear.*scissored; up from 240.
- gles2-main fraction=20 (859 cases): 804 pass, 51 fail, 4 not supported. That run's hang came from line/point draws, which remain unsupported in this set; the next set implements them.
Hook scripts (multi/mesa, multi/deqp) are in G5h.
REMOVES G5: the old PS fast-clear/resolve shortcut in the RT write path (G5/1215-011537). It is replaced by the CCS op decode (fast clear, ambiguate, partial and full resolve) in the same function.

## Claims (tests)

(none)

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
