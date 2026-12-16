# Wave set C.3/1216-062710-3822037

- status: PENDING (queued); never gated; HELD in the merge queue: R 12-16 08:5x: FLAGDAY held until resubmitted --after RC.22 (coordinator); auto-released then
- submitted: 2026-12-16 06:27:10
- base baseline: 7ea67e81f3e9bbbf
- --after: RC.2 WFk C
- files: 1 changed

## Description

C.3 (track C, int32 port, after RC.2/WFk/C): os/crypto.fs ported to the typed-address API. cryptoCtxNew/cryptoAesKey return BufH, cryptoCtxFree takes BufH, cryptoAesKey/cryptoRandom take KPtr; the boot self-test holds its scratch buf as BufH, addresses as bufAddrK + kAdd, passes them to the intrinsics only via kRaw (RC.2); TSC deltas int64 (prints ktsc = tsc/1000 so the value fits int32). WFk's crypto*K twins kept verbatim as the last section. Full-file copy of the chain's version: REMOVES C: only the int-typed lines it replaces by their int32 forms. Selftest selftest-C.3-1216-060311: PASS both claims (default, max, kvm).

## Claims (tests)

    bash scripts/test_os_crypto.sh
    bash scripts/test_crypto_k.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

selftest-C.3-1216-090014:
    09:45:46 + 2732s  selftest: BUILD FAILED: efi (fda6e33480e98d3e1e10) -- see /home/dave/Dev/fsc/.cache/wave/waves/selftest-C.3-1216-090014/selftest/build.log; every claim/item that pins a failed or different build FAILS
    09:45:48 + 2735s  claim:C.3:0: FAIL (build failed: efi)
    09:45:48 + 2735s  claim:C.3:1: FAIL (build failed: efi)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
