#!/usr/bin/env python3
import json
import os
from pathlib import Path
import re
import signal
import socket
import subprocess
import sys
import time

from PIL import Image

KEY = b"[NEST] key delivered"
COMMON = (
    b"[GPU-V] Bound",
    b"[RENDER-PROBE] bounded frame queue PASS",
    b"[RENDER-PROBE] window and factory authority PASS",
    b"[RENDER-PROBE] software reference PASS",
    b"[RENDER-PROBE] compositor rejected stale/wrong/undersized and released grants PASS",
    b"[NEST] parent surface configured",
)
MODE = {
    "software": (
        b"[GPU-V] VIRGL not offered (2D-only)",
        b"[RENDER-PROBE] nested software PASS",
    ),
    "virgl": (
        b"[GPU-V] VIRGL accepted",
        b"[WIN-GPU] backend=virgl",
        b"[RENDER-PROBE] fenced image export and credit reuse PASS",
        b"[VIRGL] texture glyph pixels and reuse PASS",
        b"[RENDER-PROBE] VirGL scissor pixels PASS",
        b"[RENDER-PROBE] nested VirGL PASS",
    ),
}
BAD = re.compile(
    rb"\[(?:RENDER-PROBE|VIRGL|NEST|APPS|HOME)\].*\bFAIL\b|KERNEL PANIC|\[PANIC\]|"
    rb"\*\*\* system halted|#(?:GP|PF|UD|DF|TS|NP|SS|MC)[^+]*vector="
)
# Both the application desktop and hosted layer use Motif's DesktopColor.
MOTIF_DESKTOP = "0f0f11"
# Screen-space centers in the parent at (100,100), child at (112,128).
# Check a 5x5 region at each center, away from triangle edges and window chrome.
PATCHES = {
    "software": (
        (144, 160, "ff0000"),  # First triangle alone.
        (182, 168, "ff0000"),  # First triangle occludes second at overlap.
        (212, 176, "00ff00"),
        (260, 236, "102040"),
    ),
    "virgl": (
        (167, 188, "ff8000"),
        (192, 188, "ff8000"),
        (222, 188, "ff8000"),
        (120, 136, "102040"),
        (262, 188, "102040"),
        (192, 138, "102040"),
        (156, 158, "102040"),  # Above the scissored triangle.
        (156, 165, "ff8000"),
        (227, 188, "ff8000"),
        (233, 188, "102040"),  # Triangle tip cut off on the right.
        (122, 216, "102040"),  # Left of the scissored blue rect.
        (129, 216, "388cfa"),
        (148, 214, "388cfa"),  # Rect over triangle.
        (180, 222, "64de95"),  # Last rect wins.
        (224, 222, "64de95"),
        (233, 222, "102040"),  # Right and bottom of the green rect.
        (218, 230, "102040"),
    ),
}
# The second hosted desktop adds another (60,60) before the leaf's (12,28).
PATCHES["recursive"] = tuple((x + 60, y + 60, rgb) for x, y, rgb in PATCHES["software"])
SIZE = (1024, 768)


class SerialProof:
    def __init__(self, stream, mode):
        self.stream = stream
        if mode.startswith("pair-"):
            saved = int(mode == "pair-restore")
            self.required = (b"[ENV] shared renderer; accent " + (b"3 -> 2" if saved else b"2 -> 3"),
                             f"[ENV] durable count={saved}".encode(), b"[ENV] private count=0",
                             b"[ENV] managed stdlib: moving imports, survivor, unload PASS")
            self.opposite = (b"[FOREIGN] fault",)
        elif mode.startswith("web-"):
            self.required = (b"[WEB] ready", b"[WEB] profile " + (b"right" if mode == "web-restore" else b"left"))
            self.opposite = (b"[WEB] FAIL",)
        elif mode == "combined":
            self.required = (b"[WEB] ready", b"[WISP] configured")
            self.opposite = (b"[WEB] FAIL", b"[FOREIGN] fault")
        elif mode == "browser":
            self.required = (b"[WEB] ready",)
            self.opposite = (b"[WEB] FAIL",)
        elif mode == "wisp":
            self.required = (b"[WISP] configured",)
            self.opposite = (b"[FOREIGN] fault",)
        elif mode in ("direct-editor", "home-recovery"):
            self.required = (b"[APPS] ready 2 480 320",)
            self.opposite = (b"[HOME] ready",)
            if mode == "home-recovery":
                self.required += (b"[BOOT] desktop unavailable; opening isolated editor",)
                self.opposite += (b"[APPS] restored", b"[APPS] saved")
        elif mode.startswith("home"):
            self.required = (b"[HOME] ready 1024 768",)
            self.opposite = (b"[FOREIGN] fault", b"[APPS] save failed")
            if mode == "home-life-restore":
                self.opposite += (b"[HOME] binding 4 1",)
            if mode in ("home-restore", "home-revoke", "home-denied", "home-life-restore"):
                self.required += (b"[HOME] restored catalog",)
            if mode in ("home-revoke", "home-denied"):
                self.opposite += (b"[APPS] saved 2", b"[APPS] restored 2")
        elif mode == "apps" or mode.startswith("apps-"):
            self.required = tuple(f"[APPS] ready {i} 480 320".encode() for i in range(4))
            self.opposite = (b"[APPS] save failed",)
            if mode in ("apps-restore", "apps-revoke", "apps-denied"):
                denied = mode != "apps-restore"
                self.required += tuple(f"[APPS] restored {i}".encode() for i in range(4) if not (denied and i == 2))
                if denied:
                    self.required += (b"[APPS] document denied 2",)
                    self.opposite += (b"[APPS] restored 2", b"[APPS] saved 2")
            elif mode in ("apps-save", "apps-memory"):
                self.opposite += (b"[APPS] restored",)
        else:
            self.required = COMMON + MODE["software" if mode == "recursive" else mode]
            self.opposite = MODE["software" if mode == "virgl" else "virgl"]
            if mode == "virgl":
                self.opposite += (b"[WIN-GPU] backend=software",)
            if mode == "recursive":
                self.opposite += (b"[NEST] repeated frame rejection", b"[NEST] parent stopped acknowledging")
        self.seen = set()

    def read(self):
        while line := self.stream.readline():
            if not line.endswith(b"\n"):
                self.stream.seek(-len(line), 1)
                return
            if BAD.search(line) or any(marker in line for marker in self.opposite):
                raise RuntimeError(f"guest reported {line.decode(errors='replace').strip()}")
            for marker in (*self.required, KEY):
                if marker in line:
                    self.seen.add(marker)

    def missing(self):
        return ", ".join(marker.decode() for marker in self.required if marker not in self.seen)


class Qmp:
    def __init__(self, stream):
        self.stream = stream
        if "QMP" not in self.receive():
            raise RuntimeError("invalid QMP greeting")
        self.command("qmp_capabilities")

    def receive(self):
        while line := self.stream.readline():
            message = json.loads(line)
            if "event" not in message:
                return message
        raise RuntimeError("QMP disconnected")

    def command(self, name, **arguments):
        self.stream.write(json.dumps({"execute": name, "arguments": arguments}) + "\n")
        self.stream.flush()
        reply = self.receive()
        if "return" not in reply:
            raise RuntimeError(f"QMP {name}: {reply}")
        return reply["return"]


def check_guest(vm, proof):
    proof.read()
    if vm.poll() is not None:
        raise RuntimeError(f"QEMU exited early (status {vm.returncode})")


def connect(channel, sock, vm, proof, deadline):
    while time.monotonic() < deadline:
        check_guest(vm, proof)
        try:
            channel.connect(str(sock))
            return
        except (FileNotFoundError, ConnectionRefusedError):
            time.sleep(0.1)
    raise RuntimeError("timed out opening QMP")


def screen_error(path, mode):
    with Image.open(path) as im:
        if im.format != "PPM" or im.mode != "RGB" or im.size != SIZE:
            return f"expected {SIZE} RGB PPM; got {im.size} {im.mode} {im.format}"
        # Keep the desktop witness in leaf-local coordinates, clear of the
        # decorated window's shadow at either hosting depth.
        offset = 60 if mode == "recursive" else 0
        for x, y, hexrgb in (*PATCHES[mode], (380 + offset, 300 + offset, MOTIF_DESKTOP)):
            expected = tuple(bytes.fromhex(hexrgb))
            for py in range(y - 2, y + 3):
                for px in range(x - 2, x + 3):
                    actual = im.getpixel((px, py))
                    if actual != expected:
                        return f"({px},{py}): RGB {bytes(actual).hex()}, expected {hexrgb}"
    return None


def x11_capture(path):
    # SDL presents VirGL's texture in its window, not in the Pixman surface
    # returned by screendump. The X server is private to this test run.
    windows = subprocess.check_output(["xwininfo", "-root", "-tree"], timeout=5)
    window = re.search(rb'^\s*(0x[0-9a-f]+) "QEMU \(render-probe(?:-0)?\)[^"]*":', windows, re.M)
    if window is None:
        return False
    # Read visible screen pixels, not the X drawable's backing pixmap:
    # GLX can present without updating that pixmap.
    subprocess.run(["import", "-silent", "-screen", "-window", window[1].decode(), "-depth", "8", str(path)],
                   check=True, timeout=5)
    return True


def load_egl_scanout():
    # Only the EGL capture needs these modules. python3 -I omits the script directory.
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    from d3d9_check import egl_scanout
    return egl_scanout


# Leaf-local samples of each triangle, the checkbox mark and its background.
def checkbox_pixels(im, x, y):
    return tuple(bytes(im.getpixel((x + dx, y + dy))).hex() for dx, dy in
                 ((32, 32), (100, 48), (15, 109), (9, 105)))


def checkbox_colors(enabled):
    return ("7f4080", "00bf80", "f8fafd", "5c9ae8") if enabled else (
        "ff0000", "00ff00", "2c2e34", "2c2e34")


def exercise_nested_window(qmp, vm, proof, work, deadline):
    def send(*events):
        qmp.command("input-send-event", events=list(events))
        time.sleep(0.04)

    def move(dx, dy):
        send(*({"type": "rel", "data": {"axis": axis, "value": value}}
               for axis, value in zip("xy", (dx, dy)) if value))

    # Rebase the PS/2 pointer, then pull the top-left frame toward the
    # center. A move or a bottom-right resize must not pass this check.
    for _ in range(11):
        move(-100, -100)
    move(98, 79)
    send({"type": "btn", "data": {"button": "left", "down": True}})
    move(32, 24)
    send({"type": "btn", "data": {"button": "left", "down": False}})
    move(-60, -50)
    shot = work / "resized.ppm"
    end = min(deadline, time.monotonic() + 5)
    while True:
        check_guest(vm, proof)
        qmp.command("screendump", filename=str(shot), device="render-gpu", head=0, format="ppm")
        with Image.open(shot) as image:
            # Client (132,124)..(420,340): sample inside each Motif bevel.
            # The vacated left edge now shows the desktop through a drop
            # shadow. Allow one rounding step for the cached alpha composite.
            old_edge = image.getpixel((98, 200))
            if (all(image.getpixel(p) == (85, 136, 204) for p in
                    ((130, 200), (200, 113), (421, 200), (200, 341))) and
                    image.getpixel((176, 184)) == (255, 0, 0) and
                    image.getpixel((1, 200)) == tuple(bytes.fromhex(MOTIF_DESKTOP)) and
                    all(abs(a - b) <= 1 for a, b in zip(old_edge, (16, 19, 24)))):
                print("RENDER-PROBE: anchored top-left resize PASS", flush=True)
                break
        if time.monotonic() >= end:
            raise RuntimeError(f"wrong parent geometry or child pixels after resize: {shot}")
        time.sleep(0.1)


    # The leaf moved with its parent: its new origin is (144,152). Click
    # through both compositors and move off the check mark before sampling.
    move(88, 100)
    move(0, 100)
    move(0, 9)
    for enabled in (True, False):
        for down in (True, False):
            send({"type": "btn", "data": {"button": "left", "down": down}})
        move(50, 0)
        shot = work / ("tinted.ppm" if enabled else "restored.ppm")
        expected = checkbox_colors(enabled)
        end = min(deadline, time.monotonic() + 5)
        while True:
            check_guest(vm, proof)
            qmp.command("screendump", filename=str(shot), device="render-gpu", head=0, format="ppm")
            with Image.open(shot) as image:
                actual = checkbox_pixels(image, 144, 152)
            if actual == expected:
                break
            if time.monotonic() >= end:
                raise RuntimeError(f"{shot}: expected {expected}, got {actual}")
            time.sleep(0.1)
        if enabled:
            move(-50, 0)
    print("RENDER-PROBE: nested checkbox, alpha blend and restore PASS", flush=True)


def lights(im, enabled, x=669, y=560):
    # The center and its upper neighbor toggle. Sample the upper-right
    # diagonal away from the neighboring editor's focus shadow.
    lit = (255, 209, 102)
    color = lit if enabled else (37, 52, 74)
    return (im.getpixel((x, y)) == color and im.getpixel((x, y - 50)) == color
            and im.getpixel((x + 50, y - 50)) == lit)


def exercise_home(ui, logged):
    from home_lifetime import editor_ink

    witness, drag, go, key = ui.witness, ui.drag, ui.go, ui.key
    desktop = ui.desktop()
    menu_box = (16, 44, 248, 188)
    background = desktop.crop(menu_box)
    # Wisp puts the first result under the search field and count heading.
    # Selection is hover-driven: inspect the rendered labels, not a fill.
    first_row = (12, 94, 184, 115)
    unfiltered = ui.open("apps").crop(first_row)
    key("w")
    witness("search-wasm", lambda im: ui.menu(im) and im.crop(first_row) != unfiltered
            and im.crop(first_row).getchannel("R").getextrema()[0] < 128)
    key("x")
    witness("search-empty", lambda im: ui.menu(im)
            and im.crop(first_row).getchannel("R").getextrema() == (192, 192))
    key("esc")
    witness("escape", lambda im: im.crop(menu_box) == background)
    ui.open("reopened", shortcut=True)
    drag(320, 60)
    witness("outside", lambda im: im.crop(menu_box) == background)

    caret = (122, 172, 250)
    text = (80, 128, 192, 144)
    editor = (32, 96, 512, 416)
    ui.choose("editor-menu")
    initial = witness("editor", lambda im: im.getpixel((80, 128)) == caret)
    logged(b"[HOME] launch F# editor")
    original = initial.crop(text)
    # Exclude both caret positions so a cursor move alone cannot pass.
    suffix = (90, 128, 136, 144)
    before = initial.crop(suffix)
    key("shift", "a")
    edited = witness("insert", lambda im: im.getpixel((88, 128)) == caret and im.crop(suffix) != before)
    inserted = edited.crop(text)

    origin = (256, 192)
    ink = editor_ink(edited, text)
    ui.choose("home-menu", "home")
    covered = witness("nested", lambda im: ui.panel(im, origin) and editor_ink(im, text) == ink).crop(text)
    logged(b"[HOME] launch Home", b"[HOME] ready 720 512")
    ui.choose("nested-menu", "was", origin)
    # Same 480x320 board as the native-app probe, translated twice.
    cx, cy = 256 + 48 + 145, 192 + 112 + 160
    witness("nested-lights", lambda im: lights(im, False, cx, cy))
    logged(b"[HOME] launch Wasm Lights")
    drag(cx, cy)
    go(cx + 190, cy)
    witness("nested-toggle", lambda im: lights(im, True, cx, cy) and im.crop(text) == covered)

    # Close the enclosing decoration, not Lights. Check the exposed editor
    # and desktop, then undo the original edit using the surviving history.
    ui.close(origin)
    go(988, 160)
    nested = (256, 192, 976, 704)
    underneath = edited.crop(nested)
    witness("nested-closed", lambda im: im.crop(nested) == underneath and im.crop(text) == inserted)
    logged(b"[HOME] subtree retired")
    drag(88, 132)
    go(240, 60)
    key("ctrl", "z")
    witness("outer-undo", lambda im: im.crop(text) == original)
    ui.close((32, 96))
    go(540, 60)
    empty = desktop.crop(editor)
    witness("editor-closed", lambda im: im.crop(editor) == empty)
    ui.choose("relaunch-menu", "f")
    witness("relaunched", lambda im: im.crop(text) == original)
    logged(b"[HOME] launch F# editor", count=2)
    key("shift", "a")
    witness("relaunch-insert", lambda im: im.crop(text) == inserted)
    print("HOME: search, dismissal, nested Lights, parent undo and editor relaunch PASS", flush=True)


def exercise_recursive(witness, drag, go, logged, work):
    logged(b"[NEST] parent surface configured", count=2)
    active = (85, 136, 204)
    desktop = tuple(bytes.fromhex(MOTIF_DESKTOP))
    # Outer client (100,100) 480x360; inner client (160,160) 320x240.
    # Sample each decorated desktop's left and right bevel independently.
    def frames(im, x):
        return all(im.getpixel(p) == active for p in
                   ((98, 200), (581, 200), (x - 2, 265), (x + 321, 265)))

    witness("recursive", lambda im: frames(im, 160))
    # Drag only the inner title, through the outer desktop's input lane.
    # The leaf must move with it, while the outer frame stays fixed.
    dx, dy = 72, 32
    drag(365, 149, dx, dy)
    go(440, 300)
    witness("inner-moved", lambda im: frames(im, 160 + dx)
            # The shadow tail can round one channel down at the old bevel.
            and all(abs(a - b) <= 1 for a, b in zip(im.getpixel((158, 265)), desktop))
            and all(im.getpixel((x + dx, y + dy)) == tuple(bytes.fromhex(rgb))
                    for x, y, rgb in PATCHES["recursive"]))

    # A stale transform at either boundary misses the leaf's checkbox.
    x, y = 172 + dx, 188 + dy
    for enabled in (True, False):
        drag(x + 14, y + 111)
        go(440, 300)
        expected = checkbox_colors(enabled)
        witness("inner-tinted" if enabled else "inner-restored",
                lambda im: frames(im, 160 + dx) and checkbox_pixels(im, x, y) == expected)

    # One click on the enclosing Motif close button must retire both hosted
    # compositors, including the still-live subtree. Check the whole footprint.
    stopped = b"[NEST] stopped"
    if stopped in (work / "serial.log").read_bytes():
        raise RuntimeError("hosted compositor stopped before close")
    drag(109, 89)
    go(700, 500)
    witness("recursive-closed", lambda im: im.crop((95, 77, 585, 465)).getextrema()
            == tuple((v, v) for v in desktop))
    logged(stopped, count=2)
    print("RENDER-PROBE: recursive drag, leaf checkbox, blend, restore and subtree close PASS", flush=True)


def exercise_apps(qmp, vm, proof, work, deadline, mode):
    def witness(name, check):
        end = min(deadline, time.monotonic() + 4)
        shot = work / "apps.ppm"
        while True:
            check_guest(vm, proof)
            qmp.command("screendump", filename=str(shot), device="render-gpu", head=0, format="ppm")
            with Image.open(shot) as im:
                if im.size == SIZE and check(im):
                    im.save(work / f"{name}.png")
                    return im
            if time.monotonic() > end:
                raise RuntimeError(f"wrong desktop pixels: {name}")
            time.sleep(.08)

    def send(events):
        qmp.command("input-send-event", events=events)
        time.sleep(.05)

    def key(*keys):
        qmp.command("send-key", keys=[{"type": "qcode", "data": k} for k in keys], **{"hold-time": 60})
        time.sleep(.12)

    def move(dx, dy):
        send([{"type": "rel", "data": {"axis": axis, "value": value}}
              for axis, value in zip("xy", (dx, dy)) if value])

    for _ in range(11):
        move(-100, -100)
    x = y = 0

    def go(px, py):
        nonlocal x, y
        while (x, y) != (px, py):
            dx, dy = (min(100, max(-100, d)) for d in (px - x, py - y))
            move(dx, dy)
            x += dx
            y += dy

    def drag(px, py, dx=0, dy=0):
        go(px, py)
        for down in (True, False):
            send([{"type": "btn", "data": {"button": "left", "down": down}}])
            if down:
                go(px + dx, py + dy)

    def frame(im, enabled):
        # The 1x checkbox (show) and the 2x one (widget-timer) have no fully
        # covered mark pixel in common. Sample inside each mark, not its edge.
        marks = {im.getpixel((128, 164)), im.getpixel((130, 164))}
        return (im.getpixel((200, 99)) == ((92, 154, 232) if enabled else (82, 97, 116))
                and ((248, 250, 253) in marks if enabled else marks == {(44, 46, 52)}))

    def logged(*markers, count=1):
        while True:
            check_guest(vm, proof)
            log = (work / "serial.log").read_bytes()
            if all(log.count(marker) >= count for marker in markers):
                return
            if time.monotonic() >= deadline:
                raise RuntimeError(f"expected {count} occurrence(s) of {markers}")
            time.sleep(.05)

    if mode == "recursive":
        exercise_recursive(witness, drag, go, logged, work)
        return

    if mode in ("direct-editor", "home-recovery"):
        caret = (122, 172, 250)
        # Standalone app: 5px Motif border + 18px title above client (5,23).
        witness("direct", lambda im: im.getpixel((40, 12)) == (85, 136, 204)
                and im.getpixel((53, 55)) == caret)
        key("a")
        witness("direct-insert", lambda im: im.getpixel((61, 55)) == caret)
        return

    if mode.startswith("home"):
        sys.path.insert(0, str(Path(__file__).resolve().parent))
        from home_lifetime import HomePanel, editor_ink, exercise

        if mode.startswith("home-life-"):
            exercise(witness, drag, go, key, logged, mode)
            return
        ui = HomePanel(witness, drag, go, key)
        if mode == "home":
            exercise_home(ui, logged)
            return

        ui.desktop()
        caret = (122, 172, 250)
        if mode == "home-swap":
            nested = (256, 192)
            ui.choose("home-menu", "home")
            logged(b"[HOME] ready 720 512")
            witness("nested", lambda im: ui.panel(im, nested))
            catalog = ui.choose("monitor-menu", "mon")
            logged(b"[HOME] child 4 pages ")
            first = (12, 94, 184, 115)
            label = catalog.crop(first)
            witness("monitor", lambda im: ui.menu(im) and im.crop(first) != label)
            key("ret")  # Back to Apps closes the monitor popup.
            witness("monitor-closed", lambda im: not ui.menu(im))
            ui.choose("replace-menu", "rep")
            logged(b"[HOME] implementation 1")
            # The still-running nested desktop keeps the old menu and origin.
            ui.choose("pinned-menu", origin=nested)
            witness("pinned-editor", lambda im: im.getpixel((336, 320)) == caret)
            ui.close(nested)
            logged(b"[HOME] subtree retired")
            ui.choose("studio-menu")
            logged(b"[HOME] launch Image editor", b"[APPS] ready 0")
            witness("studio", lambda im: im.getpixel((28, 94)) == (50, 103, 186))
            return
        if mode == "home-rollback":
            logged(b"[HOME] implementation 1")
            ui.choose("studio-menu")
            logged(b"[APPS] ready 0")
            ui.choose("rollback-menu", "roll")
            logged(b"[HOME] implementation 0")
            ui.choose("home-menu")
            witness("rolled-back", lambda im: im.getpixel((80, 128)) == caret)
            return
        if mode == "home-default":
            logged(b"[HOME] implementation 0")
            ui.choose("home-menu")
            witness("original", lambda im: im.getpixel((80, 128)) == caret)
            key("shift", "a")
            logged(b"[APPS] saved 2")
            ui.choose("copy-menu", "copy")
            logged(b"[HOME] selected copy")
            ui.choose("revoke-menu", "rev")
            logged(b"[HOME] document revoked")
            ui.close((32, 96))
            logged(b"[APPS] closed 2")
            ui.choose("copied-menu")
            logged(b"[APPS] restored 2")
            key("shift", "b")
            logged(b"[APPS] saved 2", count=2)
            witness("copied", lambda im: im.getpixel((88, 128)) == caret)
            return
        if mode == "home-save":
            ui.choose("clone-menu", "clone")
            logged(b"[HOME] binding 4 1")
            ui.choose("lights-binding", "store")
            logged(b"[HOME] binding 2 0")
        ui.choose("editor-menu")
        logged(b"[APPS] ready 2")
        if mode == "home-restore":
            logged(b"[APPS] restored 2")
        else:
            if mode != "home-save":
                logged(b"[APPS] document denied 2")
            witness("fresh-editor", lambda im: im.getpixel((80, 128)) == caret)
            key("shift", "a")
            if mode == "home-save":
                logged(b"[APPS] saved 2")
        # A document restores content, not the prior instance's caret.
        text = (90, 128, 136, 144)
        if mode == "home-restore":
            saved, = work.parent.glob("home-save.*/outer-edit.png")
            with Image.open(saved) as reference:
                expected = reference.crop(text)
            outer = witness("outer-edit", lambda im: im.crop(text) == expected)
        else:
            outer = witness("outer-edit", lambda im: im.getpixel((88, 128)) == caret)
        ui.choose("private-menu", "priv")
        logged(b"[HOME] launch F# editor (private)")
        line = (80, 128, 192, 144)
        ink = editor_ink(outer, line)
        fresh = witness("private-clone", lambda im: im.getpixel((240, 208)) == caret
                        and editor_ink(im, line) == ink)
        assert outer.crop(text) != fresh.crop((250, 208, 296, 224))
        covered = fresh.crop(line)
        key("b")
        witness("clone-edit", lambda im: im.getpixel((248, 208)) == caret and im.crop(line) == covered)
        return

    if mode.startswith("pair-"):
        restored = mode == "pair-restore"
        off, on = (82, 97, 116), (92, 154, 232)

        def pair(im, left, right):
            return frame(im, left) and im.getpixel((560, 99)) == (on if right else off)

        witness("initial", lambda im: pair(im, restored, False))
        drag(230, 130)
        key("spc")
        witness("durable", lambda im: pair(im, not restored, False))
        drag(580, 130)
        key("spc")
        witness("private", lambda im: pair(im, not restored, True))
        key("esc")
        logged(b"[ENV] native exit", b"[ENV] private count=1")
        drag(230, 130)
        key("esc")
        logged(b"[DINAH] exit=0", b"[ENV] clients retired; modules unloaded",
               f"[ENV] durable count={2 if restored else 1}".encode())
        return

    if mode.startswith("web-"):
        restored = mode == "web-restore"
        mint, orange = (57, 213, 176), (255, 144, 72)

        def tile(im, right):
            return im.getpixel((336 if right else 176, 196)) == (orange if right else mint)

        witness("initial", lambda im: tile(im, restored))
        key("spc")
        witness("changed", lambda im: tile(im, not restored))
        logged(b"[WEB] saved " + (b"left" if restored else b"right"))
        if mode == "web-memory":
            key("spc")
            witness("private-left", lambda im: tile(im, False))
            logged(b"[WEB] saved left")
        key("esc")
        logged(b"[WEB] closed")
        return

    if mode in ("browser", "combined"):
        combined = mode == "combined"
        offset = 360 if combined else 0
        bg, mint, orange = (20, 35, 56), (57, 213, 176), (255, 144, 72)

        def tiles(im, left, right):
            return (im.getpixel((offset + 176, 196)) == left and im.getpixel((offset + 336, 196)) == right
                    and im.getpixel((offset + 256, 196)) == bg)

        witness("browser", lambda im: tiles(im, mint, bg) and (not combined or frame(im, False)))
        if combined:
            drag(600, 130)
        key("spc")
        witness("browser-moved", lambda im: tiles(im, bg, orange) and (not combined or frame(im, False)))
        key("s")
        witness("browser-shaded", lambda im: im.getpixel((offset + 256, 196)) == (10, 17, 28)
                and im.getpixel((offset + 316, 196)) == (127, 72, 36)
                and im.getpixel((offset + 336, 196)) == orange)
        key("s")
        witness("browser-unshaded", lambda im: tiles(im, bg, orange)
                and im.getpixel((offset + 316, 196)) == orange)
        if combined:
            drag(230, 130)
            key("spc")
            witness("dinah-focused", lambda im: tiles(im, bg, orange) and frame(im, True))
            drag(600, 130)
        key("spc")
        witness("browser-restored", lambda im: tiles(im, mint, bg) and (not combined or frame(im, True)))
        key("r")
        key("shift", "r")
        witness("browser-shift", lambda im: tiles(im, bg, orange) and (not combined or frame(im, True)))
        key("esc")
        witness("browser-closed", lambda im: im.getpixel((offset + 336, 196)) != orange
                and (not combined or frame(im, True)))
        print("WEB: live VM frames, Space round trip and close PASS", flush=True)
        if not combined:
            return
        drag(230, 130)
        key("spc")

    if mode in ("wisp", "combined"):
        witness("dinah", lambda im: frame(im, False))
        drag(128, 164)
        go(500, 300)
        witness("dinah-click", lambda im: frame(im, True))
        key("spc")
        witness("dinah-key", lambda im: frame(im, False))
        key("esc")
        witness("dinah-closed", lambda im: im.getpixel((200, 99)) != (82, 97, 116))
        log = work / "serial.log"
        while b"[DINAH] exit=0" not in log.read_bytes():
            check_guest(vm, proof)
            if time.monotonic() > deadline:
                raise RuntimeError("Dinah failed to exit")
            time.sleep(.05)
        print("WISP: Dinah pointer, keyboard, repaint and close PASS", flush=True)
        return

    sky, red = (175, 139, 155), (232, 88, 88)
    paper = (532, 82)
    if mode.startswith("apps-"):
        saved = mode not in ("apps-save", "apps-memory")
        def states(im, changed):
            return (im.getpixel((170, 162)) == (red if changed else sky)
                    and im.getpixel(paper) == ((255, 255, 255) if changed else (82, 97, 116))
                    and im.getpixel((669, 560)) == ((255, 209, 102) if changed else (37, 52, 74)))
        initial = witness("initial", lambda im: states(im, saved))
        # The second through sixth glyphs distinguish 'Amodule' from 'module'
        # regardless of the restored caret at column zero.
        text = (78, 432, 124, 448)
        reference = work.parent / "saved-text.png"
        if saved:
            with Image.open(reference) as expected:
                if (initial.crop(text).tobytes() == expected.tobytes()) != (mode == "apps-restore"):
                    raise RuntimeError("wrong restored document")
            if mode == "apps-restore":
                drag(840, 425)
                key("z")
                witness("undo", lambda im: im.getpixel((669, 560)) == (37, 52, 74))
                key("spc")
                witness("redo-move", lambda im: states(im, True))
            else:
                drag(68, 436)
                key("shift", "b")
                go(840, 590)
                witness("scratch", lambda im: im.crop(text).tobytes() != initial.crop(text).tobytes())
            return
        drag(120, 142, 80, 40)
        key("e")
        key("2")
        drag(594, 58)
        key("0")
        drag(68, 436)
        key("shift", "b" if mode == "apps-memory" else "a")
        drag(669, 560)
        go(840, 590)
        result = witness("edited", lambda im: states(im, True))
        logged(*(f"[APPS] saved {i}".encode() for i in range(4)))
        if result.crop(text).tobytes() == initial.crop(text).tobytes():
            raise RuntimeError("editor unchanged")
        if mode == "apps-save":
            result.crop(text).save(reference)
        return

    first = witness("desktop", lambda im: im.getpixel((170, 162)) == sky and
                    im.getpixel(paper) == (82, 97, 116) and im.getpixel((764, 82)) == (255, 255, 255))
    drag(120, 142, 80, 40)
    # The cursor at the drag endpoint covers the duplicate's bottom edge.
    go(260, 142)
    painted = witness("paint", lambda im: im.getpixel((170, 162)) == red)
    key("d")
    witness("duplicate", lambda im: im.getpixel((207, 189)) == red and im.getpixel((207, 189)) != painted.getpixel((207, 189)))
    key("z")
    witness("duplicate-undo", lambda im: im.crop((150, 150, 226, 210)) == painted.crop((150, 150, 226, 210)))
    key("z")
    witness("undo", lambda im: im.getpixel((170, 162)) == sky)
    key("y")
    witness("redo", lambda im: im.getpixel((170, 162)) == red)
    key("m")
    witness("mono", lambda im: set(im.crop((140, 150, 185, 175)).getdata()) == {(0, 0, 0), (255, 255, 255)})
    key("z")
    witness("mono-undo", lambda im: im.getpixel((170, 162)) == red)
    drag(594, 58)
    page = (684, 90, 844, 345)
    witness("chapter", lambda im: im.crop(page).tobytes() != first.crop(page).tobytes())
    key("0")
    witness("width", lambda im: im.getpixel(paper) == (255, 255, 255))
    key("b")
    marked = witness("bookmark", lambda im: im.getpixel((814, 48)) == (23, 109, 169))
    key("g")
    key("3")
    key("ret")
    witness("page-three", lambda im: im.getpixel((814, 48)) == (52, 70, 93)
            and im.crop(page) != marked.crop(page))
    key("j")
    witness("jump", lambda im: im.getpixel((814, 48)) == (23, 109, 169) and im.crop(page) == marked.crop(page))
    drag(68, 436)
    go(32, 410)
    caret = (122, 172, 250)
    witness("caret", lambda im: im.getpixel((68, 432)) == caret)
    key("shift", "a")
    witness("insert", lambda im: im.getpixel((76, 432)) == caret)
    key("ctrl", "z")
    witness("restored", lambda im: im.getpixel((68, 432)) == caret and im.getpixel((170, 162)) == red)
    key("ctrl", "f")
    for letter in "greet":
        key(letter)
    key("ret")
    witness("found", lambda im: (52, 76, 117) in im.crop((68, 464, 436, 496)).getdata())
    key("esc")
    witness("lights", lambda im: lights(im, False))
    drag(669, 560)
    go(840, 590)
    witness("lights-click", lambda im: lights(im, True))
    key("z")
    witness("lights-undo", lambda im: lights(im, False))
    key("spc")
    witness("lights-replay", lambda im: lights(im, True))
    key("r")
    witness("lights-reset", lambda im: lights(im, False))
    key("spc")
    witness("lights-key", lambda im: lights(im, True))
    key("q")
    def finder(im):
        for j in range(7):
            for i in range(7):
                edge = min(i, j, 6 - i, 6 - j)
                expected = (255, 255, 255) if edge == 1 else (0, 0, 0)
                if im.getpixel((651 + i * 7, 431 + j * 7)) != expected:
                    return False
        return True
    witness("qr", finder)
    key("esc")
    witness("qr-return", lambda im: lights(im, True))
    print("APPS: image drag/undo/redo, PDF page/fit width, F# insert/undo, Wasm click/reset/space PASS", flush=True)


def probe(qmp, vm, proof, work, mode, capture, deadline):
    while True:
        check_guest(vm, proof)
        missing = proof.missing()
        if not missing:
            break
        if time.monotonic() >= deadline:
            raise RuntimeError(f"missing serial proofs: {missing}")
        time.sleep(0.1)

    if mode in ("apps", "wisp", "browser", "combined", "direct-editor") or mode.startswith(("pair-", "apps-", "web-", "home")):
        reference = os.environ.get("WAYLAND_REFERENCE")
        if mode == "home" and reference:
            sys.path.insert(0, str(Path(__file__).resolve().parent))
            from composit_qmp import Desktop, compare, exercise
            desktop = Desktop(qmp, proof, work, deadline)
            exercise(desktop)
            compare(desktop, Path(reference))
        else:
            exercise_apps(qmp, vm, proof, work, deadline, mode)
        qmp.command("quit")
        if vm.wait(timeout=5) != 0:
            raise RuntimeError("QEMU failed on exit")
        proof.read()
        return

    qmp_shot = work / "qmp.ppm"
    shot = qmp_shot if capture == "qmp" else work / "screen.ppm"
    egl_scanout = load_egl_scanout() if capture == "egl" else None
    deadline_frame = min(deadline, time.monotonic() + 12)
    while True:
        check_guest(vm, proof)
        if capture == "qmp":
            qmp.command("screendump", filename=str(qmp_shot), device="render-gpu", head=0, format="ppm")
            mismatch = screen_error(shot, mode)
        elif capture == "egl":
            try:
                egl_scanout(shot)
            except (OSError, RuntimeError) as error:
                mismatch = f"no VNC frame: {error}"
            else:
                mismatch = screen_error(shot, mode)
        elif x11_capture(shot):
            mismatch = screen_error(shot, mode)
        else:
            mismatch = "QEMU's SDL window was not found"
        if mismatch is None:
            break
        if time.monotonic() >= deadline_frame:
            raise RuntimeError(f"{capture} scanout does not match: {mismatch}")
        time.sleep(0.2)
    # SDL GL scanout has a texture, not a QEMU software DisplaySurface.
    # The pixel check above samples the displayed X11 window in that mode. For
    # egl-headless it samples the frame that QEMU blits for its VNC listener.
    print(f"RENDER-PROBE: {capture} scanout RGB regions match ({shot})", flush=True)

    check_guest(vm, proof)
    if KEY in proof.seen:
        raise RuntimeError("nested key marker preceded QMP key injection")
    qmp.command("send-key", keys=[{"type": "qcode", "data": "a"}], **{"hold-time": 80})
    deadline_key = min(deadline, time.monotonic() + 10)
    while True:
        check_guest(vm, proof)
        if KEY in proof.seen:
            break
        if time.monotonic() >= deadline_key:
            raise RuntimeError("nested compositor did not deliver QMP key 'a'")
        time.sleep(0.1)
    if mode == "software":
        exercise_nested_window(qmp, vm, proof, work, deadline)
    elif mode == "recursive":
        exercise_apps(qmp, vm, proof, work, deadline, mode)
    qmp.command("quit")
    if vm.wait(timeout=5) != 0:
        raise RuntimeError(f"QEMU exited with status {vm.returncode} after quit")
    proof.read()


def main():
    mode, capture, limit, workdir, sockpath, *command = sys.argv[1:]
    work, sock = Path(workdir), Path(sockpath)
    serial = work / "serial.log"
    serial.touch()
    if capture == "egl":
        os.chdir(work)  # QEMU and egl_scanout both name scanout.sock relatively.
    deadline = time.monotonic() + int(limit)
    with serial.open("rb") as stream, (work / "qemu.log").open("wb") as log:
        vm = subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=log, stderr=log)
        try:
            proof = SerialProof(stream, mode)
            with socket.socket(socket.AF_UNIX) as channel:
                connect(channel, sock, vm, proof, deadline)
                channel.settimeout(5)
                with channel.makefile("rw", encoding="utf-8") as monitor:
                    probe(Qmp(monitor), vm, proof, work, mode, capture, deadline)
        finally:
            if vm.poll() is None:
                vm.terminate()
                try:
                    vm.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    vm.kill()
                    vm.wait()
            sock.unlink(missing_ok=True)
            if capture == "egl":
                Path("scanout.sock").unlink(missing_ok=True)
    print(f"RENDER-PROBE: PASS ({mode}; guest proofs, visible regions and QMP key; {work})")


def stop(_signal, _frame):
    raise KeyboardInterrupt


if __name__ == "__main__":
    signal.signal(signal.SIGTERM, stop)
    try:
        main()
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError, KeyboardInterrupt) as error:
        print(f"RENDER-PROBE: FAIL: {error or 'interrupted'} (logs: {sys.argv[4]})", file=sys.stderr)
        sys.exit(1)
