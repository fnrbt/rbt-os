import hashlib, hmac
def arr(b): return "[| " + "; ".join(str(x) for x in b) + " |]"
abc=b"abc"
cases=[]
# hash sha256 "abc", sha1, sha512
sun=b"Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it."
out=[]
out.append('''// Crypto intrinsics end to end through fsc (host run). Standard vectors:
// FIPS 180-4, RFC 4231, RFC 6070, FIPS 197, NIST GCM TC2, RFC 8439 2.8.2.
// Each case runs with feat = 0 (software paths) and feat = cryptoCpuFeatures ()
// and allocates between calls so FSC_GC_TORTURE=1 moves the buffers around.
// Buffers are int arrays; their addresses are taken right at each call (no
// allocation in between), so a moving GC can't leave a stale pointer.
let mem (n: int) : int[] = Array.zeroCreate ((n + 7) / 8 + 1)
let addr (a: int[]) = objAddr a + 16
let fill (a: int[]) (b: int[]) =
    for i in 0 .. b.Length - 1 do ptrWrite8 (addr a + i) b.[i]
let mutable fails = 0
let mutable passes = 0
let check (name: string) (a: int[]) (exp: int[]) =
    let mutable ok = true
    for i in 0 .. exp.Length - 1 do
        if ptrRead8 (addr a + i) <> exp.[i] then ok <- false
    if ok then passes <- passes + 1
    else
        fails <- fails + 1
        printfn "FAIL %s" name
let rec build (i: int) (acc: (int * int) list) = if i = 0 then acc else build (i - 1) ((i, i * 2) :: acc)
let churn (k: int) = List.length (build k [])
let runAll (feat: int) =
''')
def case(lines): out.extend("    "+l for l in lines)
msg=abc
case([f"let m = mem 3", f"fill m {arr(msg)}", "let o = mem 64", "churn 50 |> ignore",
      "let r = cryptoHash 3 (addr o) (addr m) 3 feat", f'check "sha256 abc" o {arr(hashlib.sha256(abc).digest())}',
      "if r <> 32 then fails <- fails + 1",
      "cryptoHash 1 (addr o) (addr m) 3 feat |> ignore", f'check "sha1 abc" o {arr(hashlib.sha1(abc).digest())}',
      "churn 30 |> ignore",
      "cryptoHash 5 (addr o) (addr m) 3 feat |> ignore", f'check "sha512 abc" o {arr(hashlib.sha512(abc).digest())}'])
key=bytes([0x0b]*20); data=b"Hi There"
case([f"let k = mem 20", f"fill k {arr(key)}", "let d = mem 8", f"fill d {arr(data)}", "churn 40 |> ignore",
      "cryptoHmac 3 (addr o) (addr k) 20 (addr d) 8 feat |> ignore", f'check "hmac-sha256 rfc4231 1" o {arr(hmac.new(key,data,"sha256").digest())}'])
pw=b"password"; salt=b"salt"
case(["let pw = mem 8", f"fill pw {arr(pw)}", "let sa = mem 4", f"fill sa {arr(salt)}", "churn 20 |> ignore",
      "cryptoPbkdf2 1 (addr o) 20 (addr pw) 8 (addr sa) 4 4096 feat |> ignore", f'check "pbkdf2-sha1 rfc6070 4096" o {arr(hashlib.pbkdf2_hmac("sha1",pw,salt,4096,20))}'])
k=bytes(range(16)); pt=bytes.fromhex("00112233445566778899aabbccddeeff")
case(["let ac = mem 1472", "let ak = mem 16", f"fill ak {arr(k)}", "let ap = mem 16", f"fill ap {arr(pt)}", "churn 60 |> ignore",
      "cryptoAesInit (addr ac) (addr ak) 16 feat |> ignore", "let ao = mem 16",
      "cryptoAesEcbEncrypt (addr ac) (addr ap) (addr ao) 1 feat |> ignore", f'check "aes-128 fips197" ao {arr(bytes.fromhex("69c4e0d86a7b0430d8cdb78070b4c55a"))}',
      "cryptoAesEcbDecrypt (addr ac) (addr ao) (addr ap) 1 feat |> ignore", f'check "aes-128 fips197 dec" ap {arr(pt)}'])
# GCM TC2: zero key, zero iv 12, pt zero 16
case(["let gk = mem 16", "cryptoAesInit (addr ac) (addr gk) 16 feat |> ignore", "let iv = mem 12", "let gp = mem 16", "let gc = mem 16", "let tg = mem 16", "churn 10 |> ignore",
      "cryptoAesGcmEncrypt (addr ac) (addr iv) 12 (addr iv) 0 (addr gp) (addr gc) 16 (addr tg) 16 feat |> ignore",
      f'check "gcm tc2 ct" gc {arr(bytes.fromhex("0388dace60b6a392f328c2b971b2fe78"))}', f'check "gcm tc2 tag" tg {arr(bytes.fromhex("ab6e47d42cec13bdf53a67b21257bddf"))}',
      "let okv = cryptoAesGcmDecrypt (addr ac) (addr iv) 12 (addr iv) 0 (addr gc) (addr gp) 16 (addr tg) 16 feat",
      'if okv <> 1 then (fails <- fails + 1; printfn "FAIL gcm dec ok")'])
ck=bytes(range(0x80,0xa0)); nonce=bytes.fromhex("070000004041424344454647"); aad=bytes.fromhex("50515253c0c1c2c3c4c5c6c7")
ct=bytes.fromhex("d31a8d34648e60db7b86afbc53ef7ec2a4aded51296e08fea9e2b5a736ee62d63dbea45e8ca9671282fafb69da92728b1a71de0a9e060b2905d6a5b67ecd3b3692ddbd7f2d778b8c9803aee328091b58fab324e4fad675945585808b4831d7bc3ff4def08e4b7a9de576d26586cec64b6116")
case(["let ck = mem 32", f"fill ck {arr(ck)}", "let cn = mem 12", f"fill cn {arr(nonce)}", "let ca = mem 12", f"fill ca {arr(aad)}",
      f"let cp = mem {len(sun)}", f"fill cp {arr(sun)}", f"let cc = mem {len(sun)}", "churn 70 |> ignore",
      f"cryptoChacha20Poly1305Encrypt (addr ck) (addr cn) (addr ca) 12 (addr cp) (addr cc) {len(sun)} (addr tg) |> ignore",
      f'check "chacha20-poly1305 ct" cc {arr(ct)}', f'check "chacha20-poly1305 tag" tg {arr(bytes.fromhex("1ae10b594f09e26a7e902ecbd0600691"))}'])
out.append("let runEc (feat: int) =")
case(["let xk = mem 32", f"fill xk {arr(bytes.fromhex('77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a'))}", "let xo = mem 32", "churn 30 |> ignore",
      "cryptoX25519Base (addr xo) (addr xk) |> ignore", f'check "x25519 rfc7748 6.1" xo {arr(bytes.fromhex("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a"))}',
      "let pk = mem 32", f"fill pk {arr(bytes(31)+bytes([2]))}", "let po = mem 64", "churn 30 |> ignore",
      "cryptoP256BaseMul (addr po) (addr pk) |> ignore", f'check "p256 2G" po {arr(bytes.fromhex("7cf27b188d034f7e8a52380304b51ac3c08969e277f21b35a60b48fc4766997807775510db8ed040293d9ac69f7430dbba7dade63ce982299e04b79d227873d1"))}',
      "let ek = mem 32", f"fill ek {arr(bytes.fromhex('4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb'))}", "let em = mem 1", "fill em [| 114 |]", "let es = mem 64", "churn 30 |> ignore",
      "cryptoEd25519Sign (addr es) (addr ek) (addr em) 1 feat |> ignore", f'check "ed25519 rfc8032 test2" es {arr(bytes.fromhex("92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00"))}'])
import json, os
VD=os.path.join(os.path.dirname(os.path.abspath(__file__)),"..","ov","harness","cryptotest","vectors")
def firstValid(f):
    d=json.load(open(os.path.join(VD,f)))
    for g in d["testGroups"]:
        for t in g["tests"]:
            if t["result"]=="valid" and t["msg"]!="": return g,t
def trim(b):
    i=0
    while b[i]==0: i+=1
    return b[i:]
out.append("let expect (name: string) (got: int) (exp: int) =")
out.append("    if got = exp then passes <- passes + 1")
out.append("    else")
out.append("        fails <- fails + 1")
out.append('        printfn "FAIL %s: got %d" name got')
out.append("let runVerify (feat: int) =")
g,t=firstValid("ecdsa_secp256r1_sha256_p1363_test.json")
pub=bytes.fromhex(g["publicKey"]["uncompressed"])[1:]; sg=bytes.fromhex(t["sig"]); hh=hashlib.sha256(bytes.fromhex(t["msg"])).digest()
case(["let vs = mem 64", f"fill vs {arr(sg)}", "let vp = mem 64", f"fill vp {arr(pub)}", "let vh = mem 64", f"fill vh {arr(hh)}", "churn 30 |> ignore",
      'expect "ecdsa-p256 verify" (cryptoP256EcdsaVerify (addr vs) (addr vp) (addr vh) 32) 1'])
for f,kind in [("rsa_signature_2048_sha256_test.json","pkcs1"),("rsa_pss_2048_sha256_mgf1_32_test.json","pss")]:
    g,t=firstValid(f)
    n=trim(bytes.fromhex(g["publicKey"]["modulus"])); e=int(g["publicKey"]["publicExponent"],16)
    sg=bytes.fromhex(t["sig"]); hh=hashlib.sha256(bytes.fromhex(t["msg"])).digest()
    call = (f"cryptoRsaPkcs1Verify (addr rs) 256 (addr rn) 256 {e} (addr vh) 3" if kind=="pkcs1"
            else f"cryptoRsaPssVerify (addr rs) 256 (addr rn) 256 {e} (addr vh) 3 3 32 feat")
    case([f"let rs = mem 256", f"fill rs {arr(sg)}", "let rn = mem 256", f"fill rn {arr(n)}", f"fill vh {arr(hh)}", "churn 40 |> ignore",
          f'expect "rsa-2048 {kind} verify" ({call}) 1',
          "ptrWrite8 (addr vh) (ptrRead8 (addr vh) ^^^ 1)",
          f'expect "rsa-2048 {kind} bad hash" ({call}) 0'])
out.append("runAll 0")
out.append("let hw = cryptoCpuFeatures ()")
out.append("runAll hw")
out.append("runEc hw")
out.append("runVerify 0")
out.append("runVerify hw")
out.append('printfn "crypto host: feat=%d pass=%d fail=%d" hw passes fails')
out.append("fails")
open("test_crypto_host.fsx","w").write("\n".join(out)+"\n")
