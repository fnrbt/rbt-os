"""Linux net/bluetooth/{smp.c,selftest.c} sample vectors -> JSON (bytes as the
kernel stores them: little endian / PDU order). Rules ported from track BT's
models/bt/harness/kvectors2fs.py. usage: kvec2json.py <linux>/net/bluetooth OUT.json"""
import re, sys, json, hashlib, os
src, out = sys.argv[1], sys.argv[2]
def arrays(text):
    for m in re.finditer(r"const\s+(?:u8|bdaddr_t)\s+(\w+)(?:\[(\d*)\])?\s*(?:__initconst)?\s*=\s*(\{[^;]*\});", text):
        bs = [int(x, 16) for x in re.findall(r"0x([0-9a-fA-F]{2})", m.group(3))]
        if m.group(2): bs += [0] * (int(m.group(2)) - len(bs))      # s1 r1/r2: [16] with 8 initialisers
        yield m.group(1), bytes(bs).hex()
res = {"source": {}}
smp = open(os.path.join(src, "smp.c")).read(); sel = open(os.path.join(src, "selftest.c")).read()
res["source"]["smp.c"] = hashlib.sha256(smp.encode()).hexdigest()[:16]
res["source"]["selftest.c"] = hashlib.sha256(sel.encode()).hexdigest()[:16]
for fm in re.finditer(r"static int __init (test_\w+)\([^)]*\)\s*\{(.*?)\n\}", smp, re.S):
    fn, body = fm.group(1), fm.group(2)
    d = dict(arrays(body))
    for m in re.finditer(r"const u8 (_?\w+) = (0x[0-9a-f]+);", body): d[m.group(1).lstrip('_')] = int(m.group(2), 16)
    m = re.search(r"exp_val = (0x[0-9a-f]+) % (\d+);", body)
    if m: d["exp_val"] = int(m.group(1), 16) % int(m.group(2))
    res[fn] = d
res["ecdh"] = dict(arrays(sel))
json.dump(res, open(out, "w"), indent=1)
print(sorted(res.keys()), sorted(res["ecdh"].keys()))
