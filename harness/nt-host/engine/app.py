"""Select one ordinary external PE for the desktop to launch.

RBT_NT_PACKAGE  absolute host path of a JSON package manifest, described below
RBT_NT_APP      absolute host path of the .exe, to select it without a manifest
RBT_NT_DLLS     colon-separated absolute host paths of its private DLLs, each named
                *.dll or exactly winspool.drv, in any case; with RBT_NT_PACKAGE,
                these follow the manifest's own
RBT_NT_DATA     colon-separated absolute host paths of read-only data files, which
                appear beside the program in C:\\ReactOS\\System32
RBT_NT_ARGS     command-line tail, passed on verbatim
RBT_NT_CWD      Windows working directory, by default C:\\ReactOS\\System32
RBT_NT_NONINTERACTIVE
                1 to launch RBT_NT_APP without any console, 0 for the default launch

This mode is disabled if RBT_NT_PACKAGE and RBT_NT_APP are both unset or empty.
A manifest excludes all the others except RBT_NT_DLLS:

    {"id": "org.example.app", "label": "App", "exe": "local.exe",
     "dlls": [], "data": [], "args": "", "cwd": "C:\\\\ReactOS\\\\System32"}

Only id, label and exe are required, and no other key is allowed. Files are
relative paths that stay inside the manifest's directory. The manifest itself
stays on the host; native.py stages launch_record() for logon.c instead.

"noninteractive": true in a manifest is a package's RBT_NT_NONINTERACTIVE=1. It
is for a console program that has no terminal, which would otherwise wait for a
console host. native.py rejects it for any program but a console one, and
nothing turns it on just because a program is one.

"dialogs" in a manifest chooses who draws comdlg32's Open and Save dialogs:

    "explorer"  the default: ReactOS's stock dialogs, which need Explorer's COM
                classes from the shell
    "private"   dialogs.sh's classic dialogs, which list the program's own NT
                file system without COM; multiple selection stays stock

Neither grants any host file. RBT_NT_APP always gets "explorer". One desktop has
one comdlg32, so both manifests of a RBT_NT_DOMAIN_PROOF must agree.

A package is a production launch: its instance closes when the program exits.
RBT_NT_APP is for qualification, and leaves the desktop running after that.

RBT_NT_DOMAIN_PROOF is for tests only. It is the absolute host path of a second
manifest, whose program runs beside RBT_NT_PACKAGE's in the same desktop. It
requires RBT_NT_PACKAGE and RBT_NT_SPLIT=1 with --desktop, and excludes every
other setting here. Each manifest must name one distinct .exe and no DLLs or
data, and must not be noninteractive; its args and cwd apply to its own program
only.

As a program, --enabled validates the whole selection and writes ON or OFF.
With --tcp, write ON instead only if the private DLLs include the TCP provider.
With --dialogs, write the selection's dialog provider, "explorer" without one.
One of the three options is required.
"""

import json
import os
from pathlib import Path
import re
import stat
import struct
import sys
from typing import NamedTuple

SYSTEM = 'C:\\ReactOS\\System32'
NAME_MAX = 47  # RBT_FILE.Name in volume.h holds 48 WCHARs with its NUL.
COMMAND_MAX = 32767  # CreateProcessW's limit in UTF-16 units, with the NUL.
DIRECTORY_MAX = 258  # MAX_PATH less a trailing backslash and the NUL.
ILLEGAL = re.compile(r'[\x00-\x1f<>:"/\\|?*]')
DEVICE = re.compile(r'(con|prn|aux|nul|com[0-9]|lpt[0-9])\s*(\..*)?', re.IGNORECASE)
TCP_DLL = 'rbttcp.dll'
# The print spooler's client is an ordinary user-mode DLL despite its name.
# No other .drv is admitted. native.py checks that the file really is one.
SPOOLER_DLL = 'winspool.drv'
# The generated boot volume file that logon.c reads; its LAUNCH_RECORD must
# match. The header holds the magic, version, file size, the two flags below, and
# the length of each string in UTF-16 units with its NUL. Then come the
# application, command line and working directory. logon.c rejects other flags.
LAUNCH_FILE = 'rbtlaunch.bin'
# The same record for RBT_NT_DOMAIN_PROOF's program, present only in that mode.
PEER_FILE = 'rbtpeer.bin'
DOMAIN_PROOF = 'RBT_NT_DOMAIN_PROOF'
LAUNCH_HEADER = struct.Struct('<7I')
LAUNCH_MAGIC = 0x4c544252  # "RBTL"
LAUNCH_VERSION = 2
LAUNCH_PACKAGE = 1  # Selected by RBT_NT_PACKAGE rather than RBT_NT_APP.
LAUNCH_NONINTERACTIVE = 2  # Start the program without any console.
NONINTERACTIVE = 'RBT_NT_NONINTERACTIVE'
# The whole raw file aperture in compose.py, which build.sh cannot import yet.
# native.py checks each file against what the system files leave of it.
DATA_MAX = 0x4000000
PAGE = 4096
EXECUTABLE = ('.exe', '.dll', '.sys', '.com', '.scr', '.cpl', '.ocx', '.drv', '.ax', '.acm', '.ime',
              '.tsp', '.efi', '.mui', '.pif', '.bat', '.cmd', '.msi', '.msp', '.lnk', '.vbs', '.vbe',
              '.js', '.jse', '.wsf', '.wsh', '.hta', '.ps1')

MANIFEST_MAX = 1 << 20
MANIFEST_REQUIRED = {'id', 'label', 'exe'}
MANIFEST_LISTS = {'dlls', 'data'}
MANIFEST_BOOLS = {'noninteractive'}
MANIFEST_KEYS = MANIFEST_REQUIRED | MANIFEST_LISTS | MANIFEST_BOOLS | {'args', 'cwd', 'dialogs'}
STOCK_DIALOGS = 'explorer'
DIALOGS = (STOCK_DIALOGS, 'private')
PACKAGE_ID = re.compile(r'[a-z][a-z0-9.-]{0,62}')
PACKAGE_LABEL = re.compile(r'[ -~]{1,63}')


class External(NamedTuple):
    """One external program and everything granted to it."""
    images: tuple[Path, ...]  # The executable, then its DLLs in order.
    data: tuple[Path, ...]
    arguments: str
    directory: str
    package: bool  # Selected by RBT_NT_PACKAGE rather than RBT_NT_APP.
    noninteractive: bool = False  # Requested explicitly. native.py checks the PE.
    dialogs: str = STOCK_DIALOGS  # Only build.sh acts on this, not the launch record.


def _setting(name):
    # The host locale must not change how the bytes are read.
    try:
        return os.fsencode(os.environ.get(name, '')).decode('utf-8')
    except UnicodeDecodeError:
        raise ValueError(f'{name}: not valid UTF-8') from None


def _noninteractive():
    value = _setting(NONINTERACTIVE)
    if value not in ('', '0', '1'):
        raise ValueError(f'{NONINTERACTIVE}: must be 0 or 1, not {value!r}')
    return value == '1'


def _image_name(name, suffix):
    name = name.lower()
    return (name.endswith(suffix) and len(name) > len(suffix)
            or suffix == '.dll' and name == SPOOLER_DLL)


def _file(variable, value, suffix=None):
    """Return a named image's real path, or a data file's without a suffix."""
    path = Path(value)
    if not path.is_absolute():
        raise ValueError(f'{variable}: not an absolute path: {value!r}')
    name = path.name
    if (not name.isascii() or not 1 <= len(name) <= NAME_MAX or ILLEGAL.search(name) or '\x7f' in name
            or DEVICE.fullmatch(name) or name.endswith(('.', ' '))
            or suffix and not _image_name(name, suffix)):
        raise ValueError(f'{variable}: need an ASCII Windows {suffix or "file"} name of at most '
                         f'{NAME_MAX} characters: {name!r}'
                         + (f' (the only other name allowed is {SPOOLER_DLL})' if suffix == '.dll' else ''))
    if not suffix and name.lower().endswith(EXECUTABLE):
        raise ValueError(f'{variable}: executable file type: {name!r}')
    target = Path(os.path.realpath(path, strict=True))
    if target.name != name:
        raise ValueError(f'{variable}: symlink renames {target.name!r} to {name!r}')
    if not stat.S_ISREG(target.stat().st_mode):
        raise ValueError(f'{variable}: not a regular file: {value!r}')
    return target


def _utf16(name, value, limit):
    """Return value and a NUL in UTF-16, at most limit units in all."""
    if '\0' in value:
        raise ValueError(f'{name}: embedded NUL')
    try:
        data = value.encode('utf-16-le') + b'\0\0'
    except UnicodeEncodeError:  # JSON can spell a lone surrogate.
        raise ValueError(f'{name}: not valid Unicode') from None
    if len(data) // 2 > limit:
        raise ValueError(f'{name}: {len(data) // 2} UTF-16 units with the NUL, limit {limit}')
    return data


def _launch_strings(selected):
    """Return the application, command line and directory for CreateProcessW."""
    application = f'{SYSTEM}\\{selected.images[0].name}'
    command = f'"{application}"' + (f' {selected.arguments}' if selected.arguments else '')
    return (_utf16('application', application, COMMAND_MAX),
            _utf16('command line', command, COMMAND_MAX),
            _utf16('working directory', selected.directory, DIRECTORY_MAX + 1))


def _check(selected, dlls, data, directory):
    """Check a selection as a whole. The other arguments name its settings in errors."""
    seen = set()
    for image in selected.images:
        name = image.name.lower()
        if name in seen:
            raise ValueError(f'{dlls}: duplicate image name: {image.name!r}')
        seen.add(name)

    total = 0
    for file in selected.data:
        name = file.name.lower()
        if name == LAUNCH_FILE:
            raise ValueError(f'{data}: reserved file name: {file.name!r}')
        if name in seen:
            raise ValueError(f'{data}: duplicate file name: {file.name!r}')
        seen.add(name)
        size = file.stat().st_size
        if not size:
            raise ValueError(f'{data}: empty file: {str(file)!r}')
        total += (size + PAGE - 1) & -PAGE
        if total > DATA_MAX:
            raise ValueError(f'{data}: files exceed {DATA_MAX} bytes in whole pages at {str(file)!r}')

    value = selected.directory
    if not re.match(r'[A-Za-z]:\\', value) or any(ILLEGAL.search(part) for part in value[3:].split('\\')):
        raise ValueError(f'{directory}: not a fully qualified Windows directory: {value!r}')
    _launch_strings(selected)


def _unique_object(pairs):
    result = dict(pairs)
    if len(result) != len(pairs):
        raise ValueError('duplicate key')
    return result


def _read_manifest(path):
    """Return the manifest's object after checking its keys and their types."""
    # Check the file that was opened, and never block on a FIFO.
    with open(os.open(path, os.O_RDONLY | os.O_CLOEXEC | os.O_NONBLOCK), 'rb') as file:
        if not stat.S_ISREG(os.fstat(file.fileno()).st_mode):
            raise ValueError(f'{path}: not a regular file')
        raw = file.read(MANIFEST_MAX + 1)
    if len(raw) > MANIFEST_MAX:
        raise ValueError(f'{path}: manifest exceeds {MANIFEST_MAX} bytes')
    try:
        manifest = json.loads(raw.decode('utf-8'), object_pairs_hook=_unique_object)
    except (ValueError, RecursionError) as error:
        raise ValueError(f'{path}: invalid JSON: {error}') from None
    if not isinstance(manifest, dict):
        raise ValueError(f'{path}: need a JSON object')
    missing, unknown = MANIFEST_REQUIRED - manifest.keys(), manifest.keys() - MANIFEST_KEYS
    if missing:
        raise ValueError(f'{path}: missing keys {sorted(missing)}')
    if unknown:
        raise ValueError(f'{path}: unknown keys {sorted(unknown)}')
    for key, value in manifest.items():
        if key in MANIFEST_LISTS:
            if not isinstance(value, list) or not all(isinstance(item, str) for item in value):
                raise ValueError(f'{path}: {key} must be a list of strings')
        elif key in MANIFEST_BOOLS:
            if not isinstance(value, bool):
                raise ValueError(f'{path}: {key} must be true or false')
        elif not isinstance(value, str):
            raise ValueError(f'{path}: {key} must be a string')
    return manifest


def _package_file(root, variable, value, suffix=None):
    """Return the real path of a file inside the resolved directory root."""
    parts = value.split('/')
    if any(part in ('', '.', '..') for part in parts):
        raise ValueError(f'{variable}: not a package-local path: {value!r}')
    file = _file(variable, root.joinpath(*parts), suffix)
    if not file.is_relative_to(root):
        raise ValueError(f'{variable}: symlink leaves the package: {value!r}')
    return file


def package_manifest(path, variable='RBT_NT_PACKAGE'):
    """Validate the manifest at an absolute path and return it with every key present.

    exe is the program's real Path; dlls and data are tuples of real Paths.
    variable is the setting that errors about the path itself name.
    """
    path = Path(path)
    if not path.is_absolute():
        raise ValueError(f'{variable}: not an absolute path: {str(path)!r}')
    root = Path(os.path.realpath(path.parent, strict=True))
    path = root / path.name
    if Path(os.path.realpath(path, strict=True)) != path:
        raise ValueError(f'{variable}: the manifest is a symlink: {str(path)!r}')

    manifest = _read_manifest(path)
    package, label = manifest['id'], manifest['label']
    if not PACKAGE_ID.fullmatch(package):
        raise ValueError(f'{path}: id must match {PACKAGE_ID.pattern}: {package!r}')
    if not PACKAGE_LABEL.fullmatch(label):
        raise ValueError(f'{path}: label must be 1 to 63 printable ASCII characters: {label!r}')
    dialogs = manifest.get('dialogs', STOCK_DIALOGS)
    if dialogs not in DIALOGS:
        raise ValueError(f'{path}: dialogs must be one of {", ".join(DIALOGS)}: {dialogs!r}')
    exe = _package_file(root, f'{path}: exe', manifest['exe'], '.exe')
    dlls = tuple(_package_file(root, f'{path}: dlls', value, '.dll') for value in manifest.get('dlls', ()))
    data = tuple(_package_file(root, f'{path}: data', value) for value in manifest.get('data', ()))
    arguments, directory = manifest.get('args', ''), manifest.get('cwd', SYSTEM)
    _check(External((exe, *dlls), data, arguments, directory, True),
           f'{path}: dlls', f'{path}: data', f'{path}: cwd')
    return {'id': package, 'label': label, 'exe': exe, 'dlls': dlls, 'data': data,
            'args': arguments, 'cwd': directory, 'noninteractive': manifest.get('noninteractive', False),
            'dialogs': dialogs}


def _domain_pair(peer):
    """Return RBT_NT_PACKAGE's External, then that of the manifest at peer."""
    package = _setting('RBT_NT_PACKAGE')
    if not package:
        raise ValueError(f'{DOMAIN_PROOF} requires RBT_NT_PACKAGE')
    # build.sh and pack.py also require --desktop, which this file cannot see.
    if os.environ.get('RBT_NT_SPLIT') != '1':
        raise ValueError(f'{DOMAIN_PROOF} requires RBT_NT_SPLIT=1')
    for name in ('RBT_NT_APP', 'RBT_NT_DLLS', 'RBT_NT_DATA', 'RBT_NT_ARGS', 'RBT_NT_CWD', NONINTERACTIVE):
        if os.environ.get(name):
            raise ValueError(f'{DOMAIN_PROOF} conflicts with {name}')
    for name in ('NT_CAPDLLS', 'NT_PUZZLES', 'RBT_NT_SHELL', 'RBT_NT_XAUDIO2_7'):
        if os.environ.get(name, '') not in ('', '0'):
            raise ValueError(f'{DOMAIN_PROOF} conflicts with {name}={os.environ[name]}')

    first, second = package_manifest(package), package_manifest(peer, DOMAIN_PROOF)
    for path, manifest in ((package, first), (peer, second)):
        for key in sorted(MANIFEST_LISTS):
            if manifest[key]:
                raise ValueError(f'{path}: {DOMAIN_PROOF} allows no private {key}')
        if manifest['noninteractive']:
            raise ValueError(f'{path}: {DOMAIN_PROOF} allows no noninteractive launch')
    if first['dialogs'] != second['dialogs']:
        raise ValueError(f'{DOMAIN_PROOF}: both packages must use the same dialogs, '
                         f'not {first["dialogs"]!r} and {second["dialogs"]!r}')
    # samefile also finds hard links, which realpath cannot.
    if os.path.samefile(package, peer):
        raise ValueError(f'{DOMAIN_PROOF}: both settings name the same manifest')
    if first['id'] == second['id']:
        raise ValueError(f'{DOMAIN_PROOF}: duplicate package id: {second["id"]!r}')
    if first['exe'].name.casefold() == second['exe'].name.casefold():
        raise ValueError(f'{DOMAIN_PROOF}: duplicate image name: {second["exe"].name!r}')
    if os.path.samefile(first['exe'], second['exe']):
        raise ValueError(f'{DOMAIN_PROOF}: both packages name the same executable file')
    return tuple(External((manifest['exe'],), (), manifest['args'], manifest['cwd'], True,
                          dialogs=manifest['dialogs'])
                 for manifest in (first, second))


def external_selections():
    """Return every validated External: none, one, or RBT_NT_DOMAIN_PROOF's two in order."""
    peer = _setting(DOMAIN_PROOF)
    if peer:
        return _domain_pair(peer)
    selected = external_selection()
    return (selected,) if selected else ()


def external_selection():
    """Return the only validated External, or None when this mode is disabled."""
    if os.environ.get(DOMAIN_PROOF):
        raise ValueError(f'{DOMAIN_PROOF} selects two programs, not one')
    package, app = _setting('RBT_NT_PACKAGE'), _setting('RBT_NT_APP')
    if package:
        for name in ('RBT_NT_APP', 'RBT_NT_DATA', 'RBT_NT_ARGS', 'RBT_NT_CWD', NONINTERACTIVE):
            if os.environ.get(name):
                raise ValueError(f'RBT_NT_PACKAGE conflicts with {name}')
    elif not app:
        for name in ('RBT_NT_DLLS', 'RBT_NT_DATA', 'RBT_NT_ARGS', 'RBT_NT_CWD'):
            if os.environ.get(name):
                raise ValueError(f'{name} requires RBT_NT_APP'
                                 + (' or RBT_NT_PACKAGE' if name == 'RBT_NT_DLLS' else ''))
        if _noninteractive():
            raise ValueError(f'{NONINTERACTIVE}=1 requires RBT_NT_APP')
        return None
    for name in ('NT_PUZZLES', 'NT_CAPDLLS'):
        if os.environ.get(name) == '1':
            raise ValueError(f'{"RBT_NT_PACKAGE" if package else "RBT_NT_APP"} conflicts with {name}=1')

    if package:
        manifest = package_manifest(package)
        images = (manifest['exe'], *manifest['dlls'])
        data, arguments, directory = manifest['data'], manifest['args'], manifest['cwd']
        noninteractive, dialogs = manifest['noninteractive'], manifest['dialogs']
    else:
        images = (_file('RBT_NT_APP', app, '.exe'),)
        files = _setting('RBT_NT_DATA')
        data = tuple(_file('RBT_NT_DATA', value) for value in files.split(':')) if files else ()
        arguments, directory = _setting('RBT_NT_ARGS'), _setting('RBT_NT_CWD') or SYSTEM
        noninteractive, dialogs = _noninteractive(), STOCK_DIALOGS
    dlls = _setting('RBT_NT_DLLS')
    if dlls:
        images += tuple(_file('RBT_NT_DLLS', value, '.dll') for value in dlls.split(':'))
    selected = External(images, data, arguments, directory, bool(package), noninteractive, dialogs)
    _check(selected, 'RBT_NT_DLLS', 'RBT_NT_DATA', 'RBT_NT_CWD')
    return selected


def external_images():
    """Return the validated executable, then its DLLs in order, or ()."""
    selected = external_selection()
    return selected.images if selected else ()


def uses_tcp():
    """Say whether the private DLLs include the TCP provider."""
    return any(image.name.lower() == TCP_DLL
               for selected in external_selections() for image in selected.images[1:])


def dialog_provider():
    """Return the one dialog provider of the whole selection."""
    selected = external_selections()
    # _domain_pair requires two programs to agree.
    return selected[0].dialogs if selected else STOCK_DIALOGS


def launch_record(selected):
    """Return the contents of LAUNCH_FILE for an External."""
    if not isinstance(selected.package, bool):
        raise ValueError(f'launch record: package flag must be a bool, not {selected.package!r}')
    if not isinstance(selected.noninteractive, bool):
        raise ValueError(f'launch record: noninteractive flag must be a bool, not {selected.noninteractive!r}')
    flags = LAUNCH_PACKAGE * selected.package | LAUNCH_NONINTERACTIVE * selected.noninteractive
    strings = _launch_strings(selected)
    body = b''.join(strings)
    return LAUNCH_HEADER.pack(LAUNCH_MAGIC, LAUNCH_VERSION, LAUNCH_HEADER.size + len(body), flags,
                              *(len(data) // 2 for data in strings)) + body


if __name__ == '__main__':
    if sys.argv[1:] not in (['--enabled'], ['--tcp'], ['--dialogs']):
        raise SystemExit('usage: app.py --enabled|--tcp|--dialogs')
    try:
        if sys.argv[1:] == ['--enabled']:
            print('ON' if external_selections() else 'OFF')
        elif sys.argv[1:] == ['--dialogs']:
            print(dialog_provider())
        else:
            print('ON' if uses_tcp() else 'OFF')
    except (OSError, ValueError) as error:
        raise SystemExit(f'app.py: {error}')
