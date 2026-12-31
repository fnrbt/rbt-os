// rbt_prelude.fs: the intrinsic prelude for building the OS with rbt-compiler.
//
// Passed before the ordered os/files.txt inputs. Intrinsic signatures:
//   - every address is int64 (ptr*/mem*/obj_addr/struct_at/clflush/lidt/lgdt/xchg64/vmx and
//     svm regions/ctx save areas/closure pointers/crypto buffers);
//   - ptrRead8/16 return int, zero-extended; ptrRead32 returns int (the raw 32-bit pattern);
//     ptrRead64 returns int64; ptrWrite8/16/32 take int, ptrWrite64 takes int64;
//   - 64-bit machine words are int64: rdtsc, CR0/3/4, MSR values, VMCS values, ctx words,
//     xchg64, raw call arguments and results;
//   - ports, port values, counts, lengths, flags, selectors, MSR/VMCS field numbers and cpuid
//     are int.
// A CompilerIntrinsic stub is never compiled: a call to it is the builtin it names, from
// an installed language pack (rbt: machine-x64, native-host, crypto-x64).
// RawOverlayAttribute is declared in os/addr.fs (both compilers read that one).
[<AutoOpen>]
module Prelude

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()
type BitsAttribute(n: int) =
    inherit System.Attribute()
/// The compiler rejects any heap allocation in this function or anything it calls
type NoAllocAttribute() =
    inherit System.Attribute()
let registerCleaner (_obj: 'a) (_callback: unit -> unit) : unit = ()
let cleanerCount () : int = 0
let cleanerCap () : int = 0
/// Move the cleaner table to a bigger caller-owned buffer (16 bytes/entry);
/// returns the old buffer (to free), or 0 if newCap < cleanerCount().
let cleanerTableGrow (_newBase: int64) (_newCap: int) : int64 = 0L
[<CompilerIntrinsic("obj_addr")>]
let objAddr (_x: 'a) : int64 = 0L
[<CompilerIntrinsic("ptr_read64")>]
let ptrRead64 (addr: int64) : int64 = 0L
[<CompilerIntrinsic("ptr_write64")>]
let ptrWrite64 (addr: int64) (value: int64) : unit = ()
[<CompilerIntrinsic("ptr_read8")>]
let ptrRead8 (addr: int64) : int = 0
[<CompilerIntrinsic("ptr_write8")>]
let ptrWrite8 (addr: int64) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read16")>]
let ptrRead16 (addr: int64) : int = 0
[<CompilerIntrinsic("ptr_write16")>]
let ptrWrite16 (addr: int64) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read32")>]
let ptrRead32 (addr: int64) : int = 0
[<CompilerIntrinsic("ptr_read32_off")>]
let ptrRead32Off (baseAddr: int64) (offset: int) : int = 0
[<CompilerIntrinsic("ptr_read32_idx")>]
let ptrRead32Idx (baseAddr: int64) (offset: int) (index: int) (scale: int) : int = 0
[<CompilerIntrinsic("ptr_write32")>]
let ptrWrite32 (addr: int64) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_write32_off")>]
let ptrWrite32Off (baseAddr: int64) (offset: int) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_write32_idx")>]
let ptrWrite32Idx (baseAddr: int64) (offset: int) (index: int) (scale: int) (value: int) : unit = ()
/// Bytes per heap-object slot on the target arch (8 on x64, 4 on x86). Lets the
/// shared copying collector stride objects correctly for either word size.
[<CompilerIntrinsic("gc_slot_bytes")>]
let gcSlotBytes () : int = 8
#if !ARM64
[<CompilerIntrinsic("port_in8")>]
let portIn8 (port: int) : int = 0
[<CompilerIntrinsic("port_out8")>]
let portOut8 (port: int) (value: int) : unit = ()
[<CompilerIntrinsic("port_in16")>]
let portIn16 (port: int) : int = 0
[<CompilerIntrinsic("port_out16")>]
let portOut16 (port: int) (value: int) : unit = ()
[<CompilerIntrinsic("port_in32")>]
let portIn32 (port: int) : int = 0
[<CompilerIntrinsic("port_out32")>]
let portOut32 (port: int) (value: int) : unit = ()
[<CompilerIntrinsic("cpu_hlt")>]
let cpuHlt () : unit = ()
[<CompilerIntrinsic("cpu_sti")>]
let cpuSti () : unit = ()
[<CompilerIntrinsic("cpu_cli")>]
let cpuCli () : unit = ()
#else
let portIn8 (_port: int) : int = 0
let portOut8 (_port: int) (_value: int) : unit = ()
let portIn16 (_port: int) : int = 0
let portOut16 (_port: int) (_value: int) : unit = ()
let portIn32 (_port: int) : int = 0
let portOut32 (_port: int) (_value: int) : unit = ()
let cpuHlt () : unit = ()
let cpuSti () : unit = ()
let cpuCli () : unit = ()
#endif
[<CompilerIntrinsic("cpu_pause")>]
let cpuPause () : unit = ()
[<CompilerIntrinsic("cpu_mfence")>]
let cpuMfence () : unit = ()
#if !ARM64
[<CompilerIntrinsic("cpu_sfence")>]
let cpuSfence () : unit = ()
[<CompilerIntrinsic("cpu_wbinvd")>]
let cpuWbinvd () : unit = ()
[<CompilerIntrinsic("cpu_clflush")>]
let cpuClflush (addr: int64) : unit = ()
[<CompilerIntrinsic("cpu_clflushopt")>]
let cpuClflushopt (addr: int64) : unit = ()
[<CompilerIntrinsic("cpu_rdtsc")>]
let cpuRdtsc () : int64 = 0L
[<CompilerIntrinsic("cpu_read_rsp")>]
let cpuReadRsp () : int64 = 0L
[<CompilerIntrinsic("cpu_lidt")>]
let cpuLidt (addr: int64) : unit = ()
[<CompilerIntrinsic("cpu_lgdt")>]
let cpuLgdt (addr: int64) : unit = ()
[<CompilerIntrinsic("cpu_ltr")>]
let cpuLtr (selector: int) : unit = ()
[<CompilerIntrinsic("cpu_swapgs")>]
let cpuSwapgs () : unit = ()
#else
let cpuSfence () : unit = cpuMfence ()
let cpuWbinvd () : unit = ()
let cpuClflush (_addr: int64) : unit = ()
let cpuClflushopt (_addr: int64) : unit = ()
let cpuRdtsc () : int64 = 0L
let cpuReadRsp () : int64 = 0L
let cpuLidt (_addr: int64) : unit = ()
let cpuLgdt (_addr: int64) : unit = ()
let cpuLtr (_selector: int) : unit = ()
let cpuSwapgs () : unit = ()
#endif
[<CompilerIntrinsic("process_switch")>]
let processSwitch (saveArea: int64) (loadArea: int64) (newCtx: int64) : unit = ()
[<CompilerIntrinsic("ctx_self_addr")>]
let ctxSelfAddr () : int64 = 0L
[<CompilerIntrinsic("ctx_read64")>]
let ctxRead64 (offset: int) : int64 = 0L
[<CompilerIntrinsic("ctx_write64")>]
let ctxWrite64 (offset: int) (value: int64) : unit = ()
[<CompilerIntrinsic("reload_alloc_ptr")>]
let reloadAllocPtr () : unit = ()
/// Copy nWords pointer-width words from src to dst (rep movsq / movsd).
[<CompilerIntrinsic("mem_copy_words")>]
let memCopyWords (dst: int64) (src: int64) (nWords: int) : unit = ()
[<CompilerIntrinsic("copy_packed")>]
let copyPackedBytes (src: byte[]) (offset: int64) (dst: int64) (count: int) : unit = ()
[<CompilerIntrinsic("copy_packed")>]
let copyPackedPixels (src: uint32[]) (offset: int64) (dst: int64) (count: int) : unit = ()
[<CompilerIntrinsic("mem_fill32")>]
let memFill32 (dst: int64) (value: int) (count: int) : unit = ()
[<CompilerIntrinsic("cpu_or64")>]
let cpuOr64 (dst: int64) (mask: int64) : unit = ()
// Raw-pointer calls. Contract (x64): closurePtr points at a closure-shaped
// block whose word at +8 is the code address. On entry RDI = closurePtr and,
// for the 1-arg forms, RSI = arg; R14 = context. All allocatable registers
// are treated as clobbered (spilled around the call); the alloc pointer is
// synced to the context before and reloaded after.
//   callClosure0 ptr     : result is ALWAYS 0 (unit). RAX is deliberately
//                          zeroed after the call, so the callee's RAX is lost.
//   callRaw0 ptr         : same call, result = the callee's RAX.
//   callClosure1 ptr arg : result = the callee's RAX (guaranteed).
//   callRaw1 ptr arg     : alias of callClosure1, for symmetry with callRaw0.
[<CompilerIntrinsic("call_closure0")>]
let callClosure0 (closurePtr: int64) : int = 0
[<CompilerIntrinsic("call_raw0")>]
let callRaw0 (closurePtr: int64) : int64 = 0L
[<CompilerIntrinsic("call_closure1")>]
let callClosure1 (closurePtr: int64) (arg: int64) : int64 = 0L
[<CompilerIntrinsic("call_closure1")>]
let callRaw1 (closurePtr: int64) (arg: int64) : int64 = 0L
#if !ARM64
/// UD2 (invalid-opcode trap). The GC uses this on heap exhaustion.
[<CompilerIntrinsic("cpu_ud2")>]
let cpuUd2 () : unit = ()
[<CompilerIntrinsic("cpu_read_cs")>]
let cpuReadCS () : int = 0
#else
let cpuUd2 () : unit = ()
let cpuReadCS () : int = 0
#endif
[<CompilerIntrinsic("cpu_xchg64")>]
let cpuXchg64 (addr: int64) (value: int64) : int64 = 0L
#if !ARM64
[<CompilerIntrinsic("cpu_read_cr3")>]
let cpuReadCr3 () : int64 = 0L
[<CompilerIntrinsic("cpu_write_cr3")>]
let cpuWriteCr3 (v: int64) : unit = ()
[<CompilerIntrinsic("cpu_read_cr0")>]
let cpuReadCr0 () : int64 = 0L
[<CompilerIntrinsic("cpu_write_cr0")>]
let cpuWriteCr0 (v: int64) : unit = ()
[<CompilerIntrinsic("cpu_read_cr4")>]
let cpuReadCr4 () : int64 = 0L
[<CompilerIntrinsic("cpu_write_cr4")>]
let cpuWriteCr4 (v: int64) : unit = ()
[<CompilerIntrinsic("cpu_read_msr")>]
let cpuReadMsr (msr: int) : int64 = 0L
[<CompilerIntrinsic("cpu_write_msr")>]
let cpuWriteMsr (msr: int) (v: int64) : unit = ()
[<CompilerIntrinsic("cpu_read_msr")>]
let cpuRdmsr (msr: int) : int64 = 0L
[<CompilerIntrinsic("cpu_write_msr")>]
let cpuWrmsr (msr: int) (v: int64) : unit = ()
[<CompilerIntrinsic("cpu_cpuid")>]
let cpuCpuid (leaf: int) : int = 0
[<CompilerIntrinsic("cpu_vmxon")>]
let cpuVmxon (addr: int64) : int = 0
[<CompilerIntrinsic("cpu_vmptrld")>]
let cpuVmptrld (addr: int64) : int = 0
[<CompilerIntrinsic("cpu_vmclear")>]
let cpuVmclear (addr: int64) : int = 0
[<CompilerIntrinsic("cpu_vmwrite")>]
let cpuVmwrite (field: int) (value: int64) : int = 0
[<CompilerIntrinsic("cpu_vmread")>]
let cpuVmread (field: int) : int64 = 0L
[<CompilerIntrinsic("cpu_vmlaunch")>]
let cpuVmlaunch () : int = 0
[<CompilerIntrinsic("cpu_vmresume")>]
let cpuVmresume () : int = 0
[<CompilerIntrinsic("cpu_invept")>]
let cpuInvept (type_: int) (desc: int64) : int = 0
[<CompilerIntrinsic("cpu_vmrun")>]
let cpuVmrun (vmcbAddr: int64) : unit = ()
[<CompilerIntrinsic("cpu_vmrun_regs")>]
let cpuVmrunRegs (vmcbAddr: int64) (saveArea: int64) : unit = ()
[<CompilerIntrinsic("cpu_vmload")>]
let cpuVmload (vmcbAddr: int64) : unit = ()
[<CompilerIntrinsic("cpu_vmsave")>]
let cpuVmsave (vmcbAddr: int64) : unit = ()
[<CompilerIntrinsic("cpu_clgi")>]
let cpuClgi () : unit = ()
[<CompilerIntrinsic("cpu_stgi")>]
let cpuStgi () : unit = ()
#else
let cpuReadCr3 () : int64 = 0L
let cpuWriteCr3 (_v: int64) : unit = ()
let cpuReadCr0 () : int64 = 0L
let cpuWriteCr0 (_v: int64) : unit = ()
let cpuReadCr4 () : int64 = 0L
let cpuWriteCr4 (_v: int64) : unit = ()
let cpuReadMsr (_msr: int) : int64 = 0L
let cpuWriteMsr (_msr: int) (_v: int64) : unit = ()
let cpuRdmsr (_msr: int) : int64 = 0L
let cpuWrmsr (_msr: int) (_v: int64) : unit = ()
let cpuCpuid (_leaf: int) : int = 0
let cpuVmxon (_addr: int64) : int = 0
let cpuVmptrld (_addr: int64) : int = 0
let cpuVmclear (_addr: int64) : int = 0
let cpuVmwrite (_field: int) (_value: int64) : int = 0
let cpuVmread (_field: int) : int64 = 0L
let cpuVmlaunch () : int = 0
let cpuVmresume () : int = 0
let cpuInvept (_type_: int) (_desc: int64) : int = 0
let cpuVmrun (_vmcbAddr: int64) : unit = ()
let cpuVmrunRegs (_vmcbAddr: int64) (_saveArea: int64) : unit = ()
let cpuVmload (_vmcbAddr: int64) : unit = ()
let cpuVmsave (_vmcbAddr: int64) : unit = ()
let cpuClgi () : unit = ()
let cpuStgi () : unit = ()
#endif
[<CompilerIntrinsic("struct_at")>]
let structAt<'T> (addr: int64) : 'T = Unchecked.defaultof<'T>
/// Type id carried in the header of every object of record type 'T
[<CompilerIntrinsic("type_id_of")>]
let typeIdOf<'T> () : int = 0
/// Byte span of a layout record (end of its last field or bitfield container,
/// no tail padding): a compile-time constant.
[<CompilerIntrinsic("overlay_size_of")>]
let overlaySizeOf<'T> () : int = 0

// Crypto intrinsics (Crypto*.fs). Pointer + length API over caller memory
// (bufs / stack); `feat` = cryptoCpuFeatures () mask (1 AES-NI, 2 PCLMULQDQ,
// 4 SHA-NI, 8 RDRAND, 16 RDSEED), or less to force the software paths.
// Hash algs: 1 SHA-1, 2 SHA-224, 3 SHA-256, 4 SHA-384, 5 SHA-512.
// Context sizes: hash 224, hmac 448, aes 1472 bytes. x86-64 only.
#if !ARM64
[<CompilerIntrinsic("crypto_cpu_features")>]
let cryptoCpuFeatures () : int = 0
[<CompilerIntrinsic("crypto_ct_eq")>]
let cryptoCtEq (a: int64) (b: int64) (len: int) : int = 0
[<CompilerIntrinsic("crypto_rand_fill")>]
let cryptoRandFill (out: int64) (len: int) (useSeed: int) : int = 0
[<CompilerIntrinsic("crypto_hash")>]
let cryptoHash (alg: int) (out: int64) (data: int64) (len: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_hash_init")>]
let cryptoHashInit (ctx: int64) (alg: int) : int = 0
[<CompilerIntrinsic("crypto_hash_update")>]
let cryptoHashUpdate (ctx: int64) (data: int64) (len: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_hash_final")>]
let cryptoHashFinal (ctx: int64) (out: int64) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_hmac")>]
let cryptoHmac (alg: int) (out: int64) (key: int64) (keyLen: int) (msg: int64) (msgLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_hmac_init")>]
let cryptoHmacInit (ctx: int64) (alg: int) (key: int64) (keyLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_hmac_update")>]
let cryptoHmacUpdate (ctx: int64) (data: int64) (len: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_hmac_final")>]
let cryptoHmacFinal (ctx: int64) (out: int64) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_hkdf_extract")>]
let cryptoHkdfExtract (alg: int) (prk: int64) (salt: int64) (saltLen: int) (ikm: int64) (ikmLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_hkdf_expand")>]
let cryptoHkdfExpand (alg: int) (okm: int64) (okmLen: int) (prk: int64) (prkLen: int) (info: int64) (infoLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_pbkdf2")>]
let cryptoPbkdf2 (alg: int) (out: int64) (outLen: int) (pass: int64) (passLen: int) (salt: int64) (saltLen: int) (iters: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_wlan_prf")>]
let cryptoWlanPrf (out: int64) (outLen: int) (key: int64) (keyLen: int) (label: int64) (labelLen: int) (data: int64) (dataLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_wlan_kdf")>]
let cryptoWlanKdf (alg: int) (out: int64) (outBits: int) (key: int64) (keyLen: int) (label: int64) (labelLen: int) (context: int64) (contextLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_init")>]
let cryptoAesInit (ctx: int64) (key: int64) (keyLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_ecb_encrypt")>]
let cryptoAesEcbEncrypt (ctx: int64) (inp: int64) (out: int64) (nblocks: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_ecb_decrypt")>]
let cryptoAesEcbDecrypt (ctx: int64) (inp: int64) (out: int64) (nblocks: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_ctr")>]
let cryptoAesCtr (ctx: int64) (ctr: int64) (inp: int64) (out: int64) (len: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_cbc_encrypt")>]
let cryptoAesCbcEncrypt (ctx: int64) (iv: int64) (inp: int64) (out: int64) (nblocks: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_cbc_decrypt")>]
let cryptoAesCbcDecrypt (ctx: int64) (iv: int64) (inp: int64) (out: int64) (nblocks: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_gcm_encrypt")>]
let cryptoAesGcmEncrypt (ctx: int64) (iv: int64) (ivLen: int) (aad: int64) (aadLen: int) (inp: int64) (out: int64) (len: int) (tag: int64) (tagLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_gcm_decrypt")>]
let cryptoAesGcmDecrypt (ctx: int64) (iv: int64) (ivLen: int) (aad: int64) (aadLen: int) (inp: int64) (out: int64) (len: int) (tag: int64) (tagLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_ccm_encrypt")>]
let cryptoAesCcmEncrypt (ctx: int64) (nonce: int64) (nonceLen: int) (aad: int64) (aadLen: int) (inp: int64) (out: int64) (len: int) (tag: int64) (tagLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_ccm_decrypt")>]
let cryptoAesCcmDecrypt (ctx: int64) (nonce: int64) (nonceLen: int) (aad: int64) (aadLen: int) (inp: int64) (out: int64) (len: int) (tag: int64) (tagLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_xts_encrypt")>]
let cryptoAesXtsEncrypt (ctx1: int64) (ctx2: int64) (tweak: int64) (inp: int64) (out: int64) (len: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_xts_decrypt")>]
let cryptoAesXtsDecrypt (ctx1: int64) (ctx2: int64) (tweak: int64) (inp: int64) (out: int64) (len: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_cmac")>]
let cryptoAesCmac (ctx: int64) (out: int64) (msg: int64) (len: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_keywrap")>]
let cryptoAesKeyWrap (ctx: int64) (out: int64) (inp: int64) (inLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_keyunwrap")>]
let cryptoAesKeyUnwrap (ctx: int64) (out: int64) (inp: int64) (inLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_chacha20")>]
let cryptoChacha20 (key: int64) (nonce: int64) (counter: int) (inp: int64) (out: int64) (len: int) : int = 0
[<CompilerIntrinsic("crypto_poly1305")>]
let cryptoPoly1305 (tag: int64) (key: int64) (msg: int64) (len: int) : int = 0
[<CompilerIntrinsic("crypto_chacha20_poly1305_encrypt")>]
let cryptoChacha20Poly1305Encrypt (key: int64) (nonce: int64) (aad: int64) (aadLen: int) (inp: int64) (out: int64) (len: int) (tag: int64) : int = 0
[<CompilerIntrinsic("crypto_chacha20_poly1305_decrypt")>]
let cryptoChacha20Poly1305Decrypt (key: int64) (nonce: int64) (aad: int64) (aadLen: int) (inp: int64) (out: int64) (len: int) (tag: int64) : int = 0
[<CompilerIntrinsic("crypto_x25519")>]
let cryptoX25519 (out: int64) (scalar: int64) (u: int64) : int = 0
[<CompilerIntrinsic("crypto_x25519_base")>]
let cryptoX25519Base (out: int64) (scalar: int64) : int = 0
[<CompilerIntrinsic("crypto_p256_mul")>]
let cryptoP256Mul (out: int64) (scalar: int64) (point: int64) : int = 0
[<CompilerIntrinsic("crypto_p256_base_mul")>]
let cryptoP256BaseMul (out: int64) (scalar: int64) : int = 0
[<CompilerIntrinsic("crypto_p256_add")>]
let cryptoP256Add (out: int64) (p: int64) (q: int64) : int = 0
[<CompilerIntrinsic("crypto_p256_neg")>]
let cryptoP256Neg (out: int64) (p: int64) : int = 0
[<CompilerIntrinsic("crypto_p256_y_from_x")>]
let cryptoP256YFromX (out: int64) (x: int64) (parity: int) : int = 0
[<CompilerIntrinsic("crypto_p256_sswu")>]
let cryptoP256Sswu (out: int64) (u: int64) : int = 0
[<CompilerIntrinsic("crypto_p256_reduce")>]
let cryptoP256Reduce (out: int64) (inp: int64) (inLen: int) (which: int) : int = 0
[<CompilerIntrinsic("crypto_p256_scalar_add")>]
let cryptoP256ScalarAdd (out: int64) (a: int64) (b: int64) : int = 0
[<CompilerIntrinsic("crypto_p256_scalar_check")>]
let cryptoP256ScalarCheck (s: int64) : int = 0
[<CompilerIntrinsic("crypto_le_f4")>]
let cryptoLeF4 (out: int64) (u: int64) (v: int64) (x: int64) (z: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_le_f5")>]
let cryptoLeF5 (out: int64) (w: int64) (n1: int64) (n2: int64) (a1: int64) (a2: int64) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_le_f6")>]
let cryptoLeF6 (out: int64) (w: int64) (n1: int64) (n2: int64) (r: int64) (iocap: int64) (a1: int64) (a2: int64) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_le_g2")>]
let cryptoLeG2 (u: int64) (v: int64) (x: int64) (y: int64) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_le_ah")>]
let cryptoLeAh (out: int64) (irk: int64) (r: int64) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_p256_ecdsa_verify")>]
let cryptoP256EcdsaVerify (sigIn: int64) (pub: int64) (hash: int64) (hashLen: int) : int = 0
[<CompilerIntrinsic("crypto_rsa_public")>]
let cryptoRsaPublic (out: int64) (inp: int64) (inLen: int) (n: int64) (nLen: int) (e: int) : int = 0
[<CompilerIntrinsic("crypto_rsa_pkcs1_verify")>]
let cryptoRsaPkcs1Verify (sigIn: int64) (sigLen: int) (n: int64) (nLen: int) (e: int) (hash: int64) (hashAlg: int) : int = 0
[<CompilerIntrinsic("crypto_rsa_pss_verify")>]
let cryptoRsaPssVerify (sigIn: int64) (sigLen: int) (n: int64) (nLen: int) (e: int) (mHash: int64) (hashAlg: int) (mgfAlg: int) (sLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_sae_pwe_hnp")>]
let cryptoSaePweHnp (out: int64) (pw: int64) (pwLen: int) (addr1: int64) (addr2: int64) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_sae_pt")>]
let cryptoSaePt (out: int64) (ssid: int64) (ssidLen: int) (pw: int64) (pwLen: int) (pwid: int64) (pwidLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_sae_pwe_h2e")>]
let cryptoSaePweH2e (out: int64) (pt: int64) (addr1: int64) (addr2: int64) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_ed25519_pubkey")>]
let cryptoEd25519Pubkey (pub: int64) (sk: int64) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_ed25519_sign")>]
let cryptoEd25519Sign (sigOut: int64) (sk: int64) (msg: int64) (len: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_ed25519_verify")>]
let cryptoEd25519Verify (sigIn: int64) (pub: int64) (msg: int64) (len: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_p256_ecdsa_sign")>]
let cryptoP256EcdsaSign (sigOut: int64) (scalar: int64) (digest: int64) (digestLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_p384_scalar_check")>]
let cryptoP384ScalarCheck (s: int64) : int = 0
[<CompilerIntrinsic("crypto_p384_base_mul")>]
let cryptoP384BaseMul (out: int64) (scalar: int64) : int = 0
[<CompilerIntrinsic("crypto_p384_mul")>]
let cryptoP384Mul (out: int64) (scalar: int64) (point: int64) : int = 0
[<CompilerIntrinsic("crypto_p384_ecdsa_verify")>]
let cryptoP384EcdsaVerify (sigIn: int64) (pub: int64) (hash: int64) (hashLen: int) : int = 0
[<CompilerIntrinsic("crypto_p384_ecdsa_sign")>]
let cryptoP384EcdsaSign (sigOut: int64) (scalar: int64) (digest: int64) (digestLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_p521_scalar_check")>]
let cryptoP521ScalarCheck (s: int64) : int = 0
[<CompilerIntrinsic("crypto_p521_base_mul")>]
let cryptoP521BaseMul (out: int64) (scalar: int64) : int = 0
[<CompilerIntrinsic("crypto_p521_mul")>]
let cryptoP521Mul (out: int64) (scalar: int64) (point: int64) : int = 0
[<CompilerIntrinsic("crypto_p521_ecdsa_verify")>]
let cryptoP521EcdsaVerify (sigIn: int64) (pub: int64) (hash: int64) (hashLen: int) : int = 0
[<CompilerIntrinsic("crypto_p521_ecdsa_sign")>]
let cryptoP521EcdsaSign (sigOut: int64) (scalar: int64) (digest: int64) (digestLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_rsa_private_crt")>]
let cryptoRsaPrivateCrt (out: int64) (inp: int64) (nLen: int) (crtKey: int64) : int = 0
[<CompilerIntrinsic("crypto_rsa_pkcs1_sign")>]
let cryptoRsaPkcs1Sign (sigOut: int64) (nLen: int) (crtKey: int64) (digest: int64) (hashAlg: int) : int = 0
[<CompilerIntrinsic("crypto_rsa_pss_sign")>]
let cryptoRsaPssSign (sigOut: int64) (nLen: int) (crtKey: int64) (mHash: int64) (hashAlg: int) (salt: int64) (saltLen: int) (feat: int) : int = 0
#else
let cryptoCpuFeatures () : int = 0
let cryptoCtEq (a: int64) (b: int64) (len: int) : int =
    let mutable diff = 0
    let mutable i = 0
    while i < len do
        diff <- diff ||| (ptrRead8 (a + int64 i) ^^^ ptrRead8 (b + int64 i))
        i <- i + 1
    if diff = 0 then 1 else 0
let cryptoRandFill (out: int64) (len: int) (_useSeed: int) : int =
    let mutable i = 0
    let mutable s = 0x9E3779B97F4A7C15L ^^^ (int64 len * 0xBF58476D1CE4E5B9L)
    while i < len do
        s <- s * 6364136223846793005L + 1442695040888963407L
        ptrWrite8 (out + int64 i) (int ((s >>> 24) &&& 0xFFL))
        i <- i + 1
    len
let cryptoHash (_alg: int) (_out: int64) (_data: int64) (_len: int) (_feat: int) : int = 0
let cryptoHashInit (_ctx: int64) (_alg: int) : int = 0
let cryptoHashUpdate (_ctx: int64) (_data: int64) (_len: int) (_feat: int) : int = 0
let cryptoHashFinal (_ctx: int64) (_out: int64) (_feat: int) : int = 0
let cryptoHmac (_alg: int) (_out: int64) (_key: int64) (_keyLen: int) (_msg: int64) (_msgLen: int) (_feat: int) : int = 0
let cryptoHmacInit (_ctx: int64) (_alg: int) (_key: int64) (_keyLen: int) (_feat: int) : int = 0
let cryptoHmacUpdate (_ctx: int64) (_data: int64) (_len: int) (_feat: int) : int = 0
let cryptoHmacFinal (_ctx: int64) (_out: int64) (_feat: int) : int = 0
let cryptoHkdfExtract (_alg: int) (_prk: int64) (_salt: int64) (_saltLen: int) (_ikm: int64) (_ikmLen: int) (_feat: int) : int = 0
let cryptoHkdfExpand (_alg: int) (_okm: int64) (_okmLen: int) (_prk: int64) (_prkLen: int) (_info: int64) (_infoLen: int) (_feat: int) : int = 0
let cryptoPbkdf2 (_alg: int) (_out: int64) (_outLen: int) (_pass: int64) (_passLen: int) (_salt: int64) (_saltLen: int) (_iters: int) (_feat: int) : int = 0
let cryptoWlanPrf (_out: int64) (_outLen: int) (_key: int64) (_keyLen: int) (_label: int64) (_labelLen: int) (_data: int64) (_dataLen: int) (_feat: int) : int = 0
let cryptoWlanKdf (_alg: int) (_out: int64) (_outBits: int) (_key: int64) (_keyLen: int) (_label: int64) (_labelLen: int) (_context: int64) (_contextLen: int) (_feat: int) : int = 0
let cryptoAesInit (_ctx: int64) (_key: int64) (_keyLen: int) (_feat: int) : int = 0
let cryptoAesEcbEncrypt (_ctx: int64) (_inp: int64) (_out: int64) (_nblocks: int) (_feat: int) : int = 0
let cryptoAesEcbDecrypt (_ctx: int64) (_inp: int64) (_out: int64) (_nblocks: int) (_feat: int) : int = 0
let cryptoAesCtr (_ctx: int64) (_ctr: int64) (_inp: int64) (_out: int64) (_len: int) (_feat: int) : int = 0
let cryptoAesCbcEncrypt (_ctx: int64) (_iv: int64) (_inp: int64) (_out: int64) (_nblocks: int) (_feat: int) : int = 0
let cryptoAesCbcDecrypt (_ctx: int64) (_iv: int64) (_inp: int64) (_out: int64) (_nblocks: int) (_feat: int) : int = 0
let cryptoAesGcmEncrypt (_ctx: int64) (_iv: int64) (_ivLen: int) (_aad: int64) (_aadLen: int) (_inp: int64) (_out: int64) (_len: int) (_tag: int64) (_tagLen: int) (_feat: int) : int = 0
let cryptoAesGcmDecrypt (_ctx: int64) (_iv: int64) (_ivLen: int) (_aad: int64) (_aadLen: int) (_inp: int64) (_out: int64) (_len: int) (_tag: int64) (_tagLen: int) (_feat: int) : int = 0
let cryptoAesCcmEncrypt (_ctx: int64) (_nonce: int64) (_nonceLen: int) (_aad: int64) (_aadLen: int) (_inp: int64) (_out: int64) (_len: int) (_tag: int64) (_tagLen: int) (_feat: int) : int = 0
let cryptoAesCcmDecrypt (_ctx: int64) (_nonce: int64) (_nonceLen: int) (_aad: int64) (_aadLen: int) (_inp: int64) (_out: int64) (_len: int) (_tag: int64) (_tagLen: int) (_feat: int) : int = 0
let cryptoAesXtsEncrypt (_ctx1: int64) (_ctx2: int64) (_tweak: int64) (_inp: int64) (_out: int64) (_len: int) (_feat: int) : int = 0
let cryptoAesXtsDecrypt (_ctx1: int64) (_ctx2: int64) (_tweak: int64) (_inp: int64) (_out: int64) (_len: int) (_feat: int) : int = 0
let cryptoAesCmac (_ctx: int64) (_out: int64) (_msg: int64) (_len: int) (_feat: int) : int = 0
let cryptoAesKeyWrap (_ctx: int64) (_out: int64) (_inp: int64) (_inLen: int) (_feat: int) : int = 0
let cryptoAesKeyUnwrap (_ctx: int64) (_out: int64) (_inp: int64) (_inLen: int) (_feat: int) : int = 0
let cryptoChacha20 (_key: int64) (_nonce: int64) (_counter: int) (_inp: int64) (_out: int64) (_len: int) : int = 0
let cryptoPoly1305 (_tag: int64) (_key: int64) (_msg: int64) (_len: int) : int = 0
let cryptoChacha20Poly1305Encrypt (_key: int64) (_nonce: int64) (_aad: int64) (_aadLen: int) (_inp: int64) (_out: int64) (_len: int) (_tag: int64) : int = 0
let cryptoChacha20Poly1305Decrypt (_key: int64) (_nonce: int64) (_aad: int64) (_aadLen: int) (_inp: int64) (_out: int64) (_len: int) (_tag: int64) : int = 0
let cryptoX25519 (_out: int64) (_scalar: int64) (_u: int64) : int = 0
let cryptoX25519Base (_out: int64) (_scalar: int64) : int = 0
let cryptoP256Mul (_out: int64) (_scalar: int64) (_point: int64) : int = 0
let cryptoP256BaseMul (_out: int64) (_scalar: int64) : int = 0
let cryptoP256Add (_out: int64) (_p: int64) (_q: int64) : int = 0
let cryptoP256Neg (_out: int64) (_p: int64) : int = 0
let cryptoP256YFromX (_out: int64) (_x: int64) (_parity: int) : int = 0
let cryptoP256Sswu (_out: int64) (_u: int64) : int = 0
let cryptoP256Reduce (_out: int64) (_inp: int64) (_inLen: int) (_which: int) : int = 0
let cryptoP256ScalarAdd (_out: int64) (_a: int64) (_b: int64) : int = 0
let cryptoP256ScalarCheck (_s: int64) : int = 0
let cryptoLeF4 (_out: int64) (_u: int64) (_v: int64) (_x: int64) (_z: int) (_feat: int) : int = 0
let cryptoLeF5 (_out: int64) (_w: int64) (_n1: int64) (_n2: int64) (_a1: int64) (_a2: int64) (_feat: int) : int = 0
let cryptoLeF6 (_out: int64) (_w: int64) (_n1: int64) (_n2: int64) (_r: int64) (_iocap: int64) (_a1: int64) (_a2: int64) (_feat: int) : int = 0
let cryptoLeG2 (_u: int64) (_v: int64) (_x: int64) (_y: int64) (_feat: int) : int = 0
let cryptoLeAh (_out: int64) (_irk: int64) (_r: int64) (_feat: int) : int = 0
let cryptoP256EcdsaVerify (_sigIn: int64) (_pub: int64) (_hash: int64) (_hashLen: int) : int = 0
let cryptoRsaPublic (_out: int64) (_inp: int64) (_inLen: int) (_n: int64) (_nLen: int) (_e: int) : int = 0
let cryptoRsaPkcs1Verify (_sigIn: int64) (_sigLen: int) (_n: int64) (_nLen: int) (_e: int) (_hash: int64) (_hashAlg: int) : int = 0
let cryptoRsaPssVerify (_sigIn: int64) (_sigLen: int) (_n: int64) (_nLen: int) (_e: int) (_mHash: int64) (_hashAlg: int) (_mgfAlg: int) (_sLen: int) (_feat: int) : int = 0
let cryptoSaePweHnp (_out: int64) (_pw: int64) (_pwLen: int) (_addr1: int64) (_addr2: int64) (_feat: int) : int = 0
let cryptoSaePt (_out: int64) (_ssid: int64) (_ssidLen: int) (_pw: int64) (_pwLen: int) (_pwid: int64) (_pwidLen: int) (_feat: int) : int = 0
let cryptoSaePweH2e (_out: int64) (_pt: int64) (_addr1: int64) (_addr2: int64) (_feat: int) : int = 0
let cryptoEd25519Pubkey (_pub: int64) (_sk: int64) (_feat: int) : int = 0
let cryptoEd25519Sign (_sigOut: int64) (_sk: int64) (_msg: int64) (_len: int) (_feat: int) : int = 0
let cryptoEd25519Verify (_sigIn: int64) (_pub: int64) (_msg: int64) (_len: int) (_feat: int) : int = 0
let cryptoP256EcdsaSign (_sigOut: int64) (_scalar: int64) (_digest: int64) (_digestLen: int) (_feat: int) : int = 0
let cryptoP384ScalarCheck (_s: int64) : int = 0
let cryptoP384BaseMul (_out: int64) (_scalar: int64) : int = 0
let cryptoP384Mul (_out: int64) (_scalar: int64) (_point: int64) : int = 0
let cryptoP384EcdsaVerify (_sigIn: int64) (_pub: int64) (_hash: int64) (_hashLen: int) : int = 0
let cryptoP384EcdsaSign (_sigOut: int64) (_scalar: int64) (_digest: int64) (_digestLen: int) (_feat: int) : int = 0
let cryptoP521ScalarCheck (_s: int64) : int = 0
let cryptoP521BaseMul (_out: int64) (_scalar: int64) : int = 0
let cryptoP521Mul (_out: int64) (_scalar: int64) (_point: int64) : int = 0
let cryptoP521EcdsaVerify (_sigIn: int64) (_pub: int64) (_hash: int64) (_hashLen: int) : int = 0
let cryptoP521EcdsaSign (_sigOut: int64) (_scalar: int64) (_digest: int64) (_digestLen: int) (_feat: int) : int = 0
let cryptoRsaPrivateCrt (_out: int64) (_inp: int64) (_nLen: int) (_crtKey: int64) : int = 0
let cryptoRsaPkcs1Sign (_sigOut: int64) (_nLen: int) (_crtKey: int64) (_digest: int64) (_hashAlg: int) : int = 0
let cryptoRsaPssSign (_sigOut: int64) (_nLen: int) (_crtKey: int64) (_mHash: int64) (_hashAlg: int) (_salt: int64) (_saltLen: int) (_feat: int) : int = 0
#endif

// ============================================================================
// UTF-8 strings (rbt FSharpNativeRuntime stringPack; track RB5).
/// UTF-8 byte count of s (a raw int64, not a tagged small int).
[<CompilerIntrinsic("fsharp_string_utf8_length")>]
let strUtf8Length (s: string) : int64 = 0L
/// Writes whole code points of s into [dst, dst+cap) and returns the bytes written.
/// dst = 0: count only. Does not allocate (NoGc).
[<CompilerIntrinsic("fsharp_string_utf8_encode")>]
let strUtf8Encode (s: string) (dst: int64) (cap: int64) : int64 = 0L
/// A new string from len UTF-8 bytes at the absolute address src (invalid bytes
/// become U+FFFD). Allocates.
[<CompilerIntrinsic("fsharp_string_from_utf8")>]
let strFromUtf8 (src: int64) (len: int64) : string = ""
/// The UTF-16 code unit of s at i, with no bounds check (0 <= i < s.Length is the caller's duty;
/// outside it the result is undefined). Non-allocating and non-throwing, so [<NoAlloc>] code may
/// use it where s.[i] (bounds-checked, may throw) is rejected. (rbt 11503d06, RB2)
[<CompilerIntrinsic("str_char_unchecked")>]
let strCharUnchecked (s: string) (i: int) : int = 0

// Native-host runtime (rbt compiler/NativeHost; track RB3). Used only by the runtime bodies
// of os/rt.fs and os/stubs.fs: nothing else may name them.
/// Code address of rt_proc_entry (first switch into a fresh proc stack).
[<CompilerIntrinsic("proc_entry_addr")>]
let procEntryAddr () : int64 = 0L
/// Code address of rt_closure_entry (native entry: RDI = {ctx; root index}, args RSI/RDX).
[<CompilerIntrinsic("closure_entry_addr")>]
let closureEntryAddr () : int64 = 0L
/// Writes a 28-byte thunk at dst (executable) that enters rt_closure_entry with `record`;
/// a plain SysV caller passes arg1 in RDI and arg2 in RSI.
#if !ARM64
[<CompilerIntrinsic("closure_thunk_write")>]
let closureThunkWrite (dst: int64) (record: int64) : unit = ()
#else
let closureThunkWrite (_dst: int64) (_record: int64) : unit = ()
#endif
/// Calls raw machine code at `code` (SysV, args RDI/RSI/RDX, result RAX). The callee must
/// not re-enter the calling heap.
[<CompilerIntrinsic("call_raw1")>]
let rtCallRaw1 (code: int64) (a: int64) : int64 = 0L
[<CompilerIntrinsic("call_raw2")>]
let rtCallRaw2 (code: int64) (a: int64) (b: int64) : int64 = 0L
[<CompilerIntrinsic("call_raw3")>]
let rtCallRaw3 (code: int64) (a: int64) (b: int64) (c: int64) : int64 = 0L
/// Strong root table of the current heap (indices 0 .. roots-1).
[<CompilerIntrinsic("root_set")>]
let rtRootSet (index: int64) (value: 'a) : unit = ()
[<CompilerIntrinsic("root_get")>]
let rtRootGet (index: int64) : 'a = Unchecked.defaultof<'a>
/// Registers a cleaner on `owner`; `cookie` lands in the fired list when owner dies.
/// Returns 1, or 0 when the table is full.
[<CompilerIntrinsic("cleaner_add")>]
let rtCleanerAdd (owner: 'a) (cookie: int64) : int64 = 0L
/// Collects the current heap now; returns the live bytes.
[<CompilerIntrinsic("gc_collect")>]
let rtGcCollect () : int64 = 0L
/// Lays out a heap window [start, start+total) (header, ctx, literals, semispaces, tables)
/// and returns its ctx address.
[<CompilerIntrinsic("rt_heap_window_init")>]
let rtHeapWindowInit (start: int64) (total: int64) (permSrc: int64) (permBytes: int64) (cleanerCap: int64) (roots: int64) : int64 = 0L
/// Deep-copies `root` (plus the module record restricted to slotSet; moduleRec 0 = the
/// current one, slotSet 0 = all slots) into the heap of dstCtx; returns the copy's address
/// there, or 0 when it does not fit.
[<CompilerIntrinsic("rt_copy_graph")>]
let rtCopyGraph (root: 'a) (dstCtx: int64) (moduleRec: int64) (slotSet: int64) : int64 = 0L
/// The module slot-set address the front end passes with a [<HeapEntry>] parameter f.
[<CompilerIntrinsic("heap_entry_slots")>]
let heapEntrySlots (f: 'a) : int64 = 0L
