"""RFC 9380 Appendix J.1.1 (P256_XMD:SHA-256_SSWU_RO_) test vectors -> JSON.
usage: rfc9380json.py rfc9380.txt OUT.json"""
import re, sys, json
txt = open(sys.argv[1]).read()
sec = txt[txt.index("J.1.1.  P256_XMD:SHA-256_SSWU_RO_\n\n   suite"):]
sec = sec[:sec.index("J.1.2.")]
cases, cur, key = [], None, None
for line in sec.splitlines():
    m = re.match(r"^   (\S+)\s+=\s*(.*)$", line)
    if m:
        key, val = m.group(1), m.group(2).strip()
        if key == "msg":
            cur = {}; cases.append(cur)
        if cur is not None: cur[key] = val
    elif cur is not None and key and line.startswith("             ") and line.strip():
        cur[key] += line.strip()
out = [{k.replace("[", "").replace("]", "").replace(".", "_"): v for k, v in c.items()} for c in cases]
json.dump({"source": "RFC 9380 J.1.1", "dst": "QUUX-V01-CS02-with-P256_XMD:SHA-256_SSWU_RO_", "cases": out}, open(sys.argv[2], "w"), indent=1)
print(len(out), "cases", [c["msg"][:10] for c in out])
