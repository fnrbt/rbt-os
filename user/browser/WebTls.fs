module WebTls

open Fsssl
open Fsssl.Constants
open Fsssl.Crypto
open Fsssl.Connection

// Native rbt-tls adapter over WebNet + rbt-crypto intrinsics.
// No ambient trust: CA roots come solely from the caller's FrozenBuf grant,
// and wall-clock time comes solely from the caller's clock callback.

let private align16 n = (n + 15) &&& ~~~15

let private withBuf (size: int) (f: KPtr -> 'T) : 'T =
    let allocSize = max 64 size
    let h = cryptoCtxNew allocSize
    if bufRaw h = 0 then failwith "tls: out of buffer memory"
    let b = bufAddrK h
    try
        f b
    finally
        kZero b (allocSize * 1<bytes>)
        cryptoCtxFree h

/// Bulk byte[] -> KPtr copy via Raw.copyBytesFrom (eliminates scalar kWr8 loop).
let private copyIn (dst: KPtr) (off: int) (src: byte[]) (srcOff: int) (len: int) =
    if len > 0 then
        kCopyArrayBytes (kAdd dst (off * 1<bytes>)) src srcOff len

/// Word-bulk KPtr -> byte[] copy using 64-bit loads (8x fewer loads than scalar kRd8).
let private copyOut (src: KPtr) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) =
    let mutable i = 0
    let limit8 = len - 7
    while i < limit8 do
        let w = kRd64 src ((srcOff + i) * 1<bytes>)
        let d = dstOff + i
        dst.[d]     <- byte w
        dst.[d + 1] <- byte (w >>> 8)
        dst.[d + 2] <- byte (w >>> 16)
        dst.[d + 3] <- byte (w >>> 24)
        dst.[d + 4] <- byte (w >>> 32)
        dst.[d + 5] <- byte (w >>> 40)
        dst.[d + 6] <- byte (w >>> 48)
        dst.[d + 7] <- byte (w >>> 56)
        i <- i + 8
    while i < len do
        dst.[dstOff + i] <- byte (kRd8 src ((srcOff + i) * 1<bytes>))
        i <- i + 1

let private zeroArray (a: byte[]) =
    for i = 0 to a.Length - 1 do a.[i] <- 0uy

// Per-process AES key-schedule cache & reusable AEAD work buffer:
// eliminates per-record cryptoAesInit() and per-record cryptoCtxNew/Free,
// while zeroing all plaintext/nonce/AAD/tag scratch immediately after each op.
type private AesKeyCacheSlot =
    { mutable Key: byte[]
      mutable CtxBuf: BufH
      mutable Stamp: int }

type private AeadCacheState =
    { Slots: AesKeyCacheSlot[]
      mutable Clock: int
      mutable WorkBuf: BufH
      mutable WorkCap: int }

let private aesCacheSize = 16

[<PerProc>]
let mutable private aeadCache : AeadCacheState option = None

let private getAeadCache () =
    match aeadCache with
    | Some c -> c
    | None ->
        let slots = Array.init aesCacheSize (fun _ -> { Key = [||]; CtxBuf = bufH 0; Stamp = 0 })
        let c = { Slots = slots; Clock = 0; WorkBuf = bufH 0; WorkCap = 0 }
        aeadCache <- Some c
        c

let private bytesEqual (a: byte[]) (b: byte[]) =
    if a.Length <> b.Length then false
    else
        let mutable i = 0
        let mutable eq = true
        while eq && i < a.Length do
            if a.[i] <> b.[i] then eq <- false
            i <- i + 1
        eq

let private getOrInitAesCtx (key: byte[]) (feat: int) : KPtr =
    let cache = getAeadCache ()
    cache.Clock <- cache.Clock + 1
    let mutable hit = -1
    let mutable i = 0
    while hit < 0 && i < cache.Slots.Length do
        let s = cache.Slots.[i]
        if bufRaw s.CtxBuf <> 0 && bytesEqual s.Key key then
            s.Stamp <- cache.Clock
            hit <- i
        i <- i + 1
    if hit >= 0 then
        bufAddrK cache.Slots.[hit].CtxBuf
    else
        // Choose an empty slot or LRU slot to evict (zeroing evicted key schedule).
        let mutable victim = 0
        let mutable minStamp = System.Int32.MaxValue
        for k = 0 to cache.Slots.Length - 1 do
            let s = cache.Slots.[k]
            if bufRaw s.CtxBuf = 0 then
                victim <- k
                minStamp <- -1
            elif minStamp >= 0 && s.Stamp < minStamp then
                victim <- k
                minStamp <- s.Stamp
        let slot = cache.Slots.[victim]
        if bufRaw slot.CtxBuf <> 0 then
            kZero (bufAddrK slot.CtxBuf) (CRYPTO_AES_CTX * 1<bytes>)
            cryptoCtxFree slot.CtxBuf
            slot.CtxBuf <- bufH 0
            zeroArray slot.Key
            slot.Key <- [||]
        let ctxH = cryptoCtxNew (align16 CRYPTO_AES_CTX + align16 key.Length)
        if bufRaw ctxH = 0 then kptrNull
        else
            let ctxPtr = bufAddrK ctxH
            let keyOff = align16 CRYPTO_AES_CTX
            let keyPtr = kAdd ctxPtr (keyOff * 1<bytes>)
            copyIn ctxPtr keyOff key 0 key.Length
            let rounds = cryptoAesInit (kRaw ctxPtr) (kRaw keyPtr) key.Length feat
            // Wipe raw key copy immediately after expanding key schedule.
            kZero keyPtr (align16 key.Length * 1<bytes>)
            if rounds <> 6 + key.Length / 4 then
                kZero ctxPtr (CRYPTO_AES_CTX * 1<bytes>)
                cryptoCtxFree ctxH
                kptrNull
            else
                slot.Key <- Array.copy key
                slot.CtxBuf <- ctxH
                slot.Stamp <- cache.Clock
                ctxPtr

let private ensureWorkBuf (needed: int) : KPtr * int =
    let cache = getAeadCache ()
    let want = max 4096 (align16 needed)
    if bufRaw cache.WorkBuf <> 0 && cache.WorkCap >= want then
        bufAddrK cache.WorkBuf, cache.WorkCap
    else
        if bufRaw cache.WorkBuf <> 0 then
            kZero (bufAddrK cache.WorkBuf) (cache.WorkCap * 1<bytes>)
            cryptoCtxFree cache.WorkBuf
            cache.WorkBuf <- bufH 0
            cache.WorkCap <- 0
        let h = cryptoCtxNew want
        if bufRaw h = 0 then failwith "tls: out of buffer memory"
        cache.WorkBuf <- h
        cache.WorkCap <- want
        bufAddrK h, want

let private digestSize alg =
    match alg with
    | 1 -> 20
    | 2 -> 28
    | 3 -> 32
    | 4 -> 48
    | 5 -> 64
    | _ -> failwith "tls: unknown hash algorithm"

let private hashBytes alg (data: byte[]) : byte[] =
    let feat = cryptoFeatures ()
    let outLen = digestSize alg
    let dataOff = 0
    let outOff = align16 data.Length
    withBuf (outOff + outLen) (fun b ->
        if data.Length > 0 then copyIn b dataOff data 0 data.Length
        let got = cryptoHash alg (kRaw (kAdd b (outOff * 1<bytes>))) (kRaw (kAdd b (dataOff * 1<bytes>))) data.Length feat
        if got <> outLen then failwith "tls: hash failed"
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
        if got <> outLen then failwith "tls: hmac failed"
        let out = Array.zeroCreate<byte> outLen
        copyOut b outOff out 0 outLen
        out)

let private randomBytes (n: int) : byte[] =
    if n <= 0 then [||]
    else
        withBuf n (fun b ->
            if cryptoRandom b n <> 1 then failwith "tls: RNG unavailable"
            let out = Array.zeroCreate<byte> n
            copyOut b 0 out 0 n
            out)

let private hashProvider alg size : HashProvider =
    { OutputLength = size
      Hash = hashBytes alg
      Hmac = hmacBytes alg }

let private sha256 = hashProvider 3 32
let private sha384 = hashProvider 4 48

let private aeadOp decrypt chacha (key: byte[]) (nonce: byte[]) (aad: byte[]) (src: byte[]) : byte[] option =
    if nonce.Length <> 12 then None
    elif decrypt && src.Length < 16 then None
    else
        let feat = cryptoFeatures ()
        let dataLen = if decrypt then src.Length - 16 else src.Length
        let keyOff = 0
        let nonceOff = if chacha then align16 key.Length else 0
        let aadOff = nonceOff + align16 nonce.Length
        let srcOff = aadOff + align16 aad.Length
        let dstOff = srcOff + align16 (max 1 dataLen)
        let tagOff = dstOff + align16 (max 1 dataLen)
        let total = tagOff + 16
        let ctxPtr = if chacha then kptrNull else getOrInitAesCtx key feat
        if not chacha && kIsNull ctxPtr then None
        else
            let (b, _) = ensureWorkBuf total
            try
                let keyPtr = kAdd b (keyOff * 1<bytes>)
                let noncePtr = kAdd b (nonceOff * 1<bytes>)
                let aadPtr = kAdd b (aadOff * 1<bytes>)
                let srcPtr = kAdd b (srcOff * 1<bytes>)
                let dstPtr = kAdd b (dstOff * 1<bytes>)
                let tagPtr = kAdd b (tagOff * 1<bytes>)
                if chacha then copyIn b keyOff key 0 key.Length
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
                    Some out
            finally
                // Zero all plaintext, ciphertext, nonce, key, AAD, and tag scratch immediately.
                kZero b (total * 1<bytes>)

let private aeadProvider chacha keyLen : AeadProvider =
    { KeyLength = keyLen
      NonceLength = 12
      TagLength = 16
      Seal = fun key nonce aad pt ->
          match aeadOp false chacha key nonce aad pt with
          | Some out -> out
          | None -> failwith "tls: AEAD seal failed"
      Open = fun key nonce aad ct -> aeadOp true chacha key nonce aad ct }

let private aes128 = aeadProvider false 16
let private aes256 = aeadProvider false 32
let private chacha = aeadProvider true 32

let private x25519Kex : KexProvider =
    { GenerateKeyPair = fun () ->
          let scalar = randomBytes 32
          let pub =
              withBuf 64 (fun b ->
                  copyIn b 0 scalar 0 32
                  let ok = cryptoX25519Base (kRaw (kAdd b 32<bytes>)) (kRaw b)
                  if ok <> 1 then failwith "tls: X25519 keygen failed"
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
          | None -> failwith "tls: EC keygen failed"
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

let private p256Kex = nistKex 32 cryptoP256ScalarCheck cryptoP256BaseMul cryptoP256Mul
let private p384Kex = nistKex 48 cryptoP384ScalarCheck cryptoP384BaseMul cryptoP384Mul

let private verifyEc coordLen verifyFn (point: byte[]) (digest: byte[]) (rawSig: byte[]) : bool =
    if point.Length <> 1 + 2 * coordLen || point.[0] <> 4uy || rawSig.Length <> 2 * coordLen then false
    elif digest.Length <> 32 && digest.Length <> 48 && digest.Length <> 64 then false
    else
        let sigOff = 0
        let pubOff = align16 (2 * coordLen)
        let hashOff = pubOff + align16 (2 * coordLen)
        withBuf (hashOff + digest.Length) (fun b ->
            copyIn b sigOff rawSig 0 rawSig.Length
            copyIn b pubOff point 1 (2 * coordLen)
            copyIn b hashOff digest 0 digest.Length
            verifyFn (kRaw (kAdd b (sigOff * 1<bytes>)))
                     (kRaw (kAdd b (pubOff * 1<bytes>)))
                     (kRaw (kAdd b (hashOff * 1<bytes>)))
                     digest.Length = 1)

let private verifyRsa (pss: bool) (alg: int) (modulus: byte[]) (exponent: int) (digest: byte[]) (signature: byte[]) : bool =
    if alg < 3 || alg > 5 || digest.Length <> digestSize alg
       || modulus.Length < 256 || modulus.Length > 512 || signature.Length <> modulus.Length
       || (modulus.Length = 256 && modulus.[0] < 0x80uy)
       || exponent < 3 || exponent % 2 = 0 then false
    else
        let feat = cryptoFeatures ()
        let sigOff = 0
        let modOff = align16 signature.Length
        let hashOff = modOff + align16 modulus.Length
        withBuf (hashOff + digest.Length) (fun b ->
            copyIn b sigOff signature 0 signature.Length
            copyIn b modOff modulus 0 modulus.Length
            copyIn b hashOff digest 0 digest.Length
            let sp = kRaw (kAdd b (sigOff * 1<bytes>))
            let mp = kRaw (kAdd b (modOff * 1<bytes>))
            let hp = kRaw (kAdd b (hashOff * 1<bytes>))
            if pss then
                cryptoRsaPssVerify sp signature.Length mp modulus.Length exponent hp alg alg digest.Length feat = 1
            else
                cryptoRsaPkcs1Verify sp signature.Length mp modulus.Length exponent hp alg = 1)

let private primVerifier : X509.PrimitiveVerifier =
    { Hash = hashBytes
      VerifyP256 = verifyEc 32 cryptoP256EcdsaVerify
      VerifyP384 = verifyEc 48 cryptoP384EcdsaVerify
      VerifyP521 = verifyEc 66 cryptoP521EcdsaVerify
      VerifyRsa = verifyRsa }

let private selectAead cs =
    match cs with
    | CipherSuite.TLS_AES_128_GCM_SHA256
    | CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256
    | CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256 -> aes128
    | CipherSuite.TLS_AES_256_GCM_SHA384
    | CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384
    | CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384 -> aes256
    | CipherSuite.TLS_CHACHA20_POLY1305_SHA256
    | CipherSuite.TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256
    | CipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256 -> chacha
    | _ -> failwith "tls: unsupported cipher suite"

let private provider : CryptoProvider =
    { Random = randomBytes
      Hash = function SHA256 -> sha256 | SHA384 -> sha384
      Aead = selectAead
      Kex = function
          | NamedGroup.x25519 -> x25519Kex
          | NamedGroup.secp256r1 -> p256Kex
          | NamedGroup.secp384r1 -> p384Kex
          | _ -> failwith "tls: unsupported named group"
      VerifySignature = X509.verifyTlsSignature primVerifier }

/// Parse an explicit PEM CA trust bundle from a FrozenBuf grant.
/// Returns [] on any error or non-CA certificate so handshakes fail closed.
let loadAnchors (pemBuf: FrozenBuf) : X509.Certificate list =
    if pemBuf = noFrozenBuf then []
    else
        let len = bufFrozenLength pemBuf
        if len <= 0 then []
        else
            match bufFrozenBytes pemBuf len with
            | None -> []
            | Some bytes ->
                match X509.parsePemBundle bytes with
                | Error e ->
                    putS "[TLS] CA bundle parse failed: "; putS e; nl ()
                    []
                | Ok ders ->
                    let mutable skipped = 0
                    let parsed = ResizeArray<X509.Certificate>()
                    for der in ders do
                        match X509.parseCertificate der with
                        | Ok cert ->
                            match cert.BasicConstraints with
                            | Some { IsCa = true } -> parsed.Add cert
                            | _ -> skipped <- skipped + 1
                        | Error _ ->
                            skipped <- skipped + 1
                    if skipped > 0 then
                        putS "[TLS] CA bundle skipped "; putd skipped; putS " unsupported/non-CA cert(s), loaded "; putd parsed.Count; nl ()
                    List.ofSeq parsed

type Conn =
    { Sock: int
      Tls: TlsConnection
      RecvBuf: byte[]
      Pending: ResizeArray<byte[]>
      mutable PendingOff: int
      mutable Connected: bool
      mutable PeerClosed: bool
      mutable Failed: bool }

let private sendAll (sock: int) (data: byte[]) : bool =
    let mutable off = 0
    let mutable ok = true
    while ok && off < data.Length do
        let sent = WebNet.send sock data off (data.Length - off)
        if sent <= 0 then ok <- false
        else off <- off + sent
    ok

let private processEvents (c: Conn) (res: IoResult) =
    if res.Send.Length > 0 && not (sendAll c.Sock res.Send) then
        c.Failed <- true
    for ev in res.Events do
        match ev with
        | HandshakeComplete -> c.Connected <- true
        | ApplicationData d -> if d.Length > 0 then c.Pending.Add d
        | PeerClosed -> c.PeerClosed <- true
        | LocalFatalAlert code ->
            putS "[TLS] local fatal alert "; putd code; nl ()
            c.Failed <- true
        | PeerAlert(level, code) ->
            if level = AlertLevel.fatal || code <> Alert.userCanceled then
                putS "[TLS] peer alert "; putd level; putc 47; putd code; nl ()
                c.Failed <- true
        | _ -> ()

let private drainPending (c: Conn) (buf: byte[]) (off: int) (len: int) : int =
    let mutable copied = 0
    while copied < len && c.Pending.Count > 0 do
        let head = c.Pending.[0]
        let avail = head.Length - c.PendingOff
        let n = min avail (len - copied)
        if n > 0 then Array.blit head c.PendingOff buf (off + copied) n
        copied <- copied + n
        c.PendingOff <- c.PendingOff + n
        if c.PendingOff = head.Length then
            zeroArray head
            c.Pending.RemoveAt 0
            c.PendingOff <- 0
    copied

let private supportedSuites =
    [ CipherSuite.TLS_AES_128_GCM_SHA256
      CipherSuite.TLS_AES_256_GCM_SHA384
      CipherSuite.TLS_CHACHA20_POLY1305_SHA256 ] @ tls12CipherSuites

let private supportedGroups =
    [ NamedGroup.x25519
      NamedGroup.secp256r1
      NamedGroup.secp384r1 ]

let private supportedSchemes =
    [ SignatureScheme.ecdsa_secp256r1_sha256
      SignatureScheme.ecdsa_secp384r1_sha384
      SignatureScheme.ecdsa_secp521r1_sha512
      SignatureScheme.rsa_pss_rsae_sha256
      SignatureScheme.rsa_pss_rsae_sha384
      SignatureScheme.rsa_pss_rsae_sha512
      SignatureScheme.rsa_pkcs1_sha256
      SignatureScheme.rsa_pkcs1_sha384
      SignatureScheme.rsa_pkcs1_sha512 ]

/// Perform a verified TLS 1.3 / 1.2 client handshake over an already connected WebNet socket.
/// Returns None on any handshake, certificate, clock, or I/O error (caller still owns `sock`).
let openClient (anchors: X509.Certificate list) (nowSec: unit -> int64) (sock: int) (host: string) : Conn option =
    let now = nowSec ()
    if List.isEmpty anchors || host.Length = 0 || host.Length > 253 || now <= 0L then
        putS "[TLS] missing trust anchors, host, or clock\n"
        None
    else
        try
            let verifyCert = X509.verifyCertSig primVerifier
            let cfg : ClientConfig =
                { ServerName = Some host
                  CipherSuites = supportedSuites
                  SupportedGroups = supportedGroups
                  SupportedSignatureSchemes = supportedSchemes
                  VerifyCertificate = fun chain ->
                      match X509.verifyChain verifyCert anchors now (Some host) chain with
                      | Ok _ -> true
                      | Error msg ->
                          putS "[TLS] cert rejected: "; putS msg; nl ()
                          false
                  ClientCertificate = None
                  KeyShareGroups = Some [ NamedGroup.x25519 ]
                  Resume = None
                  EarlyData = None }
            let tls = TlsConnection.CreateClient(provider, cfg, applicationProtocols = [ "http/1.1" ])
            let c =
                { Sock = sock; Tls = tls; RecvBuf = Array.zeroCreate<byte> 16384
                  Pending = ResizeArray<byte[]>(); PendingOff = 0
                  Connected = false; PeerClosed = false; Failed = false }
            let hello = tls.Start()
            if not (sendAll sock hello) then
                None
            else
                while not c.Connected && not c.Failed && not c.PeerClosed do
                    let n = WebNet.recv sock c.RecvBuf 0 c.RecvBuf.Length
                    if n <= 0 then
                        c.Failed <- true
                    else
                        let chunk = if n = c.RecvBuf.Length then c.RecvBuf else Array.sub c.RecvBuf 0 n
                        let res = tls.Receive chunk
                        processEvents c res
                if c.Connected && not c.Failed then Some c else None
        with ex ->
            putS "[TLS] exn: "; putS ex.Message; nl ()
            None

/// Encrypt and send up to `len` bytes of plaintext. Returns `len` on success, -1 on failure.
let write (c: Conn) (buf: byte[]) (off: int) (len: int) : int =
    if c.Failed || not c.Connected || len < 0 || off < 0 || off > buf.Length - len then -1
    elif len = 0 then 0
    else
        let mutable sent = 0
        let mutable ok = true
        while ok && sent < len do
            let n = min 16384 (len - sent)
            let chunk = if off + sent = 0 && n = buf.Length then buf else Array.sub buf (off + sent) n
            let wire = c.Tls.Send chunk
            if not (sendAll c.Sock wire) then
                c.Failed <- true
                ok <- false
            else
                sent <- sent + n
        if ok then sent else -1

/// Read decrypted plaintext. Returns >0 bytes, 0 ONLY on authenticated close_notify,
/// -11 (-EAGAIN) if wait=false and no plaintext is available yet, or -1 on error / truncated EOF.
let read (wait: bool) (c: Conn) (buf: byte[]) (off: int) (len: int) : int =
    if off < 0 || len < 0 || off > buf.Length - len then -1
    elif len = 0 then 0
    else
        let first = drainPending c buf off len
        if first > 0 then first
        elif c.PeerClosed then 0
        elif c.Failed then -1
        else
            let mutable done_ = false
            let mutable ret = if wait then -1 else -11
            while not done_ do
                let n =
                    if wait then WebNet.recv c.Sock c.RecvBuf 0 c.RecvBuf.Length
                    else WebNet.tryRecv c.Sock c.RecvBuf 0 c.RecvBuf.Length
                if n = -11 then
                    ret <- -11
                    done_ <- true
                elif n < 0 then
                    c.Failed <- true
                    ret <- -1
                    done_ <- true
                elif n = 0 then
                    // TCP FIN without TLS close_notify must fail closed.
                    c.Failed <- true
                    ret <- -1
                    done_ <- true
                else
                    let chunk = if n = c.RecvBuf.Length then c.RecvBuf else Array.sub c.RecvBuf 0 n
                    let res = c.Tls.Receive chunk
                    processEvents c res
                    let got = drainPending c buf off len
                    if got > 0 then
                        ret <- got
                        done_ <- true
                    elif c.PeerClosed then
                        ret <- 0
                        done_ <- true
                    elif c.Failed then
                        ret <- -1
                        done_ <- true
                    elif not wait then
                        // Keep draining any already-queued nonblocking ciphertext before returning -EAGAIN.
                        ()
            ret

/// Send TLS close_notify best-effort before the caller closes the underlying socket.
let close (c: Conn) =
    if c.Connected && not c.Failed then
        let wire = c.Tls.Close()
        if wire.Length > 0 then sendAll c.Sock wire |> ignore
    c.Failed <- true
    zeroArray c.RecvBuf
    for i = 0 to c.Pending.Count - 1 do zeroArray c.Pending.[i]
    c.Pending.Clear()
    c.PendingOff <- 0
