# Wave set RB6/1216-071237-1351443

- status: NOT QUEUED; last wave result: REJECTED in wave 1216-111229:culprit: unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0
- submitted: 2026-12-16 07:12:37
- base baseline: 9e90d4d7d41553a1
- --after: (none)
- files: 7 changed

## Description

tools/rbtcov: rbt coverage meter for os/*.fs (rbt front end + lowering + AOT per file, status table, FCS int32-port error counts with per-file dumps in main/errors/, unresolved externals) and the RC.md 9.3 globals audit (--audit); runall.sh/run.sh/mkov.sh, README with run commands. Nothing in os/ changes.

## Claims (tests)

    bash -n tools/rbtcov/*.sh && python3 -I -c "import ast;ast.parse(open(\"tools/rbtcov/summarize.py\").read())"

## Selftest of this exact set

PASS 2026-12-16 07:12:37 in selftest-RB6-1216-071229

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
