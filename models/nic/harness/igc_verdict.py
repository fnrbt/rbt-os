#!/usr/bin/env python3
"""Strict Linux-igc verdict for the fakenic I226-V model.

Usage: igc_verdict.py RUNDIR [--tests "..."] [--json FILE]
       igc_verdict.py --guest-log F --dmesg F [--peer-log F] [--model-log F] [--speed N]

RUNDIR (from run_igc.sh) holds serial.log (guest lines + raw dmesg between
"[probe] dmesg-begin/-end"), bulk_peer.log and model.log.

Each check is PASS / FAIL / SKIP (test not requested).  Any FAIL -> exit 1.
"""
import argparse, json, os, re, sys

# dmesg lines that are judged problems whatever their level, when they come
# from igc / the device / the netdev (or are generic kernel splats).
IGC_BAD = [
    (r"Detected Tx Unit Hang", "tx-hang"),
    (r"Reset adapter|reset adapter|igc_reset_task|Register Dump", "adapter-reset"),
    (r"NETDEV WATCHDOG|transmit queue \d+ timed out", "tx-watchdog"),
    (r"PHY reset|PHY.*(fail|error|timeout)|Error reading PHY|MDI (Read|Write) did not complete|MDI Error", "phy"),
    (r"(NVM|EEPROM).*(fail|invalid|error|corrupt|not valid)|checksum is not valid|Invalid MAC", "nvm"),
    (r"Unable to|unable to|Failed to|failed|Error|error|Timeout|timeout|timed out", "igc-error"),
    (r"Hardware Error|PCIe link lost|master disable", "hw-error"),
    (r"Link is Down", "link-flap"),
    # real PCIe / IOMMU faults on the NIC (info lines such as "DMAR: Skip IOMMU
    # disabling for graphics" are other devices' business and never match)
    (r"AER: .*(error|Error)|DMAR: \[DMA (Read|Write)|DMAR: .*[Ff]ault|DMA Remapping|IOMMU fault|PCIe Bus Error", "pcie-error"),
]
KERNEL_BAD = [
    (r"WARNING:|BUG:|Oops|Call Trace|general protection|kernel panic|hung_task|soft lockup|rcu.*stall", "kernel-splat"),
    (r"irq \d+: nobody cared|Disabling IRQ", "irq-storm"),
]
# Messages igc prints at info level that real hardware on a QEMU root bus also gets.
ADVISORY = [
    r"PCIe PTM not supported by PCIe bus/controller",
]
EXPECT_LINK = r"NIC Link is Up (\d+) Mbps (Full|Half) Duplex"


def read(p):
    try:
        with open(p, "rb") as f:
            return f.read().decode("utf-8", "replace")
    except OSError:
        return ""


def split_dmesg(serial):
    m = re.search(r"\[probe\] dmesg-begin\r?\n(.*?)\[probe\] dmesg-end", serial, re.S)
    return m.group(1) if m else ""


def dmesg_lines(text):
    """-> [(level or None, message)] from `dmesg -r` (<N>[ts] msg) or plain dmesg."""
    out = []
    for raw in text.splitlines():
        raw = raw.rstrip("\r")
        m = re.match(r"<(\d+)>\[\s*[\d.]+\]\s?(.*)", raw)
        if m:
            out.append((int(m.group(1)) & 7, m.group(2)))
            continue
        m = re.match(r"\[\s*[\d.]+\]\s?(.*)", raw)
        out.append((None, m.group(1) if m else raw))
    return out


class V:
    def __init__(self):
        self.checks = []

    def add(self, name, ok, detail):
        st = "SKIP" if ok is None else ("PASS" if ok else "FAIL")
        self.checks.append({"check": name, "status": st, "detail": detail})

    @property
    def failed(self):
        return [c for c in self.checks if c["status"] == "FAIL"]


def judge(guest, dmesg, peer, model, tests, speed, bdf=None, irq="msix"):
    v = V()
    has = lambda t: t in tests
    lines = dmesg_lines(dmesg)
    dev_rx = re.escape(bdf) if bdf else r"0000:00:0[35]\.0"
    is_igc = lambda msg: re.search(r"\bigc\b|\bigc_|eth\d|enp\d|" + dev_rx, msg)
    # Standalone runs (no bdf given) own the whole guest: any kernel splat is ours.
    # In the multi-device boot only splats that name igc / the NIC count here
    # (multi.sh's linux-kernel check judges the rest).
    standalone = bdf is None

    # ---- probe
    probe = [m for _, m in lines if re.search(r"igc \S+ (eth\d+|enp\S+): MAC: ", m)]
    bound = re.search(r"\[igc\] iface (\S+) pci (\S+) driver=igc", guest)
    v.add("probe", bool(probe) and bool(bound),
          (probe[0] if probe else "no 'MAC:' line from igc") + ("" if bound else "; device not bound to igc"))

    # ---- strict dmesg
    problems, advisories = [], []
    for lvl, msg in lines:
        if any(re.search(a, msg) for a in ADVISORY):
            advisories.append(msg)
            continue
        cat = None
        for rx, c in KERNEL_BAD:
            if re.search(rx, msg) and (standalone or is_igc(msg)):
                cat = c
                break
        if cat is None and is_igc(msg):
            for rx, c in IGC_BAD:
                if re.search(rx, msg):
                    cat = c
                    break
            if cat is None and lvl is not None and lvl <= 4:
                cat = "igc-warn-level"
        if cat:
            problems.append(f"{cat}: {msg}")
    if not lines:
        problems.append("no dmesg captured (guest did not finish)")
    v.add("dmesg-strict", not problems, "; ".join(problems[:8]) or f"clean ({len(advisories)} advisory)")

    # ---- link
    ups = re.findall(EXPECT_LINK, dmesg)
    m = re.search(r"\[igc\] link operstate=(\S+) speed=(\S+) duplex=(\S+)", guest)
    ok = m is not None and m.group(1) == "up" and m.group(2) == str(speed) and m.group(3) == "full" \
        and bool(ups) and ups[0] == (str(speed), "Full")
    carrier = re.search(r"\[igc\] carrier up after (\d+)00ms", guest)
    v.add("link", ok if has("link") else None,
          (m.group(0)[6:] if m else "no link line") + f"; dmesg {ups[:1]}"
          + (f"; carrier {int(carrier.group(1)) / 10:.1f}s" if carrier else ""))

    # ---- ethtool
    if has("ethtool"):
        sp = re.search(r"\[ethtool\]\s+Speed: (\S+)", guest)
        det = re.search(r"\[ethtool\]\s+Link detected: (\S+)", guest)
        drv = re.search(r"\[ethtool-i\] driver: (\S+)", guest)
        fw = re.search(r"\[ethtool-i\] firmware-version: (.*)", guest)
        ok = bool(sp and sp.group(1) == f"{speed}Mb/s" and det and det.group(1) == "yes" and drv and drv.group(1) == "igc")
        v.add("ethtool", ok, f"speed={sp and sp.group(1)} link={det and det.group(1)} fw={fw and fw.group(1).strip()}")
    else:
        v.add("ethtool", None, "not run")

    # ---- ping
    def ping(tag):
        m = re.search(r"\[" + tag + r"\] (\d+) packets transmitted, (\d+) (?:packets )?received", guest)
        return (int(m.group(1)), int(m.group(2))) if m else None
    if has("net"):
        res = {t: ping(t) for t in ("ping", "ping-big")}
        ok = all(r is not None and r[0] > 0 and r[0] == r[1] for r in res.values())
        v.add("ping", ok, ", ".join(f"{t} {r[1]}/{r[0]}" if r else f"{t} missing" for t, r in res.items()))
    else:
        v.add("ping", None, "not run")

    # ---- bulk TCP (both directions, content-checked)
    conns = re.findall(r"conn \d+ len (\d+) recv_sha (\w+) sent_sha (\w+)", peer)
    by_recv = {r: (int(l), s) for l, r, s in conns}

    def bulk_ok(tag):
        res = []
        for m in re.finditer(r"\[igc\] " + tag + r" out_sha (\w+) in_sha (\w+) bytes (\d+) got (\d+) guest_s (\S+)", guest):
            out, inn, n, got, gs = m.groups()
            p = by_recv.get(out)
            res.append((p is not None and p[1] == inn and int(got) == int(n), int(n), gs))
        return res
    if has("bulk"):
        r = bulk_ok("bulk")
        ok = bool(r) and all(x[0] for x in r)
        det = "no bulk result" if not r else ", ".join(
            f"{x[1] // 1048576}MiB each way {'match' if x[0] else 'MISMATCH'} (guest {x[2]}s)" for x in r)
        v.add("tcp-bulk", ok, det)
    else:
        v.add("tcp-bulk", None, "not run")

    # ---- offloads: ethtool -K off/on must take effect, the software paths must
    # carry content-checked data, iperf3 must run in both states, and the
    # model must have executed the hardware paths (summary counters).
    def kstate(tag):
        return dict(re.findall(r"\[" + tag + r"\] ([a-z0-9-]+): (on|off)", guest))

    def iperf(tag):
        # receiver-side rate of the summary (iperf3 prints sender + receiver)
        m = re.findall(r"\[" + tag + r"\] \[(?:SUM|\s*\d+)\]\s+[\d.]+-[\d.]+\s+sec\s+[\d.]+ \w?Bytes\s+([\d.]+) Mbits/sec.*receiver", guest)
        return float(m[-1]) if m else None
    summ = next((l for l in model.splitlines() if "resets=" in l), "")
    mc = {k: x for k, x in re.findall(r"\b(tso|txcsum|rxcsum|rxhash|rxq)=(\S+)", summ)}
    if has("offload"):
        notes = []
        koff, kon = kstate("offload-koff"), kstate("offload-kon")
        feats = ("tx-checksumming", "rx-checksumming", "tcp-segmentation-offload", "scatter-gather", "receive-hashing")
        for f in feats:
            if koff.get(f) != "off": notes.append(f"{f} not off ({koff.get(f)})")
            if kon.get(f) != "on": notes.append(f"{f} not back on ({kon.get(f)})")
        for tag in ("bulk-nooffload", "bulk-reoffload"):
            r = bulk_ok(tag)
            if not r or not all(x[0] for x in r): notes.append(f"{tag} {'MISMATCH' if r else 'missing'}")
        rates = {t: iperf(t) for t in ("iperf-on-tx", "iperf-on-rx", "iperf-off-tx", "iperf-off-rx")}
        for t, r in rates.items():
            if not r or r <= 0: notes.append(f"{t} no result")
        tso = mc.get("tso", "0/0").split("/")
        if not mc: notes.append("model summary has no offload counters")
        else:
            if int(tso[0]) <= 0: notes.append("model saw no TSO super-frame with tso on")
            if int(mc.get("txcsum", 0)) <= 0: notes.append("model saw no TX checksum insertion")
            if int(mc.get("rxcsum", 0)) <= 0: notes.append("model reported no RX checksum status")
        det = " ".join(f"{t[6:]}={r:.0f}" if r else f"{t[6:]}=-" for t, r in rates.items()) + " Mbit/s"
        if mc: det += f"; model tso={mc.get('tso')} txcsum={mc.get('txcsum')} rxcsum={mc.get('rxcsum')}"
        v.add("offload", not notes, ("; ".join(notes) + " | " if notes else "") + det)
    else:
        v.add("offload", None, "not run")

    # ---- RSS: >= 2 RX queues carried the 4 parallel host -> guest flows.
    # Without MSI-X igc_set_interrupt_capability() falls back to one queue.
    if has("rss"):
        cpus = re.search(r"\[igc\] iface \S+ pci \S+ driver=\S+ cpus=(\d+)", guest)
        ncpu = int(cpus.group(1)) if cpus else 1
        q0 = {k: int(x) for k, x in re.findall(r"\[rss-q0\]\s+(rx_queue_\d+)_packets: (\d+)", guest)}
        q1 = {k: int(x) for k, x in re.findall(r"\[rss-q1\]\s+(rx_queue_\d+)_packets: (\d+)", guest)}
        used = sorted(k for k in q1 if q1[k] - q0.get(k, 0) > 50)
        rate = iperf("iperf-rss")
        reta = re.search(r"\[rss-x\] RX flow hash indirection table for \S+ with (\d+) RX ring", guest)
        if ncpu < 2:
            v.add("rss", None, f"guest has {ncpu} CPU: igc runs one queue")
        else:
            notes = []
            if irq == "msix":
                if len(used) < 2: notes.append(f"flows on {len(used)} queue(s) {used}")
            elif used != ["rx_queue_0"] or not reta or reta.group(1) != "1":
                notes.append(f"want one ring with {irq}, flows on {used}")
            if not reta: notes.append("no RSS indirection table (ethtool -x)")
            if not rate: notes.append("iperf3 -P 4 no result")
            if mc and int(mc.get("rxhash", 0)) <= 0: notes.append("model hashed no frame")
            v.add("rss", not notes, ("; ".join(notes) + " | " if notes else "")
                  + f"rings={reta and reta.group(1)} queues={used} rate={rate} Mbit/s model rxq={mc.get('rxq')}")
    else:
        v.add("rss", None, "not run")

    # ---- offline self-test
    if has("selftest"):
        st = re.search(r"\[selftest\] The test result is (\w+)", guest)
        items = dict(re.findall(r"\[selftest\]\s+(.+?)\s+(\d+)\s*$", guest, re.M))
        after = ping("ping-after-test") if has("net") else (1, 1)
        relink = guest.count("[igc] carrier up after") >= 2
        ok = bool(st and st.group(1) == "PASS" and all(x == "0" for x in items.values())) and relink \
            and after is not None and after[0] == after[1]
        v.add("ethtool-selftest", ok, f"result={st and st.group(1)} {items} relink={relink} ping-after={after}")
    else:
        v.add("ethtool-selftest", None, "not run")

    # ---- statistics
    def stats(tag):
        return {k: int(x) for k, x in re.findall(r"\[" + tag + r"\]\s+(\S+): (\d+)", guest)}
    if has("stats"):
        s1, s2 = stats("stats1"), stats("stats2")
        notes = []
        ok = bool(s1) and bool(s2)
        if ok:
            for k in ("rx_packets", "tx_packets", "rx_bytes", "tx_bytes"):
                if s2.get(k, 0) <= 0:
                    ok = False; notes.append(f"{k}=0")
                if s2.get(k, 0) < s1.get(k, 0):
                    ok = False; notes.append(f"{k} went backwards")
            for k in ("rx_crc_errors", "rx_errors", "tx_errors", "rx_length_errors", "rx_missed_errors",
                      "rx_no_buffer_count", "tx_timeout_count", "tx_aborted_errors", "rx_fifo_errors",
                      "tx_fifo_errors", "alloc_rx_buff_failed", "rx_csum_offload_errors"):
                if s2.get(k, 0) != 0:
                    ok = False; notes.append(f"{k}={s2[k]}")
            # per-queue sums must equal the totals the driver keeps
            qrx = sum(x for k, x in s2.items() if re.match(r"rx_queue_\d+_packets", k))
            qtx = sum(x for k, x in s2.items() if re.match(r"tx_queue_\d+_packets", k))
            if qrx and abs(qrx - s2.get("rx_packets", 0)) > 2:
                notes.append(f"rx queue sum {qrx} vs rx_packets {s2.get('rx_packets')}")
            if qtx and abs(qtx - s2.get("tx_packets", 0)) > 2:
                notes.append(f"tx queue sum {qtx} vs tx_packets {s2.get('tx_packets')}")
            # hardware byte counter vs packet count sanity
            if s2.get("rx_packets", 0) and s2.get("rx_bytes", 0) < 60 * s2["rx_packets"] * 0.5:
                notes.append("rx_bytes implausibly small")
        v.add("ethtool-stats", ok, (", ".join(notes) or "consistent")
              + (f" rx={s2.get('rx_packets')} tx={s2.get('tx_packets')}" if s2 else " missing"))
    else:
        v.add("ethtool-stats", None, "not run")

    # ---- soak
    if has("soak"):
        m = re.search(r"\[soak\] (\d+) packets transmitted, (\d+) (?:packets )?received", guest)
        r = bulk_ok("soak-bulk")
        ok = m is not None and m.group(1) == m.group(2) and int(m.group(1)) > 0 and bool(r) and all(x[0] for x in r)
        v.add("soak", ok, (f"ping {m.group(2)}/{m.group(1)}" if m else "no soak ping")
              + f", {sum(1 for x in r if x[0])}/{len(r)} bulk rounds match")
    else:
        v.add("soak", None, "not run")

    # ---- unload / reload
    if has("reload"):
        ok = "[igc] rmmod ok" in guest and "[igc] insmod ok" in guest and "[igc] reload link up" in guest \
            and len(probe) >= 2
        if has("net"):
            p = ping("ping-reload")
            ok = ok and p is not None and p[0] == p[1]
        v.add("reload", ok, f"probes={len(probe)} " + ("ok" if ok else "missing rmmod/insmod/link/ping"))
    else:
        v.add("reload", None, "not run")

    # ---- model self-checks
    lint = [l for l in model.splitlines() if "HWLINT" in l]
    fail = [l for l in model.splitlines() if re.search(r"\bFAIL\b|failed:", l)]
    v.add("model-lint", not lint and not fail, "; ".join((lint + fail)[:5]) or
          next((l.strip() for l in model.splitlines() if "PASS " in l), "no lint"))
    return v


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rundir", nargs="?")
    ap.add_argument("--tests", default="link ethtool net bulk selftest stats soak reload")
    ap.add_argument("--json")
    ap.add_argument("--guest-log"); ap.add_argument("--dmesg"); ap.add_argument("--peer-log")
    ap.add_argument("--model-log"); ap.add_argument("--speed", type=int, default=2500); ap.add_argument("--bdf")
    ap.add_argument("--irq", choices=("msix", "msi", "intx"), default="msix")
    a = ap.parse_args()
    if a.rundir:
        serial = read(os.path.join(a.rundir, "serial.log"))
        guest, dmesg = serial, split_dmesg(serial)
        peer = read(os.path.join(a.rundir, "bulk_peer.log"))
        model = read(os.path.join(a.rundir, "model.log"))
        m = re.search(r"--link-speed[ =](\d+)", read(os.path.join(a.rundir, "cmdline.txt")))
        if m: a.speed = int(m.group(1))
    else:
        guest, dmesg = read(a.guest_log), read(a.dmesg)
        peer, model = read(a.peer_log or ""), read(a.model_log or "")
    v = judge(guest, dmesg, peer, model, set(a.tests.split()), a.speed, a.bdf, a.irq)
    for c in v.checks:
        print(f"{c['status']:4}  {c['check']:17} {c['detail']}")
    ok = not v.failed
    print(f"VERDICT: {'PASS' if ok else 'FAIL'} ({len(v.failed)} failed, "
          f"{sum(c['status'] == 'PASS' for c in v.checks)} passed, {sum(c['status'] == 'SKIP' for c in v.checks)} skipped)")
    if a.json:
        with open(a.json, "w") as f:
            json.dump({"pass": ok, "checks": v.checks}, f, indent=1)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
