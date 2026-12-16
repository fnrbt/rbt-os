# Wave set LS/1216-035554-4002183

- status: NOT QUEUED; last wave result: REJECTED in wave 1216-111229:culprit: unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0
- submitted: 2026-12-16 03:55:54
- base baseline: ed3aa7b417c35102
- --after: L
- files: 5 changed

## Description

LS (after L): sync/Wrap deadlock + spinlock self-deadlock detection. proc.fs: syncBlock's double-check under schedLock ran trySync, so any Wrap function (or a Send whose ring write wakes) that takes schedLock (ringTryWriteWake, spawn, sync) deadlocked the CPU on itself and every other CPU piled up (I/N2 at smp4). Now under the lock only evtReady (pure probe: no consume, no closure, no lock); trySync runs after the unlock, NOT_READY loops. base.fs: spinLock/spinUnlock keep a per-CPU held-lock record (8 slots per LAPIC ID); waiting for a lock this CPU already holds panics 'spinlock self-deadlock ... lock=0x..' with the call chain instead of hanging all CPUs (ap.fs: hook + lock address in the panic line). ap.fs/kernel.fs: fw_cfg opt/fsc/syncwrap test hook (producer -> consumer with a waking Wrap -> sink). Claim: test_os_sync_wrap.sh (smp4). Negative control (old double-check + detector) panics at once with the I/N2 chain.

## Claims (tests)

    bash scripts/test_os_sync_wrap.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
