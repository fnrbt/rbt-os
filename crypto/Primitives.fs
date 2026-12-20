namespace Rbt.Crypto

#nowarn "9" // Stack buffers for the native key schedule and shared point.

open System
open System.Runtime.InteropServices
open System.Security.Cryptography
open Microsoft.FSharp.NativeInterop

// SysV x86-64: all scalar arguments occupy 64 bits, status is returned in EAX.
// Blittable arrays are pinned for each call. Interior refs avoid copying the
// inline AEAD tag or the coordinates after a TLS point's format byte.
module private Native =
    [<DllImport("rbtcrypto", CallingConvention = CallingConvention.Cdecl)>]
    extern int crypto_cpu_features()

    [<DllImport("rbtcrypto", CallingConvention = CallingConvention.Cdecl)>]
    extern int crypto_hash(int64 alg, [<Out>] byte[] digest, byte[] data, int64 len, int64 feat)

    [<DllImport("rbtcrypto", CallingConvention = CallingConvention.Cdecl)>]
    extern int crypto_hmac(int64 alg, [<Out>] byte[] digest, byte[] key, int64 keyLen, byte[] data, int64 len, int64 feat)

    [<DllImport("rbtcrypto", CallingConvention = CallingConvention.Cdecl)>]
    extern int crypto_aes_init(nativeint ctx, byte[] key, int64 keyLen, int64 feat)

    [<DllImport("rbtcrypto", CallingConvention = CallingConvention.Cdecl)>]
    extern int crypto_aes_gcm_encrypt(nativeint ctx, byte[] nonce, int64 nonceLen, byte[] aad, int64 aadLen,
                                      byte[] src, [<Out>] byte[] dst, int64 len, byte& tag, int64 tagLen, int64 feat)

    [<DllImport("rbtcrypto", CallingConvention = CallingConvention.Cdecl)>]
    extern int crypto_aes_gcm_decrypt(nativeint ctx, byte[] nonce, int64 nonceLen, byte[] aad, int64 aadLen,
                                      byte[] src, [<Out>] byte[] dst, int64 len, byte& tag, int64 tagLen, int64 feat)

    [<DllImport("rbtcrypto", CallingConvention = CallingConvention.Cdecl)>]
    extern int crypto_chacha20_poly1305_encrypt(byte[] key, byte[] nonce, byte[] aad, int64 aadLen,
                                                byte[] src, [<Out>] byte[] dst, int64 len, byte& tag)

    [<DllImport("rbtcrypto", CallingConvention = CallingConvention.Cdecl)>]
    extern int crypto_chacha20_poly1305_decrypt(byte[] key, byte[] nonce, byte[] aad, int64 aadLen,
                                                byte[] src, [<Out>] byte[] dst, int64 len, byte& tag)

    [<DllImport("rbtcrypto", CallingConvention = CallingConvention.Cdecl)>]
    extern int crypto_x25519_base([<Out>] byte[] key, byte[] scalar)

    [<DllImport("rbtcrypto", CallingConvention = CallingConvention.Cdecl)>]
    extern int crypto_x25519([<Out>] byte[] secret, byte[] scalar, byte[] peer)

    [<DllImport("rbtcrypto", CallingConvention = CallingConvention.Cdecl)>]
    extern int crypto_p256_scalar_check(byte[] scalar)

    [<DllImport("rbtcrypto", CallingConvention = CallingConvention.Cdecl)>]
    extern int crypto_p256_base_mul(byte& point, byte[] scalar)

    [<DllImport("rbtcrypto", CallingConvention = CallingConvention.Cdecl)>]
    extern int crypto_p256_mul(nativeint point, byte[] scalar, byte& peer)

    [<DllImport("rbtcrypto", CallingConvention = CallingConvention.Cdecl)>]
    extern int crypto_p256_ecdsa_verify(byte[] signature, byte& point, byte[] digest, int64 digestLen)

    [<DllImport("rbtcrypto", CallingConvention = CallingConvention.Cdecl)>]
    extern int crypto_rsa_pkcs1_verify(byte[] signature, int64 sigLen, byte[] modulus, int64 modLen,
                                       int64 exponent, byte[] digest, int64 alg)

    [<DllImport("rbtcrypto", CallingConvention = CallingConvention.Cdecl)>]
    extern int crypto_rsa_pss_verify(byte[] signature, int64 sigLen, byte[] modulus, int64 modLen,
                                     int64 exponent, byte[] digest, int64 alg, int64 mgfAlg, int64 saltLen, int64 feat)

module Primitives =
    let private features = int64 (Native.crypto_cpu_features())

    // IDs from the OS prelude, in order: SHA-1, SHA-224, SHA-256, SHA-384, SHA-512.
    let private digestSize alg =
        match alg with
        | 1 -> 20
        | 2 -> 28
        | 3 -> 32
        | 4 -> 48
        | 5 -> 64
        | _ -> invalidArg (nameof alg) "Unknown RBT hash algorithm."

    let private checkedDigest (output: byte[]) written =
        if written <> output.Length then
            CryptographicOperations.ZeroMemory(output.AsSpan())
            raise (CryptographicException "RBT returned an unexpected digest length.")
        output

    let hash alg (data: byte[]) =
        let output = Array.zeroCreate<byte> (digestSize alg)
        Native.crypto_hash(int64 alg, output, data, data.LongLength, features) |> checkedDigest output

    let hmac alg (key: byte[]) (data: byte[]) =
        let output = Array.zeroCreate<byte> (digestSize alg)
        Native.crypto_hmac(int64 alg, output, key, key.LongLength, data, data.LongLength, features) |> checkedDigest output

    [<Literal>]
    let private TagSize = 16

    [<Literal>]
    let private AesContextSize = 1472

    let private validKey chacha (key: byte[]) =
        key.Length = 32 || (not chacha && (key.Length = 16 || key.Length = 24))

    let private aead decrypt chacha (key: byte[]) (nonce: byte[]) (aad: byte[]) (src: byte[]) (dst: byte[]) =
        let len = if decrypt then dst.Length else src.Length
        if chacha then
            if decrypt then
                Native.crypto_chacha20_poly1305_decrypt(key, nonce, aad, aad.LongLength, src, dst, int64 len, &src[len])
            else
                Native.crypto_chacha20_poly1305_encrypt(key, nonce, aad, aad.LongLength, src, dst, int64 len, &dst[len])
        else
            let ctx = NativePtr.stackalloc<byte> AesContextSize
            let ptr = NativePtr.toNativeInt ctx
            try
                let rounds = Native.crypto_aes_init(ptr, key, key.LongLength, features)
                if rounds <> 6 + key.Length / 4 then
                    raise (CryptographicException "RBT AES key expansion failed.")
                if decrypt then
                    Native.crypto_aes_gcm_decrypt(ptr, nonce, nonce.LongLength, aad, aad.LongLength,
                                                  src, dst, int64 len, &src[len], int64 TagSize, features)
                else
                    Native.crypto_aes_gcm_encrypt(ptr, nonce, nonce.LongLength, aad, aad.LongLength,
                                                  src, dst, int64 len, &dst[len], int64 TagSize, features)
            finally
                CryptographicOperations.ZeroMemory(Span<byte>(NativePtr.toVoidPtr ctx, AesContextSize))

    /// AES-GCM or ChaCha20-Poly1305 with a 96-bit nonce. Returns ciphertext || tag.
    let seal chacha (key: byte[]) (nonce: byte[]) (aad: byte[]) (plaintext: byte[]) =
        if not (validKey chacha key) then invalidArg (nameof key) "Wrong AEAD key size."
        if nonce.Length <> 12 then invalidArg (nameof nonce) "Expected a 12-byte nonce."
        if plaintext.Length > Array.MaxLength - TagSize then invalidArg (nameof plaintext) "Record too large."
        let output = Array.zeroCreate<byte> (plaintext.Length + TagSize)
        if aead false chacha key nonce aad plaintext output <> 1 then
            raise (CryptographicException "RBT record encryption failed.")
        output

    let openRecord chacha (key: byte[]) (nonce: byte[]) (aad: byte[]) (ciphertextAndTag: byte[]) =
        if not (validKey chacha key) || nonce.Length <> 12 || ciphertextAndTag.Length < TagSize then None
        else
            let plaintext = Array.zeroCreate<byte> (ciphertextAndTag.Length - TagSize)
            if aead true chacha key nonce aad ciphertextAndTag plaintext = 1 then Some plaintext
            else
                CryptographicOperations.ZeroMemory(plaintext.AsSpan())
                None

    let private one = Convert.FromHexString "0000000000000000000000000000000000000000000000000000000000000001"

    let private validScalar x25519 (scalar: byte[]) =
        // The native P-256 check is for SAE (1 < s < n); ECDH also permits 1.
        if scalar.Length <> 32 then false
        elif x25519 then true
        else
            let isOne = CryptographicOperations.FixedTimeEquals(ReadOnlySpan<byte>(scalar), ReadOnlySpan<byte>(one))
            Native.crypto_p256_scalar_check(scalar) = 1 || isOne

    let private uncompressed (point: byte[]) = point.Length = 65 && point[0] = 4uy

    let publicKey x25519 (scalar: byte[]) =
        if not (validScalar x25519 scalar) then None
        elif x25519 then
            let key = Array.zeroCreate<byte> 32
            if Native.crypto_x25519_base(key, scalar) = 1 then Some key else None
        else
            let key = Array.zeroCreate<byte> 65
            key[0] <- 4uy
            if Native.crypto_p256_base_mul(&key[1], scalar) = 1 then Some key else None

    /// Raw ECDH secret, not a KDF. The caller owns and must clear the result.
    let derive x25519 (scalar: byte[]) (peer: byte[]) =
        if not (validScalar x25519 scalar) then None
        elif x25519 then
            if peer.Length <> 32 then None
            else
                let secret = Array.zeroCreate<byte> 32
                if Native.crypto_x25519(secret, scalar, peer) = 1 then Some secret
                else
                    CryptographicOperations.ZeroMemory(secret.AsSpan())
                    None
        elif not (uncompressed peer) then None
        else
            // The native result is x || y; TLS uses x only.
            let point = NativePtr.stackalloc<byte> 64
            let bytes = Span<byte>(NativePtr.toVoidPtr point, 64)
            try
                if Native.crypto_p256_mul(NativePtr.toNativeInt point, scalar, &peer[1]) = 1 then
                    Some (bytes.Slice(0, 32).ToArray())
                else None
            finally
                CryptographicOperations.ZeroMemory(bytes)

    /// Uncompressed SEC1 public key and fixed-width big-endian r || s, not DER.
    let verifyP256 (point: byte[]) (digest: byte[]) (signature: byte[]) =
        uncompressed point && signature.Length = 64
        && (digest.Length = 32 || digest.Length = 48 || digest.Length = 64)
        && Native.crypto_p256_ecdsa_verify(signature, &point[1], digest, digest.LongLength) = 1

    /// TLS SHA-2 signatures. PSS uses the message hash for MGF1 and a digest-sized salt.
    let verifyRsa pss alg (modulus: byte[]) (exponent: int) (digest: byte[]) (signature: byte[]) =
        if alg < 3 || alg > 5 || digest.Length <> digestSize alg
           || modulus.Length < 256 || modulus.Length > 512 || signature.Length <> modulus.Length
           || (modulus.Length = 256 && modulus[0] < 0x80uy)
           || exponent < 3 || exponent % 2 = 0 then false
        elif pss then
            Native.crypto_rsa_pss_verify(signature, signature.LongLength, modulus, modulus.LongLength,
                                         int64 exponent, digest, int64 alg, int64 alg, digest.LongLength, features) = 1
        else
            Native.crypto_rsa_pkcs1_verify(signature, signature.LongLength, modulus, modulus.LongLength,
                                           int64 exponent, digest, int64 alg) = 1
