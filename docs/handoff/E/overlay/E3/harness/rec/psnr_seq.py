#!/usr/bin/env python3
# psnr_seq.py STREAM.h264 SOURCE.raw W H PIXFMT [MIN_DB]: decode STREAM with
# ffmpeg to NV12 and compare it, frame by frame in order (= by seq), with the
# host-kept source frames (nv12 as is; bgra converted by ffmpeg with BT.709
# limited range, the encoder's input conversion).  Prints one verify_rec line.
import math, subprocess, sys
st, src, W, H, pf = sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4]), sys.argv[5]
mn = float(sys.argv[6]) if len(sys.argv) > 6 else 30.0
F = W * H * 3 // 2
dec = subprocess.Popen(['ffmpeg', '-v', 'error', '-i', st, '-f', 'rawvideo', '-pix_fmt', 'nv12', '-'], stdout=subprocess.PIPE)
if pf == 'nv12':
    s = open(src, 'rb')
else:
    s = subprocess.Popen(['ffmpeg', '-v', 'error', '-f', 'rawvideo', '-pix_fmt', pf, '-s', f'{W}x{H}', '-i', src,
                          '-vf', 'scale=out_color_matrix=bt709:out_range=tv', '-f', 'rawvideo', '-pix_fmt', 'nv12', '-'],
                         stdout=subprocess.PIPE).stdout
def psnr(a, b):
    se = sum((x - y) * (x - y) for x, y in zip(a, b))
    return 99.0 if se == 0 else 10 * math.log10(255 * 255 * len(a) / se)
ys, us, n = [], [], 0
while True:
    a = dec.stdout.read(F); b = s.read(F)
    if len(a) < F or len(b) < F:
        extra = (len(a) == F) or (len(b) == F)
        break
    ys.append(psnr(a[:W * H:3], b[:W * H:3])); us.append(psnr(a[W * H::3], b[W * H::3])); n += 1
dec.wait()
ok = n > 0 and not extra and dec.returncode == 0 and min(ys) >= mn
print(f"verify_rec: {'PASS' if ok else 'FAIL'} frames={n}{' COUNT-MISMATCH' if extra else ''} "
      f"PSNR-Y avg={sum(ys)/max(n,1):.2f} min={min(ys or [0]):.2f} dB, PSNR-UV min={min(us or [0]):.2f} dB (source frames by seq)")
sys.exit(0 if ok else 1)
