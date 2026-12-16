#!/usr/bin/env python3
# qemuenc.py: host side of the "qemu" paravirtual H.264 encoder (track E;
# OS side os/enc_qemu.fs).  Creates the shared region file that QEMU maps as
# an ivshmem-plain BAR (memory-backend-file share=on), then serves sessions:
# for each OS session (os state 1) it starts ffmpeg/libx264 with the session's
# size / rate control, feeds it the frames from the frame ring, splits its
# Annex-B output into access units (x264 AUD delimiters) and writes them into
# the AU ring with the frame's seq / pts.  On close (os state 2) it flushes
# ffmpeg and sets host state 3.  It also keeps every source frame it saw
# (optional --keep DIR: raw frames + frames.tsv) as the reference for PSNR.
#
# usage: qemuenc.py create REGION [--mb 64] [--slots 4]
#        qemuenc.py serve REGION [--keep DIR] [--log FILE] [--until-pid PID]
import argparse, mmap, os, select, struct, subprocess, sys, threading, time

MAGIC = b'FSCQENC1'
HDR = 4096
FMT_BGRA, FMT_NV12 = 2, 3
RC_CQP, RC_CBR, RC_VBR = 0, 1, 2
PROF = {1: 'baseline', 2: 'main', 4: 'high'}

def u32(m, o): return struct.unpack_from('<I', m, o)[0]
def u64(m, o): return struct.unpack_from('<Q', m, o)[0]
def w32(m, o, v): struct.pack_into('<I', m, o, v & 0xffffffff)
def w64(m, o, v): struct.pack_into('<Q', m, o, v)

def create(path, mb, slots):
    size = mb << 20
    au_size = 8 << 20
    slot = (size - HDR - au_size) // slots // 4096 * 4096
    with open(path, 'wb') as f: f.truncate(size)
    with open(path, 'r+b') as f:
        m = mmap.mmap(f.fileno(), size)
        m[0:8] = MAGIC; w32(m, 8, 1); w32(m, 12, HDR); w64(m, 16, size)
        w32(m, 24, slots); w32(m, 28, slot); w64(m, 32, HDR); w64(m, 40, HDR + slots * slot); w64(m, 48, au_size)
        w32(m, 64, 1)
        m.flush(); m.close()
    print(f'{path}: {mb} MiB, {slots} slots x {slot} B, AU ring {au_size} B')

class Session:
    def __init__(s, m, keep, log):
        s.m, s.keep, s.log = m, keep, log
        g = lambda o: u32(m, o)
        s.sess, s.w, s.h, s.stride, s.fmt = g(132), g(136), g(140), g(144), g(148)
        s.fpsn, s.fpsd, s.rc, s.qp, s.kbps, s.maxk, s.gop, s.prof = g(152), g(156), g(160), g(164), g(168), g(172), g(176), g(180)
        s.pending = []          # (seq, pts) in submission order, matched to AUs
        s.lock = threading.Lock()
        s.au_size = u64(m, 48); s.au_off = u64(m, 40)
        pix = 'bgra' if s.fmt == FMT_BGRA else 'nv12'
        fps = f'{s.fpsn}/{max(s.fpsd, 1)}'
        gop = s.gop if s.gop > 0 else 2 * max(1, s.fpsn // max(1, s.fpsd))
        x264 = f'keyint={gop}:min-keyint={gop}:scenecut=0:aud=1:rc-lookahead=0:sync-lookahead=0:bframes=0'
        rc = []
        if s.rc == RC_CQP: rc = ['-qp', str(s.qp if 0 < s.qp <= 51 else 26)]
        elif s.rc == RC_CBR:
            rc = ['-b:v', f'{s.kbps}k', '-maxrate', f'{s.kbps}k', '-bufsize', f'{s.kbps}k']; x264 += ':nal-hrd=cbr'
        else:
            mk = s.maxk if s.maxk > s.kbps else 2 * s.kbps
            rc = ['-b:v', f'{s.kbps}k', '-maxrate', f'{mk}k', '-bufsize', f'{4 * s.kbps}k']
        cmd = ['ffmpeg', '-v', 'error', '-f', 'rawvideo', '-pix_fmt', pix, '-s', f'{s.w}x{s.h}', '-framerate', fps, '-i', '-',
               '-vf', 'scale=out_color_matrix=bt709:out_range=tv,format=yuv420p' if s.fmt == FMT_BGRA else 'format=yuv420p',
               '-c:v', 'libx264', '-preset', 'veryfast', '-tune', 'zerolatency', '-profile:v', PROF.get(s.prof, 'baseline'),
               '-x264-params', x264, *rc,
               '-colorspace', 'bt709', '-color_primaries', 'bt709', '-color_trc', 'bt709', '-color_range', 'tv',
               '-fps_mode', 'passthrough', '-flush_packets', '1', '-f', 'h264', '-']
        s.say('ffmpeg: ' + ' '.join(cmd))
        s.p = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE)
        s.reader = threading.Thread(target=s.read_aus, daemon=True); s.reader.start()
        s.frames = 0; s.aus = 0
        if keep:
            os.makedirs(keep, exist_ok=True)
            s.raw = open(os.path.join(keep, f'source-{s.sess}.raw'), 'wb')
            s.tsv = open(os.path.join(keep, f'frames-{s.sess}.tsv'), 'w')
            s.tsv.write(f'# w={s.w} h={s.h} fmt={pix}\nseq\tpts_us\thost_ts\n')
    def say(s, t):
        if s.log: s.log.write(t + '\n'); s.log.flush()
    def feed(s, data, seq, pts):
        with s.lock: s.pending.append((seq, pts))
        s.p.stdin.write(data); s.p.stdin.flush()
        s.frames += 1
        if s.keep:
            s.raw.write(data); s.tsv.write(f'{seq}\t{pts}\t{time.time():.6f}\n')
    def put_au(s, au):
        with s.lock: seq, pts = s.pending.pop(0) if s.pending else (-1, 0)
        typ = 0; i = 0
        while True:
            j = au.find(b'\x00\x00\x01', i)
            if j < 0: break
            t = au[j + 3] & 31
            if t == 5: typ = 1
            elif t == 1 and typ == 0: typ = 2
            i = j + 3
        m = s.m
        rec = 32 + (len(au) + 7) // 8 * 8
        while True:
            head, tail = u64(m, 320), u64(m, 328)
            if s.au_size - (head - tail) >= rec + 32: break
            time.sleep(0.001)
        pos = head % s.au_size
        if pos + rec > s.au_size:      # wrap marker, restart at 0
            w32(m, s.au_off + pos, 0xffffffff)
            head += s.au_size - pos; pos = 0
            w64(m, 320, head)
        o = s.au_off + pos
        m[o + 32:o + 32 + len(au)] = au
        w32(m, o, len(au)); w32(m, o + 4, typ); w64(m, o + 8, seq); w64(m, o + 16, pts); w32(m, o + 24, s.qp if s.rc == RC_CQP else 0)
        w64(m, 320, head + rec)
        s.aus += 1
    def read_aus(s):
        # An AU ends at the next AUD, or when ffmpeg goes quiet with a
        # picture pending (zerolatency + -flush_packets: one packet per frame,
        # written at once), so the last frames are not held back.
        buf = b''
        fd = s.p.stdout.fileno()
        while True:
            r, _, _ = select.select([fd], [], [], 0.02)
            if not r:
                if buf and s.has_pic(buf): s.put_au(buf); buf = b''
                continue
            d = os.read(fd, 1 << 20)
            if not d: break
            buf += d
            # split at AUD NALs (00 00 00 01 09 / 00 00 01 09)
            while True:
                j = buf.find(b'\x00\x00\x01\x09', 5)
                if j < 0: break
                st = j - 1 if j > 0 and buf[j - 1] == 0 else j
                if st > 0: s.put_au(buf[:st])
                buf = buf[st:]
        if buf: s.put_au(buf)
    @staticmethod
    def has_pic(b):
        i = 0
        while True:
            j = b.find(b'\x00\x00\x01', i)
            if j < 0 or j + 3 >= len(b): return False
            if (b[j + 3] & 31) in (1, 5): return True
            i = j + 3
    def close(s):
        s.p.stdin.close(); s.reader.join(); s.p.wait()
        if s.keep: s.raw.close(); s.tsv.close()
        s.say(f'session {s.sess}: {s.frames} frames, {s.aus} AUs')

def serve(path, keep, logp, until_pid):
    log = open(logp, 'a') if logp else None
    f = open(path, 'r+b'); m = mmap.mmap(f.fileno(), 0)
    assert m[0:8] == MAGIC, 'not a qemuenc region'
    w32(m, 64, 1)
    slots, slot, foff = u32(m, 24), u32(m, 28), u64(m, 32)
    sess = None
    while True:
        if until_pid and not os.path.exists(f'/proc/{until_pid}'):
            break
        st = u32(m, 128)
        if sess is None and st == 1:
            sess = Session(m, keep, log)
            w32(m, 72, sess.sess); w32(m, 64, 2)
        if sess is not None:
            busy = False
            while u64(m, 264) < u64(m, 256):
                t = u64(m, 264); o = foff + (t % slots) * slot
                seq, pts = u64(m, o), u64(m, o + 8); n = u32(m, o + 20)
                sess.feed(bytes(m[o + 64:o + 64 + n]), seq, pts)
                w64(m, 264, t + 1); busy = True
            if u32(m, 128) == 2:
                sess.close(); sess = None
                w32(m, 64, 3)
                while u32(m, 128) != 0 and not (until_pid and not os.path.exists(f'/proc/{until_pid}')): time.sleep(0.01)
                w32(m, 64, 1)
                continue
            if not busy: time.sleep(0.001)
        else:
            time.sleep(0.005)
    if sess: sess.close()

if __name__ == '__main__':
    a = argparse.ArgumentParser()
    a.add_argument('cmd'); a.add_argument('region')
    a.add_argument('--mb', type=int, default=64); a.add_argument('--slots', type=int, default=4)
    a.add_argument('--keep'); a.add_argument('--log'); a.add_argument('--until-pid', type=int)
    o = a.parse_args()
    if o.cmd == 'create': create(o.region, o.mb, o.slots)
    elif o.cmd == 'serve': serve(o.region, o.keep, o.log, o.until_pid)
