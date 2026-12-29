#!/usr/bin/env python3
"""Strict verdict for a fakeucsi Linux oracle run (see run_oracle.sh).

Usage: oracle_verdict.py RUNDIR --kver V --ucsi-version 0x0120|0x0200
                         --tests "..." --qemu-rc N [--json FILE]

Compares what Linux's ucsi_acpi / typec stack exposed after each step of
oracle_guest.sh with the state the model was put into, and the commands the
model logged with what the user asked for.
"""
import argparse
import json
import os
import re
import sys

SPLAT = re.compile(r"WARNING:|BUG:|Oops|Call Trace|general protection|[Kk]ernel panic|hung_task|soft lockup|rcu.*stall|"
                   r"nobody cared|Disabling IRQ")
OURS = re.compile(r"ucsi|typec|USBC000|displayport|\bport\d|\bpd\d|ACPI|GPE|power_supply|PM:|irq", re.I)

TESTS = ("plug", "roles", "partner-reset", "dp", "reset", "faults", "replug", "unplug", "reload", "suspend")

MODEL_LOG = re.compile(r"\[fakeucsi\] (?:event (\d+) con=(\d+) ok=(\w+)|"
                       r"cmd 0x([0-9a-f]+) control=0x([0-9a-f]+) cci=0x([0-9a-f]+))")

DOCK_SOURCE = {"1": "5000mV 3000mA", "2": "9000mV 3000mA", "3": "15000mV 3000mA", "4": "20000mV 3250mA"}


def read(path):
    try:
        with open(path, errors="replace") as f:
            return f.read()
    except OSError:
        return ""


def chosen(value):
    """'[sink] source' -> 'sink' (typec and power_supply lists)."""
    m = re.search(r"\[([^\]]+)\]", value or "")
    return m[1] if m else value


def model_events(model):
    """[(event, connector, ok, [(cmd, control, cci), ...])]: each harness event
    with the commands the model completed before the next event."""
    events = []
    for ev, con, ok, cmd, control, cci in MODEL_LOG.findall(model):
        if ev:
            events.append((int(ev), int(con), ok == "True", []))
        elif events:
            events[-1][3].append((int(cmd, 16), int(control, 16), int(cci, 16)))
    return events


def notification_served(cmds, con):
    """The PPM reported a change on `con`; the OPM read its status without an
    error and then acknowledged the change."""
    status = False
    for cmd, control, cci in cmds:
        if cmd == 0x12 and control >> 16 & 0x7F == con and cci >> 1 & 0x7F == con:
            status = status or cci >> 30 == 2                 # COMMAND_COMPLETE, no ERROR
        elif cmd == 0x04 and control & 0x10000 and status:    # ACK_CC_CI, connector change
            return cci & 0x20000000 != 0                      # ACK_COMMAND
    return False


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rundir")
    ap.add_argument("--kver", required=True)
    ap.add_argument("--ucsi-version", type=lambda s: int(s, 0), required=True)
    ap.add_argument("--tests", required=True)
    ap.add_argument("--qemu-rc", type=int, required=True)
    ap.add_argument("--json")
    a = ap.parse_args()
    unknown = [t for t in a.tests.split() if t not in TESTS]
    if unknown or not a.tests.split():
        ap.error("unknown tests: %s" % " ".join(unknown) if unknown else "no tests")
    serial = read(os.path.join(a.rundir, "serial.log"))
    raw = read(os.path.join(a.rundir, "dmesg.raw"))
    model = read(os.path.join(a.rundir, "model.log"))
    tests = a.tests.split()
    v2 = a.ucsi_version >= 0x0200
    res = []

    def check(name, ok, detail):
        res.append({"name": name, "ok": bool(ok), "detail": detail})

    state, reqs = {}, {}
    for step, key, val in re.findall(r"^\[s\] (\S+) ([^=\s]+)=(.*)$", serial, re.M):
        state.setdefault(step, {})[key] = val.strip()
    for step, rc, ms in re.findall(r"^\[r\] (\S+) rc=(\d+) ms=(\d+)", serial, re.M):
        reqs[step] = (int(rc), int(ms))

    def expect(name, step, want, req=None, max_ms=None):
        """Every key of `want` after `step`; the request succeeded in time."""
        got, bad = state.get(step), []
        if got is None:
            check(name, False, "step %s missing" % step)
            return
        for key, val in want.items():
            have = chosen(got.get(key))
            if have != val:
                bad.append("%s=%s want %s" % (key, have, val))
        note = ""
        if req:
            if req not in reqs:
                bad.append("request %s missing" % req)
            else:
                rc, ms = reqs[req]
                note = "; request rc=%d %d ms" % (rc, ms)
                if rc != 0 or (max_ms and ms > max_ms):
                    bad.append("request rc=%d after %d ms" % (rc, ms))
        check(name, not bad, "; ".join(bad) or ", ".join("%s=%s" % kv for kv in want.items()) + note)

    # ---- the run itself
    check("qemu", a.qemu_rc == 0, "exit status %d%s" % (a.qemu_rc, " (timeout)" if a.qemu_rc == 124 else ""))
    m = re.search(r"^\[oracle\] start (\S+)", serial, re.M)
    check("kernel", m and m[1] == a.kver and "Linux version %s " % a.kver in raw,
          "guest runs %s" % (m[1] if m else "nothing"))
    bad = []
    for line in raw.splitlines():
        mm = re.match(r"<(\d+)>\[\s*[\d.]+\]\s?(.*)", line)
        level, text = (int(mm[1]) & 7, mm[2]) if mm else (6, line)
        if SPLAT.search(text) or (level <= 3 and OURS.search(text)):
            bad.append("<%d> %s" % (level, text))
    complete = "[probe] dmesg-end" in serial and "Linux version" in raw
    check("dmesg-strict", complete and not bad,
          " | ".join(bad[:8]) or ("%d lines" % len(raw.splitlines()) if complete else "incomplete dmesg"))
    check("end", state.get("end", {}).get("done") == "yes" and "insmod" not in reqs and "event" not in reqs,
          "guest script completed" if "end" in state else "guest script did not finish")

    # ---- probe
    idle = {"driver": "ucsi_acpi"}
    for p in ("port0", "port1"):
        idle.update({p + ".partner": "no", p + ".usb_typec_revision": "1.3", p + ".usb_power_delivery_revision": "3.0",
                     p + ".alt.svid": "ff01", p + ".psy.online": "0"})
    expect("probe", "idle", idle)

    # ---- partners
    charging = {"port0.psy.online": "1", "port0.psy.status": "Charging", "port0.psy.usb_type": "PD"}
    contract20 = dict(charging, **{"port0.psy.voltage_now": "20000000", "port0.psy.voltage_max": "20000000",
                                   "port0.psy.current_now": "3250000", "port0.psy.current_max": "3250000"})
    contract5 = dict(charging, **{"port0.partner": "yes", "port0.psy.voltage_now": "5000000"})
    dock = dict(contract20, **{
        "port0.partner": "yes", "port0.power_role": "sink", "port0.data_role": "host",
        "port0.power_operation_mode": "usb_power_delivery", "port0.partner.modes": "1",
        "port0.partner.alt.svid": "ff01", "port0.partner.alt.active": "yes", "port0.partner.alt.pin_assignment": "D",
        "port0.cable.type": "passive", "port0.cable.plug_type": "type-c"})
    if v2:
        dock["port0.orientation"] = "normal"
    for n, val in DOCK_SOURCE.items():
        dock["port0.partner.source.%s" % n] = val
        dock["port0.partner.sink.%s" % n] = val
    if "plug" in tests:
        expect("dock", "dock", dock)
        expect("monitor", "monitor", {
            "port1.partner": "yes", "port1.power_role": "source", "port1.data_role": "host",
            "port1.power_operation_mode": "usb_power_delivery", "port1.partner.source.1": "5000mV 1500mA",
            "port1.partner.sink.4": "20000mV 3250mA", "port1.partner.alt.active": "yes",
            "port1.partner.alt.pin_assignment": "D", "port1.cable.type": "active",
            "port1.psy.online": "0", "port1.psy.status": "Discharging", "port0.partner": "yes"})

    # ---- role swaps.  Linux waits for the connector change, 5 s at most.
    if "roles" in tests:
        expect("data-role-device", "dr-device", {"port0.data_role": "device", "port0.power_role": "sink"}, "dr-device", 3000)
        expect("data-role-host", "dr-host", {"port0.data_role": "host"}, "dr-host", 3000)
        expect("power-role-source", "pr-source", {"port0.power_role": "source", "port0.psy.online": "0",
                                                  "port0.psy.status": "Discharging", "port0.data_role": "host"}, "pr-source", 3000)
        expect("power-role-sink", "pr-sink", dict(contract20, **{"port0.power_role": "sink"}), "pr-sink", 3000)

    # ---- hard reset by the partner, detach, reattach
    if "partner-reset" in tests:
        expect("partner-before", "partner-before", dict(contract20, **{"port0.partner": "yes", "port0.power_role": "sink"}))
        expect("partner-reset", "partner-reset", dict(contract5, **{
            "port0.power_role": "sink", "port0.power_operation_mode": "usb_power_delivery",
            "port0.psy.current_now": "3000000"}))
        expect("partner-detach", "partner-detach", {
            "port0.partner": "no", "port0.power_operation_mode": "default", "port0.psy.online": "0",
            "port0.psy.voltage_now": "0", "port0.psy.current_now": "0"})
        expect("partner-reattach", "partner-reattach", dock)

        def port1(step):
            return {k: v for k, v in state.get(step, {}).items() if k.startswith("port1.")}
        before = port1("partner-before")
        diff = []
        for step in ("partner-reset", "partner-detach", "partner-reattach"):
            after = port1(step)
            diff += ["%s %s: %s -> %s" % (step, k, before.get(k), after.get(k))
                     for k in sorted(before.keys() | after.keys()) if before.get(k) != after.get(k)]
        check("partner-other", before.get("port1.partner") == "yes" and not diff,
              "; ".join(diff[:4]) or "connector 2: %d values unchanged, partner=%s" % (len(before), before.get("port1.partner")))

        events = model_events(model)
        at = [i for i, e in enumerate(events) if e[:2] == (5, 1)]
        run = events[at[0]:at[0] + 3] if len(at) == 1 else []
        check("partner-events", [e[:3] for e in run] == [(5, 1, True), (3, 1, True), (1, 1, True)],
              "model events (event, connector, ok): %s" % [e[:3] for e in run or events])
        served = [notification_served(e[3], 1) for e in run]
        check("partner-notify", served == [True] * 3,
              "status read, then change acknowledged, after reset/detach/reattach: %s" % served)

    # ---- DisplayPort: what the PPM was told
    if "dp" in tests:
        expect("dp-pin", "dp-pin-e", {"port0.partner.alt.pin_assignment": "E", "port0.partner.alt.active": "yes"}, "dp-pin-e")
        expect("dp-exit", "dp-exit", {"port0.partner.alt.active": "no"}, "dp-exit")
        expect("dp-enter", "dp-enter", {"port0.partner.alt.active": "yes"}, "dp-enter")
        cams = [(cam, pin) for cam, pin in re.findall(r"cmd 0x0f .* con1 \S+ \S+ mv=\d+ cam=(-?\d+) pin=0x(\w+)", model)]
        want = [("0", "08"), ("0", "10"), ("-1", "00"), ("0", "08")]
        have = iter(cams)
        check("dp-ppm", all(w in have for w in want), "PPM alternate mode/pins on connector 1: %s" % (cams or "none"))

    # ---- CONNECTOR_RESET
    if "reset" in tests:
        if v2:
            expect("data-reset", "data-reset", dict(contract20, **{"port0.partner": "yes"}), "data-reset")
        expect("hard-reset", "hard-reset", contract5, "hard-reset")

    # ---- faults
    if "faults" in tests:
        expect("overcurrent", "overcurrent", {"port0.psy.voltage_now": "0", "port0.partner": "yes"})
        rc = reqs.get("cmd-error", (0, 0))[0]
        check("cmd-error", rc != 0 and re.search(r"cmd 0x06 .* cci=0x4|cmd 0x06 .* cci=0xc", model),
              "injected error reached the user: rc=%d" % rc)
        resp = state.get("cmd-ok", {}).get("response", "")
        ok = reqs.get("cmd-ok", (1, 0))[0] == 0 and re.fullmatch(r"0x[0-9a-f]{32}", resp)
        check("cmd-recover", ok and int(resp, 16) >> 32 & 0xFF == 2, "GET_CAPABILITY after the error: %s" % resp)
        expect("oc-recover", "oc-recover", contract5, "oc-recover")

    if "replug" in tests:
        check("replug-injected", "replug con=1 after its status was read" in model, "partner returned between status and ACK")
        expect("replug", "replug", {"port0.partner": "yes", "port0.partner.modes": "1", "port0.psy.online": "1",
                                    "port0.psy.voltage_now": "20000000"})
    if "unplug" in tests:
        expect("unplug", "unplug", {"port1.partner": "no", "port1.power_operation_mode": "default",
                                    "port1.psy.online": "0", "port1.psy.voltage_now": "0", "port0.partner": "yes"})
    if "reload" in tests:
        check("rmmod", reqs.get("rmmod", (1, 0))[0] == 0 and state.get("rmmod", {}).get("ports") == "0",
              "ports left: %s" % state.get("rmmod", {}).get("ports"))
        expect("reload", "reload", {k: v for k, v in dock.items() if "alt." not in k}, "reinsmod")
    if "suspend" in tests:
        expect("suspend", "suspend", dict(contract20, **{"port0.partner": "yes", "port1.partner": "no"}), "suspend")
        expect("resume-event", "after-resume-unplug", {"port0.partner": "no", "port0.psy.online": "0"})

    # ---- the model's side
    sci = state.get("interrupts", {}).get("sci", "")
    check("interrupts", sci.isdigit() and int(sci) > 0, "ACPI SCI count %s" % sci)
    lint = [x for x in model.splitlines() if "HWLINT" in x]
    done = re.findall(r"\[fakeucsi\] (PASS|FAIL) (.*)", model)
    check("model", not lint and done and done[-1][0] == "PASS", " | ".join(lint[:4]) or (" ".join(done[-1]) if done else "no summary"))

    for r in res:
        print("%s %-17s %s" % ("PASS" if r["ok"] else "FAIL", r["name"], r["detail"]))
    ok = all(r["ok"] for r in res)
    print("VERDICT: %s (%d checks, %d failed)" % ("PASS" if ok else "FAIL", len(res), sum(not r["ok"] for r in res)))
    if a.json:
        with open(a.json, "w") as f:
            json.dump({"pass": ok, "checks": res}, f, indent=1)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
