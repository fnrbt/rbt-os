#!/usr/bin/env python3
"""Check statically that the probes bind through a stock wsock32.dll.

validate.py REACTOS_CACHE STAGE

STAGE holds wsockguest.exe, wsockdeny.exe, wsock32.dll and rbttcp.dll. The only other
modules granted are those the desktop split supplies, so any further dependency fails.
"""

import os
from pathlib import Path
from shutil import copyfile
import sys
from tempfile import TemporaryDirectory

PROBES = ('wsockguest.exe', 'wsockdeny.exe')
PRIVATE = ('wsock32.dll', 'rbttcp.dll')

# The ordinals of the Winsock 1.1 ABI, not taken from the DLL under test.
ORDINALS = {
    1: 'accept', 2: 'bind', 3: 'closesocket', 4: 'connect', 5: 'getpeername', 6: 'getsockname',
    7: 'getsockopt', 8: 'htonl', 9: 'htons', 10: 'inet_addr', 11: 'inet_ntoa', 12: 'ioctlsocket',
    13: 'listen', 14: 'ntohl', 15: 'ntohs', 16: 'recv', 17: 'recvfrom', 18: 'select', 19: 'send',
    20: 'sendto', 21: 'setsockopt', 22: 'shutdown', 23: 'socket',
    51: 'gethostbyaddr', 52: 'gethostbyname', 53: 'getprotobyname', 54: 'getprotobynumber',
    55: 'getservbyname', 56: 'getservbyport', 57: 'gethostname',
    101: 'WSAAsyncSelect', 102: 'WSAAsyncGetHostByAddr', 103: 'WSAAsyncGetHostByName',
    104: 'WSAAsyncGetProtoByNumber', 105: 'WSAAsyncGetProtoByName', 106: 'WSAAsyncGetServByPort',
    107: 'WSAAsyncGetServByName', 108: 'WSACancelAsyncRequest', 109: 'WSASetBlockingHook',
    110: 'WSAUnhookBlockingHook', 111: 'WSAGetLastError', 112: 'WSASetLastError',
    113: 'WSACancelBlockingCall', 114: 'WSAIsBlocking', 115: 'WSAStartup', 116: 'WSACleanup',
    151: '__WSAFDIsSet',
}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def exports(pefile, path):
    """Return {ordinal: (name, RVA, forwarder)}."""
    with pefile.PE(str(path), fast_load=True) as pe:
        pe.parse_data_directories(directories=[pefile.DIRECTORY_ENTRY['IMAGE_DIRECTORY_ENTRY_EXPORT']])
        return {s.ordinal: (s.name and s.name.decode(), s.address, s.forwarder and s.forwarder.decode())
                for s in pe.DIRECTORY_ENTRY_EXPORT.symbols}


def validate(cache, stage):
    root = Path(__file__).resolve().parents[3]
    sys.path[:0] = [str(root / 'harness/nt-host/engine'), str(root / 'user/nt/modules'), str(cache / 'pefile.whl')]
    os.environ['RBT_NT_DESKTOP_SPLIT'] = '1'  # Before the import: native.py picks its trees by this.
    import pefile
    from closure import plan_closure
    from native import EXTERNAL_LIMIT, NTDLL_BASE, desktop_providers

    system = {path.name: path for path in desktop_providers(cache)}
    require(not system.keys() & {*PRIVATE, *PROBES}, 'the desktop already supplies a private file')

    legacy = exports(pefile, stage / 'wsock32.dll')
    modern = {name: rva for name, rva, forwarder in exports(pefile, system['ws2_32.dll']).values()
              if name and not forwarder}
    for ordinal, name in ORDINALS.items():
        require(ordinal in legacy, f'wsock32.dll does not export #{ordinal} ({name})')
        require(legacy[ordinal][0] == name and legacy[ordinal][2] == f'ws2_32.{name}',
                f'wsock32.dll #{ordinal} is {legacy[ordinal]}, not a forwarder to ws2_32.{name}')
        require(name in modern, f'ws2_32.dll does not implement {name}')
    code = [name for name, _, forwarder in legacy.values() if not forwarder]
    require(not code, f'wsock32.dll implements {code} itself')
    others = {forwarder.split('.')[0].lower() for _, _, forwarder in legacy.values()} - {'ws2_32'}
    print(f'wsock32.dll: all {len(ORDINALS)} Winsock 1.1 exports forward to ws2_32.dll; '
          f'{len(legacy) - len(ORDINALS)} other exports, which may need {", ".join(sorted(others)) or "nothing else"}')

    with TemporaryDirectory(dir=stage, prefix='.validate.') as work:
        for path in (*system.values(), *(stage / name for name in (*PRIVATE, *PROBES))):
            copyfile(path, Path(work, path.name))
        for probe in PROBES:
            # The same policy as native.py: eager imports, and only the forwarders they reach.
            plan = plan_closure(work, (probe, *PRIVATE), (*system, *PRIVATE, probe),
                                base=NTDLL_BASE, limit=EXTERNAL_LIMIT, eager_forwarders=False)
            require(not plan['blockers'], f"{probe}: unresolved closure: {plan['blockers']}")
            by_ordinal, by_name = [], []
            for patch in plan['images'][probe]['imports']:
                if patch['provider'] != 'wsock32.dll':
                    continue
                key = patch['symbol']
                name = ORDINALS.get(key) if isinstance(key, int) else key
                require(name in ORDINALS.values(), f'{probe}: {key} is not in Winsock 1.1')
                (by_ordinal if isinstance(key, int) else by_name).append(name)
                target = patch['target']
                require((target['module'], target['rva']) == ('ws2_32.dll', modern[name]),
                        f'{probe}: {name} ({key}) is bound to {target}')
            require(by_ordinal and by_name, f'{probe}: expected imports both by ordinal and by name')
            print(f'{probe}: bound to ws2_32.dll by ordinal: {", ".join(by_ordinal)}')
            print(f'{probe}: bound to ws2_32.dll by name: {", ".join(by_name)}')
            print(f'{probe}: closure: {", ".join(plan["images"])}')


if __name__ == '__main__':
    if len(sys.argv) != 3:
        sys.exit('usage: validate.py REACTOS_CACHE STAGE')
    try:
        validate(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve())
    except (OSError, ValueError) as error:
        sys.exit(f'validate.py: {error}')
