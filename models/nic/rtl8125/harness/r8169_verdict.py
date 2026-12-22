#!/usr/bin/env python3
"""Strict Linux-r8169 verdict for the fakenic RTL8125B and RTL8168H models.

Usage: r8169_verdict.py RUNDIR [--tests "..."] [--irq msix|msi|intx] [--machine pc|q35] [--json FILE]
       r8169_verdict.py --guest-log F --dmesg F [--peer-log F] [--model-log F] [--bdf B] ...

RUNDIR (from run_r8125.sh) holds serial.log (guest lines + raw dmesg between
"[probe] dmesg-begin/-end"), bulk_peer.log, hostctl.log and model.log.
Each check is PASS / FAIL / SKIP (test not requested).  Any FAIL -> exit 1.
"""
import argparse, json, os, re, sys

FW_VERSION = "rtl8125b-2_0.0.2 07/13/20"   # version string inside rtl_nic/rtl8125b-2.fw

R8169_BAD = [
    (r"unable to load firmware|invalid firmware|fw_format_ok|firmware.*(fail|invalid)", "firmware"),
    (r"rtl_\w+_cond == \d+ \(loop", "hw-poll-timeout"),
    (r"NETDEV WATCHDOG|transmit queue \d+ timed out|ASSERT_RTNL", "tx-watchdog"),
    (r"rtl_reset_work|PCI error|pci_status|link status changed to|Rx ERROR|Tx ERROR|SYSErr", "hw-error"),
    (r"Generic PHY|no dedicated PHY driver|PHY driver not loaded|mdio.*(fail|error)", "phy"),
    (r"unknown chip XID|unknown MAC|Invalid ether addr|using random MAC", "mac"),
    (r"Unable to|unable to|Failed to|failed|Error|error|Timeout|timeout|timed out", "r8169-error"),
    (r"AER: .*(error|Error)|DMAR: \[DMA (Read|Write)|DMAR: .*[Ff]ault|IOMMU fault|PCIe Bus Error", "pcie-error"),
]
KERNEL_BAD = [
    (r"WARNING:|BUG:|Oops|Call Trace|general protection|kernel panic|hung_task|soft lockup|rcu.*stall", "kernel-splat"),
    (r"irq \d+: nobody cared|Disabling IRQ", "irq-storm"),
]
# Lines a real RTL8125B also produces in these VMs.
ADVISORY = [
    # pc (conventional PCI root bus): config space above 0x100 not reachable,
    # r8169 uses the chip's CSI window for 0x70c instead (rtl_csi_mod).
    r"No native access to PCI extended config space, falling back to CSI",
]
LINK_UP = r"Link is Up - ([\d.]+)(G|M)bps/(Full|Half)"


def read(p):
    try:
        with open(p, "rb") as f:
            return f.read().decode("utf-8", "replace")
    except OSError:
        return ""


def split_dmesg(serial):
    m = re.search(r"\[probe\] dmesg-begin\r?\n(.*?)\[probe\] dmesg-en", serial, re.S)
    return m.group(1) if m else ""


def dmesg_lines(text):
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


def mbps(m):
    v = float(m[0]) * (1000 if m[1] == "G" else 1)
    return int(v)


def judge(guest, dmesg, peer, model, hostctl, tests, speed, irq, machine, bdf=None, lp_eee=True, chip="8125b"):
    v = V()
    gigabit = chip == "8168h"
    name, xid, phy_name = (("RTL8168h/8111h", "541", "Generic FE-GE Realtek PHY") if gigabit
                           else ("RTL8125B", "641", "Realtek Internal NBASE-T PHY"))
    if gigabit:
        speed = min(speed, 1000)
    has = lambda t: t in tests
    lines = dmesg_lines(dmesg)
    dev_rx = re.escape(bdf) if bdf else r"0000:00:0[37]\.0"
    is_ours = lambda msg: re.search(r"\br8169\b|r8169-|RTL81(25|68)|NBASE-T|FE-GE Realtek|rtl_nic|eth\d|enp\d|" + dev_rx, msg)
    standalone = bdf is None
    expect_down = has("role") or has("forced") or has("flap") or has("rpm") or has("suspend") or has("reload")

    # ---- probe
    probe = [m for _, m in lines if re.search(rf"r8169 \S+ (eth\d+|enp\S+): {name}, [0-9a-f:]{{17}}, XID {xid}, IRQ \d+", m)]
    bound = re.search(r"\[r8125\] iface (\S+) pci (\S+) driver=r8169", guest)
    expected = {"8168h": "8168", "8125b": "8125", "e3000": "3000"}[chip]
    identity = re.search(r"\[r8125\] pci-id 0x10ec:0x([0-9a-f]{4}) revision=0x([0-9a-f]{2})", guest)
    v.add("pci-id", bool(identity and identity[1] == expected and (chip != "e3000" or identity[2] == "06")),
          f"want 10ec:{expected}, " + (identity[0] if identity else "no guest PCI identity"))
    phy = [m for _, m in lines if re.search(rf"PHY \[\S+\] driver \[{phy_name}\]|{phy_name}.*attached PHY driver", m)]
    v.add("probe", bool(probe) and bool(bound) and bool(phy),
          (probe[0] if probe else f"no '{name}, .. XID {xid}' line") + ("" if bound else "; not bound to r8169")
          + (f"; {phy_name}" if phy else f"; {phy_name} not attached"))

    # ---- strict dmesg
    problems, advisories = [], []
    seen_up = False
    for lvl, msg in lines:
        # phylib reports the initial state on open: "Link is Down" while the
        # first autonegotiation runs.  Only a drop after a link-up is a flap.
        seen_up = seen_up or bool(is_ours(msg) and re.search(LINK_UP, msg))
        if any(re.search(a, msg) for a in ADVISORY):
            if machine == "pc":
                advisories.append(msg)
                continue
            problems.append(f"csi-fallback-on-{machine}: {msg}")
            continue
        if (expect_down or not seen_up) and is_ours(msg) and re.search(r"Link is Down", msg):
            continue
        cat = None
        for rx, c in KERNEL_BAD:
            if re.search(rx, msg) and (standalone or is_ours(msg)):
                cat = c
                break
        if cat is None and is_ours(msg):
            for rx, c in R8169_BAD:
                if re.search(rx, msg):
                    cat = c
                    break
            if cat is None and re.search(r"Link is Down", msg):
                cat = "link-flap"
            if cat is None and lvl is not None and lvl <= 4:
                cat = "r8169-warn-level"
        if cat:
            problems.append(f"{cat}: {msg}")
    if not lines:
        problems.append("no dmesg captured (guest did not finish)")
    v.add("dmesg-strict", not problems, "; ".join(problems[:8]) or f"clean ({len(advisories)} advisory)")

    # ---- interrupt mode actually used
    irqs = re.findall(r"\[irq\]\s+\d+:.*?(PCI-MSIX|PCI-MSI|IO-APIC|PCI-MSI-\S+)\S*\s.*", guest)
    kinds = set()
    for l in re.findall(r"\[irq\](.*)", guest):
        if "MSIX" in l or "MSI-X" in l: kinds.add("msix")
        elif "MSI" in l: kinds.add("msi")
        elif "IO-APIC" in l or "XT-PIC" in l: kinds.add("intx")
    v.add("irq-mode", irq in kinds and len(kinds) == 1, f"want {irq}, /proc/interrupts shows {sorted(kinds) or 'nothing'}")

    # ---- PHY firmware
    fw = re.search(r"\[ethtool-i\] firmware-version: (.*)", guest)
    mp = re.search(r"phy_patched=(\w+) phy_patch_ver=0x([0-9a-f]+) mac_mcu_words=(\d+)", model)
    version = "rtl8168h-2_0.0.2 02/26/15" if gigabit else FW_VERSION
    ok = bool(fw and fw.group(1).strip() == version and mp and mp.group(1).lower() == "true"
              and int(mp.group(3)) > 0)
    v.add("firmware", ok if has("ethtool") else None,
          f"ethtool fw={fw and fw.group(1).strip()!r}; model "
          + (f"phy patched={mp.group(1)} ver=0x{mp.group(2)} mac_mcu_words={mp.group(3)}" if mp else "no summary"))

    # ---- link
    ups = re.findall(LINK_UP, dmesg)
    m = re.search(r"\[r8125\] link operstate=(\S+) speed=(\S+) duplex=(\S+)", guest)
    ok = m is not None and m.group(1) == "up" and m.group(2) == str(speed) and m.group(3) == "full" \
        and bool(ups) and mbps(ups[0]) == speed and ups[0][2] == "Full"
    carrier = re.search(r"\[r8125\] carrier up after (\d+)00ms", guest)
    v.add("link", ok if has("link") else None,
          (m.group(0)[8:] if m else "no link line") + f"; dmesg {ups[:1]}"
          + (f"; carrier {int(carrier.group(1)) / 10:.1f}s" if carrier else ""))

    # ---- ethtool
    if has("ethtool"):
        sp = re.search(r"\[ethtool\]\s+Speed: (\S+)", guest)
        det = re.search(r"\[ethtool\]\s+Link detected: (\S+)", guest)
        drv = re.search(r"\[ethtool-i\] driver: (\S+)", guest)
        supported = re.search(r"\[ethtool\]\s+Supported link modes:(.*?)\[ethtool\]\s+Supported pause", guest, re.S)
        modes = " ".join(re.findall(r"\d+baseT/Full", supported.group(1))) if supported else ""
        adv = "1000baseT/Full" in modes and ("2500baseT/Full" in modes) != gigabit
        feats = dict(re.findall(r"\[ethtool-k\] (\S+): (on|off)", guest))
        fk = {k: feats.get(k) for k in ("rx-checksumming", "tx-checksumming", "tcp-segmentation-offload",
                                        "rx-vlan-offload", "tx-vlan-offload")}
        ok = bool(sp and sp.group(1) == f"{speed}Mb/s" and det and det.group(1) == "yes" and drv
                  and drv.group(1) == "r8169") and adv
        v.add("ethtool", ok, f"speed={sp and sp.group(1)} link={det and det.group(1)} modes={modes} {fk}")

        # ethtool wraps each additional speed onto its own tagged line.
        eee = " ".join(s.strip() for s in re.findall(r"\[ethtool-eee\] (.*)", guest))
        status = re.search(r"EEE status: enabled - (active|inactive)\b", eee)
        partner = re.search(r"Link partner advertised EEE link modes:\s*(.*)", eee)
        modes = [f"{s}baseT/Full" for s in (100, 1000, 2500) if lp_eee and s <= speed]
        want = "active" if modes else "inactive"
        expected = " ".join(modes) or "Not reported"
        actual = " ".join(partner.group(1).split()) if partner else "missing"
        ok = bool(status and status.group(1) == want and actual == expected)
        if gigabit:
            # v7.0 Generic FE-GE Realtek PHY clears AN_EEE_ADV on this
            # revision, unlike the internal NBASE-T driver.
            v.add("eee", "EEE status: not supported" in eee and not partner, eee)
        else:
            v.add("eee", ok, f"status={status and status.group(1)} partner={actual}; want {want}, {expected}")
    else:
        v.add("ethtool", None, "not run")
        v.add("eee", None, "not run")

    def ping(tag):
        m = re.search(r"\[" + tag + r"\] (\d+) packets transmitted, (\d+) (?:packets )?received", guest)
        return (int(m.group(1)), int(m.group(2))) if m else None

    def ping_ok(tag):
        r = ping(tag)
        return r is not None and r[0] > 0 and r[0] == r[1]

    # ---- DHCP + ping
    if has("dhcp") and has("net"):
        m = re.search(r"\[dhcp\] lease ip=(\S+) mask=(\S*) router=(\S*)", guest)
        net = re.search(r"\[addr\].*inet (\d+\.\d+\.\d+)\.", guest)
        pfx = net.group(1) if net else "10.0.2"
        v.add("dhcp", bool(m and m.group(1) == pfx + ".15" and m.group(3).startswith(pfx + ".2")),
              m.group(0)[7:] if m else "no lease")
    else:
        v.add("dhcp", None, "not run")
    if has("net"):
        res = {t: ping(t) for t in ("ping", "ping-big")}
        ok = all(r is not None and r[0] > 0 and r[0] == r[1] for r in res.values())
        v.add("ping", ok, ", ".join(f"{t} {r[1]}/{r[0]}" if r else f"{t} missing" for t, r in res.items()))
    else:
        v.add("ping", None, "not run")

    # ---- bulk TCP
    conns = re.findall(r"conn \d+ len (\d+) recv_sha (\w+) sent_sha (\w+)", peer)
    by_recv = {r: (int(l), s) for l, r, s in conns}

    def bulk_ok(tag):
        res = []
        for m in re.finditer(r"\[r8125\] " + tag + r" out_sha (\w+) in_sha (\w+) bytes (\d+) got (\d+) guest_s (\S+)", guest):
            out, inn, n, got, gs = m.groups()
            p = by_recv.get(out)
            res.append((p is not None and p[1] == inn and int(got) == int(n), int(n), gs))
        return res

    def bulk_check(name, tag, test):
        if not has(test):
            v.add(name, None, "not run"); return
        r = bulk_ok(tag)
        ok = bool(r) and all(x[0] for x in r)
        v.add(name, ok, "no result" if not r else ", ".join(
            f"{x[1] / 1048576:g}MiB each way {'match' if x[0] else 'MISMATCH'} (guest {x[2]}s)" for x in r))
    bulk_check("tcp-bulk", "bulk", "bulk")
    if has("offload"):
        r = bulk_ok("bulk-nooffload")
        vlan = "[r8125] vlan5 up" in guest
        ok = bool(r) and all(x[0] for x in r) and vlan and ping_ok("ping-offload")
        v.add("offload-toggle", ok, f"sw-path bulk {'match' if r and r[0][0] else 'missing/mismatch'}, vlan={vlan}, ping={ping('ping-offload')}")
    else:
        v.add("offload-toggle", None, "not run")

    if has("role"):
        notes = []
        for role in ("forced-master", "forced-slave", "preferred-master", "preferred-slave"):
            fields = dict(re.findall(rf"\[role-{role}\] ([^:\r\n]+): ([^\r\n]+)", guest))
            expected = role.split("-")[1] if speed >= 1000 else None
            if (fields.get("master-slave cfg") != role.replace("-", " ")
                    or fields.get("master-slave status") != expected
                    or fields.get("Speed") != f"{speed}Mb/s" or fields.get("Link detected") != "yes"):
                notes.append(f"{role}: {fields}")
        v.add("master-slave", not notes, "; ".join(notes) or f"forced and preferred roles at {speed}Mb/s")
    else:
        v.add("master-slave", None, "not run")

    if has("forced"):
        rate = min(speed, 100)
        notes = []
        for mode in ("half", "full", "restored"):
            fields = dict(re.findall(rf"\[forced-{mode}\] ([^:\r\n]+): ([^\r\n]+)", guest))
            restored = mode == "restored"
            expected = {"Speed": f"{speed if restored else rate}Mb/s", "Link detected": "yes",
                        "Duplex": "Half" if mode == "half" else "Full", "Auto-negotiation": "on" if restored else "off"}
            if not restored:
                # PHYstatus: speed, link and duplex, without negotiated pause.
                status = (0x08 if rate == 100 else 0x04) | 0x02 | (mode == "full")
                expected["PHYstatus"] = f"{status:04x}"
            if fields != expected:
                notes.append(f"{mode}: {fields}, want {expected}")
        v.add("forced-duplex", not notes, "; ".join(notes) or f"{rate}Mb/s half/full, restored {speed}Mb/s")
    else:
        v.add("forced-duplex", None, "not run")

    # ---- link flaps
    if has("flap"):
        notes = []
        ok = "[r8125] autoneg restart" in guest and ping_ok("ping-anrestart")
        if not ok: notes.append("autoneg restart")
        flaps = len(re.findall(r"\[r8125\] flap \d+ up", guest))
        if flaps != 3: notes.append(f"{flaps}/3 cable flaps relinked"); ok = False
        if not ping_ok("ping-flap"): notes.append(f"ping-flap {ping('ping-flap')}"); ok = False
        fa = re.search(r"\[r8125\] forced-adv (speed=\d+|no carrier)\r?$", guest, re.M)
        ra = re.search(r"\[r8125\] readv speed=(\d+)", guest)
        want = "speed=1000" if speed >= 1000 else "no carrier"
        if not (fa and fa.group(1) == want): notes.append(f"adv-1000 {fa and fa.group(1)}, want {want}"); ok = False
        if not (ra and ra.group(1) == str(speed)): notes.append(f"readv speed={ra and ra.group(1)}"); ok = False
        if not ping_ok("ping-readv"): notes.append("ping-readv"); ok = False
        downs = len(re.findall(r"Link is Down", dmesg))
        v.add("link-flap", ok, (", ".join(notes) or "anrestart+3 cable pulls+re-advertise ok") + f"; {downs} 'Link is Down'")
    else:
        v.add("link-flap", None, "not run")

    # ---- runtime PM
    if has("rpm"):
        idle = re.search(r"\[r8125\] rpm idle (\d+)s status=(\S+) d=(\S+)", guest)
        wake = re.search(r"\[r8125\] rpm wake (\d+)00ms status=(\S+) d=(\S+)", guest)
        pme = re.search(r"pme=(\d+)", model)
        ok = bool(idle and idle.group(2) == "suspended" and idle.group(3) == "D3hot"
                  and wake and wake.group(2) == "active" and wake.group(3) == "D0") and ping_ok("ping-rpm")
        v.add("runtime-pm", ok, f"idle={idle and idle.groups()} wake={wake and wake.groups()} ping={ping('ping-rpm')} model_pme={pme and pme.group(1)}")
    else:
        v.add("runtime-pm", None, "not run")

    # ---- system suspend (s2idle)
    if has("suspend"):
        rs = re.search(r"\[r8125\] resumed d=(\S+)", guest)
        entry = re.search(r"PM: suspend entry \(s2idle\)", dmesg) is not None
        ok = bool(rs and rs.group(1) == "D0") and ping_ok("ping-resume") and entry and \
            re.search(r"PM: suspend exit", dmesg) is not None and \
            not re.search(r"\[r8125\] FAIL s2idle", guest)
        if has("bulk"):
            r = bulk_ok("bulk-resume")
            ok = ok and bool(r) and all(x[0] for x in r)
        # WoL armed through the sleep: the chip must have gone D3hot and raised
        # PME on the cable pulse (one PME more than runtime PM accounts for)
        wol = ""
        if re.search(r"\[r8125\] suspend s2idle wake=wol", guest):
            pmes = len(re.findall(r"PME: link up \(WAKE_PHY\)", model))
            d3 = len(re.findall(r"D0 -> D3hot", model))
            need = 1 + (1 if has("rpm") else 0)
            wol_ok = pmes >= need and d3 >= need
            ok = ok and wol_ok
            wol = f" wol-pme={pmes}/{need} d3hot={d3}"
        tw = re.search(r"\[r8125\] resume traffic after (\d+)s", guest)
        v.add("suspend-resume", ok, f"resumed={rs and rs.group(1)} traffic={tw and tw.group(1)}s ping={ping('ping-resume')} pm-entry={entry} "
              f"pm-exit={bool(re.search(r'PM: suspend exit', dmesg))}{wol}")
    else:
        v.add("suspend-resume", None, "not run")

    # ---- statistics
    def stats(tag):
        return {k: int(x) for k, x in re.findall(r"\[" + tag + r"\]\s+(\S+): (\d+)", guest)}
    if has("stats"):
        s1, s2 = stats("stats1"), stats("stats2")
        notes = []
        ok = bool(s1) and bool(s2)
        if ok:
            for k in ("rx_packets", "tx_packets", "unicast", "broadcast"):
                if s2.get(k, 0) <= 0:
                    ok = False; notes.append(f"{k}=0")
            for k in ("tx_errors", "rx_errors", "align_errors", "tx_aborted", "tx_underrun",
                      "tx_single_collisions", "tx_multi_collisions"):
                if s2.get(k, 0) != 0:
                    ok = False; notes.append(f"{k}={s2[k]}")
        v.add("ethtool-stats", ok, (", ".join(notes) or "consistent")
              + (f" rx={s2.get('rx_packets')} tx={s2.get('tx_packets')} missed={s2.get('rx_missed')}" if s2 else " missing"))
    else:
        v.add("ethtool-stats", None, "not run")

    if has("soak"):
        m = re.search(r"\[soak\] (\d+) packets transmitted, (\d+) (?:packets )?received", guest)
        r = bulk_ok("soak-bulk")
        ok = m is not None and m.group(1) == m.group(2) and int(m.group(1)) > 0 and bool(r) and all(x[0] for x in r)
        v.add("soak", ok, (f"ping {m.group(2)}/{m.group(1)}" if m else "no soak ping")
              + f", {sum(1 for x in r if x[0])}/{len(r)} bulk rounds match")
    else:
        v.add("soak", None, "not run")

    if has("reload"):
        ok = "[r8125] rmmod ok" in guest and "[r8125] insmod ok" in guest and "[r8125] reload link up" in guest \
            and len(probe) >= 2
        if has("net"):
            ok = ok and ping_ok("ping-reload")
        v.add("reload", ok, f"probes={len(probe)} " + ("ok" if ok else "missing rmmod/insmod/link/ping"))
    else:
        v.add("reload", None, "not run")

    lint = [l for l in model.splitlines() if "HWLINT" in l]
    fail = [l for l in model.splitlines() if re.search(r"\bFAIL\b|failed:", l)]
    v.add("model-lint", not lint and not fail, "; ".join((lint + fail)[:5]) or
          next((l.strip() for l in model.splitlines() if "PASS " in l), "no lint"))
    return v


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rundir", nargs="?")
    ap.add_argument("--tests", default="probe link ethtool net dhcp bulk offload role forced flap rpm suspend stats reload")
    ap.add_argument("--chip", choices=("8125b", "e3000", "8168h"), default="8125b")
    ap.add_argument("--irq", default="msix")
    ap.add_argument("--machine", default="pc")
    ap.add_argument("--json")
    ap.add_argument("--guest-log"); ap.add_argument("--dmesg"); ap.add_argument("--peer-log")
    ap.add_argument("--model-log"); ap.add_argument("--speed", type=int, default=2500); ap.add_argument("--bdf")
    ap.add_argument("--lp-no-eee", action="store_true")
    a = ap.parse_args()
    hostctl = ""
    if a.rundir:
        serial = read(os.path.join(a.rundir, "serial.log"))
        guest, dmesg = serial, split_dmesg(serial)
        peer = read(os.path.join(a.rundir, "bulk_peer.log"))
        model = read(os.path.join(a.rundir, "model.log"))
        hostctl = read(os.path.join(a.rundir, "hostctl.log"))
        # run_r8125.sh records the device args with bash printf %q.
        cmd = read(os.path.join(a.rundir, "cmdline.txt")).replace(r"\ ", " ")
        speeds = re.findall(r"--link-speed[ =]+(\d+)", cmd)
        if speeds: a.speed = int(speeds[-1])
        if "--lp-no-eee" in cmd.split(): a.lp_no_eee = True
    else:
        guest, dmesg = read(a.guest_log), read(a.dmesg)
        peer, model = read(a.peer_log or ""), read(a.model_log or "")
    v = judge(guest, dmesg, peer, model, hostctl, set(a.tests.split()), a.speed, a.irq, a.machine, a.bdf, not a.lp_no_eee, a.chip)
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
