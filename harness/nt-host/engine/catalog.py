"""Build and grant the Windows packages that Home offers.

catalog.py build [--split-trace] CACHE OUT MANIFEST...
                     build 1-8 packages, then write OUT/index
catalog.py args OUT  print QEMU's arguments, one per line
catalog.py selector OUT NUMBER ID
                     write package NUMBER's launch selector to standard output

selector makes the checks of args on the whole catalog, then requires ID to be the
exact installed ID of package NUMBER, such as nt:org.example.app. It writes the
image RVA of the package's EXE in 64 KiB units, as a little-endian u16, then ID
without a NUL. That is a description, not a grant. No other command writes one,
and args never mentions it. An administrator supplies it separately, and the
guest must match it against the artifact and unit that it really installed.

--split-trace compiles in the split engine's launch trace, for diagnosis only.
The environment cannot turn it on: build drops every inherited RBT_NT_ variable.

Package N is OUT/N/engine.pages. The guest reads each one from its own fw_cfg
file, so no package is copied into a combined image. user/nt/NtCatalog.fs reads
the index and describes its format; the two must agree.

OUT/digests stays on the host. It holds the SHA-256 of the index and of each
image as it was built, in sha256sum's format. args rejects a catalog whose
files have changed since. QEMU opens them again by name, so do not touch OUT
between args and the launch. A failed build leaves no index: OUT grants nothing.

A shell must check the exit status before it uses the arguments:
    lines=$(python3 catalog.py args "$out") || exit
    mapfile -t grants <<<"$lines"
QEMU allows 32 fw_cfg files by default. A machine with more of them needs
-global fw_cfg_io.x-file-slots=64, which this script does not add.
"""

import hashlib
import os
from pathlib import Path
import re
import stat
import struct
import subprocess
import sys

import bootmedia

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
KEY = 'opt/fsc/home-nt'
HEADER = struct.Struct('<4sBBH')  # Magic, version, package count, zero.
RECORD = struct.Struct('<IBB')  # Pages, ID length, label length; then both texts.
MAGIC, VERSION = b'RNTC', 1
PACKAGE_MAX = 8
TEXT_MAX = 63
INDEX_MAX = HEADER.size + PACKAGE_MAX * (RECORD.size + 2 * TEXT_MAX)
PAGE = 4096
PAGES_MAX = 16392  # 64 MiB of pages and the engine's eight-page header.
IDENTIFIER = re.compile(r'[a-z][a-z0-9.-]{0,62}')
LABEL = re.compile(r'[ -~]{1,63}')
INSTALLED = 'nt:'  # NtCatalog.fs puts this before a package ID.

# The parts of an RBP7 image that selector reads. compose.py's emit writes them,
# but importing it would need pefile.
BASE = 0x8000000000
WIDE_HEADER = 128  # Pages.
GRANT_MAX = 16
RAW, READ_ONLY, EXECUTE = 0, 1, 2  # Page kinds. RAW holds boot file bytes.
FILES_START, FILES_END = 0xc000000, 0x10000000
SYSTEM_START, SYSTEM_END = 0x1900000, 0x4000000  # Image windows in volume.c.
EXTERNAL_START, EXTERNAL_END = 0x10200000, 0x3fc00000
UNIT = 0x10000
PE_SIZE = 24 + 60  # The PE header through SizeOfImage.


def menu_titles(label):
    """Return a package's two titles in RunnerMenu.fs, in lower case."""
    return {label.lower(), 'fresh ' + label.lower()}


def check_names(names):
    """Require 1-8 valid (ID, label) pairs with distinct IDs and menu titles."""
    if not 1 <= len(names) <= PACKAGE_MAX:
        raise ValueError(f'need 1-{PACKAGE_MAX} packages, not {len(names)}')
    seen, titles = set(), set()
    for identifier, label in names:
        # AppRunner allows neither '..' nor a final '.' in an app ID.
        if (not isinstance(identifier, str) or not IDENTIFIER.fullmatch(identifier)
                or '..' in identifier or identifier.endswith('.')):
            raise ValueError(f'invalid package ID: {identifier!r}')
        if not isinstance(label, str) or not LABEL.fullmatch(label):
            raise ValueError(f'{identifier}: the label must be 1-{TEXT_MAX} printable ASCII characters: {label!r}')
        if identifier in seen:
            raise ValueError(f'duplicate package ID: {identifier}')
        if titles & menu_titles(label):
            raise ValueError(f'{identifier}: ambiguous label in the menu: {label!r}')
        seen.add(identifier)
        titles |= menu_titles(label)


def inspect_image(path):
    """Return the page count and SHA-256 of one complete engine image."""
    with open(path, 'rb') as file:
        info = os.fstat(file.fileno())
        if not stat.S_ISREG(info.st_mode):
            raise ValueError(f'{path}: not a regular file')
        pages, rest = divmod(info.st_size, PAGE)
        if rest or not 2 <= pages <= PAGES_MAX or file.read(4) not in (b'RBP6', b'RBP7'):
            raise ValueError(f'{path}: not an engine image of at most {PAGES_MAX} pages ({info.st_size} bytes)')
        file.seek(0)
        digest = hashlib.file_digest(file, 'sha256').hexdigest()
        if file.tell() != info.st_size:
            raise ValueError(f'{path}: changed while being read')
    return pages, digest


def encode(packages):
    """Return the index for (ID, label, pages) tuples."""
    check_names([package[:2] for package in packages])
    data = bytearray(HEADER.pack(MAGIC, VERSION, len(packages), 0))
    for identifier, label, pages in packages:
        data += RECORD.pack(pages, len(identifier), len(label))
        data += identifier.encode('ascii') + label.encode('ascii')
    return bytes(data)


def decode(data):
    """Return an index's (ID, label, pages) tuples. Reject what the guest would."""
    if not HEADER.size <= len(data) <= INDEX_MAX:
        raise ValueError(f'invalid index size: {len(data)} bytes')
    magic, version, count, reserved = HEADER.unpack_from(data)
    if magic != MAGIC or version != VERSION or reserved:
        raise ValueError('invalid index header')
    packages = []
    offset = HEADER.size
    for _ in range(count):
        if len(data) - offset < RECORD.size:
            raise ValueError('truncated index')
        pages, first, second = RECORD.unpack_from(data, offset)
        offset += RECORD.size
        if len(data) - offset < first + second:
            raise ValueError('truncated index')
        identifier = data[offset:offset + first].decode('ascii')
        label = data[offset + first:offset + first + second].decode('ascii')
        offset += first + second
        if not 2 <= pages <= PAGES_MAX:
            raise ValueError(f'{identifier!r}: invalid page count: {pages}')
        packages.append((identifier, label, pages))
    if offset != len(data):
        raise ValueError('trailing bytes in the index')
    check_names([package[:2] for package in packages])
    return packages


def digest_list(index, images):
    """Return the contents of OUT/digests for the index's bytes and the images' digests."""
    lines = [f'{hashlib.sha256(index).hexdigest()}  index\n']
    lines += [f'{digest}  {number}/engine.pages\n' for number, digest in enumerate(images)]
    return ''.join(lines).encode('ascii')


def withdraw(out):
    """Remove a published catalog, starting with the index that grants it."""
    for name in ('index', '.index.new', 'digests'):
        (out / name).unlink(missing_ok=True)


def publish(out, packages, images):
    """Grant (ID, label, pages) tuples whose images had these digests when built."""
    data = encode(packages)
    withdraw(out)
    (out / 'digests').write_bytes(digest_list(data, images))
    pending = out / '.index.new'
    pending.write_bytes(data)
    os.replace(pending, out / 'index')


def build(cache, out, manifests, split_trace=False):
    from app import package_manifest
    out = Path(out).resolve()
    # If anything below fails, no earlier catalog may pass for this one.
    withdraw(out)
    if not 1 <= len(manifests) <= PACKAGE_MAX:
        raise ValueError(f'need 1-{PACKAGE_MAX} manifests, not {len(manifests)}')
    # package_manifest needs absolute paths. Do not resolve them: it rejects symlinks.
    paths = [Path(manifest).absolute() for manifest in manifests]
    # Reject every bad manifest before the first long build.
    inputs = [package_manifest(path) for path in paths]
    names = [(manifest['id'], manifest['label']) for manifest in inputs]
    check_names(names)
    cache = Path(cache).resolve(strict=True)
    # Only the manifest may select a package's program, DLLs and options.
    environment = {name: value for name, value in os.environ.items()
                   if not name.startswith('RBT_NT_') and name not in ('NT_CAPDLLS', 'NT_PUZZLES')}
    if split_trace:
        environment['RBT_NT_SPLIT_TRACE'] = '1'

    out.mkdir(parents=True, exist_ok=True)
    packages, images = [], []
    for number, (path, before, name) in enumerate(zip(paths, inputs, names)):
        work = out / str(number)
        image = work / 'engine.pages'
        image.unlink(missing_ok=True)  # Never mistake an old image for this one.
        # pack.py finds bridge.S relative to the repository root.
        subprocess.run(['bash', str(HERE / 'build.sh'), str(cache), str(work), '--desktop'],
                       cwd=ROOT, check=True,
                       env={**environment, 'RBT_NT_SPLIT': '1', 'RBT_NT_PACKAGE': str(path)})
        # build.sh read the manifest again. The index must describe that program.
        if package_manifest(path) != before:
            raise ValueError(f'{path}: changed during its build')
        # Take the digest now, not after the remaining long builds.
        pages, digest = inspect_image(image)
        packages.append((*name, pages))
        images.append(digest)
    publish(out, packages, images)
    print(f'{out / "index"}: {len(packages)} packages')


def verify(out):
    """Check a whole catalog. Return its index path, packages and image paths."""
    out = Path(out).resolve(strict=True)
    index = out / 'index'
    if not index.is_file():
        raise ValueError(f'{index}: missing or not a regular file')
    with open(index, 'rb') as file:
        data = file.read(INDEX_MAX + 1)
    packages = decode(data)
    files, digests = [], []
    for number, (identifier, _, pages) in enumerate(packages):
        image = out / str(number) / 'engine.pages'
        actual, digest = inspect_image(image)
        if actual != pages:
            raise ValueError(f'{image}: {actual} pages, but the index gives {identifier} {pages}')
        files.append(image)
        digests.append(digest)
    if (out / 'digests').read_bytes() != digest_list(data, digests):
        raise ValueError(f'{out}: files changed since the build; "sha256sum -c digests" there names them')
    return index, packages, files


def arguments(out):
    """Return the QEMU arguments that grant a checked catalog."""
    index, _, images = verify(out)
    files = [(KEY, index), *((f'{KEY}-{number}', image) for number, image in enumerate(images))]
    result = []
    for key, path in files:
        value = str(path)
        if '\n' in value or '\r' in value:
            raise ValueError(f'a line cannot hold this path: {value!r}')
        # QEMU's option parser reads a doubled comma as a literal one.
        result += ['-fw_cfg', f'name={key},file={value.replace(",", ",,")}']
    return result


class Image:
    """The mapped pages of one RBP7 image, by the rules of ntDecodePages in os/usermode.fs.

    Only the page directory stays in memory, never the pages themselves.
    """

    def __init__(self, file):
        self.file = file
        count = os.fstat(file.fileno()).st_size // PAGE - WIDE_HEADER
        header = file.read(WIDE_HEADER * PAGE)
        if header[:4] != b'RBP7' or count < 1:
            raise ValueError('not an RBP7 image, so it holds no external program')
        grants, = struct.unpack_from('<H', header, 8)
        start = (10 + 2 * grants + 3) & ~3
        end = start + 4 * count
        if not 1 <= grants <= GRANT_MAX or end > len(header):
            raise ValueError('invalid page directory counts')
        if any(header[10 + 2 * grants:start]) or any(header[end:]):
            raise ValueError('page directory padding is not zero')
        self.pages = {}  # RVA to (kind, page number in the file).
        last = -1
        for number, (tag,) in enumerate(struct.iter_unpack('<I', header[start:end]), WIDE_HEADER):
            rva, kind = tag & ~3, tag & 3
            if rva % PAGE or rva <= last or (kind == RAW) != (FILES_START <= rva < FILES_END):
                raise ValueError(f'invalid page tag {tag:#x}')
            self.pages[rva] = kind, number
            last = rva

    def kind(self, rva):
        """Return the kind of the page that holds rva, or None if it is not mapped."""
        return self.pages.get(rva & -PAGE, (None, 0))[0]

    def read(self, rva, size, kind):
        """Return size bytes at rva, all from pages of one kind."""
        data = bytearray()
        while len(data) < size:
            at = rva + len(data)
            found, number = self.pages.get(at & -PAGE, (None, 0))
            if found != kind:
                raise ValueError(f'RVA {at:#x} is not mapped as expected')
            self.file.seek(number * PAGE + at % PAGE)
            part = self.file.read(min(PAGE - at % PAGE, size - len(data)))
            if not part:
                raise ValueError('image truncated while being read')
            data += part
        return bytes(data)


def boot_files(image):
    """Return the boot volume's files as {lower-case name: (offset, size, image RVA)}."""
    start = bootmedia.HEADER.size
    count, reserved = bootmedia.HEADER.unpack(image.read(bootmedia.ADDRESS, start, READ_ONLY))
    if not 1 <= count <= bootmedia.FILE_MAX or reserved:
        raise ValueError('malformed boot volume directory')
    length = bootmedia.page_count(count) * PAGE
    if any(image.kind(bootmedia.ADDRESS + at) is not None
           for at in range(length, bootmedia.PAGES_MAX * PAGE, PAGE)):
        raise ValueError('malformed boot volume directory: a page that it does not need')
    data = image.read(bootmedia.ADDRESS, length, READ_ONLY)
    end = start + count * bootmedia.RECORD.size
    if any(data[end:]):
        raise ValueError('malformed boot volume directory')
    files, images = {}, set()
    for offset, size, rva, reserved, encoded in bootmedia.RECORD.iter_unpack(data[start:end]):
        name, _, rest = encoded.decode('utf-16-le').partition('\0')
        key = name.lower()
        if (not name or not name.isascii() or not name.isprintable() or 2 * len(name) == len(encoded)
                or rest.strip('\0')):
            raise ValueError(f'invalid boot file name: {name!r}')
        if (reserved or offset % PAGE or not FILES_START <= offset < FILES_END or not 0 < size <= FILES_END - offset
                or rva and (rva % UNIT or not (SYSTEM_START <= rva < SYSTEM_END
                                               or EXTERNAL_START <= rva < EXTERNAL_END))):
            raise ValueError(f'invalid boot file record: {name}')
        if key in files or rva and rva in images:
            raise ValueError(f'ambiguous boot file record: {name}')
        files[key] = offset, size, rva
        images.add(rva)
    return files


def launch_name(image, files):
    """Return the lower-case name of the program in the sealed launch record."""
    from app import (COMMAND_MAX, DIRECTORY_MAX, LAUNCH_FILE, LAUNCH_HEADER, LAUNCH_MAGIC, LAUNCH_NONINTERACTIVE,
                     LAUNCH_PACKAGE, LAUNCH_VERSION, NAME_MAX, PEER_FILE, SYSTEM)
    if LAUNCH_FILE not in files:
        raise ValueError(f'no {LAUNCH_FILE}, so no external launch')
    if PEER_FILE in files:
        raise ValueError(f'{PEER_FILE}: a domain proof launches two programs')
    offset, size, rva = files[LAUNCH_FILE]
    limits = len(SYSTEM) + NAME_MAX + 2, COMMAND_MAX, DIRECTORY_MAX + 1  # Each with its NUL.
    if rva or not LAUNCH_HEADER.size <= size <= LAUNCH_HEADER.size + 2 * sum(limits):
        raise ValueError(f'{LAUNCH_FILE}: invalid boot file record')
    data = image.read(offset, size, RAW)
    magic, version, total, flags, *lengths = LAUNCH_HEADER.unpack_from(data)
    # Every catalog image is built from a manifest, which sets LAUNCH_PACKAGE.
    # Neither flag reaches the selector.
    if (magic != LAUNCH_MAGIC or version != LAUNCH_VERSION or total != size
            or flags & ~LAUNCH_NONINTERACTIVE != LAUNCH_PACKAGE
            or not all(1 <= length <= limit for length, limit in zip(lengths, limits))
            or LAUNCH_HEADER.size + 2 * sum(lengths) != size):
        raise ValueError(f'{LAUNCH_FILE}: invalid header')
    strings, at = [], LAUNCH_HEADER.size
    for length in lengths:
        text = data[at:at + 2 * length].decode('utf-16-le')
        at += 2 * length
        if text.find('\0') != len(text) - 1:
            raise ValueError(f'{LAUNCH_FILE}: invalid string')
        strings.append(text[:-1])
    application, command, _ = strings
    prefix = SYSTEM + '\\'
    name = application[len(prefix):]
    if not application.startswith(prefix) or '\\' in name or not name.lower().endswith('.exe'):
        raise ValueError(f'{LAUNCH_FILE}: invalid application: {application!r}')
    quoted = f'"{application}"'
    if command != quoted and not command.startswith(quoted + ' '):
        raise ValueError(f'{LAUNCH_FILE}: the command line names another program')
    return name.lower()


def is_program(image, name, record):
    """Check one external boot file's PE headers. Say whether it is an EXE, not a DLL."""
    offset, size, rva = record
    if size < 0x40:
        raise ValueError(f'{name}: not a PE file')
    dos = image.read(offset, 0x40, RAW)
    at, = struct.unpack_from('<I', dos, 0x3c)
    if dos[:2] != b'MZ' or at > size - PE_SIZE:
        raise ValueError(f'{name}: not a PE file')
    data = image.read(offset + at, PE_SIZE, RAW)
    signature, machine = struct.unpack_from('<4sH', data)
    flags, magic = struct.unpack_from('<HH', data, 22)
    entry, = struct.unpack_from('<I', data, 24 + 16)
    base, = struct.unpack_from('<Q', data, 24 + 24)
    length, = struct.unpack_from('<I', data, 24 + 56)
    if signature != b'PE\0\0' or machine != 0x8664 or magic != 0x20b or not flags & 2:
        raise ValueError(f'{name}: not an AMD64 PE image')
    # native.py rebases each external file to where it maps the image.
    if base != BASE + rva or not 0 < length <= EXTERNAL_END - rva or image.kind(rva) is None:
        raise ValueError(f'{name}: the image is not mapped at its RVA {rva:#x}')
    if flags & 0x2000:
        return False
    if not 0 < entry < length or image.kind(rva + entry) != EXECUTE:
        raise ValueError(f'{name}: the entry point is not mapped executable code')
    return True


def program_unit(path):
    """Return the image RVA, in 64 KiB units, of the one EXE that an engine image launches."""
    with open(path, 'rb') as file:
        image = Image(file)
        files = boot_files(image)
        name = launch_name(image, files)
        programs = [other for other, record in files.items()
                    if record[2] >= EXTERNAL_START and is_program(image, other, record)]
        if programs != [name]:
            raise ValueError(f'launches {name}, but its external programs are {programs}')
        return files[name][2] // UNIT


def selector(out, number, expected):
    """Return the selector for package number, whose installed ID must be expected."""
    if not re.fullmatch(r'0|[1-9][0-9]{0,2}', number):
        raise ValueError(f'not a canonical package number: {number!r}')
    # Check every package, not only the selected one.
    _, packages, images = verify(out)
    if int(number) >= len(packages):
        raise ValueError(f'no package {number} in a catalog of {len(packages)}')
    installed = INSTALLED + packages[int(number)][0]
    if installed != expected:
        raise ValueError(f'package {number} is {installed}, not {expected!r}')
    path = images[int(number)]
    try:
        unit = program_unit(path)
    except ValueError as error:
        raise ValueError(f'{path}: {error}') from None
    return struct.pack('<H', unit) + installed.encode('ascii')


def main(argv):
    try:
        split_trace = argv[:2] == ['build', '--split-trace']
        operands = argv[2 if split_trace else 1:]
        # A path that starts with '-' must be written as ./-name.
        if (argv[:1] == ['build'] and len(operands) >= 3
                and not any(operand.startswith('-') for operand in operands)):
            build(operands[0], operands[1], operands[2:], split_trace)
        elif len(argv) == 2 and argv[0] == 'args':
            # Print only after every check. Paths need not be valid UTF-8.
            sys.stdout.buffer.write(os.fsencode('\n'.join(arguments(argv[1])) + '\n'))
        elif len(argv) == 4 and argv[0] == 'selector':
            sys.stdout.buffer.write(selector(*argv[1:]))
        else:
            raise SystemExit('usage: catalog.py build [--split-trace] CACHE OUT MANIFEST... | args OUT'
                             ' | selector OUT NUMBER ID')
    except subprocess.CalledProcessError as error:
        raise SystemExit(f'catalog.py: build.sh failed with status {error.returncode}')
    except (KeyError, OSError, TypeError, ValueError) as error:
        raise SystemExit(f'catalog.py: {error}')


if __name__ == '__main__':
    sys.dont_write_bytecode = True
    main(sys.argv[1:])
