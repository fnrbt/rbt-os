# fakegpu Gen12 3D pipeline: gaps

What the render model (`Core/Render*.fs`, track G5) does *not* yet do like an
ADL (Gen12.0 / Xe-LP) GPU. Read this before building a renderer on the model
(an OS-side Mesa-like driver, G4/J3). Where noted as **Unsupported**, the
command (`3DPRIMITIVE`, `3DSTATE_WM_HZ_OP`) is completed without its effect
(no pixels, or only those drawn before the gap was met) and reported: a
`render gap: CMD: WHAT` backend log line plus `HWLINT gt_unimplemented_state`.
The engine does not hang, since hardware would not, and with i915.reset=0 one
hang would wedge the GPU for the rest of a run. Only a shader thread that
never ends hangs the engine (`gt_unimplemented_cmd`, context halted), as it
would on hardware. Where noted as **lint**, the state is ignored but
reported the first time a draw enables it: a `render gap NAME first used by
draw N` backend log line plus `HWLINT gt_unimplemented_state`. Either kind
fails a strict Linux verdict. A test that depends on the state then fails loudly
instead of matching by luck. The backend also logs `render gaps after N
draws: name=count ...` every 500 draws, so a long run shows how often each one
is hit. Where noted as **silent**, the state is ignored without a report.
Every remaining silent entry is something iris never emits.

Verified against hardware behaviour so far:
- IGT `gem_render_linear_blits`, `gem_render_tiled_blits`, `gem_render_copy`
  (linear/x/y; strict i915 verdict).
- Mesa iris 26.0.8 (GLES 3.0, EGL surfaceless) vs llvmpipe: 17 scenes in
  `multi/mesa` (clear, triangle, smooth, perspective, flat, uniform,
  tex-nearest/linear/mip, blend, depth, stencil, cull, fan-scissor, discard,
  clip, viewport).

## Pipeline stages

| Area | State | Notes |
|---|---|---|
| HS / TE / DS (tessellation) | Unsupported | `3DSTATE_HS` enable, `3DSTATE_TE` enable |
| GS | Unsupported | `3DSTATE_GS` enable |
| Stream output | implemented (stream 0) | `3DSTATE_STREAMOUT` + `SO_DECL_LIST` (stream 0 decls: buffer slot, hole, register, component mask) + `SO_BUFFER` / `SO_BUFFER_INDEX_n` (base, size, pitch, write offset: immediate or loaded from the offset address, written back when Stream Offset Write Enable). A primitive that does not fit in every buffer is dropped; `SO_NUM_PRIMS_WRITTEN0` / `SO_PRIM_STORAGE_NEEDED0` count (SO statistics enable). Rendering Disable is honoured. Gaps: only stream 0 (no GS, so no other stream has vertices); a non-zero Render Stream Select is **lint** `so_render_stream`; LEADING reorder of strips is **lint** `so_reorder_leading` (written in TRAILING order, as iris programs); `SO_WRITE_OFFSETn` registers are not used. |
| Lines | implemented (non-AA) | GL-style parallelograms: the segment (clipped in clip space like triangles) widened by `3DSTATE_SF` Line Width along the minor axis (0 = one pixel). Attributes vary along the line; flat ones come from the provoking vertex. Gaps: Last Pixel Enable is not applied (the end pixel follows the top-left rule); antialiased lines (`3DSTATE_RASTER` AA enable) **lint** `antialiased_lines` and are drawn aliased; `AA_LINE_PARAMETERS` unread. |
| Points | implemented (non-AA) | squares of the point width (`3DSTATE_SF` dw3: state, or the VUE header's point width, clamped to the U8.3 range [0.125, 255.875]), discarded when the centre is outside the clip volume (the square itself may cross the viewport edge; the viewport extents test cuts it). Point sprite coordinates replace the attributes enabled in `3DSTATE_SBE` dw2 (origin from dw1 bit 20). Smooth points **lint** `smooth_points`. |
| Viewport extents | implemented | pixels outside `SF_CLIP_VIEWPORT` X/Y Min/Max ViewPort of the primitive's viewport are discarded when the viewport transform is on (guardband clipping lets primitives cross the viewport). |
| Patch lists, line/tri adjacency | Unsupported | topology error |
| MSAA (NumSamples > 1) | Unsupported (next after ASTC / stream output) | `3DSTATE_MULTISAMPLE` count > 1. `SAMPLE_PATTERN` unread. The deqp hook skips the MSAA cases (`multi/deqp/lists/skip.txt`, a ratchet that may only shrink) until this is modelled. |
| `3DSTATE_SAMPLE_MASK` | **lint** `sample_mask` | treated as all-ones; a mask with bit 0 clear (single-sample `glSampleMaski`/coverage) is reported |
| `3DSTATE_VF_COMPONENT_PACKING` | **lint** `vf_component_packing` | packing not applied; any nonzero enable dword is reported (iris emits all-zero) |
| `3DSTATE_POLY_STIPPLE_*`, line stipple | **lint** `polygon_stipple` / `line_stipple` | stipple not applied; reported when `3DSTATE_WM` enables it (GL compat only) |
| `3DSTATE_PRIMITIVE_REPLICATION` | **lint** `primitive_replication` | multiview replication not done; reported when the replica count is nonzero |
| `3DSTATE_CHROMA_KEY`, `WM_CHROMAKEY` | **silent** | (D3D9 only) |
| `3DSTATE_CPS_POINTERS` (coarse pixel shading) | **silent** | Gen12.0 has no CPS; ignored |
| Hierarchical Z (`HIER_DEPTH_BUFFER`) | implemented (clear state only) | The HiZ buffer (16 B per 8x4 block, Y-tiled, QPitch rows per slice) records which blocks are fast-cleared, using the model's own marker in the block's first dword (Intel's HiZ encoding is undocumented). A WM_HZ_OP depth clear marks whole blocks and writes the covered pixels of partial blocks. A cleared block reads as the *current* `3DSTATE_CLEAR_PARAMS` depth: iris changes the clear value without a new WM_HZ_OP when a slice is already cleared. Depth writes and depth resolves (WM_HZ_OP bit 28) fill a cleared block first. HiZ resolve / ambiguate (bit 27) drops the marks. Gaps: mip levels > 0 use the depth surface's LOD offsets scaled to blocks, not the HiZ surface's own alignment. The sampler does not look at HiZ: a depth texture with aux mode HIZ is reported as `tex_aux3`. HiZ itself is never used to reject pixels early (no visible effect). |
| Yf/Ys (Tiled Resource) depth | Unsupported | |
| `URB_*` for HS/DS/GS, `PUSH_CONSTANT_ALLOC_*` | **silent** | allocation is not checked against VS/PS use |
| Gather constants / `GATHER_POOL_ALLOC`, `BINDING_TABLE_EDIT_*` | **silent** | not used by iris |
| `RS_CONSTANT_POINTER`, `SAMPLER_PALETTE_LOAD*`, `MONOFILTER_SIZE` | **silent** | |
| Pipeline statistics | partial | IA vertices/primitives and VS/PS invocation counters; clipper/HS/DS/GS/SO counters not updated |

## Render targets and compression

| Area | State | Notes |
|---|---|---|
| CCS_D / CCS_E via AUX-TT (`0x4200` GFX_AUX_TABLE_BASE_ADDR) | implemented (identity compression) | `Core/RenderCcs.fs`. The AUX-TT is walked as BSpec 44930 / Mesa `intel_aux_map.c` describe: L3 47:36, L2 35:24, L1 23:16, 1 CCS byte per 256 B. CCS byte 0 means uncompressed (documented). Intel does not document its compressed/clear encodings, so the model uses its own: `0x11` compressed (data kept verbatim in the main surface) and `0xCC` clear. RT writes mark blocks compressed. A fast clear (PS dw6 bit 8) marks blocks clear and writes the converted clear value at clear address +16. Ambiguate (bit 8 + FAST_CLEAR_0) zeroes CCS. Partial/full resolve (dw6 7:6) fill clear blocks with the clear colour and zero CCS. The sampler returns the clear colour for clear blocks, and RT read-modify-write (blend/logic op/masked writes) materializes the block first. Gaps: depth/stencil CCS (HiZ-CCS) is not modelled. Readers outside the 3D pipeline (blitter, display, CPU) see compressed blocks as resolved data, which is only right because the encoding is identity; a test that checks the main surface is *different* while compressed (IGT `gem_ccs` 'nothing was compressed' style) sees no compression. Without a programmed AUX table, CCS use raises render gap `rt_ccs_without_aux_table` / `tex_ccs_without_aux_table`. |
| MCS (MSAA) / APPEND aux | **gap** | No MSAA model. Reported as `rt_aux<N>` / `tex_aux<N>` render gaps. |
| Indirect clear colour | partial | read from the surface's Clear Value Address; the hardware-converted "native" clear colour at +16 is not written back |
| Render target array index / LOD | yes | `MIP Count / LOD` selects the LOD rendered to; Minimum Array Element is honoured |
| Dual-source blend, logic ops, sRGB, write masks | yes | |
| Alpha test, alpha-to-one | yes | alpha-to-coverage needs MSAA (unsupported) |
| oMask | single-sample bit 0 only | |

## Shader / EU (G4's `Gen12Emu`)

| Area | State | Notes |
|---|---|---|
| VS | SIMD8 only | SIMD4x2 (dual-object) VS is Unsupported |
| PS | SIMD8/16/32 dispatch | 32 via two 16-lane RT write halves |
| Block-compressed formats | ASTC LDR 2D, ETC1, ETC2 RGB8 / PTA / EAC RGBA8 (+sRGB), EAC R11 / RG11 (unsigned, signed), BC1-BC5 decoded (`Core/RenderTexc.fs`, Khronos Data Format Spec rules) | BC6H, BC7, FXT1 are **lint** `tex_format_<NAME>` (texels read as 0). BC1-3 interpolation is exact float (2/3, 1/3), not the hardware's fixed-point rounding (within deqp thresholds). ASTC LDR 2D (`ASTC_LDR_2D_*_FLT16` / `_U8SRGB`, all 14 block sizes) is decoded by `Core/RenderAstc.fs`: block modes, 1-4 partitions, LDR endpoint modes, trit/quint ISE, weight infill, dual plane, void extent; HDR endpoint modes and reserved encodings give the LDR error colour (magenta). FLT16 output is the 16-bit interpolant as fp16 (0xFFFF = 1.0). ASTC HDR / 3D formats are not in the table. Any sampled surface whose format the table lacks is **lint** `tex_format_0x<id>`. |
| Cube maps | face select per the GL major-axis rule; slices = 6 x cubes; seamless filtering when SAMPLER_STATE Cube Surface Control Mode = OVERRIDE | Seamless: a filter tap off a face edge takes the texel whose centre direction re-projects onto the neighbouring face. At a corner this picks one of the three adjacent texels; hardware may average them. gather4 on cubes clamps at the face edge. |
| Sampler messages | sample, _b, _l, _c, _d, _lz, _c_lz, ld, ld_lz, lod, resinfo, sampleinfo, gather4(_c,_po,_po_c), ld_mcs, ld2dms_w | SIMD4x2 / SIMD8D sampler messages are Unsupported. Anisotropic filtering is treated as linear (**lint** `sampler_aniso`). Border colour: the first 16 bytes of SAMPLER_BORDER_COLOR_STATE as 32-bit RGBA (no per-format border variants). Min/max reduction and shadow compare are implemented. |
| Data port (untyped/typed/atomics/SLM) from PS/VS | via `Gen12Emu` shared functions | the render path only routes Sampler, RenderCache (RT write) and URB; other SFIDs from VS/PS are Unsupported |
| MATH | PRM-bounded precision | INV/SQRT 1 ULP, RSQ/EXP 3 ULP, LOG 2^-21, SIN/COS 0.0008 abs (G4) |

## Binding / addressing rules implemented (easy to get wrong)

- Binding table pointers: with `3DSTATE_BINDING_TABLE_POOL_ALLOC` enabled
  (Gfx11-12.0), bits 20:5 hold the offset from the pool base shifted right by
  3. Without the pool, bits 15:5 are a plain offset from Surface State Base.
- Push constant buffer 0 is relative to Dynamic State Base unless
  `CS_DEBUG_MODE2` (0x20D8) bit 4 is set; buffers 1-3 are absolute.
- `3DSTATE_DEPTH_BOUNDS` / `3DSTATE_WM_DEPTH_STENCIL` modify-disable bits
  keep the previous value of each field group.
- Non-privileged batches may LRI only non-privileged registers (G3's Cs rule).
