#!/usr/bin/env python3
"""Open Machines on the running persistent desktop, refresh it with F5, and keep a screenshot.

  python3 -B scripts/storage/test_persistent_desktop.py [--trial] OUTPUT.png

The guest must be freshly booted, with no window open on its classic 1024x768 desktop. All input is real
PS/2, through QMP. Machines stays open. OUTPUT.png must not exist. Needs Pillow.
"""
from contextlib import chdir
from pathlib import Path
import argparse
import re
import sys
import tempfile
import time

from PIL import Image

from installed_ui import APPS, RENDER_SECONDS, Pointer, read_log
from qemu_session import qmp
import persistent_vm

sys.path.append(str(Path(__file__).resolve().parents[1]))
from composit_qmp import active
from d3d9_check import egl_scanout

SECONDS = 120        # For everything after the desktop is ready.
REPLY_SECONDS = 30
MACHINES_ROW = (108, 200)  # Zero-based row 6 of the Apps menu, as in test_environment_desktop.py.
BAR, EDGE = (214, 214, 208), (20, 20, 20)  # OsPanel.fs, classic theme.
FACE, PAPER, SELECTION = (0xd9, 0xd9, 0xd9), (0xff, 0xff, 0xff), (0x4a, 0x69, 0x84)  # MachinesWidgets.fs.
SNAPSHOT = r'\[machines\] snapshot\n'
FAILED = re.compile(r'[^\n]*(?:KERNEL PANIC|\[PANIC\]|RBT-SELECTOR: |\[machines\] rejected|\[MACHINES\] cannot|'
                    r'\[WINDOW\] (?:closed|[^\n]*FAIL))[^\n]*')


def check(condition, message):
    if not condition:
        raise RuntimeError(message)


def bare(image):
    """The panel without a window's tab, as in nt_lifecycle.py."""
    return image.getpixel((78, 27)) == EDGE and image.crop((78, 14, 380, 15)).getcolors() == [(302, BAR)]


def loaded(image, box):
    """Machines has the focus and shows its panes, text and a selected machine, as in machines.py."""
    shot = image.crop(box)
    colors = {color: count for count, color in shot.getcolors(1 << 20)}
    return (active(image, box[:2]) and colors.get(SELECTION, 0) > 2000 and
            colors.get(FACE, 0) + colors.get(PAPER, 0) > shot.width * shot.height // 2 and
            sum(shot.convert('L').histogram()[:64]) > 500)


def exercise(stream, serial, shot):
    """Launch and refresh Machines. Return the screenshot that shows it."""
    deadline = time.monotonic() + SECONDS
    begin = len(read_log(serial))

    def update():
        status = qmp(stream, 'query-status')['status']  # Also notices that QEMU has exited.
        log = read_log(serial)
        check(status == 'running', f'the guest is {status}')
        check(len(log) >= begin, 'the serial log was replaced')
        failed = FAILED.search(log, begin)
        check(not failed, failed and failed[0])
        return log

    def until(what, probe):
        end = min(deadline, time.monotonic() + REPLY_SECONDS)
        while not (found := probe(update())):
            check(time.monotonic() < end, f'timed out waiting for {what}')
            time.sleep(.2)
        return found

    def screen(accept):
        egl_scanout(shot)  # QMP has no surface to dump for a GL texture.
        with Image.open(shot) as file:
            image = file.convert('RGB')
        check(image.size == (1024, 768), f'the screen is {image.size}, not 1024x768')
        return image if accept(image) else None

    time.sleep(RENDER_SECONDS)
    until('a desktop without windows', lambda _: screen(bare))
    pointer = Pointer(stream, deadline)
    pointer.click(APPS)
    time.sleep(RENDER_SECONDS)
    start = len(update())
    pointer.click(MACHINES_ROW)
    for marker in (r'\[PANEL\] launch Machines\n', r'\[MACHINES\] software frame presented\n', SNAPSHOT):
        until(marker, lambda log: re.compile(marker).search(log, start))
    view = until('the Machines viewport', lambda log: re.compile(
        r'\[GFX\] guest viewport (\d+) (\d+) (\d+) (\d+)\n').search(log, start))
    x, y, width, height = map(int, view.groups())
    box = x, y, x + width, y + height
    check(box[2] <= 1024 and box[3] <= 768, f'Machines is partly off the screen: {box}')
    until('a painted Machines window', lambda _: screen(lambda image: loaded(image, box)))

    # The server only sends a snapshot on request, so a second one proves that F5 arrived.
    log = update()
    check(len(re.findall(SNAPSHOT, log[start:])) == 1, 'expected one snapshot before the refresh')
    start = len(log)
    qmp(stream, 'send-key', keys=[{'type': 'qcode', 'data': 'f5'}], **{'hold-time': 80})
    until('the refreshed snapshot', lambda log: re.compile(SNAPSHOT).search(log, start))
    time.sleep(RENDER_SECONDS)
    image = until('the refreshed Machines window', lambda _: screen(lambda image: loaded(image, box)))
    update()
    return image


def main():
    parser = argparse.ArgumentParser(description='Open and refresh Machines on the running persistent desktop.')
    parser.add_argument('--trial', action='store_true', help='use the trial guest')
    parser.add_argument('output', type=Path, metavar='OUTPUT.png', help='new screenshot; never overwritten')
    args = parser.parse_args()
    output = args.output.absolute()  # control may change the working directory.
    root = persistent_vm.TRIAL if args.trial else persistent_vm.VM
    try:
        check(output.parent.is_dir() and not output.exists(), f'{output}: must be a new file in an existing directory')
        with (tempfile.TemporaryDirectory(prefix='rbt-desktop-') as work, chdir(work),
              persistent_vm.control(root) as stream):
            Path('scanout.sock').symlink_to(root / 'desktop.sock')  # The name that egl_scanout connects to.
            image = exercise(stream, root / 'serial.log', Path(work) / 'screen.ppm')
        with output.open('xb') as file:
            image.save(file, format='PNG')
    except (OSError, RuntimeError, ValueError) as error:
        sys.exit(f'FAIL: {error}')
    print(f'PASS: Machines opened from the Apps menu and F5 refreshed it. Screenshot: {output}')


if __name__ == '__main__':
    main()
