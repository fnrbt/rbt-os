#!/usr/bin/env python3
"""Check the fixture and request rules of test_installed_boot.py run-generation-upgrade. Nothing is booted.

    python3 scripts/storage/test_generation_upgrade.py

Needs only OpenSSL 3. The releases are encoded here and signed with throwaway Ed25519 keys, then go through
the same validation as those of a real fixture. Requests are made over loopback to the real release server.
"""
from http.client import HTTPConnection
from pathlib import Path
import struct
import subprocess
import tempfile
import unittest

import publish_desktop as desktop
import test_installed_boot as installed
import test_publish_executable as encoding
from test_package_boot import serving


def manifest(generation, packages):
    """Encode a package manifest of (name, version, digest, length) entries."""
    def short(value):
        return bytes([len(value)]) + value.encode()

    return b''.join((b'RBT-RELEASE:', struct.pack('<IQ', 1, generation), short(desktop.TARGET),
                     struct.pack('<I', len(packages)),
                     *(short(name) + short(version) + digest.encode() + struct.pack('<I', length)
                       for name, version, digest, length in packages)))


class UpgradeTest(encoding.Fixture):
    def release(self, out, generation, version=None, tag=0, code=9, indexed=True):
        """Write a signed release of Notes at `version`, by default its generation, and rbt-init."""
        notes, init = encoding.bundle(), encoding.userspace(code=code)
        version = version or str(generation)
        parts = [('pkg-notes', version, ('app.rbo',), 'app.rbo', notes),
                 ('rbt-init', encoding.content(init) if indexed else str(generation), ('init.rbu',), 'init.rbu', init)]
        if indexed:
            apps = encoding.catalog(encoding.notes_entry(notes, version=version))
            parts.append(('rbt-apps', encoding.content(apps), (), 'apps.bin', apps))

        root = out / f'g{generation}'
        for name in ('objects', 'boot'):
            (root / name).mkdir(parents=True)
        packages = []
        for name, version, entrypoints, filename, data in sorted(parts):
            blob, digest = encoding.package(name, entrypoints, filename, data, version=version)
            (root / 'objects' / digest).write_bytes(blob)
            packages.append((name, version, digest, len(blob)))
        image = bytes(desktop.CHUNK) + encoding.efi(tag)
        for i in range(2):
            (root / 'boot' / str(i)).write_bytes(image[i * desktop.CHUNK:(i + 1) * desktop.CHUNK])
        signed = manifest(generation, packages)
        for role, name, signature, data in (
                ('package', 'manifest', 'manifest.sig', signed),
                ('boot', 'boot.manifest', 'boot.sig', encoding.boot_envelope(signed, image, 2 if indexed else 1))):
            (root / name).write_bytes(data)
            subprocess.run(['openssl', 'pkeyutl', '-sign', '-rawin', '-inkey', self.keys / f'{role}.pem',
                            '-in', root / name, '-out', root / signature], check=True, capture_output=True)

    def fixture(self, first=None, second=None):
        """Create g1 and g2 with these options of release()."""
        out = Path(tempfile.mkdtemp(dir=self.root))
        for role in desktop.ROLES:
            (out / f'{role}.pub').write_bytes((self.keys / f'{role}.pub').read_bytes())
        for generation, options in ((1, first), (2, second)):
            self.release(out, generation, **(options or {}))
        return out

    def test_plan(self):
        for first, second, versions in ((None, None, {1: '1', 2: '2'}),
                                        (dict(version='3.1'), dict(version='3.0'), {1: '3.1', 2: '3.0'})):
            with self.subTest(versions):
                g1, g2 = installed.load_generation_pair(self.fixture(first, second))
                found, requests = installed.upgrade_plan(g1, g2)
                self.assertEqual(found, versions)
                objects = installed.package_objects(g2)
                self.assertEqual(requests, {'/boot.manifest', '/boot.sig', '/manifest', '/manifest.sig',
                                            objects['pkg-notes'], objects['rbt-apps']})
                self.assertFalse(requests & set(installed.package_objects(g1).values()))

    def test_unsuitable_fixtures(self):
        same = dict(version='1.5')
        for label, first, second, message in (
                ('fixed Notes version', same, same, 'both hold pkg-notes 1.5'),
                ('other EFI', None, dict(tag=1), 'same EFI image'),
                ('version 1 envelopes', dict(indexed=False), dict(indexed=False), 'version 2 boot envelopes'),
                ('other userspace', None, dict(code=10), 'may differ only in')):
            with self.subTest(label), self.assertRaisesRegex(RuntimeError, message):
                installed.upgrade_plan(*installed.load_generation_pair(self.fixture(first, second)))

        out = self.fixture()
        (out / 'notes.rbo').write_bytes(encoding.bundle())
        with self.assertRaisesRegex(RuntimeError, 'must not hold a Notes seed'):
            installed.load_generation_pair(out)
        (out / 'notes.rbo').unlink()
        signature = out / 'g2/manifest.sig'
        data = signature.read_bytes()
        signature.write_bytes(bytes([data[0] ^ 1]) + data[1:])
        with self.assertRaisesRegex(RuntimeError, 'bad signature'):
            installed.load_generation_pair(out)

    def test_requests(self):
        first, second = installed.load_generation_pair(self.fixture())
        _, delta = installed.upgrade_plan(first, second)
        objects = installed.package_objects(second)
        notes, shared, metadata = objects['pkg-notes'], objects['rbt-init'], installed.METADATA

        def served(paths, method='GET'):
            """Request `paths` of g2 in this order. Return what the server recorded."""
            with serving(second) as server:
                for path in paths:
                    connection = HTTPConnection('127.0.0.1', server.server_port, timeout=10)
                    try:
                        connection.request(method, path)
                        connection.getresponse().read()
                    finally:
                        connection.close()
            return server.requests

        for paths in (delta, metadata):
            for order in (sorted(paths), sorted(paths, reverse=True)):
                installed.check_requests(served(order), paths)

        for label, paths, expected, message in (
                ('nothing requested', [], delta, 'missing requests: .*boot.manifest'),
                ('missing object', delta - {notes}, delta, f'missing requests: .*{notes}.*; unexpected or repeated: \\[\\]'),
                ('missing metadata', delta - {'/boot.sig'}, delta, 'missing requests: .*/boot.sig'),
                ('shared object', [*delta, shared], delta, f'missing requests: \\[\\]; .*{shared}'),
                ('EFI chunk', [*delta, '/boot/0'], delta, 'missing requests: \\[\\]; .*/boot/0'),
                ('repeated object', [*delta, notes], delta, f'missing requests: \\[\\]; .*{notes}'),
                ('repeated metadata', [*delta, '/manifest'], delta, "missing requests: \\[\\]; .*'/manifest'"),
                ('unknown path', [*delta, '/other'], delta, "'/other', 404"),
                ('replay fetches an object', [*metadata, notes], metadata, f'missing requests: \\[\\]; .*{notes}')):
            with self.subTest(label), self.assertRaisesRegex(RuntimeError, message):
                installed.check_requests(served(paths), expected)
        with self.assertRaisesRegex(RuntimeError, "'POST', '/manifest', 501"):
            installed.check_requests(served(['/manifest'], 'POST'), {'/manifest'})
        # A required path that failed is not satisfied by its request.
        absent = '/objects/' + '0' * 64
        with self.assertRaisesRegex(RuntimeError, f"missing requests: .*{absent}', 200.*{absent}', 404"):
            installed.check_requests(served([absent]), {absent})


if __name__ == '__main__':
    unittest.main()
