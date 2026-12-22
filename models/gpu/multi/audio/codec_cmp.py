#!/usr/bin/env python3
"""Compare the guest's /proc/asound/card0/codec#2 with a real ADL codec dump.
Only the static structure is compared (identity, node list, widget caps,
PCM caps, pin caps, pin defaults, power-state caps); run-time state lines
(converter stream, power setting, pin-ctls, unsol, amp values, digital
state, device/connection lists) are dropped on both sides.
usage: codec_cmp.py GUEST_LOG REF_FILE OUT_DIFF"""
import re, sys

DYNAMIC = re.compile(r"^\s*(Converter:|Digital:|Digital category|IEC Coding|Power: setting|"
                     r"Pin-ctls|Unsolicited|Amp-Out vals|Amp-In vals|Devices:|\*?Dev \d|Connection:|"
                     r"0x[0-9a-f]{2}\*?( 0x|$)|GPIO:|State of AFG)")

def norm(lines):
    out = []
    for l in lines:
        l = l.rstrip()
        if not l or DYNAMIC.match(l):
            continue
        out.append(l)
    return out

log = open(sys.argv[1], errors="replace").read().splitlines()
try:
    a = log.index("@@codec-begin"); b = log.index("@@codec-end", a)
except ValueError:
    print("no codec dump in the guest log"); sys.exit(1)
got = norm(log[a + 1:b])
ref = norm(open(sys.argv[2]).read().splitlines())
import difflib
d = list(difflib.unified_diff(ref, got, "real", "emulated", lineterm="", n=1))
open(sys.argv[3], "w").write("\n".join(d) + "\n")
if d:
    print("codec#2 differs from the real dump in %d line(s), e.g. %s" %
          (sum(1 for x in d if x[:1] in "+-" and x[:3] not in ("+++", "---")),
           next(x for x in d if x[:1] in "+-" and x[:3] not in ("+++", "---"))))
    sys.exit(1)
print("codec#2 matches the real dump (%d static lines)" % len(ref))
