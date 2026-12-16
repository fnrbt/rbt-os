#!/usr/bin/env python3
"""Categorise fsc OS `int` uses for the int32 + typed-address port (track RC).

For every `: int` annotation, every ptrRead64/ptrWrite64 and every shift by >= 32 in os/*.fs,
guess one of:
  addr   -> becomes a typed 64-bit address (PAddr / MmioBase / DmaAddr / KPtr)
  wide   -> a counter/size/mask/packed value that needs int64 (tsc, msr, 64-bit regs, headers)
  i32    -> really 32-bit (indices, counts, pids, ports, flags, buf handles)
with a confidence (high/med/low) and the signals used. Heuristic, name- and use-based; intended to
order and size the port, not to rewrite code. Usage: intcat.py OS_DIR OUT_DIR
"""
import re, sys, os, glob, json, collections

osdir, outdir = sys.argv[1], sys.argv[2]
os.makedirs(outdir, exist_ok=True)

ADDR_NAME = re.compile(r'(?i)(addr|base|ptr|phys|^pa$|^va$|va$|pml4|pte|pde|bar\d?$|^bar|mmio|ring|^rb$|desc|table|tbl|stack|closure|^ctx|ctx$|page|^pg$|frame|fb$|^fb|^buf$|bufp|^p$|^q$|^d$|^e$|^s$|^t$|^dst$|^src$|^mem|lapic|ioapic|ecam|cfg$|regs?$|^r$|^m$|msg$|^msg|^tramp|^stub|code$|^code|entry$|slot$|cell$|^hdr$|^obj|blob|^map|^vq|queue$|^q[A-Z]|avail|used$|^dma|iova|gpa|hpa|^gtt|^ggtt|^ppgtt|^pt$|^pd$|^lrc|^bo$|^bo[A-Z])')
WIDE_NAME = re.compile(r'(?i)(tsc|tick|deadline|^t0$|^t1$|^now|time|nsec|usec|_ns$|ns$|us$|msr|cr[034]$|^rflags|flags64|mask64|^hash|seed|rand|nonce|^qw|qword|u64|^hi$|^lo$|lba|sector|^off64|size64|bytes64|gen64|^val64|^v64|cycles|counter64|guid|uuid|serial)')
I32_NAME = re.compile(r'(?i)(^[ijkn]$|^i\d|^j\d|idx|index|count|^cnt|^num|^n[A-Z]|len$|^len|^pid$|pid$|port$|^port|^reg$|irq|vector|^vec|kind|tag$|^tag|state|flag$|^flag|^ok$|^rc$|^err|status|^st$|^bit|bits$|shift|width|height|^w$|^h$|^x$|^y$|^dx$|^dy$|^c$|^ch$|char|byte$|^b$|^b\d|op$|^op|mode|level|depth|^cap$|cap$|handle$|^h[A-Z]|bufh$|^bufh|^cid|^sid|^id$|id$|^slot$|^ep$|^dev$|^fn$|^bus$|^seg$|^lun$|^col|^row|^line|^px|^off$|offset$|^sz$|^size$|size$|bytes$|^pages$|pages$|^order|^key$|code$|^mod$|^cmd$|cmd$|^arg\d?$|^res$|^r\d$|^acc$|^sum$|^v$|^a$|^value$|^val$)')
# value producers
ADDR_SRC = re.compile(r'\b(pageAlloc\w*|bufAddr|bufAt|objAddr|structAt|msgAlloc|msgPayload|ringCreate|ptrRead64|ctxSelfAddr|ctxRead64|cpuReadCr3|pciBar\w*|ecamAddr\w*|mmio\w*|lapicBase|gcAlloc\w*|memAlloc\w*)\b')
WIDE_SRC = re.compile(r'\b(cpuRdtsc|cpuReadMsr|cpuRdmsr|cpuVmread|cpuReadCr[04]|tscNow|nowTsc|tsc\w*)\b')

ann_re = re.compile(r'\(\s*(?:mutable\s+)?([A-Za-z_][A-Za-z0-9_\']*)\s*:\s*int\s*\)')
let_ann_re = re.compile(r'\blet\s+(?:mutable\s+|rec\s+|inline\s+)?([A-Za-z_][A-Za-z0-9_\']*)\s*:\s*int\b')
ret_ann_re = re.compile(r'\blet\s+(?:rec\s+|inline\s+)?([A-Za-z_][A-Za-z0-9_\']*)\b[^=\n]*\)\s*:\s*int\s*=')
field_re = re.compile(r'\b(?:mutable\s+)?([A-Z][A-Za-z0-9_]*)\s*:\s*int\b(?!64|16|8|\[)')
ptr64_re = re.compile(r'\bptr(Read|Write)64\b(\s*\(?\s*([A-Za-z_][A-Za-z0-9_]*))?')
shift_re = re.compile(r'(<<<|>>>)\s*(3[2-9]|[4-6][0-9])\b')
any_int_ann = re.compile(r':\s*int\b(?!64|16|8|32)')

def uses(text, name):
    n = re.escape(name)
    sig = []
    if re.search(r'\bptr(Read|Write)(8|16|32|64)(Off|Idx)?\s*\(?\s*' + n + r'\b', text): sig.append('ptr-arg')
    if re.search(r'\blet\s+(mutable\s+)?' + n + r'\s*(:\s*int\s*)?=\s*[^\n]*' + ADDR_SRC.pattern, text): sig.append('from-addr-src')
    if re.search(r'\b' + n + r'\s*<-\s*[^\n]*' + ADDR_SRC.pattern, text): sig.append('set-addr-src')
    if re.search(r'\blet\s+(mutable\s+)?' + n + r'\s*(:\s*int\s*)?=\s*[^\n]*' + WIDE_SRC.pattern, text): sig.append('from-wide-src')
    if re.search(r'\b' + n + r'\s*(<<<|>>>)\s*(3[2-9]|[4-6][0-9])\b', text): sig.append('shift>=32')
    if re.search(r'\bbuf(Retain|Release|Cap|Len|Addr|At|Valid|Rd\d+|Wr\d+)\s+' + n + r'\b', text): sig.append('buf-handle-arg')
    return sig

def classify(name, sig):
    a = ADDR_NAME.search(name); w = WIDE_NAME.search(name); i = I32_NAME.search(name)
    if 'buf-handle-arg' in sig and not ('ptr-arg' in sig): return 'i32', 'high', 'buf handle (gen<<16|idx)'
    score = collections.Counter()
    if 'ptr-arg' in sig: score['addr'] += 3
    if 'from-addr-src' in sig or 'set-addr-src' in sig: score['addr'] += 3
    if 'from-wide-src' in sig: score['wide'] += 3
    if 'shift>=32' in sig: score['wide'] += 2
    if a: score['addr'] += 2
    if w: score['wide'] += 2
    if i: score['i32'] += 2
    if not score: return 'i32', 'low', 'default'
    (best, s), *rest = score.most_common() + [(None, 0)]
    second = rest[0][1] if rest else 0
    conf = 'high' if s >= 3 and s - second >= 2 else ('med' if s > second else 'low')
    return best, conf, ','.join(sig + [k for k, v in (('name~addr', a), ('name~wide', w), ('name~i32', i)) if v])

rows = []
for path in sorted(glob.glob(os.path.join(osdir, '*.fs'))):
    f = os.path.basename(path)
    text = open(path, errors='ignore').read()
    lines = text.split('\n')
    for ln, line in enumerate(lines, 1):
        code = line.split('//')[0]
        seen = set()
        for rx, what in ((ann_re, 'param'), (let_ann_re, 'let'), (ret_ann_re, 'return'), (field_re, 'field')):
            for m in rx.finditer(code):
                name = m.group(1)
                key = (m.start(), name)
                if key in seen: continue
                seen.add(key)
                sig = uses(text, name)
                cat, conf, why = classify(name, sig)
                rows.append(dict(file=f, line=ln, kind='ann:' + what, name=name, cat=cat, conf=conf, why=why))
        # annotations not matched by the specific patterns (tuples, lambdas): count them as low-confidence i32
        extra = len(any_int_ann.findall(code)) - len(seen)
        for _ in range(max(0, extra)):
            rows.append(dict(file=f, line=ln, kind='ann:other', name='?', cat='i32', conf='low', why='unparsed annotation'))
        for m in ptr64_re.finditer(code):
            tgt = m.group(3) or '?'
            cat = 'addr' if ADDR_NAME.search(tgt) or ADDR_SRC.search(code) else 'wide'
            # the 64-bit load/store itself stays; question is what the VALUE is
            val_addr = bool(re.search(r'ptrWrite64\s*\(?[^)]*\)?\s+\(?\s*\w*(addr|Addr|base|Base|ptr|Ptr|page|Page|ring|Ring|pageAlloc|bufAddr|objAddr)', code)) or \
                       bool(re.search(r'let\s+\w*(addr|Addr|base|Base|ptr|Ptr|ctx|Ctx|page|Page|ring|Ring|tb|tbl)\w*\s*=\s*ptrRead64', code))
            rows.append(dict(file=f, line=ln, kind='ptr' + m.group(1).lower() + '64', name=tgt,
                             cat='addr' if val_addr else ('wide' if WIDE_SRC.search(code) or WIDE_NAME.search(tgt) else 'addr?'),
                             conf='med' if val_addr else 'low', why='value is address' if val_addr else 'target ' + tgt))
        for m in shift_re.finditer(code):
            cat = 'addr' if re.search(r'(?i)(addr|base|hi|lo|bar|phys|dma|iova|mmio|pte|pml4)', code) else 'wide'
            rows.append(dict(file=f, line=ln, kind='shift' + m.group(2), name=m.group(0), cat=cat,
                             conf='med' if cat == 'addr' else 'med', why='64-bit split/pack' if cat == 'addr' else 'packed/64-bit value'))

with open(os.path.join(outdir, 'intcat.tsv'), 'w') as o:
    o.write('file\tline\tkind\tname\tcat\tconf\twhy\n')
    for r in rows:
        o.write('\t'.join(str(r[k]) for k in ('file', 'line', 'kind', 'name', 'cat', 'conf', 'why')) + '\n')

def summarize(filt):
    c = collections.Counter((r['cat'], r['conf']) for r in rows if filt(r))
    return c
print('== annotations `: int` ==')
ann = [r for r in rows if r['kind'].startswith('ann')]
print('total', len(ann))
for (cat, conf), n in sorted(summarize(lambda r: r['kind'].startswith('ann')).items()): print(f'  {cat:6s} {conf:5s} {n}')
print('== ptrRead64/ptrWrite64 ==')
p = [r for r in rows if r['kind'].startswith('ptr')]
print('total', len(p))
for (cat, conf), n in sorted(summarize(lambda r: r['kind'].startswith('ptr')).items()): print(f'  {cat:6s} {conf:5s} {n}')
print('== shifts >= 32 ==')
s = [r for r in rows if r['kind'].startswith('shift')]
print('total', len(s))
for (cat, conf), n in sorted(summarize(lambda r: r['kind'].startswith('shift')).items()): print(f'  {cat:6s} {conf:5s} {n}')
per = collections.defaultdict(collections.Counter)
for r in rows:
    per[r['file']][r['cat']] += 1
    per[r['file']]['total'] += 1
with open(os.path.join(outdir, 'intcat_files.tsv'), 'w') as o:
    o.write('file\ttotal\taddr\taddr?\twide\ti32\n')
    for f, c in sorted(per.items(), key=lambda kv: -kv[1]['total']):
        o.write(f"{f}\t{c['total']}\t{c['addr']}\t{c['addr?']}\t{c['wide']}\t{c['i32']}\n")
print('per-file table:', os.path.join(outdir, 'intcat_files.tsv'))
