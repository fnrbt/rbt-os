# tools/rbtcov: rbt-compiler coverage of the OS sources (track RB6, stream W7)

This harness compiles every `os/*.fs` through rbt-compiler's F# front end, lowering and AOT codegen.
It runs nothing. The output is one row per file: compiles OK, or the first failure and every gap it
can list. It also serves as the meter for the int32 port, because it counts the FCS type errors per
file.

## Run

```sh
# the OS as it is (fsc's userPrelude, int addresses):
B_PRIORITY=rbt tools/build/b slot --remote-ok -- tools/rbtcov/runall.sh pin . .cache/rbtcov/out-$(date +%m%d-%H%M)

# the rbt build of the OS (int32 port meter): rbt prelude + ADDR64
B_PRIORITY=rbt tools/build/b slot --remote-ok -- tools/rbtcov/runall.sh pin . OUT --prelude os/rbt_prelude.fs --define ADDR64
```

- `RBT` (the first argument) is either `pin` or a path to an rbt-compiler worktree.
  - `pin` uses the commit in `tools/build/rbt.pin`. It is exported read-only with `git archive` from
    `../rbt-compiler` (or `$B_RBT_DIR`).
- The harness is built in `.cache/rbtcov/build` (or `$RBTCOV_CACHE`), never inside the tree.
- A full run takes about 9 min and peaks at 1.4 GB. Run it through `b slot --remote-ok`.
- Globals audit (RC.md 9.3): `tools/rbtcov/run.sh pin . OUT --no-lower --audit OUT/globals_audit.tsv`
  classifies every module-level heap value (kernel-only, immutable, per-proc, shared-table) by the
  heap-entry roots (spawn*, objAddr of a function, gcPin0) that reach it. Takes about 2 min.
- To measure sets that have not landed yet, compose a tree first:
  `tools/rbtcov/mkov.sh . TREE OVERLAY...`, then run `runall.sh pin TREE OUT ...`.

## Output (OUTROOT)

- `SUMMARY.txt` holds:
  - a status count and a per-file table;
  - unresolved externals, and the ones rbtc's linked runtime modules provide;
  - intrinsics that no pack provides, and the uses of every CompilerIntrinsic;
  - `[<Struct>]`/`[<Bits>]` counts;
  - FCS type errors by code and by file, plus `files clean: N/M`.
- `main/`, `acpi/`, `storage/` each hold `coverage.tsv` and `fcs-errors.tsv`; `main/errors/<file>.tsv` holds one file's FCS error rows (all sets, deduplicated).
  - `main` is `os/files.txt` in compile order.
  - `acpi` and `storage` are the files outside `files.txt`, each compiled after `files.txt`.

Row status:

| status | meaning |
|---|---|
| OK | compiles end to end, and every external is defined by a runtime module rbtc links |
| MISSING-INTRINSICS | a `[<CompilerIntrinsic>]` no installed pack provides (column `missing_intrinsics`) |
| MISSING-BUILTINS | codegen needs a builtin or symbol nothing defines (column `externals`, `!` = stubbed to continue) |
| FAIL | front end, lowering or AOT failed (`first_error`, `gaps`) |
| FCS-ERR | the file does not type-check (`fcs-errors.tsv`) |
| FCS-OK(blocked) | type-checks, but an earlier file has errors, so it was not lowered |

Route failures to the owner:

| failure | owner |
|---|---|
| front-end gaps | RB6 |
| `fsharp_*` builtins | RB5 |
| machine intrinsics | RB2 |
| ctx/closure/process | RB3 |
| struct/bits overlays | RB7 |
| front door | RC |
