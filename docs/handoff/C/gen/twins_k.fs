
// ---------------------------------------------------------------------------
// Typed twins (track WF for C, per RC's int32 port rules): every address or
// buffer argument is a KPtr (os/addr.fs); lengths, algorithms, flags stay int.
// Bodies strip a KPtr only via kRaw (os/addr.fs), the single place that flips
// when the intrinsics take int64 addresses.
// ---------------------------------------------------------------------------
let cryptoCtEqK (a: KPtr) (b: KPtr) (len: int) : int = cryptoCtEq (kRaw a) (kRaw b) len
let cryptoRandFillK (out: KPtr) (len: int) (useSeed: int) : int = cryptoRandFill (kRaw out) len useSeed
let cryptoHashK (alg: int) (out: KPtr) (data: KPtr) (len: int) (feat: int) : int = cryptoHash alg (kRaw out) (kRaw data) len feat
let cryptoHashInitK (ctx: KPtr) (alg: int) : int = cryptoHashInit (kRaw ctx) alg
let cryptoHashUpdateK (ctx: KPtr) (data: KPtr) (len: int) (feat: int) : int = cryptoHashUpdate (kRaw ctx) (kRaw data) len feat
let cryptoHashFinalK (ctx: KPtr) (out: KPtr) (feat: int) : int = cryptoHashFinal (kRaw ctx) (kRaw out) feat
let cryptoHmacK (alg: int) (out: KPtr) (key: KPtr) (keyLen: int) (msg: KPtr) (msgLen: int) (feat: int) : int = cryptoHmac alg (kRaw out) (kRaw key) keyLen (kRaw msg) msgLen feat
let cryptoHmacInitK (ctx: KPtr) (alg: int) (key: KPtr) (keyLen: int) (feat: int) : int = cryptoHmacInit (kRaw ctx) alg (kRaw key) keyLen feat
let cryptoHmacUpdateK (ctx: KPtr) (data: KPtr) (len: int) (feat: int) : int = cryptoHmacUpdate (kRaw ctx) (kRaw data) len feat
let cryptoHmacFinalK (ctx: KPtr) (out: KPtr) (feat: int) : int = cryptoHmacFinal (kRaw ctx) (kRaw out) feat
let cryptoHkdfExtractK (alg: int) (prk: KPtr) (salt: KPtr) (saltLen: int) (ikm: KPtr) (ikmLen: int) (feat: int) : int = cryptoHkdfExtract alg (kRaw prk) (kRaw salt) saltLen (kRaw ikm) ikmLen feat
let cryptoHkdfExpandK (alg: int) (okm: KPtr) (okmLen: int) (prk: KPtr) (prkLen: int) (info: KPtr) (infoLen: int) (feat: int) : int = cryptoHkdfExpand alg (kRaw okm) okmLen (kRaw prk) prkLen (kRaw info) infoLen feat
let cryptoPbkdf2K (alg: int) (out: KPtr) (outLen: int) (pass: KPtr) (passLen: int) (salt: KPtr) (saltLen: int) (iters: int) (feat: int) : int = cryptoPbkdf2 alg (kRaw out) outLen (kRaw pass) passLen (kRaw salt) saltLen iters feat
let cryptoWlanPrfK (out: KPtr) (outLen: int) (key: KPtr) (keyLen: int) (label: KPtr) (labelLen: int) (data: KPtr) (dataLen: int) (feat: int) : int = cryptoWlanPrf (kRaw out) outLen (kRaw key) keyLen (kRaw label) labelLen (kRaw data) dataLen feat
let cryptoWlanKdfK (alg: int) (out: KPtr) (outBits: int) (key: KPtr) (keyLen: int) (label: KPtr) (labelLen: int) (context: KPtr) (contextLen: int) (feat: int) : int = cryptoWlanKdf alg (kRaw out) outBits (kRaw key) keyLen (kRaw label) labelLen (kRaw context) contextLen feat
let cryptoAesInitK (ctx: KPtr) (key: KPtr) (keyLen: int) (feat: int) : int = cryptoAesInit (kRaw ctx) (kRaw key) keyLen feat
let cryptoAesEcbEncryptK (ctx: KPtr) (inp: KPtr) (out: KPtr) (nblocks: int) (feat: int) : int = cryptoAesEcbEncrypt (kRaw ctx) (kRaw inp) (kRaw out) nblocks feat
let cryptoAesEcbDecryptK (ctx: KPtr) (inp: KPtr) (out: KPtr) (nblocks: int) (feat: int) : int = cryptoAesEcbDecrypt (kRaw ctx) (kRaw inp) (kRaw out) nblocks feat
let cryptoAesCtrK (ctx: KPtr) (ctr: KPtr) (inp: KPtr) (out: KPtr) (len: int) (feat: int) : int = cryptoAesCtr (kRaw ctx) (kRaw ctr) (kRaw inp) (kRaw out) len feat
let cryptoAesCbcEncryptK (ctx: KPtr) (iv: KPtr) (inp: KPtr) (out: KPtr) (nblocks: int) (feat: int) : int = cryptoAesCbcEncrypt (kRaw ctx) (kRaw iv) (kRaw inp) (kRaw out) nblocks feat
let cryptoAesCbcDecryptK (ctx: KPtr) (iv: KPtr) (inp: KPtr) (out: KPtr) (nblocks: int) (feat: int) : int = cryptoAesCbcDecrypt (kRaw ctx) (kRaw iv) (kRaw inp) (kRaw out) nblocks feat
let cryptoAesGcmEncryptK (ctx: KPtr) (iv: KPtr) (ivLen: int) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) (tagLen: int) (feat: int) : int = cryptoAesGcmEncrypt (kRaw ctx) (kRaw iv) ivLen (kRaw aad) aadLen (kRaw inp) (kRaw out) len (kRaw tag) tagLen feat
let cryptoAesGcmDecryptK (ctx: KPtr) (iv: KPtr) (ivLen: int) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) (tagLen: int) (feat: int) : int = cryptoAesGcmDecrypt (kRaw ctx) (kRaw iv) ivLen (kRaw aad) aadLen (kRaw inp) (kRaw out) len (kRaw tag) tagLen feat
let cryptoAesCcmEncryptK (ctx: KPtr) (nonce: KPtr) (nonceLen: int) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) (tagLen: int) (feat: int) : int = cryptoAesCcmEncrypt (kRaw ctx) (kRaw nonce) nonceLen (kRaw aad) aadLen (kRaw inp) (kRaw out) len (kRaw tag) tagLen feat
let cryptoAesCcmDecryptK (ctx: KPtr) (nonce: KPtr) (nonceLen: int) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) (tagLen: int) (feat: int) : int = cryptoAesCcmDecrypt (kRaw ctx) (kRaw nonce) nonceLen (kRaw aad) aadLen (kRaw inp) (kRaw out) len (kRaw tag) tagLen feat
let cryptoAesXtsEncryptK (ctx1: KPtr) (ctx2: KPtr) (tweak: KPtr) (inp: KPtr) (out: KPtr) (len: int) (feat: int) : int = cryptoAesXtsEncrypt (kRaw ctx1) (kRaw ctx2) (kRaw tweak) (kRaw inp) (kRaw out) len feat
let cryptoAesXtsDecryptK (ctx1: KPtr) (ctx2: KPtr) (tweak: KPtr) (inp: KPtr) (out: KPtr) (len: int) (feat: int) : int = cryptoAesXtsDecrypt (kRaw ctx1) (kRaw ctx2) (kRaw tweak) (kRaw inp) (kRaw out) len feat
let cryptoAesCmacK (ctx: KPtr) (out: KPtr) (msg: KPtr) (len: int) (feat: int) : int = cryptoAesCmac (kRaw ctx) (kRaw out) (kRaw msg) len feat
let cryptoAesKeyWrapK (ctx: KPtr) (out: KPtr) (inp: KPtr) (inLen: int) (feat: int) : int = cryptoAesKeyWrap (kRaw ctx) (kRaw out) (kRaw inp) inLen feat
let cryptoAesKeyUnwrapK (ctx: KPtr) (out: KPtr) (inp: KPtr) (inLen: int) (feat: int) : int = cryptoAesKeyUnwrap (kRaw ctx) (kRaw out) (kRaw inp) inLen feat
let cryptoChacha20K (key: KPtr) (nonce: KPtr) (counter: int) (inp: KPtr) (out: KPtr) (len: int) : int = cryptoChacha20 (kRaw key) (kRaw nonce) counter (kRaw inp) (kRaw out) len
let cryptoPoly1305K (tag: KPtr) (key: KPtr) (msg: KPtr) (len: int) : int = cryptoPoly1305 (kRaw tag) (kRaw key) (kRaw msg) len
let cryptoChacha20Poly1305EncryptK (key: KPtr) (nonce: KPtr) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) : int = cryptoChacha20Poly1305Encrypt (kRaw key) (kRaw nonce) (kRaw aad) aadLen (kRaw inp) (kRaw out) len (kRaw tag)
let cryptoChacha20Poly1305DecryptK (key: KPtr) (nonce: KPtr) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) : int = cryptoChacha20Poly1305Decrypt (kRaw key) (kRaw nonce) (kRaw aad) aadLen (kRaw inp) (kRaw out) len (kRaw tag)
let cryptoX25519K (out: KPtr) (scalar: KPtr) (u: KPtr) : int = cryptoX25519 (kRaw out) (kRaw scalar) (kRaw u)
let cryptoX25519BaseK (out: KPtr) (scalar: KPtr) : int = cryptoX25519Base (kRaw out) (kRaw scalar)
let cryptoP256MulK (out: KPtr) (scalar: KPtr) (point: KPtr) : int = cryptoP256Mul (kRaw out) (kRaw scalar) (kRaw point)
let cryptoP256BaseMulK (out: KPtr) (scalar: KPtr) : int = cryptoP256BaseMul (kRaw out) (kRaw scalar)
let cryptoP256AddK (out: KPtr) (p: KPtr) (q: KPtr) : int = cryptoP256Add (kRaw out) (kRaw p) (kRaw q)
let cryptoP256NegK (out: KPtr) (p: KPtr) : int = cryptoP256Neg (kRaw out) (kRaw p)
let cryptoP256YFromXK (out: KPtr) (x: KPtr) (parity: int) : int = cryptoP256YFromX (kRaw out) (kRaw x) parity
let cryptoP256SswuK (out: KPtr) (u: KPtr) : int = cryptoP256Sswu (kRaw out) (kRaw u)
let cryptoP256ReduceK (out: KPtr) (inp: KPtr) (inLen: int) (which: int) : int = cryptoP256Reduce (kRaw out) (kRaw inp) inLen which
let cryptoP256ScalarAddK (out: KPtr) (a: KPtr) (b: KPtr) : int = cryptoP256ScalarAdd (kRaw out) (kRaw a) (kRaw b)
let cryptoP256ScalarCheckK (s: KPtr) : int = cryptoP256ScalarCheck (kRaw s)
let cryptoSaePweHnpK (out: KPtr) (pw: KPtr) (pwLen: int) (addr1: KPtr) (addr2: KPtr) (feat: int) : int = cryptoSaePweHnp (kRaw out) (kRaw pw) pwLen (kRaw addr1) (kRaw addr2) feat
let cryptoSaePtK (out: KPtr) (ssid: KPtr) (ssidLen: int) (pw: KPtr) (pwLen: int) (pwid: KPtr) (pwidLen: int) (feat: int) : int = cryptoSaePt (kRaw out) (kRaw ssid) ssidLen (kRaw pw) pwLen (kRaw pwid) pwidLen feat
let cryptoSaePweH2eK (out: KPtr) (pt: KPtr) (addr1: KPtr) (addr2: KPtr) (feat: int) : int = cryptoSaePweH2e (kRaw out) (kRaw pt) (kRaw addr1) (kRaw addr2) feat
let cryptoEd25519PubkeyK (pub: KPtr) (sk: KPtr) (feat: int) : int = cryptoEd25519Pubkey (kRaw pub) (kRaw sk) feat
let cryptoEd25519SignK (sigOut: KPtr) (sk: KPtr) (msg: KPtr) (len: int) (feat: int) : int = cryptoEd25519Sign (kRaw sigOut) (kRaw sk) (kRaw msg) len feat
let cryptoEd25519VerifyK (sigIn: KPtr) (pub: KPtr) (msg: KPtr) (len: int) (feat: int) : int = cryptoEd25519Verify (kRaw sigIn) (kRaw pub) (kRaw msg) len feat
// Signature verification (public inputs) and Bluetooth LE Secure Connections (track C)
let cryptoP256EcdsaVerifyK (sigIn: KPtr) (pub: KPtr) (hash: KPtr) (hashLen: int) : int = cryptoP256EcdsaVerify (kRaw sigIn) (kRaw pub) (kRaw hash) hashLen
let cryptoRsaPublicK (out: KPtr) (inp: KPtr) (inLen: int) (n: KPtr) (nLen: int) (e: int) : int = cryptoRsaPublic (kRaw out) (kRaw inp) inLen (kRaw n) nLen e
let cryptoRsaPkcs1VerifyK (sigIn: KPtr) (sigLen: int) (n: KPtr) (nLen: int) (e: int) (hash: KPtr) (hashAlg: int) : int = cryptoRsaPkcs1Verify (kRaw sigIn) sigLen (kRaw n) nLen e (kRaw hash) hashAlg
let cryptoRsaPssVerifyK (sigIn: KPtr) (sigLen: int) (n: KPtr) (nLen: int) (e: int) (mHash: KPtr) (hashAlg: int) (mgfAlg: int) (sLen: int) (feat: int) : int = cryptoRsaPssVerify (kRaw sigIn) sigLen (kRaw n) nLen e (kRaw mHash) hashAlg mgfAlg sLen feat
let cryptoLeF4K (out: KPtr) (u: KPtr) (v: KPtr) (x: KPtr) (z: int) (feat: int) : int = cryptoLeF4 (kRaw out) (kRaw u) (kRaw v) (kRaw x) z feat
let cryptoLeF5K (out: KPtr) (w: KPtr) (n1: KPtr) (n2: KPtr) (a1: KPtr) (a2: KPtr) (feat: int) : int = cryptoLeF5 (kRaw out) (kRaw w) (kRaw n1) (kRaw n2) (kRaw a1) (kRaw a2) feat
let cryptoLeF6K (out: KPtr) (w: KPtr) (n1: KPtr) (n2: KPtr) (r: KPtr) (iocap: KPtr) (a1: KPtr) (a2: KPtr) (feat: int) : int = cryptoLeF6 (kRaw out) (kRaw w) (kRaw n1) (kRaw n2) (kRaw r) (kRaw iocap) (kRaw a1) (kRaw a2) feat
let cryptoLeG2K (u: KPtr) (v: KPtr) (x: KPtr) (y: KPtr) (feat: int) : int = cryptoLeG2 (kRaw u) (kRaw v) (kRaw x) (kRaw y) feat
let cryptoLeAhK (out: KPtr) (irk: KPtr) (r: KPtr) (feat: int) : int = cryptoLeAh (kRaw out) (kRaw irk) (kRaw r) feat
