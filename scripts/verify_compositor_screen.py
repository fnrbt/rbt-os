#!/usr/bin/env python3
"""Check the visible before/after scanout of the native compositor demo."""
import re
import subprocess
import sys
from pathlib import Path

from PIL import Image, ImageChops, ImageDraw


CONSOLE = re.compile(rb"\[GPU-P\] console is surface 0 band=0,(\d+),(\d+),(\d+):")
COMMAND = re.compile(r"\[CON\] \$ help$", re.MULTILINE)
RESPONSE = "[CON] commands: help"
OLD_A = (120, 140, 440, 340)
OLD_B = (300, 220, 560, 380)
NEW_A = (160, 180, 480, 380)
BG = (0x1E, 0x24, 0x30)


def match_pixels(actual, expected, box, label):
    delta = ImageChops.difference(actual.crop(box), expected).getbbox()
    if delta:
        x, y = box[0] + delta[0], box[1] + delta[1]
        raise ValueError(f"{label}: pixels differ starting at ({x},{y})")


def check_scene(image):
    # The demo replaces A's blue buffer with green, reaps orange B and
    # moves A. Its white border and every gradient row must remain intact.
    x, y, right, bottom = NEW_A
    width, height = right - x, bottom - y
    green = Image.new("RGB", (width, height), "white")
    draw = ImageDraw.Draw(green)
    for row in range(3, height - 3):
        shade = 0x60 * row // height
        draw.line((3, row, width - 4, row), fill=(0x20 + shade, 0x80 + shade, 0x40 + shade))
    match_pixels(image, green, NEW_A, "moved green A")

    # A's exposed old footprint and B's old footprint must be cleared,
    # except where the moved A now overlaps them.
    for box, label in ((OLD_A, "vacated A"), (OLD_B, "reaped B")):
        left, top, right, bottom = box
        expected = Image.new("RGB", (right - left, bottom - top), BG)
        expected.paste(green, (x - left, y - top))
        match_pixels(image, expected, box, label)


def check(serial, shot):
    band = CONSOLE.search(serial.read_bytes())
    if band is None:
        raise ValueError("console surface geometry is missing")
    top, width, height = map(int, band.groups())
    with Image.open(shot) as source:
        image = source.convert("RGB")
    if image.size != (width, top + height) or width < OLD_B[2] or top < NEW_A[3]:
        raise ValueError(f"unexpected console/scanout geometry: {band.group()!r}, {image.size}")

    # Decode the actual scanout, not the serial log. The log only locates
    # the text grid inside the console surface.
    decoder = Path(__file__).with_name("screen_text.py")
    text = subprocess.check_output(
        [sys.executable, "-I", str(decoder), str(shot), "0", str(top + 2),
         str(width // 8), str((height - 2) // 16)], text=True
    )
    shot.with_suffix(".txt").write_text(text)
    command = COMMAND.search(text)
    if shot.stem == "before":
        if command or RESPONSE in text:
            raise ValueError("help is already visible before keyboard input")
        check_scene(image)
        print("green A at its new position; old A and B footprints recomposed")
    else:
        if not command or RESPONSE not in text[command.end():]:
            raise ValueError("typed help and its response are not visible in order")
        above = (0, 0, width, top)
        with Image.open(shot.with_name("before.ppm")) as before:
            match_pixels(image, before.crop(above).convert("RGB"), above, "desktop after input")
        print("help echo and response visible; desktop and surfaces unchanged")


if __name__ == "__main__":
    try:
        check(*map(Path, sys.argv[1:]))
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        sys.exit(str(error))
