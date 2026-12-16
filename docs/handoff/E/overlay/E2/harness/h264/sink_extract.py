# Rebuild the files a recorder wrote as a record stream (recorder.fs RS_SINK):
#   "FSRC" op(1) ino(4) off(4) len(4) bytes   (little-endian; op 1 create, 2 write)
# usage: sink_extract.py STREAM OUTDIR   -> OUTDIR/<name> per created file
import os, struct, sys
data = open(sys.argv[1], 'rb').read()
out = sys.argv[2]
os.makedirs(out, exist_ok=True)
names, files = {}, {}
i = 0; recs = 0; skipped = 0
while True:
    j = data.find(b'FSRC', i)
    if j < 0: break
    if j + 17 > len(data): break
    op = data[j + 4]
    ino, off, n = struct.unpack_from('<III', data, j + 5)
    body = data[j + 17:j + 17 + n]
    if len(body) < n: print(f'truncated record at {j}'); break
    if op == 1:
        names[ino] = body.decode('ascii', 'replace'); files[ino] = bytearray()
    elif op == 2 and ino in files:
        f = files[ino]
        if len(f) < off + n: f.extend(b'\0' * (off + n - len(f)))
        f[off:off + n] = body
    else:
        skipped += 1
    recs += 1
    i = j + 17 + n
for ino, f in files.items():
    p = os.path.join(out, names[ino])
    open(p, 'wb').write(f)
    print(f'{p}: {len(f)} bytes')
print(f'{recs} records, {skipped} skipped')
