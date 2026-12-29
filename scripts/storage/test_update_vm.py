#!/usr/bin/env python3
"""Check update_vm.py's release checks, server, disk checks and trial evidence. Nothing is booted.

    python3 scripts/storage/test_update_vm.py

Needs OpenSSL 3, but not .NET or QEMU. Throwaway keys, a tiny signed release and a sparse disk live
in a temporary directory, to which publish_desktop's fixed paths are redirected. Servers use
ephemeral loopback ports.
"""
from dataclasses import replace
from http.client import HTTPConnection
from pathlib import Path
from unittest import mock
import os
import shutil
import socket
import struct
import tempfile
import time
import unittest

from installed_disk import (BOOT, MIB, PENDING, RECORD_SECTORS, SLOTS, STABLE, TRIED, Slot, State, encode_state,
                            read_state)
from installed_ui import SETTLED, read_log
import publish_desktop as desktop
import test_publish_executable as fixtures
import update_vm

IMAGE = bytes(2 * desktop.CHUNK) + fixtures.efi(2)  # Two equal chunks, then a short one.
OLD_IMAGE = fixtures.efi(1)


def setUpModule():
    unittest.addModuleCleanup(os.umask, os.umask(0o077))


def slot_of(generation, image):
    return Slot(generation, len(image), bytes.fromhex(desktop.sha256(image)), bytes([generation]) * 32)


OLD, NEW = slot_of(1, OLD_IMAGE), slot_of(2, IMAGE)
BEFORE = State(seq=2, high=1, good=0, phase=STABLE, slots=(OLD, Slot()))
STAGED = State(seq=3, high=2, good=0, phase=PENDING, slots=(OLD, NEW))
CONFIRMED = State(seq=5, high=2, good=1, phase=STABLE, slots=(OLD, NEW))


class ReleaseTest(fixtures.Fixture):
    def setUp(self):
        super().setUp()
        releases = self.root / 'releases'
        self.patch(mock.patch.multiple(
            desktop, SHARE=self.root, KEYS=self.keys, RELEASES=releases, GENERATIONS=releases / 'generations',
            CURRENT=releases / 'current', BOOTSTRAP=self.root / 'bootstrap.sha256'))
        self.release = desktop.GENERATIONS / '2'
        self.write_release()
        desktop.CURRENT.symlink_to('generations/2')
        self.guest = self.root / 'guest'
        self.guest.mkdir()
        for role in desktop.ROLES:
            shutil.copyfile(self.keys / f'{role}.pub', self.guest / f'{role}.pub')
        (self.guest / 'source.bin').write_bytes(update_vm.SOURCE)

    def write_release(self):
        """Write generation 2 as package-release does, signed with the throwaway keys."""
        notes = fixtures.bundle()
        listed = fixtures.catalog(fixtures.notes_entry(notes))
        objects, entries = {}, b''
        for name, entrypoints, filename, data in (('pkg-notes', ('app.rbo',), 'app.rbo', notes),
                                                  ('rbt-apps', (), 'apps.bin', listed)):
            version = fixtures.content(data)
            blob, digest = fixtures.package(name, entrypoints, filename, data, version=version)
            objects[digest] = blob
            entries += (bytes([len(name)]) + name.encode() + bytes([len(version)]) + version.encode()
                        + digest.encode() + struct.pack('<I', len(blob)))
        target = desktop.TARGET.encode()
        manifest = (b'RBT-RELEASE:' + struct.pack('<Iq', 1, 2) + bytes([len(target)]) + target
                    + struct.pack('<I', len(objects)) + entries)

        for name in ('objects', 'boot'):
            (self.release / name).mkdir(parents=True)
        for digest, blob in objects.items():
            (self.release / 'objects' / digest).write_bytes(blob)
        for i in range(desktop.chunk_count(len(IMAGE))):
            (self.release / 'boot' / str(i)).write_bytes(IMAGE[i * desktop.CHUNK:(i + 1) * desktop.CHUNK])
        (self.release / 'manifest').write_bytes(manifest)
        (self.release / 'boot.manifest').write_bytes(fixtures.boot_envelope(manifest, IMAGE))
        for role, message, signature in (('package', 'manifest', 'manifest.sig'),
                                         ('boot', 'boot.manifest', 'boot.sig')):
            fixtures.real_run(['openssl', 'pkeyutl', '-sign', '-rawin', '-inkey', self.keys / f'{role}.pem',
                               '-in', self.release / message, '-out', self.release / signature], check=True)

    def refused(self, message, generation=2):
        with self.assertRaisesRegex(RuntimeError, message):
            update_vm.load_release(self.guest, generation)

    def test_load(self):
        files, slot = update_vm.load_release(self.guest, 2)
        expected = {f'/{path.relative_to(self.release)}': path.read_bytes()
                    for path in self.release.rglob('*') if path.is_file()}
        self.assertTrue(files == expected)  # assertEqual would print megabytes on failure.
        manifest = files['/manifest']
        self.assertEqual(slot, replace(NEW, closure=bytes.fromhex(desktop.sha256(manifest))))

    def test_wrong_generation(self):
        for generation in (1, 3):
            self.refused('the current generation is 2', generation)

    def test_tampered(self):
        objects = sorted((self.release / 'objects').iterdir())
        for path in (*(self.release / name for name in update_vm.METADATA), self.release / 'boot/2', *objects):
            with self.subTest(path.relative_to(self.release)):
                data = path.read_bytes()
                path.write_bytes(data[:-1] + bytes([data[-1] ^ 1]))
                self.refused('')
                path.write_bytes(data)
        update_vm.load_release(self.guest, 2)

    def test_unlisted_file(self):
        (self.release / 'extra').write_bytes(b'x')
        self.refused('missing or unexpected files')

    def test_wrong_enrollment(self):
        for name, data in (('package.pub', (self.keys / 'boot.pub').read_bytes()),
                           ('boot.pub', (self.keys / 'package.pub').read_bytes()),
                           ('source.bin', update_vm.SOURCE[:4] + bytes(2))):
            with self.subTest(name):
                path = self.guest / name
                good = path.read_bytes()
                path.write_bytes(data)
                self.refused(name)
                path.write_bytes(good)


class ServerTest(unittest.TestCase):
    FILES = {**{f'/{name}': name.encode() for name in update_vm.METADATA},
             '/objects/' + 'a' * 64: b'object', '/boot/0': bytes(desktop.CHUNK), '/boot/1': b'tail'}

    def request(self, server, path, method='GET'):
        connection = HTTPConnection('127.0.0.1', server.server_port, timeout=5)
        try:
            connection.request(method, path)
            response = connection.getresponse()
            return response.status, response.read()
        finally:
            connection.close()

    def assert_closed(self, server):
        with self.assertRaises(ConnectionRefusedError):
            socket.create_connection(('127.0.0.1', server.server_port), timeout=5).close()

    def test_delivery(self):
        with update_vm.serving(self.FILES, 0) as server:
            self.assertEqual(server.server_address[0], '127.0.0.1')
            for path, body in self.FILES.items():
                self.assertTrue(self.request(server, path) == (200, body), path)
        self.assertEqual(server.sent, {**dict.fromkeys(update_vm.METADATA, 1), 'objects': 1, 'boot': 2})
        metadata = sum(map(len, update_vm.METADATA))
        self.assertEqual(server.summary(), f'4 metadata ({metadata} bytes), 1 objects (6 bytes), '
                                           f'2 EFI chunks ({desktop.CHUNK + 4} bytes)')
        update_vm.check_delivered(server.sent)
        self.assert_closed(server)

    def test_reuse(self):
        """Only the metadata must be fetched."""
        with update_vm.serving(self.FILES, 0) as server:
            for name in update_vm.METADATA[1:]:
                self.request(server, f'/{name}')
        with self.assertRaisesRegex(RuntimeError, 'never fetched manifest$'):
            update_vm.check_delivered(server.sent)
        server.sent['manifest'] += 1
        update_vm.check_delivered(server.sent)

    def test_refused_paths(self):
        with update_vm.serving(self.FILES, 0) as server:
            for path in ('/', '//manifest', '/objects/', '/objects/' + 'b' * 64, '/boot/2', '/boot/00', '/boot/../manifest',
                         '/%6danifest', '/manifest?x', '/../../../../etc/passwd', '/package.pem'):
                with self.subTest(path):
                    self.assertEqual(self.request(server, path)[0], 404)
            self.assertEqual(self.request(server, '/manifest', 'HEAD')[0], 501)
            self.assertEqual(self.request(server, '/manifest', 'POST')[0], 501)
        self.assertFalse(server.sent)

    def test_exclusive_port(self):
        with update_vm.serving(self.FILES, 0) as server:
            with self.assertRaises(OSError), update_vm.serving(self.FILES, server.server_port):
                self.fail('two servers share a port')
            self.assertEqual(self.request(server, '/manifest')[0], 200)

    def test_closed_on_error(self):
        for error in (RuntimeError, KeyboardInterrupt, SystemExit):
            with self.subTest(error):
                with self.assertRaises(error), update_vm.serving(self.FILES, 0) as server:
                    raise error
                self.assert_closed(server)

    def test_closed_during_request(self):
        with update_vm.serving(self.FILES, 0) as server:
            client = socket.create_connection(('127.0.0.1', server.server_port), timeout=5)
            self.addCleanup(client.close)
            client.sendall(b'GET /mani')
            time.sleep(.3)  # The server now waits for the rest.
            start = time.monotonic()
        self.assertLess(time.monotonic() - start, update_vm.REQUEST_SECONDS / 2)
        self.assert_closed(server)


class DiskTest(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)

    def disk(self, state, images=(OLD_IMAGE, IMAGE)):
        path = self.root / 'disk.raw'
        with path.open('wb') as file:  # Sparse.
            file.seek(BOOT[2] * MIB + RECORD_SECTORS[1 - state.seq % 2] * 512)
            file.write(encode_state(state))
            for (_, _, start, _), image in zip(SLOTS, images):
                file.seek(start * MIB)
                file.write(image)
        self.assertEqual(read_state(path), state)
        return path

    def test_stable(self):
        self.assertEqual(update_vm.check_stable(self.disk(BEFORE), 2), BEFORE)
        with self.assertRaisesRegex(RuntimeError, 'not newer'):
            update_vm.check_stable(self.disk(BEFORE), 1)
        with self.assertRaisesRegex(RuntimeError, 'not newer'):  # A replay after a rollback.
            update_vm.check_stable(self.disk(replace(CONFIRMED, good=0)), 2)
        for phase in (PENDING, TRIED):
            with self.assertRaisesRegex(RuntimeError, 'another trial'):
                update_vm.check_stable(self.disk(replace(STAGED, phase=phase)), 3)
        with self.assertRaisesRegex(ValueError, 'does not match'):
            update_vm.check_stable(self.disk(BEFORE, (bytes(len(OLD_IMAGE)), IMAGE)), 2)

    def test_pending(self):
        self.assertEqual(update_vm.check_pending(self.disk(STAGED), BEFORE, NEW), STAGED)
        other = replace(NEW, closure=bytes([9]) * 32)
        for label, state in {
            'not staged': BEFORE,
            'already tried': replace(STAGED, phase=TRIED),
            'old record': replace(STAGED, seq=BEFORE.seq),
            'other release': replace(STAGED, slots=(OLD, other)),
            'changed good slot': replace(STAGED, slots=(replace(OLD, closure=other.closure), NEW)),
            'other slot': replace(STAGED, good=1, slots=(NEW, OLD)),
        }.items():
            with self.subTest(label), self.assertRaisesRegex(RuntimeError, 'boot state is'):
                update_vm.check_pending(self.disk(state), BEFORE, NEW)
        for images in ((OLD_IMAGE, IMAGE[:-1] + b'x'), (bytes(len(OLD_IMAGE)), IMAGE)):
            with self.assertRaisesRegex(ValueError, 'does not match'):
                update_vm.check_pending(self.disk(STAGED, images), BEFORE, NEW)

    def test_confirmed(self):
        update_vm.check_confirmed(self.disk(CONFIRMED), STAGED)
        for label, state in {
            'still pending': STAGED,
            'unconfirmed': replace(STAGED, seq=4, phase=TRIED),
            'fell back': replace(CONFIRMED, good=0, slots=(OLD, Slot())),
            'old slot is good': replace(CONFIRMED, good=0),
            'previous slot lost': replace(CONFIRMED, slots=(Slot(), NEW)),
        }.items():
            with self.subTest(label), self.assertRaisesRegex(RuntimeError, 'boot state is'):
                update_vm.check_confirmed(self.disk(state), STAGED)
        with self.assertRaisesRegex(ValueError, 'does not match'):
            update_vm.check_confirmed(self.disk(CONFIRMED, (bytes(len(OLD_IMAGE)), IMAGE)), STAGED)


class EvidenceTest(unittest.TestCase):
    LINES = ('[UPDATES] restarting', 'RBT-SELECTOR: start', 'RBT-SELECTOR: durable tried seq=0x0000000000000004',
             'RBT-SELECTOR: starting slot B', '[APP-MGR] BlockPool ready (persistent FSCAPP-BLOCKS)',
             '[BOOT] active=2 trial=2 high=2 state=trial', '[BOOT] active=2 trial=0 high=2 state=confirmed',
             '[UPDATES] confirm ok=1 active=2 trial=0 high=2 state=confirmed candidate=0', '[HOME-UPDATE] ready')
    OPTIONAL = {6}  # Not evidence by itself.
    REPLAY = ('[LOG] ---- previous boot (#1), last lines ----', '[BOOT] active=1 trial=0 high=1 state=ready',
              '*** KERNEL PANIC: stale', '[UPDATES] restarting', *LINES[4:],
              '[LOG] ---- end of previous boot ----')

    def missing(self, lines):
        return update_vm.missing_evidence(''.join(f'{line}\n' for line in lines), STAGED, 2)

    def test_complete(self):
        self.assertIsNone(self.missing(self.LINES))

    def test_missing(self):
        for i, line in enumerate(self.LINES):
            if i not in self.OPTIONAL:
                with self.subTest(line):
                    self.assertEqual(self.missing(self.LINES[:i] + self.LINES[i + 1:]), line)

    def test_stale(self):
        """Evidence from before the trial started does not count."""
        confirmed = self.LINES[7]
        self.assertEqual(self.missing((confirmed, *self.LINES[:7], self.LINES[8])), confirmed)
        tried = self.LINES[2]
        self.assertEqual(self.missing(line.replace('04', '02') if line == tried else line for line in self.LINES), tried)

        pool = self.LINES[4]
        self.assertEqual(self.missing((pool, *self.LINES[:4], *self.LINES[5:])), pool)

    def test_hexadecimal_case(self):
        for digit in 'aA':
            log = ''.join(f'{line}\n' for line in self.LINES).replace('0004\n', f'000{digit}\n')
            self.assertIsNone(update_vm.missing_evidence(log, replace(STAGED, seq=9), 2))

    def replayed(self, *lines):
        """Return what read_log makes of a real serial file with these lines, checking that it keeps the length."""
        with tempfile.TemporaryDirectory() as temporary:
            serial = Path(temporary) / 'serial.log'
            serial.write_bytes(''.join(f'{line}\r\n' for line in lines).encode())
            log = read_log(serial)
        self.assertEqual(len(log), sum(len(line) + 1 for line in lines))
        return log

    def test_replay(self):
        launched, rest = self.LINES[:4], self.LINES[4:]
        log = self.replayed(*launched, *self.REPLAY, *rest)
        self.assertIsNone(update_vm.missing_evidence(log, STAGED, 2))
        self.assertNotIn('stale', log)
        for i, line in enumerate(rest):
            if i + 4 not in self.OPTIONAL:
                with self.subTest(line):  # The replay has this line, but the running boot does not.
                    log = self.replayed(*launched, *self.REPLAY, *rest[:i], *rest[i + 1:])
                    self.assertEqual(update_vm.missing_evidence(log, STAGED, 2), line)
        with self.assertRaisesRegex(RuntimeError, 'live'):
            update_vm.missing_evidence(self.replayed(*launched, *self.REPLAY, 'KERNEL PANIC: live'), STAGED, 2)

    def test_unfinished_replay(self):
        for end in range(1, len(self.REPLAY)):
            log = self.replayed(*self.LINES[:4], *self.REPLAY[:end])
            self.assertEqual(update_vm.missing_evidence(log, STAGED, 2), self.LINES[4])

    def test_nested_replay(self):
        """The previous boot can have died just after its own replay."""
        start, *_, end = self.REPLAY
        log = self.replayed(start, 'stale', end, 'KERNEL PANIC: stale', end, 'live',
                            'RBT-SELECTOR: start', start, 'stale', end, 'live')
        self.assertEqual(log.split(), ['live', 'RBT-SELECTOR:', 'start', 'live'])

    def test_failed(self):
        for line in ('*** KERNEL PANIC: x', '[PANIC] x', '[HOME-UPDATE] confirmation withheld',
                     'RBT-SELECTOR: rejecting slot B', 'RBT-SELECTOR: FAIL image digest', 'RBT-SELECTOR: start',
                     'RBT-SELECTOR: starting slot A', '[BOOT] active=1 trial=0 high=2 state=ready',
                     '[UPDATES] restart ok=0 active=1 trial=2 high=2 state=staged candidate=0',
                     '[APP-MGR] persistent BlockPool unavailable; app blocks disabled'):
            with self.subTest(line), self.assertRaises(RuntimeError):
                self.missing((*self.LINES, line))

    def test_boot_start(self):
        old = 'RBT-SELECTOR: start\nKERNEL PANIC\n'
        self.assertEqual(update_vm.boot_start(old + 'RBT-SELECTOR: start\nRBT-SELECTOR: starting slot A\n'), len(old))
        with self.assertRaisesRegex(RuntimeError, 'no boot'):
            update_vm.boot_start('RBT-SELECTOR: starting slot A\n')

    def test_offer(self):
        def offer(line):
            update_vm.check_report(line, 'status', 1, 0, 1, *SETTLED)

        good = '[UPDATES] status ok=1 active=1 trial=0 high=1 state=ready candidate=0'
        offer(good)
        offer(good.replace('ready', 'failed'))
        for old, new in (('candidate=0', 'candidate=2'), (' candidate=0', ''), ('trial=0', 'trial=2'),
                         ('active=1', 'active=2'), ('high=1', 'high=2'), ('ready', 'staged'), ('ok=1', 'ok=0')):
            with self.subTest(new), self.assertRaisesRegex(RuntimeError, 'guest reported'):
                offer(good.replace(old, new))


if __name__ == '__main__':
    unittest.main()
