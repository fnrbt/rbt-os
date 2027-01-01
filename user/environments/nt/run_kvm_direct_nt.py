#!/usr/bin/env python3
"""Boot real unmodified x64 Windows GUI apps LIVE inside RBT-OS KVM
purely on Pure-F# `rbt_nt.dll` + Ring-0 Syscall Broker (`DirectInProcess`).

ZERO ntoskrnl.exe, ZERO win32k.sys, ZERO 0x70 supervision traps!
Captures crisp QMP PNG screenshots + live PS/2 keyboard/mouse interaction proof.
"""
from contextlib import ExitStack
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time
from PIL import Image

REPO = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(REPO / "scripts"))
sys.path.insert(0, str(REPO / "scripts/storage"))
from engine_screen import Drive, LAST, qmp  # noqa: E402
from qemu_session import qmp_session, stop_process  # noqa: E402

LOCK = "/srv/rbt/dev/locks/qemu.lock"
BAD_RE = re.compile(
    rb"KERNEL PANIC|\[PANIC\]|\*\*\* system halted|#(GP|PF|UD|DF|TS|NP|SS|MC)[^+\n]*vector=|\[DOTNET-APP\] FAULT"
)


def firmware_paths():
    script = 'set -euo pipefail; source "$1"; printf "%s\\0" "$OVMF_CODE" "$OVMF_VARS"'
    res = subprocess.run(
        ["bash", "-c", script, "bash", str(REPO / "scripts/hostfiles.sh")],
        stdout=subprocess.PIPE,
        check=True,
    )
    parts = [Path(os.fsdecode(p)) for p in res.stdout.split(b"\0")[:-1]]
    return parts[0], parts[1]


class DirectNtDriver(Drive):
    def __init__(self, proc, stream, serial, deadline, screen=(1280, 800)):
        super().__init__(proc, stream, serial, deadline)
        self.pointer = (screen[0] // 2, screen[1] // 2)

    def calibrate_origin(self):
        # Slam pointer to (0,0) with relative moves so subsequent absolute targets are exact.
        for _ in range(14):
            self.input({"type": "rel", "data": {"axis": "x", "value": -100}},
                       {"type": "rel", "data": {"axis": "y", "value": -100}})
            self.drain_ps2()
        self.pointer = (0, 0)

    def capture(self) -> Image.Image:
        qmp(self.stream, "screendump", filename=str(LAST))
        with Image.open(LAST) as img:
            return img.copy()

    def pause(self, seconds: float):
        end = time.monotonic() + seconds
        self.until("pause", lambda: time.monotonic() >= end, seconds + 5, 0.05)

    def click(self, pt):
        self.move(pt)
        self.pause(0.1)
        self.button(True, "left")
        self.pause(0.08)
        self.button(False, "left")

    def chord(self, mod, key):
        self.input({"type": "key", "data": {"key": {"type": "qcode", "data": mod}, "down": True}})
        self.drain_ps2()
        try:
            self.key(key)
        finally:
            self.input({"type": "key", "data": {"key": {"type": "qcode", "data": mod}, "down": False}})
            self.drain_ps2()

    def type_text(self, s: str):
        shift_map = {"@": "2", "!": "1", ":": "semicolon", "_": "minus"}
        plain_map = {" ": "spc", "-": "minus", ".": "dot", "/": "slash", ";": "semicolon"}
        for ch in s:
            if ch in shift_map:
                self.chord("shift", shift_map[ch])
            elif ch.isupper():
                self.chord("shift", ch.lower())
            elif ch in plain_map:
                self.key(plain_map[ch])
            else:
                self.key(ch)
            self.pause(0.05)


def main():
    if len(sys.argv) < 7:
        sys.exit("usage: run_kvm_direct_nt.py EFI HOST_ELF APP_RPK1 TITLE CAP_DIR PREFIX")
    efi = Path(sys.argv[1]).resolve()
    host_elf = Path(sys.argv[2]).resolve()
    app_rpk = Path(sys.argv[3]).resolve()
    title = sys.argv[4]
    cap_dir = Path(sys.argv[5]).resolve()
    prefix = sys.argv[6]

    os.environ["TMPDIR"] = "/srv/rbt/dev/tmp"
    os.environ["VK_ICD_FILENAMES"] = "/usr/share/vulkan/icd.d/intel_icd.json"
    cap_dir.mkdir(parents=True, exist_ok=True)
    work = Path("/srv/rbt/dev/tmp") / f"kvm-direct-{prefix}-{os.getpid()}"
    if work.exists():
        shutil.rmtree(work)
    (work / "esp/EFI/BOOT").mkdir(parents=True)
    shutil.copy2(efi, work / "esp/EFI/BOOT/BOOTX64.EFI")

    ovmf_code, ovmf_vars = firmware_paths()
    shutil.copy2(ovmf_vars, work / "vars.fd")
    (work / "vars.fd").chmod(0o600)

    serial_path = work / "serial.log"
    serial_path.write_bytes(b"")
    qmp_path = work / "qmp.sock"
    stderr_path = work / "qemu.stderr.log"

    # Short symlink path if needed for UNIX socket (<108 bytes)
    fonts_path = Path("/srv/rbt/dev/real-apphost-os/assets/fonts.rbtf")
    art_prism  = Path("/srv/rbt/dev/real-apphost-os/assets/art/prism.rbta")
    cmd = [
        "/usr/bin/qemu-system-x86_64",
        "-enable-kvm", "-cpu", "host", "-machine", "q35",
        "-m", "4096", "-smp", "4",
        "-nodefaults", "-vga", "none", "-device", "virtio-gpu-pci,xres=1280,yres=800",
        "-display", "none", "-nic", "none", "-no-reboot",
        "-drive", f"if=pflash,format=raw,readonly=on,file={ovmf_code}",
        "-drive", f"if=pflash,format=raw,file={work / 'vars.fd'}",
        "-drive", f"format=raw,snapshot=on,file=fat:{work / 'esp'}",
        "-qmp", f"unix:{qmp_path},server,nowait",
        "-serial", f"file:{serial_path}",
        "-fw_cfg", "name=opt/rbt-os/desktop-home,string=1",
        "-fw_cfg", "name=opt/fsc/theme,string=prism",
        "-fw_cfg", f"name=opt/fsc/dotnet-app,file={host_elf}",
        "-fw_cfg", f"name=opt/fsc/dotnet-app-pkg,file={app_rpk}",
        "-fw_cfg", f"name=opt/fsc/dotnet-app-title,string=NT:{title}",
        "-fw_cfg", "name=opt/fsc/start-profile,string=desktop",
    ]
    if fonts_path.is_file():
        cmd += ["-fw_cfg", f"name=opt/fsc/fonts,file={fonts_path}"]
    if art_prism.is_file():
        cmd += ["-fw_cfg", f"name=opt/fsc/art/prism,file={art_prism}"]

    Path(LOCK).parent.mkdir(parents=True, exist_ok=True)
    with open(os.open(LOCK, os.O_RDONLY | os.O_CREAT | os.O_NOCTTY, 0o666), "rb") as lk:
        fd = lk.fileno()
        subprocess.run(["flock", "-w", "180", str(fd)], pass_fds=[fd], check=True)
        old_cwd = os.getcwd()
        os.chdir(work)
        try:
            with ExitStack() as stack:
                err_f = stack.enter_context(stderr_path.open("wb"))
                proc = subprocess.Popen(cmd, cwd=work, stdout=err_f, stderr=err_f)
                stack.callback(stop_process, proc)
                serial = stack.enter_context(serial_path.open("rb"))
                deadline = time.monotonic() + 120.0
                while not qmp_path.exists() and time.monotonic() < deadline:
                    if proc.poll() is not None:
                        raise RuntimeError(f"QEMU exited early rc={proc.returncode}")
                    time.sleep(0.05)
                stream = qmp_session(proc, stack, deadline)
                d = DirectNtDriver(proc, stream, serial, deadline)

                print(f"[{prefix}] Waiting for DirectInProcess marker + DesktopHome ready...", flush=True)
                d.until(
                    "DirectInProcess marker",
                    lambda: b"[NT-INPROC] mode=DirectInProcess ntoskrnl=0 win32k=0 traps_0x70=0" in d.log,
                    60,
                )
                d.until(
                    "DesktopHome ready",
                    lambda: b"[DESKTOP-HOME] ready" in d.log,
                    60,
                )
                # Optional frame recorder for smooth MP4 proof capture
                record_mp4 = os.environ.get("RECORD_MP4", "0") == "1"
                frames_dir = work / "mp4_frames"
                frame_idx = [0]
                if record_mp4:
                    frames_dir.mkdir(exist_ok=True)

                def snap(repeat=1):
                    if not record_mp4:
                        return
                    img = d.capture()
                    for _ in range(repeat):
                        img.save(frames_dir / f"f{frame_idx[0]:04d}.png")
                        frame_idx[0] += 1

                d.until(
                    "PS/2 mouse ready",
                    lambda: b"[PS2] mouse ready" in d.log,
                    30,
                )
                d.pause(0.8)
                d.calibrate_origin()
                snap(6)
                # Open Prism Spine Apps launcher, search for the Win64 app, and launch it!
                d.click((48, 16))
                d.pause(0.5)
                snap(6)
                search_tok = re.sub(r"[^a-z0-9]", "", title.split()[0].lower())
                d.type_text(search_tok)
                d.pause(0.5)
                shot0 = cap_dir / f"{prefix}_00_launcher.png"
                d.capture().save(shot0)
                snap(8)
                print(f"[{prefix}] Saved {shot0} (launcher search={search_tok!r})", flush=True)
                d.key("ret")

                print(f"[{prefix}] Waiting for live Win64 DirectInProcess present...", flush=True)
                def present_or_fault():
                    if b"[DOTNET-APP] FAULT" in d.log:
                        raise RuntimeError("Guest faulted before first present")
                    return b"[NT-INPROC] present #1" in d.log

                d.until(
                    "First Win64 GDI present",
                    present_or_fault,
                    int(os.environ.get("WAIT_SECS", "60")),
                )
                d.pause(1.0)
                shot1 = cap_dir / f"{prefix}_01_initial.png"
                d.capture().save(shot1)
                snap(12)
                print(f"[{prefix}] Saved {shot1}", flush=True)

                # Live PS/2 mouse & keyboard interaction inside the unmodified Win64 app!
                if "putty" in prefix.lower():
                    # Click PuTTY's "Host Name (or IP address)" EDIT box and type live text!
                    d.click((420, 232))
                    d.pause(0.3)
                    snap(4)
                    for ch in "fn@rbt-os.org":
                        d.type_text(ch)
                        snap(2)
                    d.pause(0.5)
                    shot2 = cap_dir / f"{prefix}_02_typed.png"
                    d.capture().save(shot2)
                    snap(12)
                    print(f"[{prefix}] Saved {shot2}", flush=True)

                    # Click "Behaviour" in PuTTY's Category TreeView to verify live panel switching!
                    d.click((165, 300))
                    d.pause(0.6)
                    shot3 = cap_dir / f"{prefix}_03_interacted.png"
                    d.capture().save(shot3)
                    snap(12)
                    print(f"[{prefix}] Saved {shot3}", flush=True)

                    # Click "SSH" in PuTTY's Category TreeView to verify a second live panel switch!
                    d.click((165, 455))
                    d.pause(0.6)
                    shot4 = cap_dir / f"{prefix}_04_ssh.png"
                    d.capture().save(shot4)
                    snap(12)
                    print(f"[{prefix}] Saved {shot4}", flush=True)
                else:
                    d.click((420, 300))
                    d.pause(0.4)
                    d.type_text("Hello RBT-OS DirectInProcess!")
                    d.pause(0.6)
                    shot2 = cap_dir / f"{prefix}_02_typed.png"
                    d.capture().save(shot2)
                    print(f"[{prefix}] Saved {shot2}", flush=True)

                    d.click((260, 220))
                    d.pause(0.6)
                    shot3 = cap_dir / f"{prefix}_03_interacted.png"
                    d.capture().save(shot3)
                    print(f"[{prefix}] Saved {shot3}", flush=True)

                if record_mp4 and frame_idx[0] > 0:
                    mp4_out = cap_dir / f"{prefix}_live.mp4"
                    subprocess.run([
                        "ffmpeg", "-y", "-framerate", "8",
                        "-i", str(frames_dir / "f%04d.png"),
                        "-c:v", "libx264", "-pix_fmt", "yuv420p",
                        "-movflags", "+faststart", str(mp4_out)
                    ], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                    print(f"[{prefix}] Saved {mp4_out} ({frame_idx[0]} frames)", flush=True)

                bad = BAD_RE.search(d.log)
                if bad:
                    raise RuntimeError(f"Fault/panic in serial log: {bad.group().decode('utf-8', 'replace')}")

                # Copy full serial log into captures
                (cap_dir / f"{prefix}_serial.log").write_bytes(d.log)
                print(f"[{prefix}] PASS! DirectInProcess ntoskrnl=0 win32k=0 traps_0x70=0, 0 panics!", flush=True)
        finally:
            if serial_path.exists():
                (cap_dir / f"{prefix}_serial.log").write_bytes(serial_path.read_bytes())
            os.chdir(old_cwd)
            shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    main()
