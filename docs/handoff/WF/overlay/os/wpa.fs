[<AutoOpen>]
module Wpa

// ============================================================================
// Supplicant proc (track WF): WPA2-PSK and WPA3-SAE (group 19, hunting-and-
// pecking or hash-to-element), the 4-way handshake, GTK/IGTK, PMF.
// Talks only to wlan: wfSuppRing (in: start / SAE frames / EAPOL / stop) and
// wfSuppOut (out: SAE frames / EAPOL / keys / done).  Crypto: the compiler's
// crypto intrinsics (track C) through their KPtr twins (crypto*K).  All
// secrets live in one out-of-heap page pair that is wiped on stop.
// int32-clean (os/addr.fs): raw memory is KPtr, 48-bit counters are int64;
// ring items / buf handles stay int until M6.
// ============================================================================

// state page layout
let wpPw = 0            // password (64)
let wpSsid = 64         // ssid (32)
let wpApRsne = 96       // AP RSNE (96)
let wpOwnRsne = 192     // own RSNE (64)
let wpOwn = 256         // own MAC (6)
let wpAa = 264          // AP MAC (6)
let wpPmk = 272         // 32
let wpPtk = 304         // KCK 16 | KEK 16 | TK 16 (64)
let wpANonce = 368      // 32
let wpSNonce = 400      // 32
let wpPwe = 432         // 64
let wpRand = 496        // 32
let wpMask = 528        // 32
let wpScalar = 560      // own commit scalar (32)
let wpElem = 592        // own commit element (64)
let wpPScalar = 656     // peer scalar (32)
let wpPElem = 688       // peer element (64)
let wpKck = 752         // SAE KCK (32)
let wpTmp = 1024        // scratch (1024)
let wpTmp2 = 2048       // scratch (1024)
let wpAes = 3072        // AES context (1472 -> next page)
let wpBuf = 4096 + 1536 // frame build area (2048)

let mutable wpSt : KPtr = kptrNull
let mutable wpActive = 0
let mutable wpAkm = 0
let mutable wpMfp = 0
let mutable wpH2e = 0
let mutable wpPwLen = 0
let mutable wpSsidLen = 0
let mutable wpApRsneLen = 0
let mutable wpOwnRsneLen = 0
let mutable wpSendConfirm = 0
let mutable wpPtkOk = 0
let mutable wpDone = 0
let mutable wpFeat = 0

let wpTag () = putS "[WPA] "
let wpA (o: int) : KPtr = kAdd wpSt o

// ---------------------------------------------------------------- output to wlan
let wpOutData (kind: int) (src: KPtr) (len: int) (seq: int) (status: int) =
    let h = wfMsgAlloc kind len
    if h > 0 then
        let mutable m = kStruct<WsData> (wfBodyK h)
        m.len <- len
        m.seq <- seq
        m.status <- status
        if len > 0 then kCopy (wfTailK h) src len
        wfSend wfSuppOut h |> ignore

let wpOutKey (cipher: int) (idx: int) (flags: int) (key: KPtr) (klen: int) (rsc: int64) =
    let h = wfMsgAlloc wskSetKey klen
    if h > 0 then
        let mutable m = kStruct<WsKey> (wfBodyK h)
        m.cipher <- cipher
        m.keyIdx <- idx
        m.flags <- flags
        m.keyLen <- klen
        m.rsc <- rsc
        kCopy (wfTailK h) key klen
        wfSend wfSuppOut h |> ignore

let wpFinish (status: int) =
    wpDone <- 1
    wpTag ()
    putS (if status = 0 then "handshake complete\n" else "handshake FAILED\n")
    wpOutData wskDone kptrNull 0 0 status

// ---------------------------------------------------------------- SAE
let wpRandScalar (out: KPtr) =
    // uniform in [2, n-1]: 48 random bytes reduced mod n, retry if < 2
    let mutable ok = 0
    while ok = 0 do
        cryptoRandFillK (wpA wpTmp2) 48 0 |> ignore
        cryptoP256ReduceK out (wpA wpTmp2) 48 1 |> ignore
        ok <- cryptoP256ScalarCheckK out

let wpSaeCommit () =
    let own = wpA wpOwn
    let aa = wpA wpAa
    let ok =
        if wpH2e = 1 then
            let pt = wpA wpTmp
            if cryptoSaePtK pt (wpA wpSsid) wpSsidLen (wpA wpPw) wpPwLen kptrNull 0 wpFeat = 0 then 0
            else cryptoSaePweH2eK (wpA wpPwe) pt own aa wpFeat
        else cryptoSaePweHnpK (wpA wpPwe) (wpA wpPw) wpPwLen own aa wpFeat
    if ok = 0 then
        wpTag ()
        putS "no PWE\n"
        wpFinish 1
    else
        let mutable good = 0
        while good = 0 do
            wpRandScalar (wpA wpRand)
            wpRandScalar (wpA wpMask)
            cryptoP256ScalarAddK (wpA wpScalar) (wpA wpRand) (wpA wpMask) |> ignore
            good <- cryptoP256ScalarCheckK (wpA wpScalar)
        // element = -(mask * PWE)
        cryptoP256MulK (wpA wpTmp) (wpA wpMask) (wpA wpPwe) |> ignore
        cryptoP256NegK (wpA wpElem) (wpA wpTmp) |> ignore
        let b = wpA wpBuf
        kWr16le b 0 19
        kCopy (kAdd b 2) (wpA wpScalar) 32
        kCopy (kAdd b 34) (wpA wpElem) 64
        wpSendConfirm <- 0
        wpTag ()
        putS (if wpH2e = 1 then "SAE commit (H2E)\n" else "SAE commit\n")
        wpOutData wskSaeTx b 98 1 (if wpH2e = 1 then 126 else 0)

// confirm = HMAC-SHA256(KCK, sc || s1 || e1 || s2 || e2)
let wpConfirm (out: KPtr) (sc: int) (s1: KPtr) (e1: KPtr) (s2: KPtr) (e2: KPtr) =
    let m = wpA wpTmp2
    kWr16le m 0 sc
    kCopy (kAdd m 2) s1 32
    kCopy (kAdd m 34) e1 64
    kCopy (kAdd m 98) s2 32
    kCopy (kAdd m 130) e2 64
    cryptoHmacK 3 out (wpA wpKck) 32 m 194 wpFeat |> ignore

// Peer commit: derive KCK / PMK, send our confirm
let wpOnPeerCommit (p: KPtr) (len: int) =
    // group(2) [token] scalar(32) element(64): take the last 96 bytes
    if len < 98 || kRd16le p 0 <> 19 then wpFinish 1
    else
        let s = kAdd p (len - 96)
        kCopy (wpA wpPScalar) s 32
        kCopy (wpA wpPElem) (kAdd s 32) 64
        if cryptoP256ScalarCheckK (wpA wpPScalar) = 0 then wpFinish 1
        else
            // K = rand * (peer_scalar * PWE + peer_element)
            let t = wpA wpTmp
            let ok1 = cryptoP256MulK t (wpA wpPScalar) (wpA wpPwe)
            let ok2 = cryptoP256AddK (kAdd t 64) t (wpA wpPElem)
            let ok3 = cryptoP256MulK (kAdd t 128) (wpA wpRand) (kAdd t 64)
            if ok1 = 0 || ok2 = 0 || ok3 = 0 then wpFinish 1
            else
                // keyseed = HMAC-SHA256(0^32, k)
                let z = kAdd t 256
                kZero z 32
                let ks = kAdd t 320
                cryptoHmacK 3 ks z 32 (kAdd t 128) 32 wpFeat |> ignore
                let ctx = kAdd t 384
                cryptoP256ScalarAddK ctx (wpA wpScalar) (wpA wpPScalar) |> ignore
                let lbl = kAdd t 448
                let label = "SAE KCK and PMK"
                kPutAscii lbl label
                let kp = kAdd t 512
                cryptoWlanKdfK 3 kp 512 ks 32 lbl (label.Length) ctx 32 wpFeat |> ignore
                kCopy (wpA wpKck) kp 32
                kCopy (wpA wpPmk) (kAdd kp 32) 32
                kZero t 1024
                wpSendConfirm <- 1
                let b = wpA wpBuf
                kWr16le b 0 wpSendConfirm
                wpConfirm (kAdd b 2) wpSendConfirm (wpA wpScalar) (wpA wpElem) (wpA wpPScalar) (wpA wpPElem)
                wpTag ()
                putS "SAE confirm\n"
                wpOutData wskSaeTx b 34 2 0

let wpOnPeerConfirm (p: KPtr) (len: int) =
    if len < 34 then wpFinish 1
    else
        let sc = kRd16le p 0
        let exp = wpA wpTmp
        wpConfirm exp sc (wpA wpPScalar) (wpA wpPElem) (wpA wpScalar) (wpA wpElem)
        if cryptoCtEqK exp (kAdd p 2) 32 = 1 then
            wpTag ()
            putS "SAE authenticated\n"
            wpOutData wskSaeDone kptrNull 0 0 0
        else
            wpTag ()
            putS "SAE confirm mismatch\n"
            wpOutData wskSaeDone kptrNull 0 0 1

let wpOnSae (h: int) =
    let m = kStruct<WsData> (wfBodyK h)
    let p = wfTailK h
    if m.status <> 0 && m.status <> 126 then
        wpTag ()
        putS "SAE rejected, status "
        putd m.status
        nl ()
        wpOutData wskSaeDone kptrNull 0 0 m.status
    elif m.seq = 1 then wpOnPeerCommit p m.len
    elif m.seq = 2 then wpOnPeerConfirm p m.len

// ---------------------------------------------------------------- 4-way handshake
// EAPOL-Key offsets (from the 802.1X header)
let ekInfo = 5
let ekReplay = 9
let ekNonce = 17
let ekRsc = 65
let ekMic = 81
let ekDataLen = 97
let ekData = 99

// a < b as big-endian byte strings
let bytesLt (a: KPtr) (b: KPtr) (n: int) =
    let mutable r = 0
    let mutable i = 0
    while i < n do
        let x = kRd8 a i
        let y = kRd8 b i
        if x <> y then
            r <- (if x < y then 1 else 0)
            i <- n
        else i <- i + 1
    r

let wpSha1Akm () = if wpAkm = 2 then 1 else 0

// PTK from PMK, AA, SPA, ANonce, SNonce
let wpDerivePtk () =
    let d = wpA wpTmp
    let own = wpA wpOwn
    let aa = wpA wpAa
    let ownFirst = if bytesLt own aa 6 = 1 then 1 else 0
    kCopy d (if ownFirst = 1 then own else aa) 6
    kCopy (kAdd d 6) (if ownFirst = 1 then aa else own) 6
    let sn = wpA wpSNonce
    let an = wpA wpANonce
    let snFirst = if bytesLt sn an 32 = 1 then 1 else 0
    kCopy (kAdd d 12) (if snFirst = 1 then sn else an) 32
    kCopy (kAdd d 44) (if snFirst = 1 then an else sn) 32
    let lbl = wpA (wpTmp + 128)
    kPutAscii lbl "Pairwise key expansion"
    if wpSha1Akm () = 1 then cryptoWlanPrfK (wpA wpPtk) 48 (wpA wpPmk) 32 lbl 22 d 76 wpFeat |> ignore
    else cryptoWlanKdfK 3 (wpA wpPtk) 384 (wpA wpPmk) 32 lbl 22 d 76 wpFeat |> ignore

// MIC over the EAPOL frame (MIC field zeroed) into out (16 bytes)
let wpMic (out: KPtr) (f: KPtr) (len: int) =
    if wpSha1Akm () = 1 then
        let t = wpA wpTmp2
        cryptoHmacK 1 t (wpA wpPtk) 16 f len wpFeat |> ignore
        kCopy out t 16
    else
        cryptoAesInitK (wpA wpAes) (wpA wpPtk) 16 wpFeat |> ignore
        cryptoAesCmacK (wpA wpAes) out f len wpFeat |> ignore

let wpKeyVer () = if wpSha1Akm () = 1 then 2 else 0

// Build and send an EAPOL-Key frame: info, replay from rx frame, nonce, key data
let wpSendKey (info: int) (rx: KPtr) (nonce: KPtr) (data: KPtr) (dataLen: int) =
    let f = wpA wpBuf
    let len = ekData + dataLen
    kZero f len
    kWr8 f 0 2
    kWr8 f 1 3
    kWr16be f 2 (len - 4)
    kWr8 f 4 2
    kWr16be f ekInfo info
    kCopy (kAdd f ekReplay) (kAdd rx ekReplay) 8
    if nonce <> kptrNull then kCopy (kAdd f ekNonce) nonce 32
    kWr16be f ekDataLen dataLen
    if dataLen > 0 then kCopy (kAdd f ekData) data dataLen
    wpMic (kAdd f ekMic) f len
    wpOutData wskEapolTx f len 0 0

let wpCheckMic (f: KPtr) (len: int) =
    let saved = wpA (wpTmp2 + 512)
    kCopy saved (kAdd f ekMic) 16
    kZero (kAdd f ekMic) 16
    let calc = wpA (wpTmp2 + 544)
    wpMic calc f len
    kCopy (kAdd f ekMic) saved 16
    cryptoCtEqK calc saved 16

// KDEs in the decrypted key data: GTK (00-0F-AC:1), IGTK (00-0F-AC:9)
let wpInstallGroup (p: KPtr) (len: int) (rsc: int64) =
    let mutable o = 0
    while o + 2 <= len do
        let id = kRd8 p o
        let l = kRd8 p (o + 1)
        if id = 0xDD && l >= 6 && kRd8 p (o + 2) = 0 && kRd8 p (o + 3) = 0x0F && kRd8 p (o + 4) = 0xAC then
            let t = kRd8 p (o + 5)
            let d = kAdd p (o + 6)
            if t = 1 then
                let kid = kRd8 d 0 &&& 3
                wpTag ()
                putS "GTK id "
                putd kid
                nl ()
                wpOutKey wfCipherCcmp kid wfKeyGroup (kAdd d 2) (l - 6) rsc
            elif t = 9 then
                let kid = kRd16le d 0
                wpTag ()
                putS "IGTK id "
                putd kid
                nl ()
                wpOutKey wfCipherBipCmac kid wfKeyIgtk (kAdd d 8) (l - 12) (kRd48le d 2)
        if id = 0 && l = 0 then o <- len
        else o <- o + 2 + l

let wpOnM1 (f: KPtr) (len: int) =
    kCopy (wpA wpANonce) (kAdd f ekNonce) 32
    cryptoRandFillK (wpA wpSNonce) 32 0 |> ignore
    wpDerivePtk ()
    wpPtkOk <- 1
    wpTag ()
    putS "4-way M1 -> M2\n"
    wpSendKey (wpKeyVer () ||| 0x0008 ||| 0x0100) f (wpA wpSNonce) (wpA wpOwnRsne) wpOwnRsneLen

let wpOnM3 (f: KPtr) (len: int) =
    if wpPtkOk = 0 || kBytesEq (kAdd f ekNonce) (wpA wpANonce) 32 = 0 || wpCheckMic f len = 0 then
        wpTag ()
        putS "M3 rejected (MIC / ANonce)\n"
        wpFinish 2
    else
        let dl = kRd16be f ekDataLen
        let out = wpA wpTmp2
        cryptoAesInitK (wpA wpAes) (wpA (wpPtk + 16)) 16 wpFeat |> ignore
        let n = cryptoAesKeyUnwrapK (wpA wpAes) out (kAdd f ekData) dl wpFeat
        if n = 0 then
            wpTag ()
            putS "M3 key data unwrap failed\n"
            wpFinish 3
        else
            // the unwrapped copy lives in wpTmp2 (MIC scratch): move it first
            let kd = wpA wpTmp
            kCopy kd out n
            kZero out n
            wpTag ()
            putS "4-way M3 -> M4\n"
            // M4 goes out before the keys are installed (it travels unprotected)
            wpSendKey (wpKeyVer () ||| 0x0008 ||| 0x0100 ||| 0x0200) f kptrNull kptrNull 0
            wpOutKey wfCipherCcmp 0 wfKeyPairwise (wpA (wpPtk + 32)) 16 0L
            wpInstallGroup kd n (kRd48le f ekRsc)
            kZero kd n
            wpFinish 0

// Group key handshake (rekey): message 1 -> install GTK, answer message 2
let wpOnGroup1 (f: KPtr) (len: int) =
    if wpCheckMic f len = 1 then
        let dl = kRd16be f ekDataLen
        cryptoAesInitK (wpA wpAes) (wpA (wpPtk + 16)) 16 wpFeat |> ignore
        let n = cryptoAesKeyUnwrapK (wpA wpAes) (wpA wpTmp) (kAdd f ekData) dl wpFeat
        if n > 0 then
            wpInstallGroup (wpA wpTmp) n (kRd48le f ekRsc)
            kZero (wpA wpTmp) n
            wpSendKey (wpKeyVer () ||| 0x0100 ||| 0x0200) f kptrNull kptrNull 0

let wpOnEapol (h: int) =
    let m = kStruct<WsData> (wfBodyK h)
    let f = wfTailK h
    let len = m.len
    if len >= ekData && kRd8 f 1 = 3 then
        let info = kRd16be f ekInfo
        let pairwise = info &&& 0x0008
        let mic = info &&& 0x0100
        let ack = info &&& 0x0080
        if pairwise <> 0 && ack <> 0 && mic = 0 then wpOnM1 f len
        elif pairwise <> 0 && ack <> 0 && mic <> 0 then wpOnM3 f len
        elif pairwise = 0 && ack <> 0 && mic <> 0 then wpOnGroup1 f len

// ---------------------------------------------------------------- start / stop
let wpStop () =
    if wpSt <> kptrNull then kZero wpSt (4096 * 2)
    wpActive <- 0

let wpStart (h: int) =
    wpStop ()
    let m = kStruct<WsStart> (wfBodyK h)
    let t = wfTailK h
    wpAkm <- m.akm
    wpMfp <- m.mfp
    wpH2e <- m.h2e
    wpPwLen <- (if m.pwLen > 63 then 63 else m.pwLen)
    wpSsidLen <- (if m.ssidLen > 32 then 32 else m.ssidLen)
    wpApRsneLen <- (if m.apRsneLen > 96 then 96 else m.apRsneLen)
    wpOwnRsneLen <- (if m.ownRsneLen > 64 then 64 else m.ownRsneLen)
    kCopy (wpA wpPw) t wpPwLen
    kCopy (wpA wpSsid) (kAdd t m.pwLen) wpSsidLen
    kCopy (wpA wpApRsne) (kAdd t (m.pwLen + m.ssidLen)) wpApRsneLen
    kCopy (wpA wpOwnRsne) (kAdd t (m.pwLen + m.ssidLen + m.apRsneLen)) wpOwnRsneLen
    kMacPut wpSt wpOwn m.ownLo m.ownHi
    kMacPut wpSt wpAa m.bssidLo m.bssidHi
    wpPtkOk <- 0
    wpDone <- 0
    wpActive <- 1
    wpTag ()
    putS (if wpAkm = 8 then "start SAE\n" else "start PSK\n")
    if wpAkm = 8 then wpSaeCommit ()
    else
        let ss = wpA wpTmp
        kCopy ss (wpA wpSsid) wpSsidLen
        cryptoPbkdf2K 1 (wpA wpPmk) 32 (wpA wpPw) wpPwLen ss wpSsidLen 4096 wpFeat |> ignore

let wpOnMsg (h: int) =
    let k = wfKind h
    if k = wskStart then wpStart h
    elif k = wskStop then wpStop ()
    elif wpActive = 1 && k = wskSaeRx then wpOnSae h
    elif wpActive = 1 && k = wskEapolRx then wpOnEapol h
    bufRelease h

let wpaMain () =
    wpSt <- pageAllocContiguousK 2
    kZero wpSt (4096 * 2)
    wpFeat <- cryptoCpuFeatures ()
    wpTag ()
    putS "up\n"
    let mutable running = 1
    while running = 1 do
        let h = syncUs (Recv wfSuppRing) 1000000
        if h > 0 then wpOnMsg h

let wpaBoot () =
    spawnWith 0 0 50 (fun () -> wpaMain ()) |> ignore
