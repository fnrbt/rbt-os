#!/usr/bin/env python3
"""Strict verdict for fakewifi Intel Linux runs and native Wi-Fi power tests.

Judges (1) the guest's [wifi] test markers, (2) the guest kernel log: any
WARNING/BUG/oops, and any iwlwifi/iwlmvm/cfg80211/mac80211/wpa line logged
at KERN_WARNING or worse (or known firmware-error/restart text at any level),
except the lines real AX211 hardware also prints (allow list below), and
(3) the model's own log (unmodelled commands, DMA faults, FAIL summary).
"""
import json, re, sys, argparse, pathlib

# Lines a real AX211 + linux-firmware prints at warning level or that look
# alarming but are normal on real hardware (from real-hardware dmesg).
ALLOW = [
    r"WFPM_UMAC_PD_NOTIFICATION: 0x20$",
    r"WFPM_LMAC2_PD_NOTIFICATION: 0x1f$",
    r"WFPM_AUTH_KEY_0: 0x90$",
    r"CNVI_SCU_SEQ_DATA_DW9: 0x0$",
    r"api flags index \d+ larger than supported by driver",
    r"TLV_FW_FSEQ_VERSION: FSEQ Version",
    r"RFIm is deactivated, reason = \d+",
    r"cfg80211: failed to load regulatory.db",
    r"Direct firmware load for regulatory.db failed",
    r"Direct firmware load for iwl-debug-yoyo.bin failed",
    r"iwlwifi .*: WRT: Invalid buffer destination",
    # rfkill test: Linux reports every kill-line edge at warning level
    r"RF_KILL bit toggled to (disable|enable) radio\.",
    r"reporting RF_KILL \(radio (disabled|enabled)\)",
    # MODPARAMS=swcrypto=1: iwlmvm (ops.c) refuses it at load and keeps HW crypto
    r"iwlmvm doesn't allow to disable HW crypto, check swcrypto module parameter",
    # APPEND=pci=nomsi: iwlwifi logs the refused MSI and falls back to INTx
    r"iwlwifi .*: pci_enable_msi failed - -22",
]
BAD_ANY = [r"Microcode SW error", r"FW error", r"firmware crashed", r"Start IWL Error Log Dump",
           r"Hardware error detected", r"HW error", r"restart", r"Failed to", r"timeout", r"Timeout",
           r"Error sending", r"Unhandled", r"WARNING:", r"BUG:", r"Call Trace", r"Oops",
           r"general protection", r"Invalid rxb", r"frame on invalid queue", r"Not valid error log pointer",
           r"Loaded ucode is not valid", r"SecBoot CPU", r"Couldn't prepare the card", r"HW not ready"]
SUBSYS = re.compile(r"iwlwifi|iwlmvm|cfg80211|mac80211|wlan|wlp|wlo|phy\d|ieee80211")

def drop_rfkill_warning(lines):
    """Remove Linux's own RF-kill WARN on split-firmware (8260/8265) devices.

    On these the RF-kill interrupt makes iwlmvm stop the device at once
    (iwl_mvm_set_hw_rfkill_state -> _iwl_trans_pcie_stop_device), and
    iwl_pcie_tx_stop clears every queue_used bit.  cfg80211 only then
    disconnects, and iwl_mvm_mac_itxq_xmit sends that deauth without checking
    for RF kill: WARN_ONCE "TX on unused queue" (Linux 7.0, any hardware).
    Only a complete trace of exactly that path, directly after the radio was
    reported disabled, is removed.
    """
    out, dropped, disabled, i = [], 0, False, 0
    while i < len(lines):
        if "reporting RF_KILL (radio " in lines[i]:
            disabled = "(radio disabled)" in lines[i]
        if disabled and "[ cut here ]" in lines[i]:
            end = next((j for j in range(i + 1, len(lines)) if "---[ end trace" in lines[j]), None)
            block = "\n".join(lines[i + 1:end]) if end else ""
            path = ["iwl_trans_pcie_tx+", "iwl_mvm_mac_itxq_xmit+", "ieee80211_send_deauth_disassoc+",
                    "cfg80211_rfkill_block_work+"]
            at = [block.rfind(p) for p in path]
            if (re.search(r"\] TX on unused queue \d+$", lines[i + 1]) and block.count("WARNING:") == 1
                    and block.count("[ cut here ]") == 0
                    and all(re.search(r"^<\d+>\[[ .\d]+\]  " + re.escape(p), block, re.M) for p in path[1:])
                    and block.find(path[0]) >= 0 and at[1:] == sorted(at[1:])):
                dropped, i = dropped + 1, end + 1
                continue
        out.append(lines[i])
        i += 1
    return out, dropped

def power_errors(w, model, mt=False, rfkill=True):
    """Check air-side transitions, not just the hosts' requested settings."""
    boot = [] if mt else [
        r"AX200 context v1 verified:" if "AX200 8086:2723" in model else r"PNVM verified:",
        r"device PS allowed=True",
    ]
    if not mt and "7265D 8086:095a" in model:
        # API 29 reloads both FH images without a paging section.
        boot = [r"7265D INIT DMA verified:", r"7265D RT DMA verified:",
                r"RT PHY DB verified", r"device PS allowed=True"]
    elif not mt and "INIT DMA verified:" in model:
        boot = [r"INIT DMA verified:", r"RT DMA verified:", r"RT paging verified:",
                r"RT PHY DB verified", r"device PS allowed=True"]
    cycle = [
        r"ap\[fsc-wpa2\]: .*4-way handshake complete",
        r"BSS_INFO 0 PS True" if mt else r"MAC PM mac=\d+ enabled=True .*keep=25 rx=100000 tx=100000",
        r"ap\[fsc-wpa2\]: PS aid=\d+ sleeping=True",
        r"ps: bss 0 awake \(TIM\)" if mt else r"TIM wake: mac \d+ aid \d+",
        r"ap\[fsc-wpa2\]: PS aid=\d+ sleeping=False buffered=[1-9]",
        r"ap\[fsc-wpa2\]: PS aid=\d+ sleeping=True",
    ]
    restart = [] if not rfkill else (
        [r"WF_RF_PIN_CTRL action 1 -> 0", r"WF_RF_PIN_CTRL action 1 -> 1"] if mt
        else [r"RF_KILL blocked=True", r"RF_KILL blocked=False"] + boot)
    events = boot + cycle + restart + cycle + [
        r"BSS_INFO 0 PS False" if mt else r"MAC PM mac=\d+ enabled=False",
        r"ap\[fsc-wpa2\]: PS aid=\d+ sleeping=False",
    ]
    lines = iter(model.splitlines())
    for event in events:
        if not any(re.search(event, line) for line in lines):
            yield f"missing or out of order in power trace: {event}"
            break
    peer = w / "peer.log"
    if not peer.exists() or peer.read_text().splitlines().count("D echoed 21435346") != 2:
        yield "expected two successful delayed peer echoes"

def cold_boot_errors(model):
    # The blocked probe can fetch NVM but must not start the runtime radio.
    phases = re.findall(r"(?:INIT|RT) DMA verified:|RF_KILL blocked=False", model)
    expected = ["INIT DMA verified:", "RF_KILL blocked=False", "INIT DMA verified:", "RT DMA verified:"]
    if phases[:4] != expected:
        yield f"expected INIT, unblock, INIT and runtime, got {phases}"

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("workdir")
    ap.add_argument("--tests", default="probe up scan")
    ap.add_argument("--firmware", help="Expected iwlwifi ucode filename")
    ap.add_argument("--json")
    ap.add_argument("--native-power", action="store_true", help="check a multi.sh Wi-Fi power run")
    ap.add_argument("--chip", choices=("iwl", "mt7922"), default="iwl")
    ap.add_argument("--scenario", choices=("rfkill", "cold-rfkill", "outage", "roam"), default="rfkill")
    a = ap.parse_args()
    w = pathlib.Path(a.workdir)
    if a.native_power:
        model = (w / "os" / a.chip / "model.log").read_text(errors="replace")
        serial = (w / "os/serial.log").read_text(errors="replace")
        mt = a.chip == "mt7922"
        cold = a.scenario == "cold-rfkill"
        rfkill = a.scenario == "rfkill"
        fails = list(cold_boot_errors(model) if cold else power_errors(w, model, mt, rfkill))
        if cold:
            if not re.search(r"\[WIFITEST\] status state 6 bssid 00:00:00:00:00:00.*?\[ctl\] rfkill off", serial, re.S):
                fails.append("station did not register blocked before switch release")
            if "[WIFITEST] disconnected" not in serial:
                fails.append("station did not disconnect after recovery")
        elif not rfkill:
            stations = re.findall(r"\[wlan\] connected to ([0-9a-f:]+)", serial.lower())
            if stations != ["02:f5:c0:00:00:02", "02:f5:c0:00:01:02"]:
                fails.append(f"expected automatic alternate BSSID recovery, got {stations}")
            if a.scenario == "roam":
                if " roams 1" not in serial or "[WIFITEST] event disconnected" in serial:
                    fails.append("handoff dropped carrier or did not count as a roam")
            elif not re.search(r"\[WIFITEST\] status state [01] bssid 00:00:00:00:00:00", serial):
                fails.append("station did not report loss while the ESS was unavailable")
        elif "[WIFITEST] status state 6 bssid 00:00:00:00:00:00" not in serial:
            fails.append("blocked station still associated or not reporting RF kill")
        if mt:
            if "[MT7922] ERROR:" in serial:
                fails.append("MT7922 driver error")
        elif serial.count("[IWL] ALIVE") - serial.count("[IWL] ALIVE split INIT") != (2 if rfkill else 1) or "[IWL] ERROR:" in serial:
            fails.append("unexpected firmware restart count or driver error")
        leases = 1 if cold or a.scenario == "roam" else 2
        if serial.count("[WIFITEST] dhcp ip ") != leases or serial.count("[WIFITEST] tcp echo") != (1 if cold else 2):
            fails.append("unexpected lease or TCP echo count")
        for error in fails:
            print("FAIL:", error)
        if not fails:
            print("PASS: blocked probe, radio release, traffic and disconnect" if cold else
                  "PASS: dynamic PS, TIM downlink, automatic recovery and PS restore")
        return int(bool(fails))
    serial = (w / "serial.log").read_text(errors="replace") if (w / "serial.log").exists() else ""
    model = (w / "model.log").read_text(errors="replace") if (w / "model.log").exists() else ""
    fails, notes = [], []
    if "power" in a.tests.split():
        fails.extend(power_errors(w, model))
    if "cold-rfkill" in a.tests.split():
        fails.extend(cold_boot_errors(model))
    marks = {}
    for m in re.finditer(r"^\[wifi\] (\S+) (PASS|FAIL)(.*)$", serial, re.M):
        marks[m.group(1)] = (m.group(2), m.group(3).strip())
    # connect tests (open/wpa2/wpa3) report sub-steps as <test>-<step>
    steps = {"open": ["assoc", "dhcp", "ping", "tcp-rx", "tcp-tx"]}
    for k in ("wpa2", "wpa3"): steps[k] = steps["open"]
    steps["h2e"] = steps["open"] + ["pwe"]
    for t in a.tests.split():
        names = [t] if t not in steps or t in marks else [f"{t}-{s}" for s in steps[t]]
        for n in names:
            st = marks.get(n)
            if st is None: fails.append(f"test {n}: no result")
            elif st[0] != "PASS": fails.append(f"test {n}: FAIL {st[1]}")
            else: notes.append(f"test {n}: PASS {st[1]}")
    dm = re.search(r"\[probe\] dmesg-begin\n(.*?)\[probe\] dmesg-end", serial, re.S)
    if not dm: fails.append("no guest dmesg (guest did not finish)")
    lines = dm.group(1).splitlines() if dm else []
    if a.firmware in ("iwlwifi-8000C-36.ucode", "iwlwifi-8265-36.ucode"):
        lines, dropped = drop_rfkill_warning(lines)
        if dropped: notes.append(f"known Linux bug, not judged: {dropped} RF-kill 'TX on unused queue' WARN")
    bad = []
    for ln in lines:
        m = re.match(r"<(\d+)>(.*)", ln.strip())
        lvl, txt = (int(m.group(1)) & 7, m.group(2)) if m else (6, ln)
        txt = re.sub(r"^\[\s*\d+\.\d+\]\s*", "", txt)
        if any(re.search(p, txt) for p in ALLOW): continue
        generic = re.search(r"WARNING:|BUG:|Call Trace|Oops|general protection", txt)
        ours = SUBSYS.search(txt)
        if generic or (ours and (lvl <= 4 or any(re.search(p, txt) for p in BAD_ANY))):
            bad.append(f"<{lvl}>{txt}")
    for b in bad[:40]: fails.append("dmesg: " + b)
    if len(bad) > 40: fails.append(f"dmesg: ... {len(bad) - 40} more")
    for ln in model.splitlines():
        if re.search(r"FAIL |unmodelled|failed|DMA (read|write)", ln):
            fails.append("model: " + ln.strip()[:300])
    if a.firmware:
        image = a.firmware.removeprefix("iwlwifi-")
        if not any("loaded firmware version" in l and image in l for l in lines):
            fails.append(f"iwlwifi did not report loading {image}")
        if image == "cc-a0-77.ucode":
            if "AX200 context v1 verified:" not in model:
                fails.append("model did not verify the AX200 DRAM image")
            if re.search(r"^\[scan\]\s+freq: (?:59[5-9]|6\d\d|71[0-2])\d", serial, re.M):
                fails.append("AX200 reported a 6 GHz channel")
        elif image == "7265D-29.ucode":
            if "INIT DMA verified:" not in model:
                fails.append("model did not verify the split INIT upload")
            if set(a.tests.split()) - {"probe"}:
                for marker in ("RT DMA verified:", "RT PHY DB verified"):
                    if marker not in model:
                        fails.append(f"split firmware: missing {marker}")
            if re.search(r"^\[scan\]\s+freq: (?:59[5-9]|6\d\d|71[0-2])\d", serial, re.M):
                fails.append("AC 7265D reported a 6 GHz channel")
        elif image in ("8000C-36.ucode", "8265-36.ucode"):
            if "INIT DMA verified:" not in model:
                fails.append("model did not verify the split INIT upload")
            if set(a.tests.split()) - {"probe"}:
                for marker in ("RT DMA verified:", "RT paging verified:", "RT PHY DB verified"):
                    if marker not in model:
                        fails.append(f"split firmware: missing {marker}")
            if re.search(r"^\[scan\]\s+freq: (?:59[5-9]|6\d\d|71[0-2])\d", serial, re.M):
                fails.append("AC 826x reported a 6 GHz channel")
        elif "PNVM verified:" not in model:
            fails.append("model did not verify PNVM payloads")
    info = [l for l in lines if "iwlwifi" in l][:30]
    verdict = "PASS" if not fails else "FAIL"
    print(f"VERDICT: {verdict}")
    for n in notes: print("  ok   " + n)
    for f in fails[:80]: print("  FAIL " + f)
    print("iwlwifi log:")
    for l in info: print("   " + l)
    if a.json:
        pathlib.Path(a.json).write_text(json.dumps({"verdict": verdict, "fails": fails, "notes": notes}, indent=1))
    return 0 if verdict == "PASS" else 1

sys.exit(main())
