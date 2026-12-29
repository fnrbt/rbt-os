[<AutoOpen>]
module Wpa

// ============================================================================
// Supplicant proc (track WF): WPA2-PSK (AKM 2, AKM 6 SHA256+PMF) and WPA3-SAE
// (group 19, hunting-and-pecking or hash-to-element), the 4-way handshake, GTK/IGTK, PMF.
// Talks only to its wired station: start / SAE frames / EAPOL / stop in,
// SAE frames / EAPOL / keys / done out.  Crypto: the compiler's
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
let wpReplay = 784      // last accepted EAPOL replay counter (8)
let wpGtk = 800         // last installed GTK (16)
let wpIgtk = 816        // last installed IGTK (16)
let wpTmp = 1024        // scratch (1024)
let wpTmp2 = 2048       // scratch (1024)
let wpAes = 3072        // AES context (1472 -> next page)
let wpBuf = 4096 + 1536 // frame build area (2048)

type WpaState = {
    Output: SendEndpoint
    mutable Attempt: int
    mutable St: KPtr
    mutable Active: int
    mutable Akm: int
    mutable Mfp: int
    mutable H2e: int
    mutable PwLen: int
    mutable SsidLen: int
    mutable ApRsneLen: int
    mutable OwnRsneLen: int
    mutable SendConfirm: int
    mutable PtkOk: int
    mutable Done: int
    mutable Feat: int
    mutable SaeState: int
    mutable AntiClog: int
    mutable GtkId: int
    mutable IgtkId: int
}

let private newWpaState output =
    {
      Output = output
      Attempt = 0
      St = kptrNull
      Active = 0
      Akm = 0
      Mfp = 0
      H2e = 0
      PwLen = 0
      SsidLen = 0
      ApRsneLen = 0
      OwnRsneLen = 0
      SendConfirm = 0
      PtkOk = 0
      Done = 0
      Feat = 0
      SaeState = 0
      AntiClog = 0
      GtkId = -1
      IgtkId = -1
    }


let wpTag () = putS "[WPA] "
let wpA (state0: WpaState) (o: int) : KPtr = kAdd state0.St (o * 1<bytes>)

// wpStart rejects CPUs with neither instruction before starting the exchange.
let private wpRandom (state0: WpaState) (dst: KPtr) (length: int<bytes>) =
    cryptoRandFillK dst length (if state0.Feat &&& CRYPTO_FEAT_RDRAND <> 0 then 0 else 1)

// ---------------------------------------------------------------- output to wlan
let wpOutData (state0: WpaState) (kind: int) (src: KPtr) (len: int) (seq: int) (status: int) =
    if len < 0 || len > wfMaxTail || (len > 0 && kIsNull src) then 0
    else
        let h = wfMsgAlloc kind len
        if h > 0 then
            let mutable m = kStruct<WsData> (wfBody h)
            m.attempt <- state0.Attempt
            m.len <- len
            m.seq <- seq
            m.status <- status
            if len > 0 then kCopy (wfTailAddr h) src (len * 1<bytes>)
            if wfSend state0.Output h = 1 then 1 else 0
        else 0

let wpOutKey (state0: WpaState) (cipher: int) (idx: int) (flags: int) (key: KPtr) (klen: int) (rsc: int64) =
    if klen <= 0 || klen > wfMaxTail || kIsNull key || rsc < 0L || rsc > 0xFFFFFFFFFFFFL ||
       (flags <> wfKeyPairwise && flags <> wfKeyGroup && flags <> wfKeyIgtk) then 0
    else
        let h = wfMsgAlloc wskSetKey klen
        if h > 0 then
            let mutable m = kStruct<WsKey> (wfBody h)
            m.attempt <- state0.Attempt
            m.cipher <- cipher
            m.keyIdx <- idx
            m.flags <- flags
            m.keyLen <- klen
            m.rsc <- rsc
            kCopy (wfTailAddr h) key (klen * 1<bytes>)
            if wfSend state0.Output h = 1 then 1 else 0
        else 0

let wpFinish (state0: WpaState) (status: int) =
    state0.Done <- 1
    let isSaeFail = status <> 0 && state0.Akm = 8 && state0.SaeState < 3
    if status <> 0 then
        state0.Active <- 0
        state0.PtkOk <- 0
        state0.SaeState <- 0
        state0.AntiClog <- 0
        state0.SendConfirm <- 0
        state0.GtkId <- -1
        state0.IgtkId <- -1
        state0.PwLen <- 0
        state0.SsidLen <- 0
        state0.ApRsneLen <- 0
        state0.OwnRsneLen <- 0
        state0.Akm <- 0
        state0.Mfp <- 0
        state0.H2e <- 0
        if state0.St <> kptrNull then kZero state0.St ((4096 * 2) * 1<bytes>)
    wpTag ()
    putS (if status = 0 then "handshake complete\n" else "handshake FAILED\n")
    if isSaeFail then
        wpOutData state0 wskSaeDone kptrNull 0 0 status |> ignore
    else wpOutData state0 wskDone kptrNull 0 0 status |> ignore

// ---------------------------------------------------------------- SAE
let wpRandScalar (state0: WpaState) (out: KPtr) =
    // uniform in [2, n-1]: 48 random bytes reduced mod n, retry if < 2
    let tmp = wpA state0 wpTmp2
    let mutable ok = 0
    while ok = 0 do
        if wpRandom state0 tmp 48<bytes> <> 1 ||
           cryptoP256ReduceK out tmp 48<bytes> 1 <> 1 then
            kZero tmp 48<bytes>
            kZero out 32<bytes>
            ok <- -1
        else
            kZero tmp 48<bytes>
            ok <- (if cryptoP256ScalarCheckK out = 1 then 1 else 0)
            if ok = 0 then kZero out 32<bytes>
    ok

let wpSaeCommit (state0: WpaState) =
    let own = wpA state0 wpOwn
    let aa = wpA state0 wpAa
    let ok =
        if state0.H2e = 1 then
            let pt = wpA state0 wpTmp
            if cryptoSaePtK pt (wpA state0 wpSsid) (state0.SsidLen * 1<bytes>) (wpA state0 wpPw) (state0.PwLen * 1<bytes>) kptrNull 0<bytes> state0.Feat <> 1 then
                kZero pt 64<bytes>
                0
            else
                let pweOk = cryptoSaePweH2eK (wpA state0 wpPwe) pt own aa state0.Feat
                kZero pt 64<bytes>
                pweOk
        else cryptoSaePweHnpK (wpA state0 wpPwe) (wpA state0 wpPw) (state0.PwLen * 1<bytes>) own aa state0.Feat
    if ok <> 1 then
        kZero (wpA state0 wpPwe) 64<bytes>
        wpTag ()
        putS "no PWE\n"
        wpFinish state0 1
    else
        kZero (wpA state0 wpPw) 64<bytes>
        let mutable good = 0
        while good = 0 do
            if wpRandScalar state0 (wpA state0 wpRand) < 0 || wpRandScalar state0 (wpA state0 wpMask) < 0 then good <- -1
            elif cryptoP256ScalarAddK (wpA state0 wpScalar) (wpA state0 wpRand) (wpA state0 wpMask) <> 1 then good <- -1
            else good <- cryptoP256ScalarCheckK (wpA state0 wpScalar)
        if good < 0 then
            kZero (wpA state0 wpRand) 32<bytes>
            kZero (wpA state0 wpMask) 32<bytes>
            kZero (wpA state0 wpScalar) 32<bytes>
            kZero (wpA state0 wpPwe) 64<bytes>
            wpFinish state0 1
        else
            // element = -(mask * PWE)
            let t = wpA state0 wpTmp
            if cryptoP256MulK t (wpA state0 wpMask) (wpA state0 wpPwe) = 1 &&
               cryptoP256NegK (wpA state0 wpElem) t = 1 then
                kZero t 64<bytes>
                let b = wpA state0 wpBuf
                kWr16 b 0<bytes> 19
                kCopy (kAdd b 2<bytes>) (wpA state0 wpScalar) 32<bytes>
                kCopy (kAdd b 34<bytes>) (wpA state0 wpElem) 64<bytes>
                state0.SendConfirm <- 0
                state0.SaeState <- 1
                wpTag ()
                putS (if state0.H2e = 1 then "SAE commit (H2E)\n" else "SAE commit\n")
                if wpOutData state0 wskSaeTx b 98 1 (if state0.H2e = 1 then 126 else 0) <> 1 then
                    wpFinish state0 1
            else
                kZero t 64<bytes>
                kZero (wpA state0 wpElem) 64<bytes>
                kZero (wpA state0 wpScalar) 32<bytes>
                kZero (wpA state0 wpMask) 32<bytes>
                kZero (wpA state0 wpRand) 32<bytes>
                kZero (wpA state0 wpPwe) 64<bytes>
                wpTag ()
                putS "SAE commit failed\n"
                wpFinish state0 1

// confirm = HMAC-SHA256(KCK, sc || s1 || e1 || s2 || e2); returns 1 on success, 0 on failure.
let wpConfirm (state0: WpaState) (out: KPtr) (sc: int) (s1: KPtr) (e1: KPtr) (s2: KPtr) (e2: KPtr) =
    let m = wpA state0 wpTmp2
    kWr16 m 0<bytes> sc
    kCopy (kAdd m 2<bytes>) s1 32<bytes>
    kCopy (kAdd m 34<bytes>) e1 64<bytes>
    kCopy (kAdd m 98<bytes>) s2 32<bytes>
    kCopy (kAdd m 130<bytes>) e2 64<bytes>
    let ok = cryptoHmacK 3 out (wpA state0 wpKck) 32<bytes> m 194<bytes> state0.Feat = 32
    kZero m 194<bytes>
    if ok then 1
    else
        kZero out 32<bytes>
        0

let private wpMaxAntiClog = 2

// Anti-clogging token retry (IEEE 802.11-2020 12.4.4.2.2 / 12.4.8.6.4):
// HnP: group(2) || token; H2E: group(2) || ext-IE(255, 1+tlen, 93, token).
let private wpOnAntiClog (state0: WpaState) (p: KPtr) (len: int) =
    if state0.AntiClog < wpMaxAntiClog && len > 2 && kRd16 p 0<bytes> = 19 then
        let b = wpA state0 wpBuf
        if state0.H2e = 1 then
            let elen = if len >= 6 then kRd8 p 3<bytes> else 0
            if len >= 6 && kRd8 p 2<bytes> = 255 && kRd8 p 4<bytes> = 93 && elen >= 2 && 4 + elen = len && 98 + 2 + elen <= 512 then
                state0.AntiClog <- state0.AntiClog + 1
                kWr16 b 0<bytes> 19
                kCopy (kAdd b 2<bytes>) (wpA state0 wpScalar) 32<bytes>
                kCopy (kAdd b 34<bytes>) (wpA state0 wpElem) 64<bytes>
                kCopy (kAdd b 98<bytes>) (kAdd p 2<bytes>) ((2 + elen) * 1<bytes>)
                wpTag ()
                putS "SAE anti-clog retry (H2E)\n"
                if wpOutData state0 wskSaeTx b (98 + 2 + elen) 1 126 <> 1 then
                    wpFinish state0 1
        else
            let tlen = len - 2
            if tlen <= 256 then
                state0.AntiClog <- state0.AntiClog + 1
                kWr16 b 0<bytes> 19
                kCopy (kAdd b 2<bytes>) (kAdd p 2<bytes>) (tlen * 1<bytes>)
                kCopy (kAdd b ((2 + tlen) * 1<bytes>)) (wpA state0 wpScalar) 32<bytes>
                kCopy (kAdd b ((34 + tlen) * 1<bytes>)) (wpA state0 wpElem) 64<bytes>
                wpTag ()
                putS "SAE anti-clog retry\n"
                if wpOutData state0 wskSaeTx b (98 + tlen) 1 0 <> 1 then
                    wpFinish state0 1

// Peer commit: derive KCK / PMK, send our confirm; forged/invalid frames drop silently.
let wpOnPeerCommit (state0: WpaState) (p: KPtr) (len: int) =
    // HnP: group(2) [token] scalar(32) element(64); H2E: group(2) scalar(32) element(64) [exts]
    if len >= 98 && kRd16 p 0<bytes> = 19 then
        let s = if state0.H2e = 1 then kAdd p 2<bytes> else kAdd p ((len - 96) * 1<bytes>)
        let t = wpA state0 wpTmp
        let ps = kAdd t 640<bytes>
        let pe = kAdd t 672<bytes>
        kCopy ps s 32<bytes>
        kCopy pe (kAdd s 32<bytes>) 64<bytes>
        if cryptoP256ScalarCheckK ps = 1 &&
           not (kEq ps (wpA state0 wpScalar) 32<bytes> && kEq pe (wpA state0 wpElem) 64<bytes>) then
            // K = rand * (peer_scalar * PWE + peer_element)
            let ok1 = cryptoP256MulK t ps (wpA state0 wpPwe)
            let ok2 = if ok1 = 1 then cryptoP256AddK (kAdd t 64<bytes>) t pe else 0
            let ok3 = if ok2 = 1 then cryptoP256MulK (kAdd t 128<bytes>) (wpA state0 wpRand) (kAdd t 64<bytes>) else 0
            if ok1 = 1 && ok2 = 1 && ok3 = 1 then
                // keyseed = HMAC-SHA256(0^32, k)
                let z = kAdd t 256<bytes>
                kZero z 32<bytes>
                let ks = kAdd t 320<bytes>
                let ctx = kAdd t 384<bytes>
                let lbl = kAdd t 448<bytes>
                let kp = kAdd t 512<bytes>
                let label = "SAE KCK and PMK"
                let ksOk = cryptoHmacK 3 ks z 32<bytes> (kAdd t 128<bytes>) 32<bytes> state0.Feat = 32
                let kdfOk =
                    if ksOk && cryptoP256ScalarAddK ctx (wpA state0 wpScalar) ps = 1 then
                        strCopyBytes label lbl 15<bytes> |> ignore
                        cryptoWlanKdfK 3 kp 512 ks 32<bytes> lbl (label.Length * 1<bytes>) ctx 32<bytes> state0.Feat = 64
                    else false
                if kdfOk then
                    kCopy (wpA state0 wpPScalar) ps 32<bytes>
                    kCopy (wpA state0 wpPElem) pe 64<bytes>
                    kCopy (wpA state0 wpKck) kp 32<bytes>
                    kCopy (wpA state0 wpPmk) (kAdd kp 32<bytes>) 32<bytes>
                    kZero t 1024<bytes>
                    let b = wpA state0 wpBuf
                    let nextSc = 1
                    kWr16 b 0<bytes> nextSc
                    if wpConfirm state0 (kAdd b 2<bytes>) nextSc (wpA state0 wpScalar) (wpA state0 wpElem) (wpA state0 wpPScalar) (wpA state0 wpPElem) = 1 then
                        state0.SendConfirm <- nextSc
                        state0.SaeState <- 2
                        wpTag ()
                        putS "SAE confirm\n"
                        if wpOutData state0 wskSaeTx b 34 2 0 <> 1 then
                            kZero b 34<bytes>
                            wpFinish state0 1
                    else
                        kZero b 34<bytes>
                        kZero (wpA state0 wpKck) 32<bytes>
                        kZero (wpA state0 wpPmk) 32<bytes>
                        kZero (wpA state0 wpPScalar) 32<bytes>
                        kZero (wpA state0 wpPElem) 64<bytes>
                        wpTag ()
                        putS "SAE confirm failed\n"
                        wpFinish state0 1
                else
                    kZero t 1024<bytes>
                    wpTag ()
                    putS "SAE key derivation failed\n"
                    wpFinish state0 1
            else kZero t 1024<bytes>
        else kZero ps 96<bytes>

let wpOnPeerConfirm (state0: WpaState) (p: KPtr) (len: int) =
    if len >= 34 && state0.SendConfirm > 0 then
        let sc = kRd16 p 0<bytes>
        if sc > 0 then
            let exp = wpA state0 wpTmp
            if wpConfirm state0 exp sc (wpA state0 wpPScalar) (wpA state0 wpPElem) (wpA state0 wpScalar) (wpA state0 wpElem) = 1 &&
               cryptoCtEqK exp (kAdd p 2<bytes>) 32<bytes> = 1 then
                kZero exp 32<bytes>
                if wpOutData state0 wskSaeDone kptrNull 0 0 0 = 1 then
                    state0.SaeState <- 3
                    kZero (wpA state0 wpPw) 64<bytes>
                    kZero (wpA state0 wpPwe) ((wpReplay - wpPwe) * 1<bytes>)
                    wpTag ()
                    putS "SAE authenticated\n"
                else
                    wpFinish state0 1
            else
                kZero exp 32<bytes>

let wpOnSae (state0: WpaState) (h: int) =
    if state0.Done = 0 then
        let m = kStruct<WsData> (wfBody h)
        let p = wfTailAddr h
        if state0.Akm = 8 && m.len >= 0 && m.len <= bufLen h - wfTail && m.status >= 0 && m.status <= 0xFFFF then
            if m.status = 76 then
                if m.seq = 1 && state0.SaeState = 1 then wpOnAntiClog state0 p m.len
            elif m.status <> 0 && m.status <> 126 then
                if (m.seq = 1 && state0.SaeState = 1) || (m.seq = 2 && state0.SaeState = 2) then
                    state0.Done <- 1
                    state0.Active <- 0
                    state0.PtkOk <- 0
                    state0.SaeState <- 0
                    state0.AntiClog <- 0
                    state0.SendConfirm <- 0
                    state0.GtkId <- -1
                    state0.IgtkId <- -1
                    state0.PwLen <- 0
                    state0.SsidLen <- 0
                    state0.ApRsneLen <- 0
                    state0.OwnRsneLen <- 0
                    state0.Akm <- 0
                    state0.Mfp <- 0
                    state0.H2e <- 0
                    if state0.St <> kptrNull then kZero state0.St ((4096 * 2) * 1<bytes>)
                    wpTag ()
                    putS "SAE rejected, status "
                    putd m.status
                    nl ()
                    wpOutData state0 wskSaeDone kptrNull 0 0 m.status |> ignore
            else
                let commitStatus = if state0.H2e = 1 then 126 else 0
                if m.seq = 1 && state0.SaeState = 1 && m.status = commitStatus then wpOnPeerCommit state0 p m.len
                elif m.seq = 2 && state0.SaeState = 2 && m.status = 0 then wpOnPeerConfirm state0 p m.len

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
    if n <= 0 || kIsNull a || kIsNull b then 0
    else
        let mutable r = 0
        let mutable i = 0
        while i < n do
            let x = kRd8 a (i * 1<bytes>)
            let y = kRd8 b (i * 1<bytes>)
            if x <> y then
                r <- (if x < y then 1 else 0)
                i <- n
            else i <- i + 1
        r

let wpSha1Akm (state0: WpaState) = if state0.Akm = 2 then 1 else 0

// PTK from PMK, AA, SPA, ANonce, SNonce; returns 1 on success, 0 on failure.
let wpDerivePtk (state0: WpaState) =
    let d = wpA state0 wpTmp
    let own = wpA state0 wpOwn
    let aa = wpA state0 wpAa
    let ownFirst = if bytesLt own aa 6 = 1 then 1 else 0
    kCopy d (if ownFirst = 1 then own else aa) 6<bytes>
    kCopy (kAdd d 6<bytes>) (if ownFirst = 1 then aa else own) 6<bytes>
    let sn = wpA state0 wpSNonce
    let an = wpA state0 wpANonce
    let snFirst = if bytesLt sn an 32 = 1 then 1 else 0
    kCopy (kAdd d 12<bytes>) (if snFirst = 1 then sn else an) 32<bytes>
    kCopy (kAdd d 44<bytes>) (if snFirst = 1 then an else sn) 32<bytes>
    let lbl = wpA state0 (wpTmp + 128)
    strCopyBytes "Pairwise key expansion" lbl 22<bytes> |> ignore
    let ptk = wpA state0 wpPtk
    let ok =
        if wpSha1Akm state0 = 1 then
            cryptoWlanPrfK ptk 48<bytes> (wpA state0 wpPmk) 32<bytes> lbl 22<bytes> d 76<bytes> state0.Feat = 48
        else
            cryptoWlanKdfK 3 ptk 384 (wpA state0 wpPmk) 32<bytes> lbl 22<bytes> d 76<bytes> state0.Feat = 48
    kZero d 76<bytes>
    kZero lbl 22<bytes>
    if ok then 1
    else
        kZero ptk 64<bytes>
        0

// MIC over the EAPOL frame (MIC field zeroed) into out (16 bytes); returns 1 on success, 0 on failure.
let wpMic (state0: WpaState) (out: KPtr) (f: KPtr) (len: int) =
    if wpSha1Akm state0 = 1 then
        let t = wpA state0 wpTmp2
        if cryptoHmacK 1 t (wpA state0 wpPtk) 16<bytes> f (len * 1<bytes>) state0.Feat = 20 then
            kCopy out t 16<bytes>
            kZero t 20<bytes>
            1
        else
            kZero t 20<bytes>
            kZero out 16<bytes>
            0
    else
        let aes = wpA state0 wpAes
        let ok = cryptoAesInitK aes (wpA state0 wpPtk) 16<bytes> state0.Feat > 0 &&
                 cryptoAesCmacK aes out f (len * 1<bytes>) state0.Feat = 16
        kZero aes 1472<bytes>
        if ok then 1
        else
            kZero out 16<bytes>
            0

let wpKeyVer (state0: WpaState) =
    if state0.Akm = 2 then 2
    elif state0.Akm = 6 then 3
    else 0

// Build and send an EAPOL-Key frame: info, replay from rx frame, nonce, key data
let wpSendKey (state0: WpaState) (info: int) (rx: KPtr) (nonce: KPtr) (data: KPtr) (dataLen: int) =
    if kIsNull rx || dataLen < 0 || ekData + dataLen > wfMaxTail || (dataLen > 0 && kIsNull data) then 0
    else
        let f = wpA state0 wpBuf
        let len = ekData + dataLen
        kZero f (len * 1<bytes>)
        kWr8 f 0<bytes> 2
        kWr8 f 1<bytes> 3
        setBe16 f 2<bytes> (len - 4)
        kWr8 f 4<bytes> 2
        setBe16 f (ekInfo * 1<bytes>) info
        kCopy (kAdd f (ekReplay * 1<bytes>)) (kAdd rx (ekReplay * 1<bytes>)) 8<bytes>
        if nonce <> kptrNull then kCopy (kAdd f (ekNonce * 1<bytes>)) nonce 32<bytes>
        setBe16 f (ekDataLen * 1<bytes>) dataLen
        if dataLen > 0 then kCopy (kAdd f (ekData * 1<bytes>)) data (dataLen * 1<bytes>)
        if wpMic state0 (kAdd f (ekMic * 1<bytes>)) f len = 1 then
            if wpOutData state0 wskEapolTx f len 0 0 = 1 then 1
            else
                kZero f (len * 1<bytes>)
                wpTag ()
                putS "EAPOL send failed\n"
                0
        else
            kZero f (len * 1<bytes>)
            wpTag ()
            putS "MIC computation failed\n"
            0

let wpCheckMic (state0: WpaState) (f: KPtr) (len: int) =
    if kIsNull f || len < ekData then 0
    else
        let saved = wpA state0 (wpTmp2 + 512)
        kCopy saved (kAdd f (ekMic * 1<bytes>)) 16<bytes>
        kZero (kAdd f (ekMic * 1<bytes>)) 16<bytes>
        let calc = wpA state0 (wpTmp2 + 544)
        let ok =
            if wpMic state0 calc f len = 1 then cryptoCtEqK calc saved 16<bytes>
            else 0
        kCopy (kAdd f (ekMic * 1<bytes>)) saved 16<bytes>
        kZero calc 16<bytes>
        kZero saved 16<bytes>
        ok

// KDEs in the decrypted key data: GTK (00-0F-AC:1), IGTK (00-0F-AC:9)
// Validate all KDEs and return bitmask (1 = GTK, 2 = IGTK), or 0 on any invalid/truncated entry.
let wpValidateGroupKdes (state0: WpaState) (p: KPtr) (len: int) =
    if kIsNull p || len <= 0 then 0
    else
        let mutable ok = 1
        let mutable mask = 0
        let mutable o = 0
        while ok = 1 && o + 2 <= len do
            let id = kRd8 p (o * 1<bytes>)
            let l = kRd8 p ((o + 1) * 1<bytes>)
            if o + 2 + l > len then
                ok <- 0
                o <- len
            elif id = 0xDD && l >= 6 && kRd8 p ((o + 2) * 1<bytes>) = 0 && kRd8 p ((o + 3) * 1<bytes>) = 0x0F && kRd8 p ((o + 4) * 1<bytes>) = 0xAC then
                let t = kRd8 p ((o + 5) * 1<bytes>)
                let d = kAdd p ((o + 6) * 1<bytes>)
                if t = 1 then
                    if l <> 22 then ok <- 0
                    else mask <- mask ||| 1
                elif t = 9 then
                    if l <> 28 then ok <- 0
                    else
                        let kid = kRd16 d 0<bytes>
                        if kid < 4 || kid > 5 || state0.Mfp = 0 then ok <- 0
                        else mask <- mask ||| 2
            if id = 0 && l = 0 then o <- len
            else o <- o + 2 + l
        if ok = 1 then mask else 0

// Returns 1 if all matching KDEs succeeded (or were already installed), 0 on failure.
let wpInstallGroup (state0: WpaState) (p: KPtr) (len: int) (rsc: int64) =
    if kIsNull p || len <= 0 then 0
    else
        let mutable ok = 1
        let mutable seen = 0
        let mutable o = 0
        // Pass 1: validate all KDEs before installing any key or mutating state.
        while ok = 1 && o + 2 <= len do
            let id = kRd8 p (o * 1<bytes>)
            let l = kRd8 p ((o + 1) * 1<bytes>)
            if o + 2 + l > len then
                ok <- 0
                o <- len
            elif id = 0xDD && l >= 6 && kRd8 p ((o + 2) * 1<bytes>) = 0 && kRd8 p ((o + 3) * 1<bytes>) = 0x0F && kRd8 p ((o + 4) * 1<bytes>) = 0xAC then
                let t = kRd8 p ((o + 5) * 1<bytes>)
                let d = kAdd p ((o + 6) * 1<bytes>)
                if t = 1 then
                    if l <> 22 then ok <- 0
                    else seen <- seen + 1
                elif t = 9 then
                    if l <> 28 then ok <- 0
                    else
                        let kid = kRd16 d 0<bytes>
                        if kid < 4 || kid > 5 then ok <- 0
                        elif state0.Mfp = 0 then ok <- 0
                        else seen <- seen + 1
            if id = 0 && l = 0 then o <- len
            else o <- o + 2 + l
        // Pass 2: install validated KDEs.
        if ok = 1 && seen > 0 then
            o <- 0
            while ok = 1 && o + 2 <= len do
                let id = kRd8 p (o * 1<bytes>)
                let l = kRd8 p ((o + 1) * 1<bytes>)
                if o + 2 + l > len then
                    ok <- 0
                    o <- len
                elif id = 0xDD && l >= 6 && kRd8 p ((o + 2) * 1<bytes>) = 0 && kRd8 p ((o + 3) * 1<bytes>) = 0x0F && kRd8 p ((o + 4) * 1<bytes>) = 0xAC then
                    let t = kRd8 p ((o + 5) * 1<bytes>)
                    let d = kAdd p ((o + 6) * 1<bytes>)
                    if t = 1 then
                        let kid = kRd8 d 0<bytes> &&& 3
                        wpTag ()
                        putS "GTK id "
                        putd kid
                        nl ()
                        if kid <> state0.GtkId || not (kEq (wpA state0 wpGtk) (kAdd d 2<bytes>) 16<bytes>) then
                            if wpOutKey state0 wfCipherCcmp kid wfKeyGroup (kAdd d 2<bytes>) (l - 6) rsc = 1 then
                                kCopy (wpA state0 wpGtk) (kAdd d 2<bytes>) 16<bytes>
                                state0.GtkId <- kid
                            else ok <- 0
                    elif t = 9 then
                        let kid = kRd16 d 0<bytes>
                        wpTag ()
                        putS "IGTK id "
                        putd kid
                        nl ()
                        if kid <> state0.IgtkId || not (kEq (wpA state0 wpIgtk) (kAdd d 8<bytes>) 16<bytes>) then
                            let ipn = int64 (kRd32 d 2<bytes>) &&& 0xffffffffL ||| (int64 (kRd16 d 6<bytes>) <<< 32)
                            if wpOutKey state0 wfCipherBipCmac kid wfKeyIgtk (kAdd d 8<bytes>) (l - 12) ipn = 1 then
                                kCopy (wpA state0 wpIgtk) (kAdd d 8<bytes>) 16<bytes>
                                state0.IgtkId <- kid
                            else ok <- 0
                if id = 0 && l = 0 then o <- len
                else o <- o + 2 + l
        if ok = 1 && seen > 0 then 1 else 0

let wpOnM1 (state0: WpaState) (f: KPtr) (len: int) =
    if wpRandom state0 (wpA state0 wpSNonce) 32<bytes> <> 1 then wpFinish state0 1
    else
        kCopy (wpA state0 wpReplay) (kAdd f (ekReplay * 1<bytes>)) 8<bytes>
        kCopy (wpA state0 wpANonce) (kAdd f (ekNonce * 1<bytes>)) 32<bytes>
        if wpDerivePtk state0 = 1 then
            state0.PtkOk <- 1
            wpTag ()
            putS "4-way M1 -> M2\n"
            if wpSendKey state0 (wpKeyVer state0 ||| 0x0008 ||| 0x0100) f (wpA state0 wpSNonce) (wpA state0 wpOwnRsne) state0.OwnRsneLen = 0 then
                state0.PtkOk <- 0
                kZero (wpA state0 wpPtk) 64<bytes>
                wpFinish state0 1
        else
            state0.PtkOk <- 0
            wpTag ()
            putS "PTK derivation failed\n"
            wpFinish state0 1

let wpOnM3 (state0: WpaState) (f: KPtr) (len: int) =
    // Forged M3 (bad MIC or wrong ANonce) is silently dropped without tearing down the handshake.
    if state0.PtkOk = 1 && kEq (kAdd f (ekNonce * 1<bytes>)) (wpA state0 wpANonce) 32<bytes> && wpCheckMic state0 f len = 1 then
        let dl = be16 f (ekDataLen * 1<bytes>)
        let out = wpA state0 wpTmp2
        let aes = wpA state0 wpAes
        let n =
            if cryptoAesInitK aes (wpA state0 (wpPtk + 16)) 16<bytes> state0.Feat > 0 then
                cryptoAesKeyUnwrapK aes out (kAdd f (ekData * 1<bytes>)) (dl * 1<bytes>) state0.Feat
            else 0
        kZero aes 1472<bytes>
        if n <= 0 || n <> dl - 8 then
            kZero out (dl * 1<bytes>)
            wpTag ()
            putS "M3 key data unwrap failed\n"
            wpFinish state0 3
        else
            // the unwrapped copy lives in wpTmp2 (MIC scratch): move it first
            let kd = wpA state0 wpTmp
            kCopy kd out (n * 1<bytes>)
            kZero out (n * 1<bytes>)
            let rsne = ieFind kd n ieRsn
            if kIsNull rsne || int (kRd8 rsne 1<bytes>) + 2 <> state0.ApRsneLen ||
               not (kEq rsne (wpA state0 wpApRsne) (state0.ApRsneLen * 1<bytes>)) then
                kZero kd (n * 1<bytes>)
                wpFinish state0 3
            else
                // Validate GTK/IGTK KDEs before sending M4 or installing PTK.
                let kdeMask = wpValidateGroupKdes state0 kd n
                if (kdeMask &&& 1) = 0 || (state0.Mfp > 0 && (kdeMask &&& 2) = 0) then
                    kZero kd (n * 1<bytes>)
                    wpTag ()
                    putS "M3 invalid group KDE\n"
                    wpFinish state0 3
                else
                    wpTag ()
                    putS "4-way M3 -> M4\n"
                    // M4 goes out before the keys are installed (it travels unprotected)
                    if wpSendKey state0 (wpKeyVer state0 ||| 0x0008 ||| 0x0100 ||| 0x0200) f kptrNull kptrNull 0 = 1 then
                        let ptkSent = wpOutKey state0 wfCipherCcmp 0 wfKeyPairwise (wpA state0 (wpPtk + 32)) 16 0L
                        let grpOk =
                            if ptkSent = 1 then
                                wpInstallGroup state0 kd n (int64 (kRd32 f (ekRsc * 1<bytes>)) &&& 0xffffffffL ||| (int64 (kRd16 f ((ekRsc + 4) * 1<bytes>)) <<< 32))
                            else 0
                        kZero kd (n * 1<bytes>)
                        if ptkSent = 1 && grpOk = 1 then
                            kCopy (wpA state0 wpReplay) (kAdd f (ekReplay * 1<bytes>)) 8<bytes>
                            wpFinish state0 0
                        else
                            wpTag ()
                            putS "M3 key install failed\n"
                            wpFinish state0 3
                    else
                        kZero kd (n * 1<bytes>)
                        wpFinish state0 3

// Group key handshake (rekey): message 1 -> install GTK, answer message 2
let wpOnGroup1 (state0: WpaState) (f: KPtr) (len: int) =
    if wpCheckMic state0 f len = 1 then
        let dl = be16 f (ekDataLen * 1<bytes>)
        let aes = wpA state0 wpAes
        let n =
            if cryptoAesInitK aes (wpA state0 (wpPtk + 16)) 16<bytes> state0.Feat > 0 then
                cryptoAesKeyUnwrapK aes (wpA state0 wpTmp) (kAdd f (ekData * 1<bytes>)) (dl * 1<bytes>) state0.Feat
            else 0
        kZero aes 1472<bytes>
        if n > 0 && n = dl - 8 then
            let grpOk = wpInstallGroup state0 (wpA state0 wpTmp) n (int64 (kRd32 f (ekRsc * 1<bytes>)) &&& 0xffffffffL ||| (int64 (kRd16 f ((ekRsc + 4) * 1<bytes>)) <<< 32))
            kZero (wpA state0 wpTmp) (n * 1<bytes>)
            if grpOk = 1 && wpSendKey state0 (wpKeyVer state0 ||| 0x0100 ||| 0x0200) f kptrNull kptrNull 0 = 1 then
                kCopy (wpA state0 wpReplay) (kAdd f (ekReplay * 1<bytes>)) 8<bytes>
        else
            kZero (wpA state0 wpTmp) (dl * 1<bytes>)

let wpOnEapol (state0: WpaState) (h: int) =
    let m = kStruct<WsData> (wfBody h)
    let f = wfTailAddr h
    let len = m.len
    let ver = kRd8 f 0<bytes>
    if len >= ekData && len <= bufLen h - wfTail && ver >= 1 && ver <= 3 && kRd8 f 1<bytes> = 3 &&
       kRd8 f 4<bytes> = 2 && be16 f 2<bytes> = len - 4 then
        let info = be16 f (ekInfo * 1<bytes>)
        let dl = be16 f (ekDataLen * 1<bytes>)
        let replay = kAdd f (ekReplay * 1<bytes>)
        let newer = bytesLt (wpA state0 wpReplay) replay 8 = 1
        let same = kEq (wpA state0 wpReplay) replay 8<bytes>
        let pairwise = info &&& 0x0008
        let install = info &&& 0x0040
        let ack = info &&& 0x0080
        let mic = info &&& 0x0100
        let secure = info &&& 0x0200
        let errReq = info &&& 0x0C00
        let keyIdxBits = info &&& 0x0030
        let smk = info &&& 0x2000
        let rsvd = info &&& 0xC000
        if (state0.Akm = 2 || state0.Akm = 6 || state0.Akm = 8) &&
           info &&& 7 = wpKeyVer state0 && ack <> 0 && errReq = 0 && keyIdxBits = 0 && smk = 0 && rsvd = 0 && dl = len - ekData &&
           (state0.Akm <> 8 || state0.SaeState = 3) then
            if pairwise <> 0 && mic = 0 && (info &&& 0x1240) = 0 && state0.Done = 0 then
                if state0.PtkOk = 0 || newer then wpOnM1 state0 f len
                elif same && kEq (kAdd f (ekNonce * 1<bytes>)) (wpA state0 wpANonce) 32<bytes> then
                    wpSendKey state0 (wpKeyVer state0 ||| 0x0008 ||| 0x0100) f (wpA state0 wpSNonce) (wpA state0 wpOwnRsne) state0.OwnRsneLen |> ignore
            elif mic <> 0 && secure <> 0 && state0.PtkOk = 1 && dl >= 24 && dl <= 1024 && dl % 8 = 0 && info &&& 0x1000 <> 0 then
                if pairwise <> 0 && install <> 0 && state0.Done = 0 && newer then wpOnM3 state0 f len
                elif pairwise <> 0 && install <> 0 && state0.Done = 1 && (same || newer) && wpCheckMic state0 f len = 1 &&
                     kEq (kAdd f (ekNonce * 1<bytes>)) (wpA state0 wpANonce) 32<bytes> then
                    // A repeated M3 gets another M4, never another key installation.
                    if wpSendKey state0 (wpKeyVer state0 ||| 0x0008 ||| 0x0100 ||| 0x0200) f kptrNull kptrNull 0 = 1 then
                        kCopy (wpA state0 wpReplay) replay 8<bytes>
                elif pairwise = 0 && install = 0 && state0.Done = 1 && newer then wpOnGroup1 state0 f len
                elif pairwise = 0 && install = 0 && state0.Done = 1 && same && wpCheckMic state0 f len = 1 then
                    wpSendKey state0 (wpKeyVer state0 ||| 0x0100 ||| 0x0200) f kptrNull kptrNull 0 |> ignore

// ---------------------------------------------------------------- start / stop
let wpStop (state0: WpaState) =
    if state0.St <> kptrNull then kZero state0.St ((4096 * 2) * 1<bytes>)
    state0.PtkOk <- 0
    state0.Active <- 0
    state0.Done <- 0
    state0.SaeState <- 0
    state0.AntiClog <- 0
    state0.SendConfirm <- 0
    state0.GtkId <- -1
    state0.IgtkId <- -1
    state0.PwLen <- 0
    state0.SsidLen <- 0
    state0.ApRsneLen <- 0
    state0.OwnRsneLen <- 0
    state0.Akm <- 0
    state0.Mfp <- 0
    state0.H2e <- 0

let wpStart (state0: WpaState) (h: int) =
    wpStop state0
    let m = kStruct<WsStart> (wfBody h)
    let maxPassword = 63
    let minPassword = if m.akm = 8 then 1 else 8
    let t0 = wfTailAddr h
    let apOff = m.pwLen + m.ssidLen
    let ownOff = apOff + m.apRsneLen
    let ownHi = m.ownHi &&& 0xFFFF
    let bssidHi = m.bssidHi &&& 0xFFFF
    if (m.akm = 2 || m.akm = 6 || m.akm = 8) && m.pwLen >= minPassword && m.pwLen <= maxPassword &&
       m.mfp >= 0 && m.mfp <= 2 && (m.h2e = 0 || m.h2e = 1) &&
       (m.h2e = 0 || m.akm = 8) &&
       (m.akm <> 6 || m.mfp > 0) && (m.akm <> 8 || m.mfp > 0) &&
       (m.ownLo <> 0 || ownHi <> 0) && (m.ownLo &&& 1) = 0 &&
       (m.bssidLo <> 0 || bssidHi <> 0) && (m.bssidLo &&& 1) = 0 &&
       m.ssidLen > 0 && m.ssidLen <= 32 && m.apRsneLen >= 2 && m.apRsneLen <= 96 &&
       m.ownRsneLen >= 2 && m.ownRsneLen <= 64 && wfFits h (m.pwLen + m.ssidLen + m.apRsneLen + m.ownRsneLen) &&
       kRd8 t0 (apOff * 1<bytes>) = ieRsn && kRd8 t0 ((apOff + 1) * 1<bytes>) + 2 = m.apRsneLen &&
       kRd8 t0 (ownOff * 1<bytes>) = ieRsn && kRd8 t0 ((ownOff + 1) * 1<bytes>) + 2 = m.ownRsneLen then
        state0.Attempt <- m.attempt
        let t = wfTailAddr h
        state0.Akm <- m.akm
        state0.Mfp <- m.mfp
        state0.H2e <- m.h2e
        state0.PwLen <- m.pwLen
        state0.SsidLen <- m.ssidLen
        state0.ApRsneLen <- m.apRsneLen
        state0.OwnRsneLen <- m.ownRsneLen
        kCopy (wpA state0 wpPw) t (state0.PwLen * 1<bytes>)
        kCopy (wpA state0 wpSsid) (kAdd t (m.pwLen * 1<bytes>)) (state0.SsidLen * 1<bytes>)
        kCopy (wpA state0 wpApRsne) (kAdd t ((m.pwLen + m.ssidLen) * 1<bytes>)) (state0.ApRsneLen * 1<bytes>)
        kCopy (wpA state0 wpOwnRsne) (kAdd t ((m.pwLen + m.ssidLen + m.apRsneLen) * 1<bytes>)) (state0.OwnRsneLen * 1<bytes>)
        macPut (wpA state0 wpOwn) m.ownLo ownHi
        macPut (wpA state0 wpAa) m.bssidLo bssidHi
        state0.PtkOk <- 0
        state0.Done <- 0
        state0.SaeState <- 0
        state0.AntiClog <- 0
        state0.GtkId <- -1
        state0.IgtkId <- -1
        state0.Active <- 1
        wpTag ()
        putS (if state0.Akm = 8 then "start SAE\n" elif state0.Akm = 6 then "start PSK256\n" else "start PSK\n")
        if state0.Feat &&& (CRYPTO_FEAT_RDSEED ||| CRYPTO_FEAT_RDRAND) = 0 then
            wpTag ()
            putS "no hardware entropy\n"
            wpFinish state0 1
            wpStop state0
        elif state0.Akm = 8 then wpSaeCommit state0
        else
            let ss = wpA state0 wpTmp
            let pmk = wpA state0 wpPmk
            kCopy ss (wpA state0 wpSsid) (state0.SsidLen * 1<bytes>)
            let ok = cryptoPbkdf2K 1 pmk 32<bytes> (wpA state0 wpPw) (state0.PwLen * 1<bytes>) ss (state0.SsidLen * 1<bytes>) 4096 state0.Feat = 32
            kZero ss (state0.SsidLen * 1<bytes>)
            if not ok then
                kZero pmk 32<bytes>
                wpTag ()
                putS "PBKDF2 failed\n"
                wpFinish state0 1
                wpStop state0
            else
                kZero (wpA state0 wpPw) 64<bytes>
    else
        state0.Attempt <- m.attempt
        wpOutData state0 (if m.akm = 8 then wskSaeDone else wskDone) kptrNull 0 0 22 |> ignore

let private wpOnMsg (state0: WpaState) (h: int) =
    if wfValid h then
        let k = wfKind h
        if k = wskStart then
            wpStart state0 h
            kZero (wfTailAddr h) ((bufLen h - wfTail) * 1<bytes>)
        elif k = wskStop then wpStop state0
        elif state0.Active = 1 && (k = wskSaeRx || k = wskEapolRx) then
            let m = kStruct<WsData> (wfBody h)
            if m.attempt = state0.Attempt && wfFits h m.len then
                if k = wskSaeRx then wpOnSae state0 h else wpOnEapol state0 h
    bufRelease h

let wpaMain (input: RecvEndpoint, output: SendEndpoint) =
    bufCapStrict ()
    let state0 = newWpaState output
    state0.St <- pageAllocContiguousK 2
    if not (kIsNull state0.St) then
        state0.Feat <- cryptoCpuFeatures ()
        wpTag ()
        putS "up\n"
        let evt = endpointRecvEvent input
        let mutable running = true
        while running do
            let h = syncUntil evt deadlineNever
            if h = -2 then running <- false
            elif wfTake input h then wpOnMsg state0 h
        wpStop state0
        pageFreeK (kAdd state0.St 4096<bytes>)
        pageFreeK state0.St
