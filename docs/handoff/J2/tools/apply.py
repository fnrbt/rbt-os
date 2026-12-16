# apply.py FILE EDITS.py : EDITS defines R = [(old, new), ...]; each old must occur exactly once
import sys
f, e = sys.argv[1], sys.argv[2]
s = open(f).read(); ns = {}; exec(open(e).read(), ns)
for i, (o, n) in enumerate(ns["R"]):
    c = s.count(o)
    if c != 1: sys.exit(f"edit {i}: {c} matches: {o[:80]!r}")
    s = s.replace(o, n)
open(f, "w").write(s); print(f, len(ns["R"]), "edits")
