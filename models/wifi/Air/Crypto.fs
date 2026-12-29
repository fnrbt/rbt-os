/// IEEE 802.11 cryptographic primitives, per MPDU and with explicit inputs
/// (the caller owns PN/IPN state): CCMP-128/256, GCMP-128/256, BIP-CMAC-128,
/// BIP-GMAC-256, AES key wrap, PRF/KDF, PBKDF2 passphrase -> PMK.
/// References: IEEE 802.11-2020 12.5.3 (CCMP), 12.5.5 (GCMP), 12.5.4 (BIP),
/// 12.7.1.2 (PRF), 12.7.1.7.2 (KDF); RFC 3394 key wrap; RFC 4493 AES-CMAC.
namespace FakeWifi.Air

open System
open System.Security.Cryptography

module Pn =
    /// 48-bit PN from an 8-byte CCMP/GCMP header (ExtIV format).
    let ofHeader (h: byte[]) (off: int) : uint64 =
        uint64 h.[off] ||| (uint64 h.[off + 1] <<< 8) ||| (uint64 h.[off + 4] <<< 16)
        ||| (uint64 h.[off + 5] <<< 24) ||| (uint64 h.[off + 6] <<< 32) ||| (uint64 h.[off + 7] <<< 40)
    /// 8-byte CCMP/GCMP header for PN and key index.
    let toHeader (pn: uint64) (keyIdx: int) : byte[] =
        [| byte pn; byte (pn >>> 8); 0uy; byte (0x20 ||| ((keyIdx &&& 3) <<< 6))
           byte (pn >>> 16); byte (pn >>> 24); byte (pn >>> 32); byte (pn >>> 40) |]
    let keyIdx (h: byte[]) (off: int) = int (h.[off + 3] >>> 6) &&& 3
    let hasExtIv (h: byte[]) (off: int) = h.[off + 3] &&& 0x20uy <> 0uy
    /// PN as 6 big-endian bytes (nonce order).
    let bigEndian (pn: uint64) = Array.init 6 (fun i -> byte (pn >>> (8 * (5 - i))))

/// 802.11 MAC header geometry needed by the crypto (no full parser here).
module Hdr =
    let fc (f: byte[]) = int f.[0] ||| (int f.[1] <<< 8)
    let ftype (f: byte[]) = (int f.[0] >>> 2) &&& 3
    let isMgmt f = ftype f = 0
    let isData f = ftype f = 2
    let isQosData (f: byte[]) = isData f && (int f.[0] &&& 0x80) <> 0
    let hasA4 (f: byte[]) = isData f && (int f.[1] &&& 3) = 3
    /// header length incl. A4 / QoS / HT control
    let length (f: byte[]) =
        if ftype f = 1 then
            let sub = (int f.[0] >>> 4) &&& 0xF
            (match sub with 12 | 13 -> 10 | _ -> 16)
        else
            let mutable n = 24
            if hasA4 f then n <- n + 6
            if isQosData f then n <- n + 2
            if (int f.[1] &&& 0x80) <> 0 && (isQosData f || isMgmt f) then n <- n + 4
            n
    let tid (f: byte[]) =
        if isQosData f then int f.[(if hasA4 f then 30 else 24)] &&& 0xF else 0

module Ccmp =
    /// AAD (12.5.3.3.3).  `hdr` is the MPDU header (length Hdr.length).
    let aad (hdr: byte[]) : byte[] =
        let qos = Hdr.isQosData hdr
        let a4 = Hdr.hasA4 hdr
        let a = Array.zeroCreate<byte> (22 + (if a4 then 6 else 0) + (if qos then 2 else 0))
        let mutable fc = Hdr.fc hdr
        fc <- fc &&& ~~~(0x0800 ||| 0x1000 ||| 0x2000)            // retry, pwrmgt, moredata
        if not (Hdr.isMgmt hdr) then fc <- fc &&& ~~~0x0070        // data subtype bits 4-6
        if qos then fc <- fc &&& ~~~0x8000                          // order (HTC present)
        fc <- fc ||| 0x4000                                         // protected
        a.[0] <- byte fc; a.[1] <- byte (fc >>> 8)
        Array.blit hdr 4 a 2 18                                     // A1 A2 A3
        a.[20] <- hdr.[22] &&& 0x0Fuy; a.[21] <- 0uy                // SC: fragment number only
        let mutable o = 22
        if a4 then Array.blit hdr 24 a 22 6; o <- 28
        if qos then
            let q = if a4 then 30 else 24
            a.[o] <- hdr.[q] &&& 0x0Fuy; a.[o + 1] <- 0uy
        a
    /// 13-byte CCM nonce: priority/management flags | A2 | PN (big endian).
    let nonce (hdr: byte[]) (pn: uint64) : byte[] =
        let n = Array.zeroCreate<byte> 13
        let mgmt = if Hdr.isMgmt hdr then 0x10 else 0
        n.[0] <- byte (Hdr.tid hdr ||| mgmt)
        Array.blit hdr 10 n 1 6
        Array.blit (Pn.bigEndian pn) 0 n 7 6
        n
    /// Encrypt: returns CCMP header (8) + ciphertext + MIC (8 for a 16-byte key, 16 for 32).
    let encrypt (hdr: byte[]) (plain: byte[]) (key: byte[]) (pn: uint64) (keyIdx: int) : byte[] =
        let micLen = if key.Length = 32 then 16 else 8
        use c = new AesCcm(key)
        let ct = Array.zeroCreate<byte> plain.Length
        let tag = Array.zeroCreate<byte> micLen
        c.Encrypt(nonce hdr pn, plain, ct, tag, aad hdr)
        Array.concat [ Pn.toHeader pn keyIdx; ct; tag ]
    /// Decrypt `body` = CCMP header + ciphertext + MIC.  Returns (ok, pn, plaintext).
    let decrypt (hdr: byte[]) (body: byte[]) (key: byte[]) : bool * uint64 * byte[] =
        let micLen = if key.Length = 32 then 16 else 8
        if body.Length < 8 + micLen || not (Pn.hasExtIv body 0) then false, 0UL, [||]
        else
            let pn = Pn.ofHeader body 0
            let n = body.Length - 8 - micLen
            let pt = Array.zeroCreate<byte> n
            try
                use c = new AesCcm(key)
                c.Decrypt(nonce hdr pn, ReadOnlySpan(body, 8, n), ReadOnlySpan(body, 8 + n, micLen), Span pt, ReadOnlySpan(aad hdr))
                true, pn, pt
            with :? CryptographicException -> false, pn, [||]

module Gcmp =
    let aad = Ccmp.aad
    /// 12-byte GCM nonce: A2 | PN (big endian).
    let nonce (hdr: byte[]) (pn: uint64) : byte[] =
        let n = Array.zeroCreate<byte> 12
        Array.blit hdr 10 n 0 6
        Array.blit (Pn.bigEndian pn) 0 n 6 6
        n
    let encrypt (hdr: byte[]) (plain: byte[]) (key: byte[]) (pn: uint64) (keyIdx: int) : byte[] =
        use c = new AesGcm(key, 16)
        let ct = Array.zeroCreate<byte> plain.Length
        let tag = Array.zeroCreate<byte> 16
        c.Encrypt(nonce hdr pn, plain, ct, tag, aad hdr)
        Array.concat [ Pn.toHeader pn keyIdx; ct; tag ]
    let decrypt (hdr: byte[]) (body: byte[]) (key: byte[]) : bool * uint64 * byte[] =
        if body.Length < 24 || not (Pn.hasExtIv body 0) then false, 0UL, [||]
        else
            let pn = Pn.ofHeader body 0
            let n = body.Length - 24
            let pt = Array.zeroCreate<byte> n
            try
                use c = new AesGcm(key, 16)
                c.Decrypt(nonce hdr pn, ReadOnlySpan(body, 8, n), ReadOnlySpan(body, 8 + n, 16), Span pt, ReadOnlySpan(aad hdr))
                true, pn, pt
            with :? CryptographicException -> false, pn, [||]

module Cmac =
    let private ecb (key: byte[]) (blk: byte[]) =
        use a = Aes.Create()
        a.Key <- key
        a.EncryptEcb(blk, PaddingMode.None)
    let private dbl (b: byte[]) =
        let r = Array.zeroCreate<byte> 16
        for i in 0 .. 15 do
            r.[i] <- (b.[i] <<< 1) ||| (if i < 15 then b.[i + 1] >>> 7 else 0uy)
        if b.[0] &&& 0x80uy <> 0uy then r.[15] <- r.[15] ^^^ 0x87uy
        r
    /// AES-CMAC (RFC 4493), full 16-byte tag.
    let compute (key: byte[]) (msg: byte[]) : byte[] =
        use a = Aes.Create()
        a.Key <- key
        let enc (x: byte[]) = a.EncryptEcb(x, PaddingMode.None)
        let k1 = dbl (enc (Array.zeroCreate 16))
        let k2 = dbl k1
        let n = max 1 ((msg.Length + 15) / 16)
        let complete = msg.Length > 0 && msg.Length % 16 = 0
        let mutable x = Array.zeroCreate<byte> 16
        for i in 0 .. n - 1 do
            let blk = Array.zeroCreate<byte> 16
            let off = i * 16
            let len = min 16 (msg.Length - off)
            if len > 0 then Array.blit msg off blk 0 len
            if i = n - 1 then
                if complete then
                    for j in 0 .. 15 do blk.[j] <- blk.[j] ^^^ k1.[j]
                else
                    blk.[len] <- 0x80uy
                    for j in 0 .. 15 do blk.[j] <- blk.[j] ^^^ k2.[j]
            for j in 0 .. 15 do x.[j] <- x.[j] ^^^ blk.[j]
            x <- enc x
        ignore ecb
        x

/// BIP (12.5.4): MMIE = 76, len, KeyID(2), IPN(6 LE), MIC (8 CMAC-128 / 16 GMAC-256).
module Bip =
    let aad (hdr: byte[]) : byte[] =
        let a = Array.zeroCreate<byte> 20
        let fc = Hdr.fc hdr &&& ~~~(0x0800 ||| 0x1000 ||| 0x2000)
        a.[0] <- byte fc; a.[1] <- byte (fc >>> 8)
        Array.blit hdr 4 a 2 18
        a
    /// MMIE element with the MIC field zeroed.
    let mmie (keyId: int) (ipn: uint64) (micLen: int) : byte[] =
        let m = Array.zeroCreate<byte> (10 + micLen)
        m.[0] <- 76uy; m.[1] <- byte (8 + micLen)
        m.[2] <- byte keyId; m.[3] <- byte (keyId >>> 8)
        for i in 0 .. 5 do m.[4 + i] <- byte (ipn >>> (8 * i))
        m
    /// BIP-CMAC-128 MIC over hdr + body (body includes the MMIE with MIC zeroed).
    let cmac (hdr: byte[]) (bodyWithMmie: byte[]) (key: byte[]) : byte[] =
        (Cmac.compute key (Array.append (aad hdr) bodyWithMmie)).[0 .. 7]
    /// BIP-GMAC-256 MIC.
    let gmac (hdr: byte[]) (bodyWithMmie: byte[]) (key: byte[]) (ipn: uint64) : byte[] =
        let nonce = Array.append (hdr.[10 .. 15]) (Pn.bigEndian ipn)
        use g = new AesGcm(key, 16)
        let tag = Array.zeroCreate<byte> 16
        g.Encrypt(nonce, Array.empty<byte>, Array.empty<byte>, tag, Array.append (aad hdr) bodyWithMmie)
        tag
    /// Protect a group-addressed management frame body: returns body + MMIE (with MIC).
    let protect (hdr: byte[]) (body: byte[]) (key: byte[]) (keyId: int) (ipn: uint64) : byte[] =
        let micLen = if key.Length = 32 then 16 else 8
        let b = Array.append body (mmie keyId ipn micLen)
        let mic = if key.Length = 32 then gmac hdr b key ipn else cmac hdr b key
        Array.blit mic 0 b (b.Length - micLen) micLen
        b
    /// Verify; returns (ok, keyId, ipn).
    let verify (hdr: byte[]) (body: byte[]) (key: byte[]) : bool * int * uint64 =
        let micLen = if key.Length = 32 then 16 else 8
        let mlen = 10 + micLen
        if body.Length < mlen || body.[body.Length - mlen] <> 76uy then false, -1, 0UL
        else
            let o = body.Length - mlen
            let keyId = int body.[o + 2] ||| (int body.[o + 3] <<< 8)
            let mutable ipn = 0UL
            for i in 0 .. 5 do ipn <- ipn ||| (uint64 body.[o + 4 + i] <<< (8 * i))
            let z = Array.copy body
            Array.fill z (body.Length - micLen) micLen 0uy
            let mic = if key.Length = 32 then gmac hdr z key ipn else cmac hdr z key
            CryptographicOperations.FixedTimeEquals(ReadOnlySpan mic, ReadOnlySpan(body, body.Length - micLen, micLen)), keyId, ipn

module KeyWrap =
    let private iv = [| for _ in 1 .. 8 -> 0xA6uy |]
    /// RFC 3394 AES key wrap.
    let wrap (kek: byte[]) (plain: byte[]) : byte[] =
        use a = Aes.Create()
        a.Key <- kek
        let n = plain.Length / 8
        let r = Array.init n (fun i -> plain.[i * 8 .. i * 8 + 7])
        let mutable av = Array.copy iv
        for j in 0 .. 5 do
            for i in 0 .. n - 1 do
                let b = a.EncryptEcb(Array.append av r.[i], PaddingMode.None)
                let t = uint64 (n * j + i + 1)
                av <- b.[0 .. 7]
                for k in 0 .. 7 do av.[7 - k] <- av.[7 - k] ^^^ byte (t >>> (8 * k))
                r.[i] <- b.[8 .. 15]
        Array.concat (av :: List.ofArray r)
    /// RFC 3394 unwrap; None if the integrity check fails.
    let unwrap (kek: byte[]) (wrapped: byte[]) : byte[] option =
        use a = Aes.Create()
        a.Key <- kek
        let n = wrapped.Length / 8 - 1
        if n < 1 then None else
        let r = Array.init n (fun i -> wrapped.[(i + 1) * 8 .. (i + 1) * 8 + 7])
        let mutable av = wrapped.[0 .. 7]
        for j in 5 .. -1 .. 0 do
            for i in n - 1 .. -1 .. 0 do
                let t = uint64 (n * j + i + 1)
                let x = Array.copy av
                for k in 0 .. 7 do x.[7 - k] <- x.[7 - k] ^^^ byte (t >>> (8 * k))
                let b = a.DecryptEcb(Array.append x r.[i], PaddingMode.None)
                av <- b.[0 .. 7]
                r.[i] <- b.[8 .. 15]
        if av = iv then Some (Array.concat (List.ofArray r)) else None

module Kdf =
    /// 802.11 PRF-n (HMAC-SHA1), n in bits.
    let prfSha1 (key: byte[]) (label: string) (data: byte[]) (bits: int) : byte[] =
        let lab = Text.Encoding.ASCII.GetBytes label
        let out = Array.zeroCreate<byte> ((bits + 159) / 160 * 20)
        for i in 0 .. out.Length / 20 - 1 do
            let m = Array.concat [ lab; [| 0uy |]; data; [| byte i |] ]
            Array.blit (HMACSHA1.HashData(key, m)) 0 out (i * 20) 20
        out.[0 .. bits / 8 - 1]
    /// 802.11 KDF-Hash-Length (12.7.1.7.2) with SHA-256 / SHA-384.
    let kdf (hashBits: int) (key: byte[]) (label: string) (context: byte[]) (bits: int) : byte[] =
        let lab = Text.Encoding.ASCII.GetBytes label
        let hlen = hashBits / 8
        let iters = (bits + hashBits - 1) / hashBits
        let out = Array.zeroCreate<byte> (iters * hlen)
        for i in 1 .. iters do
            let m = Array.concat [ [| byte i; byte (i >>> 8) |]; lab; context; [| byte bits; byte (bits >>> 8) |] ]
            let h = if hashBits = 384 then HMACSHA384.HashData(key, m) else HMACSHA256.HashData(key, m)
            Array.blit h 0 out ((i - 1) * hlen) hlen
        out.[0 .. bits / 8 - 1]
    let kdfSha256 = kdf 256
    /// WPA passphrase -> PMK (PBKDF2-SHA1, 4096 iterations, 256 bits).
    let pskPmk (passphrase: string) (ssid: byte[]) : byte[] =
        Rfc2898DeriveBytes.Pbkdf2(Text.Encoding.UTF8.GetBytes passphrase, ssid, 4096, HashAlgorithmName.SHA1, 32)
    let private minMax (a: byte[]) (b: byte[]) =
        let c = compare (List.ofArray a) (List.ofArray b)
        if c <= 0 then a, b else b, a
    /// Pairwise key expansion: PTK = PRF/KDF(PMK, "Pairwise key expansion",
    /// min(AA,SPA) | max(AA,SPA) | min(ANonce,SNonce) | max(ANonce,SNonce)).
    /// sha256 selects KDF-SHA256 (AKM 6 PSK-SHA256, 8 SAE) instead of PRF-SHA1 (AKM 2).
    let ptk (sha256: bool) (pmk: byte[]) (aa: byte[]) (spa: byte[]) (anonce: byte[]) (snonce: byte[]) (bits: int) : byte[] =
        let a1, a2 = minMax aa spa
        let n1, n2 = minMax anonce snonce
        let data = Array.concat [ a1; a2; n1; n2 ]
        if sha256 then kdfSha256 pmk "Pairwise key expansion" data bits
        else prfSha1 pmk "Pairwise key expansion" data bits
    /// EAPOL-Key MIC per IEEE 802.11-2020 12.7.2 (Table 12-8):
    ///   ver 1 (TKIP): HMAC-MD5-128
    ///   ver 2 (AKM 1/2, PSK-SHA1): HMAC-SHA1-128
    ///   ver 3 (AKM 6, PSK-SHA256 / FT): AES-128-CMAC (16-byte KCK)
    ///   ver 0 (AKM-defined, e.g. AKM 8 SAE with CCMP/GCMP-128): AES-128-CMAC (16-byte KCK)
    /// Matches services/network/wpa.fs:wpKeyVer (2 for AKM 2, 3 for AKM 6, 0 for AKM 8) and wpMic.
    let eapolMic (kck: byte[]) (ver: int) (frame: byte[]) : byte[] =
        match ver with
        | 1 -> HMACMD5.HashData(kck, frame)
        | 2 -> (HMACSHA1.HashData(kck, frame)).[0 .. 15]
        | 0 | 3 ->
            if kck.Length <> 16 then
                invalidArg (nameof kck) $"AES-128-CMAC requires a 16-byte KCK for key descriptor version {ver}, got {kck.Length}"
            Cmac.compute kck frame
        | _ ->
            invalidArg (nameof ver) $"Unsupported EAPOL-Key descriptor version {ver}"
