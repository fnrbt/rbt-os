# Wave set Kdoc/1215-032717-2162364

- status: PENDING (queued); never gated
- submitted: 2026-12-15 03:27:17
- base baseline: 6b58ddfab54042f9
- --after: (none)
- files: 1 changed

## Description

Kdoc: docs/globals-design.md: approved per-proc globals + [<Shared>]/[<Unsafe>]/[<NoRef>] design, [<Message(kind)>] struct rules (8-byte header kind:16|size:16|hash:32, allowed field types, layout, FNV-1a layout hash, trailing arrays, msg* intrinsics), message kind registry (J3 0x03xx, J 0x04xx, E 0x0Dxx, WF 0x0Exx; tracks claim ranges by adding rows), staged rollout behind FSC_PERPROC_GLOBALS=1. Doc only.

## Claims (tests)

    grep -q "Message kind registry" docs/globals-design.md

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
