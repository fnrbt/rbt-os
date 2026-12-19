#!/usr/bin/env python3
"""Strict "does Linux i915 accept this GPU like real hardware" verdict.

Usage:
    linux_verdict.py WORKDIR [--lenient] [--json OUT]
    linux_verdict.py --qemu-log Q --backend-log B [...]

Inputs (as written by run_linux_probe.sh under WORKDIR):
  qemu.log     guest serial console.  With DUMP_DMESG_END=1 it contains the
               full dmesg between "[probe] dmesg-begin" / "[probe] dmesg-end";
               that dump is preferred.  Otherwise the console kernel lines up
               to "[probe] done" are used (anything after -- the harness'
               own reset / poweroff -- is ignored).
  backend.log  fake-GPU backend output: the PASS/FAIL line and the scanout
               sample line.

Strict mode fails on any complaint in a FAIL category:
  warn                 WARNING: / drm_WARN splats (grouped by site)
  call_trace           Call Trace not belonging to a WARN splat
  bug_oops_panic       BUG: / Oops / Kernel panic / general protection
  flip_done_timeout    "*ERROR* ... flip_done timed out"
  commit_wait_timeout  "*ERROR* ... commit wait timed out"
  timeout_other        other i915/drm timeouts ("timed out", "timeout")
  pipe_state_mismatch  pipe state checker ("mismatch")
  atomic_update_failure  "*ERROR* Atomic update failure"
  i915_error           any other i915 "*ERROR*"
  gt_wedged            GT declared wedged (e.g. intel_gt_set_wedged_on_init)
  gt_topology          i915_sseu_status reports no available subslices or EUs
  gpu_hang             GPU hang / engine or GT reset reported by i915 ("GPU HANG:",
                       "Resetting <engine> for ...", "context reset due to GPU hang",
                       "Resetting chip for ...")
  iir_not_zero         "Interrupt register 0x... is not zero"
  kms_userspace        drm_kms_probe ioctl failures, display not held
  backend_error        backend / in-QEMU model failure lines in backend.log
  hwlint               model hardware-lint findings ("[vfio-fakegpu] HWLINT <rule>: ...",
                       only emitted with the model's --hw-lint flag)
                       (QEMU "qemu-system-x86_64: ..." errors, Python tracebacks,
                       .NET unhandled exceptions, model ABI/load errors)
  scanout              missing / incorrect scanout checksum, or the checksum
                       did not come from an enabled plane
ADVISORY categories are printed but never fail:
  vbt_missing          "Failed to find VBIOS tables (VBT)"
  hwlint_info          info-level model hardware lint ("HWLINT <rule>: ... [info]")
  gpu_hang_allowed     a gpu_hang inside a test that injects hangs on purpose.
                       --allow-hang FILE|LIST (repeatable).  FILE: one multi/igt list
                       entry per line, exactly as written in the list; a hang is allowed
                       inside that entry's window, from the guest's kmsg "igt: begin
                       <entry>" to "igt: end <entry> rc=N" (no end = open to the end of
                       the log).  LIST (comma-separated, when not a file): globs matched
                       against "binary", "binary@subtest", "binary@subtest@dynamic" of
                       the test running per the "[IGT] <binary>: executing / starting
                       subtest / starting dynamic subtest / exiting" markers; "-" stands
                       for "no IGT test running" (non-IGT tools such as multi/gem's
                       gemtest, which checks its own injected hang).  Any other hang
                       still FAILs.

Expected scanout: drm_kms_probe's first buffer -> 0xab171509.  If the guest
reports the async page flip was delivered ("kms ready: flip=delivered") the
flipped-to buffer is what must be scanned out -> 0x17c9f800.  If the flip was
submitted but its event never arrived, either is accepted (and kms_userspace
complains about the missing event).

--lenient: only the scanout checksum matters (PASS line with an accepted
checksum, any sample source), like the original acceptance.
"""
import argparse
import collections
import fnmatch
import json
import os
import re
import sys

CHECKSUM_FB1 = "0xab171509"
CHECKSUM_FB2 = "0x17c9f800"  # drm_kms_probe inverted-gradient flip buffer

FAIL_CATS = [
    "backend_error", "scanout", "bug_oops_panic", "gt_wedged", "gt_topology", "gpu_hang", "warn", "call_trace",
    "pipe_state_mismatch", "flip_done_timeout", "commit_wait_timeout",
    "timeout_other", "atomic_update_failure", "i915_error", "iir_not_zero",
    "kms_userspace", "hwlint",
]
ADVISORY_CATS = ["vbt_missing", "hwlint_info", "gpu_hang_allowed"]

TS_RE = re.compile(r"^\[\s*(\d+\.\d+)\]\s?(.*)$")
ANSI_RE = re.compile(r"\x1b\[[0-9;?]*[A-Za-z]")
IDS_RE = re.compile(r"\[(CRTC|PLANE|CONNECTOR|ENCODER):\d+:")


def norm(msg):
    """Normalise a message for grouping: drop drm object ids, numbers in
    timing reports, CPU/pid suffixes."""
    msg = IDS_RE.sub(lambda m: f"[{m.group(1)}:", msg)
    msg = re.sub(r", CPU#\d+: .*$", "", msg)
    msg = re.sub(r"\+0x[0-9a-f]+/0x[0-9a-f]+", "", msg)
    if "Atomic update failure" in msg:
        msg = re.sub(r"\(.*", "(...)", msg)
    return msg.strip()


def read(path):
    try:
        with open(path, encoding="utf-8", errors="replace") as fp:
            return fp.read().splitlines()
    except FileNotFoundError:
        return None


def kernel_lines(qemu_lines):
    """Return (source, [(ts, text)])."""
    clean = [ANSI_RE.sub("", l).rstrip("\r") for l in qemu_lines]
    begin = end = None
    for i, l in enumerate(clean):
        if l.startswith("[probe] dmesg-begin"):
            begin = i
        elif l.startswith("[probe] dmesg-end") and begin is not None:
            end = i
    if begin is not None and end is not None:
        src = "dmesg dump"
        body = clean[begin + 1:end]
    else:
        src = "serial console (no dmesg dump)"
        body = []
        for l in clean:
            if l.startswith("[probe] done"):
                break
            body.append(l)
    out = []
    for l in body:
        # console lines may have a prefix (boot banner); find the timestamp
        idx = l.find("[ ")
        m = TS_RE.match(l) or (TS_RE.match(l[idx:]) if idx > 0 else None)
        if m:
            out.append((float(m.group(1)), m.group(2)))
    return src, out


class Complaints:
    def __init__(self):
        self.items = collections.OrderedDict()  # (cat, key) -> [count, first_ts, example]

    def add(self, cat, key, ts=None, example=None):
        k = (cat, key)
        if k not in self.items:
            self.items[k] = [0, ts, example or key]
        self.items[k][0] += 1

    def by_cat(self):
        cats = collections.OrderedDict()
        for (cat, key), (cnt, ts, ex) in self.items.items():
            cats.setdefault(cat, []).append((key, cnt, ts, ex))
        return cats


IGT_MARK_RE = re.compile(r"\[IGT\] (\S+): (executing|exiting|starting subtest (\S+)|"
                         r"starting dynamic subtest (\S+)|finished subtest|finished dynamic subtest)")
IGT_WIN_RE = re.compile(r"\bigt: (begin|end) (.+?)(?: rc=-?\d+)?\s*$")
GPU_HANG_RE = re.compile(r"GPU HANG:|context reset due to GPU hang|Resetting (chip|\w+) for ")


def analyse_dmesg(lines, c, allow_hang=(), allow_entries=frozenset()):
    in_cut = False
    cut_has_warn = False
    igt_bin = igt_sub = igt_dyn = None   # IGT test running (dmesg markers)
    windows = {}                         # multi/igt list entries open ("igt: begin")
    for i, (ts, text) in enumerate(lines):
        w = IGT_WIN_RE.search(text)
        if w and "[IGT]" not in text:
            if w.group(1) == "begin":
                windows[w.group(2)] = ts
            else:
                windows.pop(w.group(2), None)
            continue
        m = IGT_MARK_RE.search(text)
        if m:
            what = m.group(2)
            if what == "executing":
                igt_bin, igt_sub, igt_dyn = m.group(1), None, None
            elif what == "exiting":
                igt_bin = igt_sub = igt_dyn = None
            elif m.group(3):
                igt_bin, igt_sub, igt_dyn = m.group(1), m.group(3), None
            elif m.group(4):
                igt_dyn = m.group(4)
            elif what == "finished dynamic subtest":
                igt_dyn = None
            else:
                igt_sub = igt_dyn = None
        if "------------[ cut here ]------------" in text:
            in_cut, cut_has_warn = True, False
            continue
        if text.startswith("---[ end trace"):
            in_cut = False
            continue
        m = re.match(r"WARNING: (\S+) at (\S+)", text)
        if m:
            site = f"{m.group(1)} {re.sub(r'[+].*', '', m.group(2))}"
            # attach the drm_WARN condition text if the previous line has it
            cond = ""
            prev = lines[i - 1][1] if i > 0 else ""
            if "[drm] " in prev and "cut here" not in prev:
                # drm_WARN condition / message printed right before the splat
                cond = " -- " + prev.split("[drm] ", 1)[-1]
            c.add("warn", site + cond, ts, text)
            cut_has_warn = True
            continue
        if text.strip() == "Call Trace:":
            if not (in_cut and cut_has_warn):
                # find a header line for context
                hdr = next((lines[j][1] for j in range(i - 1, max(-1, i - 15), -1)
                            if re.search(r"BUG|INFO:|blocked for|hung|Oops|panic|WARNING", lines[j][1])
                            and not lines[j][1].startswith("Tainted")),
                           "unattributed")
                c.add("call_trace", norm(hdr), ts, hdr)
            continue
        if re.search(r"\bBUG:|Oops|Kernel panic|general protection fault", text):
            c.add("bug_oops_panic", norm(text), ts, text)
            continue
        if "wedged" in text and ("i915" in text or "drm" in text):
            c.add("gt_wedged", norm(re.sub(r"\[drm\] ", "", text.split(": ", 1)[-1])), ts, text)
            continue
        if re.search(r"Interrupt register 0x[0-9a-f]+ is not zero", text):
            c.add("iir_not_zero", re.search(r"Interrupt register 0x[0-9a-f]+", text).group(0), ts, text)
            continue
        if "Failed to find VBIOS tables" in text:
            c.add("vbt_missing", "Failed to find VBIOS tables (VBT)", ts, text)
            continue
        is_gpu = "i915" in text or "[drm" in text or text.startswith("drm")
        if not is_gpu:
            continue
        msg = text.split("[drm] ", 1)[-1]
        if GPU_HANG_RE.search(msg):
            names = [] if (igt_bin or windows) else ["-"]
            if igt_bin:
                names.append(igt_bin)
                if igt_sub:
                    names.append(f"{igt_bin}@{igt_sub}")
                    if igt_dyn:
                        names.append(f"{igt_bin}@{igt_sub}@{igt_dyn}")
            ok = (any(e in allow_entries for e in windows)
                  or any(fnmatch.fnmatchcase(n, g) for n in names for g in allow_hang))
            where = (f" (in {names[-1]})" if igt_bin
                     else f" (in {sorted(windows)[-1]})" if windows else "")
            c.add("gpu_hang_allowed" if ok else "gpu_hang",
                  norm(re.sub(r"\[\d+\]", "[N]", msg)) + where, ts, text)
            continue
        if "*ERROR*" in text:
            if "flip_done timed out" in text:
                c.add("flip_done_timeout", norm(msg), ts, text)
            elif "commit wait timed out" in text:
                c.add("commit_wait_timeout", norm(msg), ts, text)
            elif re.search(r"mismatch", text, re.I):
                c.add("pipe_state_mismatch", norm(msg), ts, text)
            elif "Atomic update failure" in text:
                c.add("atomic_update_failure", norm(msg), ts, text)
            elif re.search(r"timed out|timeout", text, re.I):
                c.add("timeout_other", norm(msg), ts, text)
            else:
                c.add("i915_error", norm(msg), ts, text)
            continue
        if re.search(r"mismatch", text, re.I) and "drm_WARN" not in text:
            c.add("pipe_state_mismatch", norm(msg), ts, text)
            continue
        if re.search(r"timed out|timeout", text, re.I) and "drm_WARN" not in text:
            c.add("timeout_other", norm(msg), ts, text)
            continue


def analyse_guest_flow(qemu_lines, c):
    flip = None
    ready = False
    done = False
    for l in qemu_lines:
        l = ANSI_RE.sub("", l)
        # A zero DSS fuse can still produce correct scanout. Only the
        # available topology is invariant; idle GTs may have zero enabled EUs.
        if "Available " in l and re.fullmatch(r"\s*Available (?:Subslice|EU) Total:\s*0\s*", l):
            c.add("gt_topology", l.strip())
        if l.startswith("[kms]") and re.search(r"(failed|\bno \w+)", l) and "holding display" not in l:
            c.add("kms_userspace", re.sub(r"\s+", " ", l.strip()))
        if l.startswith("[kms] flip event not delivered"):
            c.add("kms_userspace", "page flip event not delivered within 2 s")
        m = re.match(r"\[probe\] kms ready: flip=(\S+)", l)
        if m:
            ready, flip = True, m.group(1)
        if l.startswith("[probe] kms not ready"):
            c.add("kms_userspace", l.strip())
        if l.startswith("[probe] done"):
            done = True
    if not ready:
        c.add("kms_userspace", "display was not held (no '[probe] kms ready' -- HOLD_DISPLAY=1 run?)")
    if not done:
        c.add("kms_userspace", "guest init never reached '[probe] done' (TIMEOUT hit?)")
    return flip


def probe_checksum(fb, w, h, pitch):
    """Checksum the model reports for drm_kms_probe's FB1 (fb=1, gradient +
    signatures) or FB2 (fb=2, inverted gradient) at w x h / pitch bytes:
    the model sums u32s every `step` bytes over the first min(16 rows, 256K)
    (Core Scanout.samplePlane + Bytes.sampleChecksum)."""
    import struct
    sample_len = min(max(pitch * min(h, 16), 4096), 256 * 1024)
    step = max(4, sample_len // 4096)
    step -= step % 4
    step = step or 4
    sig = {}
    if fb == 1:
        for i, ch in enumerate(b"FSC-I915-KMS-PROBE-20260511\n"):
            sig[i] = ch
        if pitch >= 4096:
            for i, ch in enumerate(b"FSC-I915-KMS-PAGE1-20260511\n"):
                sig[4096 + i] = ch
    total = 0
    for off in range(0, sample_len - 3, step):
        y, xb = divmod(off, pitch)
        v = 0
        if xb + 4 <= w * 4:
            x = xb // 4
            if fb == 1:
                r, g, b = (x * 255) // w, (y * 255) // h, (x ^ y) & 0xff
            else:
                r, g, b = 0xff - (x * 255) // w, 0xff - (y * 255) // h, ~(x ^ y) & 0xff
            v = 0xff000000 | (r & 0xff) << 16 | (g & 0xff) << 8 | b
        bs = bytearray(struct.pack("<I", v))
        for k in range(4):
            if off + k in sig:
                bs[k] = sig[off + k]
        total = (total + struct.unpack("<I", bytes(bs))[0]) & 0xffffffff
    return "0x%08x" % total


def analyse_backend(backend_lines, flip, lenient, c):
    accepted = {CHECKSUM_FB1}
    if flip == "delivered":
        accepted = {CHECKSUM_FB2}
    elif flip == "submitted":
        accepted = {CHECKSUM_FB1, CHECKSUM_FB2}
    pass_line = None
    sample_line = None
    for l in backend_lines or []:
        if re.search(r"\[vfio-fakegpu\] (PASS|FAIL) ", l):
            pass_line = l.strip()
        if re.search(r"i915 scanout \S+ pipe=", l):
            sample_line = l.strip()
    # Other panel modes (model --edid-mode): the probe's buffers have the
    # panel's size, so derive the expected checksums from the sampled plane.
    m = sample_line and re.search(r"size=(\d+)x(\d+) stride=(\d+) tile=linear", sample_line)
    if m and (m.group(1), m.group(2)) != ("1024", "768"):
        w, h, pitch = int(m.group(1)), int(m.group(2)), int(m.group(3))
        fb1, fb2 = probe_checksum(1, w, h, pitch), probe_checksum(2, w, h, pitch)
        accepted = {fb2} if flip == "delivered" else ({fb1, fb2} if flip == "submitted" else {fb1})
    result = {"accepted": sorted(accepted), "pass_line": pass_line, "sample_line": sample_line}
    if backend_lines is None:
        c.add("scanout", "backend log missing")
        return result
    for l in backend_lines:
        m = re.search(r"\[vfio-fakegpu\] HWLINT (\S+): (.*)", l)
        if m:
            c.add("hwlint_info" if l.rstrip().endswith("[info]") else "hwlint",
                  m.group(1), None, l.strip()[:200])
        # QEMU info_report lines ("[qemu-system-x86_64: ]info: fsc-intel-gpu:
        # instance ... model ...") are informational; errors, warnings,
        # aborts/assertions and model failures count.
        body = re.sub(r"^qemu-system-x86_64: (-\S+ \S+: )?", "", l.strip())
        if body.startswith("info: ") or ": info: " in l:
            continue
        if re.search(r"qemu-system-x86_64: |^(error|warning): |QEMU binary missing|^Traceback |Unhandled exception"
                     r"|\bAssertion\b|\babort(ed)?\b|fsc-(intel-gpu|pci-model).*(fail|error)"
                     r"|\[stub-model\] unknown argument", l, re.I):
            c.add("backend_error", l.strip()[:200])
    if pass_line is None:
        c.add("scanout", "no PASS/FAIL line in backend log (backend crashed or did not finish?)")
        return result
    m = re.search(r"checksum=(0x[0-9a-f]+)", pass_line)
    got = m.group(1) if m else None
    result["checksum"] = got
    if not pass_line.split("] ", 1)[-1].startswith("PASS"):
        c.add("scanout", f"backend reported FAIL (checksum={got})")
    elif got not in accepted:
        c.add("scanout", f"checksum {got} not in expected {sorted(accepted)}")
    if not lenient:
        if sample_line is None:
            c.add("scanout", "checksum did not come from an enabled plane "
                             "(no 'i915 scanout <reason> pipe=' line; DMA/signature fallback)")
        else:
            m2 = re.search(r"checksum=(0x[0-9a-f]+)", sample_line)
            if m2 and m2.group(1) not in accepted:
                c.add("scanout", f"plane sample checksum {m2.group(1)} not in expected {sorted(accepted)}")
    return result


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("workdir", nargs="?")
    ap.add_argument("--qemu-log")
    ap.add_argument("--backend-log")
    ap.add_argument("--lenient", action="store_true", help="checksum only")
    ap.add_argument("--json", help="also write machine-readable result here")
    ap.add_argument("--examples", action="store_true", help="print an example raw line per complaint")
    ap.add_argument("--warn-filter", metavar="REGEX",
                    help="count WARN / Call Trace / BUG-Oops-panic complaints only if their "
                         "site or line matches REGEX (combined boots: other drivers' splats "
                         "are judged by harness/multi's kernel check)")
    ap.add_argument("--allow-hang", action="append", default=[], metavar="FILE|GLOBS",
                    help="tests that inject GPU hangs on purpose (repeatable): a file of multi/igt "
                         "list entries (hangs inside their 'igt: begin/end' kmsg windows are "
                         "advisory), or comma-separated binary[@subtest[@dynamic]] globs ('-' = "
                         "outside any IGT test)")
    args = ap.parse_args()
    allow_hang, allow_entries = [], set()
    for a in args.allow_hang:
        if os.path.isfile(a):
            allow_entries |= {l.strip() for l in open(a, errors="replace")
                              if l.strip() and not l.lstrip().startswith("#")}
        else:
            allow_hang += [g for g in a.split(",") if g]
    qpath = args.qemu_log or (args.workdir and os.path.join(args.workdir, "qemu.log"))
    bpath = args.backend_log or (args.workdir and os.path.join(args.workdir, "backend.log"))
    if not qpath or not bpath:
        ap.error("give WORKDIR or --qemu-log and --backend-log")

    qemu_lines = read(qpath)
    backend_lines = read(bpath)
    c = Complaints()
    src = "n/a"
    nlines = 0
    if qemu_lines is None:
        c.add("kms_userspace", f"qemu log missing: {qpath}")
        flip = None
    else:
        src, klines = kernel_lines(qemu_lines)
        nlines = len(klines)
        if not args.lenient:
            if klines and klines[0][0] > 0.0:
                c.add("kms_userspace", f"dmesg incomplete: starts at {klines[0][0]:.3f}s (ring buffer wrapped)")
            analyse_dmesg(klines, c, allow_hang, allow_entries)
            if args.warn_filter:
                wf = re.compile(args.warn_filter)
                for k in [k for k in c.items if k[0] in ("warn", "call_trace", "bug_oops_panic")]:
                    if not (wf.search(k[1]) or wf.search(c.items[k][2] or "")):
                        del c.items[k]
        flip = analyse_guest_flow(qemu_lines, Complaints() if args.lenient else c)
    backend = analyse_backend(backend_lines, flip, args.lenient, c)

    mode = "lenient" if args.lenient else "strict"
    cats = c.by_cat()
    failing = {k: v for k, v in cats.items() if k in FAIL_CATS}
    if args.lenient:
        failing = {k: v for k, v in failing.items() if k == "scanout"}
    print(f"linux_verdict ({mode}): dmesg source={src} lines={nlines} flip={flip}")
    print(f"  backend: {backend.get('pass_line')}")
    if backend.get("sample_line"):
        print(f"  sample:  {backend['sample_line']}")
    print(f"  expected checksum: {' or '.join(backend['accepted'])}")
    total = 0
    for cat in FAIL_CATS + ADVISORY_CATS:
        if cat not in cats or (args.lenient and cat != "scanout"):
            continue
        entries = cats[cat]
        n = sum(e[1] for e in entries)
        tag = "ADVISORY" if cat in ADVISORY_CATS else "FAIL"
        if tag == "FAIL":
            total += n
        print(f"[{tag}] {cat}: {n} ({len(entries)} distinct)")
        for key, cnt, ts, ex in sorted(entries, key=lambda e: (-e[1], e[2] or 0)):
            when = f" first@{ts:.1f}s" if ts is not None else ""
            print(f"    {cnt:4d}x {key}{when}")
            if args.examples and ex != key:
                print(f"           e.g. {ex}")
    ok = not failing
    print(f"VERDICT: {'PASS' if ok else 'FAIL'} ({mode}; {total} complaints in "
          f"{len(failing)} failing categories)")
    if args.json:
        with open(args.json, "w", encoding="utf-8") as fp:
            json.dump({
                "mode": mode, "pass": ok, "flip": flip, "dmesg_source": src,
                "backend": backend,
                "complaints": {cat: [{"key": k, "count": n, "first_t": t} for k, n, t, _ in v]
                               for cat, v in cats.items()},
            }, fp, indent=1)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
