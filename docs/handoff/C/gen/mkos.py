import hashlib, hmac
def arr(b): return "[| " + "; ".join(str(x) for x in b) + " |]"
sun=b"Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it."
hdr='''/// Crypto for OS code: thin wrappers over the crypto_* compiler intrinsics
/// (Crypto*.fs, x86-64 asm, constant time; see the userPrelude in Main.fs for
/// the argument lists) plus a boot self-test.
///
/// Rules (track C, approved by the coordinator):
/// - Contexts and key material live in caller-owned memory: a buf
///   (cryptoCtxNew/cryptoCtxFree) or the caller's stack. Never put keys in GC
///   heap objects: the copying collector would leave stale copies behind.
/// - cryptoCtxFree zeroes the buf before releasing it.
/// - No shared mutable state: the CPU feature mask is read with CPUID on
///   demand (cryptoFeatures ()); pass it (or 0 for the software paths) to
///   every call. No service proc: any proc may call these directly.
[<AutoOpen>]
module Crypto

let CRYPTO_SHA1 = 1
let CRYPTO_SHA224 = 2
let CRYPTO_SHA256 = 3
let CRYPTO_SHA384 = 4
let CRYPTO_SHA512 = 5
let CRYPTO_HASH_CTX = 224
let CRYPTO_HMAC_CTX = 448
let CRYPTO_AES_CTX = 1472
let CRYPTO_FEAT_AES = 1
let CRYPTO_FEAT_PCLMUL = 2
let CRYPTO_FEAT_SHA = 4
let CRYPTO_FEAT_RDRAND = 8
let CRYPTO_FEAT_RDSEED = 16

/// CPU feature mask for the crypto calls (CPUID; SIMD bits need SSSE3).
let cryptoFeatures () = cryptoCpuFeatures ()

/// New zeroed context/key buf of `bytes` (bufH 0 when out of memory).
let cryptoCtxNew (bytes: int) : BufH =
    let h = bufH (bufAlloc bytes)
    if bufRaw h <> 0 then bufFill (bufRaw h) 0 (bufCap (bufRaw h)) 0
    h

/// Zero a context/key buf and drop the caller's reference.
let cryptoCtxFree (h: BufH) =
    if bufRaw h <> 0 then
        bufFill (bufRaw h) 0 (bufCap (bufRaw h)) 0
        bufRelease (bufRaw h)

/// AES key schedule into a new context buf (keyLen 16/24/32); bufH 0 on failure.
let cryptoAesKey (key: KPtr) (keyLen: int) (feat: int) : BufH =
    let h = cryptoCtxNew CRYPTO_AES_CTX
    if bufRaw h = 0 then h
    elif cryptoAesInit (kRaw (bufAddrK h)) (kRaw key) keyLen feat = 0 then
        cryptoCtxFree h
        bufH 0
    else h

/// Fill [out, out+len) from RDSEED (else RDRAND); 1 on success, 0 when the CPU has neither.
let cryptoRandom (out: KPtr) (len: int) =
    let f = cryptoFeatures ()
    if f &&& CRYPTO_FEAT_RDSEED <> 0 then cryptoRandFill (kRaw out) len 1
    elif f &&& CRYPTO_FEAT_RDRAND <> 0 then cryptoRandFill (kRaw out) len 0
    else 0

// ---------------------------------------------------------------------------
// Boot self-test: standard vectors on the software paths (feat 0) and on the
// CPU's hardware paths; prints [CRYPTO] lines, panics on a mismatch.
// ---------------------------------------------------------------------------
let cryptoStFill (h: int) (off: int) (b: int[]) =
    for i in 0 .. b.Length - 1 do bufWr8 h (off + i) b.[i]

let cryptoStCheck (name: string) (feat: int) (h: int) (off: int) (exp: int[]) =
    let mutable bad = 0
    for i in 0 .. exp.Length - 1 do
        if bufRd8 h (off + i) <> exp.[i] then bad <- bad + 1
    if bad <> 0 then
        putS "[CRYPTO] FAIL "
        putS name
        putS " feat="
        putd feat
        nl ()
        1
    else 0

let cryptoStNote (name: string) (feat: int) =
    putS "[CRYPTO] FAIL "
    putS name
    putS " feat="
    putd feat
    nl ()
    1

// Buffer layout inside one 8 KiB scratch buf
let cryptoStIn = 0
let cryptoStOut = 1024
let cryptoStKey = 2048
let cryptoStAux = 2304
let cryptoStCtx = 4096

let cryptoStRun (h: int) (feat: int) =
    let b = bufAddr h
    let mutable fails = 0
'''
L=[]
def c(*ls): L.extend("    "+l for l in ls)
c(f"cryptoStFill h cryptoStIn {arr(b'abc')}",
  "cryptoHash 1 (b + cryptoStOut) (b + cryptoStIn) 3 feat |> ignore",
  f'fails <- fails + cryptoStCheck "sha1 abc" feat h cryptoStOut {arr(hashlib.sha1(b"abc").digest())}',
  "cryptoHash 3 (b + cryptoStOut) (b + cryptoStIn) 3 feat |> ignore",
  f'fails <- fails + cryptoStCheck "sha256 abc" feat h cryptoStOut {arr(hashlib.sha256(b"abc").digest())}',
  "cryptoHash 5 (b + cryptoStOut) (b + cryptoStIn) 3 feat |> ignore",
  f'fails <- fails + cryptoStCheck "sha512 abc" feat h cryptoStOut {arr(hashlib.sha512(b"abc").digest())}')
key=bytes([0x0b]*20)
c(f"cryptoStFill h cryptoStKey {arr(key)}", f"cryptoStFill h cryptoStIn {arr(b'Hi There')}",
  "cryptoHmac 3 (b + cryptoStOut) (b + cryptoStKey) 20 (b + cryptoStIn) 8 feat |> ignore",
  f'fails <- fails + cryptoStCheck "hmac-sha256 rfc4231" feat h cryptoStOut {arr(hmac.new(key,b"Hi There","sha256").digest())}')
# WPA2 PSK: IEEE 802.11 J.4 "password" / "IEEE"
psk=hashlib.pbkdf2_hmac("sha1",b"password",b"IEEE",4096,32)
c(f"cryptoStFill h cryptoStKey {arr(b'password')}", f"cryptoStFill h cryptoStIn {arr(b'IEEE')}",
  "let t0 = cpuRdtsc ()",
  "cryptoPbkdf2 1 (b + cryptoStOut) 32 (b + cryptoStKey) 8 (b + cryptoStIn) 4 4096 feat |> ignore",
  "let dt = cpuRdtsc () - t0",
  f'fails <- fails + cryptoStCheck "pbkdf2-sha1 wpa psk" feat h cryptoStOut {arr(psk)}',
  'putS "[CRYPTO] pbkdf2-sha1 4096 (WPA PSK) feat="', "putd feat", 'putS " tsc="', "putd dt",
  'if tscPerLapicX256 > 0 then', '    putS " ~ms="', '    putd ((dt * 256 / tscPerLapicX256) / 1000000)', "nl ()")
k=bytes(range(16)); pt=bytes.fromhex("00112233445566778899aabbccddeeff")
c(f"cryptoStFill h cryptoStKey {arr(k)}", f"cryptoStFill h cryptoStIn {arr(pt)}",
  "cryptoAesInit (b + cryptoStCtx) (b + cryptoStKey) 16 feat |> ignore",
  "cryptoAesEcbEncrypt (b + cryptoStCtx) (b + cryptoStIn) (b + cryptoStOut) 1 feat |> ignore",
  f'fails <- fails + cryptoStCheck "aes-128 fips197" feat h cryptoStOut {arr(bytes.fromhex("69c4e0d86a7b0430d8cdb78070b4c55a"))}',
  "cryptoAesEcbDecrypt (b + cryptoStCtx) (b + cryptoStOut) (b + cryptoStAux) 1 feat |> ignore",
  f'fails <- fails + cryptoStCheck "aes-128 fips197 dec" feat h cryptoStAux {arr(pt)}')
# GCM TC2
c("bufFill h cryptoStKey 64 0", "bufFill h cryptoStIn 16 0",
  "cryptoAesInit (b + cryptoStCtx) (b + cryptoStKey) 16 feat |> ignore",
  "cryptoAesGcmEncrypt (b + cryptoStCtx) (b + cryptoStKey + 32) 12 (b + cryptoStKey) 0 (b + cryptoStIn) (b + cryptoStOut) 16 (b + cryptoStAux) 16 feat |> ignore",
  f'fails <- fails + cryptoStCheck "aes-gcm tc2 ct" feat h cryptoStOut {arr(bytes.fromhex("0388dace60b6a392f328c2b971b2fe78"))}',
  f'fails <- fails + cryptoStCheck "aes-gcm tc2 tag" feat h cryptoStAux {arr(bytes.fromhex("ab6e47d42cec13bdf53a67b21257bddf"))}',
  "if cryptoAesGcmDecrypt (b + cryptoStCtx) (b + cryptoStKey + 32) 12 (b + cryptoStKey) 0 (b + cryptoStOut) (b + cryptoStIn) 16 (b + cryptoStAux) 16 feat <> 1 then fails <- fails + 1")
# CCM RFC 3610 #1 and CMAC RFC4493 ex2 and keywrap rfc3394 4.1
ccmk=bytes(range(0xc0,0xd0)); ccmn=bytes.fromhex("00000003020100a0a1a2a3a4a5"); ccmin=bytes(range(0,0x1f))
c(f"cryptoStFill h cryptoStKey {arr(ccmk)}", f"cryptoStFill h (cryptoStKey + 32) {arr(ccmn)}", f"cryptoStFill h cryptoStIn {arr(ccmin)}",
  "cryptoAesInit (b + cryptoStCtx) (b + cryptoStKey) 16 feat |> ignore",
  "cryptoAesCcmEncrypt (b + cryptoStCtx) (b + cryptoStKey + 32) 13 (b + cryptoStIn) 8 (b + cryptoStIn + 8) (b + cryptoStOut) 23 (b + cryptoStAux) 8 feat |> ignore",
  f'fails <- fails + cryptoStCheck "aes-ccm rfc3610 ct" feat h cryptoStOut {arr(bytes.fromhex("588C979A61C663D2F066D0C2C0F989806D5F6B61DAC384"))}',
  f'fails <- fails + cryptoStCheck "aes-ccm rfc3610 tag" feat h cryptoStAux {arr(bytes.fromhex("17E8D12CFDF926E0"))}')
cmk=bytes.fromhex("2b7e151628aed2a6abf7158809cf4f3c"); cmm=bytes.fromhex("6bc1bee22e409f96e93d7e117393172a")
c(f"cryptoStFill h cryptoStKey {arr(cmk)}", f"cryptoStFill h cryptoStIn {arr(cmm)}",
  "cryptoAesInit (b + cryptoStCtx) (b + cryptoStKey) 16 feat |> ignore",
  "cryptoAesCmac (b + cryptoStCtx) (b + cryptoStOut) (b + cryptoStIn) 16 feat |> ignore",
  f'fails <- fails + cryptoStCheck "aes-cmac rfc4493" feat h cryptoStOut {arr(bytes.fromhex("070a16b46b4d4144f79bdd9dd04a287c"))}')
kek=bytes.fromhex("000102030405060708090A0B0C0D0E0F"); kd=bytes.fromhex("00112233445566778899AABBCCDDEEFF")
c(f"cryptoStFill h cryptoStKey {arr(kek)}", f"cryptoStFill h cryptoStIn {arr(kd)}",
  "cryptoAesInit (b + cryptoStCtx) (b + cryptoStKey) 16 feat |> ignore",
  "cryptoAesKeyWrap (b + cryptoStCtx) (b + cryptoStOut) (b + cryptoStIn) 16 feat |> ignore",
  f'fails <- fails + cryptoStCheck "aes-kw rfc3394" feat h cryptoStOut {arr(bytes.fromhex("1FA68B0A8112B447AEF34BD8FB5A7B829D3E862371D2CFE5"))}',
  "if cryptoAesKeyUnwrap (b + cryptoStCtx) (b + cryptoStAux) (b + cryptoStOut) 24 feat <> 16 then fails <- fails + 1",
  f'fails <- fails + cryptoStCheck "aes-kw rfc3394 unwrap" feat h cryptoStAux {arr(kd)}')
ck=bytes(range(0x80,0xa0)); nonce=bytes.fromhex("070000004041424344454647"); aad=bytes.fromhex("50515253c0c1c2c3c4c5c6c7")
ct=bytes.fromhex("d31a8d34648e60db7b86afbc53ef7ec2a4aded51296e08fea9e2b5a736ee62d63dbea45e8ca9671282fafb69da92728b1a71de0a9e060b2905d6a5b67ecd3b3692ddbd7f2d778b8c9803aee328091b58fab324e4fad675945585808b4831d7bc3ff4def08e4b7a9de576d26586cec64b6116")
c(f"cryptoStFill h cryptoStKey {arr(ck)}", f"cryptoStFill h (cryptoStKey + 32) {arr(nonce)}", f"cryptoStFill h (cryptoStKey + 64) {arr(aad)}", f"cryptoStFill h cryptoStIn {arr(sun)}",
  f"cryptoChacha20Poly1305Encrypt (b + cryptoStKey) (b + cryptoStKey + 32) (b + cryptoStKey + 64) 12 (b + cryptoStIn) (b + cryptoStOut) {len(sun)} (b + cryptoStAux) |> ignore",
  f'fails <- fails + cryptoStCheck "chacha20-poly1305 rfc8439 ct" feat h cryptoStOut {arr(ct)}',
  f'fails <- fails + cryptoStCheck "chacha20-poly1305 rfc8439 tag" feat h cryptoStAux {arr(bytes.fromhex("1ae10b594f09e26a7e902ecbd0600691"))}')
c("fails")
# Public key: once (no CPU-feature paths except hashing)
L.append("")
L.append("let cryptoStRunEc (h: int) (feat: int) =")
L.append("    let b = bufAddr h")
L.append("    let mutable fails = 0")
x_priv=bytes.fromhex("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a")
c(f"cryptoStFill h cryptoStKey {arr(x_priv)}",
  "if cryptoX25519Base (b + cryptoStOut) (b + cryptoStKey) <> 1 then fails <- fails + 1",
  f'fails <- fails + cryptoStCheck "x25519 rfc7748 6.1" feat h cryptoStOut {arr(bytes.fromhex("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a"))}')
two=bytes(31)+b"\x02"
c(f"cryptoStFill h cryptoStKey {arr(two)}",
  "if cryptoP256BaseMul (b + cryptoStOut) (b + cryptoStKey) <> 1 then fails <- fails + 1",
  f'fails <- fails + cryptoStCheck "p256 2G" feat h cryptoStOut {arr(bytes.fromhex("7cf27b188d034f7e8a52380304b51ac3c08969e277f21b35a60b48fc4766997807775510db8ed040293d9ac69f7430dbba7dade63ce982299e04b79d227873d1"))}')
edsk=bytes.fromhex("4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb")
c(f"cryptoStFill h cryptoStKey {arr(edsk)}", "bufWr8 h cryptoStIn 0x72",
  "cryptoEd25519Sign (b + cryptoStOut) (b + cryptoStKey) (b + cryptoStIn) 1 feat |> ignore",
  f'fails <- fails + cryptoStCheck "ed25519 rfc8032 test2" feat h cryptoStOut {arr(bytes.fromhex("92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00"))}',
  f"cryptoStFill h cryptoStAux {arr(bytes.fromhex('3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c'))}",
  "if cryptoEd25519Verify (b + cryptoStOut) (b + cryptoStAux) (b + cryptoStIn) 1 feat <> 1 then fails <- fails + 1")
c(f"cryptoStFill h cryptoStKey {arr(b'byteme')}", f"cryptoStFill h (cryptoStKey + 16) {arr(b'mekmitasdigoat')}", f"cryptoStFill h (cryptoStKey + 32) {arr(b'psk4internet')}",
  f"cryptoStFill h (cryptoStKey + 48) {arr(bytes.fromhex('00095b66ec1e'))}", f"cryptoStFill h (cryptoStKey + 56) {arr(bytes.fromhex('000b6bd90246'))}",
  "if cryptoSaePt (b + cryptoStAux) (b + cryptoStKey) 6 (b + cryptoStKey + 16) 14 (b + cryptoStKey + 32) 12 feat <> 1 then fails <- fails + 1",
  "if cryptoSaePweH2e (b + cryptoStOut) (b + cryptoStAux) (b + cryptoStKey + 48) (b + cryptoStKey + 56) feat <> 1 then fails <- fails + 1",
  f'fails <- fails + cryptoStCheck "sae h2e pwe 802.11 j.10" feat h cryptoStOut {arr(bytes.fromhex("c93049b9e64000f848201649e999f2b5c22dea69b5632c9df4d633b8aa1f6c1e73634e94b53d82e7383a8d258199d9dc1a5ee8269d060382ccbf33e614ff59a0"))}')
c("fails")

# Modes + WPA KDFs (feat 0 and hw): CTR/CBC (SP 800-38A F.5.1/F.2.1 + a partial CTR block),
# XTS (ciphertext stealing, 37 bytes; values from pyca/cryptography), 802.11 PRF and KDF.
from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes
L.append("")
L.append("let cryptoStRunModes (h: int) (feat: int) =")
L.append("    let b = bufAddr h")
L.append("    let mutable fails = 0")
sk=bytes.fromhex("2b7e151628aed2a6abf7158809cf4f3c")
spt=bytes.fromhex("6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e5130c81c46a35ce411")
ctr0=bytes.fromhex("f0f1f2f3f4f5f6f7f8f9fafbfcfdfeff")
ctrct=Cipher(algorithms.AES(sk),modes.CTR(ctr0)).encryptor().update(spt)
assert ctrct[:16].hex()=="874d6191b620e3261bef6864990db6ce"
c(f"cryptoStFill h cryptoStKey {arr(sk)}", f"cryptoStFill h (cryptoStKey + 32) {arr(ctr0)}", f"cryptoStFill h cryptoStIn {arr(spt)}",
  "cryptoAesInit (b + cryptoStCtx) (b + cryptoStKey) 16 feat |> ignore",
  f"cryptoAesCtr (b + cryptoStCtx) (b + cryptoStKey + 32) (b + cryptoStIn) (b + cryptoStOut) {len(spt)} feat |> ignore",
  f'fails <- fails + cryptoStCheck "aes-ctr sp800-38a f.5.1" feat h cryptoStOut {arr(ctrct)}')
iv=bytes(range(16)); cpt=spt[:32]
cbcct=Cipher(algorithms.AES(sk),modes.CBC(iv)).encryptor().update(cpt)
assert cbcct[:16].hex()=="7649abac8119b246cee98e9b12e9197d"
c(f"cryptoStFill h (cryptoStKey + 32) {arr(iv)}",
  "cryptoAesCbcEncrypt (b + cryptoStCtx) (b + cryptoStKey + 32) (b + cryptoStIn) (b + cryptoStOut) 2 feat |> ignore",
  f'fails <- fails + cryptoStCheck "aes-cbc sp800-38a f.2.1" feat h cryptoStOut {arr(cbcct)}',
  f"cryptoStFill h (cryptoStKey + 32) {arr(iv)}",
  "cryptoAesCbcDecrypt (b + cryptoStCtx) (b + cryptoStKey + 32) (b + cryptoStOut) (b + cryptoStAux) 2 feat |> ignore",
  f'fails <- fails + cryptoStCheck "aes-cbc sp800-38a f.2.1 dec" feat h cryptoStAux {arr(cpt)}')
k1=bytes(range(0x10,0x30)); k2=bytes(range(0x40,0x60)); tw=bytes.fromhex("0123456789abcdef0000000000000000")
xpt=bytes((7*i+3)&255 for i in range(37))
xct=Cipher(algorithms.AES(k1+k2),modes.XTS(tw)).encryptor().update(xpt)
c(f"cryptoStFill h cryptoStKey {arr(k1)}", f"cryptoStFill h (cryptoStKey + 32) {arr(k2)}", f"cryptoStFill h (cryptoStKey + 64) {arr(tw)}", f"cryptoStFill h cryptoStIn {arr(xpt)}",
  "cryptoAesInit (b + cryptoStCtx) (b + cryptoStKey) 32 feat |> ignore",
  "cryptoAesInit (b + cryptoStCtx + 1536) (b + cryptoStKey + 32) 32 feat |> ignore",
  f"cryptoAesXtsEncrypt (b + cryptoStCtx) (b + cryptoStCtx + 1536) (b + cryptoStKey + 64) (b + cryptoStIn) (b + cryptoStOut) {len(xpt)} feat |> ignore",
  f'fails <- fails + cryptoStCheck "aes-256-xts cts" feat h cryptoStOut {arr(xct)}',
  f"cryptoAesXtsDecrypt (b + cryptoStCtx) (b + cryptoStCtx + 1536) (b + cryptoStKey + 64) (b + cryptoStOut) (b + cryptoStAux) {len(xpt)} feat |> ignore",
  f'fails <- fails + cryptoStCheck "aes-256-xts cts dec" feat h cryptoStAux {arr(xpt)}')
pmk=bytes((11*i+5)&255 for i in range(32)); plab=b"Pairwise key expansion"; pdat=bytes((13*i+1)&255 for i in range(76))
def wprf(key,label,data,n):
    o=b"";i=0
    while len(o)<n: o+=hmac.new(key,label+b"\0"+data+bytes([i]),"sha1").digest(); i+=1
    return o[:n]
c(f"cryptoStFill h cryptoStKey {arr(pmk)}", f"cryptoStFill h (cryptoStKey + 64) {arr(plab)}", f"cryptoStFill h cryptoStIn {arr(pdat)}",
  f"cryptoWlanPrf (b + cryptoStOut) 48 (b + cryptoStKey) 32 (b + cryptoStKey + 64) {len(plab)} (b + cryptoStIn) {len(pdat)} feat |> ignore",
  f'fails <- fails + cryptoStCheck "802.11 prf-384 ptk" feat h cryptoStOut {arr(wprf(pmk,plab,pdat,48))}')
def wkdf(alg,key,label,ctx,bits):
    o=b"";i=1
    while len(o)*8<bits: o+=hmac.new(key,i.to_bytes(2,"little")+label+ctx+bits.to_bytes(2,"little"),alg).digest(); i+=1
    return o[:(bits+7)//8]
c(f"cryptoWlanKdf 3 (b + cryptoStOut) 384 (b + cryptoStKey) 32 (b + cryptoStKey + 64) {len(plab)} (b + cryptoStIn) {len(pdat)} feat |> ignore",
  f'fails <- fails + cryptoStCheck "802.11 kdf-sha256-384" feat h cryptoStOut {arr(wkdf("sha256",pmk,plab,pdat,384))}',
  f"cryptoWlanKdf 4 (b + cryptoStOut) 704 (b + cryptoStKey) 32 (b + cryptoStKey + 64) {len(plab)} (b + cryptoStIn) {len(pdat)} feat |> ignore",
  f'fails <- fails + cryptoStCheck "802.11 kdf-sha384-704" feat h cryptoStOut {arr(wkdf("sha384",pmk,plab,pdat,704))}')
c("fails")

# Signature verification (TLS): ECDSA P-256, RSA-2048 PKCS#1 v1.5 and PSS, Wycheproof valid vectors
import json, os
VD=os.path.join(os.path.dirname(os.path.abspath(__file__)),"..","ov","harness","cryptotest","vectors")
def firstValid(f):
    d=json.load(open(os.path.join(VD,f)))
    for g in d["testGroups"]:
        for t in g["tests"]:
            if t["result"]=="valid" and t["msg"]!="": return g,t
L.append("")
L.append("let cryptoStRunVerify (h: int) (feat: int) =")
L.append("    let b = bufAddr h")
L.append("    let mutable fails = 0")
g,t=firstValid("ecdsa_secp256r1_sha256_p1363_test.json")
pub=bytes.fromhex(g["publicKey"]["uncompressed"])[1:]; sg=bytes.fromhex(t["sig"]); hh=hashlib.sha256(bytes.fromhex(t["msg"])).digest()
c(f"cryptoStFill h cryptoStIn {arr(sg)}", f"cryptoStFill h cryptoStOut {arr(pub)}", f"cryptoStFill h cryptoStKey {arr(hh)}",
  "if cryptoP256EcdsaVerify (b + cryptoStIn) (b + cryptoStOut) (b + cryptoStKey) 32 <> 1 then fails <- fails + cryptoStNote \"ecdsa-p256 wycheproof\" feat",
  "bufWr8 h cryptoStKey (bufRd8 h cryptoStKey ^^^ 1)",
  "if cryptoP256EcdsaVerify (b + cryptoStIn) (b + cryptoStOut) (b + cryptoStKey) 32 <> 0 then fails <- fails + cryptoStNote \"ecdsa-p256 bad hash\" feat")
def trim(b):
    i=0
    while b[i]==0: i+=1
    return b[i:]
for f,kind in [("rsa_signature_2048_sha256_test.json","pkcs1"),("rsa_pss_2048_sha256_mgf1_32_test.json","pss")]:
    g,t=firstValid(f)
    n=trim(bytes.fromhex(g["publicKey"]["modulus"])); e=int(g["publicKey"]["publicExponent"],16)
    sg=bytes.fromhex(t["sig"]); hh=hashlib.sha256(bytes.fromhex(t["msg"])).digest()
    assert len(n)==256 and len(sg)==256
    call = (f"cryptoRsaPkcs1Verify (b + cryptoStIn) 256 (b + cryptoStOut) 256 {e} (b + cryptoStKey) 3" if kind=="pkcs1"
            else f"cryptoRsaPssVerify (b + cryptoStIn) 256 (b + cryptoStOut) 256 {e} (b + cryptoStKey) 3 3 32 feat")
    c(f"cryptoStFill h cryptoStIn {arr(sg)}", f"cryptoStFill h cryptoStOut {arr(n)}", f"cryptoStFill h cryptoStKey {arr(hh)}",
      f"if {call} <> 1 then fails <- fails + cryptoStNote \"rsa-2048 {kind} wycheproof\" feat",
      "bufWr8 h cryptoStKey (bufRd8 h cryptoStKey ^^^ 1)",
      f"if {call} <> 0 then fails <- fails + cryptoStNote \"rsa-2048 {kind} bad hash\" feat")
c("fails")
# Bluetooth LE Secure Connections (Core 5.3 Vol 3 Part H Appendix D)
L.append("")
L.append("let cryptoStRunLe (h: int) (feat: int) =")
L.append("    let b = bufAddr h")
L.append("    let mutable fails = 0")
H=bytes.fromhex
u=H("20b003d2f297be2c5e2c83a7e9f9a5b9eff49111acf4fddbcc0301480e359de6"); v=H("55188b3d32f6bb9a900afcfbeed4e72a59cb9ac2f19d7cfb6b4fdd49f47fc5fd")
x=H("d5cb8454d177733effffb2ec712baeab"); y=H("a6e8e7cc25a75f6e216583f7ff3dc4cf")
w=H("ec0234a357c8ad05341010a60a397d9b99796b13b4f866f1868d34f373bfa698"); a1=H("0056123737bfce"); a2=H("00a713702dcfc1")
# In: u@0 v@32 x@64 y@80 w@96 a1@128 a2@136 r@144 io@160 irk@176 prand@192
c(f"cryptoStFill h cryptoStIn {arr(u+v+x+y+w+a1+bytes(1)+a2+bytes(1)+H('12a3343bb453bb5408da42d20c2d0fc8')+H('010102')+bytes(13)+H('ec0234a357c8ad05341010a60a397d9b')+H('708194'))}",
  "let i = b + cryptoStIn",
  "cryptoLeF4 (b + cryptoStOut) i (i + 32) (i + 64) 0 feat |> ignore",
  f'fails <- fails + cryptoStCheck "le-sc f4 d.2" feat h cryptoStOut {arr(H("f2c916f107a9bd1cf1eda1bea974872d"))}',
  "cryptoLeF5 (b + cryptoStOut) (i + 96) (i + 64) (i + 80) (i + 128) (i + 136) feat |> ignore",
  f'fails <- fails + cryptoStCheck "le-sc f5 d.3" feat h cryptoStOut {arr(H("2965f176a1084a02fd3f6a20ce636e206986791169d7cd23980522b594750a38"))}',
  "cryptoLeF6 (b + cryptoStAux) (b + cryptoStOut) (i + 64) (i + 80) (i + 144) (i + 160) (i + 128) (i + 136) feat |> ignore",
  f'fails <- fails + cryptoStCheck "le-sc f6 d.4" feat h cryptoStAux {arr(H("e3c473989cd0e8c5d26c0b09da958f61"))}',
  'if cryptoLeG2 i (i + 32) (i + 64) (i + 80) feat <> 0x2f9ed5ba then fails <- fails + cryptoStNote "le-sc g2 d.5" feat',
  "cryptoLeAh (b + cryptoStOut) (i + 176) (i + 192) feat |> ignore",
  f'fails <- fails + cryptoStCheck "le-sc ah d.7" feat h cryptoStOut {arr(H("0dfbaa"))}')
c("fails")
tail='''
let cryptoSelfTest () =
    let h = cryptoCtxNew 8192
    let hw = cryptoFeatures ()
    putS "[CRYPTO] features="
    putd hw
    nl ()
    let f0 = cryptoStRun h 0
    let f1 = if hw <> 0 then cryptoStRun h hw else 0
    let f3 = cryptoStRunModes h 0
    let f4 = if hw <> 0 then cryptoStRunModes h hw else 0
    let t0 = cpuRdtsc ()
    let f2 = cryptoStRunEc h hw
    let f5 = cryptoStRunVerify h 0
    let f6 = if hw <> 0 then cryptoStRunVerify h hw else 0
    let f7 = cryptoStRunLe h 0
    let f8 = if hw <> 0 then cryptoStRunLe h hw else 0
    putS "[CRYPTO] public-key vectors (x25519, p256, ed25519, sae h2e, ecdsa, rsa) tsc="
    putd (cpuRdtsc () - t0)
    nl ()
    cryptoCtxFree h
    if f0 + f1 + f2 + f3 + f4 + f5 + f6 + f7 + f8 = 0 then putS "[CRYPTO] self-test PASS\\n"
    else
        putS "[CRYPTO] self-test FAIL\\n"
        kernelPanic "crypto self-test failed (see [CRYPTO] lines)"
'''

def port32(t):
    t = t.replace("let i = b + cryptoStIn", "let i = cryptoStIn")
    t = re.sub(r"\(i \+ (\d+)\)", r"(b + i + \1)", t)
    t = t.replace("cryptoLeF4 (b + cryptoStOut) i ", "cryptoLeF4 (b + cryptoStOut) (b + i) ")
    t = t.replace("cryptoLeG2 i ", "cryptoLeG2 (b + i) ")
    t = re.sub(r"\(b \+ ([A-Za-z_]\w*)\)", r"(kRaw (kAdd b \1))", t)
    t = re.sub(r"\(b \+ ([^()]+?)\)", r"(kRaw (kAdd b (\1)))", t)
    t = t.replace("let b = bufAddr h", "let b = bufAddrK h")
    t = re.sub(r"\bbuf(Wr8|Rd8|Fill) h\b", r"buf\1 (bufRaw h)", t)
    t = re.sub(r"\(h: int\)", "(h: BufH)", t)
    t = t.replace("let t0 = cpuRdtsc ()", "let t0 = int64 (cpuRdtsc ())")
    t = t.replace("let dt = cpuRdtsc () - t0", "let dt = int64 (cpuRdtsc ()) - t0")
    t = t.replace('putS " tsc="\n    putd dt', 'putS " ktsc="\n    putd (int (dt / 1000L))')
    t = t.replace("putd ((dt * 256 / tscPerLapicX256) / 1000000)", "putd (int ((dt * 256L / int64 tscPerLapicX256) / 1000000L))")
    t = t.replace('ecdsa, rsa) tsc="\n    putd (cpuRdtsc () - t0)', 'ecdsa, rsa) ktsc="\n    putd (int ((int64 (cpuRdtsc ()) - t0) / 1000L))')
    return t
def bytes22(t):
    # RC.22: KPtr offsets are int<bytes>; the scratch layout carries the unit at its source
    for nm in ("In","Out","Key","Aux","Ctx"):
        t = re.sub(r"^let cryptoSt%s = (\d+)$" % nm, r"let cryptoSt%s = \1<bytes>" % nm, t, flags=re.M)
    t = t.replace("""let cryptoStFill (h: BufH) (off: int) (b: int[]) =
    for i in 0 .. b.Length - 1 do bufWr8 (bufRaw h) (off + i) b.[i]""",
"""let cryptoStFill (h: BufH) (off: int<bytes>) (b: int[]) =
    let k = kAdd (bufAddrK h) off
    for i in 0 .. b.Length - 1 do kWr8 k (i * 1<bytes>) b.[i]""")
    t = t.replace("""let cryptoStCheck (name: string) (feat: int) (h: BufH) (off: int) (exp: int[]) =
    let mutable bad = 0
    for i in 0 .. exp.Length - 1 do
        if bufRd8 (bufRaw h) (off + i) <> exp.[i] then bad <- bad + 1""",
"""let cryptoStCheck (name: string) (feat: int) (h: BufH) (off: int<bytes>) (exp: int[]) =
    let k = kAdd (bufAddrK h) off
    let mutable bad = 0
    for i in 0 .. exp.Length - 1 do
        if kRd8 k (i * 1<bytes>) <> exp.[i] then bad <- bad + 1""")
    t = re.sub(r"bufFill \(bufRaw h\) (cryptoSt\w+) (\d+) 0", r"kZero (kAdd (bufAddrK h) \1) \2<bytes>", t)
    t = t.replace("bufWr8 (bufRaw h) cryptoStKey (bufRd8 (bufRaw h) cryptoStKey ^^^ 1)", "kWr8 (bufAddrK h) cryptoStKey (kRd8 (bufAddrK h) cryptoStKey ^^^ 1)")
    t = t.replace("bufWr8 (bufRaw h) cryptoStIn 0x72", "kWr8 (bufAddrK h) cryptoStIn 0x72")
    t = t.replace("let i = cryptoStIn", "let i = kAdd b cryptoStIn")
    t = re.sub(r"kAdd b \(i \+ (\d+)\)", r"kAdd i \1<bytes>", t)
    t = t.replace("(kAdd b i)", "i")
    t = re.sub(r"kAdd b \((cryptoSt\w+) \+ (\d+)\)", r"kAdd (kAdd b \1) \2<bytes>", t)
    return t

exec(open('time22.py').read())
import re
open("crypto.fs","w").write(fill22(time22(bytes22(port32(hdr+"\n".join(L)+"\n"+tail))))+open("twins_k.fs").read())
