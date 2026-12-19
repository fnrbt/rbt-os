#!/usr/bin/env python3
"""Drive real virtio-gpu display events through QEMU's private D-Bus UI."""
import os
import re
import shlex
import subprocess
import sys
from pathlib import Path

from PIL import Image, ImageChops


HERE = Path(__file__).resolve().parent
OOM = r"\[GPU-V\] Resize RESOURCE_CREATE_2D failed, resp=0x00001201"


def resized(w, h):
    return rf"\[GPU-P\] Resized {w}x{h} band=0,(\d+),{w},(\d+)"


def check(shot, font, marker, w, h):
    shot = Path(shot)
    log = (shot.parent / "serial.log").read_text(encoding="latin-1")
    match = re.search(resized(w, h), log)
    if not match:
        return False
    top, band_h = map(int, match.groups())
    if top <= 34 or band_h < 18 or top + band_h != h:
        return False
    with Image.open(shot) as im, Image.open(shot.parent / "screen.ppm") as original:
        if im.size != (w, h):
            return False
        title = (0, 0, 448, 34)
        if ImageChops.difference(im.crop(title), original.crop(title)).getbbox():
            return False
        # Both separators must have been drawn all the way to the new edge.
        blue = (0x40, 0xA0, 0xFF)
        if im.getpixel((w - 1, 32)) != blue or im.getpixel((w - 1, top)) != blue:
            return False
    text = subprocess.check_output(
        [sys.executable, "-I", str(HERE / "screen_text.py"), str(shot), "0", str(top + 2),
         str(w // 8), str((band_h - 2) // 16), "000000", font], text=True,
    )
    shot.with_suffix(".txt").write_text(text)
    return re.search(rf"\[CON\] \$ {re.escape(marker)}$", text, re.M) is not None and "[CON] unknown command (try help)" in text


def exercise(bus, qmp, out, font):
    out = Path(out)
    serial = out / "serial.log"
    # Grow, force a host allocation failure with the old scanout still live,
    # shrink, then grow again. Neither of the last two fits the host budget
    # if the respective previous replacement failed to retire its old resource.
    phases = (
        ("grow", 1600, 900, 1600, 900, False),
        ("oom", 1920, 1080, 1600, 900, True),
        ("shrink", 1152, 720, 1152, 720, False),
        ("reuse", 1440, 900, 1440, 900, False),
    )
    for name, requested_w, requested_h, width, height, expect_oom in phases:
        subprocess.run(
            ["gdbus", "call", "--timeout", "5", "--address", bus, "--dest", "org.qemu",
             "--object-path", "/org/qemu/Display1/Console_0", "--method", "org.qemu.Display1.Console.SetUIInfo",
             "0", "0", "0", "0", str(requested_w), str(requested_h)], check=True,
        )
        marker = "resize" + name
        env = {**os.environ, "SHOTCHECK": shlex.join(
            [sys.executable, "-I", __file__, "check", "{}", font, marker, str(width), str(height)]
        )}
        result = OOM if expect_oom else resized(width, height)
        subprocess.run(
            [sys.executable, "-I", str(HERE / "qmp_drive.py"), qmp, str(serial), str(out),
             f"wait:{result}:30", f"keys:{marker}\\n", rf"wait:\[CON\] \$ {marker}:15", f"shotcheck:{name}:25"],
            env=env, check=True,
        )
    log = serial.read_text(encoding="latin-1")
    if len(re.findall(OOM, log)) != 1 or log.count("[GPU-V] Bound") != 1:
        sys.exit("expected one boot and one rejected resize")


if __name__ == "__main__":
    if sys.argv[1] == "check":
        _, _, shot, font, marker, w, h = sys.argv
        sys.exit(0 if check(shot, font, marker, int(w), int(h)) else 1)
    exercise(*sys.argv[1:])
