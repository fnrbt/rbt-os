import re
s = open('mkos.py').read()
old_wr = s[s.index("/// New zeroed context/key buf"):s.index("// ---------------------------------------------------------------------------\n// Boot self-test")]
new_wr = '''/// Raw address for the crypto_* intrinsics. The fsc prelude types their
/// pointer arguments as int; the rbt port retypes them (track RB2, W6).
let cryptoAt (k: KPtr) (off: int) : int = int (kAdd k off)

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
    elif cryptoAesInit (cryptoAt (bufAddrK h) 0) (cryptoAt key 0) keyLen feat = 0 then
        cryptoCtxFree h
        bufH 0
    else h

/// Fill [out, out+len) from RDSEED (else RDRAND); 1 on success, 0 when the CPU has neither.
let cryptoRandom (out: KPtr) (len: int) =
    let f = cryptoFeatures ()
    if f &&& CRYPTO_FEAT_RDSEED <> 0 then cryptoRandFill (cryptoAt out 0) len 1
    elif f &&& CRYPTO_FEAT_RDRAND <> 0 then cryptoRandFill (cryptoAt out 0) len 0
    else 0

'''
s = s.replace(old_wr, new_wr)
# post-process the generated text: typed buf handle and addresses, int64 TSC
post = r'''
def port32(t):
    t = t.replace("let i = b + cryptoStIn", "let i = cryptoStIn")
    t = re.sub(r"\(i \+ (\d+)\)", r"(b + i + \1)", t)
    t = t.replace("cryptoLeF4 (b + cryptoStOut) i ", "cryptoLeF4 (b + cryptoStOut) (b + i) ")
    t = t.replace("cryptoLeG2 i ", "cryptoLeG2 (b + i) ")
    t = re.sub(r"\(b \+ ([A-Za-z_]\w*)\)", r"(cryptoAt b \1)", t)
    t = re.sub(r"\(b \+ ([^()]+?)\)", r"(cryptoAt b (\1))", t)
    t = t.replace("let b = bufAddr h", "let b = bufAddrK h")
    t = re.sub(r"\bbuf(Wr8|Rd8|Fill) h\b", r"buf\1 (bufRaw h)", t)
    t = re.sub(r"\(h: int\)", "(h: BufH)", t)
    t = t.replace("let t0 = cpuRdtsc ()", "let t0 = int64 (cpuRdtsc ())")
    t = t.replace("let dt = cpuRdtsc () - t0", "let dt = int64 (cpuRdtsc ()) - t0")
    t = t.replace('putS " tsc="\n    putd dt', 'putS " ktsc="\n    putd (int (dt / 1000L))')
    t = t.replace("putd ((dt * 256 / tscPerLapicX256) / 1000000)", "putd (int ((dt * 256L / int64 tscPerLapicX256) / 1000000L))")
    t = t.replace('ecdsa, rsa) tsc="\n    putd (cpuRdtsc () - t0)', 'ecdsa, rsa) ktsc="\n    putd (int ((int64 (cpuRdtsc ()) - t0) / 1000L))')
    return t
'''
s = s.replace('open("crypto.fs","w").write(hdr+"\\n".join(L)+"\\n"+tail)', post + 'import re\nopen("crypto.fs","w").write(port32(hdr+"\\n".join(L)+"\\n"+tail))')
open('mkos.py', 'w').write(s)
