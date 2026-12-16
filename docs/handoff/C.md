# Track C (crypto) handoff — 2026-12-16 wind-down

## Owned
- compiler/CryptoAsm.fs (x86-64 mini assembler), compiler/Crypto.fs (registry `routines`, linking, GC
  contract, constant-time + stack notes), CryptoHash.fs, CryptoAes.fs (AES/GCM/CCM/CMAC/CTR/CBC/XTS/KW +
  BT LE SC f4/f5/f6/g2/ah), CryptoChacha.fs, CryptoEc.fs (4x64 Montgomery engine: X25519, P-256, SSWU,
  SAE H&P/H2E, Ed25519, ECDSA P-256 verify; generic N-limb CIOS Montgomery for RSA verify).
- Plumbing: crypto_* Builtin arm in CodeGen, routine linking, Lower drops stubs (and now errors on
  first-class use), cryptoX stubs in the Main.fs userPrelude. FROZEN (OS_TRACKS freeze a): no new
  crypto_* intrinsics or prelude changes in fsc.
- os/crypto.fs: wrappers (BufH ctx/key bufs, zeroed on free), the crypto*K typed twins section (now C's,
  agreed with WF + RC; WF's wpa.fs consumes them), cryptoSelfTest (kernel.fs hook).
- harness/cryptotest (+ vectors), harness/fsc/crypto.sh, scripts/test_os_crypto.sh,
  compiler/tests/test_crypto_host.fsx.
- rbt side: RB2 ported the generators wholesale into an rbt crypto pack (rbt branch fsc-os-w2, 26082df3;
  pack derives names from Crypto.routines). C changes nothing there.

## Landed
- Earlier: C/1214-231212-3745412, C/1215-010750-759686 (see git log). Nothing of C landed on 12-16
  (all sets were queued behind the rbt priority class).

## Pending sets (R exports them into docs/handoff/C/sets/)
1. C/1216-041002-124065 (no --after; claims: harness/fsc/crypto.sh [harness 0 failures + host test 35/35,
   torture 0/1], scripts/test_os_crypto.sh). Content: crypto_p256_ecdsa_verify; RSA verify for TLS
   (crypto_rsa_public / crypto_rsa_pkcs1_verify / crypto_rsa_pss_verify + internal bn_*); BT LE SC
   crypto_le_f4/f5/f6/g2/ah; Lower error for first-class use of a crypto stub; OS self-test extended
   (CTR/CBC/XTS/PRF/KDF, ECDSA/RSA, LE); harness suites ecdsa/rsapub/pkcs1/pss/lesc/lesclinux
   (Wycheproof, .NET, BouncyCastle, BT spec App. D, Linux v7.0 smp selftest vectors). Selftest PASS.
2. C.2/1216-051039-960613 (--after C; claim harness/fsc/crypto.sh): CAVP SHAVS ShortMsg+Monte, AESAVS
   ECB/CBC KAT, RFC 9380 J.1.1 P256 SSWU_RO vectors (.rsp/.json files + parsers). All 0 failures.
3. C.3/1216-062710-3822037 (--after RC.2,WFk,C): FIRST int32 port of os/crypto.fs. OBSOLETE: does not
   compile after RC.22 (KPtr offsets int<bytes>). Replace with the unsubmitted overlay below.
4. C.4/1216-070842-1300877 (--after C.3,RC.4): twins via kRaw + new twins. OBSOLETE: folded into the
   replacement C.3; withdraw it once the replacement is submitted.

## Unsubmitted work
- handoff/C/overlay/os/crypto.fs (+ NOTES.txt, DESC.txt): replacement C.3 for the RC.22 flag day.
  Compiles on RC.22/1216-103716 + WFk/1216-104625 + C; test_crypto_k.sh PASS; boot self-test NOT run
  (killed in the VM queue at wind-down). See NOTES.txt for the exact submit command.
- handoff/C/gen/: mkos.py generates os/crypto.fs (applies port32 -> bytes22 -> time22/fill22 transforms,
  appends twins_k.fs); mk.py generates compiler/tests/test_crypto_host.fsx; kvec2json.py,
  rfc9380json.py are the vector converters. handoff/C/gen_os_crypto_selftest.py (12-15) is superseded.

## Open issues / gaps
- int32-report: with K's fixed report fsc, os/crypto.fs = 0 certain / 0 likely (105 ARITH + 4 CONV
  "possible", reviewed: counters and deliberate print conversions).
- Twins lengths still plain int: per RC, lengths/keyLen take int<bytes>; do it together with WF (wpa.fs).
- RB2 must re-sync its rbt pack once C/1216-041002 lands (13 new routines; mechanical copy). Ping RB2.
- Not done: constant-time review write-up beyond the notes in Crypto.fs; timing smoke is advisory only.
- SAE group 19 only; Ed25519 verify cofactorless; RSA is verify-only (public data, not constant-time by
  design); crypto routines clobber XMM (preempted ring-3 callers need XMM save); x86-64 only.
- Wycheproof kw_test missing upstream; ECDH compressed-point cases skipped (raw-point API).

## Next steps (in order)
1. Selftest the replacement C.3 (handoff/C/overlay) on the current chain; submit --replace --after
   RC.22,WFk,C from a fresh dir; withdraw C.4.
2. When C/1216-041002 lands: send RB2 the master commit for the rbt pack re-sync.
3. With WF: twins len/keyLen -> int<bytes> (API change for wpa.fs; one coordinated set).
4. Once RC's layer v1 lands fully: re-run check_hw_abstraction.sh --report and K's int32 report.

## Rulings to keep
- Freeze a: no new fsc intrinsics / prelude changes. Crypto stubs are compiler routines, not hand stubs:
  the twins stay in os/crypto.fs (RC), nothing moves to stubs.fs.
- Layer/units (LAYER_NOTICE): offsets int<bytes> at their source; no +/- on unit-typed values (use
  kAdd / strip with int64 first); strip KPtr only via kRaw; time via time.fs nowUs; no cpuRdtsc or
  runtime knowledge in crypto.fs; don't invent local layer helpers; int->int64 widening alone is not a port.
- Crypto rules: contexts in caller-owned memory, keys only in bufs zeroed on release, no shared mutable
  state, no service proc, no crypto from the kernel context after init; crypto_* never allocate or reach
  a safepoint, rip-relative data only.
- Wave: never --untested; submit each tested change as its own small set; own-track deps can't be in
  --after (use a dotted track name, e.g. C.3 --after C). No mdai since 12-16 09:00.

## External inputs
- Wycheproof JSON (ECDSA/RSA/PSS etc.), NIST CAVP SHAVS/AESAVS .rsp, RFC 9380 text: public, already in
  the C/C.2 sets under harness/cryptotest/vectors. Linux v7.0 net/bluetooth/selftest.c vectors embedded
  as linux_bt_smp_selftest.json. NuGet BouncyCastle.Cryptography 2.6.2 (harness only).
