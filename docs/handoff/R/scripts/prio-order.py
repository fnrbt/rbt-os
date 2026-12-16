# Coordinator 12-16 08:3x: keep prio.txt in the order La -> (Tb) -> KU -> KM -> RC layer chain (RC.21) -> RC.22 -> Q3.
# Tb/RC.22 join when submitted; Q3 joins (and leaves mq-hold) only once Q resubmits (new id).
# Entries others add stay, after these. Exits after 6 h or when it is removed ($R/prio-order.off).
import json, os, re, sys, time
from pathlib import Path
S = Path("/home/dave/Dev/fsc/.cache/wave"); P = S / "prio.txt"; H = S / "mq-hold.txt"
OFF = Path(sys.argv[0]).with_name("prio-order.off")
ORDER = ["L", "Tb", "KU", "KM", "R5", "RC.21", "RC.22", "Q3"]
Q3_HELD = "1215-032001-2021150"
t0 = time.time()
FLAG = ["A5", "A6", "C.3", "I3.2", "J2f.5", "Ji", "T.2", "W.3", "WFk", "Z.3", "Z.5", "Z.7"]   # flag-day drivers, once --after RC.22
AFTER = {}
def pend():
    out = {}
    for m in (S / "pending").glob("*/meta.json"):
        try:
            j = json.loads(m.read_text()); out[j["track"]] = j["id"]; AFTER[j["track"]] = j.get("after") or []
        except Exception:
            pass
    return out
while time.time() - t0 < 6 * 3600 and not OFF.exists():
    p = pend()
    if p.get("Q3") and p["Q3"] != Q3_HELD and H.exists():
        hl = H.read_text().splitlines()
        if any(l.startswith("Q3\t") for l in hl):
            H.write_text("".join(l + "\n" for l in hl if not l.startswith("Q3\t")))
            print(time.strftime("%T"), "Q3 resubmitted as", p["Q3"], "-> released from mq-hold", flush=True)
    order = ORDER[:6] + [t for t in FLAG if "RC.22" in AFTER.get(t, [])] + ORDER[6:]
    if H.exists():
        hl = H.read_text().splitlines()
        rel = [l for l in hl if "FLAGDAY" in l and "RC.22" in AFTER.get(l.split("\t")[0], [])]
        if rel:
            H.write_text("".join(l + "\n" for l in hl if l not in rel))
            print(time.strftime("%T"), "flag-day resubmits released from mq-hold:", " ".join(l.split("\t")[0] for l in rel), flush=True)
    want = [f"{t}/{p[t]}" for t in order if t in p and not (t == "Q3" and p[t] == Q3_HELD)]
    cur = [l for l in P.read_text().splitlines() if l.strip()] if P.exists() else []
    mine = {w.split("/")[0] for w in want} | set(ORDER) | {t for t in FLAG if "RC.22" in AFTER.get(t, [])}
    new = want + [l for l in cur if l.split("/")[0] not in mine]
    if new != cur:
        tmp = P.with_suffix(f".{os.getpid()}"); tmp.write_text("".join(l + "\n" for l in new)); os.replace(tmp, P)
        print(time.strftime("%T"), "prio:", " ".join(new), flush=True)
    time.sleep(15)
