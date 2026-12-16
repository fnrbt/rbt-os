import os, sys, shutil
root, ov, out = sys.argv[1], sys.argv[2], sys.argv[3]
shutil.rmtree(out, ignore_errors=True)
ovfiles = set()
for dp, dn, fn in os.walk(ov):
    if '.wave' in dp.split(os.sep): continue
    for f in fn:
        ovfiles.add(os.path.relpath(os.path.join(dp, f), ov))
# directories that contain overlay files must be real dirs
need = set()
for f in ovfiles:
    d = os.path.dirname(f)
    while d:
        need.add(d); d = os.path.dirname(d)
def build(rel):
    src = os.path.join(root, rel) if rel else root
    dst = os.path.join(out, rel) if rel else out
    os.makedirs(dst, exist_ok=True)
    names = set(os.listdir(src)) if os.path.isdir(src) else set()
    names |= {os.path.relpath(f, rel).split(os.sep)[0] for f in ovfiles if (f.startswith(rel + os.sep) if rel else True)}
    for n in names:
        r = os.path.join(rel, n) if rel else n
        if r in need: build(r)
        elif r in ovfiles: shutil.copy2(os.path.join(ov, r), os.path.join(out, r))
        else: os.symlink(os.path.join(root, r), os.path.join(out, r))
build('')
