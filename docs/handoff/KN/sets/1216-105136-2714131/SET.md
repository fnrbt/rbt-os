# Wave set KN/1216-105136-2714131

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:51:36
- base baseline: 2cf69a520737348e
- --after: (none)
- files: 2 changed

## Description

KN (compiler, for RC's layer tests): module-level values inside a nested module (`module M =` in a script, e.g. os/raw.fs embedded as module Raw) segfaulted (rc 139) when used: Flatten inlined a ModuleDecl as Seq(inner, rest), so M's lets went out of scope at the module's end, a function using a module mutable became a closure over a local box, and calls from outside passed no environment. Now nested modules' declarations are spliced into the enclosing list (as the multi-file path's unwrapModuleDecls already does). No shadowing: values whose name is defined in more than one module are already lowered as name@<module path> (setTopLevelDecls/memberName, both paths), and F# rejects duplicate names within one module. Test compiler/tests/test_nested_module_state.fsx (claim, rerun at every gate): mutable, int64[] global, two-deep nesting, and top-level x/count/st before and after M side by side with M.x/M.Inner.count/M.st, each read and written correctly. compiler/tests suite on this compiler vs master fsc: no result changes.

## Claims (tests)

    o=$(timeout 600 bin/Debug/net10.0/fsc compiler/tests/test_nested_module_state.fsx 2>&1) && echo "$o" | grep -aq "^nested module state ok$"

## Selftest of this exact set

PASS 2026-12-16 10:51:35 in selftest-KN-1216-105046

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
