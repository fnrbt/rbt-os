#!/usr/bin/env python3
"""Stage or check the pinned Ubuntu kernel for the private Waydroid guest VM.

prepare creates the new directory OUT from Ubuntu packages; check verifies one:
  OUT/kernel
  OUT/config
  OUT/modules/00-vsock.ko
  OUT/modules/01-vmw_vsock_virtio_transport_common.ko
  OUT/modules/02-vmw_vsock_virtio_transport.ko
  OUT/modules/03-binder_linux.ko
  OUT/modules/04-overlay.ko
The numbers are the load order.  The modules are uncompressed and still signed.
The kernel is a bzImage for x86_64 and an uncompressed Image for aarch64.

Works offline.  Download the packages yourself, from Ubuntu noble-updates/main, and
keep their file names.  Put both in the parent of OUT, or name their directory with
--packages.
For x86_64, below https://archive.ubuntu.com/ubuntu/:
  pool/main/l/linux-signed-hwe-7.0/linux-image-7.0.0-44-generic_7.0.0-44.44~24.04.1_amd64.deb
  pool/main/l/linux-hwe-7.0/linux-modules-7.0.0-44-generic_7.0.0-44.44~24.04.1_amd64.deb
For aarch64, below https://ports.ubuntu.com/ubuntu-ports/:
  pool/main/l/linux-signed-hwe-7.0/linux-image-7.0.0-44-generic_7.0.0-44.44~24.04.1_arm64.deb
  pool/main/l/linux-hwe-7.0/linux-modules-7.0.0-44-generic_7.0.0-44.44~24.04.1_arm64.deb

prepare needs dpkg-deb and zstd.  Nothing is installed or booted, and no code from
the packages is run.
"""
import argparse
from collections.abc import Callable
from dataclasses import dataclass
import hashlib
import os
from pathlib import Path
import re
import shutil
import signal
import stat
import struct
import subprocess
import sys
import tarfile
import tempfile

ARCHIVE = 'Ubuntu noble-updates/main'
FILE_MAX = 1 << 28  # Far above any staged file; a longer one fails its hash.
CHUNK = 1 << 20
KERNEL_HEAD = 1 << 17  # Covers every kernel header field, and the bzImage release string.
SIGNATURE = b'~Module signature appended~\n'

BUILTIN = frozenset('''
    64BIT BLK_DEV_INITRD RD_GZIP MODULES DEVTMPFS PROC_FS SYSFS UNIX98_PTYS TMPFS TMPFS_XATTR
    EXT4_FS EXT4_FS_SECURITY BLK_DEV_LOOP BLK_DEV_DM VIRTIO_MMIO VIRTIO_MMIO_CMDLINE_DEVICES
    VIRTIO_PCI VIRTIO_BLK FUSE_FS MEMFD_CREATE SHMEM CGROUPS CGROUP_SCHED CGROUP_CPUACCT BLK_CGROUP
    MEMCG MEMCG_V1 CPUSETS CPUSETS_V1 CGROUP_PIDS DEBUG_FS DEBUG_FS_ALLOW_ALL SW_SYNC SYNC_FILE
    UNIX INET SECCOMP_FILTER PID_NS USER_NS BPF_SYSCALL
'''.split())
MODULAR = frozenset('''
    ANDROID_BINDER_IPC ANDROID_BINDERFS VSOCKETS VIRTIO_VSOCKETS VIRTIO_VSOCKETS_COMMON OVERLAY_FS
'''.split())


def check_bzimage(data, release):
    """Require an x86 bzImage of this release with a 64-bit entry point."""
    def u16(offset):
        return int.from_bytes(data[offset:offset + 2], 'little')

    if data[0x202:0x206] != b'HdrS':
        raise ValueError('kernel: not a bzImage')
    if u16(0x206) < 0x20c:
        raise ValueError(f'kernel: boot protocol {u16(0x206):#x} is older than 0x20c')
    if not u16(0x236) & 1:
        raise ValueError('kernel: xloadflags has no 64-bit entry point')
    start = u16(0x20e) + 0x200
    found = data[start:start + 256].split(b'\0')[0].split(b' ')[0]
    if found != release.encode():
        raise ValueError(f'kernel: release is {found!r}, not {release}')


def check_arm64_image(data, release):
    """Require an uncompressed little-endian arm64 Image with 4K pages.

    Its header does not name the release; the SHA256 pin covers that.
    """
    if data[56:60] != b'ARM\x64':
        raise ValueError('kernel: not an uncompressed arm64 Image')
    flags = int.from_bytes(data[24:32], 'little')
    if flags & 7 != 2:
        raise ValueError(f'kernel: flags {flags:#x} are not little-endian with 4K pages')


def zboot_payload(data):
    """Return the zstd payload of an EFI zboot kernel."""
    if data[:2] != b'MZ' or data[4:8] != b'zimg' or data[24:28] != b'zstd':
        raise ValueError('kernel: not a zstd EFI zboot image')
    offset, length = struct.unpack_from('<II', data, 8)
    if offset < 28 or not length or offset + length > len(data):
        raise ValueError(f'kernel: zboot payload {offset}+{length} is outside the {len(data)} byte file')
    return data[offset:offset + length]


@dataclass(frozen=True)
class Guest:
    """The pins of one architecture; each package is (archive path, SHA256)."""
    mirror: str
    release: str
    image_deb: tuple[str, str]
    modules_deb: tuple[str, str]
    kernel_sha256: str
    config_sha256: str
    modules: dict[str, str]  # Source below kernel/ to uncompressed SHA256, in load order.
    elf_machine: int
    builtin: frozenset[str]
    check_kernel: Callable[[bytes, str], None]  # Takes the first KERNEL_HEAD bytes and the release.
    zboot: bool = False  # The packaged kernel is EFI zboot; stage its decompressed payload.

    def module_outputs(self):
        return {source: f'modules/{index:02}-{source.rpartition("/")[2]}.ko'
                for index, source in enumerate(self.modules)}

    def files(self):
        """Return {staged file: SHA256}."""
        outputs = self.module_outputs()
        return {'kernel': self.kernel_sha256, 'config': self.config_sha256,
                **{outputs[source]: digest for source, digest in self.modules.items()}}

    def packages(self):
        """Return ((archive path, SHA256, {member: staged file}), ...)."""
        # Paths inside the package; only hostfiles.sh may name the host's module directory.
        root = '/'.join(('.', 'lib', 'modules', self.release, 'kernel'))
        modules = {f'{root}/{source}.ko.zst': output for source, output in self.module_outputs().items()}
        return ((*self.image_deb, {f'./boot/vmlinuz-{self.release}': 'kernel'}),
                (*self.modules_deb, {f'./boot/config-{self.release}': 'config', **modules}))


# The package hashes come from the signed noble-updates InRelease.
GUESTS = {
    'x86_64': Guest(
        mirror='https://archive.ubuntu.com/ubuntu/',
        release='7.0.0-44-generic',
        image_deb=('pool/main/l/linux-signed-hwe-7.0/'
                   'linux-image-7.0.0-44-generic_7.0.0-44.44~24.04.1_amd64.deb',
                   '7abe2cbea8e7e6db8ced62cfe9917a8f2e781b8aeb83d5d08d0cfc298e4cc014'),
        modules_deb=('pool/main/l/linux-hwe-7.0/'
                     'linux-modules-7.0.0-44-generic_7.0.0-44.44~24.04.1_amd64.deb',
                     '17c1f3a8d3f8e8b0a7fac53939fb90066e2f7a8cd576413e6264d99fa1152683'),
        kernel_sha256='b9bf9d1463a63a53512e473f3589e66097eb6d40981d6059af231b6ef251a3b9',
        config_sha256='d302f2fbed84b78593043047d7b736aa54aa4f53eeca1463b22e45bf7927cf88',
        modules={
            'net/vmw_vsock/vsock':
                'ed2644e2962bcd05113eaed467cffa16e6c0b90f8928dbd3d38a67f0b716b558',
            'net/vmw_vsock/vmw_vsock_virtio_transport_common':
                'dc054c66ace842577a4766400764a8cddc8d5d2bf34fced65c6bcee52bb49b19',
            'net/vmw_vsock/vmw_vsock_virtio_transport':
                'fdd150526c2ebeb494ac8d0ee1def4369685c1df87900b95759ff1fb9c518b57',
            'drivers/android/binder_linux':
                'aaa89346c7ecacd2f0af7fe308430a473919a9765b0f2994f6db6f4f5d3d3b47',
            'fs/overlayfs/overlay':
                'a69972c6c56150ec39353482e41e9bf05d75ae49b4542d0d7263697856737604',
        },
        elf_machine=62,
        builtin=BUILTIN | {'X86_64', 'SERIAL_8250_CONSOLE'},
        check_kernel=check_bzimage),
    'aarch64': Guest(
        mirror='https://ports.ubuntu.com/ubuntu-ports/',
        release='7.0.0-44-generic',
        image_deb=('pool/main/l/linux-signed-hwe-7.0/'
                   'linux-image-7.0.0-44-generic_7.0.0-44.44~24.04.1_arm64.deb',
                   'db71cf49a009ce8a16fe05398cd44aaf6dc890bfc92ab5fca11f82dad9fa7eae'),
        modules_deb=('pool/main/l/linux-hwe-7.0/'
                     'linux-modules-7.0.0-44-generic_7.0.0-44.44~24.04.1_arm64.deb',
                     '27cdb8fd11379b622264b224b1f59ae7ecf2b27f387b6a2d0e4a383eae9c3688'),
        kernel_sha256='02d3f3935c6f91d19e6175d2f5105bb3afd95aadc6e6fb920baeb2a89555e9f6',
        config_sha256='124f25a7f41f186fc8e9a9538e4df81147411ab87e0ebdc70cb3bbb04b998a15',
        modules={
            'net/vmw_vsock/vsock':
                '0c0c909b72c95bd6171c1f29b0ca5c600f7051d5925a734a7669a4e48b7b967f',
            'net/vmw_vsock/vmw_vsock_virtio_transport_common':
                '59a52a70f843edb09e41944b4e23abd09b9a244b560ae5ffa6802af21a2607cd',
            'net/vmw_vsock/vmw_vsock_virtio_transport':
                'fa885c9b852d97b67cf81dde87cf0f6a1347aabb4bc5381b15d89f9095ab6f81',
            'drivers/android/binder_linux':
                '4f17cace850d063f8d037ab83725eb103fdb3b86ab390391cda82ae08053d2f2',
            'fs/overlayfs/overlay':
                '6af2c729d07cb116dd0abe9b5013d787e01a4f10ab368dc122a8ae9cef67971c',
        },
        elf_machine=183,
        builtin=BUILTIN | {'ARM64', 'ARM64_4K_PAGES', 'SERIAL_AMBA_PL011_CONSOLE'},
        check_kernel=check_arm64_image,
        zboot=True),
}


def check_config(data, builtin):
    """Require the features that the guest needs, reporting every missing one."""
    config = dict(line.split('=', 1) for line in data.decode().splitlines()
                  if line.startswith('CONFIG_') and '=' in line)
    wanted = {**dict.fromkeys(builtin, 'y'), **dict.fromkeys(MODULAR, 'm'), 'ANDROID_BINDER_DEVICES': '""'}
    problems = [f'CONFIG_{name} is {config.get(f"CONFIG_{name}", "not set")}, need {value}'
                for name, value in sorted(wanted.items()) if config.get(f'CONFIG_{name}') != value]
    # Waydroid's patched init needs SELinux inactive.  Ubuntu compiles it in but does not
    # enable it here.  This is not a sandbox: the private VM is the security boundary.
    lsm = config.get('CONFIG_LSM')
    if lsm is None:
        problems.append('CONFIG_LSM is not set')
    elif 'selinux' in lsm.strip('"').split(','):
        problems.append(f'CONFIG_LSM enables selinux: {lsm}')
    if problems:
        raise ValueError('config: ' + '; '.join(problems))


def check_module(name, data, guest):
    if data[:6] != b'\x7fELF\x02\x01' or int.from_bytes(data[18:20], 'little') != guest.elf_machine:
        raise ValueError(f'{name}: not a little-endian ELF64 file for machine {guest.elf_machine}')
    found = re.findall(rb'vermagic=([^ \0]*)', data)
    if found != [guest.release.encode()]:
        raise ValueError(f'{name}: vermagic is {found}, not {guest.release}')
    if not data.endswith(SIGNATURE):
        raise ValueError(f'{name}: not signed')


def read_pinned(path, name, digest, keep=FILE_MAX):
    """Return the first keep bytes of a regular file, which must match its pin as a whole."""
    if not stat.S_ISREG(path.lstat().st_mode):
        raise ValueError(f'{name}: not a regular file')
    with open(os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK), 'rb') as source:
        data = source.read(keep)
        sha256 = hashlib.sha256(data)
        while source.tell() < FILE_MAX and (chunk := source.read(CHUNK)):
            sha256.update(chunk)
    found = sha256.hexdigest()
    if found != digest:
        raise ValueError(f'{name}: SHA256 is {found}, expected {digest}')
    return data


def check(out, guest):
    """Require out to hold exactly the pinned files, and those to suit the guest."""
    for directory in (out, out / 'modules'):
        if not stat.S_ISDIR(directory.lstat().st_mode):
            raise ValueError(f'{directory}: not a directory')
    files = guest.files()
    expected = {'modules', *files}
    found = {str(path.relative_to(out)) for path in out.rglob('*')}
    if found != expected:
        raise ValueError(f'{out}: missing {sorted(expected - found)}, unexpected {sorted(found - expected)}')
    for name, digest in files.items():
        if name == 'kernel':
            guest.check_kernel(read_pinned(out / name, name, digest, KERNEL_HEAD), guest.release)
        elif name == 'config':
            check_config(read_pinned(out / name, name, digest), guest.builtin)
        else:
            check_module(name, read_pinned(out / name, name, digest), guest)


def extract(deb, members, tree, zboot):
    """Write only the selected members of a verified package into tree, decompressed."""
    remaining = dict(members)
    with subprocess.Popen(['dpkg-deb', '--fsys-tarfile', deb], stdin=subprocess.DEVNULL,
                          stdout=subprocess.PIPE) as process:
        with tarfile.open(fileobj=process.stdout, mode='r|') as archive:
            for member in archive:
                output = remaining.pop(member.name, None)
                if output is None:
                    continue
                if not member.isreg():
                    raise ValueError(f'{deb}: {member.name} is not a regular file')
                with archive.extractfile(member) as source, open(tree / output, 'xb') as target:
                    if member.name.endswith('.zst'):
                        with tempfile.TemporaryFile(dir=tree.parent) as packed:
                            shutil.copyfileobj(source, packed)
                            packed.seek(0)
                            subprocess.run(['zstd', '-dc'], stdin=packed, stdout=target, check=True)
                    elif zboot and output == 'kernel':
                        subprocess.run(['zstd', '-dc'], input=zboot_payload(source.read()),
                                       stdout=target, check=True)
                    else:
                        shutil.copyfileobj(source, target)
        while process.stdout.read(1 << 16):  # Padding, so that dpkg-deb can exit normally.
            pass
    if process.returncode:
        raise ValueError(f'{deb}: dpkg-deb failed with status {process.returncode}')
    if remaining:
        raise ValueError(f'{deb}: missing {", ".join(remaining)}')


def prepare(out, guest, directory):
    if os.path.lexists(out):
        raise ValueError(f'{out} already exists')
    packages = [(directory / path.rpartition('/')[2], path, digest, members)
                for path, digest, members in guest.packages()]
    if missing := [guest.mirror + path for deb, path, _, _ in packages if not deb.is_file()]:
        raise ValueError(f'{directory} lacks these packages from {ARCHIVE}:\n  ' + '\n  '.join(missing))
    for deb, path, digest, _ in packages:
        with open(deb, 'rb') as source:
            found = hashlib.file_digest(source, 'sha256').hexdigest()
        if found != digest:
            raise ValueError(f'{deb}: SHA256 is {found}, expected {digest} ({ARCHIVE} {guest.mirror}{path})')
    with tempfile.TemporaryDirectory(prefix=f'.{out.name}.', dir=out.parent) as temp:
        tree = Path(temp) / 'tree'
        (tree / 'modules').mkdir(parents=True)
        for deb, _, _, members in packages:
            extract(deb, members, tree, guest.zboot)
        check(tree, guest)
        # A rename would replace an empty directory of someone else's, so claim the name first.
        out.mkdir()
        try:
            tree.rename(out)
        except BaseException:
            out.rmdir()
            raise


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('command', choices=('prepare', 'check'))
    parser.add_argument('arch', choices=tuple(GUESTS))
    parser.add_argument('out', type=Path, metavar='OUT', help='staged directory; prepare requires a new one')
    parser.add_argument('--packages', type=Path, metavar='DIR',
                        help='where prepare finds the .deb files (default: the parent of OUT)')
    args = parser.parse_args(argv)
    if args.command == 'check' and args.packages:
        parser.error('--packages is only for prepare')
    out, guest = args.out.absolute(), GUESTS[args.arch]
    try:
        if args.command == 'prepare':
            prepare(out, guest, (args.packages or out.parent).absolute())
        else:
            check(out, guest)
    except (OSError, ValueError, subprocess.SubprocessError, tarfile.TarError) as error:
        print(f'waydroid_kernel: {error}', file=sys.stderr)
        return 1
    print(f'{out}: verified {args.arch} {guest.release}')
    return 0


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(143))  # So that the temporary directory is removed.
    sys.exit(main())
