/// TLS primitives for WebGrant on the OS's rbt-crypto intrinsics (native builds only).
/// Same adapter as user/browser/WebTls.fs, which keeps its own private. Certificate and
/// handshake signatures go through NtTrustNative, so there is one signature verifier.
module WebCrypto

open Fsssl
open Fsssl.Constants
open Fsssl.Crypto

let private align16 n = (n + 15) &&& ~~~15

let private withBuf (size: int) (f: KPtr -> 'T) : 'T =
    let h = cryptoCtxNew (max 64 size)
    if bufRaw h = 0 then failwith "webcrypto: out of buffer memory"
    try
        f (bufAddrK h)
    finally
        cryptoCtxFree h

let private copyIn (dst: KPtr) (off: int) (src: byte[]) (srcOff: int) (len: int) =
    for i = 0 to len - 1 do
        kWr8 dst ((off + i) * 1<bytes>) (int src.[srcOff + i])

let private copyOut (src: KPtr) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) =
    for i = 0 to len - 1 do
        dst.[dstOff + i] <- byte (kRd8 src ((srcOff + i) * 1<bytes>))

let private digestSize alg =
    match alg with
    | 1 -> 20
    | 2 -> 28
    | 3 -> 32
    | 4 -> 48
    | 5 -> 64
    | _ -> failwith "webcrypto: unknown hash algorithm"

let private hashBytes alg (data: byte[]) : byte[] =
    let feat = cryptoFeatures ()
    let outLen = digestSize alg
    let dataOff = 0
    let outOff = align16 data.Length
    withBuf (outOff + outLen) (fun b ->
        if data.Length > 0 then copyIn b dataOff data 0 data.Length
        let got = cryptoHash alg (kRaw (kAdd b (outOff * 1<bytes>))) (kRaw (kAdd b (dataOff * 1<bytes>))) data.Length feat
        if got <> outLen then failwith "webcrypto: hash failed"
        let out = Array.zeroCreate<byte> outLen
        copyOut b outOff out 0 outLen
        out)

let private hmacBytes alg (key: byte[]) (data: byte[]) : byte[] =
    let feat = cryptoFeatures ()
    let outLen = digestSize alg
    let keyOff = 0
    let dataOff = align16 key.Length
    let outOff = dataOff + align16 data.Length
    withBuf (outOff + outLen) (fun b ->
        if key.Length > 0 then copyIn b keyOff key 0 key.Length
        if data.Length > 0 then copyIn b dataOff data 0 data.Length
        let got =
            cryptoHmac alg (kRaw (kAdd b (outOff * 1<bytes>)))
                       (kRaw (kAdd b (keyOff * 1<bytes>))) key.Length
                       (kRaw (kAdd b (dataOff * 1<bytes>))) data.Length feat
        if got <> outLen then failwith "webcrypto: hmac failed"
        let out = Array.zeroCreate<byte> outLen
        copyOut b outOff out 0 outLen
        out)

let private randomBytes (n: int) : byte[] =
    if n <= 0 then [||]
    else
        withBuf n (fun b ->
            if cryptoRandom b n <> 1 then failwith "webcrypto: RNG unavailable"
            let out = Array.zeroCreate<byte> n
            copyOut b 0 out 0 n
            out)

let private hashProvider alg size : HashProvider =
    { OutputLength = size
      Hash = hashBytes alg
      Hmac = hmacBytes alg }

let private aeadOp decrypt chacha (key: byte[]) (nonce: byte[]) (aad: byte[]) (src: byte[]) : byte[] option =
    if nonce.Length <> 12 then None
    elif decrypt && src.Length < 16 then None
    else
        let feat = cryptoFeatures ()
        let dataLen = if decrypt then src.Length - 16 else src.Length
        let ctxOff = 0
        let keyOff = if chacha then 0 else align16 CRYPTO_AES_CTX
        let nonceOff = keyOff + align16 key.Length
        let aadOff = nonceOff + align16 nonce.Length
        let srcOff = aadOff + align16 aad.Length
        let dstOff = srcOff + align16 (max 1 dataLen)
        let tagOff = dstOff + align16 (max 1 dataLen)
        let total = tagOff + 16
        withBuf total (fun b ->
            let keyPtr = kAdd b (keyOff * 1<bytes>)
            let noncePtr = kAdd b (nonceOff * 1<bytes>)
            let aadPtr = kAdd b (aadOff * 1<bytes>)
            let srcPtr = kAdd b (srcOff * 1<bytes>)
            let dstPtr = kAdd b (dstOff * 1<bytes>)
            let tagPtr = kAdd b (tagOff * 1<bytes>)
            copyIn b keyOff key 0 key.Length
            copyIn b nonceOff nonce 0 nonce.Length
            if aad.Length > 0 then copyIn b aadOff aad 0 aad.Length
            if dataLen > 0 then copyIn b srcOff src 0 dataLen
            if decrypt then copyIn b tagOff src dataLen 16
            let ok =
                if chacha then
                    if key.Length <> 32 then 0
                    elif decrypt then
                        cryptoChacha20Poly1305Decrypt (kRaw keyPtr) (kRaw noncePtr) (kRaw aadPtr) aad.Length
                                                      (kRaw srcPtr) (kRaw dstPtr) dataLen (kRaw tagPtr)
                    else
                        cryptoChacha20Poly1305Encrypt (kRaw keyPtr) (kRaw noncePtr) (kRaw aadPtr) aad.Length
                                                      (kRaw srcPtr) (kRaw dstPtr) dataLen (kRaw tagPtr)
                else
                    let ctxPtr = kAdd b (ctxOff * 1<bytes>)
                    let rounds = cryptoAesInit (kRaw ctxPtr) (kRaw keyPtr) key.Length feat
                    if rounds <> 6 + key.Length / 4 then 0
                    elif decrypt then
                        cryptoAesGcmDecrypt (kRaw ctxPtr) (kRaw noncePtr) nonce.Length (kRaw aadPtr) aad.Length
                                            (kRaw srcPtr) (kRaw dstPtr) dataLen (kRaw tagPtr) 16 feat
                    else
                        cryptoAesGcmEncrypt (kRaw ctxPtr) (kRaw noncePtr) nonce.Length (kRaw aadPtr) aad.Length
                                            (kRaw srcPtr) (kRaw dstPtr) dataLen (kRaw tagPtr) 16 feat
            if ok <> 1 then None
            elif decrypt then
                let pt = Array.zeroCreate<byte> dataLen
                if dataLen > 0 then copyOut b dstOff pt 0 dataLen
                Some pt
            else
                let out = Array.zeroCreate<byte> (dataLen + 16)
                if dataLen > 0 then copyOut b dstOff out 0 dataLen
                copyOut b tagOff out dataLen 16
                Some out)

let private aeadProvider chacha keyLen : AeadProvider =
    { KeyLength = keyLen
      NonceLength = 12
      TagLength = 16
      Seal = fun key nonce aad pt ->
          match aeadOp false chacha key nonce aad pt with
          | Some out -> out
          | None -> failwith "webcrypto: AEAD seal failed"
      Open = fun key nonce aad ct -> aeadOp true chacha key nonce aad ct }

let private x25519Kex () : KexProvider =
    { GenerateKeyPair = fun () ->
          let scalar = randomBytes 32
          let pub =
              withBuf 64 (fun b ->
                  copyIn b 0 scalar 0 32
                  let ok = cryptoX25519Base (kRaw (kAdd b 32<bytes>)) (kRaw b)
                  if ok <> 1 then failwith "webcrypto: X25519 keygen failed"
                  let out = Array.zeroCreate<byte> 32
                  copyOut b 32 out 0 32
                  out)
          scalar, pub
      DeriveSharedSecret = fun scalar peer ->
          if scalar.Length <> 32 || peer.Length <> 32 then AlertProtocol.fail Alert.illegalParameter
          let res =
              withBuf 96 (fun b ->
                  copyIn b 0 scalar 0 32
                  copyIn b 32 peer 0 32
                  let ok = cryptoX25519 (kRaw (kAdd b 64<bytes>)) (kRaw b) (kRaw (kAdd b 32<bytes>))
                  if ok <> 1 then None
                  else
                      let out = Array.zeroCreate<byte> 32
                      copyOut b 64 out 0 32
                      Some out)
          match res with
          | Some secret -> secret
          | None -> AlertProtocol.fail Alert.illegalParameter }

let private nistKex coordLen checkScalar baseMul pointMul : KexProvider =
    let pubLen = 1 + 2 * coordLen
    let validScalar (s: byte[]) =
        if s.Length <> coordLen then false
        else
            withBuf coordLen (fun b ->
                copyIn b 0 s 0 coordLen
                checkScalar (kRaw b) = 1)
    { GenerateKeyPair = fun () ->
          let mutable found = None
          let mutable tries = 0
          while found.IsNone && tries < 32 do
              tries <- tries + 1
              let scalar = randomBytes coordLen
              if validScalar scalar then
                  let pt =
                      withBuf (coordLen + 2 * coordLen) (fun b ->
                          copyIn b 0 scalar 0 coordLen
                          let ok = baseMul (kRaw (kAdd b (coordLen * 1<bytes>))) (kRaw b)
                          if ok <> 1 then None
                          else
                              let out = Array.zeroCreate<byte> pubLen
                              out.[0] <- 4uy
                              copyOut b coordLen out 1 (2 * coordLen)
                              Some out)
                  match pt with
                  | Some p -> found <- Some (scalar, p)
                  | None -> ()
          match found with
          | Some pair -> pair
          | None -> failwith "webcrypto: EC keygen failed"
      DeriveSharedSecret = fun scalar peer ->
          if peer.Length <> pubLen || peer.[0] <> 4uy || not (validScalar scalar) then
              AlertProtocol.fail Alert.illegalParameter
          let res =
              withBuf (5 * coordLen) (fun b ->
                  let peerOff = coordLen
                  let outOff = 3 * coordLen
                  copyIn b 0 scalar 0 coordLen
                  copyIn b peerOff peer 1 (2 * coordLen)
                  let ok = pointMul (kRaw (kAdd b (outOff * 1<bytes>))) (kRaw b) (kRaw (kAdd b (peerOff * 1<bytes>)))
                  if ok <> 1 then None
                  else
                      let out = Array.zeroCreate<byte> coordLen
                      copyOut b outOff out 0 coordLen
                      Some out)
          match res with
          | Some secret -> secret
          | None -> AlertProtocol.fail Alert.illegalParameter }

/// Everything the provider holds is made here, for one launch. A launch runs in a spawned process
/// with its own heap, where module values that live on the heap may never have been set.
let makeProvider () : CryptoProvider =
    let sha256 = hashProvider 3 32
    let sha384 = hashProvider 4 48
    let aes128 = aeadProvider false 16
    let aes256 = aeadProvider false 32
    let chacha = aeadProvider true 32
    let x25519 = x25519Kex ()
    let p256 = nistKex 32 cryptoP256ScalarCheck cryptoP256BaseMul cryptoP256Mul
    let p384 = nistKex 48 cryptoP384ScalarCheck cryptoP384BaseMul cryptoP384Mul
    { Random = randomBytes
      Hash = function SHA256 -> sha256 | SHA384 -> sha384
      Aead = function
          | CipherSuite.TLS_AES_128_GCM_SHA256
          | CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256
          | CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256 -> aes128
          | CipherSuite.TLS_AES_256_GCM_SHA384
          | CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384
          | CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384 -> aes256
          | CipherSuite.TLS_CHACHA20_POLY1305_SHA256
          | CipherSuite.TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256
          | CipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256 -> chacha
          | _ -> failwith "webcrypto: unsupported cipher suite"
      Kex = function
          | NamedGroup.x25519 -> x25519
          | NamedGroup.secp256r1 -> p256
          | NamedGroup.secp384r1 -> p384
          | _ -> failwith "webcrypto: unsupported named group"
      VerifySignature = X509.verifyTlsSignature (NtTrustNative.makeVerifier ()) }
