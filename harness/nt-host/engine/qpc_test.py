"""Host regression test of NtQueryPerformanceCounter without a trap.

PYTHONPATH=CACHE/pefile.whl python3 -B harness/nt-host/engine/qpc_test.py CACHE

Assembles probe_fast.S through pack.map_fast in all three configurations, then runs
the synchronous desktop split's page and boot.c's RbtQueryPerformanceCounter in
qpc_test.c. The service number comes from the stock client NTDLL. Needs Linux on
x86-64, clang and llvm-objcopy, but no engine build. CC overrides clang for the C.
"""
import os
from pathlib import Path
import platform
import re
import subprocess
import sys
from tempfile import TemporaryDirectory
from unittest import mock

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE.parents[2] / 'user/nt/modules')]

import pefile

import pack

NAME = 'QueryPerformanceCounter'
ENTRY = 0x400
RDTSC = b'\x0f\x31'
PRODUCTION = (r'LONG64 RbtCall\(', r'static DECLSPEC_NORETURN void exit_instance\(',
              r'LARGE_INTEGER NTAPI RbtQueryPerformanceCounter\(')


def require(condition, message):
    if not condition:
        raise SystemExit(f'qpc_test: {message}')


def service_number(cache):
    """The number in NTDLL's own stub, which must be the kernel table's."""
    with pefile.PE(str(cache / 'engine-amd64/client-amd64/dll/ntdll/ntdll.dll'), fast_load=True) as dll:
        dll.parse_data_directories(directories=[0])
        address, = [export.address for export in dll.DIRECTORY_ENTRY_EXPORT.symbols
                    if export.name == b'Nt' + NAME.encode()]
        stub = re.fullmatch(rb'\xb8(....)\x49\x89\xca\x0f\x05\xc3', dll.get_data(address, 11), re.DOTALL)
    require(stub, f'unexpected Nt{NAME} stub')
    number = int.from_bytes(stub[1], 'little')
    table = (cache / 'src/ntoskrnl/include/sysfuncs.h').read_text()
    services = re.findall(r'^\s*SVC_\((\w+),\s*(\d+)\)', table, re.MULTILINE)
    require(number < len(services) and services[number] == (NAME, '2'),
            f'NTDLL and sysfuncs.h disagree on service {number:#x}')
    return number


def assemble(directory, desktop, asynchronous):
    """The page that map_fast packs for one configuration, after its own checks."""
    stage = directory / f'fast-{desktop}{asynchronous}'
    stage.mkdir()
    pages = {}
    with mock.patch.dict(os.environ, RBT_NT_DESKTOP_SPLIT=str(desktop), RBT_NT_ASYNC=str(asynchronous)):
        pack.map_fast(stage, pages)
    slot = pack.FAST - pack.PAGE if desktop else pack.FAST
    require(list(pages) == [slot] and pages[slot][0] == 2 and len(pages[slot][1]) == pack.PAGE,
            'map_fast did not pack one executable page')
    return bytes(pages[slot][1])


def cut(source, first):
    """One top-level function. Fails if it is gone, so that it cannot drop out unnoticed."""
    found = re.findall(rf'^{first}.*?^}}\n', source, re.MULTILINE | re.DOTALL)
    require(len(found) == 1, f'boot.c: expected one {first}')
    return found[0]


def main(cache):
    require(sys.platform == 'linux' and platform.machine() == 'x86_64', 'requires Linux on x86-64')
    number = service_number(cache)
    with TemporaryDirectory(prefix='qpc-test-') as name:
        work = Path(name)
        for desktop, asynchronous in ((0, 0), (1, 1)):
            page = assemble(work, desktop, asynchronous)
            require(RDTSC not in page and not page[ENTRY:].strip(b'\xcc'),
                    f'QPC entry in desktop={desktop} async={asynchronous}')
        page = assemble(work, 1, 0)
        require(page.count(RDTSC) == 1 and page.index(RDTSC) > ENTRY, 'expected one RDTSC, in the QPC entry')
        (work / 'fast.bin').write_bytes(page)

        source = (HERE / 'boot.c').read_text()
        (work / 'production.inc').write_text('\n'.join(cut(source, first) for first in PRODUCTION))
        subprocess.run([os.getenv('CC') or 'clang', '-std=gnu11', '-O2', '-Wall', '-Wextra', '-Werror', '-pthread',
                        f'-DSERVICE={number:#x}', '-I', work, '-o', work / 'qpc_test', HERE / 'qpc_test.c'],
                       check=True)
        print(f'Nt{NAME} is service {number:#x}; only the synchronous desktop split has its entry', flush=True)
        result = subprocess.run([work / 'qpc_test', work / 'fast.bin'], timeout=120)
        require(result.returncode == 0, f'qpc_test.c failed ({result.returncode})')


if __name__ == '__main__':
    if len(sys.argv) != 2:
        raise SystemExit('usage: qpc_test.py CACHE')
    main(Path(sys.argv[1]).resolve())
