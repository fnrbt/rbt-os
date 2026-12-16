# Wave set C/1216-041002-124065

- status: PENDING (queued); never gated
- submitted: 2026-12-16 04:10:02
- base baseline: 9e90d4d7d41553a1
- --after: (none)
- files: 24 changed

## Description

C (replaces C/1216-023817, which preflight rejected on an adjacent-insertion conflict in compiler/Lower.fs: the isCryptoIntrinsicStub helper now sits before isEtaAdapterOf, away from the other set's xheapInlineCheck hunk). Contents: (1) crypto_p256_ecdsa_verify(sig64, pub64, hash, hashLen). (2) RSA verify for TLS: crypto_rsa_public, crypto_rsa_pkcs1_verify, crypto_rsa_pss_verify (generic N-limb Montgomery, 512..4096-bit, odd modulus sizes). (3) Bluetooth LE Secure Connections for track BT: crypto_le_f4/f5/f6/g2/ah (spec byte order; keys only in the routine frame, zeroed on exit). (4) Lower: first-class use of a crypto stub is a clear compile error. (5) OS boot self-test adds CTR, CBC, XTS-CTS, 802.11 PRF/KDF, ECDSA, RSA PKCS#1/PSS and LE SC Appendix D, on soft + hw paths. All routines are allocation-free and safepoint-free with rip-relative data. Verification (harness TOTAL failures 0): Wycheproof ECDSA p1363 sha256/sha512, rsa_signature 2048/3072/4096, rsa_pss (6 files incl. misc), .NET and BouncyCastle differential (incl. 2049/3071/2052-bit PSS), BigInteger diff of the RSA public op, BT Core Vol 3 Part H App. D plus the Linux v7.0 net/bluetooth smp.c/selftest.c vectors (extracted by harness/cryptotest/tools/kvec2json.py into vectors/linux_bt_smp_selftest.json, including h6 and the 3 ECDH sample sets) and a BouncyCastle CMAC diff. fsc host test 35/35, normal and GC torture. w selftest PASS on TCG default, TCG max and KVM host.

## Claims (tests)

    bash harness/fsc/crypto.sh
    bash scripts/test_os_crypto.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

selftest-C-1215-004324:
    00:47:20 +  236s  selftest: BUILD FAILED: fsc (8b5c10011d2cc6cc8270) -- see /home/dave/Dev/fsc/.cache/wave/waves/selftest-C-1215-004324/selftest/build.log; every claim/item that pins a failed or different build FAILS
    00:47:20 +  236s  claim:C:1: FAIL (build failed: fsc)
    00:47:20 +  236s  claim:C:0: FAIL (build failed: fsc)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
