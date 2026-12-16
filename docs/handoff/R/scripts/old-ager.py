# Publish every waiter's aged priority in its queue record (raw prio = aged prio, base in prio0),
# so waiters of every b version (raw-ranking, aging, publishing) agree on the head.
# Records marked "noage" (weight>1 non-gate waiters that cannot be admitted during gates) are left alone.
import json, os, glob, time
t0 = time.time()
while time.time() - t0 < 6 * 3600:
    now = time.time()
    for f in glob.glob(os.path.expanduser("~/.cache/fsc-b/vmslots/waiters/*.json")):
        try:
            j = json.load(open(f))
        except Exception:
            continue
        if j.get("noage") or (j.get("prio") or 0) >= 2:
            continue
        base = j.get("prio0", j.get("prio") or 0)
        aged = round(min(1.9, max(base, base + 0.1 * (now - j["since"]) / 300)), 2)
        if aged > (j.get("prio") or 0) + 0.04:
            j["prio0"] = base; j["prio"] = aged
            t = f + ".age"
            try:
                open(t, "w").write(json.dumps(j)); os.replace(t, f)
            except OSError:
                pass
    time.sleep(20)
