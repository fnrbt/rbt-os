# Verify a recording made by the OS (track E): usage
#   verify_rec.py FILE.h264 SERIAL.txt W H FPS MIN_FRAMES [PSNR_MIN]
# - ffmpeg decodes it cleanly (-xerror, explode on any error, no messages);
# - stream properties: H.264 Constrained Baseline, W x H, BT.709 tv range;
# - decoded frame count == frames the recorder reported (serial "[REC] F")
#   == "[REC] DONE frames=", and >= MIN_FRAMES;
# - each frame's PSNR-Y (and PSNR-UV) against the golden scene frame for its
#   PTS (harness/h264/scene.py = the stub's scene + the reference CSC) is at
#   least PSNR_MIN.
import sys, os, re, subprocess, math, json
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import scene
fn, serial, W, H, FPS, MINF = sys.argv[1], sys.argv[2], *map(int, sys.argv[3:7])
PSNR_MIN = float(sys.argv[7]) if len(sys.argv) > 7 else 32.0
fails = []
ser = open(serial, errors='replace').read()
frames = [(int(m[1]), int(m[2]), int(m[3]), int(m[4])) for m in re.finditer(r'\[REC\] F (\d+) pts=(\d+) len=(\d+) type=(\d+)', ser)]
dm = re.search(r'\[REC\] DONE rc=(-?\d+) frames=(\d+) idr=(\d+) bytes=(\d+) dropped=(\d+) backend=(\w+)', ser)
if not dm: print('FAIL: no [REC] DONE line'); sys.exit(1)
rc, nrec, nidr, nbytes, ndrop, backend = int(dm[1]), int(dm[2]), int(dm[3]), int(dm[4]), int(dm[5]), dm[6]
print(f'recorder: rc={rc} frames={nrec} idr={nidr} bytes={nbytes} dropped={ndrop} backend={backend}')
if rc != 0: fails.append(f'recorder rc={rc}')
size = os.path.getsize(fn)
if size != nbytes: fails.append(f'file has {size} bytes, recorder wrote {nbytes}')
pr = subprocess.run(['ffprobe', '-v', 'error', '-show_streams', '-select_streams', 'v:0', '-of', 'json', fn], capture_output=True, text=True)
st = json.loads(pr.stdout or '{}').get('streams', [{}])[0]
print('stream:', {k: st.get(k) for k in ('codec_name', 'profile', 'width', 'height', 'pix_fmt', 'color_range', 'color_space', 'color_primaries', 'color_transfer')})
want = {'codec_name': 'h264', 'profile': 'Constrained Baseline', 'width': W, 'height': H, 'pix_fmt': 'yuv420p',
        'color_range': 'tv', 'color_space': 'bt709', 'color_primaries': 'bt709', 'color_transfer': 'bt709'}
for k, v in want.items():
    if st.get(k) != v: fails.append(f'stream {k}={st.get(k)!r}, want {v!r}')
out = fn + '.nv12'
r = subprocess.run(['ffmpeg', '-v', 'error', '-xerror', '-err_detect', 'explode', '-i', fn, '-f', 'rawvideo', '-pix_fmt', 'nv12', '-y', out], capture_output=True, text=True)
if r.returncode != 0 or r.stderr.strip(): fails.append('ffmpeg decode: ' + r.stderr.strip()[:500])
dec = open(out, 'rb').read() if os.path.exists(out) else b''
fs = W * H * 3 // 2
nd = len(dec) // fs
print(f'decoded {nd} frames; recorder reported {len(frames)} F lines, DONE frames={nrec}')
if not (nd == len(frames) == nrec): fails.append(f'frame count mismatch: decoded {nd}, F lines {len(frames)}, DONE {nrec}')
if nd < MINF: fails.append(f'only {nd} frames, want >= {MINF}')
usf = 1000000 // FPS
worst = 99.0
cache = {}
def psnr(a, b):
    se = sum((x - y) * (x - y) for x, y in zip(a, b)) / max(1, len(a))
    return 99.0 if se == 0 else 10 * math.log10(255 * 255 / se)
for i in range(min(nd, len(frames))):
    idx, pts, ln, typ = frames[i]
    seq = pts // usf
    ref = scene.nv12(scene.render(W, H, seq), W, H)
    d = dec[i * fs:(i + 1) * fs]
    py, pc = psnr(d[:W * H], ref[:W * H]), psnr(d[W * H:], ref[W * H:])
    worst = min(worst, py, pc)
    print(f'frame {i}: seq {seq} {"IDR" if typ == 1 else "P  "} {ln:6d} B  PSNR Y {py:6.2f} UV {pc:6.2f}')
if worst < PSNR_MIN: fails.append(f'worst PSNR {worst:.2f} < {PSNR_MIN}')
for f_ in fails: print('FAIL:', f_)
print(('PASS' if not fails else 'FAIL') + f': {nd} frames, {size} bytes, worst PSNR {worst:.2f} dB, backend {backend}')
sys.exit(0 if not fails else 1)
