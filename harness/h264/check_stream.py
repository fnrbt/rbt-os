# Parse enc_host output (S/B/L/R/M lines), write the Annex-B stream, decode it
# with ffmpeg and check: clean decode, frame count, recon bit-exact, PSNR.
import sys, subprocess, math, os
out, wd, W, H = sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4])
PSNR_MIN = float(os.environ.get('PSNR_MIN', '30'))
src, bs, lens, rh, stats = {}, {}, {}, {}, {}
def unpack(nums):
    b = bytearray()
    for v in nums:
        v = int(v)
        for j in range(7): b.append((v >> (8*j)) & 255)
    return b
done = False
for line in open(out, errors='replace'):
    p = line.split()
    if not p: continue
    t = p[0]
    if t == 'S': src.setdefault(int(p[1]), bytearray()).extend(unpack(p[2:]))
    elif t == 'B': bs.setdefault(int(p[1]), bytearray()).extend(unpack(p[2:]))
    elif t == 'L': lens[int(p[1])] = int(p[2])
    elif t == 'R': rh[int(p[1])] = int(p[2])
    elif t == 'M': stats[int(p[1])] = p[2:]
    elif t == 'DONE': done = True; print(line.strip())
if not done: print('FAIL: encoder did not finish'); sys.exit(1)
n = len(lens); fs = W*H*3//2
stream = bytearray()
for i in range(n):
    if lens[i] < 0: print(f'FAIL: frame {i} overflow'); sys.exit(1)
    stream += bs.get(i, bytearray())[:lens[i]]
open(f'{wd}/out.h264','wb').write(stream)
srcraw = bytearray()
for i in range(n): srcraw += src[i][:fs]
r = subprocess.run(['ffmpeg','-v','error','-xerror','-err_detect','explode','-i',f'{wd}/out.h264','-f','rawvideo','-pix_fmt','nv12','-y',f'{wd}/dec.nv12'], capture_output=True, text=True)
if r.returncode != 0 or r.stderr.strip():
    print('FAIL: ffmpeg decode:', r.stderr.strip()[:2000]); sys.exit(1)
dec = open(f'{wd}/dec.nv12','rb').read()
nd = len(dec)//fs
ok = True
if nd != n: print(f'FAIL: decoded {nd} frames, encoded {n}'); ok = False
def h(b):
    x = 0
    for v in b: x = (x*31 + v) & 0xffffffff
    return x
worst = 99.0
for i in range(min(n, nd)):
    d = dec[i*fs:(i+1)*fs]
    if h(d) != rh[i]:
        print(f'FAIL: frame {i}: decoder output != encoder recon (drift)'); ok = False
    s = src[i][:fs]
    se = sum((a-b)*(a-b) for a, b in zip(d[:W*H], s[:W*H])) / (W*H)
    ps = 99.0 if se == 0 else 10*math.log10(255*255/se)
    sc = sum((a-b)*(a-b) for a, b in zip(d[W*H:fs], s[W*H:fs])) / (W*H//2)
    pc = 99.0 if sc == 0 else 10*math.log10(255*255/sc)
    worst = min(worst, ps, pc)
    print(f'frame {i}: {lens[i]} bytes  psnrY {ps:.2f}  psnrUV {pc:.2f}  mbs i/p/skip {" ".join(stats.get(i, []))}')
if worst < PSNR_MIN: print(f'FAIL: worst PSNR {worst:.2f} < {PSNR_MIN}'); ok = False
print(('PASS' if ok else 'FAIL') + f': {n} frames, {len(stream)} bytes, worst PSNR (Y/UV) {worst:.2f} dB')
sys.exit(0 if ok else 1)
