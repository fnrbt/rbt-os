
// ---------------------------------------------------------------------------
// Typed twins (track WF for C, per RC's int32 port rules): every address or
// buffer argument is a KPtr (os/addr.fs); lengths, algorithms, flags stay int.
// This is the only place the crypto intrinsics see a stripped KPtr; when the
// prelude flips to int64 address arguments, only these bodies change.
// ---------------------------------------------------------------------------
let cryptoCtEqK (a: KPtr) (b: KPtr) (len: int) : int = cryptoCtEq (int a) (int b) len
let cryptoRandFillK (out: KPtr) (len: int) (useSeed: int) : int = cryptoRandFill (int out) len useSeed
let cryptoHashK (alg: int) (out: KPtr) (data: KPtr) (len: int) (feat: int) : int = cryptoHash alg (int out) (int data) len feat
let cryptoHashInitK (ctx: KPtr) (alg: int) : int = cryptoHashInit (int ctx) alg
let cryptoHashUpdateK (ctx: KPtr) (data: KPtr) (len: int) (feat: int) : int = cryptoHashUpdate (int ctx) (int data) len feat
let cryptoHashFinalK (ctx: KPtr) (out: KPtr) (feat: int) : int = cryptoHashFinal (int ctx) (int out) feat
let cryptoHmacK (alg: int) (out: KPtr) (key: KPtr) (keyLen: int) (msg: KPtr) (msgLen: int) (feat: int) : int = cryptoHmac alg (int out) (int key) keyLen (int msg) msgLen feat
let cryptoHmacInitK (ctx: KPtr) (alg: int) (key: KPtr) (keyLen: int) (feat: int) : int = cryptoHmacInit (int ctx) alg (int key) keyLen feat
let cryptoHmacUpdateK (ctx: KPtr) (data: KPtr) (len: int) (feat: int) : int = cryptoHmacUpdate (int ctx) (int data) len feat
let cryptoHmacFinalK (ctx: KPtr) (out: KPtr) (feat: int) : int = cryptoHmacFinal (int ctx) (int out) feat
let cryptoHkdfExtractK (alg: int) (prk: KPtr) (salt: KPtr) (saltLen: int) (ikm: KPtr) (ikmLen: int) (feat: int) : int = cryptoHkdfExtract alg (int prk) (int salt) saltLen (int ikm) ikmLen feat
let cryptoHkdfExpandK (alg: int) (okm: KPtr) (okmLen: int) (prk: KPtr) (prkLen: int) (info: KPtr) (infoLen: int) (feat: int) : int = cryptoHkdfExpand alg (int okm) okmLen (int prk) prkLen (int info) infoLen feat
let cryptoPbkdf2K (alg: int) (out: KPtr) (outLen: int) (pass: KPtr) (passLen: int) (salt: KPtr) (saltLen: int) (iters: int) (feat: int) : int = cryptoPbkdf2 alg (int out) outLen (int pass) passLen (int salt) saltLen iters feat
let cryptoWlanPrfK (out: KPtr) (outLen: int) (key: KPtr) (keyLen: int) (label: KPtr) (labelLen: int) (data: KPtr) (dataLen: int) (feat: int) : int = cryptoWlanPrf (int out) outLen (int key) keyLen (int label) labelLen (int data) dataLen feat
let cryptoWlanKdfK (alg: int) (out: KPtr) (outBits: int) (key: KPtr) (keyLen: int) (label: KPtr) (labelLen: int) (context: KPtr) (contextLen: int) (feat: int) : int = cryptoWlanKdf alg (int out) outBits (int key) keyLen (int label) labelLen (int context) contextLen feat
let cryptoAesInitK (ctx: KPtr) (key: KPtr) (keyLen: int) (feat: int) : int = cryptoAesInit (int ctx) (int key) keyLen feat
let cryptoAesEcbEncryptK (ctx: KPtr) (inp: KPtr) (out: KPtr) (nblocks: int) (feat: int) : int = cryptoAesEcbEncrypt (int ctx) (int inp) (int out) nblocks feat
let cryptoAesEcbDecryptK (ctx: KPtr) (inp: KPtr) (out: KPtr) (nblocks: int) (feat: int) : int = cryptoAesEcbDecrypt (int ctx) (int inp) (int out) nblocks feat
let cryptoAesCtrK (ctx: KPtr) (ctr: KPtr) (inp: KPtr) (out: KPtr) (len: int) (feat: int) : int = cryptoAesCtr (int ctx) (int ctr) (int inp) (int out) len feat
let cryptoAesCbcEncryptK (ctx: KPtr) (iv: KPtr) (inp: KPtr) (out: KPtr) (nblocks: int) (feat: int) : int = cryptoAesCbcEncrypt (int ctx) (int iv) (int inp) (int out) nblocks feat
let cryptoAesCbcDecryptK (ctx: KPtr) (iv: KPtr) (inp: KPtr) (out: KPtr) (nblocks: int) (feat: int) : int = cryptoAesCbcDecrypt (int ctx) (int iv) (int inp) (int out) nblocks feat
let cryptoAesGcmEncryptK (ctx: KPtr) (iv: KPtr) (ivLen: int) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) (tagLen: int) (feat: int) : int = cryptoAesGcmEncrypt (int ctx) (int iv) ivLen (int aad) aadLen (int inp) (int out) len (int tag) tagLen feat
let cryptoAesGcmDecryptK (ctx: KPtr) (iv: KPtr) (ivLen: int) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) (tagLen: int) (feat: int) : int = cryptoAesGcmDecrypt (int ctx) (int iv) ivLen (int aad) aadLen (int inp) (int out) len (int tag) tagLen feat
let cryptoAesCcmEncryptK (ctx: KPtr) (nonce: KPtr) (nonceLen: int) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) (tagLen: int) (feat: int) : int = cryptoAesCcmEncrypt (int ctx) (int nonce) nonceLen (int aad) aadLen (int inp) (int out) len (int tag) tagLen feat
let cryptoAesCcmDecryptK (ctx: KPtr) (nonce: KPtr) (nonceLen: int) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) (tagLen: int) (feat: int) : int = cryptoAesCcmDecrypt (int ctx) (int nonce) nonceLen (int aad) aadLen (int inp) (int out) len (int tag) tagLen feat
let cryptoAesXtsEncryptK (ctx1: KPtr) (ctx2: KPtr) (tweak: KPtr) (inp: KPtr) (out: KPtr) (len: int) (feat: int) : int = cryptoAesXtsEncrypt (int ctx1) (int ctx2) (int tweak) (int inp) (int out) len feat
let cryptoAesXtsDecryptK (ctx1: KPtr) (ctx2: KPtr) (tweak: KPtr) (inp: KPtr) (out: KPtr) (len: int) (feat: int) : int = cryptoAesXtsDecrypt (int ctx1) (int ctx2) (int tweak) (int inp) (int out) len feat
let cryptoAesCmacK (ctx: KPtr) (out: KPtr) (msg: KPtr) (len: int) (feat: int) : int = cryptoAesCmac (int ctx) (int out) (int msg) len feat
let cryptoAesKeyWrapK (ctx: KPtr) (out: KPtr) (inp: KPtr) (inLen: int) (feat: int) : int = cryptoAesKeyWrap (int ctx) (int out) (int inp) inLen feat
let cryptoAesKeyUnwrapK (ctx: KPtr) (out: KPtr) (inp: KPtr) (inLen: int) (feat: int) : int = cryptoAesKeyUnwrap (int ctx) (int out) (int inp) inLen feat
let cryptoChacha20K (key: KPtr) (nonce: KPtr) (counter: int) (inp: KPtr) (out: KPtr) (len: int) : int = cryptoChacha20 (int key) (int nonce) counter (int inp) (int out) len
let cryptoPoly1305K (tag: KPtr) (key: KPtr) (msg: KPtr) (len: int) : int = cryptoPoly1305 (int tag) (int key) (int msg) len
let cryptoChacha20Poly1305EncryptK (key: KPtr) (nonce: KPtr) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) : int = cryptoChacha20Poly1305Encrypt (int key) (int nonce) (int aad) aadLen (int inp) (int out) len (int tag)
let cryptoChacha20Poly1305DecryptK (key: KPtr) (nonce: KPtr) (aad: KPtr) (aadLen: int) (inp: KPtr) (out: KPtr) (len: int) (tag: KPtr) : int = cryptoChacha20Poly1305Decrypt (int key) (int nonce) (int aad) aadLen (int inp) (int out) len (int tag)
let cryptoX25519K (out: KPtr) (scalar: KPtr) (u: KPtr) : int = cryptoX25519 (int out) (int scalar) (int u)
let cryptoX25519BaseK (out: KPtr) (scalar: KPtr) : int = cryptoX25519Base (int out) (int scalar)
let cryptoP256MulK (out: KPtr) (scalar: KPtr) (point: KPtr) : int = cryptoP256Mul (int out) (int scalar) (int point)
let cryptoP256BaseMulK (out: KPtr) (scalar: KPtr) : int = cryptoP256BaseMul (int out) (int scalar)
let cryptoP256AddK (out: KPtr) (p: KPtr) (q: KPtr) : int = cryptoP256Add (int out) (int p) (int q)
let cryptoP256NegK (out: KPtr) (p: KPtr) : int = cryptoP256Neg (int out) (int p)
let cryptoP256YFromXK (out: KPtr) (x: KPtr) (parity: int) : int = cryptoP256YFromX (int out) (int x) parity
let cryptoP256SswuK (out: KPtr) (u: KPtr) : int = cryptoP256Sswu (int out) (int u)
let cryptoP256ReduceK (out: KPtr) (inp: KPtr) (inLen: int) (which: int) : int = cryptoP256Reduce (int out) (int inp) inLen which
let cryptoP256ScalarAddK (out: KPtr) (a: KPtr) (b: KPtr) : int = cryptoP256ScalarAdd (int out) (int a) (int b)
let cryptoP256ScalarCheckK (s: KPtr) : int = cryptoP256ScalarCheck (int s)
let cryptoSaePweHnpK (out: KPtr) (pw: KPtr) (pwLen: int) (addr1: KPtr) (addr2: KPtr) (feat: int) : int = cryptoSaePweHnp (int out) (int pw) pwLen (int addr1) (int addr2) feat
let cryptoSaePtK (out: KPtr) (ssid: KPtr) (ssidLen: int) (pw: KPtr) (pwLen: int) (pwid: KPtr) (pwidLen: int) (feat: int) : int = cryptoSaePt (int out) (int ssid) ssidLen (int pw) pwLen (int pwid) pwidLen feat
let cryptoSaePweH2eK (out: KPtr) (pt: KPtr) (addr1: KPtr) (addr2: KPtr) (feat: int) : int = cryptoSaePweH2e (int out) (int pt) (int addr1) (int addr2) feat
let cryptoEd25519PubkeyK (pub: KPtr) (sk: KPtr) (feat: int) : int = cryptoEd25519Pubkey (int pub) (int sk) feat
let cryptoEd25519SignK (sigOut: KPtr) (sk: KPtr) (msg: KPtr) (len: int) (feat: int) : int = cryptoEd25519Sign (int sigOut) (int sk) (int msg) len feat
let cryptoEd25519VerifyK (sigIn: KPtr) (pub: KPtr) (msg: KPtr) (len: int) (feat: int) : int = cryptoEd25519Verify (int sigIn) (int pub) (int msg) len feat
