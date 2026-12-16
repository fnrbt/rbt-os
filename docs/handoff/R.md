# Track R handoff: build service (tools/build/b) and wave integrator (tools/wave/w)

Wind-down 2026-12-16 ~11:45. Everything R owns is committed on master. The only unlanded R work is in handoff/R/.

## What R owns

- `tools/build/b` is the build and run service:
  - content-keyed builds, pinned runs (`b run`), build slots, OS-compile admission (`pe_admit`);
  - the VM queue (`b vm`), the remote pool (mdai: OFF since 09:00 12-16, user rule; ask the user before any use), and the disk/prune policy.
- `tools/wave/w` is the wave integrator:
  - `submit`/`selftest`, the pending queue, waves (gate, bisect, landing), the selftest cap gate, `w unittest`, and the known-failure registries.
- The harness glue the user asked for goes through wave sets: `scripts/hostfiles.sh` (sock_dir) and `harness/multi/multi.sh` (qemu_base).
- Coordinator-run state (all under `.cache/`):
  - wave state: `.cache/wave/` (`pending/`, `subs/`, `mq-hold.txt`, `prio.txt`, `known-owner.txt`, `selftest-pass/`);
  - b state: `~/.cache/fsc-b/` (`vmslots/`, `buildslots/prio`) and `.cache/b/` (`locks/`, `pe-peak.log`).

## State at wind-down

- The wave daemon is HELD (`w hold`, 11:42). Restart it with `w resume`.
- Wave 1216-111229 ended at 11:40 and landed nothing: bisect found the green sets together still failing. Culprits: RB4.2, V6, RB4, KV.
- Wave 1216-114008 started at 11:40 and immediately failed its gate: 0/114, efi build failed. It was still bisecting; my watcher stops it with SIGINT at 12:02 if it has not finished. No landing. (Outcome: see the README's per-track note / wave report.)
- 154 sets are pending, plus 20 not queued (rejected or deferred, not superseded). All 174 are exported to `docs/handoff/<TRACK>/sets/<id>/`.
- mq-hold.txt holds the 12-16 08:5x FLAGDAY holds (A5 A6 C.3 I3.2 J2f.5 Ji T.2 WFk Z.3 Z.5 Z.7: held until resubmitted --after RC.22). It also holds `M2 CULPRIT`, to be released when M2's resubmit lands in the queue (M2's selftest 1216-103318 was running).
- VM parameters:
  - VM_MIN 6: always admitted. Above that, up to VM_MAX 16 while load1 < NPROC (18).
  - Non-gate VMs may hold at most 3 slots while a gate runs. VM_NG_RESERVE 2.
  - Per-track selftest VM cap 3.
  - Aging: +0.1 per 5 min, capped at 1.9. Gates are prio 2.
- Other parameters: PE_PAR 4, selftest cap W_SELFTEST_MAX 12 + 4 rbt slots, batch 24.

## Landed today (tools commits on master, 12-16)

About 90 commits to `tools/build/b` and `tools/wave/w`; see `git log --since=2026-12-16 -- tools/build/b tools/wave/w`. The main themes:

- Memory relief:
  - The selftest cap (b202b14): queued selftests wait in a small shell.
  - Bash relays for attached callers and job wrappers (8abbf6d).
  - VM waiters park into bash (47f9719).
- VM queue fairness:
  - Aging (b57a273), with the aged prio published in the record (0583072).
  - Oversize waiters step aside while a gate runs (27d1391).
  - The non-gate reserve (e6511ef) and the `b prio PID vm=N` bumps (7b9abb0).
  - The rbt class (711665d, 77b04c4), S-gates at prio 2 (e3a19f2), and rbt slots in the selftest cap (c759890).
- Correctness:
  - Pool outputs (fb4e4d7) and private trees per candidate (a748551).
  - Tree b is the live b (54442ad).
  - B_SOCK_DIR for UNIX sockets: paths must be under 108 bytes (7408775).
  - NOT RUN instead of FAIL for claims killed before they started (64df104, f3ebff6).
- Submit rules:
  - A selftest PASS is required (5ea9c8b), and it survives dependency replacement (0a9c572).
  - Junk files are refused (2ff2098).
  - --after overlays are rebased against their own base (a7cf68a).
  - Chain-derived overlays are rebased against base + chain (0cd1803, E2's files.txt bug), and a set whose files.txt names a file the tree lacks is refused (0cd1803).
- Remote pool hard cutoff at 09:00 (b900300).

## Pending R sets

- **R5** (1216-101850-1629375, queued, selftest PASS): `sock_dir()` in `scripts/hostfiles.sh`, with the harness hooks switched to `${DEV_SOCK_DIR}` and `$(sock_dir ...)`. Claim: `bash scripts/test_sock_dir.sh`. No --after.
- **R6** (NOT submitted; its selftest was queued and is now killed): when icount is on, `harness/multi/multi.sh` `qemu_base` adds `-rtc base=utc,clock=vm`, and there is a new hook `harness/multi/devices/rtc` (guest `rtcwake -m on -s 5` must return in 4..10 s of guest time).
  - Files: `handoff/R/r6.patch` and `r6.desc`.
  - Claim: `tools/build/b run bash harness/multi/multi.sh --mode linux rtc`.
  - Next: `w selftest R6 - --patch r6.patch --desc "$(cat r6.desc)" --test '<claim>'`, then submit.
  - After it lands, tell AP and BT so they can drop their hook-local clock=vm copies.

## Unsubmitted work

- **rbt lane by track, not tag text** (coordinator 11:0x, after RB2's S-gate boot waited 40 min until it was retagged). Patch: `handoff/R/b-rbt-lane-by-track.patch`. NOT installed, NOT selftested.
  - `rbt_class()` takes the track from B_TRACK / W_TRACK / B_SELFTEST_TRACK, from an explicit `b track PID TRACK` (new file `buildslots/tracks`), or from a scratchpad trackX cwd up the process chain (innermost). The tag's track path is only a fallback.
  - `vm_track()` also honours `b track`.
  - RBT_TRACK_RE is aligned with w's: `(?:RC|RB\d*|K[A-Z]?\d*|Kdoc)(?:\.\w+)?`.
  - Tested by hand with a probe: selftest env, `b track` on an ancestor, a trackRB2 cwd, M2 and V negatives, and a plain run.
  - Do NOT scan ancestors' cmdlines: agent shells carry whole scripts, which gave false positives.
  - Still to do: also accept `track=X` in `b prio` lines (my attempt was interrupted); run `b selftest --quick fsc`; install and commit.

## Open issues (with evidence)

1. **VM admission stall around 11:15-11:40.** Only 2 qemu ran, with load 9 on 18 CPUs and 21 GB free, while prio-1 waiters had queued 30-55 min. It was NOT resolved. What I found:
   - `capacity` = auto, giving (16, auto). Only 2 holders, no stale slot flocks (`/proc/locks`: slot.1 only).
   - After the 11:39 bisect-verify gate started queueing prio-2 VMs, admission flowed again (5 used within a minute).
   - Prime suspect: **VM waiter parking.** Waiters ranked 6th or later exec into a bash sleeper that re-execs b only every 15-60 s, and the head is a single waiter. When the head (or several heads in turn) is parked, nothing is admitted until it wakes. The M waiter 2660837 was observed cycling python (~20 s) and bash (~40 s) at the queue head.
   - Second suspect: **aging flattens priority.** With the 1.9 cap, nearly all waiters older than ~45 min sit at 1.9 and rank FIFO by `since`, so a prio-1 run (L's debug, 1.86) ranks behind 20 aged selftests. Prio-1 bumps are useless once the queue is that old.
   - Third: some waiters still run an old pinned b (pins from 10:03, e.g. 1886099/1886970 J). Their ranking code matches the current one since 0583072, but they do not re-exec into the new b.
   - Fix ideas:
     - A parked waiter that becomes head (rank < 4) should be woken: a waker file in vmslots that the head-elect checks, or park only rank ≥ 12 with a 15 s maximum.
     - Admit greedily: any waiter in the top K (not only the single head) may take a slot when used < VM_MIN.
     - Let explicit bumps (prio0 ≥ 1) age past the 1.9 cap, or cap aging of 0.8-base waiters at 1.5.
2. **`b vm status` is not a status command.** `b vm CMD...` runs CMD as a VM, so `b vm status` queued a VM waiter named "status". That is the coordinator's "hang". `b status` itself was not measured. Fix: make `b vm status` and `b vm --status` print the queue (holders, head, reasons) and refuse a bare word that is not an executable.
3. **Selftest cap 12** dates from the 09:2x memory crunch. Measured at 11:40: MemAvailable 21-22 GB, with python processes about 8 GB at 10:30 (220 procs). Not yet re-measured per selftest. A cap of 20 is likely safe: a running selftest is about 120 MB of w plus its claim b processes. Measure first: `ps` RSS of one selftest's tree.
4. Wave reds at wind-down: 1216-114008's gate failed the efi build (all 114 items). The culprit was not yet attributed; see its progress.txt and the bisect output.
5. The `track-*.lock` files in `vmslots` accumulate; harmless.

## Next steps, in order

1. Check wave 1216-114008's final state in `.cache/wave/waves/1216-114008/progress.txt`. Keep the daemon held until the queue owners are back.
2. Fix VM admission (issue 1), then `b vm status` (issue 2). Re-measure and raise the selftest cap (issue 3).
3. Finish and install the rbt-lane-by-track patch (b selftest first).
4. Selftest and submit R6. Then tell AP and BT.
5. Release `M2 CULPRIT` in mq-hold.txt once M2's resubmit is pending (scripts/m-prio.sh did that automatically; it is stopped).
6. Raise VM_TARGET to about 25 (1.4×NPROC) once R3 lands (coordinator's plan; R3 was still pending).

## Rulings to keep

- Never /tmp; never DISPLAY=:1; no mdai use without asking the user (since 09:00 12-16); nothing of ours left on mdai.
- Shared scripts: back up, edit a temp copy inside tools/build or tools/wave, syntax-check, then atomic mv.
  - b changes need `B_ROOT=$PWD B_BUILD_PRIO=1 python3 -I tools/build/.b.xxx selftest --quick fsc` before install.
  - w changes need `python3 -I tools/wave/.w.new unittest` (now 9/9).
  - Commit each tooling change right after installing it. No push.
- Selftest is required to submit; no --untested by R. Only the coordinator approves xfails and known-owner entries.
- Actions on processes that are not ours (kill, signal, relaunch, sweep): dry-run first, list exactly what would be touched, and tell the owners before acting. Never SIGSTOP agents' children (callers see rc 147). Kill by pid, never by process group.
- Don't change OOMPolicy or systemd user config.
- User priority: rbt work (RC, RB*, K*) before other OS work; continuous landings.

## External inputs

None specific to R. b pins host files (OVMF, guest kernel and modules, linux-firmware, busybox) by package versions; see `scripts/hostfiles.sh` and docs/BOOTSTRAP.md. rbtc is pinned by `tools/build/rbt.pin` (a commit in ../rbt-compiler).

## Files in handoff/R/

- `r6.patch`, `r6.desc`: set R6.
- `b-rbt-lane-by-track.patch`: the uninstalled b change.
- `scripts/`: the queue keepers used today: prio-order.py (w prio ordering), old-ager.py (publishes aged prio for old-b waiters), orphans.py (orphaned selftest detector; liveness = held locks, open fds, cmdline), m-prio.sh (M chain prio lane plus culprit-hold release), sets2docs2.py (this export), sync_handoff.sh.
