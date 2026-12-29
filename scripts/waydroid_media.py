#!/usr/bin/env python3
"""Stage or verify the pinned official Waydroid images for the private guest VM.

Staging creates the new directory DIR, holding system.img and vendor.img exactly as
released.  It reads the release archives from CACHE, under their original names, and
is offline unless --download is given, which fetches only the missing ones with curl.
An invalid cached archive is an error; it is never replaced.

--verify checks an already staged DIR and needs neither the cache nor the network.
"""
import argparse
from contextlib import contextmanager
from dataclasses import dataclass
import hashlib
import os
from pathlib import Path
import signal
import stat
import subprocess
import sys
import tempfile
from types import MappingProxyType
import zipfile

CHUNK = 1 << 20


@dataclass(frozen=True)
class Image:
    """One release archive and the single raw image inside it."""
    name: str
    url: str
    archive_size: int
    archive_sha256: str
    size: int
    sha256: str

    @property
    def archive(self):
        """The original file name; SourceForge URLs end in NAME/download."""
        return self.url.split('/')[-2]


# The archives are the 2026-09-27 releases listed by the official Waydroid OTA channels:
#   https://ota.waydro.id/system/lineage/TARGET/VANILLA.json
#   https://ota.waydro.id/vendor/TARGET/MAINLINE.json
# TARGET is waydroid_x86_64 or, for aarch64, waydroid_arm64_only: the multilib waydroid_arm64
# also needs AArch32, which the target CPU may lack.
# An entry's "id" is the SHA256 of its zip, as checked by upstream tools/helpers/images.py.
# The raw image sizes and hashes were measured by extracting those verified archives.
PINS = MappingProxyType({
    'x86_64': (
        Image(name='system.img',
              url='https://sourceforge.net/projects/waydroid/files/images/system/lineage/waydroid_x86_64/'
                  'lineage-20.0-20260927-VANILLA-waydroid_x86_64-system.zip/download',
              archive_size=847449341,
              archive_sha256='053552725bf4ae25e2d3f7e6f1947203294aa9d73dc17fe1f3abe646e5d3bd8a',
              size=1827717120,
              sha256='30c87ee44412fee4f50173716a6bb7c6941d3021853f0adab4a249da8a9455ab'),
        Image(name='vendor.img',
              url='https://sourceforge.net/projects/waydroid/files/images/vendor/waydroid_x86_64/'
                  'lineage-20.0-20260927-MAINLINE-waydroid_x86_64-vendor.zip/download',
              archive_size=189818687,
              archive_sha256='d911b8353f6c807b94790b1c41c67e863a9f3dcd1cf3ec0232351398235afd7a',
              size=562388992,
              sha256='5cc4267517ded28f1cf60a5d2b6e8b88b15d8520de1f55a39de7764e7929a877'),
    ),
    'aarch64': (
        Image(name='system.img',
              url='https://sourceforge.net/projects/waydroid/files/images/system/lineage/waydroid_arm64_only/'
                  'lineage-20.0-20260927-VANILLA-waydroid_arm64_only-system.zip/download',
              archive_size=733009660,
              archive_sha256='a7806741ea8ca5be917d0c66b031d97a60abb7a95031ca5b35c40620b6273ccd',
              size=1633239040,
              sha256='890bb709c06c68e95f7d35809996f3142bac67db741fc824b5f8617b0f5c13dd'),
        Image(name='vendor.img',
              url='https://sourceforge.net/projects/waydroid/files/images/vendor/waydroid_arm64_only/'
                  'lineage-20.0-20260927-MAINLINE-waydroid_arm64_only-vendor.zip/download',
              archive_size=77357342,
              archive_sha256='bd502c53ada5019e0fad3beb6feb248ce45c9ea500870f4725e0d12624baef0a',
              size=235610112,
              sha256='ad424225175307bbdd098b777962f05d208794bac67b9c1771ee1a2078fd4cc6'),
    ),
})


@contextmanager
def open_pinned(path, size, sha256):
    """Open a regular file for reading, once its size and SHA256 match."""
    if path.is_symlink():
        raise ValueError(f'{path}: is a symlink')
    with open(os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK), 'rb') as source:
        status = os.fstat(source.fileno())
        if not stat.S_ISREG(status.st_mode):
            raise ValueError(f'{path}: not a regular file')
        if status.st_size != size:
            raise ValueError(f'{path}: size is {status.st_size}, expected {size}')
        found = hashlib.file_digest(source, 'sha256').hexdigest()
        if found != sha256:
            raise ValueError(f'{path}: SHA256 is {found}, expected {sha256}')
        source.seek(0)
        yield source


def verify(output, images):
    """Require a real directory holding every pinned raw image."""
    if not stat.S_ISDIR(output.lstat().st_mode):
        raise ValueError(f'{output}: not a directory')
    for image in images:
        with open_pinned(output / image.name, image.size, image.sha256):
            pass


def fetch(image, cache):
    """Download one archive, publishing it in the cache only once verified."""
    with tempfile.NamedTemporaryFile(prefix=f'.{image.archive}.', dir=cache) as temp:
        status = subprocess.run([
            'curl', '-q', '--fail', '--location', '--proto', '=https', '--max-redirs', '10',
            '--connect-timeout', '30', '--max-time', '7200', '--speed-limit', '1024', '--speed-time', '60',
            '--max-filesize', str(image.archive_size), '--output', temp.name, image.url,
        ]).returncode
        if status:
            raise ValueError(f'{image.url}: curl failed with status {status}')
        with open_pinned(Path(temp.name), image.archive_size, image.archive_sha256):
            pass
        os.link(temp.name, cache / image.archive)  # Unlike a rename, never replaces a file.


def extract(image, cache, directory):
    """Write the raw image from its verified archive into directory."""
    path = cache / image.archive
    with (open_pinned(path, image.archive_size, image.archive_sha256) as source,
          zipfile.ZipFile(source) as archive):
        members = [(member.filename, member.file_size) for member in archive.infolist()]
        if members != [(image.name, image.size)]:
            raise ValueError(f'{path}: does not hold exactly {image.name} of {image.size} bytes')
        digest = hashlib.sha256()
        with archive.open(image.name) as raw, open(directory / image.name, 'xb') as target:
            while chunk := raw.read(CHUNK):
                digest.update(chunk)
                target.write(chunk)
    if digest.hexdigest() != image.sha256:
        raise ValueError(f'{path}: {image.name} SHA256 is {digest.hexdigest()}, expected {image.sha256}')


def prepare(output, cache, images, download=False):
    """Create output with every raw image, or leave nothing behind."""
    if os.path.lexists(output):
        raise ValueError(f'{output}: already exists')
    missing = [image for image in images if not os.path.lexists(cache / image.archive)]
    if missing and not download:
        raise ValueError(f'{cache}: missing archives; use --download or fetch them yourself:\n  '
                         + '\n  '.join(image.url for image in missing))
    if missing:
        cache.mkdir(mode=0o700, parents=True, exist_ok=True)
    for image in missing:
        fetch(image, cache)
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix=f'.{output.name}.', dir=output.parent) as temp:
        tree = Path(temp) / 'tree'
        tree.mkdir(mode=0o700)
        for image in images:
            extract(image, cache, tree)
        # A rename would replace an empty directory of someone else's, so claim the name first.
        output.mkdir(mode=0o700)
        try:
            tree.rename(output)
        except BaseException:
            output.rmdir()
            raise


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--arch', choices=tuple(PINS), required=True)
    parser.add_argument('--output', type=Path, metavar='DIR', required=True,
                        help='image directory; staging requires a new one')
    parser.add_argument('--cache', type=Path, help='private directory of release archives')
    parser.add_argument('--download', action='store_true', help='fetch archives missing from CACHE')
    parser.add_argument('--verify', action='store_true', help='only check the images in DIR')
    args = parser.parse_args()
    if args.verify and (args.cache or args.download):
        parser.error('--verify takes neither --cache nor --download')
    if not args.verify and not args.cache:
        parser.error('--cache is required unless --verify is given')
    output, images = args.output.absolute(), PINS[args.arch]
    try:
        if args.verify:
            verify(output, images)
        else:
            prepare(output, args.cache.absolute(), images, args.download)
    except (OSError, ValueError, zipfile.BadZipFile) as error:
        print(f'waydroid_media: {error}', file=sys.stderr)
        return 1
    except KeyboardInterrupt:
        return 130
    print(f'{output}: verified {args.arch} system.img and vendor.img')
    return 0


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(143))  # So that temporary files are removed.
    sys.exit(main())
