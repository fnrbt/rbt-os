#!/usr/bin/env python3
"""KVM: preview a signed release, run both OS generations as machines, then update and roll back the host.

  python3 scripts/storage/test_environment_desktop.py OUTDIR

OUTDIR comes from `test_installed_boot.py prepare-generation --compositor FILE`: disk.raw with signed
generation 1 installed, package.pub, boot.pub and release g2/. A VM guest needs the signed compositor.
Prepare it without --retain-candidate: a retained generation 2 is previewed without any download, and
the first boot requires one.

Boot 1 has a network: System Updates downloads and previews g2, whose nested desktop must start
Notes 2 before the preview is stopped. Boot 2 is offline: the Machines window runs g1 and g2, each as a process, which must lose the keyboard to a
click on the desktop background and, once clicked again, show and save typed text, and as a VM, where
the counter of its nested Notes must change. It then creates two private machines from g1, cedar and
birch, saves a different note in each, and updates only cedar to g2.
The other boots are offline too. Boot 3 requires both notes, pixel for pixel, with cedar on g2 and birch
on g1, then rolls back only cedar. No boot so far may change RBT-BOOT. Boot 4 stages exactly the retained
g2, and boot 5 confirms it. On that host, boot 6 requires both machines still on g1 with their notes, and
boot 7 starts Notes 2. Boot 8 stages the rollback, boot 9 confirms g1 and boot 10 starts Notes 1. The
high-water mark must stay at 2, and both slots must keep their images.
Only a private copy of the disk is attached. It is kept in /tmp with the serial logs and screenshots.
Needs KVM, QEMU, setpriv and Pillow.
"""
from contextlib import ExitStack, chdir, contextmanager, suppress
from functools import partial
from pathlib import Path
import argparse
import fcntl
import os
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import time

# The storage modules come first: test_profile_boot then puts harness/hv ahead on sys.path.
from installed_disk import BOOT, MIB, PENDING, STABLE, Slot, read_state, verify_slot
from installed_ui import APPS, RENDER_SECONDS, STEP, STOP_PREVIEW, Pointer, drive
from qemu_session import qmp, qmp_session
from test_installed_boot import COMPOSITOR, METADATA, PERSISTENT, BootRelease, package_objects, regular
from test_installed_boot import boot as installed_boot, check_disk as check_transition
from test_package_boot import check, host_files, serving, stop
from test_profile_boot import Desktop

QEMU = '/usr/bin/qemu-system-x86_64'
LOCK = '/tmp/vst-qemu.lock'
LOCK_SECONDS = 180
PREVIEW_SECONDS = 420   # Boot, download and preview.
MACHINES_SECONDS = 1500  # Boot, eight guests and three changes to private machines.
INSTANCES_SECONDS = 600  # Boot, up to three guests and a rollback.
INSTALL_SECONDS = 300   # Boot and a whole slot write.
READY_SECONDS = 90
GUEST_SECONDS = 120     # From a launch to a painted guest.
REPLY_SECONDS = 30
PAINT_SECONDS = 8

READY = 'ok=1 active=1 trial=0 high=1 state=ready candidate=2'
PREVIEWED = f'[UPDATES] preview {READY}'
STOPPED = f'[UPDATES] stop-preview {READY}'
# Once staged, g2 is no longer a candidate.
STAGED = '[UPDATES] install ok=1 active=1 trial=2 high=2 state=staged candidate=0'
CONFIRMED = 'ok=1 active=2 trial=0 high=2 state=ready candidate=0'  # On any boot after the confirmation.
ROLLED_BACK = '[UPDATES] rollback ok=1 active=2 trial=1 high=2 state=rollback candidate=0'
MACHINES_ROW = (108, 200)  # Zero-based row 6 of the Apps menu.
# A nested VM's own serial lines start with [G<number>].
VIEWPORT = r'^(?!\[G\d+\]).*\[GFX\] guest viewport (\d+) (\d+) 960 600$'
RETIRED = r'\[RBT-MACHINE\] retired$'
NESTED = r'^\[G\d+\] .*'
# Any sign that a VM guest failed or ended. The host's own [RBT-NATIVE] lines, unlike the guest's, only
# report a refusal, a failure or the end of a guest.
GUEST_ENDED = (rf'{RETIRED}|^(?!\[G\d+\]).*\[RBT-NATIVE\] .*$|{NESTED}(?:\[RBT-NATIVE\] FAILED|'
               r'\[(?:NATIVE-DESKTOP|GUEST-NOTES|PKG-APP)\] FAIL|'
               r'\[GUEST-DESKTOP\] (?:FAIL|unavailable|no applications|closed)|\[NEST\] stopped).*$')
SNAPSHOT = r'\[machines\] snapshot$'
SELECT = {1: ('end',), 2: ('end', 'up')}  # The current OS is last, below the retained candidate.
ACTION = {'process': ('1', 'tab'), 'VM': ('1', 'tab', 'tab')}  # Overview, then its launch actions.
# The private machines, in creation order. They follow System Linux and dev-work, which every boot seeds.
# Counted from the top, because scratch-browse and the releases are below them.
PRIVATE = {'cedar': ('home', 'down', 'down'), 'birch': ('home', 'down', 'down', 'down')}
CREATE = ('n', 'shift+tab', 'ret')  # The last offer of the last source: a private machine from the current OS.
HISTORY = ('6', 'tab', 'ret')  # The History section's only offer. It asks to confirm, starting on Cancel.
GUEST = (960, 600)
BACKGROUND_Y = 740           # Bare desktop, below Machines and the guest. The bar is at the top.
FRAME = 8                    # Clearance for a window's frame below its content.

# The process guest, from user/components/environment/desktop.h. Boxes are relative to its window.
PAGE = (0, 72, *GUEST)       # Everything below the header. Columns off the screen read as black.
STATUS = (600, 30, 926, 52)  # Storage status, at the right of the header, up to its last pixel.
CARET = (94, 98, 96, 116)    # The caret of an empty note.
FOCUSED, UNFOCUSED = bytes.fromhex('3fa7a0'), bytes.fromhex('c3ced8')  # Caret colours.
CONTENT = (480, 300)         # Inside the page, where a click only focuses the window.
VERSION = (176, 34)          # Version of the signed pkg-notes: 5x7 glyphs at twice the size.
VERSION_COLOR = (0x9F, 0xD6, 0xD1)
DIGITS = {1: (0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E), 2: (0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F)}
UNUSED, SAVED = bytes.fromhex('8ec5ff'), bytes.fromhex('7bd8a4')  # Status colours.
INK = bytes.fromhex('1f2d3a')
TYPED = ('r', 'b', 't', 'ret', 'o', 's')
LINES = ((96, 100, 132, 114), (96, 124, 120, 138))  # The cells of "rbt" and "os".
ADVANCE, GLYPH = 12, 10      # Width of a cell, and of the glyph in it.

# Notes in the VM's nested desktop, from user/home/GuestDesktop.fs and user/apps/pkg_notes/App.fs.
NOTES = (210, 110)           # 540x380, centred in the guest.
CARD = (30, 222, 440, 265)   # "Persisted Counter: N", relative to Notes.
CARD_LABEL = 120             # The leftmost columns of the card, which hold only the label.
CARD_TEXT = bytes.fromhex('f4f7ff')
INCREMENT = (120, 310)       # "+1 Save to Blocks", relative to Notes. Clear of the card.

# The close button's centre, at the right of the title bar, relative to the guest. It is right of all
# checked content, so the guest must be on the screen up to the button's right edge.
CLOSE = (GUEST[0] - 12, -12)
VISIBLE = CLOSE[0] + 8
SAVED_PAGE = (0, PAGE[1], STATUS[2], PAGE[3])  # Comparable wherever the window opens.


# ---- disk and lock ----------------------------------------------------------

def selector(disk):
    """Return the whole RBT-BOOT partition, which holds both boot records."""
    _, _, start, size = BOOT
    with regular(disk).open('rb') as file:
        file.seek(start * MIB)
        data = file.read(size * MIB)
    check(len(data) == size * MIB, f'{disk}: truncated')
    return data


def check_disk(disk, before):
    check(selector(disk) == before, 'RBT-BOOT changed')
    state = read_state(disk)
    check((state.high, state.good, state.phase, state.slots[0].generation) == (1, 0, STABLE, 1),
          f'generation 1 is not installed and stable: {state}')
    for index, slot in enumerate(state.slots):
        if slot.generation:
            verify_slot(disk, index, slot)
    return state


def check_staged(disk, before, release):
    """Require g2 as the pending trial in slot B, and g1 untouched as the known-good slot A."""
    state = read_state(disk)
    check((state.high, state.good, state.phase) == (2, 0, PENDING), f'generation 2 is not pending: {state}')
    check(state.slots[0] == before.slots[0], f'staging changed slot A: {before.slots[0]} -> {state.slots[0]}')
    expected = Slot(2, release.length, release.digest, release.closure)
    check(state.slots[1] == expected, f'slot B is {state.slots[1]}, expected {expected}')
    for index, slot in enumerate(state.slots):
        verify_slot(disk, index, slot)


@contextmanager
def vm_lock():
    """Hold the host-wide QEMU lock, unless tools/build/b already holds a VM slot for us."""
    if os.environ.get('B_VM_HELD'):
        yield
        return
    with open(LOCK, 'a') as file:  # Not inherited by QEMU.
        end = time.monotonic() + LOCK_SECONDS
        while True:
            try:
                fcntl.flock(file, fcntl.LOCK_EX | fcntl.LOCK_NB)
                break
            except BlockingIOError:
                check(time.monotonic() < end, f'{LOCK} is still busy after {LOCK_SECONDS} s')
                time.sleep(.5)
        yield


# ---- boots ------------------------------------------------------------------

@contextmanager
def boot(root, label, seconds, network):
    """Cold boot the private disk. Yield (desktop, serial path); QEMU is gone on exit."""
    print(f'== {label}', flush=True)
    serial = root / f'{label}.log'
    # setpriv execs QEMU, which the kernel then kills if this process dies in any way.
    args = ['setpriv', '--pdeathsig', 'KILL', QEMU, '-machine', 'q35,accel=kvm',
            '-cpu', 'host', '-m', '6144', '-smp', '4', '-display', 'none', '-no-reboot',
            '-drive', 'if=pflash,format=raw,readonly=on,file=' + os.environ['OVMF_CODE'],
            '-drive', 'if=pflash,format=raw,file=vars.fd',
            '-drive', 'if=none,id=disk,file=disk.raw,format=raw',
            '-device', 'nvme,drive=disk,serial=INSTALLED,bootindex=1',
            '-vga', 'none', '-device', 'virtio-gpu-pci,xres=1024,yres=768',
            '-serial', f'file:{serial.name}', '-monitor', 'none',
            '-qmp', 'unix:qmp.sock,server=on,wait=off',
            '-fw_cfg', 'name=opt/rbt-os/desktop-home,string=1',
            '-fw_cfg', 'name=opt/fsc/start-profile,string=desktop',
            '-fw_cfg', 'name=opt/fsc/app-blocks,string=1',
            '-fw_cfg', 'name=opt/fsc/package-key,file=package.pub',
            '-fw_cfg', 'name=opt/fsc/boot-key,file=boot.pub', *network]
    with vm_lock(), ExitStack() as stack:
        (root / 'qmp.sock').unlink(missing_ok=True)
        stack.enter_context(chdir(root))  # qmp_session connects to a relative socket path.
        serial.touch()  # QEMU truncates this same file, so it can be opened already.
        reader = stack.enter_context(serial.open('rb'))
        output = stack.enter_context((root / f'{label}.qemu').open('wb'))
        proc = subprocess.Popen(args, stdout=output, stderr=subprocess.STDOUT)
        stack.callback(stop, proc)
        deadline = time.monotonic() + seconds
        desktop = None
        try:
            desktop = Desktop(proc, qmp_session(proc, stack, deadline), reader, deadline, root)
            yield desktop, serial
            desktop.update()  # A last check for a panic or an early exit.
        except Exception as error:
            if desktop:
                with suppress(Exception):
                    save(desktop.shot('screen'), root / f'{label}-failure.png')
            for path in (serial, root / f'{label}.qemu'):
                print(path.read_bytes()[-3000:].decode('ascii', 'replace'), file=sys.stderr)
            raise RuntimeError(f'{label}: {error}') from error


def save(image, path):
    image.save(path)
    print(f'   {path}', flush=True)


def guest_started(desktop, start, generation):
    """Require Notes of this generation in a VM's nested desktop. Fail as soon as the guest fails or ends."""
    def wait(marker):
        found = desktop.wait(rf'{NESTED}{marker}$|(?P<ended>{GUEST_ENDED})', start, GUEST_SECONDS)
        check(found['ended'] is None, f'the VM guest failed or ended before Notes started: {found[0]}')
        return found

    for marker in (r'\[NEST\] parent surface configured', r'\[GUEST-DESKTOP\] ready',
                   rf'\[GUEST-DESKTOP\] launched Notes {generation}'):
        wait(marker)
    version = wait(r'\[PKG-VERSION\] started version=(.*)(?=\n)')  # Not a partly written line.
    check(version[1] == str(generation), f'Notes started as version {version[1]}, expected {generation}')
    time.sleep(RENDER_SECONDS)
    desktop.update()
    ended = re.search(GUEST_ENDED, desktop.log[start:], re.M)
    check(not ended, f'the VM guest failed or ended after Notes started: {ended and ended[0]}')


def stop_preview(desktop):
    """Click Stop preview in the open popup. The machine must retire before the success report."""
    pointer = Pointer(desktop.stream, desktop.deadline)
    time.sleep(.5)  # The popup enables the button after the preview's reply.
    start = desktop.update()
    pointer.click(STOP_PREVIEW)
    stopped = desktop.wait(r'\[UPDATES\] stop-preview ok=.*$', start, REPLY_SECONDS)
    check(stopped[0] == STOPPED, f'stop-preview reported {stopped[0]!r}, expected {STOPPED!r}')
    check(re.search(RETIRED, desktop.log[start:stopped.start()], re.M),
          'stop-preview reported success before the machine retired')


def preview(root, release):
    """Click Try this release, with the signed release on the network, then Stop preview."""
    with serving(release) as server:
        # Network order: IPv4 address, then TCP port.
        (root / 'source.bin').write_bytes(bytes((10, 0, 2, 2)) + server.server_port.to_bytes(2, 'big'))
        network = ['-netdev', 'user,id=net,ipv6=off', '-device', 'virtio-net-pci,netdev=net,romfile=',
                   '-fw_cfg', 'name=opt/fsc/package-source,file=source.bin']
        with boot(root, '01-preview', PREVIEW_SECONDS, network) as (desktop, serial):
            result = drive(desktop.stream, serial, 'preview', desktop.deadline)
            check(result == PREVIEWED, f'preview reported {result!r}, expected {PREVIEWED!r}')
            desktop.update()
            started = re.findall(r'\[RBT-MACHINE\] started (.*)$',
                                 desktop.log[:desktop.log.index(PREVIEWED)], re.M)
            check(started == ['VM 2'], f'machines started before the preview report: {started}, expected VM 2')
            # The report only means that the VM was launched: its guest may still reject the image. No other
            # machine ran in this boot, so the whole log is searched, including lines before the report.
            guest_started(desktop, 0, 2)
            save(desktop.shot('screen'), root / '01-preview.png')
            stop_preview(desktop)
            time.sleep(RENDER_SECONDS)
            save(desktop.shot('screen'), root / '01-stopped.png')
    bad = [request for request in server.requests if request[0] != 'GET' or request[2] != 200]
    check(not bad, f'unsuccessful requests: {bad}')
    missing = METADATA - {path for _, path, _ in server.requests}
    check(not missing, f'signed metadata was never requested: {sorted(missing)}. '
                       'Does the fixture already retain generation 2? Then nothing is downloaded')


# ---- machines ---------------------------------------------------------------

def press(desktop, *keys):
    """Press each key, or chord such as 'shift+tab', in turn."""
    for key in keys:
        chord = [{'type': 'qcode', 'data': code} for code in key.split('+')]
        qmp(desktop.stream, 'send-key', keys=chord, **{'hold-time': 80})
        time.sleep(.35)  # The release, then a repaint.


def accepted(desktop, start, seconds=REPLY_SECONDS):
    """Require success from the command sent after `start`, then the catalog that follows its reply.

    Machines ignores commands, F5 included, until that catalog.
    """
    reply = desktop.wait(r'\[machines\] (accepted|rejected)$', start, seconds)
    check(reply[1] == 'accepted', 'Machines rejected the command')
    desktop.wait(SNAPSHOT, reply.end(), REPLY_SECONDS)


def aim(pointer, target):
    """Move without clicking, so that pictures before and after a click have the same cursor."""
    while (pointer.x, pointer.y) != target:
        dx, dy = (max(-STEP, min(STEP, end - start)) for start, end in zip((pointer.x, pointer.y), target))
        pointer.move(dx, dy)
        pointer.x, pointer.y = pointer.x + dx, pointer.y + dy


def painted(desktop, box, accept, what, seconds=PAINT_SECONDS):
    """Return the first screenshot whose `box` is accepted and then steady."""
    end = min(desktop.deadline, time.monotonic() + seconds)
    last, count = None, 0
    while time.monotonic() < end:
        desktop.update()
        image = desktop.shot('screen')
        shot = image.crop(box)
        count = count + 1 if last == shot.tobytes() else 1
        last = shot.tobytes()
        if count >= 3 and accept(shot):
            return image
        time.sleep(.25)
    raise RuntimeError(f'{what} did not appear within {seconds} s')


def shows_version(window, generation):
    """Whether the process guest's header shows exactly this one-digit pkg-notes version."""
    left, top = VERSION
    for row, bits in enumerate(DIGITS[generation]):
        for column in range(11):  # The digit, then an empty cell.
            lit = column < 5 and bool(bits >> (4 - column) & 1)
            if (window.getpixel((left + 2 * column, top + 2 * row)) == VERSION_COLOR) != lit:
                return False
    return True


def shows_header(window, generation, color):
    """Whether the header shows this pkg-notes version and only this status colour."""
    status = window.crop(STATUS).tobytes()
    return (shows_version(window, generation)
            and [known for known in (UNUSED, SAVED) if status.count(known) > 100] == [color])


def inked(window, box):
    return window.crop(box).tobytes().count(INK) > 20


def empty(window, generation, caret):
    """Whether the note is empty and never saved, with a caret of this colour."""
    shown = window.crop(CARET)
    return (shows_header(window, generation, UNUSED) and not any(inked(window, line) for line in LINES)
            and shown.tobytes() == caret * (shown.width * shown.height))


def focus(pointer, origin):
    """Focus a process guest by its header, which ignores clicks, and leave the pointer there.

    Return the window's box and that point. The guest has no serial, so only pixels count.
    """
    x, y = origin
    rest = x + 480, y + 16
    pointer.click(rest)
    return (x, y, x + GUEST[0], y + GUEST[1]), rest


def blank_note(root, name, desktop, box, generation):
    """Require a focused note that is empty and never saved. Return the screenshot."""
    image = painted(desktop, box, lambda window: empty(window, generation, FOCUSED),
                    f'an empty note with pkg-notes version {generation}', GUEST_SECONDS)
    save(image, root / f'{name}-blank.png')
    return image


def exercise_process(root, name, desktop, pointer, start, origin, generation):
    """Take the focus away and back, type into the guest's note, then erase it."""
    x, y = origin
    check(y + GUEST[1] + FRAME <= BACKGROUND_Y, f'the guest window at {x} {y} covers the background to click')
    box, rest = focus(pointer, origin)

    def page(window):
        return window.crop(PAGE).tobytes()

    blank = page(blank_note(root, name, desktop, box, generation).crop(box))

    # A click on the background leaves no window focused, so a key must not reach the note.
    pointer.click((x + CONTENT[0], BACKGROUND_Y))
    image = painted(desktop, box, lambda window: empty(window, generation, UNFOCUSED), 'the note without focus')
    unfocused = page(image.crop(box))
    press(desktop, 'x')
    image = painted(desktop, box,
                    lambda window: empty(window, generation, UNFOCUSED) and page(window) == unfocused,
                    'the note without focus, unchanged by a key')
    save(image, root / f'{name}-unfocused.png')

    # Focus it by its content this time, then move the pointer off the page without a click.
    pointer.click((x + CONTENT[0], y + CONTENT[1]))
    aim(pointer, rest)
    painted(desktop, box, lambda window: empty(window, generation, FOCUSED) and page(window) == blank,
            'the empty note, focused again')

    press(desktop, *TYPED)
    image = painted(desktop, box, lambda window: shows_header(window, generation, SAVED)
                    and all(inked(window, line) for line in LINES) and page(window) != blank,
                    'the typed text, saved')
    save(image, root / f'{name}-typed.png')

    press(desktop, *['backspace'] * len(TYPED))
    image = painted(desktop, box, lambda window: shows_header(window, generation, SAVED) and page(window) == blank,
                    'the empty note, restored by Backspace')
    save(image, root / f'{name}-erased.png')


def saved_note(window, generation, text):
    """Whether the note is saved and its first line fills exactly the cells of `text`."""
    left, top, _, bottom = LINES[0]
    cells = [inked(window, (x, top, x + GLYPH, bottom))
             for x in range(left, left + ADVANCE * (len(text) + 1), ADVANCE)]
    return shows_header(window, generation, SAVED) and cells == [True] * len(text) + [False]


def write_note(text, root, name, desktop, pointer, start, origin, generation):
    """Require a note that was never saved, type `text` in it, and return the pixels of the saved page."""
    box, _ = focus(pointer, origin)
    blank_note(root, name, desktop, box, generation)
    press(desktop, *text)
    image = painted(desktop, box, lambda window: saved_note(window, generation, text), f'the note {text!r}, saved')
    save(image, root / f'{name}-saved.png')
    return image.crop(box).crop(SAVED_PAGE).tobytes()


def reopen_note(text, saved, root, name, desktop, pointer, start, origin, generation):
    """Require exactly the page that write_note returned, without typing anything."""
    box, _ = focus(pointer, origin)
    image = painted(desktop, box, lambda window: saved_note(window, generation, text)
                    and window.crop(SAVED_PAGE).tobytes() == saved,
                    f'the unchanged note {text!r} with pkg-notes version {generation}', GUEST_SECONDS)
    save(image, root / f'{name}-reopened.png')


def exercise_vm(root, name, desktop, pointer, start, origin, generation):
    """Change the counter of the Notes window in the guest's own desktop."""
    guest_started(desktop, start, generation)

    x, y = origin[0] + NOTES[0], origin[1] + NOTES[1]
    card = x + CARD[0], y + CARD[1], x + CARD[2], y + CARD[3]

    def filled(shot):
        return shot.tobytes().count(CARD_TEXT) > 100

    # The pointer rests on the button, outside the card, in both pictures.
    button = x + INCREMENT[0], y + INCREMENT[1]
    aim(pointer, button)
    image = painted(desktop, card, filled, 'the Notes counter', GUEST_SECONDS)
    save(image, root / f'{name}-before.png')
    old = image.crop(card)

    pointer.click(button)
    image = painted(desktop, card, lambda shot: filled(shot) and shot.tobytes() != old.tobytes(),
                    'a changed Notes counter')
    save(image, root / f'{name}-after.png')
    label = 0, 0, CARD_LABEL, old.height
    check(image.crop(card).crop(label).tobytes() == old.crop(label).tobytes(),
          'the whole Notes card changed, not only its counter')


EXERCISE = {'process': exercise_process, 'VM': exercise_vm}


def run_machine(root, desktop, pointer, name, select, generation, mode, exercise):
    """Launch the machine that the keys `select` choose, exercise it and close it. Return the exercise's result."""
    print(f'-- {name}: generation {generation} as a {mode}', flush=True)
    press(desktop, *select, *ACTION[mode])
    screen = desktop.shot('screen')
    save(screen, root / f'{name}-machines.png')

    start = desktop.update()
    press(desktop, 'ret')
    desktop.wait(rf'\[RBT-MACHINE\] started {mode} {generation}$', start, GUEST_SECONDS)
    accepted(desktop, start)
    viewport = desktop.wait(VIEWPORT, start, GUEST_SECONDS)
    x, y = int(viewport[1]), int(viewport[2])
    check(y >= 21 and x + VISIBLE <= screen.width and y + GUEST[1] <= screen.height,
          f'a required part of the guest window is clipped at {x} {y}')
    result = exercise(root, name, desktop, pointer, start, (x, y), generation)
    desktop.update()
    check(not re.search(RETIRED, desktop.log[start:], re.M), 'the machine retired by itself')

    start = desktop.update()
    pointer.click((x + CLOSE[0], y + CLOSE[1]))
    retired = desktop.wait(RETIRED, start, REPLY_SECONDS)
    if mode == 'VM':  # A process guest has neither a nested compositor nor serial.
        check(re.search(r'\[NEST\] stopped$', desktop.log[start:retired.start()], re.M),
              'the VM retired before its nested desktop reported that it stopped')
    time.sleep(RENDER_SECONDS)  # The focus returns to Machines.
    start = desktop.update()
    press(desktop, 'f5')
    desktop.wait(SNAPSHOT, start, REPLY_SECONDS)
    return result


@contextmanager
def machines_window(root, label, seconds):
    """Cold boot offline and open Machines from the Apps menu. Yield (desktop, pointer)."""
    with boot(root, label, seconds, ['-nic', 'none']) as (desktop, _):
        desktop.wait(r'\[MACHINES\] delegated RBT-OS$', 0, READY_SECONDS)
        desktop.wait(r'\[HOME-UPDATE\] ready$', 0, READY_SECONDS)
        time.sleep(RENDER_SECONDS)
        pointer = Pointer(desktop.stream, desktop.deadline)
        pointer.click(APPS)
        time.sleep(RENDER_SECONDS)
        start = desktop.update()
        pointer.click(MACHINES_ROW)
        desktop.wait(r'\[MACHINES\] software frame presented$', start, REPLY_SECONDS)
        window = desktop.wait(r'\[GFX\] guest viewport \d+ (\d+) \d+ (\d+)$', start, REPLY_SECONDS)
        check(int(window[1]) + int(window[2]) + FRAME <= BACKGROUND_Y, 'Machines covers the background to click')
        desktop.wait(SNAPSHOT, start, REPLY_SECONDS)
        time.sleep(RENDER_SECONDS)
        yield desktop, pointer


def reopen(root, desktop, pointer, name, machine, generation, pages):
    run_machine(root, desktop, pointer, name, PRIVATE[machine], generation, 'process',
                partial(reopen_note, machine, pages[machine]))


def create_machine(root, desktop, machine):
    """Create a private machine from the current OS. Machines then selects it."""
    print(f'-- new private machine {machine}', flush=True)
    press(desktop, *CREATE, *machine, 'tab')
    save(desktop.shot('screen'), root / f'02-{machine}-create.png')
    start = desktop.update()
    press(desktop, 'ret')
    accepted(desktop, start, GUEST_SECONDS)
    time.sleep(RENDER_SECONDS)


def change_history(root, desktop, name, machine):
    """Take the only offer in a private machine's History, and confirm it."""
    print(f'-- {name}', flush=True)
    press(desktop, *PRIVATE[machine], *HISTORY, 'tab')
    save(desktop.shot('screen'), root / f'{name}-confirm.png')
    start = desktop.update()
    press(desktop, 'ret')
    accepted(desktop, start, GUEST_SECONDS)
    time.sleep(RENDER_SECONDS)
    save(desktop.shot('screen'), root / f'{name}-done.png')


def machines(root):
    """Run both releases, then create the private machines. Return the page saved in each, by name."""
    pages = {}
    with machines_window(root, '02-machines', MACHINES_SECONDS) as (desktop, pointer):
        for generation, select in SELECT.items():
            for mode in ACTION:
                run_machine(root, desktop, pointer, f'02-g{generation}-{mode.lower()}', select, generation,
                            mode, EXERCISE[mode])
        for machine in PRIVATE:
            create_machine(root, desktop, machine)
            # Its note is its own name. No selection keys: creating it must have selected it.
            pages[machine] = run_machine(root, desktop, pointer, f'02-{machine}-write', (), 1, 'process',
                                         partial(write_note, machine))
        check(len(set(pages.values())) == len(PRIVATE), 'the private machines show the same page')
        for machine in PRIVATE:
            reopen(root, desktop, pointer, f'02-{machine}-again', machine, 1, pages)
        change_history(root, desktop, '02-cedar-update', 'cedar')
    return pages


def instances(root, label, generations, pages, roll_back=None):
    """Require each private machine's generation and note after a cold boot. Then roll one back to g1, if named."""
    with machines_window(root, label, INSTANCES_SECONDS) as (desktop, pointer):
        for machine, generation in generations.items():
            reopen(root, desktop, pointer, f'{label}-{machine}', machine, generation, pages)
        if roll_back:
            change_history(root, desktop, f'{label}-{roll_back}-rollback', roll_back)
            reopen(root, desktop, pointer, f'{label}-{roll_back}-after', roll_back, 1, pages)


# ---- host update and rollback -----------------------------------------------

def stage(root, label, action, status, expected):
    """Click Install update or Roll back offline, which stages a retained generation. Nothing restarts."""
    with boot(root, label, INSTALL_SECONDS, ['-nic', 'none']) as (desktop, serial):
        result = drive(desktop.stream, serial, action, desktop.deadline)
        desktop.update()
        # The desktop asks at startup, and the popup when it opens.
        statuses = re.findall(r'\[UPDATES\] status (.*)$', desktop.log, re.M)
        check(set(statuses) == {status}, f'status before the {action} was {statuses}, expected {status!r}')
        check(result == expected, f'{action} reported {result!r}, expected {expected!r}')
        time.sleep(RENDER_SECONDS)
        save(desktop.shot('screen'), root / f'{label}.png')


def host_boot(root, label, active, states, record, **options):
    """Run test_installed_boot's offline boot under the VM lock.

    It checks which slot the selector starts, that a trial is durably recorded first, the reported
    states, the boot record, and that both slots keep their descriptors and images.
    """
    with vm_lock():
        installed_boot(root, label, active, states, record, generation=True, **options)


def host_notes(root, label, active, record):
    """Start the host's own Notes, which must report the version of generation `active`."""
    host_boot(root, label, active, [(0, 2, 'ready')], record, marker=PERSISTENT, notes=label)


def update_host(root, disk, installed, release, pages):
    """Stage and confirm g2, then roll back to g1 and confirm that. Everything is offline."""
    stage(root, '04-install', 'update', READY, STAGED)
    check_staged(disk, installed, release)
    slots = read_state(disk).slots

    host_boot(root, '05-confirm-g2', 2, [(2, 2, 'trial'), (0, 2, 'confirmed')], (2, 1, STABLE))
    confirmed = selector(disk)
    instances(root, '06-instances', {'cedar': 1, 'birch': 1}, pages)
    check(selector(disk) == confirmed, 'running private machines changed RBT-BOOT')
    host_notes(root, '07-notes-g2', 2, (2, 1, STABLE))

    before = read_state(disk)
    stage(root, '08-rollback', 'rollback', CONFIRMED, ROLLED_BACK)
    check_transition(disk, before, (2, 1, PENDING), None, False)
    host_boot(root, '09-confirm-g1', 1, [(1, 2, 'trial'), (0, 2, 'confirmed')], (2, 0, STABLE))
    host_notes(root, '10-notes-g1', 1, (2, 0, STABLE))
    check(read_state(disk).slots == slots, 'the update and rollback changed the identity of a slot')


def main():
    parser = argparse.ArgumentParser(
        description='Preview a signed release, run both OS generations as machines, then update and roll back '
                    'the host.')
    parser.add_argument('out', type=Path, metavar='OUTDIR',
                        help='fixture from test_installed_boot.py prepare-generation --compositor FILE, without '
                             '--retain-candidate: disk.raw, package.pub, boot.pub and g2/. Only a copy is booted')
    args = parser.parse_args()
    os.umask(0o077)
    for signo in (signal.SIGTERM, signal.SIGHUP):  # Unwind, which stops QEMU.
        signal.signal(signo, lambda number, _: sys.exit(128 + number))
    out = args.out.absolute()
    for name in ('disk.raw', 'package.pub', 'boot.pub'):
        regular(out / name)
    release = BootRelease(out / 'g2', 2)
    check(COMPOSITOR in package_objects(release), f'{out}: prepare the fixture with --compositor')
    host_files()

    root = Path(tempfile.mkdtemp(prefix='rbt-environment-', dir='/tmp')).resolve()
    print(f'Evidence: {root}', flush=True)
    disk = root / 'disk.raw'
    subprocess.run(['cp', '--sparse=always', '--reflink=auto', '--', str(out / 'disk.raw'), str(disk)], check=True)
    disk.chmod(0o600)  # cp copies the mode, and the source may be read-only.
    for name in ('package.pub', 'boot.pub'):
        shutil.copyfile(out / name, root / name)
    shutil.copyfile(os.environ['OVMF_VARS'], root / 'vars.fd')

    before = selector(disk)
    check_disk(disk, before)
    preview(root, release)
    check_disk(disk, before)
    pages = machines(root)
    check_disk(disk, before)
    instances(root, '03-instances', {'cedar': 2, 'birch': 1}, pages, roll_back='cedar')
    installed = check_disk(disk, before)
    update_host(root, disk, installed, release, pages)
    print('PASS: signed preview started and stopped; g1 and g2 ran as process and VM; private machines kept '
          'their own notes and OS history across cold boots; RBT-BOOT unchanged until g2 was staged offline; '
          f'the host confirmed g2, then rolled back to g1. Evidence: {root}')


if __name__ == '__main__':
    main()
