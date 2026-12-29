#!/usr/bin/env python3
"""Prepare or verify the opt-in Teto ARM64 NativeBridge for our Waydroid guest.

    python3 scripts/waydroid_bridge.py prepare --arch x86_64 --bridge-dir NEW [--inputs DIR]
    python3 scripts/waydroid_bridge.py verify  --arch x86_64 --bridge-dir DIR

The payload is for a dedicated Android 13 / Waydroid 20 x86_64 VM guest, never
the host. --inputs uses only the local files named in SOURCES, with no network
fallback. `prepare` needs the `zstd` command; `verify` is offline.

Scope: files for our named JNI tests (integer Java_* exports) only. Success
means the files match their pins, not that translation or any application works.
Excluded: RegisterNatives (would need an intrusive ART table patcher on A13),
graphics/Vulkan stubs, direct ARM executables, binfmt, services, and 32-bit ARM.
The zygote reads the bridge.prop settings from vendor/waydroid.prop, which must
be in place before apps are installed. Root ownership is set by the initramfs
packager, not here.

MODIFICATION NOTICE: upstream Teto here is an Android 17 build, NOT a native
Android 13 release. `prepare` changes these upstream binaries (see PATCHES):
  * Teto's ARM64 linker64: five bytes, adapting TLS use to Android 13.
  * Teto's x86_64 libraries: DT_NEEDED libc++.so -> libcxx.so.
  * LLVM/AOSP libc++.so: DT_SONAME -> libcxx.so, installed under that name so it
    does not replace the guest's own libc++.
Teto (Apache-2.0): https://github.com/denialwm/teto
  build: https://denialwm.github.io/droidloom/teto/
LLVM libc++ (Apache-2.0 WITH LLVM-exception), AOSP prebuilt:
  https://android.googlesource.com/platform/prebuilts/clang/host/linux-x86/
Adaptation credit (Apache-2.0), BUILDING.md and INSTALL.md in:
  https://github.com/YuryenUcahh/teto-waydroid-a13/tree/eaf38b9768d551c8172f9cd05bcbd18fdcf65c43

No ART shim is needed: Teto's native_bridge/native_bridge.cc accepts callback
versions 2..8 and converts legacy getTrampoline calls for regular JNI methods,
so its NativeBridgeItf v8 is used directly.
"""

import argparse
import base64
import ctypes
import hashlib
import http.client
import io
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import stat
import struct
import subprocess
import sys
import tarfile
import tempfile
import urllib.request

PINS = Path(__file__).resolve().parent.parent / "user/android-guest/bridge"
MAX_BYTES = 16 * 1024 * 1024
TIMEOUT = 60

ARCHIVE = "18e25b04619a-android17-15885347.tar.zst"
LIBCXX = "aosp-libc++.so"
LLVM_NOTICE = "aosp-NOTICE"
AOSP_CLANG = (
    "https://android.googlesource.com/platform/prebuilts/clang/host/linux-x86/+/"
    "29182889399818f97baa65ea238c80e8117981eb/clang-r596125/"
)
# Local input name: (URL, SHA256 of the content after any Gitiles base64 decoding).
SOURCES = {
    ARCHIVE: (
        "https://github.com/denialwm/droidloom/releases/download/packages/"
        "teto-18e25b04619a-android17-15885347-x86_64.tar.zst",
        "9892265c0b8df1f2f7f2fc572f46584907c1240816286dd6e9709a5ef4fcef77",
    ),
    LIBCXX: (
        AOSP_CLANG + "android_libc++/platform/x86_64/lib/libc++.so?format=TEXT",
        "555ab49e4000656267d667e1ff123631c279a6a51620782dcbe8ff7aeb819e2f",
    ),
    LLVM_NOTICE: (
        AOSP_CLANG + "NOTICE?format=TEXT",
        "f96f763beb66a7ba7a667647fc64c0226ace875e590c831fdd9579ec1c1d91e1",
    ),
}
ARCHIVE_SIZE = 5783161
ARCHIVE_ROOT = "teto-18e25b04619a-android17-15885347-x86_64/"
TETO_METADATA = {
    "commit": "18e25b04619a207eff0af7c99300688fb845b7e8",
    "source": "https://github.com/denialwm/teto",
    "aosp_ci_build_number": "15885347",
    "android_release": "17",
    "native_bridge": "libberberis_arm64.so",
    "target": "x86_64",
}

# Output files that do not come from the Teto archive.
AOSP_OUTPUTS = {"NOTICE.llvm": LLVM_NOTICE, "system/lib64/libcxx.so": LIBCXX}


def rename_libcxx(offset):
    """Patch one .dynstr entry, keeping its length."""
    return [(offset, b"libc++.so\0", b"libcxx.so\0")]


# Output path: [(zero-based file offset, expected bytes, replacement bytes)].
PATCHES = {
    "system/bin/arm64/linker64": [
        (0x4CE8D, b"\x21", b"\x01"),
        (0x4CEA5, b"\x09", b"\x01"),
        (0x75029, b"\x7d", b"\x79"),
        (0x7502D, b"\x7d", b"\x79"),
        (0x99C81, b"\x81", b"\x7d"),
    ],
    "system/lib64/libberberis_arm64.so": rename_libcxx(116633),
    "system/lib64/libberberis_exec_region.so": rename_libcxx(939),
    "system/lib64/libberberis_proxy_libc.so": rename_libcxx(7341),
    "system/lib64/libberberis_proxy_libm.so": rename_libcxx(1596),
    "system/lib64/libberberis_proxy_libnativehelper.so": rename_libcxx(3016),
    "system/lib64/libcxx.so": rename_libcxx(194465),
}


class BridgeError(Exception):
    pass


def require(condition, message):
    if not condition:
        raise BridgeError(message)


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def load_sums():
    """Return the repository's {output path: SHA256}, the whitelist for all output."""
    sums = {}
    for line in (PINS / "SHA256SUMS").read_text(encoding="ascii").splitlines():
        match = re.fullmatch(r"([0-9a-f]{64})  ([\w+.-]+(?:/[\w+.-]+)*)", line)
        require(match, f"malformed SHA256SUMS line: {line!r}")
        digest, name = match.groups()
        require(name not in sums and ".." not in name.split("/"),
                f"bad SHA256SUMS path: {name}")
        sums[name] = digest
    require(PATCHES.keys() | AOSP_OUTPUTS.keys() <= sums.keys(),
            "SHA256SUMS is missing required files")
    return sums


class HttpsRedirects(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        require(newurl.startswith("https://"), f"refusing non-HTTPS redirect: {newurl}")
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def download(url):
    opener = urllib.request.build_opener(HttpsRedirects)
    with opener.open(url, timeout=TIMEOUT) as response:
        require(response.geturl().startswith("https://"), f"not HTTPS: {response.geturl()}")
        data = response.read(MAX_BYTES + 1)
    require(len(data) <= MAX_BYTES, f"download too large: {url}")
    return base64.b64decode(data) if url.endswith("?format=TEXT") else data


def load_source(name, inputs):
    url, digest = SOURCES[name]
    if inputs is None:
        data = download(url)
    else:
        path = inputs / name
        require(path.is_file(), f"missing input file: {path}")
        with path.open("rb") as file:
            data = file.read(MAX_BYTES + 1)
    require(sha256(data) == digest, f"source SHA256 mismatch: {name}")
    return data


def read_archive(compressed, names):
    """Read exactly the named regular files in memory; nothing is extracted to disk."""
    require(len(compressed) == ARCHIVE_SIZE, "archive size mismatch")
    raw = subprocess.run(["zstd", "-dc"], input=compressed, stdout=subprocess.PIPE,
                         check=True, timeout=TIMEOUT).stdout
    with tarfile.open(fileobj=io.BytesIO(raw), mode="r:") as archive:
        def read(name):
            try:
                member = archive.getmember(ARCHIVE_ROOT + name)
            except KeyError:
                raise BridgeError(f"missing from archive: {name}") from None
            require(member.isreg(), f"not a regular file in archive: {name}")
            return archive.extractfile(member).read()

        metadata = json.loads(read("teto.json"))
        require(isinstance(metadata, dict), "teto.json is not an object")
        for key, value in TETO_METADATA.items():
            require(metadata.get(key) == value, f"unexpected teto.json field: {key}")
        return {name: read(name) for name in names}


def apply_patches(name, data):
    data = bytearray(data)
    for offset, old, new in PATCHES.get(name, ()):
        end = offset + len(old)
        require(data[offset:end] == old, f"unexpected bytes in {name} at {offset:#x}")
        data[offset:end] = new
    return bytes(data)


def file_mode(name):
    return 0o755 if name.startswith("system/bin/arm64/") else 0o644


def parent_dirs(names):
    return {str(parent) for name in names for parent in PurePosixPath(name).parents}


def write_tree(root, files):
    # Explicit chmods make the result independent of umask. Sorting puts parents first.
    for name in sorted(parent_dirs(files)):
        path = root / name
        if name != ".":
            path.mkdir()
        path.chmod(0o755)
    for name, data in files.items():
        with (root / name).open("xb") as file:
            file.write(data)
            os.fchmod(file.fileno(), file_mode(name))


def check_elf(name, data):
    if not name.startswith(("system/bin/", "system/lib64/")):
        return
    machine = 183 if "/arm64/" in name else 62  # EM_AARCH64, EM_X86_64
    require(len(data) >= 20 and data[:6] == b"\x7fELF\x02\x01"  # 64-bit, little endian
            and struct.unpack_from("<HH", data, 16) == (3, machine),  # ET_DYN
            f"unexpected ELF header: {name}")


def read_regular(path, name):
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
    with open(fd, "rb") as file:
        info = os.fstat(fd)
        require(stat.S_ISREG(info.st_mode), f"not a regular file: {name}")
        require(info.st_nlink == 1, f"hardlinked file: {name}")
        require(stat.S_IMODE(info.st_mode) == file_mode(name), f"wrong mode: {name}")
        data = file.read(MAX_BYTES + 1)
    require(len(data) <= MAX_BYTES, f"file too large: {name}")
    return data


def verify(root):
    """Require exactly the pinned tree, trusting only the repository's pin files."""
    sums = load_sums()
    files = sums.keys() | {"bridge.prop"}
    dirs = parent_dirs(files)
    found = set()

    def scan(path, name):
        info = path.lstat()
        if stat.S_ISDIR(info.st_mode):
            require(name in dirs, f"unexpected directory: {name!r}")
            require(stat.S_IMODE(info.st_mode) == 0o755, f"wrong mode: {name}")
            for child in sorted(os.listdir(path)):
                scan(path / child, str(PurePosixPath(name) / child))
        else:
            require(stat.S_ISREG(info.st_mode) and name in files,
                    f"unexpected or non-regular path: {name!r}")
        found.add(name)

    scan(root, ".")
    missing = (files | dirs) - found
    require(not missing, f"missing paths: {', '.join(sorted(missing))}")

    for name in sorted(files):
        data = read_regular(root / name, name)
        if name == "bridge.prop":
            require(data == (PINS / name).read_bytes(), "bridge.prop differs from repository")
        else:
            require(sha256(data) == sums[name], f"SHA256 mismatch: {name}")
            check_elf(name, data)


def rename_new(source, target):
    """Atomically rename, failing if target exists (os.rename replaces empty dirs)."""
    at_fdcwd, rename_noreplace = -100, 1
    libc = ctypes.CDLL(None, use_errno=True)
    if libc.renameat2(at_fdcwd, os.fsencode(source), at_fdcwd, os.fsencode(target),
                      rename_noreplace):
        error = ctypes.get_errno()
        raise OSError(error, os.strerror(error), str(target))


def prepare(target, inputs):
    require(not os.path.lexists(target), f"refusing to overwrite: {target}")
    sums = load_sums()
    sources = {name: load_source(name, inputs) for name in SOURCES}
    files = read_archive(sources[ARCHIVE], sorted(sums.keys() - AOSP_OUTPUTS.keys()))
    files.update({name: sources[source] for name, source in AOSP_OUTPUTS.items()})
    files = {name: apply_patches(name, data) for name, data in files.items()}
    files["bridge.prop"] = (PINS / "bridge.prop").read_bytes()

    stage = Path(tempfile.mkdtemp(prefix=f".{target.name}.", dir=target.parent))
    try:
        write_tree(stage, files)
        verify(stage)
        rename_new(stage, target)
    finally:
        shutil.rmtree(stage, ignore_errors=True)  # Already gone after a successful rename.


def main():
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    for command in ("prepare", "verify"):
        sub = commands.add_parser(command, allow_abbrev=False)
        sub.add_argument("--arch", required=True, choices=["x86_64"])
        sub.add_argument("--bridge-dir", required=True, type=Path)
        if command == "prepare":
            sub.add_argument("--inputs", type=Path,
                             help="local source directory; disables all downloads")
    args = parser.parse_args()
    try:
        if args.command == "prepare":
            prepare(args.bridge_dir, args.inputs)
        else:
            verify(args.bridge_dir)
    except (BridgeError, OSError, ValueError, http.client.HTTPException,
            subprocess.SubprocessError, tarfile.TarError) as error:
        sys.exit(f"waydroid_bridge: {error}")
    print(f"{args.command}: {args.bridge_dir} matches the pinned bridge files")


if __name__ == "__main__":
    main()
