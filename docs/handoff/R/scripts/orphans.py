# Orphaned selftest/wave work: processes whose cmdline runs from .cache/wave/waves/<dir>/ where
# <dir> is no live wave (current-wave) and no live selftest (HELD selftest-running lock with that
# track and start time).  Prints one root per tree; --kill SIGTERMs the roots (b cancels its jobs).
import os, sys, signal, re, glob, fcntl, time
ST = "/home/dave/Dev/fsc/.cache/wave"
def cmd(p):
    try: return open(f"/proc/{p}/cmdline").read().replace("\0", " ")
    except OSError: return ""
def ppid(p):
    try: return int(open(f"/proc/{p}/stat").read().rsplit(")", 1)[1].split()[1])
    except Exception: return 0
live = set()
try: live.add(open(f"{ST}/current-wave").read().strip())
except OSError: pass
for f in glob.glob(f"{ST}/selftest-running/*.lock"):
    try:
        fd = os.open(f, os.O_RDONLY)
        try:
            fcntl.flock(fd, fcntl.LOCK_SH | fcntl.LOCK_NB); fcntl.flock(fd, fcntl.LOCK_UN); held = False
        except BlockingIOError:
            held = True
        os.close(fd)
        m = re.search(r"track (\S+) since (\d\d):(\d\d):(\d\d)", open(f).read())
        if held and m:
            t, hh, mm, ss = m.groups(); base = int(hh) * 3600 + int(mm) * 60 + int(ss)
            for d in range(-3, 4):
                x = base + d; live.add(f"selftest-{t}-%s-%02d%02d%02d" % (time.strftime("%m%d"), x // 3600, x // 60 % 60, x % 60))
    except OSError:
        pass
# 12-16 10:1x: the lock heuristic missed E2's live selftest (no lock file): also treat as live
# every waves/<dir> a live `w selftest`/`w run` process holds open (claim logs) or runs in
for q in (int(x) for x in os.listdir("/proc") if x.isdigit()):
    if not re.search(r"wave/w (selftest|run) ", cmd(q) + " "):
        continue
    try:
        for fd in os.listdir(f"/proc/{q}/fd"):
            m = re.search(r"/\.cache/wave/waves/([^/ ]+)", os.readlink(f"/proc/{q}/fd/{fd}"))
            if m: live.add(m.group(1))
    except OSError:
        pass
    m = re.search(r"/\.cache/wave/waves/([^/ ]+)", cmd(q))
    if m: live.add(m.group(1))
    try:   # the selftest dir of a running w selftest: its newest selftest-<track>-* dir
        a = cmd(q).split()
        t = a[a.index("selftest") + 1]
        ds = sorted(glob.glob(f"{ST}/waves/selftest-{t}-*"), key=os.path.getmtime)
        if ds: live.add(os.path.basename(ds[-1]))
    except (ValueError, IndexError):
        pass


def wdir(c):
    m = re.search(r"/\.cache/wave/waves/([^/ ]+)/", c)
    return m.group(1) if m else None
roots = {}
for p in (int(x) for x in os.listdir("/proc") if x.isdigit()):
    c = cmd(p); d = wdir(c)
    if not d or d in live or "shell-snapshots" in c:
        continue
    r, q = p, ppid(p)
    while q > 1:
        cq = cmd(q)
        if wdir(cq) != d or "shell-snapshots" in cq: break
        r, q = q, ppid(q)
    roots[r] = (d, cmd(r)[:140])
for r, (d, c) in sorted(roots.items(), key=lambda x: x[1]):
    print(r, d, "|", c)
if "--kill" in sys.argv:
    n = 0
    for r in roots:
        todo, allp = [r], []
        while todo:     # the root and its whole tree (detached _jobwrap ignores TERM by design)
            q = todo.pop(); allp.append(q)
            for t in os.listdir(f"/proc/{q}/task") if os.path.isdir(f"/proc/{q}/task") else []:
                try: todo += [int(x) for x in open(f"/proc/{q}/task/{t}/children").read().split()]
                except OSError: pass
        for q in reversed(allp):
            try: os.kill(q, signal.SIGTERM)
            except OSError: pass
        n += 1
    print("SIGTERM sent to", n)
