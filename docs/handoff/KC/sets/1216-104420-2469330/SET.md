# Wave set KC/1216-104420-2469330

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:44:20
- base baseline: 7505832afda3fa82
- --after: (none)
- files: 4 changed

## Description

KC (compiler, for RB8/M): runtime context gains CtxOff.ProcBlock = 224 (8 bytes, the OS per-proc block pointer that os/rt.fs caches for a single-load procBlock()); ContextSize 224 -> 232. The UEFI boot stub's context size now comes from RtContext (it was a hard-coded 224), so the on-stack boot ctx grows to 232 and is zeroed (function table moves from rsp+0x100 to rsp+0x108; all uses symbolic). Generated code and the GC never read or write ctx[224]; spawned procs' ctx pages are zeroed 4 KiB pages already. RtHeap heap starts after ContextSize. Test compiler/tests/test_ctx_procblock.fsx: ctx[224] is 0 at start and survives many collections.

## Claims (tests)

    o=$(timeout 600 bin/Debug/net10.0/fsc compiler/tests/test_ctx_procblock.fsx 2>&1) && echo "$o" | grep -aq "^ctx procblock ok$"

## Selftest of this exact set

PASS 2026-12-16 10:44:19 in selftest-KC-1216-091217

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
