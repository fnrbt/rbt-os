# Track C (crypto) handoff

## Owned
- compiler/CryptoAsm.fs (x86-64 mini assembler + straight-line reg allocator),
  compiler/CryptoHash.fs (SHA-1/2, HMAC, HKDF, PBKDF2, 802.11 PRF/KDF),
  compiler/CryptoAes.fs (AES-NI + bitsliced constant-time soft AES; CTR/CBC/GCM/CCM/XTS/CMAC/KW),
  compiler/CryptoChacha.fs (ChaCha20/Poly1305/RFC 8439 AEAD),
  compiler/CryptoEc.fs (Montgomery engine; X25519, P-256, SSWU, SAE H&P/H2E, Ed25519),
  compiler/Crypto.fs (routine registry, linking, GC contract + constant-time notes).
- Compiler plumbing (reviewed by K): CodeGen crypto_* Builtin arm, Compiler linking of referenced
  routines after user code (FuncGcInfo appended), Lower drops unused crypto stubs, 52 cryptoX stubs
  in the Main.fs userPrelude.
- os/crypto.fs (wrappers: contexts/keys in bufs, zeroed on free, no shared state) + cryptoSelfTest
  (kernel.fs hook before "Spawn SCSI", L approved; os/files.txt line after os/proc.fs).
- harness/cryptotest (differential/vector harness, public Wycheproof vectors), harness/fsc/crypto.sh,
  scripts/test_os_crypto.sh, compiler/tests/test_crypto_host.fsx.

## Landed
- C/1214-231212-3745412 (wave 1214-233440): symmetric crypto + compiler plumbing + harness.
- C/1215-010750-759686 (wave 1215-014613): public key, SAE, os/crypto.fs, boot self-test, KVM claim.

## Pending / unsubmitted
- None. No overlay to restore (all overlay content is in the shared tree; later diffs are only
  other tracks' path moves into compiler/).

## Verification state
- Harness: 0 failures. FIPS 180-4, FIPS 197 + CAVP KAT/MCT shapes (diff .NET), NIST GCM TC1-4,
  RFC 4231/2202/5869/6070/3610/4493/3394/8439/7748/8032, IEEE 802.11 J.3/J.4/J.10 (J.10 from
  hostapd sae_tests: H&P commit, KCK, PMK, PMKID, H2E PWE), IEEE 1619, Wycheproof GCM/CCM/CMAC/KW/
  XTS/ChaCha20-Poly1305/X25519/ECDH P-256/Ed25519, .NET + BouncyCastle random diffs (unaligned,
  guarded bufs). Soft + HW paths (AES-NI, CLMUL, SHA-NI).
- test_crypto_host.fsx 25/25, also FSC_GC_TORTURE=1.
- OS self-test PASS: TCG qemu64 (soft), TCG -cpu max (features=31), KVM -cpu host (via sg kvm).
- PBKDF2-SHA1 4096: TCG ~33 ms soft / ~20 ms SHA-NI; KVM ~2 ms / <1 ms.
- Timing smoke (dudect Welch t, advisory, `CryptoTest.dll timing`): |t| < 6 normally; one noisy
  20.5 seen for Poly1305 on a loaded host, so it never fails the claim.

## Open issues / gaps
- fsc bug (sent to K): mutable list consed in a for-loop aborts the host run (rc 134):
    let churn (k:int) = (let mutable l : (int*int) list = [] in for i in 0..k do l <- (i,i*2)::l); 0
  Workaround in test: build the list recursively.
- K nit: a crypto stub used as a first-class function value would fail at link time (stubs dropped
  by Lower) instead of a clean error; make it a Lower error.
- Not in the OS self-test (host-only): CTR, CBC, XTS, 802.11 PRF/KDF.
- Missing vector files: actual CAVP .rsp files, RFC 9380 hash-to-curve vectors (SSWU checked vs a
  BigInteger reference and end-to-end by J.10 H2E), Wycheproof kw_test (missing upstream).
- ECDH Wycheproof: compressed-point / non-standard SPKI cases skipped (API takes raw points).
- SAE group 19 only; Ed25519 verify is cofactorless and rejects non-canonical encodings.
- Crypto intrinsics are x86-64 only (x86/Win32 backend errors if used).
- Routines clobber XMM; fine for cooperative native procs; a preempted ring-3 caller needs XMM
  saving in the scheduler.
- Crypto must not run in the kernel context after kernelHeapFreeze (L); call from procs.

## Next steps
1. Lower error for first-class use of crypto stubs (K's nit).
2. Add CTR/CBC/XTS/PRF/KDF to the OS self-test (regenerate with handoff/C/gen_os_crypto_selftest.py).
3. Fetch CAVP .rsp + RFC 9380 vectors into harness/cryptotest/vectors and add exact-vector suites.
4. Track X's OS-side supplicant uses cryptoX intrinsics (API map sent to X; worked example:
   harness/cryptotest/TestsEc.fs testSae). TLS/disk encryption next (XTS ready; TLS needs
   SHA-384 HKDF (ready), ECDSA P-256 verify (not written), RSA (not written)).

## External inputs
- Wycheproof v1 JSON (public, in harness/cryptotest/vectors).
- hostapd src/common/common_module_tests.c (BSD) was the source for the 802.11-2020 J.10 values;
  values are embedded in TestsEc.fs, nothing to fetch.
- NuGet BouncyCastle.Cryptography 2.6.2 (harness only).
