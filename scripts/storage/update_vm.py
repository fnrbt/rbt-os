#!/usr/bin/env python3
"""Update the running persistent guest to the current published release, through its own desktop.

  python3 scripts/storage/update_vm.py [--trial] GENERATION

Publish GENERATION with publish_desktop.py first. The guest must be running on a stable, older
generation, with the publisher's keys enrolled and 10.0.2.2:18764 as its package source.

The release is served from memory on 127.0.0.1 only while System Updates installs it. After the
staged slot is verified on the disk, the desktop's Restart boots the trial, which must confirm
itself. QEMU keeps running, whatever the result. An error undoes nothing: a staged trial stays
staged, and the boot selector falls back from a trial that is never confirmed.

--trial selects the trial guest instead of the main one.
"""
from collections import Counter
from contextlib import contextmanager, suppress
from dataclasses import replace
from http.server import BaseHTTPRequestHandler, HTTPServer
import argparse
import fcntl
import os
import re
import signal
import socket
import subprocess
import sys
import threading
import time

from installed_disk import PENDING, STABLE, Slot, read_state, verify_slot
from installed_ui import SETTLED, drive, read_log
from publish_desktop import check
from qemu_session import qmp
import publish_desktop as desktop

PORT = 18764
SOURCE = bytes((10, 0, 2, 2)) + PORT.to_bytes(2, 'big')  # QEMU's user network maps it to 127.0.0.1.
METADATA = ('manifest', 'manifest.sig', 'boot.manifest', 'boot.sig')
MAX_FILE = max(desktop.MAX_COMPOSITOR_OBJECT, desktop.MAX_GPU_RBO_OBJECT, desktop.MAX_APP_OBJECT)

REQUEST_SECONDS = 10
INSTALL_SECONDS = 420  # Download, import and a whole slot write.
RESTART_SECONDS = 120  # The clicks alone.
TRIAL_SECONDS = 180    # From the restart to the confirmed desktop.
SETTLE_SECONDS = 3     # For a late panic.

BOOT_START = 'RBT-SELECTOR: start\n'
PERSISTENT = '[APP-MGR] BlockPool ready (persistent FSCAPP-BLOCKS)\n'
DURABLE = re.compile(r'durable tried seq=0x[0-9A-Fa-f]+')
TRIAL_FAILED = re.compile(r'(?:KERNEL PANIC|\[PANIC\]|\[HOME-UPDATE\] confirmation withheld|'
                          r'\[UPDATES\] restart ok=0|persistent BlockPool unavailable|'
                          r'RBT-SELECTOR: (?:FAIL|rejecting|image returned))[^\n]*')


# ---- release ----------------------------------------------------------------

def load_release(root, generation):
    """Verify the current release and the guest's enrollment. Return {URL path: body} and its Slot."""
    with desktop.locked(fcntl.LOCK_SH):
        current = desktop.current_generation()
        check(generation == current >= 2, f'the current generation is {current}, not {generation}')
        desktop.check_keys(signing=False)
        for role in desktop.ROLES:
            enrolled = desktop.read(root / f'{role}.pub', 32, private=False)
            check(enrolled == desktop.read(desktop.KEYS / f'{role}.pub', 32),
                  f'{root}/{role}.pub is not the publisher\'s key')
        check(desktop.read(root / 'source.bin', len(SOURCE), private=False) == SOURCE,
              f'{root}/source.bin does not name 10.0.2.2:{PORT}')

        directory = desktop.GENERATIONS / str(generation)
        release = desktop.Release(directory, generation)
        check(release.indexed and release.apps, f'{directory}: not a version 2 release with an app catalog')
        files = {f'/{path}': desktop.read(directory / path, MAX_FILE) for path in release.paths}
    envelope = desktop.parse_envelope(files['/boot.manifest'], files['/manifest'], directory)
    return files, Slot(generation, envelope.length, envelope.digest, envelope.closure)


class Handler(BaseHTTPRequestHandler):
    timeout = REQUEST_SECONDS
    default_request_version = 'HTTP/1.0'  # Otherwise replies to malformed requests lack headers.

    def do_GET(self):
        # self.path has leading slashes collapsed, so take the path from the raw request line.
        match = re.fullmatch(r'GET (/[!-~]*) HTTP/1\.[01]', self.requestline)
        body = self.server.files.get(match[1]) if match else None  # Memory only, never the filesystem.
        if body is None:
            self.send_error(404)
            return
        self.send_response(200)
        self.send_header('Content-Type', 'application/octet-stream')
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        self.wfile.write(body)
        kind = match[1].split('/')[1]  # A metadata name, 'objects' or 'boot'.
        self.server.sent[kind] += 1
        self.server.sent_bytes[kind] += len(body)

    def log_message(self, *args):
        pass


class ReleaseServer(HTTPServer):
    """Serves one request at a time, as the guest sends them."""
    allow_reuse_port = False  # A second instance must fail to bind, not share the port.

    def __init__(self, files, port):
        self.files = files
        self.sent, self.sent_bytes = Counter(), Counter()  # Of completely written bodies only.
        self.lock, self.active, self.stopping = threading.Lock(), None, False
        super().__init__(('127.0.0.1', port), Handler)

    def finish_request(self, request, client_address):
        with self.lock:
            if self.stopping:
                return
            self.active = request
        try:
            super().finish_request(request, client_address)
        finally:
            with self.lock:
                self.active = None

    def handle_error(self, request, client_address):
        pass  # A broken transfer is not counted, and the guest reports it.

    def stop(self):
        """Cut off any request in progress and end serve_forever."""
        with self.lock:
            self.stopping = True
            if self.active:
                with suppress(OSError):
                    self.active.shutdown(socket.SHUT_RDWR)
        self.shutdown()

    def summary(self):
        return ', '.join(f'{sum(self.sent[kind] for kind in kinds)} {label} '
                         f'({sum(self.sent_bytes[kind] for kind in kinds)} bytes)'
                         for label, kinds in (('metadata', METADATA), ('objects', ('objects',)),
                                              ('EFI chunks', ('boot',))))


@contextmanager
def serving(files, port=PORT):
    server = ReleaseServer(files, port)
    try:
        with server:
            thread = threading.Thread(target=server.serve_forever, kwargs={'poll_interval': .1}, daemon=True)
            thread.start()
            try:
                yield server
            finally:
                server.stop()
                thread.join()
    finally:
        print(f'Release server closed. Sent {server.summary()}', flush=True)


def check_delivered(sent):
    """Objects and EFI chunks may all be reused from the guest's store, but never the signed metadata."""
    missing = [name for name in METADATA if not sent[name]]
    check(not missing, f'the guest never fetched {", ".join(missing)}')


# ---- disk -------------------------------------------------------------------

def verify_slots(disk, state):
    for index, slot in enumerate(state.slots):
        if slot.generation:
            verify_slot(disk, index, slot)


def check_stable(disk, generation):
    """Return the boot state, which must be stable and accept `generation`."""
    state = read_state(disk)
    check(state.phase == STABLE, f'{disk}: another trial is waiting: {state}')
    check(generation > state.high, f'generation {generation} is not newer than {state.high}, the highest accepted')
    verify_slot(disk, state.good, state.slots[state.good])
    return state


def check_pending(disk, before, slot):
    """Require exactly `slot` staged beside the untouched good slot. Return the boot state."""
    state = read_state(disk)
    slots = [slot, slot]
    slots[before.good] = before.slots[before.good]
    expected = replace(before, seq=state.seq, high=slot.generation, phase=PENDING, slots=tuple(slots))
    check(state == expected and state.seq > before.seq, f'{disk}: boot state is {state}, expected {expected}')
    verify_slots(disk, state)
    return state


def check_confirmed(disk, pending):
    """Require the staged slot to be the good one now, with both slots intact."""
    state = read_state(disk)
    expected = replace(pending, seq=state.seq, good=1 - pending.good, phase=STABLE)
    check(state == expected and state.seq > pending.seq, f'{disk}: boot state is {state}, expected {expected}')
    verify_slots(disk, state)


# ---- guest ------------------------------------------------------------------

def check_report(line, operation, active, trial, high, *states):
    """Require this exact successful System Updates report, in one of `states` and without a candidate."""
    expected = [f'[UPDATES] {operation} ok=1 active={active} trial={trial} high={high} state={state} candidate=0'
                for state in states]
    check(line in expected, f'guest reported {line!r}, expected {" or ".join(map(repr, expected))}')


def boot_start(log):
    """Return where the running boot starts in a log that may hold earlier ones."""
    start = log.rfind(BOOT_START)
    check(start >= 0, 'the serial log shows no boot')
    return start


def missing_evidence(log, pending, generation):
    """Return the next line that `log`, from the restart on, needs to prove the trial; None once it does.

    Raise if the trial failed, or if anything but one boot of the staged slot was started.
    """
    if failed := TRIAL_FAILED.search(log):
        raise RuntimeError(f'the trial boot failed: {failed[0]}')
    slot = 'AB'[1 - pending.good]
    check(log.count(BOOT_START) <= 1, 'the guest restarted again')
    check(set(re.findall(r'RBT-SELECTOR: starting slot (.)\n', log)) <= {slot}, 'the selector started the old slot')
    check(set(re.findall(r'\[BOOT\] active=(\d+) ', log)) <= {str(generation)}, 'the guest runs another generation')
    log = DURABLE.sub(lambda found: found[0].lower(), log)
    at = 0
    for line in ('[UPDATES] restarting\n',
                 BOOT_START,
                 f'RBT-SELECTOR: durable tried seq=0x{pending.seq + 1:016x}\n',
                 f'RBT-SELECTOR: starting slot {slot}\n',
                 PERSISTENT,
                 f'[BOOT] active={generation} trial={generation} high={generation} state=trial\n',
                 f'[UPDATES] confirm ok=1 active={generation} trial=0 high={generation} state=confirmed candidate=0\n',
                 '[HOME-UPDATE] ready\n'):
        found = log.find(line, at)
        if found < 0:
            return line.strip()
        at = found + len(line)
    return None


def watch_trial(stream, serial, start, pending, generation):
    """Wait for all the evidence after `start` in the serial log, then a quiet period."""
    deadline, settled = time.monotonic() + TRIAL_SECONDS, None
    while True:
        qmp(stream, 'query-status')  # Notices that QEMU has exited.
        missing = missing_evidence(read_log(serial)[start:], pending, generation)
        now = time.monotonic()
        if missing is None:
            settled = settled or now + SETTLE_SECONDS
            if now >= settled:
                return
        else:
            check(now < deadline, f'the trial boot timed out waiting for {missing!r}')
        time.sleep(.25)


def update(root, stream, generation):
    """Install `generation` in the guest in `root`, restart it and require the confirmed trial.

    `stream` is its negotiated QMP stream. The caller keeps other operations off the guest meanwhile.
    """
    disk, serial = root / 'disk.raw', root / 'serial.log'
    files, slot = load_release(root, generation)
    before = check_stable(disk, generation)
    active = before.slots[before.good].generation
    since = boot_start(read_log(serial))

    def check_unchanged(state):
        check(boot_start(read_log(serial)) == since, 'the guest restarted by itself')
        check(read_state(disk) == state, f'{disk}: the boot state changed unexpectedly')

    def approve_install(status):
        check_report(status, 'status', active, 0, before.high, *SETTLED)
        check_unchanged(before)

    def approve_restart(status):
        check_report(status, 'status', active, generation, generation, 'staged')
        check_unchanged(pending)

    print(f'Installing generation {generation} over {active}', flush=True)
    with serving(files) as server:
        installed = drive(stream, serial, 'update', time.monotonic() + INSTALL_SECONDS,
                          since=since, approve=approve_install)
    check_report(installed, 'install', active, generation, generation, 'staged')
    check_delivered(server.sent)
    pending = check_pending(disk, before, slot)
    print('Staged and verified. Restarting', flush=True)

    start = len(read_log(serial))
    restarted = drive(stream, serial, 'restart', time.monotonic() + RESTART_SECONDS,
                      since=since, approve=approve_restart)
    check(restarted == '[UPDATES] restarting', f'guest refused to restart: {restarted}')
    watch_trial(stream, serial, start, pending, generation)
    check_confirmed(disk, pending)
    print(f'Confirmed generation {generation} in slot {"AB"[1 - before.good]}; generation {active} is retained')


def main():
    os.umask(0o077)
    for signo in (signal.SIGINT, signal.SIGTERM, signal.SIGHUP):  # Unwind, which closes the server.
        signal.signal(signo, lambda number, _: sys.exit(128 + number))
    parser = argparse.ArgumentParser(description='Update the running persistent guest to the current release.')
    parser.add_argument('--trial', action='store_true', help='update the trial guest instead of the main one')
    parser.add_argument('generation', type=desktop.generation_number, metavar='GENERATION',
                        help='the current published generation')
    args = parser.parse_args()
    import persistent_vm  # Only the command needs it, not importers of `update`.

    root = persistent_vm.TRIAL if args.trial else persistent_vm.VM
    try:
        with persistent_vm.control(root) as stream:
            update(root, stream, args.generation)
    except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as error:
        sys.exit(f'error: {error}')


if __name__ == '__main__':
    main()
