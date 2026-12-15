#!/usr/bin/env python3
"""Generate fakegpu/Core/Media/AvcTables.fs from ffmpeg's H.264 entropy tables
(which transcribe ITU-T H.264 Tables 9-5, 9-7..9-10, 9-12..9-33, 9-44, 9-45)."""
import re, sys
src = sys.argv[1]   # ffmpeg libavcodec dir
def carr(path, name):
    t = open(path).read()
    m = re.search(r"\b" + re.escape(name) + r"\)?\s*(\[[^=]*\])\s*=\s*\{", t)
    if not m: raise SystemExit("no " + name)
    i = m.end(); depth = 1; j = i
    while depth:
        c = t[j]
        if c == '{': depth += 1
        elif c == '}': depth -= 1
        j += 1
    body = t[i:j-1]
    body = re.sub(r"//[^\n]*", "", body)
    body = re.sub(r"/\*.*?\*/", "", body, flags=re.S)
    dims = re.findall(r"\[\s*(\d*)\s*\]", m.group(1))
    inner = int(dims[-1]) if len(dims) >= 2 and dims[-1] else 0
    if inner and '{' in body:
        # 2-D initializer with possibly short rows: pad each row to its declared size
        vals = []
        for row in re.findall(r"\{([^{}]*)\}", body):
            r = [int(x) for x in re.findall(r"-?\d+", row)]
            vals += r + [0] * (inner - len(r))
        if dims[0]:
            vals += [0] * (int(dims[0]) * inner - len(vals))
        return vals
    return [int(x) for x in re.findall(r"-?\d+", body)]
cav = src + "/h264_cavlc.c"; cab = src + "/h264_cabac.c"; cb = src + "/cabac.c"
out = []
def emit(name, vals, ty="int"):
    s = "; ".join(str(v) for v in vals)
    out.append(f"let {name} : {ty}[] = [| {s} |]")
out.append("/// H.264 entropy-coding tables (ITU-T H.264 clause 9), transcribed by")
out.append("/// tools/gentables.py from ffmpeg 8.0.1 libavcodec (h264_cavlc.c, h264_cabac.c,")
out.append("/// cabac.c).  Generated: do not edit.")
out.append("module FakeGpu.Media.AvcTables")
out.append("")
out.append("// CAVLC (Tables 9-5, 9-7..9-10).  coeffToken*: [nCTable*68 + 4*TotalCoeff + TrailingOnes]")
emit("coeffTokenLen", carr(cav, "coeff_token_len"))
emit("coeffTokenBits", carr(cav, "coeff_token_bits"))
out.append("/// chroma DC (nC = -1): [4*TotalCoeff + TrailingOnes]")
emit("chromaDcCoeffTokenLen", carr(cav, "chroma_dc_coeff_token_len"))
emit("chromaDcCoeffTokenBits", carr(cav, "chroma_dc_coeff_token_bits"))
out.append("/// total_zeros for 4x4 blocks: [16*(TotalCoeff-1) + total_zeros]")
emit("totalZerosLen", carr(cav, "total_zeros_len"))
emit("totalZerosBits", carr(cav, "total_zeros_bits"))
out.append("/// total_zeros for chroma DC 2x2: [4*(TotalCoeff-1) + total_zeros]")
emit("chromaDcTotalZerosLen", carr(cav, "chroma_dc_total_zeros_len"))
emit("chromaDcTotalZerosBits", carr(cav, "chroma_dc_total_zeros_bits"))
out.append("/// run_before: [16*min(zerosLeft-1, 6) + run_before]")
emit("runLen", carr(cav, "run_len"))
emit("runBits", carr(cav, "run_bits"))
out.append("")
out.append("// CABAC context initialisation (Tables 9-12..9-33): (m, n) pairs, ctxIdx 0..1023")
emit("cabacInitI", carr(cab, "cabac_context_init_I"))
emit("cabacInitPB", carr(cab, "cabac_context_init_PB"), "int")
out.append("/// [3 * 1024 * 2]: cabac_init_idc, ctxIdx, (m, n)")
t = carr(cb, "ff_h264_cabac_tables")
lps = [t[512 + q*128 + 2*s] & 0xFF for s in range(64) for q in range(4)]
out.append("/// rangeTabLPS (Table 9-44): [4*pStateIdx + qCodIRangeIdx]")
emit("rangeTabLps", lps)
ml = t[512 + 512:]
tl = []
for st in range(64):
    v = ml[127 - 2*st] if st < 63 else None
    tl.append(v >> 1 if v is not None else 63)
out.append("/// transIdxLPS (Table 9-45)")
emit("transIdxLps", tl)
open(sys.argv[2], "w").write("\n".join(out) + "\n")
print(len(lps), tl[:12])
# --- appended: deblocking + CBP maps ------------------------------------------
lf = src + "/h264_loopfilter.c"; hd = src + "/h264data.c"
out2 = []
a = carr(lf, "alpha_table")[52:104]; b = carr(lf, "beta_table")[52:104]
tc = carr(lf, "tc0_table")[52*4:104*4]
out2.append("")
out2.append("// Deblocking (Tables 8-16, 8-17): alpha'(indexA), beta'(indexB), tC0[4*indexA + bS] (bS 0..3; bS 0 unused)")
out2.append("let alphaTab : int[] = [| " + "; ".join(map(str, a)) + " |]")
out2.append("let betaTab : int[] = [| " + "; ".join(map(str, b)) + " |]")
out2.append("let tc0Tab : int[] = [| " + "; ".join(map(str, tc)) + " |]")
gi = carr(hd, "ff_h264_golomb_to_intra4x4_cbp"); gp = carr(hd, "ff_h264_golomb_to_inter_cbp")
inv = lambda g: [g.index(c) for c in range(48)]
out2.append("// coded_block_pattern me(v) (Table 9-4): codeNum of cbp (chroma*16 + luma)")
out2.append("let cbpIntraCode : int[] = [| " + "; ".join(map(str, inv(gi))) + " |]")
out2.append("let cbpInterCode : int[] = [| " + "; ".join(map(str, inv(gp))) + " |]")
open(sys.argv[2], "a").write("\n".join(out2) + "\n")
