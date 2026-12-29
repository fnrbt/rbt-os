#!/usr/bin/env python3
"""Statically inventory an AMD64 Crysis install against explicitly granted DLLs.

Run with PYTHONPATH=$CACHE/pefile.whl. No inventoried image is executed. Only the
providers named by the options are granted; none are searched for.
Exit status: 0 no eager gaps or launch blockers, 1 either is present, 2 invalid input.
Not a claim the game runs.
"""
import argparse
from collections import defaultdict
import json
import os
from pathlib import Path
import re
import sys

import pefile

REPO = Path(__file__).resolve().parents[1]
sys.path.append(str(REPO / 'user/nt/modules'))
import closure  # noqa: E402

USER_BASE, USER_LIMIT = 0x10000, 0x7fffffff0000
# These depend on our hypothetical address layout, not on whether an export exists.
PLACEMENT_KINDS = {'unsupported-relocation', 'fixed-base-unavailable',
                   'requested-base-unavailable', 'address-space-exhausted'}
RUNTIME_HINTS = {
    'crysystem.dll': 'likely loaded at runtime',
    'crygame.dll': 'likely loaded at runtime',
    'cryrenderd3d9.dll': 'likely renderer for Direct3D 9',
    'cryrenderd3d10.dll': 'optional renderer for Direct3D 10',
    'crysoundsystem.dll': 'likely audio middleware, judging by name only',
}
AUDIO_APIS = {
    'WinMM': r'winmm\.dll',
    'DirectSound': r'dsound\.dll',
    'WASAPI': r'(mmdevapi|audioses)\.dll',
    'XAudio2': r'xaudiod?2(_\w+)?\.dll',
    'OpenAL': r'(openal(32|64)?|soft_oal|wrap_oal)\.dll',
}
AUDIO_NOTES = {
    'WinMM': 'also exports timers and joystick input; check the symbols for audio use',
    'DirectSound': 'the game likely loads dsound.dll dynamically; '
                   'a possible grant, not a proven requirement',
    'WASAPI': 'normally activated through COM, which leaves no import of these DLLs',
    'XAudio2': 'versions before 2.8 are activated through COM, which leaves no import',
}
DYNAMIC_LOOKUPS = {
    'LoadLibraryA', 'LoadLibraryW', 'LoadLibraryExA', 'LoadLibraryExW', 'LdrLoadDll',
    'GetProcAddress', 'LdrGetProcedureAddress',
    'CoCreateInstance', 'CoCreateInstanceEx', 'CoGetClassObject',
}
UNVERIFIED = [
    'LoadLibrary targets', 'GetProcAddress lookups',
    'behavior of any resolved export, DLL initialization, or the game itself',
]


def _real(path):
    path = Path(path)
    if path.is_symlink():
        raise ValueError(f'symlink not accepted: {path}')
    return path.resolve(strict=True)


def _child(directory, name):
    matches = [p for p in directory.iterdir() if p.name.lower() == name.lower()]
    if len(matches) > 1:
        raise ValueError(f'ambiguous {name} in {directory}')
    return _real(matches[0]) if matches else None


def _flat(directory, suffixes):
    return [_real(p) for p in sorted(directory.iterdir())
            if p.suffix.lower() in suffixes and (p.is_symlink() or p.is_file())]


def locate(root: Path):
    """Return (install root, Bin64 directory, Crysis.exe) for a root or Bin64 itself."""
    root = _real(root)
    if not root.is_dir():
        raise ValueError(f'not a directory: {root}')
    nested = _child(root, 'Bin64')
    if root.name.lower() == 'bin64' and _child(root, 'Crysis.exe'):
        if nested:
            raise ValueError(f'ambiguous Bin64 in {root}')
        install, bin64 = root.parent, root
    else:
        install, bin64 = root, nested
    exe = _child(bin64, 'Crysis.exe') if bin64 and bin64.is_dir() else None
    if exe is None or not exe.is_file():
        raise ValueError(f'no Bin64/Crysis.exe in {root}')
    return install, bin64, exe


def _header(path):
    try:
        with pefile.PE(str(path), fast_load=True) as pe:
            return {
                'machine': pe.FILE_HEADER.Machine, 'magic': pe.OPTIONAL_HEADER.Magic,
                'characteristics': pe.FILE_HEADER.Characteristics,
                'entry_rva': pe.OPTIONAL_HEADER.AddressOfEntryPoint,
                'preferred_base': pe.OPTIONAL_HEADER.ImageBase,
                'image_size': pe.OPTIONAL_HEADER.SizeOfImage,
            }
    except (pefile.PEFormatError, AttributeError) as error:
        raise ValueError(f'invalid PE {path}: {error}') from error


def validate_exe(path):
    """Return header facts, or raise ValueError unless path is a runnable AMD64 EXE."""
    header = _header(path)
    if header['machine'] != 0x8664 or header['magic'] != 0x20b:
        raise ValueError(f'expected AMD64 PE32+: {path}')
    if header['characteristics'] & 0x2002 != 0x0002:
        raise ValueError(f'expected an executable, non-DLL image: {path}')
    if not 0 < header['entry_rva'] < header['image_size']:
        raise ValueError(f'invalid entry point: {path}')
    return header


def _describe(path, source):
    row = {'path': str(path), 'source': source}
    try:
        header = _header(path)
        machine = header['machine']
        row['machine'] = pefile.MACHINE_TYPE.get(machine, hex(machine))
        if machine != 0x8664 or header['magic'] != 0x20b:
            row['invalid'] = 'expected AMD64 PE32+'
        closure._module(path.name)
    except (OSError, ValueError) as error:
        row['invalid'] = str(error)
    return row


def _follow(plan, stems, module, symbol):
    """Follow the forwarders of an import whose final export is known to exist."""
    chain = []
    while text := next((f['forwarder'] for f in plan['images'][module]['forwarders']
                        if symbol in (f['symbol'], f['ordinal'])), None):
        chain.append(text)
        short, _, symbol = text.partition('.')
        module = stems[short.lower()]
        if symbol.startswith('#'):
            symbol = int(symbol[1:])
    return module, symbol, chain


def _imports(plan, stems, names, table):
    """Group rows as importer -> provider -> imports; integer symbols are ordinals."""
    result = {}
    for name in names:
        providers = defaultdict(list)
        for item in plan['images'][name][table]:
            row = {'symbol': item['symbol']}
            blocker = None if item['target'] else plan['blockers'][item['blocker']]
            if blocker and blocker['kind'] not in PLACEMENT_KINDS:
                row.update(status='missing', gap=blocker)
            else:
                module, symbol, chain = _follow(plan, stems, item['provider'], item['symbol'])
                row.update(status='unplaced' if blocker else 'resolved',
                           module=module, export=symbol)
                if chain:
                    row['forwarders'] = chain
                if item['target']:
                    row['rva'] = item['target']['rva']
            providers[item['provider']].append(row)
        if providers:
            result[name] = providers
    return result


def _split(blockers):
    gaps = [b for b in blockers if b['kind'] not in PLACEMENT_KINDS]
    return gaps, [b for b in blockers if b['kind'] in PLACEMENT_KINDS]


def inventory(exe, artifacts=(), providers=()):
    """Report static closure of any EXE. Adjacent artifacts shadow same-named providers."""
    exe = _real(exe)
    header = validate_exe(exe)
    root = closure._module(exe.name)
    granted, files, shadowed = {}, [], []
    for source, paths in (('exe', [exe]), ('local', artifacts), ('provider', providers)):
        for path in dict.fromkeys(map(_real, paths)):
            row = _describe(path, source)
            files.append(row)
            name = path.name.lower()
            previous = granted.get(name)
            if previous and source == 'provider' and previous[1] != 'provider':
                shadowed.append(str(path))
            elif previous:
                raise ValueError(f'ambiguous module {name}: {previous[0]}, {path}')
            elif closure._MODULE.fullmatch(name):
                granted[name] = path, source

    paths = {name: path for name, (path, _) in granted.items()}
    out = os.path.commonpath([path.parent for path in paths.values()])
    grants = [path.relative_to(out) for path in paths.values()]
    stems = {Path(name).stem: name for name in paths}
    local = [name for name, (_, source) in granted.items() if source == 'local']

    def plan(roots, bind_delay):
        return closure.plan_closure(
            out, roots, grants, base=USER_BASE, limit=USER_LIMIT,
            placements={root: header['preferred_base']}, bind_delay=bind_delay,
            eager_forwarders=False)

    eager = plan([root], False)
    full = plan([root, *local], True)
    reached = list(eager['images'])
    extra = [name for name in full['images'] if name not in eager['images']]
    gaps, placement = _split(eager['blockers'])
    more_gaps, more_placement = _split(full['blockers'])
    return {
        'exe': str(exe),
        'files': files,
        'shadowed_providers': shadowed,
        'eager': {
            'modules': {name: str(paths[name]) for name in reached},
            'imports': _imports(eager, stems, reached, 'imports'),
            'gaps': gaps,
            'hypothetical_placement_errors': placement,
        },
        'delay_imports': _imports(full, stems, reached, 'delay_imports'),
        'optional': {
            'unreached_local': [name for name in local if name not in eager['images']],
            'modules': {name: str(paths[name]) for name in extra},
            'imports': _imports(full, stems, extra, 'imports'),
            'delay_imports': _imports(full, stems, extra, 'delay_imports'),
        },
        # Gaps beyond the eager ones, from delay imports and unreached local DLLs.
        'non_eager_gaps': [gap for gap in more_gaps if gap not in gaps],
        'non_eager_hypothetical_placement_errors': [
            error for error in more_placement if error not in placement],
        'unverified': UNVERIFIED,
    }


def audio_lookup(report):
    """Summarize audio DLL imports and files already present in an inventory() report."""
    sources = {}
    for row in report['files']:  # Bin64 files precede the providers they shadow.
        sources.setdefault(Path(row['path']).name.lower(), row['source'])
    eager, optional = report['eager'], report['optional']
    edges = [(reach, importer, provider, rows)
             for reach, table in (('eager', eager['imports']),
                                  ('delay', report['delay_imports']),
                                  ('optional', optional['imports']),
                                  ('optional-delay', optional['delay_imports']))
             for importer, providers in table.items() for provider, rows in providers.items()]

    apis = {}
    for api, pattern in AUDIO_APIS.items():
        imports = []
        for reach, importer, provider, rows in edges:
            if not re.fullmatch(pattern, provider):
                continue
            symbols, gaps = defaultdict(list), []
            for row in rows:
                symbols[row['status']].append(row['symbol'])
                if 'gap' in row and row['gap'] not in gaps:
                    gaps.append(row['gap'])
            imports.append({'importer': importer, 'importer_source': sources[importer],
                            'reach': reach, 'provider': provider,
                            'symbols': symbols, 'gaps': gaps})
        files = [row for row in report['files']
                 if re.fullmatch(pattern, Path(row['path']).name.lower())]
        if any(row['importer_source'] != 'provider' for row in imports):
            status = 'imported'
        elif imports:
            status = 'imported-by-provider-only'
        else:
            status = 'file-only' if files else 'absent'
        apis[api] = {'status': status, 'imports': imports, 'files': files}
        if api in AUDIO_NOTES:
            apis[api]['note'] = AUDIO_NOTES[api]

    dynamic = defaultdict(set)
    for _, importer, _, rows in edges:
        names = DYNAMIC_LOOKUPS.intersection(row['symbol'] for row in rows)
        if names and sources[importer] != 'provider':
            dynamic[importer] |= names
    return {
        'apis': apis,
        'dynamic_lookups': {
            'note': 'these Bin64 modules can load DLLs at runtime; targets are unknown, so '
                    'file-only or absent does not mean unused',
            'modules': {name: sorted(names) for name, names in dynamic.items()},
        },
        # Their imports could not be read, so nothing above accounts for them.
        'uninspected_bin64': [name for name, source in sources.items() if source != 'provider'
                              and name not in eager['modules']
                              and name not in optional['modules']],
    }


def _desktop(cache):
    """Return exactly the DLL grants the NT desktop projects from an engine cache."""
    engine = str(REPO / 'harness/nt-host/engine')
    if engine not in sys.path:
        sys.path.append(engine)
    from native import desktop_providers  # needs user/nt/modules, added above
    return desktop_providers(_real(cache))


def crysis_report(root, providers=(), desktop=()):
    """Inventory an install. A local DLL named like a desktop grant blocks launch."""
    install, bin64, exe = locate(root)
    local = _flat(bin64, {'.dll'})
    desktop = list(desktop)
    report = inventory(exe, local, [*providers, *desktop])
    names = {path.name.lower() for path in local}
    game = _child(install, 'Game')
    adjacent = {path.name.lower(): path for path in (exe, *local)}
    report['launch_blockers'] = [
        {'kind': 'desktop-provider-collision', 'module': path.name.lower(),
         'local': str(adjacent[path.name.lower()]), 'provider': str(path)}
        for path in dict.fromkeys(desktop) if path.name.lower() in adjacent]
    report['install_root'] = str(install)
    report['audio'] = audio_lookup(report)
    report['hints'] = {
        'game_data_dir': str(game) if game and game.is_dir() else None,
        'benchmark_scripts_not_run': [
            str(path) for directory in (install, bin64) for path in _flat(directory, {'.bat'})
            if 'bench' in path.name.lower()],
        'runtime_modules': {name: {'present': name in names, 'note': note}
                            for name, note in RUNTIME_HINTS.items()},
    }
    return report


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('install_root', type=Path, metavar='INSTALL_ROOT',
                        help='Crysis install directory, or its Bin64 directory')
    parser.add_argument('--provider-dir', type=Path, action='append', default=[], metavar='DIR',
                        help='grant the DLL/DRV files directly in DIR, not subdirectories '
                             '(repeatable)')
    parser.add_argument('--provider', type=Path, action='append', default=[], metavar='PATH',
                        help='grant one provider file (repeatable)')
    parser.add_argument('--desktop-cache', type=Path, metavar='CACHE',
                        help='also grant exactly the DLLs the NT desktop projects from this '
                             'engine cache; a game-local file with the same name is reported '
                             'in launch_blockers')
    args = parser.parse_args(argv)
    try:
        providers = [path for directory in args.provider_dir
                     for path in _flat(_real(directory), {'.dll', '.drv'})]
        desktop = _desktop(args.desktop_cache) if args.desktop_cache else []
        report = crysis_report(args.install_root, providers + args.provider, desktop)
    except (ImportError, OSError, ValueError) as error:
        print(f'crysis_inventory: {error}', file=sys.stderr)
        return 2
    json.dump(report, sys.stdout, indent=2)
    print()
    return 1 if report['eager']['gaps'] or report['launch_blockers'] else 0


if __name__ == '__main__':
    sys.exit(main())
