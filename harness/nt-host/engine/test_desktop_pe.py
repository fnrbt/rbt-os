"""Check that stripping a real desktop DLL keeps its import address table read-only.

python3 -I -B harness/nt-host/engine/test_desktop_pe.py ABSOLUTE_CACHE

Runs native.py's own strip step on the cached usp10.dll, in a child process whose
PATH holds no programs. Needs only a populated module cache, which it only reads.
"""
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory

HERE = Path(__file__).resolve().parent
USP10 = 'out/dll/win32/usp10/usp10.dll'
EXECUTE, READ, WRITE = 0x20000000, 0x40000000, 0x80000000


def require(condition, message):
    if not condition:
        raise SystemExit(f'test_desktop_pe: {message}')


def check_iat(path, label):
    """Require one readable, non-writable, non-executable section to hold the IAT."""
    import pefile

    with pefile.PE(str(path), fast_load=True) as pe:
        iat = pe.OPTIONAL_HEADER.DATA_DIRECTORY[pefile.DIRECTORY_ENTRY['IMAGE_DIRECTORY_ENTRY_IAT']]
        start, end = iat.VirtualAddress, iat.VirtualAddress + iat.Size
        require(start and iat.Size, f'{label}: no IAT')
        holders = [section for section in pe.sections if section.VirtualAddress <= start
                   and end <= section.VirtualAddress + section.SizeOfRawData]
        require(len(holders) == 1, f'{label}: the IAT is not inside one file-backed section')
        access = holders[0].Characteristics & (EXECUTE | READ | WRITE)
        require(access == READ, f'{label}: IAT section access is {access:#x}, not read-only {READ:#x}')


def child(cache, work):
    sys.path[:0] = [str(HERE), str(HERE.parents[2] / 'user/nt/modules'), str(cache / 'pefile.whl')]
    import native

    for tool in ('objcopy', 'x86_64-w64-mingw32-objcopy'):
        require(shutil.which(tool) is None, f'{tool} is reachable through PATH')
    source, target = cache / USP10, work / 'usp10.dll'
    original = source.read_bytes()
    check_iat(source, 'upstream usp10.dll')
    native._strip_desktop_extra(cache, source, target)
    require(source.read_bytes() == original, 'the cached usp10.dll changed')
    check_iat(target, 'stripped usp10.dll')
    print('test_desktop_pe: the stripped usp10.dll keeps a read-only IAT')


def main(cache):
    with TemporaryDirectory(prefix='desktop-pe-') as name:
        work = Path(name)
        empty = work / 'empty'
        empty.mkdir()
        return subprocess.run([sys.executable, '-I', '-B', __file__, '--child', cache, work],
                              env={'PATH': str(empty)}, timeout=120).returncode


if __name__ == '__main__':
    arguments = sys.argv[1:]
    if len(arguments) == 3 and arguments[0] == '--child':
        child(Path(arguments[1]), Path(arguments[2]))
    elif len(arguments) == 1 and Path(arguments[0]).is_absolute():
        raise SystemExit(main(Path(arguments[0])))
    else:
        raise SystemExit('usage: test_desktop_pe.py ABSOLUTE_CACHE')
