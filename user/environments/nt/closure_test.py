#!/usr/bin/env python3
"""Check the published NT environment with RBT's own PE closure planner, linker and projection.

usage: RBT_NT_CACHE=/abs/cache RBT_NT_DESKTOP_SPLIT=1 RBT_ENGINE_CACHE=$RBT_NT_CACHE/engine-amd64 \\
       PYTHONPATH=$RBT_NT_CACHE/pefile.whl /usr/bin/python3 -B closure_test.py OUT

Generated consumers import every row of OUT/exports.tsv by name and by ordinal, in two scopes:

isolated  Only the consumer and the DLLs in OUT are granted, under their exact names. Granting the
          desktop's DLLs as well must be refused, because the names collide.
mixed     All of the desktop's own DLLs are granted, unmodified. The published side facades, with
          names of their own (rbt_ntdll.dll, ...), stand beside them, and per-import bindings lead
          only the selected imports there. The consumer's other import must reach the desktop's DLL.

Nothing is executed, installed or replaced. Needs x86_64-w64-mingw32-{as,dlltool} and lld-link.
"""
import os
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
from typing import NamedTuple

REPO = Path(__file__).resolve().parents[3]
sys.path.append(str(REPO / 'scripts'))
import crysis_inventory as ci  # noqa: E402  Also makes user/nt/modules importable.
import closure  # noqa: E402
import compose  # noqa: E402
import pefile  # noqa: E402
import publish  # noqa: E402  The one beside this file.

CANONICAL = 'rbt_nt.dll'
CONSUMER = 'rbt_closure_consumer.dll'
MIXED_CONSUMER = 'rbt_mixed_consumer.dll'
SIDE_PREFIX = publish.SIDE_PREFIX
UPSTREAM = 'kernel32.dll', 'GetLastError'  # A desktop export that we do not publish.
EXECUTABLE = 0x20000020  # IMAGE_SCN_MEM_EXECUTE | IMAGE_SCN_CNT_CODE
RX = 2  # compose.layout's page kind.


class Row(NamedTuple):
    dll: str
    public: str
    impl: str
    ordinal: int


def check(condition, message):
    if not condition:  # Unlike assert, this survives -O.
        raise AssertionError(message)


def same(what, actual, expected):
    """Compare two sets, reporting only a few differences."""
    missing, extra = (sorted(map(str, difference)) for difference in (expected - actual, actual - expected))
    check(not missing and not extra, f'{what}: {len(missing)} missing {missing[:8]}, {len(extra)} unexpected {extra[:8]}')


def read_rows(path):
    rows = []
    for number, line in enumerate(path.read_text(encoding='ascii').splitlines(), 1):
        fields = line.split('\t')
        check(len(fields) == 5 and all(fields), f'{path}:{number}: expected five nonempty fields: {line!r}')
        dll, public, impl, version, ordinal = fields
        dll = dll.lower()
        check(closure._MODULE.fullmatch(dll) and dll.endswith('.dll') and dll != CANONICAL,
              f'{path}:{number}: invalid logical DLL {dll!r}')
        check(version == '-', f'{path}:{number}: a PE export has no version: {version!r}')
        check(ordinal.isdecimal() and 0 < int(ordinal) <= 0xffff, f'{path}:{number}: invalid ordinal {ordinal!r}')
        rows.append(Row(dll, public, impl, int(ordinal)))
    check(rows, f'{path}: no exports')
    for field in ('public', 'ordinal'):
        check(len({(row.dll, getattr(row, field)) for row in rows}) == len(rows), f'{path}: duplicate {field}')
    return rows


def build_consumer(consumer, rows, work, upstream=()):
    """Link a DLL that is nothing but an import table, without compiling anything.

    It imports each row by name and by ordinal, and each (DLL, symbol) of upstream by name.
    """
    definitions, aliases = {}, []

    def add(dll, alias, definition):
        definitions.setdefault(dll, ['EXPORTS']).append(f'{alias} {definition}')
        aliases.append(alias)

    # Two DLLs may publish one name, so even the imports by name need private aliases.
    for index, row in enumerate(rows):
        add(row.dll, f'rbt_name_{index}', f'DATA == "{row.public}"')
        add(row.dll, f'rbt_ordinal_{index}', f'@{row.ordinal} NONAME DATA')
    for index, (dll, symbol) in enumerate(upstream):
        add(dll, f'rbt_upstream_{index}', f'DATA == "{symbol}"')

    libraries = []
    for dll, lines in definitions.items():
        definition, library = (Path(dll).with_suffix(suffix).name for suffix in ('.def', '.lib'))
        (work / definition).write_text('\n'.join(lines) + '\n')
        subprocess.run(['x86_64-w64-mingw32-dlltool', '-D', dll, '-d', definition, '-l', library],
                       cwd=work, check=True)
        libraries.append(library)
    (work / 'include.rsp').write_text(''.join(f'/include:__imp_{alias}\n' for alias in aliases))
    subprocess.run(['lld-link', '/nologo', '/dll', '/noentry', '/nodefaultlib', '/machine:x64', '/timestamp:0',
                    f'/out:{consumer}', '@include.rsp', *libraries], cwd=work, check=True)


def relative_grants(paths):
    """Return the common root of absolute paths, and the paths relative to it as the planner needs them."""
    root = Path(os.path.commonpath(paths))
    return root, [path.relative_to(root) for path in paths]


def plan_images(root, consumer, grants, window, bindings=None):
    """Return an unblocked plan, and an equal planner kept to look up exports."""
    plan = closure.plan_closure(root, [consumer], grants, bindings=bindings, eager_forwarders=False, **window)
    check(not plan['blockers'], f'{consumer}: blocked closure: {plan["blockers"][:8]}')
    planner = closure._Planner(root, grants, bindings or {}, False, False)
    check(planner.finish([consumer], window['base'], window['limit'], {}, []) == plan, 'planning is not repeatable')
    return plan, planner


def check_facades(root, rows, planner, names):
    """Require forward-only, code-free facades that publish exactly their rows.

    names maps each logical DLL to the file name of its facade.
    """
    for logical, dll in names.items():
        image = planner.images[dll]
        expected = {(row.public, row.ordinal) for row in rows if row.dll == logical}
        same(f'{dll}: named exports',
             {(key, value[0]) for key, value in image.exports.items() if isinstance(key, str)}, expected)
        same(f'{dll}: ordinals', {key for key in image.exports if isinstance(key, int)},
             {ordinal for _, ordinal in expected})
        local = [key for key, (_, _, text) in image.exports.items() if text is None]
        check(not local, f'{dll}: exports that are not forwarders: {local[:8]}')

        record = image.record
        providers = [patch['provider'] for patch in record['imports']]
        check(providers == [CANONICAL], f'{dll}: expected one anchor import from {CANONICAL}, found {providers}')
        check(not record['delay_imports'], f'{dll}: unexpected delay imports')
        with pefile.PE(str(root / record['path']), fast_load=True) as pe:
            code = [section.Name for section in pe.sections if section.Characteristics & EXECUTABLE]
        check(not code and not record['entry_rva'], f'{dll}: not code-free: sections {code}, '
                                                    f'entry {record["entry_rva"]:#x}')


def implementation(planner, name):
    """Return the target for a function that the canonical DLL itself implements."""
    entry = planner.images[CANONICAL].exports.get(name)
    check(entry is not None, f'{CANONICAL} does not export {name}')
    check(entry[2] is None, f'{CANONICAL}!{name} is a forwarder to {entry[2]}')
    target = planner.resolve(CANONICAL, name)
    check(isinstance(target, dict) and target['module'] == CANONICAL, f'{CANONICAL}!{name} does not resolve: {target}')
    return target


def read_slot(pages, va):
    """Read a mapped IAT slot, which may be only DWORD-aligned and so cross a page."""
    start = va - compose.BASE
    return int.from_bytes(bytes(pages[at & -closure.PAGE][1][at % closure.PAGE] for at in range(start, start + 8)),
                          'little')


def check_bindings(root, consumer, rows, plan, planner, names, upstream=()):
    """Link the plan and check the patched slots of our images. Return the number of slots."""
    pages = {}
    compose.link(root, plan, pages)
    images = plan['images']
    ours = {CANONICAL, consumer, *names.values()}

    expected = {}
    for row in rows:
        target = implementation(planner, row.impl)
        expected[names[row.dll], row.public] = expected[names[row.dll], row.ordinal] = target
    for dll, symbol in upstream:
        target = planner.resolve(dll, symbol)
        check(isinstance(target, dict) and target['module'] not in ours,
              f'{dll}!{symbol} does not resolve to a desktop DLL: {target}')
        expected[dll, symbol] = target
    imports = images[consumer]['imports']
    same(f'{consumer}: imports', {(patch['provider'], patch['symbol']) for patch in imports}, expected.keys())
    check(len(imports) == 2 * len(rows) + len(upstream), f'{consumer}: {len(imports)} imports for {len(rows)} rows '
                                                         f'and {len(upstream)} upstream symbols')

    slots = 0
    for name, record in images.items():
        for patch in record['imports']:
            provider, symbol = patch['provider'], patch['symbol']
            what = f'{name}: {provider}!{symbol}'
            if name not in ours:
                check(patch['target']['module'] not in ours, f'{what}: a desktop DLL was led to {patch["target"]}')
                continue
            target = expected[provider, symbol] if name == consumer else implementation(planner, symbol)
            va = target['va']
            check(patch['target'] == target, f'{what}: planned {patch["target"]}, expected {target}')
            bound = read_slot(pages, record['base'] + patch['iat_rva'])
            check(bound == va, f'{what}: slot holds {bound:#x}, expected {va:#x}')
            kind = pages.get((va - compose.BASE) & -closure.PAGE, (0,))[0]
            check(kind == RX, f'{what}: {va:#x} is not on an executable page (kind {kind})')
            slots += 1
    return slots


def project(native, root, plan, names):
    """Project the named images as native.py does for external DLLs."""
    pages = {}
    for name in names:
        record = plan['images'][name]
        native._project_external(name, (root / record['path']).read_bytes(), record, pages, dll=True)


def check_denial(root, consumer, withheld, grants, facades, window, bindings=None):
    """Withhold one DLL and require that exactly what depends on it is refused."""
    plan = closure.plan_closure(root, [consumer], [path for path in grants if path.name != withheld],
                                bindings=bindings, eager_forwarders=False, **window)
    # A forwarder names its target without the extension.
    modules = {withheld, Path(withheld).stem} if withheld == CANONICAL else {withheld}
    same(f'without {withheld}: blockers', {(blocker['kind'], blocker['module']) for blocker in plan['blockers']},
         {('ungranted-module', module) for module in modules})
    refused = set(facades) if withheld == CANONICAL else {withheld}
    for patch in plan['images'][consumer]['imports']:
        denied = patch['provider'] in refused
        check((patch['target'] is None) == denied, f'without {withheld}: {patch["provider"]}!{patch["symbol"]} '
                                                   f'should be {"denied" if denied else "bound"}')
    pages = {}
    try:
        compose.link(root, plan, pages)
    except ValueError:
        check(not pages, f'without {withheld}: a blocked plan was partly mapped')
    else:
        raise AssertionError(f'without {withheld}: compose.link accepted a blocked plan')


def desktop_collisions(out, artifacts, providers, window):
    """Grant everything together, which must be refused, and return the names that collide."""
    absent = [str(path) for path in providers if not path.is_file()]
    check(not absent, f'missing desktop providers: {absent}')
    names = [path.name.lower() for path in providers]
    check(len(set(names)) == len(names), f'the desktop itself grants a name twice: {sorted(names)}')
    ours = {path.name for path in artifacts}
    root, grants = relative_grants([*(out / path for path in artifacts), *providers])
    collisions = [path for path in grants[len(artifacts):] if path.name.lower() in ours]
    check(collisions, 'expected the desktop to provide some of the same DLL names, but none collide')
    try:
        closure.plan_closure(root, [CONSUMER], grants, eager_forwarders=False, **window)
    except ValueError as error:
        # The planner stops at the first duplicate.
        expected = f'invalid or duplicate artifact grant {collisions[0]!r}'
        check(str(error) == expected, f'combined grants: got {str(error)!r}, expected {expected!r}')
    else:
        raise AssertionError(f'combined grants were accepted despite collisions: {collisions}')
    return sorted(path.name.lower() for path in collisions)


def check_mixed(native, out, rows, providers, work, window):
    """Lead only selected imports to the published side facades, beside all of the desktop's own DLLs.

    Return the numbers of bound slots, desktop DLLs in the closure, and denials.
    """
    check(UPSTREAM not in {(row.dll, row.public) for row in rows}, f'{"!".join(UPSTREAM)} is one of our own exports')
    names = {row.dll: SIDE_PREFIX + row.dll for row in rows}
    build_consumer(MIXED_CONSUMER, rows, work, [UPSTREAM])

    # Staging refuses any name that the desktop or the canonical DLL already has.
    stage = work / 'stage'
    stage.mkdir()
    external = [*names.values(), MIXED_CONSUMER]
    staged = native._stage_external([*(out / name for name in names.values()), work / MIXED_CONSUMER], stage,
                                    [path.name for path in providers], reserved=(CANONICAL,))
    check(list(staged) == external, f'staged {staged}, expected {external}')

    root, grants = relative_grants([*(stage / name for name in staged), out / CANONICAL, *providers])
    bindings = {(MIXED_CONSUMER, row.dll, symbol): names[row.dll]
                for row in rows for symbol in (row.public, row.ordinal)}
    plan, planner = plan_images(root, MIXED_CONSUMER, grants, window, bindings)

    ours = {CANONICAL, *external}
    images = plan['images']
    same('mixed closure: our images', images.keys() & ours, ours)
    desktop = {name: root / record['path'] for name, record in images.items() if name not in ours}
    check(UPSTREAM[0] in desktop, f'{UPSTREAM[0]} is not in the mixed closure')
    same('mixed closure: files that are not the desktop\'s own', set(desktop.values()) - set(providers), set())

    check_facades(root, rows, planner, names)
    slots = check_bindings(root, MIXED_CONSUMER, rows, plan, planner, names, [UPSTREAM])
    project(native, root, plan, [CANONICAL, *external])
    # The desktop's DLL of the same logical name is granted, but must never stand in for ours.
    withheld = CANONICAL, *names.values()
    for name in withheld:
        check_denial(root, MIXED_CONSUMER, name, grants, names.values(), window, bindings)
    return slots, len(desktop), len(withheld)


def stamps(paths):
    """Identify files well enough to notice that one was replaced or rewritten."""
    return {(path, info.st_ino, info.st_size, info.st_mtime_ns) for path in paths for info in [path.stat()]}


def load_desktop():
    """Return native.py, the desktop's own DLLs, and the address window of external DLLs."""
    cache = Path(os.environ.get('RBT_NT_CACHE', ''))
    check(cache.is_absolute(), 'RBT_NT_CACHE must be an absolute path')
    providers, _, _ = ci.launch_profile(cache, cache / 'engine-amd64')
    # The planner resolves its root, so resolve directories here too, but keep the granted file names.
    providers = [path.parent.resolve() / path.name for path in providers]
    import native  # Only now: launch_profile loads it with the split desktop's settings.
    return native, providers, {'base': native.EXTERNAL_BASE, 'limit': native.EXTERNAL_LIMIT}


def main():
    if len(sys.argv) != 2:
        sys.exit('usage: closure_test.py OUT')
    out = Path(sys.argv[1]).resolve(strict=True)
    native, providers, window = load_desktop()

    rows = read_rows(out / 'exports.tsv')
    names = {row.dll: row.dll for row in rows}
    with TemporaryDirectory(prefix='.closure-', dir=out) as directory:
        work = Path(directory)
        build_consumer(CONSUMER, rows, work)
        artifacts = [(work / CONSUMER).relative_to(out), Path(CANONICAL), *map(Path, names)]

        plan, planner = plan_images(out, CONSUMER, artifacts, window)
        same('closure images', set(plan['images']), {path.name for path in artifacts})
        check_facades(out, rows, planner, names)
        slots = check_bindings(out, CONSUMER, rows, plan, planner, names)
        project(native, out, plan, plan['images'])
        for withheld in (CANONICAL, *names):
            check_denial(out, CONSUMER, withheld, artifacts, names, window)
        collisions = desktop_collisions(out, artifacts, providers, window)

        originals = [out / CANONICAL, *(out / (prefix + name) for prefix in ('', SIDE_PREFIX) for name in names),
                     *providers]
        before = stamps(originals)
        mixed = work / 'mixed'
        mixed.mkdir()
        mixed_slots, desktop, denials = check_mixed(native, out, rows, providers, mixed, window)
        same('original artifacts', stamps(originals), before)

    print(f'desktop collisions (combined grants refused, nothing replaced): {", ".join(collisions)}')
    print(f'closure_test.py: passed in the isolated scope: {len(rows)} exports, {len({row.impl for row in rows})} '
          f'implementations, {slots} bound IAT slots, {len(plan["images"])} projected DLLs, {1 + len(names)} denials, '
          f'{len(collisions)} of {len(providers)} desktop providers collide')
    print(f'closure_test.py: passed in the mixed scope: {mixed_slots} bound IAT slots, {len(names)} side facades, '
          f'{desktop} unmodified desktop DLLs in the closure of {len(providers)} granted, {denials} denials, '
          f'{"!".join(UPSTREAM)} stays upstream')


if __name__ == '__main__':
    main()
