/// Crypto routine registry.
///
/// Every routine is machine code built by the mini assembler (CryptoAsm.fs)
/// and follows SysV: args in rdi, rsi, rdx, rcx, r8, r9, then the stack;
/// rbx/rbp/r12-r15 are preserved, all xmm registers and the other GPRs may be
/// clobbered; result in rax.
///
/// GC CONTRACT: routines never allocate, never call back into fsc code and
/// never reach a safepoint. A crypto frame is therefore never on the stack
/// during a collection, needs no stack map and no [rbp-32] call-site slot.
/// Callers (CodeGen) still go through spillCallerSaveRegs like any call.
///
/// Routines named crypto_* are exposed to F# as [<CompilerIntrinsic>]s
/// (Main.fs userPrelude); the others are internal helpers. Compiler links only
/// the routines an image references (plus their callees), so images without
/// crypto are unchanged.
///
/// CONSTANT TIME (reviewed): no branch, loop bound or memory index depends on
/// secret data. Secret-dependent choices use masks, cmov or cswap: soft AES is
/// bitsliced (no tables), soft GHASH is shift/mask, Poly1305 uses a masked
/// final reduction, the Montgomery engine ends in a cmov subtraction,
/// exponentiation always multiplies and selects, scalar ladders cswap, SAE
/// hunting-and-pecking always runs 40 iterations and keeps the first hit by
/// mask, and every MAC/tag/unwrap check goes through crypto_ct_eq or an OR
/// accumulator. Branches exist only on public values (lengths, algorithm and
/// feature arguments, round counts, MAC addresses, verification inputs).
/// harness/cryptotest `timing` is a dudect-style smoke test of this.
/// Signature verification (ECDSA P-256, RSA PKCS#1 v1.5 / PSS) handles only
/// public data; the RSA code branches on it freely (ECDSA reuses the
/// constant-time ladder anyway).
///
/// STACK: routines use at most ~6 KiB of the caller's stack (RSA public op:
/// a 3.6 KiB frame under the PSS/PKCS#1 frames).
///
/// XMM: routines clobber xmm registers. Native procs are cooperative, so a
/// routine is never interrupted by a switch; a preempted ring-3 caller would
/// need its XMM state saved by the scheduler.
module Fsc.Asm.Crypto

open Fsc.Asm.CryptoAsm
open Fsc.Asm.CryptoHash
open Fsc.Asm.CryptoAes
open Fsc.Asm.CryptoChacha
open Fsc.Asm.CryptoEc

// ============================================================================
// Misc routines
// ============================================================================

/// crypto_cpu_features() -> FEAT_* mask from CPUID
let cpuFeatures (a: Asm) =
    a.push rbx
    a.xor32(r8, r8)
    // leaf 0: max leaf
    a.xor32(rax, rax); a.xor32(rcx, rcx); a.cpuid()
    a.mov(r9, rax)
    a.movi(rax, 1); a.xor32(rcx, rcx); a.cpuid()
    // r10 = ecx of leaf 1
    a.mov32(r10, rcx)
    let ssse3 = 1 <<< 9
    let sse41 = 1 <<< 19
    let aes = 1 <<< 25
    let pcl = 1 <<< 1
    let rdrnd = 1 <<< 30
    // SSSE3 required for every SIMD path
    let noSsse3 = a.L "nos"
    a.mov32(rax, r10); a.andi32(rax, ssse3); a.jcc(cE, noSsse3)
    a.mov32(rax, r10); a.andi32(rax, aes)
    let l1 = a.L "l"
    a.jcc(cE, l1); a.ori(r8, FEAT_AES); a.Label l1
    a.mov32(rax, r10); a.andi32(rax, pcl)
    let l2 = a.L "l"
    a.jcc(cE, l2); a.ori(r8, FEAT_PCLMUL); a.Label l2
    // leaf 7 (if present): SHA (ebx bit 29, needs SSE4.1), RDSEED (ebx bit 18)
    let no7 = a.L "no7"
    a.cmpi(r9, 7); a.jcc(cB, no7)
    a.movi(rax, 7); a.xor32(rcx, rcx); a.cpuid()
    a.mov32(r11, rbx)
    a.mov32(rax, r11); a.andi32(rax, 1 <<< 29)
    let l3 = a.L "l"
    a.jcc(cE, l3)
    a.mov32(rax, r10); a.andi32(rax, sse41); a.jcc(cE, l3)
    a.ori(r8, FEAT_SHA)
    a.Label l3
    a.mov32(rax, r11); a.andi32(rax, 1 <<< 18)
    let l4 = a.L "l"
    a.jcc(cE, l4); a.ori(r8, FEAT_RDSEED); a.Label l4
    a.Label no7
    a.Label noSsse3
    a.mov32(rax, r10); a.andi32(rax, rdrnd)
    let l5 = a.L "l"
    a.jcc(cE, l5); a.ori(r8, FEAT_RDRAND); a.Label l5
    a.mov(rax, r8)
    a.pop rbx
    a.ret()

/// crypto_ct_eq(a rdi, b rsi, len rdx) -> 1 if equal else 0. Constant time in the contents.
let ctEq (a: Asm) =
    a.xor32(rax, rax)
    a.xor32(rcx, rcx)
    let top = a.L "t"
    let done_ = a.L "d"
    a.Label top
    a.cmp(rcx, rdx); a.jcc(cAE, done_)
    a.ld8(r8, mx rdi rcx 1 0)
    a.ld8(r9, mx rsi rcx 1 0)
    a.xor32(r8, r9); a.or32(rax, r8)
    a.inc rcx
    a.jmp top
    a.Label done_
    // rax = (rax == 0) without a branch: (rax - 1) >> 63 for rax in [0,255]
    a.dec rax
    a.shr(rax, 63)
    a.ret()

/// crypto_rand_fill(out rdi, len rsi, useSeed rdx) -> 1 ok, 0 if the RNG failed
/// (RDRAND, or RDSEED when useSeed <> 0; 64 tries per word)
let randFill (a: Asm) =
    let fail = a.L "fail"
    let done_ = a.L "done"
    let top = a.L "top"
    a.Label top
    a.test(rsi, rsi); a.jcc(cE, done_)
    a.movi(rcx, 64)
    let retry = a.L "re"
    let got = a.L "got"
    let seed = a.L "seed"
    a.Label retry
    a.test(rdx, rdx); a.jcc(cNE, seed)
    a.rdrand rax; a.jcc(cB, got)
    let next = a.L "nx"
    a.jmp next
    a.Label seed
    a.rdseed rax; a.jcc(cB, got)
    a.Label next
    a.dec rcx; a.jcc(cNE, retry)
    a.jmp fail
    a.Label got
    // store min(8, len) bytes
    let store8 = a.L "s8"
    a.cmpi(rsi, 8); a.jcc(cAE, store8)
    let bl = a.L "bl"
    a.Label bl
    a.st8(m rdi 0, rax); a.shr(rax, 8); a.inc rdi; a.dec rsi; a.jcc(cNE, bl)
    a.jmp done_
    a.Label store8
    a.st(m rdi 0, rax); a.addi(rdi, 8); a.subi(rsi, 8)
    a.jmp top
    a.Label done_
    a.movi(rax, 1); a.ret()
    a.Label fail
    a.xor32(rax, rax); a.ret()

// ============================================================================
// Registry
// ============================================================================

/// (name, number of arguments, builder). Names starting with crypto_ are intrinsics.
let routines : (string * int * (Asm -> unit)) list = [
    // misc
    "crypto_cpu_features", 0, cpuFeatures
    "crypto_ct_eq", 3, ctEq
    "crypto_rand_fill", 3, randFill
    // hash block functions
    "sha1_blocks_soft", 3, sha1BlocksSoft
    "sha1_blocks_ni", 3, sha1BlocksNi
    "sha256_blocks_soft", 3, sha256BlocksSoft
    "sha256_blocks_ni", 3, sha256BlocksNi
    "sha512_blocks_soft", 3, sha512BlocksSoft
    "hash_compress", 4, hashCompress
    "hash_digest_len", 1, hashDigestLen
    "hash_init", 2, hashInit
    "hash_update", 4, hashUpdate
    "hash_final", 3, hashFinal
    "hmac_init", 5, hmacInit
    "hmac_update", 4, hmacUpdate
    "hmac_final", 3, hmacFinal
    // exported hash API
    "crypto_hash", 5, hashOneShot
    "crypto_hmac", 7, hmacOneShot
    "crypto_hkdf_extract", 7, hkdfExtract
    "crypto_hkdf_expand", 8, hkdfExpand
    "crypto_pbkdf2", 9, pbkdf2
    "crypto_wlan_prf", 9, wlanPrf
    "crypto_wlan_kdf", 10, wlanKdf
    // AES internals
    "aes_ct_round", 2, aesCtRound
    "aes_ct_last", 2, aesCtLast
    "aes_ct_invround", 2, aesCtInvRound
    "aes_ct_invmix", 1, aesCtInvMix
    "aes_ct_addkey", 2, aesCtAddKey
    "aes_ct_load4", 2, aesCtLoad4
    "aes_ct_store4", 2, aesCtStore4
    "aes_ct_ortho", 1, aesCtOrtho
    "aes_ct_sbox", 1, aesCtSbox
    "aes_ct_skey_round", 2, aesCtSkeyRound
    "aes_ct_subword", 1, aesCtSubword
    "aes_ni_blocks", 5, aesNiBlocks
    "aes_soft_blocks", 5, aesSoftBlocks
    "aes_blocks", 6, aesBlocks
    "aes_enc1", 4, aesEnc1
    "ghash_ni", 4, ghashNi
    "ghash_soft", 4, ghashSoft
    "ghash_blocks", 5, ghashBlocks
    "ghash_update", 5, ghashUpdate
    "gcm_core", 12, gcmCore
    "cbcmac_absorb", 5, cbcmacAbsorb
    "cbcmac_pad", 3, cbcmacPad
    "ccm_core", 12, ccmCore
    "xts_block", 6, xtsBlock
    "xts_core", 8, xtsCore
    // AES API
    "crypto_aes_init", 4, aesInit
    "crypto_aes_ecb_encrypt", 5, aesEcb 0
    "crypto_aes_ecb_decrypt", 5, aesEcb 1
    "crypto_aes_ctr", 6, aesCtr
    "crypto_aes_cbc_encrypt", 6, aesCbcEnc
    "crypto_aes_cbc_decrypt", 6, aesCbcDec
    "crypto_aes_gcm_encrypt", 11, gcmEntry 0
    "crypto_aes_gcm_decrypt", 11, gcmEntry 1
    "crypto_aes_ccm_encrypt", 11, ccmEntry 0
    "crypto_aes_ccm_decrypt", 11, ccmEntry 1
    "crypto_aes_xts_encrypt", 7, xtsEntry 0
    "crypto_aes_xts_decrypt", 7, xtsEntry 1
    "crypto_aes_cmac", 5, aesCmac
    "crypto_le_f4", 6, leF4
    "crypto_le_f5", 7, leF5
    "crypto_le_f6", 9, leF6
    "crypto_le_g2", 5, leG2
    "crypto_le_ah", 4, leAh
    "crypto_aes_keywrap", 5, aesKeyWrap
    "crypto_aes_keyunwrap", 5, aesKeyUnwrap
    // ChaCha20 / Poly1305
    "chacha_block", 2, chachaBlock
    "chacha_setup", 4, chachaSetup
    "chacha_xor", 4, chachaXor
    "poly_init", 2, polyInit
    "poly_blocks", 4, polyBlocks
    "poly_finish", 2, polyFinish
    "poly_update_pad", 3, polyUpdatePad
    "aead_core", 9, aeadCore
    "crypto_chacha20", 6, chacha20
    "crypto_poly1305", 4, poly1305
    "crypto_chacha20_poly1305_encrypt", 8, aeadEntry 0
    "crypto_chacha20_poly1305_decrypt", 8, aeadEntry 1
    // Montgomery engine + curves
    "mm_mul", 4, mmMul
    "mm_add", 4, mmAdd
    "mm_sub", 4, mmSub
    "mm_cswap", 4, mmCswap
    "mm_select", 4, mmSelect
    "mm_is_zero", 1, mmIsZero
    "mm_reduce", 3, mmReduce
    "mm_reduce_wide", 3, mmReduceWide
    "mm_pow", 5, mmPow
    "crypto_x25519", 3, x25519
    "crypto_x25519_base", 2, x25519Base
    "mm_lt", 2, mmLt
    "be32", 2, be32
    "p256_padd", 3, p256Padd
    "p256_ladder", 3, p256Ladder
    "p256_load", 2, p256Load
    "p256_store", 2, p256Store
    "crypto_p256_mul", 3, p256Mul
    "crypto_p256_base_mul", 2, p256BaseMul
    "crypto_p256_add", 3, p256Add
    "crypto_p256_y_from_x", 3, p256YFromX
    "crypto_p256_sswu", 2, p256Sswu
    "crypto_p256_neg", 2, p256Neg
    "crypto_p256_reduce", 4, p256Reduce
    "crypto_p256_scalar_add", 3, p256ScalarAdd
    "crypto_p256_scalar_check", 1, p256ScalarCheck
    "crypto_p256_ecdsa_verify", 4, p256EcdsaVerify
    "crypto_sae_pwe_hnp", 6, saePweHnp
    "crypto_sae_pt", 8, saePt
    "crypto_sae_pwe_h2e", 5, saePweH2e
    "ed_padd", 3, edPadd
    "ed_ladder", 3, edLadder
    "ed_encode", 2, edEncode
    "ed_decode", 2, edDecode
    "ed_scalar_from_hash", 2, edScalarFromHash
    "crypto_ed25519_pubkey", 3, edPubkey
    "crypto_ed25519_sign", 5, edSign
    "crypto_ed25519_verify", 5, edVerify
    "bn_mont_mul", 4, bnMontMul
    "bn_from_be", 4, bnFromBe
    "bn_to_be", 3, bnToBe
    "bn_lt", 3, bnLt
    "bn_dbl_mod", 2, bnDblMod
    "crypto_rsa_public", 6, rsaPublic
    "crypto_rsa_pkcs1_verify", 7, rsaPkcs1Verify
    "crypto_rsa_pss_verify", 10, rsaPssVerify
]

/// Public aliases for streaming internals (same code, crypto_ names)
let aliases : (string * string) list = [
    "crypto_hash_init", "hash_init"
    "crypto_hash_update", "hash_update"
    "crypto_hash_final", "hash_final"
    "crypto_hmac_init", "hmac_init"
    "crypto_hmac_update", "hmac_update"
    "crypto_hmac_final", "hmac_final"
]

let private table =
    let d = System.Collections.Generic.Dictionary<string, Asm -> unit>()
    for (n, _, b) in routines do d.[n] <- b
    for (al, target) in aliases do
        d.[al] <- (fun (a: Asm) -> a.jmpExt target)
    d

let isRoutine (name: string) = table.ContainsKey name

/// Assemble one routine: (code, [(pos of rel32, callee name)])
let assemble (name: string) : byte[] * (int * string) list =
    match table.TryGetValue name with
    | true, b ->
        let a = Asm(name)
        b a
        a.Finish()
    | _ -> failwithf "unknown crypto routine %s" name

let private cache = System.Collections.Generic.Dictionary<string, byte[] * (int * string) list>()

/// Assemble with memoisation (routines are pure functions of their name)
let assembleCached (name: string) =
    lock cache (fun () ->
        match cache.TryGetValue name with
        | true, r -> r
        | _ ->
            let r = assemble name
            cache.[name] <- r
            r)

/// Transitive closure of routine names reachable from `roots`, in a stable order.
let closure (roots: string seq) : string list =
    let seen = System.Collections.Generic.HashSet<string>()
    let order = ResizeArray<string>()
    let rec visit n =
        if seen.Add n then
            order.Add n
            let (_, calls) = assembleCached n
            for (_, c) in calls do visit c
    for r in roots do visit r
    List.ofSeq order

/// Link a set of routines into one blob (used by tests): returns code and name -> offset.
/// Each routine starts 64-byte aligned.
let linkAll (roots: string seq) : byte[] * Map<string, int> =
    let names = closure roots
    let buf = ResizeArray<byte>()
    let offs = System.Collections.Generic.Dictionary<string, int>()
    let parts = ResizeArray<string * int * byte[] * (int * string) list>()
    for n in names do
        while buf.Count % 64 <> 0 do buf.Add 0xCCuy
        let (code, calls) = assembleCached n
        offs.[n] <- buf.Count
        parts.Add((n, buf.Count, code, calls))
        buf.AddRange code
    let arr = buf.ToArray()
    for (_, off, _, calls) in parts do
        for (pos, callee) in calls do
            let field = off + pos
            let rel = offs.[callee] - (field + 4)
            System.Array.Copy(System.BitConverter.GetBytes(int32 rel), 0, arr, field, 4)
    (arr, offs |> Seq.map (fun kv -> kv.Key, kv.Value) |> Map.ofSeq)
