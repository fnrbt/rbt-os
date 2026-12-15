#!/usr/bin/env python3
"""compose.py STACKDIR SETDIR... -- apply pending wave sets (meta.json) onto
STACKDIR (a copy of the shared tree's relevant dirs) like the wave does:
file unchanged since the set's base -> take new; else git merge-file 3-way.
Only paths whose target in STACKDIR is a regular file (not a symlink into the
shared tree) or missing under a real directory are touched."""
import json, os, subprocess, sys, hashlib
W='/home/dave/Dev/fsc/.cache/wave/blobs'
def blob(sha):
    if not sha: return b''
    f=f'{W}/{sha[:2]}/{sha}'
    return open(f if os.path.exists(f) else f+'.x','rb').read()
stack=sys.argv[1]
for sd in sys.argv[2:]:
    m=json.load(open(os.path.join(sd,'meta.json')))
    for path, base, new, *_ in m['changes']:
        t=os.path.join(stack,path)
        # refuse to write through symlinks into the shared tree
        p=stack
        ok=True
        for part in path.split('/')[:-1]:
            p=os.path.join(p,part)
            if os.path.islink(p): ok=False; break
        if not ok or os.path.islink(t):
            print(f'  skip {path} (outside stack copy)'); continue
        os.makedirs(os.path.dirname(t),exist_ok=True)
        if new is None:
            if os.path.exists(t): os.remove(t)
            continue
        cur=open(t,'rb').read() if os.path.exists(t) else None
        if cur is None or hashlib.sha256(cur).hexdigest()==base:
            open(t,'wb').write(blob(new))
            if _ and _[0]: os.chmod(t,0o755)
            continue
        if cur==blob(new): continue
        bf=t+'.base'; nf=t+'.new'
        open(bf,'wb').write(blob(base)); open(nf,'wb').write(blob(new))
        r=subprocess.run(['git','merge-file',t,bf,nf])
        os.remove(bf); os.remove(nf)
        print(f'  merged {path} rc={r.returncode}')
    print('applied', m['track'], m['id'])
