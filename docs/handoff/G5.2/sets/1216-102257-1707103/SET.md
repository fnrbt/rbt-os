# Wave set G5.2/1216-102257-1707103

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:22:57
- base baseline: a26be21a6c7911b1
- --after: G5
- files: 2 changed

## Description

G5.2 (Gen12 3D model, Render.fs): line and point rasterization, and the viewport extents test.
- Lines: GL-style non-AA parallelograms, widened by 3DSTATE_SF Line Width along the minor axis. Segments are clipped in clip space like triangles. Flat attributes come from the provoking vertex.
- Points: squares of the point width (state, or the VUE header's width), clamped like the SF to [0.125, 255.875]. A point is culled when its centre is outside the clip volume. Point sprite coordinates replace the attributes enabled in 3DSTATE_SBE dw2 (origin from dw1 bit 20).
- AA lines and smooth points lint antialiased_lines / smooth_points and are drawn aliased. Before this set, any line or point draw hung the engine as unsupported ('3DPRIMITIVE: line / point rasterization'), which wedged i915 for the rest of a deqp run.
- Viewport extents: pixels outside SF_CLIP_VIEWPORT X/Y Min/Max ViewPort of the primitive's viewport are discarded when the viewport transform is on. iris programs a guardband, so primitives may cross the viewport. This fixes the deqp clipping.triangle_vertex/polygon *viewport* failures.
Evidence on this tree (G5 + this set):
- deqp (dEQP-GLES2 clipping.point/line, draw lines/points, rasterization.*, pointcoord, draw.random): 141 pass, 3 QualityWarning, 1 fail. The fail is rasterization.limits.points, a point size above the max; the clamp in this set fixes it.
- clipping.triangle_vertex: all pass up to the first line/point hang.
- Mesa iris vs llvmpipe: 17/17 PASS.
- Linux strict verdict PASS with HWLINT 0 on every run.
REMOVES G5: the RENDER_GAPS.md 'Lines, points | Unsupported' row, replaced by the Lines / Points / Viewport extents rows.

## Claims (tests)

(none)

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
