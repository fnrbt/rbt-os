def time22(t):
    # time via the layer (time.fs nowUs, int64<us>); strip the unit before subtracting
    t = t.replace("let t0 = int64 (cpuRdtsc ())", "let t0 = int64 (nowUs ())")
    t = t.replace("let dt = int64 (cpuRdtsc ()) - t0", "let dt = int64 (nowUs ()) - t0")
    old = ('    putS " ktsc="\n    putd (int (dt / 1000L))\n    if tscPerLapicX256 > 0 then\n'
           '        putS " ~ms="\n        putd (int ((dt * 256L / int64 tscPerLapicX256) / 1000000L))\n')
    assert old in t
    t = t.replace(old, '    putS " us="\n    putd (int dt)\n')
    old2 = 'ecdsa, rsa) ktsc="\n    putd (int ((int64 (cpuRdtsc ()) - t0) / 1000L))'
    assert old2 in t
    t = t.replace(old2, 'ecdsa, rsa) us="\n    putd (int (int64 (nowUs ()) - t0))')
    return t

def fill22(t):
    old = "    for i in 0 .. b.Length - 1 do kWr8 k (i * 1<bytes>) b.[i]\n"
    assert old in t
    t = t.replace(old, old + """
/// cryptoStFill at base + off (no +/- on unit-typed values: the offset goes through kAdd)
let cryptoStFillAt (h: BufH) (bas: int<bytes>) (off: int<bytes>) (b: int[]) =
    let k = kAdd (kAdd (bufAddrK h) bas) off
    for i in 0 .. b.Length - 1 do kWr8 k (i * 1<bytes>) b.[i]
""", 1)
    t = re.sub(r"cryptoStFill h \((cryptoSt\w+) \+ (\d+)\)", r"cryptoStFillAt h \1 \2<bytes>", t)
    return t
