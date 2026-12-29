#!/usr/bin/env python3
"""Check how persistent_vm.py protects keys, guests and locks. Nothing is built or booted.

    python3 -B scripts/storage/test_persistent_vm.py

Needs only OpenSSL 3, bash and flock. The fixed paths are redirected to a temporary directory, so real keys
and guests are never opened. No systemd unit is queried or started.
"""
from contextlib import chdir, redirect_stdout
from dataclasses import replace
from unittest import mock
import fcntl
import io
import os
import shutil
import socket
import stat
import subprocess
import unittest

from installed_disk import BOOT, MIB, PENDING, STABLE, Slot, State, encode_state, read_state
from test_installed_boot import GENERATION_BYTES
import persistent_vm as vm
import publish_desktop as desktop
import test_generation_upgrade as upgrade
import test_publish_executable as encoding


def setUpModule():
    unittest.addModuleCleanup(os.umask, os.umask(0o077))


class PersistentVmTest(encoding.Fixture):
    release = upgrade.UpgradeTest.release  # Writes a signed release, with the keys in self.keys.

    def setUp(self):
        super().setUp()
        share = self.root / 'share'
        self.patch(mock.patch.multiple(
            desktop, SHARE=share, KEYS=self.keys, RELEASES=share / 'releases',
            GENERATIONS=share / 'releases/generations', CURRENT=share / 'releases/current',
            BOOTSTRAP=share / 'bootstrap'))
        base = share / 'rbt-os-dev'
        self.patch(mock.patch.multiple(vm, BASE=base, VM=base / 'vm', TRIAL=base / 'trial'))
        self.release(self.root / 'input', 1)
        self.source = self.root / 'input/g1'

    def make_vm(self):
        """Create a guest as install does, but with a disk that holds only a boot state."""
        with vm.new_vm(vm.VM) as stage:
            release = vm.add_release(stage, self.keys, self.source)
            for name, data in (('vars.fd', b'vars'), ('source.bin', vm.SOURCE), ('operation.lock', b'')):
                vm.write(stage / name, data)
            slot = Slot(1, release.length, release.digest, release.closure)
            with open(stage / 'disk.raw', 'xb') as disk:
                disk.truncate(GENERATION_BYTES)
                disk.seek(BOOT[2] * MIB)
                disk.write(encode_state(State(1, 1, 0, STABLE, (slot, Slot()))))
        return vm.VM

    def refused(self, message, function, *args):
        with self.assertRaisesRegex((OSError, RuntimeError), message):
            function(*args)

    def operate(self, root):
        with vm.operating(root):
            pass

    # ---- keys

    def init_keys(self):
        with redirect_stdout(io.StringIO()) as output:
            vm.init_keys()
        self.assertNotIn('PRIVATE', output.getvalue())

    def test_init_keys(self):
        keys = desktop.SHARE / 'signing'
        self.patch(mock.patch.object(desktop, 'KEYS', keys))
        self.init_keys()
        desktop.check_keys(signing=True)  # Checks the formats, modes and pairs.
        before = {path.name: path.read_bytes() for path in keys.iterdir()}
        self.assertEqual(before.keys(), {f'{role}.{suffix}' for role in ('package', 'boot')
                                         for suffix in ('pem', 'public.pem', 'pub')})
        self.refused('already exists', vm.init_keys)
        self.assertEqual({path.name: path.read_bytes() for path in keys.iterdir()}, before)

    def test_init_keys_refuses_existing_trust(self):
        keys = desktop.SHARE / 'signing'
        self.patch(mock.patch.object(desktop, 'KEYS', keys))
        vm.BASE.mkdir(parents=True)
        for path in (keys, desktop.RELEASES, desktop.BOOTSTRAP, vm.VM, vm.TRIAL):
            with self.subTest(path.name):
                path.symlink_to(self.root / 'nowhere')
                self.refused('already exists', vm.init_keys)
                self.assertTrue(path.is_symlink())
                path.unlink()
                self.assertFalse(os.path.lexists(keys))
        self.assertFalse((self.root / 'nowhere').exists())

    # ---- installation

    def test_install_refuses_existing_target(self):
        vm.BASE.mkdir(parents=True)
        for label, create in (('dangling symlink', lambda path: path.symlink_to(self.root / 'nowhere')),
                              ('partial install', lambda path: path.mkdir()),
                              ('file', lambda path: path.touch())):
            with self.subTest(label):
                create(vm.VM)
                before = vm.VM.lstat()
                self.refused('already exists', vm.install, self.root / 'selector', self.source)
                self.assertEqual(vm.VM.lstat(), before)
                self.assertEqual(os.listdir(vm.BASE), ['vm'])
                vm.VM.rmdir() if stat.S_ISDIR(before.st_mode) else vm.VM.unlink()

    def test_install_refuses_shared_base(self):
        vm.BASE.mkdir(parents=True)
        vm.BASE.chmod(0o755)
        self.refused('with mode 0700', vm.install, self.root / 'selector', self.source)
        vm.BASE.rmdir()
        elsewhere = self.root / 'elsewhere'
        elsewhere.mkdir()
        vm.BASE.symlink_to(elsewhere)
        self.refused('must be a real file or directory', vm.install, self.root / 'selector', self.source)
        self.assertEqual(os.listdir(elsewhere), [])

    def test_install_refuses_bad_release(self):
        def linked(link):
            def change(root):
                path = next((root / 'objects').iterdir())
                moved = path.rename(self.root / f'moved-{link.__name__}')
                link(moved, path)
            return change

        def forged(root):
            data = (root / 'boot.sig').read_bytes()
            (root / 'boot.sig').write_bytes(bytes([data[0] ^ 1]) + data[1:])

        def changed_chunk(root):
            (root / 'boot/0').write_bytes(b'x' * desktop.CHUNK)

        for label, change, message in (
                ('symlink', linked(os.symlink), 'symlinks are not accepted'),
                ('hard link', linked(os.link), 'single link'),
                ('signature', forged, 'bad signature'),
                ('chunk', changed_chunk, 'does not match its index entry'),
                ('extra file', lambda root: (root / 'package.pem').touch(), 'unexpected files')):
            with self.subTest(label):
                source = self.root / label
                shutil.copytree(self.source, source)
                change(source)
                self.refused(message, vm.install, self.root / 'selector', source)
                self.assertEqual(os.listdir(vm.BASE), [])
        alias = self.root / 'alias'
        alias.symlink_to(self.source)
        self.refused('symlinks are not accepted', vm.install, self.root / 'selector', alias)

    def test_no_private_keys_in_guest(self):
        root = self.make_vm()
        self.assertEqual(set(os.listdir(root)), {*vm.FILES, 'g1'})
        secrets = [(self.keys / f'{role}.pem').read_bytes().splitlines()[1] for role in desktop.ROLES]
        for path in root.rglob('*'):
            mode = stat.S_IMODE(path.lstat().st_mode)
            self.assertEqual(mode, 0o700 if path.is_dir() else 0o600, path)
            if path.is_file() and path.name != 'disk.raw':  # That one is this test's own.
                data = path.read_bytes()
                self.assertFalse(b'PRIVATE KEY' in data or any(secret in data for secret in secrets), path)

    # ---- guests

    def test_unsafe_guest(self):
        root = self.make_vm()
        self.operate(root)
        disk, aside = root / 'disk.raw', self.root / 'aside'
        disk.chmod(0o644)
        self.refused('with mode 0600', self.operate, root)
        disk.chmod(0o600)
        aside.hardlink_to(disk)
        self.refused('other hard links', self.operate, root)
        disk.unlink()
        self.refused('No such file', self.operate, root)
        disk.symlink_to(aside)
        self.refused('must be a real file', self.operate, root)
        disk.unlink()
        aside.rename(disk)
        self.operate(root)

    def test_clone(self):
        source = self.make_vm()
        for name in ('serial.log', 'serial.1.log', 'qmp.sock', 'notes'):
            (source / name).touch()
        before = read_state(source / 'disk.raw')
        vm.clone(source, vm.TRIAL)
        self.operate(vm.TRIAL)
        self.assertEqual(set(os.listdir(vm.TRIAL)), {*vm.FILES, 'g1'})
        self.assertEqual(sorted(os.listdir(vm.BASE)), ['trial', 'vm'])
        for path in vm.TRIAL.rglob('*'):
            original = source / path.relative_to(vm.TRIAL)
            self.assertFalse(path.samefile(original), path)
            if path.is_file() and path.name != 'disk.raw':
                self.assertEqual(path.read_bytes(), original.read_bytes(), path)

        disk = vm.TRIAL / 'disk.raw'
        self.assertEqual(read_state(disk), before)
        self.assertLess(disk.stat().st_blocks * 512, 64 * MIB, 'the copy is not sparse')
        changed = State(2, 2, 0, STABLE, before.slots)
        with disk.open('r+b') as file:
            file.seek(BOOT[2] * MIB + 8 * 512)  # Where an even sequence number goes.
            file.write(encode_state(changed))
        self.assertEqual(read_state(disk), changed)
        self.assertEqual(read_state(source / 'disk.raw'), before)

        self.refused('already exists', vm.clone, source, vm.TRIAL)
        self.assertEqual(read_state(disk), changed)

    def test_failed_clone_leaves_nothing(self):
        source = self.make_vm()
        with (source / 'disk.raw').open('r+b') as disk:
            disk.seek(BOOT[2] * MIB)
            disk.write(bytes(512))
        with self.assertRaisesRegex(ValueError, 'no valid boot state'):
            vm.clone(source, vm.TRIAL)
        self.assertEqual(os.listdir(vm.BASE), ['vm'])

    def test_run_files(self):
        root = self.make_vm()
        with chdir(root):  # Keeps the socket's path short.
            with socket.socket(socket.AF_UNIX) as sock:
                sock.bind('qmp.sock')
        (root / 'serial.1.log').write_text('oldest')
        (root / 'serial.log').write_text('previous')
        vm.clear_run_files(root)
        self.assertEqual(set(os.listdir(root)), {*vm.FILES, 'g1', 'serial.1.log', 'serial.2.log'})
        self.assertEqual((root / 'serial.1.log').read_text(), 'oldest')
        self.assertEqual((root / 'serial.2.log').read_text(), 'previous')

        unrelated = root / 'desktop.sock'
        unrelated.write_text('keep')
        self.refused('not a socket', vm.clear_run_files, root)
        self.assertEqual(unrelated.read_text(), 'keep')
        unrelated.unlink()
        target = self.root / 'target'
        target.touch()
        (root / 'serial.log').symlink_to(target)
        self.refused('must be a real file', vm.clear_run_files, root)
        self.assertTrue((root / 'serial.log').is_symlink())

    # ---- locks

    def test_operation_lock(self):
        source = self.make_vm()
        vm.clone(source, vm.TRIAL)
        with vm.operating(source):
            self.refused('in use by another operation', self.operate, source)
            self.operate(vm.TRIAL)
        self.operate(source)

    def test_resource_lock(self):
        lock = self.root / 'qemu.lock'

        def run(*command):
            return subprocess.run([*vm.holding(lock), *command], capture_output=True, text=True, timeout=10)

        self.assertNotEqual(run('true').returncode, 0)
        self.assertFalse(lock.exists(), 'the lock file was created')
        lock.touch()
        lock.chmod(0o444)  # Like the real one, not writable by the user.
        with subprocess.Popen([*vm.holding(lock), 'sh', '-c', 'echo "$1"; read -r _', 'sh', 'two  words $HOME'],
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as holder:
            self.assertEqual(holder.stdout.readline(), 'two  words $HOME\n')
            busy = run('echo', 'ran')
            self.assertEqual((busy.returncode, busy.stdout), (1, ''))
            self.assertIn('in use by another VM', busy.stderr)
            holder.stdin.close()
            holder.wait(timeout=10)
        self.assertEqual(run('sh', '-c', 'exit 7').returncode, 7)
        with lock.open('rb') as file:
            fcntl.flock(file, fcntl.LOCK_EX | fcntl.LOCK_NB)  # Released with the command.

        # A command that closes the inherited descriptor does not release the lock, even once the unit is stopping.
        with subprocess.Popen([*vm.holding(lock), 'sh', '-c', 'exec 9<&-; echo closed; read -r _; exit 7'],
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as holder:
            self.assertEqual(holder.stdout.readline(), 'closed\n')
            self.assertIn('in use by another VM', run('true').stderr)
            holder.terminate()  # Only the shell that holds the lock.
            with self.assertRaises(subprocess.TimeoutExpired):
                holder.wait(timeout=.5)
            self.assertIn('in use by another VM', run('true').stderr)
            holder.stdin.close()
            self.assertEqual(holder.wait(timeout=10), 7)
        self.assertEqual(run('true').returncode, 0)

        # The Notes commands take the same lock in this process.
        self.patch(mock.patch.object(vm, 'LOCK', str(lock)))
        with vm.resource_lock():
            self.assertIn('in use by another VM', run('true').stderr)
            self.refused('in use by another VM', vm.resource_lock().__enter__)
        self.assertEqual(run('true').returncode, 0)

    # ---- Notes across an update

    def set_state(self, root, state):
        with (root / 'disk.raw').open('r+b') as disk:
            disk.seek(BOOT[2] * MIB + (0 if state.seq % 2 else 8 * 512))
            disk.write(encode_state(state))

    def test_notes_target(self):
        root = self.make_vm()
        first = read_state(root / 'disk.raw')
        self.assertEqual(vm.notes_target(root), (first, 1, '1'))

        self.release(self.root / 'input', 2, version='2.5')
        desktop.GENERATIONS.mkdir(parents=True)
        (self.root / 'input/g2').rename(desktop.GENERATIONS / '2')
        release = vm.BootRelease(desktop.GENERATIONS / '2', 2)
        old, new = first.slots[0], Slot(2, release.length, release.digest, release.closure)
        updated = State(2, 2, 1, STABLE, (old, new))
        self.set_state(root, updated)
        self.assertEqual(vm.notes_target(root), (updated, 2, '2.5'))
        rolled_back = State(3, 2, 0, STABLE, (old, new))
        self.set_state(root, rolled_back)
        self.assertEqual(vm.notes_target(root), (rolled_back, 1, '1'))

        for seq, message, state in (
                (4, 'not confirmed yet', State(4, 2, 0, PENDING, (old, new))),
                (5, 'does not hold the release', State(5, 2, 1, STABLE, (old, replace(new, closure=old.closure)))),
                (6, 'generation 4 in slot B', State(6, 4, 1, STABLE, (old, replace(new, generation=4))))):
            with self.subTest(message):
                self.set_state(root, state)
                self.assertEqual(read_state(root / 'disk.raw').seq, seq)
                self.refused(message, vm.notes_target, root)

    def test_notes_card(self):
        root = self.make_vm()
        path = root / vm.CARD
        empty, saved = bytes(vm.CARD_BYTES), b'\1' * vm.CARD_BYTES
        self.refused('missing; run notes-save', vm.load_card, root, 2)
        for after in (empty, saved[:-1]):
            self.refused('did not change', vm.save_card, root, 1, empty, after)
        self.assertFalse(path.exists())

        vm.check_no_card(root)
        vm.save_card(root, 1, empty, saved)
        vm.private_file(path)
        self.refused('has not passed since', vm.check_no_card, root)
        self.refused('File exists', vm.save_card, root, 1, saved, empty)
        self.refused('not updated', vm.load_card, root, 1)
        self.assertEqual(vm.load_card(root, 2), saved)
        self.refused('counter changed', vm.accept_card, root, saved, empty)
        self.assertEqual(vm.load_card(root, 2), saved)

        vm.accept_card(root, saved, saved)
        self.refused('missing', vm.load_card, root, 2)
        aside = root / 'notes.1.card'
        self.assertEqual(aside.read_bytes()[8:], saved)
        path.symlink_to(aside)
        self.refused('has not passed since', vm.check_no_card, root)
        self.refused('symbolic links', vm.load_card, root, 2)
        path.unlink()
        vm.write(path, aside.read_bytes()[:-1])
        self.refused('truncated', vm.load_card, root, 2)

    # ---- serial log

    def test_latest_boot(self):
        launch = 'RBT-SELECTOR: starting slot A\n'
        first = launch + '[BOOT] active=1 trial=0 high=1 state=ready\n[HOME-UPDATE] ready\n'
        for label, log, expected in (
                ('nothing yet', '', False),
                ('booting', launch, False),
                ('ready', first, True),
                ('after other output', launch + 'x [HOME-UPDATE] ready\n', True),
                ('restarting', first + '[UPDATES] restarting\n', False),
                ('second boot', first + '[UPDATES] restarting\n' + launch, False),
                ('unannounced reset', first + 'RBT-SELECTOR: durable tried seq=0x04\n', False),
                ('second boot ready', first + '[UPDATES] restarting\n' + first, True),
                ('nested guest ready', launch + '[G1] [HOME-UPDATE] ready\n', False),
                ('nested guest panic', first + '[G1] KERNEL PANIC\n', True),
                ('recovered from a panic', launch + 'KERNEL PANIC\n' + first, True)):
            with self.subTest(label):
                self.assertEqual(vm.desktop_ready(log), expected)
        self.refused('KERNEL PANIC: x', vm.desktop_ready, first + 'KERNEL PANIC: x\n')


if __name__ == '__main__':
    unittest.main()
