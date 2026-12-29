"""The private files at the end of each NT disk partition.

A partition is its legacy sectors, unchanged, then a CowFs volume, then one
trailer sector: b'RBTNTFS1', the number of legacy sectors, the number of 4 KiB
CowFs blocks (both 64-bit little endian), and zeros.

Only the repository's own CowFs touches the volume, through nt_profile_media.fsx,
so this needs dotnet. Images must not be in use by a running machine. Reads never
write to the image. Paths start with one of SUBTREES and may use either slash;
case is ignored as in NT.
"""
import errno
import os
from pathlib import Path
import struct
import subprocess
from tempfile import TemporaryDirectory


SECTOR = 512
BLOCK_SECTORS = 8
MAGIC = b'RBTNTFS1'
TRAILER = struct.Struct('<8sQQ')
# CowFs blocks behind each desktop partition, and behind A if it carries a game.
DESKTOP_BLOCKS = 4096
GAME_BLOCKS = 49152
SUBTREES = ('W', 'D', 'P', 'Hives')

SCRIPT = Path(__file__).resolve().with_name('nt_profile_media.fsx')
# Status, depth, name bytes, data bytes; then the UTF-16LE name and the data.
ANSWER = struct.Struct('<BIIQ')
FILE, MISSING, MISSING_IN_EMPTY, IS_DIRECTORY, NOT_DIRECTORY, TOO_LARGE = range(6)


class NotFound(FileNotFoundError):
    """No such path in a sound volume.

    depth is the index of the first missing component, so 0 means that the whole
    subtree is absent. empty tells that its parent directory has no entries.
    """
    def __init__(self, path, depth, empty):
        super().__init__(errno.ENOENT, os.strerror(errno.ENOENT), path)
        self.depth = depth
        self.empty = empty


def partition_sectors(legacy, blocks):
    return legacy + blocks * BLOCK_SECTORS + 1


def trailer_sector(legacy, blocks):
    return TRAILER.pack(MAGIC, legacy, blocks).ljust(SECTOR, b'\0')


def read_trailer(image, start, sectors):
    """Return (legacy sectors, CowFs blocks) of a partition; anything but an exact fit is an error."""
    with open(image, 'rb') as disk:
        data = os.pread(disk.fileno(), SECTOR, (start + sectors - 1) * SECTOR)
    if len(data) != SECTOR:
        raise ValueError(f'{image}: truncated before the private files trailer')
    magic, legacy, blocks = TRAILER.unpack_from(data)
    if magic != MAGIC:
        raise ValueError(f'{image}: partition at LBA {start} has no private files trailer')
    if (data != trailer_sector(legacy, blocks) or not legacy or not blocks
            or partition_sectors(legacy, blocks) != sectors):
        raise ValueError(f'{image}: invalid private files trailer at LBA {start + sectors - 1}')
    return legacy, blocks


def run_script(*args):
    try:
        result = subprocess.run(['dotnet', 'fsi', '--define:HOST_TEST', '--exec', str(SCRIPT), *map(str, args)],
                                stdin=subprocess.DEVNULL, capture_output=True, text=True, errors='replace')
    except OSError as error:
        # Never a FileNotFoundError, which callers take for a missing NT file.
        raise ValueError(f'private files need dotnet: {error}') from error
    if result.returncode:
        raise ValueError(f'private files: {(result.stderr or result.stdout).strip()}')


def format_volumes(image, volumes):
    """Format the CowFs range of each (start LBA, legacy sectors, blocks) on new, blank media.

    The trailers come last, so an interrupted run leaves none.
    """
    volumes = list(volumes)
    ranges = []
    for start, legacy, blocks in volumes:
        ranges += [(start + legacy) * SECTOR, blocks]
    run_script('format', Path(image).resolve(strict=True), *ranges)
    with open(image, 'r+b') as disk:
        for start, legacy, blocks in volumes:
            disk.seek((start + partition_sectors(legacy, blocks) - 1) * SECTOR)
            disk.write(trailer_sector(legacy, blocks))
        disk.flush()
        os.fsync(disk.fileno())


def query(command, image, start, sectors, paths):
    """Return [(status, depth, name, data)] from one read transaction."""
    for path in paths:
        subtree = path.replace('\\', '/').partition('/')[0]
        if subtree.upper() not in map(str.upper, SUBTREES):
            raise ValueError(f'path must start with one of {", ".join(SUBTREES)}: {path!r}')
    image = Path(image).resolve(strict=True)
    legacy, blocks = read_trailer(image, start, sectors)
    encoded = [path.replace('/', '\\').encode('utf-16-le', 'surrogatepass').hex() for path in paths]
    with TemporaryDirectory(prefix='nt-files-') as temporary:
        output = Path(temporary) / 'answers'
        run_script(command, image, (start + legacy) * SECTOR, blocks, output, *encoded)
        data = output.read_bytes()
    answers = []
    pos = 0
    while pos < len(data):
        status, depth, name_bytes, size = ANSWER.unpack_from(data, pos)
        pos += ANSWER.size
        name = data[pos:pos + name_bytes].decode('utf-16-le', 'surrogatepass')
        pos += name_bytes
        answers.append((status, depth, name, data[pos:pos + size]))
        pos += size
    if pos != len(data):
        raise ValueError('private files: truncated answer')
    return answers


def check_status(status, depth, path):
    if status in (MISSING, MISSING_IN_EMPTY):
        raise NotFound(path, depth, status == MISSING_IN_EMPTY)
    if status == IS_DIRECTORY:
        raise IsADirectoryError(errno.EISDIR, os.strerror(errno.EISDIR), path)
    if status == NOT_DIRECTORY:
        raise NotADirectoryError(errno.ENOTDIR, os.strerror(errno.ENOTDIR), path)
    if status == TOO_LARGE:
        raise ValueError(f'sparse file is larger than its volume: {path!r}')
    if status != FILE:
        raise ValueError(f'private files: unknown status {status}')


def read_files(image, partition_start_lba, partition_sectors, paths) -> dict[str, bytes]:
    """Read several files, keyed by the paths as given, with one start of dotnet."""
    paths = list(dict.fromkeys(paths))
    if not paths:
        return {}
    answers = query('read', image, partition_start_lba, partition_sectors, paths)
    if len(answers) != len(paths):
        raise ValueError('private files: wrong number of answers')
    files = {}
    for path, (status, depth, _, data) in zip(paths, answers):
        check_status(status, depth, path)
        files[path] = data
    return files


def read_file(image, partition_start_lba, partition_sectors, path: str) -> bytes:
    """Read the default stream of one file."""
    return read_files(image, partition_start_lba, partition_sectors, [path])[path]


def list_files(image, partition_start_lba, partition_sectors, path: str) -> dict[str, bytes]:
    """Read every file of one flat directory, keyed by its stored name.

    A subdirectory raises IsADirectoryError rather than being left out.
    """
    files = {}
    for status, depth, name, data in query('list', image, partition_start_lba, partition_sectors, [path]):
        check_status(status, depth, f'{path}/{name}' if name else path)
        files[name] = data
    return files
