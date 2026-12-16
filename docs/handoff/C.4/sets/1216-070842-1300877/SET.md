# Wave set C.4/1216-070842-1300877

- status: PENDING (queued); never gated
- submitted: 2026-12-16 07:08:42
- base baseline: 2e95860e5ca1060f
- --after: C.3 RC.4
- files: 1 changed

## Description

C.4 (track C, int32 port, after C.3): os/crypto.fs typed twins section, owned by C now (agreed with WF and RC). (1) The 51 crypto*K bodies strip a KPtr only via kRaw (RC.2, the single place that flips when the intrinsics take int64 addresses) instead of `int x`. (2) Twins for the C/1216-041002 intrinsics: cryptoP256EcdsaVerifyK, cryptoRsaPublicK, cryptoRsaPkcs1VerifyK, cryptoRsaPssVerifyK, cryptoLeF4K/F5K/F6K/G2K/AhK (BT LE SC). Names/signatures of the WFk twins unchanged; marker line kept, section kept last. REMOVES WFk: the 2 header comment lines saying the bodies strip with int (now: via kRaw).
 Chained --after RC.4 too (main 07:25). With C.3 this clears all 6 certain/likely os/crypto.fs sites of K's --int32-report (bufAddr ctx arg, 2x cpuRdtsc()-t0 arith, putd of it, 2x sae h2e address args): all now kRaw/int64. Selftest selftest-C.4-1216-062825 (chain C.3): PASS both claims (default, max, kvm).

## Claims (tests)

    bash scripts/test_crypto_k.sh
    bash scripts/test_os_crypto.sh

## Selftest of this exact set

PASS 2026-12-16 07:08:29 in selftest-C.4-1216-065224

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
