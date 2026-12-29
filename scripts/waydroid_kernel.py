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
  OUT/modules/05-nfnetlink.ko
  OUT/modules/06-nfnetlink_log.ko
and, only with --virgl:
  OUT/modules/07-virtio_dma_buf.ko
  OUT/modules/08-virtio-gpu.ko
The numbers are the load order.  The modules are uncompressed and still signed.
The kernel is a bzImage for x86_64 and an uncompressed Image for aarch64.

Usage:
  python3 -I -B scripts/waydroid_kernel.py prepare ARCH OUT [--packages DIR] [--virgl]
  python3 -I -B scripts/waydroid_kernel.py check ARCH OUT [--virgl]
  python3 -I -B scripts/waydroid_kernel.py stage-modules ARCH MODULES_DIR DEST_DIR [--virgl]
stage-modules verifies a directory of exactly the modules above, without needing the
kernel or config, and writes the verified bytes, mode 0444, into DEST_DIR, which must
exist and be empty.  Neither directory may be a symlink.

--virgl is only for a guest that is explicitly given a delegated renderer.  It must match
the staged directory: seven modules without it, nine with it.  That the virtio-gpu driver
loads does not show that rendering is accelerated.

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
from dataclasses import dataclass, replace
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
# Android 13 netd requires a NETLINK_NETFILTER listener even without any guest NIC.
# nfnetlink_log depends on nfnetlink, so it loads after it.
MODULAR = frozenset('''
    ANDROID_BINDER_IPC ANDROID_BINDERFS VSOCKETS VIRTIO_VSOCKETS VIRTIO_VSOCKETS_COMMON OVERLAY_FS
    NETFILTER_NETLINK NETFILTER_NETLINK_LOG
'''.split())
# Added by --virgl.
VIRGL_BUILTIN = frozenset('''
    DMA_SHARED_BUFFER DRM DRM_KMS_HELPER DRM_GEM_SHMEM_HELPER DRM_VIRTIO_GPU_KMS
'''.split())
VIRGL_MODULAR = frozenset({'VIRTIO_DMA_SHARED_BUFFER', 'DRM_VIRTIO_GPU'})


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
    modular: frozenset[str] = MODULAR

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
            'net/netfilter/nfnetlink':
                'e7d0b23323397b4a9f9ac6c960b2eca97c486492aeead3a6eacf7a299b6d634a',
            'net/netfilter/nfnetlink_log':
                '1e1e3352a837f3e6ec2a4ae9748a1beee1af899819e972863610beac4006fbe9',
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
            'net/netfilter/nfnetlink':
                '7884420ea8780640dbb44911171d085477b986d0b860c7b8c9d8e29ce5264459',
            'net/netfilter/nfnetlink_log':
                '852dba65e322102864a6f10e19544138da02a754e57f390bbd16c38a5cf69f62',
        },
        elf_machine=183,
        builtin=BUILTIN | {'ARM64', 'ARM64_4K_PAGES', 'SERIAL_AMBA_PL011_CONSOLE'},
        check_kernel=check_arm64_image,
        zboot=True),
}

# Only for a guest with an explicitly delegated renderer; loading the driver does not assert
# acceleration.  From the same modules packages.  virtio-gpu depends only on virtio_dma_buf,
# so it loads after it.
VIRGL_MODULES = {
    'x86_64': {
        'drivers/virtio/virtio_dma_buf':
            '41ae89e5fe4c0befb026774a6339f7b3aa5140aacec86c037b18fb11f373dbf8',
        'drivers/gpu/drm/virtio/virtio-gpu':
            '8609b112a037707b477b4f499eed5d763ba6dcca246f7e968b522c78e6ff6422',
    },
    'aarch64': {
        'drivers/virtio/virtio_dma_buf':
            'cff89f94b98ffa94394c542577559beaa6a1672b7cdb8db6f8c61d731dcc8cc2',
        'drivers/gpu/drm/virtio/virtio-gpu':
            'f9f0d4b5b31866bbb72f263e76f94c7941e3b94f9ae92505a82d18f0aa391ecd',
    },
}


def select_guest(arch, virgl):
    guest = GUESTS[arch]
    if not virgl:
        return guest
    return replace(guest, modules={**guest.modules, **VIRGL_MODULES[arch]},
                   builtin=guest.builtin | VIRGL_BUILTIN, modular=guest.modular | VIRGL_MODULAR)


def check_config(data, guest):
    """Require the features that the guest needs, reporting every missing one."""
    config = dict(line.split('=', 1) for line in data.decode().splitlines()
                  if line.startswith('CONFIG_') and '=' in line)
    wanted = {**dict.fromkeys(guest.builtin, 'y'), **dict.fromkeys(guest.modular, 'm'),
              'ANDROID_BINDER_DEVICES': '""'}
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
        data = bytearray()  # Grown by chunks; read(keep) would allocate all of keep first.
        sha256 = hashlib.sha256()
        while source.tell() < FILE_MAX and (chunk := source.read(CHUNK)):
            sha256.update(chunk)
            data += chunk[:keep - len(data)]
    found = sha256.hexdigest()
    if found != digest:
        raise ValueError(f'{name}: SHA256 is {found}, expected {digest}')
    return bytes(data)


def check_directory(directory):
    if not stat.S_ISDIR(directory.lstat().st_mode):
        raise ValueError(f'{directory}: not a directory')


def check_names(directory, found, expected):
    if found != expected:
        raise ValueError(f'{directory}: missing {sorted(expected - found)}, '
                         f'unexpected {sorted(found - expected)}')


def read_modules(directory, guest):
    """Return {file name: contents} of a directory that must hold exactly the pinned modules."""
    check_directory(directory)
    pins = {output.rpartition('/')[2]: guest.modules[source]
            for source, output in guest.module_outputs().items()}
    check_names(directory, set(os.listdir(directory)), set(pins))
    modules = {}
    for name, digest in pins.items():
        modules[name] = read_pinned(directory / name, name, digest)
        check_module(name, modules[name], guest)
    return modules


def check(out, guest):
    """Require out to hold exactly the pinned files, and those to suit the guest."""
    check_directory(out)
    check_directory(out / 'modules')
    check_names(out, {str(path.relative_to(out)) for path in out.rglob('*')}, {'modules', *guest.files()})
    guest.check_kernel(read_pinned(out / 'kernel', 'kernel', guest.kernel_sha256, KERNEL_HEAD), guest.release)
    check_config(read_pinned(out / 'config', 'config', guest.config_sha256), guest)
    read_modules(out / 'modules', guest)


def stage_modules(source, dest, guest):
    """Write the verified bytes of the pinned modules into the existing empty directory dest."""
    modules = read_modules(source, guest)  # Everything is verified before the first write.
    check_directory(dest)
    directory = os.open(dest, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    created = []
    try:
        if os.listdir(directory):
            raise ValueError(f'{dest}: not empty')
        for name, data in modules.items():
            descriptor = os.open(name, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o444,
                                 dir_fd=directory)
            created.append(name)
            with open(descriptor, 'wb') as target:
                os.fchmod(descriptor, 0o444)  # Regardless of the umask.
                target.write(data)
    except BaseException:
        for name in created:
            os.unlink(name, dir_fd=directory)
        raise
    finally:
        os.close(directory)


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
    parser.add_argument('command', choices=('prepare', 'check', 'stage-modules'))
    parser.add_argument('arch', choices=tuple(GUESTS))
    parser.add_argument('out', type=Path, metavar='OUT',
                        help='staged directory; prepare requires a new one, stage-modules takes MODULES_DIR here')
    parser.add_argument('dest', type=Path, nargs='?', metavar='DEST_DIR',
                        help='existing empty directory, only for stage-modules')
    parser.add_argument('--packages', type=Path, metavar='DIR',
                        help='where prepare finds the .deb files (default: the parent of OUT)')
    parser.add_argument('--virgl', action='store_true',
                        help='require the two virtio-gpu modules too, only for a guest with a delegated renderer')
    args = parser.parse_args(argv)
    if args.command != 'prepare' and args.packages is not None:
        parser.error('--packages is only for prepare')
    if (args.command == 'stage-modules') != (args.dest is not None):
        parser.error('stage-modules requires MODULES_DIR and DEST_DIR; the other commands take only OUT')
    out, guest = args.out.absolute(), select_guest(args.arch, args.virgl)
    try:
        if args.command == 'prepare':
            prepare(out, guest, (args.packages or out.parent).absolute())
        elif args.command == 'check':
            check(out, guest)
        else:
            stage_modules(out, args.dest.absolute(), guest)
    except (OSError, ValueError, subprocess.SubprocessError, tarfile.TarError) as error:
        print(f'waydroid_kernel: {error}', file=sys.stderr)
        return 1
    print(f'{args.dest.absolute() if args.dest else out}: verified {args.arch} {guest.release}')
    return 0


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(143))  # So that the temporary directory is removed.
    sys.exit(main())
