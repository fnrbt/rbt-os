# tools/wave/w: wave integrator

Tracks stop landing straight into the shared tree. Each track **submits** a
change set, and a **wave** then does the following:

1. composes every pending set onto a snapshot of the shared tree;
2. builds each component once with `tools/build/b`;
3. runs one combined gate (`check_all.sh` plus each set's claimed tests), pinned to those builds;
4. if something fails, works out which set caused it;
5. **lands** the passing sets into the shared tree atomically;
6. publishes a new baseline that every track rebases onto.

It never runs a git command that changes repo state and never writes to /tmp.
The b disk guard still applies.

## Commands

```sh
tools/wave/w checkout <overlay> [PATH...]   # start or extend an overlay at the current baseline (writes <overlay>/.wave/base)
tools/wave/w submit <track> <overlay> [--desc "..."] [--test 'CMD']...   # a track with a pending set: --replace (replace it) or --next (follow-up set)
tools/wave/w withdraw <track>               # drop the pending set
tools/wave/w diff <track>                   # the pending unified diff
tools/wave/w run [--tier full|quick] [--no-land]   # run a wave now (one at a time; default tier full)
tools/wave/w daemon [--interval 300]        # timer: run a wave whenever sets are pending and none is running
tools/wave/w status                         # baseline, queue, running wave progress, last report
tools/wave/w rebase <overlay>               # 3-way update of the overlay to the current baseline
```

## Overlays and sets

* **Overlay.** An overlay is a directory laid out like the repo that holds only
  the files the track changes (or a full copy; files equal to the base don't
  count). New files are simply present. To delete a file, list its path in
  `<overlay>/.wave/delete`. `w checkout` copies files from the current baseline
  and records that baseline in `.wave/base`.
* **Scope.** `os/`, `user/`, `models/*/`, `harness/`, `scripts/`, `tools/` except
  `tools/wave/`, `gpu/`, `docs/`, `examples/` and root F# sources are in scope.
  Build output (`bin obj out __pycache__`), run and artifact dirs
  (`runs dl build prefix prefixes`, `models/gpu/qemu/src`, `models/gpu/native/*`),
  binaries (`.img .EFI .so .dll .o`) and files over 8 MB are not tracked.
  `submit` ignores out-of-scope files and lists them.
* **Submission.** A submission stores each changed file as a (base sha, new sha)
  pair plus `changes.diff` (unified), together with metadata: track,
  description, claimed tests and base baseline. Submission dirs are read-only and
  never change. `.cache/wave/pending/<track>` points at the track's current set,
  so a resubmit swaps it in place.
* **Claimed tests.** `--test 'CMD'` is run as `bash -c CMD` from the candidate
  tree's root, inside a b-pinned run. `RBTC` and `OSIMG` name the pinned
  compiler and linker. A non-zero exit means FAIL. Historical commands
  retired by a toolchain change are mapped by exact command text in the
  coordinator's `tools/wave/claim-migrations.json` after the native
  regression harness replaces the old one. Earlier snapshots still run
  their original commands.

## What a wave does

| step | how |
|---|---|
| snapshot | Hashes every tracked file of the shared tree (memoised) into the content store `.cache/wave/blobs`; the baseline id is the manifest hash. |
| compose | Applies the sets in submission order. A file the candidate hasn't changed since the set's base is taken as is; otherwise `git merge-file` does a 3-way merge. A set with any conflict is rejected whole, with a report and the conflicting merge output in `waves/<id>/conflicts/<track>/`; the wave continues without it. |
| candidate tree | `waves/<id>/<variant>/tree`. Tracked files are read-only hardlinks to blobs, so a candidate costs no file data. Data and artifact dirs are symlinks to the shared tree, and build-output dirs are left out. |
| build | The candidate's `b build so coretests regscheck efi native:* qemu rbtc osimg` with `B_ROOT=<tree>`. b caches by content, so unchanged components cost nothing. |
| gate | `check_all.sh <tier>` with `B_SO=source B_NATIVE=source`, running in parallel with every set's claimed tests, all pinned via `b run`. |
| attribution | Only when something fails. The failing items alone are rerun, in parallel, on the **baseline** and on **all minus one set** for each set. Items that also fail on the baseline count as pre-existing and don't block. A set is a culprit if its own claimed test fails, or if every failing item passes without it. With several culprits, the remaining sets are re-verified on the failing items. If no set explains the failures, nothing lands. |
| land | Checks that every file to be written still matches the snapshot; if any moved, landing aborts and the sets stay queued. Otherwise every file is staged as `.wave-tmp-*` next to its target and then renamed into place (unlinked for deletions), with a rollback to the snapshot on any error. The shared tree is re-snapshotted to give the new baseline (`.cache/wave/baseline`, history in `baselines.log`). |
| report | `waves/<id>/report.txt` lists sets, conflicts, landed/rejected per track with reasons, failing items with log paths, pre-existing failures and a timeline. Each track gets a line in `.cache/wave/inbox/<track>.log`. |

Landed and rejected sets leave the queue. A set resubmitted during the wave
stays queued, and requeued sets stay too. Wave length is roughly the full gate
(about 13 min), plus one rerun of the failing items when attribution is needed
(the multi items take about 4 min), plus about 1 min of builds when sources
changed.

## Env

`W_ROOT` (the shared tree, default the repo) and `W_STATE` (default
`.cache/wave`) are for tests: point them at a scratch tree built by `materialize()` so landings stay out of the real tree. b's
`B_*` settings pass through.

## Submitting without a repo-rooted overlay

    w submit T DIR --prefix models/gpu/Core     DIR mirrors models/gpu/Core/
    w submit T - --patch my.patch            unified diff (-p1, a/ b/) against the shared tree
    w submit T DIR --patch extra.patch       both: the patch applies on top of DIR's files

Submit refuses overlay files that are older than the shared tree's copy and
differ from it (a stale full copy would revert others' work); put only the
files you changed in the overlay, or use --patch, or --force if yours really
is newer.  Use `w checkout` to get an overlay with a recorded base instead.

tools/ is in scope too (tools/build/b etc.; tools/wave itself is not).  The
gate builds and runs with the candidate tree's own tools/build/b, and its VMs
get slot priority (B_VM_PRIO=1).  Scheduler: `w daemon --tier full --start HH:MM
--min-gap 3600` (one wave per gap, sooner if a pending set was submitted with
--urgent); completions are logged in .cache/wave/daemon.log.

Dependencies: `w submit B dir --after A[,C]` — B composes after A; in
attribution, leave-one-out of A also drops B and B's solo run includes A; if A
does not land (conflict or culprit), B is DEFERRED (stays queued for the next
wave) instead of rejected, even when B's own claimed tests failed.

Preflight: `w preflight` composes the queue on the current shared tree without
building; conflicting sets (and the set they conflict with) are listed in
`w status` and written once to inbox/<track>.log.  The daemon runs it on every
queue change, so conflicts surface before the wave.

Gate environment: check_all and claimed tests run with a scrubbed env (env -i
+ PATH/HOME/USER/LANG/SHELL/DOTNET_ROOT + B_* service settings; TMPDIR is
per-variant).  Check before submitting: `w selftest <track> <overlay|-> [submit
options] --test CMD` (or `w selftest <track>` for the pending set) runs the
claims on current-shared-tree + set in that same env.

Claims-only failures: if only claimed tests fail, they are rerun once on the
full candidate; a claim that fails twice convicts its own set (no leave-one-out).

Landing when the shared tree moved during the wave: moved files are 3-way
merged (shared edit + tested result); a conflict requeues the sets.
`w reland <wave-id>` lands a wave's REQUEUED sets the same way.
