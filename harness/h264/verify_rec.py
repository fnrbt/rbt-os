# Verify a recording made by the OS (track E): usage
#   verify_rec.py FILE.h264 SERIAL.txt W H FPS MIN_FRAMES [PSNR_MIN [SCREEN]] [--backend NAME]
# - ffmpeg decodes it cleanly (-xerror, explode on any error, no messages);
# - stream properties: H.264 Constrained Baseline (CPU), Main (VDEnc) or High (QEMU),
#   W x H, BT.709 tv range;
# - decoded frame count == frames the recorder reported (serial "[REC] F")
#   == "[REC] DONE frames=", and >= MIN_FRAMES;
# - each frame's PSNR-Y and PSNR-UV vs the externally captured display (the
#   stable top of the compositor demo) or the stub's golden frame for its PTS.
import argparse
import sys, os, re, subprocess, math, json
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import scene
p = argparse.ArgumentParser(description='Verify an OS screen recording')
p.add_argument('file')
p.add_argument('serial')
p.add_argument('width', type=int)
p.add_argument('height', type=int)
p.add_argument('fps', type=int)
p.add_argument('min_frames', type=int)
p.add_argument('psnr_min', nargs='?', type=float, default=32.0)
p.add_argument('screen', nargs='?')
profiles = {'cpu-reference': 'Constrained Baseline', 'intel-vdenc': 'Main', 'qemu-ffmpeg': 'High'}
p.add_argument('--backend', choices=profiles, default='cpu-reference')
args = p.parse_args()
fn, serial, W, H, FPS, MINF = args.file, args.serial, args.width, args.height, args.fps, args.min_frames
PSNR_MIN = args.psnr_min
fails = []
ser = open(serial, errors='replace').read()
frames = [(int(m[1]), int(m[2]), int(m[3]), int(m[4])) for m in re.finditer(r'\[REC\] F (\d+) pts=(\d+) len=(\d+) type=(\d+)', ser)]
dm = re.search(r'\[REC\] DONE rc=(-?\d+) frames=(\d+) idr=(\d+) bytes=(\d+) dropped=(\d+) backend=([\w-]+)', ser)
if not dm: print('FAIL: no [REC] DONE line'); sys.exit(1)
rc, nrec, nidr, nbytes, ndrop, backend = int(dm[1]), int(dm[2]), int(dm[3]), int(dm[4]), int(dm[5]), dm[6]
print(f'recorder: rc={rc} frames={nrec} idr={nidr} bytes={nbytes} dropped={ndrop} backend={backend}')
if rc != 0: fails.append(f'recorder rc={rc}')
if backend != args.backend: fails.append(f'encoder backend={backend}, want {args.backend}')
size = os.path.getsize(fn)
if size != nbytes: fails.append(f'file has {size} bytes, recorder wrote {nbytes}')
pr = subprocess.run(['ffprobe', '-v', 'error', '-show_streams', '-show_frames', '-select_streams', 'v:0', '-of', 'json', fn],
                    capture_output=True, text=True, check=True)
probe = json.loads(pr.stdout)
st = probe['streams'][0]
types = [f['pict_type'] for f in probe['frames']]
if types != ['I' if f[3] == 1 else 'P' for f in frames] or types[:1] != ['I'] or 'P' not in types:
    fails.append(f'decoder picture types do not match recorder IDR/P claims: {types}')
print('stream:', {k: st.get(k) for k in ('codec_name', 'profile', 'width', 'height', 'pix_fmt', 'color_range', 'color_space', 'color_primaries', 'color_transfer')})
profile = profiles[args.backend]
want = {'codec_name': 'h264', 'profile': profile, 'width': W, 'height': H, 'pix_fmt': 'yuv420p',
        'color_range': 'tv', 'color_space': 'bt709', 'color_primaries': 'bt709', 'color_transfer': 'bt709'}
for k, v in want.items():
    if st.get(k) != v: fails.append(f'stream {k}={st.get(k)!r}, want {v!r}')
out = fn + '.nv12'
r = subprocess.run(['ffmpeg', '-v', 'error', '-xerror', '-err_detect', 'explode', '-i', fn,
                    '-fps_mode', 'passthrough', '-f', 'rawvideo', '-pix_fmt', 'nv12', '-threads', '1', '-y', out],
                   capture_output=True, text=True)
if r.returncode != 0 or r.stderr.strip(): fails.append('ffmpeg decode: ' + r.stderr.strip()[:500])
dec = open(out, 'rb').read() if os.path.exists(out) else b''
fs = W * H * 3 // 2
nd = len(dec) // fs
print(f'decoded {nd} frames; recorder reported {len(frames)} F lines, DONE frames={nrec}')
if not (len(dec) == nd * fs and nd == len(frames) == nrec):
    fails.append(f'frame count mismatch: decoded {len(dec)} bytes ({nd} frames), F lines {len(frames)}, DONE {nrec}')
if nd < MINF: fails.append(f'only {nd} frames, want >= {MINF}')
usf = 1000000 // FPS
worst = 99.0
screen = None
cw, ch = W, H
if args.screen:
    # This part of the displayed desktop is stable above the live log console
    # and includes the mode label, color bars, and two different gradients.
    cw, ch = 320, 240
    rgb = subprocess.run(['ffmpeg', '-v', 'error', '-xerror', '-i', args.screen, '-vf', f'crop={cw}:{ch}:0:0',
                          '-frames:v', '1', '-f', 'rawvideo', '-pix_fmt', 'rgb24', '-threads', '1', '-'],
                         capture_output=True, check=True).stdout
    if len(rgb) != cw * ch * 3 or W < cw or H < ch:
        sys.exit('FAIL: missing native display reference region')
    pixels = [[int.from_bytes(rgb[i:i + 3], 'big') for i in range(y * cw * 3, (y + 1) * cw * 3, 3)]
              for y in range(ch)]
    screen = scene.nv12(pixels, cw, ch)
def psnr(a, b):
    se = sum((x - y) * (x - y) for x, y in zip(a, b)) / max(1, len(a))
    return 99.0 if se == 0 else 10 * math.log10(255 * 255 / se)
for i in range(min(nd, len(frames))):
    idx, pts, ln, typ = frames[i]
    seq = pts // usf
    d = memoryview(dec)[i * fs:(i + 1) * fs]
    if screen is None:
        ref = scene.nv12(scene.render(W, H, seq), W, H)
        y, uv = d[:W * H], d[W * H:]
    else:
        ref = screen
        y = b''.join(d[j * W:j * W + cw] for j in range(ch))
        uv = b''.join(d[j * W:j * W + cw] for j in range(H, H + ch // 2))
    py, pc = psnr(y, ref[:cw * ch]), psnr(uv, ref[cw * ch:])
    worst = min(worst, py, pc)
    print(f'frame {i}: seq {seq} {"IDR" if typ == 1 else "P  "} {ln:6d} B  PSNR Y {py:6.2f} UV {pc:6.2f}')
if worst < PSNR_MIN: fails.append(f'worst PSNR {worst:.2f} < {PSNR_MIN}')
for f_ in fails: print('FAIL:', f_)
print(('PASS' if not fails else 'FAIL') + f': {nd} frames, {size} bytes, worst PSNR {worst:.2f} dB, backend {backend}')
sys.exit(0 if not fails else 1)
