#!/usr/bin/env python3
# mktree.py TREE TRACK... : shadow tree of the shared repo (symlinks) with the
# given pending wave sets applied (patch -p1) on materialized copies, then the
# J3 overlay (scratchpad/trackJ3/overlay) copied on top.
import os, sys, subprocess, shutil, re
R='/home/dave/Dev/fsc'
tree=sys.argv[1]; tracks=sys.argv[2:]
OV=os.environ.get('OV','/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackJ3/overlay')
def materialize_dir(rel):
    # make tree/rel a real directory whose entries are symlinks to the repo
    parts=rel.split('/') if rel else []
    cur=tree
    for i,p in enumerate(parts):
        nxt=os.path.join(cur,p)
        if os.path.islink(nxt):
            src=os.readlink(nxt); os.unlink(nxt); os.mkdir(nxt)
            for e in os.listdir(src): os.symlink(os.path.join(src,e), os.path.join(nxt,e))
        elif not os.path.exists(nxt):
            os.mkdir(nxt)
        cur=nxt
def materialize_file(rel):
    materialize_dir(os.path.dirname(rel))
    p=os.path.join(tree,rel)
    if os.path.islink(p):
        src=os.readlink(p); os.unlink(p); shutil.copyfile(src,p)
    return p
if not os.path.exists(tree):
    os.makedirs(tree)
    for e in os.listdir(R): os.symlink(os.path.join(R,e), os.path.join(tree,e))
for t in tracks:
    d=os.path.join(R,'.cache/wave/pending',t,'changes.diff')
    txt=open(d).read()
    files=re.findall(r'^\+\+\+ b/(\S+)',txt,re.M)
    for f in files: materialize_file(f)
    r=subprocess.run(['patch','-p1','-N','-s','-d',tree,'-i',d],capture_output=True,text=True)
    print(t, 'files',len(files),'rc',r.returncode, r.stdout[-500:], r.stderr[-300:])
# dependency: G3's wave-2 overlay (rebased on the baseline; read-only copy)
G3='/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG3/wave2'
if os.environ.get('NO_G3') != '1':
    for dp,dn,fn in os.walk(G3):
        if '/.wave' in dp or dp.endswith('.wave'): continue
        for f in fn:
            src=os.path.join(dp,f); rel=os.path.relpath(src,G3)
            p2=materialize_file(rel)
            if os.path.lexists(p2): os.unlink(p2)
            shutil.copyfile(src,p2)
if os.path.isdir(OV):
    for root,dirs,fs in os.walk(OV):
        if '.wave' in root: continue
        for f in fs:
            rel=os.path.relpath(os.path.join(root,f),OV)
            p=materialize_file(rel)
            if os.path.exists(p): os.unlink(p)
            shutil.copyfile(os.path.join(root,f),p)
