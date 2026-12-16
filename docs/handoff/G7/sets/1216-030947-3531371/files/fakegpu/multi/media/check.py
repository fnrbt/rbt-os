#!/usr/bin/env python3
"""media (track G7) host-side judge for the VAAPI H.264 encode cases.

For every case in --cases ("NAME ffmpeg-args..."), the guest log carries the
encoded stream base64'd between "@@media-begin NAME" and "@@media-end NAME
rc=N bytes=B".  A case PASSes when all hold:
  * ffmpeg (guest) exited 0 and the stream is non-empty;
  * the stream decodes with ffmpeg's native h264 decoder in strict mode
    (-xerror -err_detect explode) to exactly the requested frame count;
  * PSNR-Y of every decoded frame against the identical lavfi source (same
    pinned ffmpeg, same filter chain) is above the QP-dependent floor;
  * the SPS/PPS/slice headers (trace_headers bsf) match the request: slice QP
    (CQP), I/P pattern from -g with -bf 0, CAVLC/CABAC, profile_idc;
  * rate-controlled cases: bitrate within +-RC_TOL of the target.
The decoder/PSNR tool is the pinned ffmpeg from --media-root run on the host
through that tree's own loader and libraries.
Writes OUT/media_results.txt (one line per case) and OUT/media_summary.txt.
"""
import argparse
import base64
import os
import re
import subprocess
import sys

RC_TOL = 0.15


def psnr_floor(qp):
    # Floor for testsrc2 at 320x240 (sharp synthetic edges + gradients).  The
    # floor is deliberately loose: it catches a wrong QP / broken prediction
    # / mismatched reconstruction (which give < 20 dB or garbage), not
    # encoder quality.  50 - 0.65*QP: QP18 38.3, QP26 33.1, QP40 24.0.
    return 50.0 - 0.65 * qp


def opt(args, name, default=None):
    if name in args:
        i = args.index(name)
        if i + 1 < len(args):
            return args[i + 1]
    return default


class Ff:
    def __init__(self, root):
        self.root = root
        lib = os.path.join(root, "lib/x86_64-linux-gnu")
        self.pre = [os.path.join(root, "lib64/ld-linux-x86-64.so.2"), "--library-path", lib]

    def run(self, prog, args, **kw):
        cmd = self.pre + [os.path.join(self.root, "usr/bin", prog)] + args
        return subprocess.run(cmd, capture_output=True, text=True, **kw)


def parse_guest(path):
    streams, meta, probe = {}, {}, []
    cur, buf = None, []
    with open(path, errors="replace") as f:
        for line in f:
            line = line.rstrip("\r\n")
            if line.startswith("[vaprobe]"):
                probe.append(line)
            m = re.match(r"@@media-begin (\S+)", line)
            if m:
                cur, buf = m.group(1), []
                continue
            m = re.match(r"@@media-end (\S+) rc=(\d+) bytes=(\d+)", line)
            if m:
                name = m.group(1)
                try:
                    streams[name] = base64.b64decode("".join(buf)) if buf else b""
                except Exception:
                    streams[name] = None
                meta[name] = (int(m.group(2)), int(m.group(3)))
                cur = None
                continue
            if cur is not None:
                buf.append(line.strip())
    return streams, meta, probe


TRACE_RE = re.compile(r"\]\s+\d+\s+([A-Za-z_][\w\[\]]*)\s+[01]+\s+=\s+(-?\d+)\s*$")


def parse_headers(text):
    """Very small trace_headers reader: SPS/PPS fields + one dict per slice."""
    sps, pps, slices = {}, {}, []
    unit = None
    for line in text.splitlines():
        if "Sequence Parameter Set" in line:
            unit = sps
            continue
        if "Picture Parameter Set" in line:
            unit = pps
            continue
        if re.search(r"Slice Header|Slice\b", line) and "trace_headers" in line and "=" not in line:
            unit = {}
            slices.append(unit)
            continue
        if re.search(r"(Access Unit Delimiter|Supplemental Enhancement|Filler|End of)", line):
            unit = None
            continue
        m = TRACE_RE.search(line)
        if m and unit is not None:
            unit.setdefault(m.group(1), int(m.group(2)))
    return sps, pps, slices


def judge(ff, name, args, data, rc, out):
    errs = []
    if rc != 0:
        errs.append(f"guest ffmpeg rc={rc}")
    if not data:
        errs.append("empty stream")
        return errs, {}
    path = os.path.join(out, name + ".h264")
    with open(path, "wb") as f:
        f.write(data)
    frames = int(opt(args, "-frames:v", "1"))
    src = opt(args, "-i")
    info = {"bytes": len(data), "frames": frames}

    # 1. strict conforming decode
    r = ff.run("ffmpeg", ["-hide_banner", "-nostdin", "-xerror", "-err_detect", "explode",
                          "-i", path, "-f", "framemd5", "-"])
    nfr = len([l for l in r.stdout.splitlines() if l and not l.startswith("#")])
    if r.returncode != 0:
        errs.append("strict decode failed: " + (r.stderr.strip().splitlines() or ["?"])[-1][:160])
    if nfr != frames:
        errs.append(f"decoded {nfr} frames, want {frames}")
    info["decoded"] = nfr

    # 2. PSNR vs the same lavfi source
    stats = os.path.join(out, name + ".psnr")
    r = ff.run("ffmpeg", ["-hide_banner", "-nostdin", "-i", path, "-f", "lavfi", "-i", src,
                          "-lavfi", "[0:v]format=yuv420p[a];[1:v]format=nv12,format=yuv420p[b];"
                                    f"[a][b]psnr=stats_file={stats}:shortest=1",
                          "-frames:v", str(frames), "-f", "null", "-"])
    ys = []
    if os.path.exists(stats):
        for l in open(stats):
            m = re.search(r"psnr_y:(\S+)", l)
            if m:
                ys.append(float("inf") if m.group(1) == "inf" else float(m.group(1)))
    # framesync may emit one extra entry (last decoded frame repeated vs the
    # next source frame) before EOF; only the encoded frames count.
    ys = ys[:frames]
    if not ys:
        errs.append("no PSNR (" + (r.stderr.strip().splitlines() or ["?"])[-1][:120] + ")")

    # 3. headers
    r = ff.run("ffmpeg", ["-hide_banner", "-nostdin", "-loglevel", "info", "-i", path, "-c", "copy",
                          "-bsf:v", "trace_headers", "-f", "null", "-"])
    with open(os.path.join(out, name + ".headers.txt"), "w") as f:
        f.write(r.stderr)
    sps, pps, slices = parse_headers(r.stderr)
    if not sps or not pps:
        errs.append("no SPS/PPS in stream")
    init_qp = 26 + pps.get("pic_init_qp_minus26", 0)
    pics = [s for s in slices if s.get("first_mb_in_slice", 0) == 0]
    info["slices"] = len(slices)
    qps = [init_qp + s.get("slice_qp_delta", 0) for s in slices]
    info["qp"] = sorted(set(qps))
    types = "".join("PBI"[s["slice_type"] % 5] if s.get("slice_type", 9) % 5 < 3 else "?" for s in pics)
    info["types"] = types
    rcm = opt(args, "-rc_mode", "CQP")
    if rcm == "CQP":
        qp = int(opt(args, "-qp", "26"))
        if qps and set(qps) != {qp}:
            errs.append(f"slice QP {sorted(set(qps))} != requested {qp}")
        floor = psnr_floor(qp)
        info["psnr_floor"] = round(floor, 1)
        if ys and min(ys) < floor:
            errs.append(f"PSNR-Y min {min(ys):.2f} dB < floor {floor:.1f} (QP {qp})")
    else:
        if ys and min(ys) < 20.0:
            errs.append(f"PSNR-Y min {min(ys):.2f} dB < 20")
        target = float(opt(args, "-b:v", "0").rstrip("k")) * 1000
        rate = float(re.search(r"rate=(\d+)", src).group(1)) if re.search(r"rate=(\d+)", src) else 30.0
        br = len(data) * 8 / (frames / rate)
        info["bitrate"] = int(br)
        if target and abs(br - target) > RC_TOL * target:
            errs.append(f"bitrate {br/1000:.0f}k outside +-{int(RC_TOL*100)}% of {target/1000:.0f}k")
    if ys:
        info["psnr_y_min"] = round(min(ys), 2)
        info["psnr_y_avg"] = round(sum(ys) / len(ys), 2)
    g = int(opt(args, "-g", "30"))
    want = "".join("I" if i % g == 0 else "P" for i in range(frames))
    if types != want:
        errs.append(f"frame types {types} != expected {want}")
    coder = opt(args, "-coder")
    prof = opt(args, "-profile:v")
    ent = pps.get("entropy_coding_mode_flag")
    info["entropy"] = {0: "cavlc", 1: "cabac"}.get(ent, "?")
    info["profile_idc"] = sps.get("profile_idc")
    if (coder == "cavlc" or prof == "constrained_baseline") and ent != 0:
        errs.append(f"entropy_coding_mode_flag={ent}, want 0 (CAVLC)")
    if coder == "cabac" and ent != 1:
        errs.append(f"entropy_coding_mode_flag={ent}, want 1 (CABAC)")
    pidc = {"constrained_baseline": 66, "main": 77, "high": 100}.get(prof)
    if pidc and sps.get("profile_idc") != pidc:
        errs.append(f"profile_idc={sps.get('profile_idc')}, want {pidc}")
    return errs, info


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--guest-log", required=True)
    ap.add_argument("--cases", required=True)
    ap.add_argument("--media-root", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--want-probe", action="store_true")
    a = ap.parse_args()
    ff = Ff(a.media_root)
    streams, meta, probe = parse_guest(a.guest_log)
    lines, bad = [], 0
    if a.want_probe:
        lp = [l for l in probe if "VAEntrypointEncSliceLP" in l and "H264" in l]
        ok = any("[vaprobe] va " in l for l in probe) and len(lp) >= 1
        lines.append(f"probe {'PASS' if ok else 'FAIL'} H264-EncSliceLP-profiles={len(lp)} "
                     + " ".join(l.split()[2] + ":" + l.split()[-2] for l in lp))
        bad += not ok
    for l in open(a.cases):
        parts = l.split()
        if not parts or parts[0].startswith("#"):
            continue
        name, args = parts[0], parts[1:]
        if name not in meta:
            lines.append(f"{name} FAIL missing (guest never finished the case)")
            bad += 1
            continue
        try:
            errs, info = judge(ff, name, args, streams.get(name), meta[name][0], a.out)
        except Exception as e:  # a judge crash is a failure, not a pass
            errs, info = [f"check crashed: {e!r}"], {}
        bad += bool(errs)
        lines.append(f"{name} {'FAIL' if errs else 'PASS'} " + " ".join(f"{k}={v}" for k, v in info.items())
                     + ("" if not errs else " :: " + "; ".join(errs)))
    n = len(lines)
    summ = f"{n - bad}/{n} PASS"
    with open(os.path.join(a.out, "media_results.txt"), "w") as f:
        f.write("\n".join(lines) + "\n")
    with open(os.path.join(a.out, "media_summary.txt"), "w") as f:
        f.write(summ + "\n")
    print("\n".join(lines))
    print(summ)
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
