"""Operate the desktop's System Updates popup with a real PS/2 pointer.

The caller owns QEMU, the negotiated QMP stream and the disk checks. Nothing here sends a
guest command: the serial log is only read, to learn what each click did.

The coordinates hold for a 1024x768 desktop with the default 12-item Apps catalog, no recorder
and an enrolled boot key. They come from user/home/OsPanel.fs and user/home/SystemUpdates.fs.
"""
import re
import time

from qemu_session import qmp

ACTIONS = ('update', 'rollback', 'restart', 'status', 'preview', 'stop-preview')

# Button centres in screen pixels.
APPS = (40, 13)             # 68x21 at (6, 3)
SYSTEM_UPDATES = (108, 356)  # Row 12 of the menu: 26 px rows from y=31, after 12 apps.
# The popup's origin is (6, 28). Each button is 184x34.
INSTALL = (110, 207)
ROLL_BACK = (302, 207)
REFRESH = (110, 249)
RESTART = (302, 249)
RESTART_NOW = (110, 249)    # Takes the place of Refresh while the restart question shows.
PREVIEW = (110, 291)
STOP_PREVIEW = (302, 291)

READY = re.compile(r'\[HOME-UPDATE\] ready\b')
STATUS = re.compile(r'\[UPDATES\] status ok=([01])[^\n]* state=(\w+)[^\n]*\n')
OPENED = re.compile(r'\[UPDATES\] panel open\n')
INSTALLED = re.compile(r'\[UPDATES\] install ok=[01][^\n]*\n')
PREVIEWED = re.compile(r'\[UPDATES\] preview ok=[01][^\n]*\n')
STOPPED = re.compile(r'\[UPDATES\] stop-preview ok=[01][^\n]*\n')
ROLLED_BACK = re.compile(r'\[UPDATES\] rollback ok=[01][^\n]*\n')
RESTARTING = re.compile(r'\[UPDATES\] (?:restarting\n|restart ok=0[^\n]*\n)')
PANIC = re.compile(r'KERNEL PANIC|\[PANIC\]')
# After a warm reset the kernel prints the last 12 lines of the previous boot (os/page.fs). They can
# hold an older end marker, so the last one within reach counts, but not one of the next boot: the
# selector's own lines are never in the kernel's log. Without any end, all the rest is replay.
_REPLAY_END = r'\[LOG\] ---- end of previous boot ----\n'
REPLAY = re.compile(r'\[LOG\] ---- previous boot \(#\d+\), last lines ----\n'
                    rf'(?:(?:(?!RBT-SELECTOR: start\n)[^\n]*\n){{0,12}}[^\n]*{_REPLAY_END}|.*?{_REPLAY_END}|.*)',
                    re.DOTALL)

# States that offer Install and Roll back, provided no trial generation is waiting.
SETTLED = ('ready', 'failed', 'confirmed', 'rollback')
STEP = 100          # Largest motion per event; a PS/2 packet holds 9 signed bits.
MOTION_SECONDS = .06
BUTTON_SECONDS = .15
RENDER_SECONDS = .5  # For a change that has no serial marker.
REPLY_SECONDS = 30   # For anything but the ready marker, an update or a rollback.


class Pointer:
    def __init__(self, stream, deadline):
        self.stream, self.deadline = stream, deadline
        for _ in range(11):  # Saturate both axes, wherever the pointer started.
            self.move(-STEP, -STEP)
        self.x = self.y = 0

    def send(self, seconds, *events):
        if time.monotonic() + seconds >= self.deadline:
            raise RuntimeError('installed UI: deadline elapsed during input')
        qmp(self.stream, 'input-send-event', events=list(events))
        time.sleep(seconds)

    def move(self, dx, dy):
        self.send(MOTION_SECONDS, *({'type': 'rel', 'data': {'axis': axis, 'value': value}}
                                    for axis, value in (('x', dx), ('y', dy)) if value))

    def click(self, target):
        while (self.x, self.y) != target:
            dx, dy = (max(-STEP, min(STEP, end - start)) for start, end in zip((self.x, self.y), target))
            self.move(dx, dy)
            self.x, self.y = self.x + dx, self.y + dy
        for down in (True, False):
            self.send(BUTTON_SECONDS, {'type': 'btn', 'data': {'button': 'left', 'down': down}})


def read_log(serial):
    """Return the serial log with every replay of a previous boot blanked.

    Blanking keeps the length, so an index into an earlier result stays valid as the log grows.
    """
    log = serial.read_bytes().decode('ascii', 'replace').replace('\r', '') if serial.exists() else ''
    return REPLAY.sub(lambda replay: re.sub(r'[^\n]', ' ', replay[0]), log)


def drive(stream, serial, action, deadline, *, since=0, approve=None):
    """Click Apps, System Updates, then `action`; return the serial line that proves it arrived.

    An action that the provider refuses still returns its line: the caller checks results.
    Raises if the popup does not offer the action. The serial log is never modified.
    `since` is where the running boot starts in read_log(serial), if the log holds earlier ones.
    `approve` is called with the popup's fresh status line just before the click, and may raise.
    """
    if action not in ACTIONS:
        raise ValueError(f'unknown System Updates action {action!r}')

    def wait(marker, what, start=since, seconds=None):
        """Return the first match at or after `start`."""
        end = deadline if seconds is None else min(deadline, time.monotonic() + seconds)
        while True:
            closed = None
            try:
                qmp(stream, 'query-status')  # Notices that QEMU has exited.
            except (OSError, RuntimeError, ValueError) as error:
                closed = error
            log = read_log(serial)  # After the query, so an exiting QEMU's last lines count.
            if panic := PANIC.search(log, since):
                raise RuntimeError(panic[0])
            if found := marker.search(log, start):
                return found
            if closed:
                raise RuntimeError(f'installed UI: QEMU went away before {what}: {closed}') from closed
            if time.monotonic() >= end:
                raise RuntimeError(f'installed UI: timed out waiting for {what}')
            time.sleep(.1)

    def click(target, marker, what, seconds=REPLY_SECONDS):
        start = len(read_log(serial))
        pointer.click(target)
        return wait(marker, what, start, seconds)

    # Ready follows the desktop's own startup status and any trial confirmation, so neither is
    # outstanding here. The popup's status below is the one that is checked.
    wait(READY, '[HOME-UPDATE] ready')
    time.sleep(RENDER_SECONDS)

    pointer = Pointer(stream, deadline)
    pointer.click(APPS)
    time.sleep(RENDER_SECONDS)
    before = len(read_log(serial))
    click(SYSTEM_UPDATES, OPENED, 'the System Updates popup')
    # Opening the popup refreshes the status. Its buttons stay disabled until the reply. The
    # request goes out before the open marker, so the provider's line may come first.
    status = wait(STATUS, 'the popup status', before, REPLY_SECONDS)
    # Refresh is offered in any state; the other buttons ignore clicks while disabled.
    if action != 'status' and (status[1] != '1' or status[2] == 'disabled'):
        raise RuntimeError(f'installed UI: update service is not usable: {status[0].strip()}')
    if action in ('preview', 'stop-preview') and ' candidate=' not in status[0]:
        raise RuntimeError(f'installed UI: no generation support: {status[0].strip()}')
    if action in ('update', 'rollback', 'preview') and (status[2] not in SETTLED or ' trial=0 ' not in status[0]):
        raise RuntimeError(f'installed UI: {action} is not offered: {status[0].strip()}')
    time.sleep(RENDER_SECONDS)
    if approve:
        approve(status[0].strip())

    if action == 'update':
        result = click(INSTALL, INSTALLED, 'the update result', None)
    elif action == 'preview':
        result = click(PREVIEW, PREVIEWED, 'the release preview', None)
    elif action == 'stop-preview':
        result = click(STOP_PREVIEW, STOPPED, 'preview cancellation')
    elif action == 'rollback':
        result = click(ROLL_BACK, ROLLED_BACK, 'the rollback result', None)
    elif action == 'status':
        result = click(REFRESH, STATUS, 'the refreshed status')
    else:
        pointer.click(RESTART)
        time.sleep(RENDER_SECONDS)
        result = click(RESTART_NOW, RESTARTING, 'the restart')
    return result[0].strip()
