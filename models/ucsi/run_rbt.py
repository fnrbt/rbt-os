#!/usr/bin/env python3
"""Strict RBT test of the UCSI PPM model under KVM, the peer of run_oracle.sh.
Runs on vst only, holding the lock run_oracle.sh takes:

  flock -w 180 "${VST_LOCK:-/tmp/vst-qemu.lock}" env QEMU_BIN=... OS_EFI=... \\
      MODEL_SO=... OVMF_CODE=... python3 models/ucsi/run_rbt.py --workdir DIR

DIR must not exist.  It receives cmdline.txt, serial.log, model.log, monitor.log,
qemu-stderr.log, verdict.txt and verdict.json.
--ec-linux PHASE adds the EC model (FAKEEC_SO=...) running ec/charge.ecs during the
UCSI steps, and compares its power reports with PHASE/ec of a Linux ec:charge run
(only read); the EC files and reports are in DIR/ec.
Exit status: 0 PASS, 1 FAIL, 2 usage, 3 setup.
"""
import argparse
import json
import os
import re
import shlex
import shutil
import signal
import socket
import subprocess
import sys
import time
from pathlib import Path

from oracle_verdict import MODEL_LOG, SPLAT, model_events, notification_served, read

HERE = Path(__file__).resolve().parent
GPE, MAILBOX, PPM, PORT = 24, "0x3ff00000", "0xfed50000", 0xEF4
BOOT_S, EVENT_S, POWEROFF_S = 26, 5, 8
EC_HARNESS, EC_GPE, EC_S = HERE.parent / "hid/harness", 22, 25
EC_READY, EC_STATUS = "[EC] _REG(3,1) done", "[EC] status:"     # EC_STATUS: a prefix, logged once the script is done
KEY_S = 0.08        # between key press, release and the next press
PANIC = re.compile(r"panic|\bfatal\b|\bunhandled\b|assertion failed|\b(?:double|triple) fault\b|#(?:GP|PF|DF|UD|MC)\b", re.I)
IDLE = (0, 0, 0, 0, 0)      # also after a monitor: the OS masks the source bit that the PPM retains


def make_steps(v2):
    """(step, events, connector, its new (connected, source, mv, ma, sink)); events: FscExports.fs."""
    dock = (1, 0, 20000, 3250, v2)      # the sink path bit is new in 2.0
    return (("dock", (1,), 1, dock), ("monitor", (2,), 2, (1, 1, 5000, 3000, 0)),
            ("partner-hard-reset", (5,), 1, (1, 0, 5000, 3000, v2)), ("detach", (3,), 1, IDLE),
            ("reattach", (1,), 1, dock), ("overcurrent", (4,), 1, (1, 0, 0, 0, 0)),
            ("overcurrent-detach", (3,), 1, IDLE), ("overcurrent-replug", (1,), 1, dock),
            ("detach-dock", (8, 3), 1, IDLE),       # 8: the PPM fails the next command, the status read
            ("detach-monitor", (3,), 2, IDLE))


class Failure(Exception):
    pass


def die(msg):
    print("run_rbt: " + msg, file=sys.stderr)
    sys.exit(3)


def ucsi_line(con, state):
    return "@UCSI con=%d connected=%d source=%d mv=%d ma=%d sink=%d" % (con, *state)


def typec_line(con, state):
    connected, source, mv, ma, sink = state
    power = "%s %d mV %d mA%s" % ("source" if source else "sink", mv, ma, ", sink path on" if sink else "")
    return "[CON] typec %d: %s" % (con, power if connected else "not connected")


class Guest:
    """The running QEMU; its serial log is consumed once, in order."""

    def __init__(self, proc, serial, present, ec=False):
        self.proc, self.serial, self.tail = proc, serial, b""
        self.ec, self.ec_status = ec, None
        self.state = {1: IDLE, 2: IDLE} if present else {}

    def expect(self, seconds, *wants):
        """Consume up to each line of `wants` in order (None: QEMU's exit).
        Any other @UCSI or console line is stale, duplicate or wrong."""
        deadline, todo = time.monotonic() + seconds, list(wants)
        while todo:
            exited = self.proc.poll() is not None       # before reading, so the log is complete
            self.tail += self.serial.read()
            head, newline, rest = self.tail.partition(b"\n")
            line, want = head.decode(errors="replace").replace("\r", "").strip(), todo[0] or "QEMU exit"
            if SPLAT.search(line) or PANIC.search(line):
                raise Failure("splat: " + line)
            if newline:
                self.tail = rest
                if line.startswith(EC_STATUS):
                    self.ec_status = line       # may come during a UCSI step
                if line == todo[0] or (todo[0] == EC_STATUS and line.startswith(EC_STATUS)):
                    del todo[0]
                elif "@UCSI" in line or (line.startswith("[CON]") and todo[0] and "console pid=" not in line):
                    raise Failure("unexpected '%s'; want '%s'" % (line, want))
            elif exited:
                if todo.pop(0) is not None:
                    raise Failure("QEMU exited early, status %d; want '%s'" % (self.proc.returncode, want))
            elif time.monotonic() >= deadline:
                raise Failure("timeout: no '%s' within %d s" % (want, seconds))
            else:
                time.sleep(0.02)
        return "; ".join(w or "QEMU exit" for w in wants)

    def hmp(self, command):
        try:
            self.proc.stdin.write(command.encode() + b"\n")
            self.proc.stdin.flush()
        except OSError as e:
            raise Failure("monitor: %s: %s" % (command, e))

    def command(self, text="", *output):
        """Type a console line; its echo and `output` follow.  An empty one echoes the bare prompt."""
        for key in [*text, "ret"]:
            self.hmp("sendkey %s %d" % (key, KEY_S * 1000))
            time.sleep(2 * KEY_S)
        return self.expect(EVENT_S, ("[CON] $ " + text).strip(), *output)

    def boot(self):
        ucsi = [ucsi_line(*s) for s in self.state.items()]
        if self.ec:
            return self.expect(BOOT_S, "[acpi] service ready", EC_READY, *ucsi)
        return self.expect(BOOT_S, *ucsi, "[acpi] service ready")

    def ec_complete(self):
        if not self.ec_status:
            self.expect(EC_S, EC_STATUS)
        return self.ec_status

    def event(self, events, con, state):
        for ev in events:
            self.hmp("o /b 0x%x %d" % (PORT, con))
            self.hmp("o /b 0x%x %d" % (PORT + 1, ev))
        self.state[con] = state
        return self.expect(EVENT_S, ucsi_line(con, state))

    def typec(self):
        """The state already logged, and nothing else up to the next prompt."""
        rows = [typec_line(*s) for s in self.state.items()] or ["[CON] typec: no Type-C controller available"]
        return self.command("typec", *rows) + "; " + self.command()

    def poweroff(self):
        self.command("poweroff")
        self.expect(POWEROFF_S, None)
        if self.proc.returncode:
            raise Failure("QEMU exit status %d" % self.proc.returncode)
        return "QEMU exit status 0"


def tag(cmd, control, cci):
    """E/S: connector 1 status failed/read, G: error status read, C/a: change/command acknowledged, x: other."""
    if cmd == 0x12 and control >> 16 & 0x7F == cci >> 1 & 0x7F == 1:
        return {3: "E", 2: "S"}.get(cci >> 30, "x")
    if cmd == 0x04 and cci & 0x20000000:
        return "C" if control & 0x10000 else "a"
    return "G" if cmd == 0x13 and cci >> 30 == 2 else "x"


def model_checks(model, steps):
    """(name, ok, detail) from the complete model log."""
    events, want = model_events(model), [(ev, con, True) for _, evs, con, _ in steps for ev in evs]
    have = [e[:3] for e in events]
    yield "model-events", have == want, "(event, connector, ok): %s" % have
    unserved = [e[:2] for e in events if e[0] != 8 and not notification_served(e[3], e[1])]
    yield "model-notify", have == want and not unserved, "changes not read and acknowledged: %s" % (unserved or "none")
    cmds = [tuple(int(x, 16) for x in m[3:]) for m in MODEL_LOG.findall(model) if m[3]]
    errors = ["0x%02x" % cmd for cmd, _, cci in cmds if cci & 0x40000000]
    at = have.index((8, 1, True)) if (8, 1, True) in have[:-1] else None
    tags = "" if at is None or events[at][3] else "".join(tag(*c) for c in events[at + 1][3])
    yield "model-recovery", len(errors) == 1 and re.match("EaGaS[ax]*C", tags), "failed commands: %s; detach-dock: %s" % (errors, tags)
    sent = [c for e in events for c in e[3] if c[:2] != (0x04, 0x20004)]
    masks = [control >> 16 for cmd, control, _ in sent if cmd == 0x05]
    yield "model-notify-off", masks == [0] and sent[-1][0] == 5 and sent[-1][2] >> 30 == 2, "final masks: %s" % masks
    roles = ["0x%02x" % c[0] for c in cmds if 0x08 <= c[0] <= 0x0B]
    yield "model-roles", not roles, "role commands: %s" % (roles or "none")
    lint, done = [x for x in model.splitlines() if "HWLINT" in x], re.findall(r"\[fakeucsi\] (PASS|FAIL) (.*)", model)
    yield "model", not lint and done and done[-1][0] == "PASS", " | ".join(lint[:4]) or " ".join(done[-1] if done else ["no summary"])


def ec_checks(linux, work):
    """(name, ok, detail) of both EC verdict commands; their output is saved in work/ec."""
    ec = work / "ec"
    for name, *cmd in (("os-verdict", "-I", EC_HARNESS / "ec_os_verdict.py", work / "serial.log", ec / "model.log", "--gpe", str(EC_GPE),
                        "--ssdt", ec / "fakeec-ssdt.dsl", "--json", ec / "os-verdict.json"),
                       ("power-verdict", "-IB", EC_HARNESS / "ec_power_verdict.py", linux, work)):
        run = subprocess.run([sys.executable, *cmd], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace")
        (ec / (name + ".txt")).write_text(run.stdout)
        lines = run.stdout.splitlines()
        bad = [x for x in lines if "FAIL" in x] or lines[-1:]
        yield "ec-" + name, run.returncode == 0, "exit status %d%s" % (run.returncode, ": " + " | ".join(bad[:4]) if run.returncode else "")


def setup(args):
    """Create the run directory; (directory, QEMU command)."""
    files, script = {}, EC_HARNESS / "ec/charge.ecs"
    if args.ec_linux:
        if not os.access(args.ec_linux / "ec/verdict.json", os.R_OK):
            die("--ec-linux: no ec/verdict.json in %s" % args.ec_linux)
        if not script.is_file() or re.search(r"[,\s]", str(script)):
            die("missing, or ',' or a space in its path: %s" % script)
    required = ["QEMU_BIN", "OS_EFI", "OVMF_CODE"]
    if not args.absent:
        required.append("MODEL_SO")
    if args.ec_linux:
        required.append("FAKEEC_SO")
    for name in required:
        files[name] = Path(os.environ.get(name) or die(name + " is not set")).resolve()
        if not files[name].is_file() or not os.access(files[name], os.X_OK if name == "QEMU_BIN" else os.R_OK):
            die("%s: not a usable file: %s" % (name, files[name]))
    work = Path(args.workdir).absolute()
    if not os.access("/dev/kvm", os.R_OK | os.W_OK):
        die("no access to /dev/kvm")
    if re.search(r"[,:]", str(work)) or any("," in str(f) for f in files.values()):     # QEMU option and vvfat syntax
        die("',' in a path, or ':' in --workdir")
    try:
        work.mkdir(mode=0o700)
        (work / "private-esp/EFI/BOOT").mkdir(parents=True)
        shutil.copyfile(files["OS_EFI"], work / "private-esp/EFI/BOOT/BOOTX64.EFI")
    except OSError as e:
        die("--workdir must be new, in an existing directory: %s" % e)
    cmd = [str(files["QEMU_BIN"]), *"-machine q35 -accel kvm -cpu host -smp 1 -m 1024".split(),
           "-drive", "if=pflash,format=raw,readonly=on,file=%s" % files["OVMF_CODE"],
           "-drive", "if=none,id=esp,format=raw,file=fat:rw:%s/private-esp" % work, "-device", "ide-hd,drive=esp,bus=ide.5"]
    if not args.absent:
        gen = "--gpe %d --mailbox %s --ppm %s --ucsi-version %s --connectors 2 --out" % (GPE, MAILBOX, PPM, args.ucsi_version)
        if subprocess.run([sys.executable, "-I", HERE / "harness/gen_ssdt_ucsi.py", *gen.split(), work], stdout=subprocess.DEVNULL).returncode:
            die("SSDT")
        cmd += ["-acpitable", "file=%s/fakeucsi-ssdt.aml" % work, "-device",
                "fsc-platform-model,id=ucsi0,model=%s,log=%s/model.log,args=--ucsi-version %s --connectors 2 --ppm-base %s "
                "--harness-port 0x%04x,aux-gpe=%d,stolen-base=%s,stolen-size=1M"
                % (files["MODEL_SO"], work, args.ucsi_version, PPM, PORT, GPE, MAILBOX)]
    if args.ec_linux:
        ec = work / "ec"
        ec.mkdir()
        if subprocess.run([sys.executable, "-I", EC_HARNESS / "gen_ssdt_ec.py", "--gpe", str(EC_GPE), "--no-video", "--out", ec],
                          stdout=subprocess.DEVNULL).returncode:
            die("EC SSDT")
        cmd += ["-acpitable", "file=%s/fakeec-ssdt.aml" % ec, "-device",
                "fsc-platform-model,id=fakeec0,model=%s,log=%s/model.log,args=--ec-script %s --ec-gpe %d,aux-gpe=%d"
                % (files["FAKEEC_SO"], ec, script, EC_GPE, EC_GPE)]
    cmd += [*"-vga none -net none -display none -monitor stdio -no-reboot -serial".split(), "file:%s/serial.log" % work]
    (work / "cmdline.txt").write_text(shlex.join(cmd) + "\n")
    return work, cmd


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--workdir", required=True)
    ap.add_argument("--ucsi-version", choices=("0x0120", "0x0200"), default="0x0200")
    ap.add_argument("--absent", action="store_true", help="no model and no SSDT: typec must report no controller")
    ap.add_argument("--ec-linux", metavar="PHASE", type=lambda s: Path(s).resolve(),
                    help="add the EC model; PHASE: directory of a passed Linux ec:charge run")
    args = ap.parse_args()
    if args.absent and args.ec_linux:
        ap.error("--ec-linux cannot be combined with --absent")
    if socket.gethostname().split(".")[0] != "vst":
        die("QEMU runs on vst only, this is " + socket.gethostname())
    work, cmd = setup(args)
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(1))      # run the cleanup below
    steps, results, report = () if args.absent else make_steps(args.ucsi_version == "0x0200"), [], []

    def check(name, ok, detail):
        results.append({"name": name, "ok": bool(ok), "detail": detail})
        report.append("%s %-19s %s" % ("PASS" if ok else "FAIL", name, detail))
        print(report[-1], flush=True)

    with open(work / "monitor.log", "wb") as out, open(work / "qemu-stderr.log", "wb") as err, \
            open(work / "serial.log", "x+b", buffering=0) as serial:        # QEMU truncates and fills the same file
        proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=out, stderr=err, cwd=work, env={**os.environ, "TMPDIR": str(work)})
        try:
            guest = Guest(proc, serial, not args.absent, bool(args.ec_linux))
            plan = [("boot", guest.boot), ("console", guest.command)]
            for name, *params in steps:
                plan.append((name, guest.event, *params))
                if name in ("monitor", "detach-monitor"):
                    plan.append(("typec-" + name, guest.typec))
            plan += [("typec-absent", guest.typec)] if args.absent else []
            plan += [("ec-complete", guest.ec_complete)] if args.ec_linux else []
            for name, step, *params in [*plan, ("poweroff", guest.poweroff)]:
                check(name, True, step(*params))
        except Failure as e:
            check(name, False, str(e))      # later steps depend on this one
        finally:
            if proc.poll() is None:
                try:
                    proc.communicate(b"quit\n", 5)      # lets the model log its summary
                except (OSError, subprocess.TimeoutExpired):
                    proc.kill()
                    proc.wait()

    bad = re.findall(r"unknown command.*|.*\b(?:[Ii]nvalid|[Ee]rror)\b.*", read(work / "monitor.log"))
    check("monitor", not bad, " | ".join(bad[:4]) or "every command accepted")
    if not args.absent:
        bad = [x for x in read(work / "qemu-stderr.log").splitlines() if "[fakeucsi]" in x and " failed: " in x]
        check("model-host", not bad, " | ".join(bad[:4]) or "no exception in the model")
        for result in model_checks(read(work / "model.log"), steps):
            check(*result)
    if args.ec_linux:
        for result in ec_checks(args.ec_linux, work):
            check(*result)
    failed = sum(not r["ok"] for r in results)
    report.append("VERDICT: %s (%d checks, %d failed)" % ("FAIL" if failed else "PASS", len(results), failed))
    print(report[-1])
    (work / "verdict.txt").write_text("\n".join(report) + "\n")
    (work / "verdict.json").write_text(json.dumps({"pass": not failed, "absent": args.absent, "checks": results}, indent=1) + "\n")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
