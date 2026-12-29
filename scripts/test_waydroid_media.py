#!/usr/bin/env python3
"""Offline tests for waydroid_media.py, using tiny real archives with their own pins."""
from dataclasses import replace
import hashlib
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
import zipfile

import waydroid_media as media


def sha256(data):
    return hashlib.sha256(data).hexdigest()


class MediaTest(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.cache = self.root / 'cache'
        self.cache.mkdir()
        self.staged = self.root / 'staged'
        self.staged.mkdir()
        self.output = self.staged / 'media'
        self.raw = {name: f'x86_64 {name} '.encode() * 1000 for name in ('system.img', 'vendor.img')}
        self.images = self.make_images(self.raw)

    def make_images(self, raw, arch='x86_64'):
        return tuple(self.make_image(name, data, {name: data}, arch) for name, data in raw.items())

    def make_image(self, name, data, members, arch='x86_64'):
        """Cache a real archive of members, and pin it as the source of name with data."""
        archive = f'{arch}-{name}.zip'
        path = self.cache / archive
        with zipfile.ZipFile(path, 'w', zipfile.ZIP_DEFLATED) as target:
            for member, content in members.items():
                target.writestr(zipfile.ZipInfo(member), content, zipfile.ZIP_DEFLATED)
        packed = path.read_bytes()
        return media.Image(name=name, url=f'https://example.invalid/{archive}/download',
                           archive_size=len(packed), archive_sha256=sha256(packed),
                           size=len(data), sha256=sha256(data))

    def assert_prepare_fails(self, message, images=None, **options):
        """Staging must fail without leaving a partial pair or temporary files."""
        with self.assertRaisesRegex(ValueError, message):
            media.prepare(self.output, self.cache, images or self.images, **options)
        self.assertEqual(list(self.staged.iterdir()), [])

    def test_repeated_staging_is_identical(self):
        cached = {path.name: path.read_bytes() for path in self.cache.iterdir()}
        for output in (self.output, self.staged / 'again'):
            media.prepare(output, self.cache, self.images)
            media.verify(output, self.images)
            self.assertEqual({path.name: path.read_bytes() for path in output.iterdir()}, self.raw)
        self.assertEqual({path.name for path in self.staged.iterdir()}, {'media', 'again'})
        self.assertEqual({path.name: path.read_bytes() for path in self.cache.iterdir()}, cached)

    def test_verify_rejects_tampering(self):
        media.prepare(self.output, self.cache, self.images)
        vendor = self.output / 'vendor.img'
        data = self.raw['vendor.img']
        for changed, message in ((b'X' + data[1:], 'SHA256'), (data[:-1], 'size'), (data + b'X', 'size')):
            with self.subTest(message=message, size=len(changed)):
                vendor.write_bytes(changed)
                with self.assertRaisesRegex(ValueError, f'vendor.img: {message}'):
                    media.verify(self.output, self.images)
        vendor.unlink()
        with self.assertRaises(FileNotFoundError):
            media.verify(self.output, self.images)

    def test_pinned_architectures(self):
        self.assertEqual(set(media.PINS), {'x86_64', 'aarch64'})
        for arch, target in (('x86_64', 'waydroid_x86_64'), ('aarch64', 'waydroid_arm64_only')):
            with self.subTest(arch=arch):
                system, vendor = media.PINS[arch]
                self.assertEqual((system.name, vendor.name), ('system.img', 'vendor.img'))
                self.assertEqual(system.archive, f'lineage-20.0-20260927-VANILLA-{target}-system.zip')
                self.assertEqual(vendor.archive, f'lineage-20.0-20260927-MAINLINE-{target}-vendor.zip')
                for image in (system, vendor):
                    self.assertIn(f'/{target}/', image.url)

    def test_verify_rejects_another_architecture(self):
        # Same raw sizes, so only the hashes can tell the two staged images apart.
        other = self.make_images({name: data.replace(b'x86_64', b'arm64_') for name, data in self.raw.items()},
                                 arch='aarch64')
        media.prepare(self.output, self.cache, other)
        media.verify(self.output, other)
        with self.assertRaisesRegex(ValueError, 'system.img: SHA256'):
            media.verify(self.output, self.images)

    def test_cache_rejects_another_architecture(self):
        other = self.make_images({name: data.replace(b'x86_64', b'arm64_') for name, data in self.raw.items()},
                                 arch='aarch64')
        for image, wrong in zip(self.images, other):
            (self.cache / wrong.archive).replace(self.cache / image.archive)
        self.assert_prepare_fails('x86_64-system.img.zip: (size|SHA256)')

    def test_verify_rejects_symlinks(self):
        media.prepare(self.output, self.cache, self.images)
        link = self.staged / 'link'
        link.symlink_to(self.output)
        with self.assertRaisesRegex(ValueError, 'not a directory'):
            media.verify(link, self.images)
        system = self.output / 'system.img'
        system.symlink_to(system.rename(self.root / 'system.img'))
        with self.assertRaisesRegex(ValueError, 'system.img: is a symlink'):
            media.verify(self.output, self.images)

    def test_missing_cache(self):
        (self.cache / self.images[1].archive).unlink()
        self.assert_prepare_fails('missing archives.*\n  https://example.invalid/x86_64-vendor.img.zip/download$')

    def test_corrupt_cache_is_kept(self):
        path = self.cache / self.images[1].archive
        packed = path.read_bytes()
        for changed, message in ((b'X' + packed[1:], 'SHA256'), (packed[:-1], 'size')):
            for download in (False, True):  # Nothing is missing, so this never uses the network.
                with self.subTest(message=message, download=download):
                    path.write_bytes(changed)
                    self.assert_prepare_fails(message, download=download)
                    self.assertEqual(path.read_bytes(), changed)

    def test_symlinked_cache_entry(self):
        path = self.cache / self.images[1].archive
        path.symlink_to(path.rename(self.root / 'vendor.zip'))
        self.assert_prepare_fails('is a symlink')

    def test_wrong_members(self):
        system, vendor = self.images
        data = self.raw['vendor.img']
        for members in ({'other.img': data}, {'../vendor.img': data}, {},
                        {'vendor.img': data, 'extra': b''}, {'vendor.img': data[:-1]}):
            with self.subTest(members=list(members)):
                self.assert_prepare_fails('does not hold exactly vendor.img',
                                          (system, self.make_image('vendor.img', data, members)))
        self.make_image('vendor.img', data, {'vendor.img': data})
        self.assert_prepare_fails('vendor.img SHA256', (system, replace(vendor, sha256=sha256(b''))))

    def test_existing_output_is_preserved(self):
        self.output.mkdir()
        keep = self.output / 'keep'
        keep.write_text('mine')
        empty = self.staged / 'empty'
        empty.mkdir()
        dangling = self.staged / 'dangling'
        dangling.symlink_to('nowhere')
        for output in (self.output, keep, empty, dangling):
            with self.subTest(output=output.name):
                with self.assertRaisesRegex(ValueError, 'already exists'):
                    media.prepare(output, self.cache, self.images)
        self.assertEqual(keep.read_text(), 'mine')
        self.assertEqual(list(self.output.iterdir()), [keep])
        self.assertEqual(list(empty.iterdir()), [])
        self.assertTrue(dangling.is_symlink())

    def run_cli(self, *args):
        return subprocess.run([sys.executable, '-I', media.__file__, *map(str, args)],
                              capture_output=True, text=True)

    def test_cli_errors(self):
        media.prepare(self.output, self.cache, self.images)
        staged = ('--arch', 'x86_64', '--output', self.output)
        new = ('--arch', 'x86_64', '--output', self.staged / 'new')
        empty = self.root / 'empty'
        for args, status, message in (
            ((*staged, '--verify'), 1, 'system.img: size is'),  # The fixtures are not the real images.
            (('--arch', 'aarch64', '--output', self.output, '--verify'), 1, 'system.img: size is'),
            (('--output', self.output, '--verify'), 2, 'required: --arch'),
            ((*new, '--verify'), 1, 'No such file'),
            ((*new, '--cache', empty), 1, 'missing archives'),
            ((*staged, '--cache', self.cache), 1, 'already exists'),
            ((*staged, '--verify', '--cache', self.cache), 2, 'neither --cache'),
            ((*staged, '--verify', '--download'), 2, 'neither --cache'),
            (new, 2, '--cache is required'),
            (('--arch', 'unknown', '--output', self.output, '--verify'), 2, 'invalid choice'),
        ):
            with self.subTest(args=args):
                result = self.run_cli(*args)
                self.assertEqual(result.returncode, status, result.stderr)
                self.assertIn(message, result.stderr)
                self.assertNotIn('Traceback', result.stderr)
        self.assertFalse(empty.exists())
        self.assertEqual(list(self.staged.iterdir()), [self.output])


if __name__ == '__main__':
    unittest.main()
