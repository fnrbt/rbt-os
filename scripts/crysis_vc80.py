#!/usr/bin/env python3
"""Diagnose the VC80 CRT bundled with Crysis against what one install imports.

KNOWN BLOCKER: this exact redistributable is expected to exit 1. For both DLLs the
manifest's DigestValue matches, but its legacy file hash attribute does not, which
scripts/crysis.py --preflight also refuses as crt-digest-mismatch.

Works offline on one file you supply: the vcredist_x64.exe that the Crysis GOG
installer (84418) bundles. Extract only that file from your own installer with
  umask 077
  innoextract -n -I __redist/MSVC2005_x64/vcredist_x64.exe -d PRIVATE /absolute/setup.exe
Save the output of scripts/crysis_inventory.py for the --inventory option.
Run with PYTHONPATH=$CACHE/pefile.whl and a trusted PATH that has cabextract.

Writes a JSON report to standard output and no output files: the extracted files
only exist in a private temporary directory, which is removed. No installer, DLL or
game is executed, and nothing is installed, granted or approved.
"""
import argparse
from collections import defaultdict
import hashlib
import json
import os
from pathlib import Path
import signal
import stat
import subprocess
import sys
import tempfile

try:
    import pefile
    import crysis_inventory as ci
except ModuleNotFoundError as missing:
    if missing.name != 'pefile':
        raise
    ci = None  # --help, which explains PYTHONPATH, still has to work.

REDIST_SIZE = 3200960
REDIST_SHA256 = '7ccbf7aff0d190db0831e5f22bb200adaa4cd5ec6e1147aaa19fe87627ef666f'
INVENTORY_MAX = 1 << 26
DLLS = ('msvcr80.dll', 'msvcp80.dll')
MANIFEST = 'Microsoft.VC80.CRT.manifest'
CONTAINERS = ('VCREDI~2.EXE', 'vcredist.msi')  # Each inside the previous one.
MEMBERS = {name: f'{prefix}.8.0.50727.762.844EFBA7_1C24_93B2_FF1F_C8B3B9A1E18E'
           for name, prefix in ((MANIFEST, 'manifest'), *zip(DLLS, DLLS))}
UNVERIFIED = [
    'Authenticode signatures',
    'whether the saved inventory still describes the install',
    'the DLLs\' own imports and the targets of forwarded exports',
    'the launch itself: only crysis.py --preflight checks all grants together',
]


def _read(path, limit):
    """Read a regular file of at most limit bytes without following a final symlink."""
    descriptor = os.open(ci._real(path), os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
    with open(descriptor, 'rb') as source:
        if not stat.S_ISREG(os.fstat(descriptor).st_mode):
            raise ValueError(f'not a regular file: {path}')
        data = source.read(limit + 1)
    if len(data) > limit:
        raise ValueError(f'{path} exceeds {limit} bytes')
    return data


def read_redist(path):
    data = _read(path, REDIST_SIZE)
    digest = hashlib.sha256(data).hexdigest()
    if len(data) != REDIST_SIZE or digest != REDIST_SHA256:
        raise ValueError(f'{path} is not the expected vcredist_x64.exe: {len(data)} bytes, SHA256 {digest}; '
                         f'expected {REDIST_SIZE} bytes, SHA256 {REDIST_SHA256}')
    return data


def requirements(data):
    """Return {DLL: symbols that the client images import}; integers are ordinals."""
    try:
        report = json.loads(data)
        eager, optional = report['eager'], report['optional']
        readable = {Path(row['path']).name.lower() for row in report['files']
                    if row['source'] in ('exe', 'local') and 'invalid' not in row
                    and row['machine'] == pefile.MACHINE_TYPE[0x8664]}
        inspected = readable & (eager['modules'].keys() | optional['modules'].keys())
        needed, invalid = defaultdict(set), defaultdict(list)
        for table in (eager['imports'], report['delay_imports'], optional['imports'], optional['delay_imports']):
            for image in ci.CLIENT_IMAGES:
                for provider, rows in table.get(image, {}).items():
                    dll = provider.lower()
                    if not ci.CRT_DLL.fullmatch(dll):
                        continue
                    symbols = needed[dll]  # Even without rows, so that an unsupported provider is refused.
                    for row in rows:
                        symbol = row['symbol']
                        # Before the set, in which True would pass for ordinal 1.
                        if type(symbol) is str and symbol or type(symbol) is int and 0 <= symbol <= 0xffff:
                            symbols.add(symbol)
                        else:
                            invalid[dll].append(symbol)
    except (AttributeError, KeyError, RecursionError, TypeError, ValueError) as error:
        raise ValueError(f'not a saved crysis_inventory.py report: {error!r}') from error
    if absent := [name for name in ci.CLIENT_IMAGES if name not in inspected]:
        raise ValueError(f'the inventory has no valid inspected AMD64 file for: {", ".join(absent)}')
    if unsupported := sorted(needed.keys() - set(DLLS)):
        raise ValueError(f'unsupported client import of {", ".join(unsupported)}')
    for dll in DLLS:
        if dll in invalid:
            raise ValueError(f'the inventory has invalid {dll} symbols: {invalid[dll]}')
        if not needed[dll]:
            raise ValueError(f'the inventory has no client import of {dll}')
    return dict(needed)


def _extract_member(archive, member, target):
    with open(target, 'xb') as output:
        done = subprocess.run(['cabextract', '-qsp', '-F', member, str(archive)], stdin=subprocess.DEVNULL,
                              stdout=output, stderr=subprocess.PIPE, timeout=120)
    if done.returncode or not target.stat().st_size:
        raise ValueError(f'cabextract did not extract {member} (exit {done.returncode}): '
                         f'{done.stderr.decode(errors="replace").strip()}')


def extract(data, work):
    """Extract exactly the approved members of the redistributable into work."""
    archive = work / 'vcredist_x64.exe'
    archive.write_bytes(data)
    for member in CONTAINERS:
        target = work / member
        _extract_member(archive, member, target)
        archive = target
    for name, member in MEMBERS.items():
        _extract_member(archive, member, work / name)


def _file_version(path):
    with pefile.PE(str(path), fast_load=True) as pe:
        pe.parse_data_directories(directories=[2])
        found = getattr(pe, 'VS_FIXEDFILEINFO', None) or []
        if len(found) != 1 or found[0].Signature != 0xfeef04bd:
            return None
        high, low = found[0].FileVersionMS, found[0].FileVersionLS
        return f'{high >> 16}.{high & 0xffff}.{low >> 16}.{low & 0xffff}'


def _sha256(path):
    with open(path, 'rb') as source:
        return hashlib.file_digest(source, 'sha256').hexdigest()


def check_dll(path, required, element):
    """Return the evidence for one DLL; element is its manifest entry or None."""
    problems, exports, machine, version, own = [], {}, None, None, None

    def block(kind, reason):  # Kinds that the preflight also has mean the same there.
        problems.append({'kind': kind, 'reason': reason})

    try:
        header = ci._header(path)
        machine = pefile.MACHINE_TYPE.get(header['machine'], hex(header['machine']))
        version = _file_version(path)
        own, _ = ci._export_table(path)
        if header['characteristics'] & 0x2002 != 0x2002:
            block('not-a-dll', 'not an executable DLL image')
        exports = ci.closure._read_image(path, Path(path.name)).exports  # Requires AMD64 PE32+.
    except (AttributeError, IndexError, ValueError, pefile.PEFormatError) as error:
        block('invalid-image', str(error))
    if version != ci.CRT_IDENTITY['version']:
        block('wrong-file-version', f'file version is {version}, not {ci.CRT_IDENTITY["version"]}')
    if own != path.name:
        block('unapproved-substitution', f'its export table calls it {own}')
    missing = sorted(required - exports.keys(), key=lambda symbol: (type(symbol) is str, symbol))
    if missing:
        block('missing-export', f'{len(missing)} required symbols are missing')

    digest, declared = None, []
    if element is None:
        block('unbound-crt-file', 'no valid manifest lists it')
    else:
        digest, reason = ci._digest_evidence(path, element)
        if digest == 'unverifiable':
            declared = None  # The reason says which declaration is not supported.
            block('unverifiable-crt-digest', reason)
        else:
            declared = [dict(zip(('source', 'algorithm', 'value'), row)) for row in ci._declared_digests(element)]
            if digest == 'not declared':  # Unlike the preflight, refuse this too.
                block('undeclared-crt-digest', 'the manifest declares no digest for it')
            elif digest != 'match':
                block('crt-digest-mismatch', reason)
    return {'sha256': _sha256(path), 'machine': machine, 'version': version, 'internal_name': own,
            'required_symbols': len(required), 'missing_symbols': missing,
            'declared_digests': declared, 'digest': digest, 'problems': problems}


def check(work, needed):
    """Return the report on the extracted files."""
    path, files, identity, problems = work / MANIFEST, {}, None, []
    try:
        files = ci.read_crt_manifest(path)
        identity = ci.CRT_IDENTITY  # Which it just required.
    except ValueError as error:
        problems.append({'kind': 'invalid-crt-manifest', 'reason': str(error)})
    dlls = {name: check_dll(work / name, needed[name], files.get(name)) for name in DLLS}
    blocked = problems or any(row['problems'] for row in dlls.values())
    return {'status': 'blocked' if blocked else 'verified',
            'source': {'sha256': REDIST_SHA256},  # Which read_redist required.
            'manifest': {'sha256': _sha256(path), 'identity': identity, 'problems': problems},
            'dlls': dlls, 'unverified': UNVERIFIED}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter,
                                     allow_abbrev=False,
                                     epilog='exit status: 0 no problem found (not an approval to launch), 1 blocked '
                                            '(expected; see the JSON report), 2 invalid input or failed extraction')
    parser.add_argument('--redist', type=Path, required=True, metavar='FILE',
                        help='the extracted vcredist_x64.exe')
    parser.add_argument('--inventory', type=Path, required=True, metavar='REPORT.json',
                        help='saved crysis_inventory.py report, not a crysis.py --preflight report')
    args = parser.parse_args(argv)
    try:
        if ci is None:
            raise ValueError('pefile is missing; run with PYTHONPATH=$CACHE/pefile.whl')
        needed = requirements(_read(args.inventory, INVENTORY_MAX))
        data = read_redist(args.redist)
        with tempfile.TemporaryDirectory(prefix='crysis-vc80-') as temp:
            work = Path(temp)
            extract(data, work)
            report = check(work, needed)
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print(f'crysis_vc80: {error}', file=sys.stderr)
        return 2
    print(json.dumps(report, indent=2))
    return 0 if report['status'] == 'verified' else 1


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(143))  # So that the temporary directory is removed.
    sys.exit(main())
