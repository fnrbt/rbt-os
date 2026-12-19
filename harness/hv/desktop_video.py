#!/usr/bin/env python3
"""Extract and compare a desktop recording with a QEMU screendump.

Usage: python3 harness/hv/desktop_video.py DISK REFERENCE.ppm OUTPUT_DIR

The lowest-error 80% of 32x32 RGB tiles in the best matching frame must
have PSNR >= 25 dB. This permits a moving cursor or console while still
requiring most of the desktop to match. The threshold can be changed with
--psnr-min. Raw Annex B has no timestamps; MP4 packet and decoded-frame
PTS are checked against one another, not against nonexistent raw PTS.
Pass --serial to additionally compare MP4 PTS with the recorder's log.
"""
import argparse
import hashlib
import json
import math
import re
import subprocess
import sys
import tempfile
from decimal import Decimal
from pathlib import Path

EXTRACT = Path(__file__).resolve().parents[1] / 'h264' / 'jfs_extract.py'


def run(*args):
    return subprocess.run(args, check=True, stdout=subprocess.PIPE,
                          stderr=subprocess.PIPE).stdout


def probe(path, *options):
    return json.loads(run('ffprobe', '-v', 'error', *options, '-of', 'json', str(path)))


def digest(path):
    h = hashlib.sha256()
    with path.open('rb') as f:
        for block in iter(lambda: f.read(1024 * 1024), b''):
            h.update(block)
    return h.digest()


def compare(reference, frame, width, height):
    # Rank tiles by their mean squared RGB error; weighting by pixels avoids
    # giving small edge tiles undue influence in the final PSNR.
    tiles = []
    stride = width * 3
    for y in range(0, height, 32):
        for x in range(0, width, 32):
            w, h = min(32, width - x), min(32, height - y)
            error = 0
            for row in range(y, y + h):
                start = row * stride + x * 3
                end = start + w * 3
                error += sum((a - b) ** 2 for a, b in zip(reference[start:end], frame[start:end]))
            n = w * h * 3
            tiles.append((error / n, error, n))
    tiles.sort()
    keep = max(1, math.ceil(len(tiles) * 0.8))
    error = sum(t[1] for t in tiles[:keep])
    samples = sum(t[2] for t in tiles[:keep])
    return float('inf') if not error else 10 * math.log10(255 ** 2 * samples / error)


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument('disk', type=Path)
    p.add_argument('reference', type=Path)
    p.add_argument('output', type=Path)
    p.add_argument('--partition', default='FSCTEST-JFS')
    p.add_argument('--psnr-min', type=float, default=25.0)
    p.add_argument('--serial', type=Path, help='recorder log, for independent capture PTS validation')
    a = p.parse_args()
    if not math.isfinite(a.psnr_min):
        p.error('--psnr-min must be finite')
    a.output.mkdir(parents=True, exist_ok=True)
    raw, mp4 = (a.output / 'screen.h264', a.output / 'screen.mp4')
    sources = [a.disk.resolve(), a.reference.resolve()]
    if a.serial:
        sources.append(a.serial.resolve())
    if raw.resolve() in sources or mp4.resolve() in sources:
        raise ValueError('output files must not overwrite input files')
    for name, dest in [('screen.h264', raw), ('screen.mp4', mp4)]:
        print(run(sys.executable, '-I', str(EXTRACT), str(a.disk), a.partition, name, str(dest)).decode().strip())

    info = probe(mp4, '-select_streams', 'v:0', '-show_streams', '-show_packets', '-show_frames')
    streams = info.get('streams', [])
    if len(streams) != 1 or streams[0].get('codec_name') != 'h264':
        raise ValueError('MP4 must contain an H.264 video stream')
    st = streams[0]
    width, height = st['width'], st['height']
    # With both options ffprobe emits a combined list in demux/decode order.
    entries = info.get('packets_and_frames', [])
    packets = [e for e in entries if e.get('type') == 'packet']
    frames = [e for e in entries if e.get('type') == 'frame']
    if not packets or len(packets) != len(frames):
        raise ValueError('missing or unequal MP4 packets and decoded frames')
    pts = [int(e['pts']) for e in packets]
    frame_pts = [int(e['best_effort_timestamp']) for e in frames]
    if sorted(pts) != frame_pts or any(b <= a for a, b in zip(frame_pts, frame_pts[1:])):
        raise ValueError('MP4 packet and decoded-frame PTS differ or are not strictly increasing')
    if a.serial:
        recorded = [int(x) for x in re.findall(r'\[REC\] F \d+ pts=(\d+)', a.serial.read_text(errors='replace'))]
        num, den = map(int, st['time_base'].split('/'))
        times = [Decimal(t * num * 1000000) / den for t in pts]
        if len(times) != len(recorded) or any(abs(t - r) > Decimal('0.5') for t, r in zip(times, recorded)):
            raise ValueError('MP4 PTS do not match recorder capture timestamps')
        print('PTS: MP4 packets and decoded frames match recorder capture timestamps')
    else:
        print('PTS: MP4 packets match decoded frames; raw H.264 has no stored PTS (use --serial for capture PTS)')

    ref_info = probe(a.reference, '-select_streams', 'v:0', '-show_streams')
    ref_st = ref_info['streams'][0]
    if ref_st['width'] not in (width, width + 1) or ref_st['height'] not in (height, height + 1):
        raise ValueError(f'reference dimensions {ref_st["width"]}x{ref_st["height"]} do not match video {width}x{height}')
    ref = run('ffmpeg', '-v', 'error', '-xerror', '-i', str(a.reference), '-vf', f'crop={width}:{height}:0:0',
              '-frames:v', '1', '-f', 'rawvideo', '-pix_fmt', 'rgb24', '-threads', '1', '-')
    frame_size = width * height * 3
    if len(ref) != frame_size:
        raise ValueError('reference did not decode to one complete frame')
    with tempfile.TemporaryDirectory(prefix='.desktop-video-', dir=a.output) as tmp:
        decoded = []
        for source, name in [(raw, 'raw.yuv'), (mp4, 'mp4.yuv')]:
            target = Path(tmp) / name
            run('ffmpeg', '-v', 'error', '-xerror', '-err_detect', 'explode', '-i', str(source),
                '-map', '0:v:0', '-fps_mode', 'passthrough', '-f', 'rawvideo', '-pix_fmt', 'yuv420p',
                '-threads', '1', '-y', str(target))
            decoded.append(target)
        yuv_frame_size = width * height + 2 * ((width + 1) // 2) * ((height + 1) // 2)
        size = decoded[0].stat().st_size
        if size != decoded[1].stat().st_size or size != yuv_frame_size * len(frames) or digest(decoded[0]) != digest(decoded[1]):
            raise ValueError('H.264 and MP4 FFmpeg decodes differ, or frame counts disagree')
        rgb = Path(tmp) / 'raw.rgb'
        run('ffmpeg', '-v', 'error', '-xerror', '-err_detect', 'explode', '-i', str(raw),
            '-map', '0:v:0', '-fps_mode', 'passthrough', '-f', 'rawvideo', '-pix_fmt', 'rgb24',
            '-threads', '1', '-y', str(rgb))
        if rgb.stat().st_size != frame_size * len(frames):
            raise ValueError('RGB decode frame count mismatch')
        best = -math.inf
        best_index = -1
        with rgb.open('rb') as f:
            for i in range(len(frames)):
                score = compare(ref, f.read(frame_size), width, height)
                if score > best:
                    best, best_index = score, i
    print(f'decode: {len(frames)} identical {width}x{height} YUV420 frames (SHA-256)')
    print(f'reference: best frame {best_index}, 80%-tile RGB PSNR {best:.2f} dB; threshold {a.psnr_min:.2f} dB')
    if best < a.psnr_min:
        raise ValueError('desktop reference comparison below threshold')
    print('PASS: recording matches reference')


if __name__ == '__main__':
    try:
        main()
    except (OSError, ValueError, KeyError, IndexError, subprocess.CalledProcessError) as e:
        detail = e.stderr.decode(errors='replace').strip() if isinstance(e, subprocess.CalledProcessError) and e.stderr else str(e)
        sys.exit('FAIL: ' + detail)
