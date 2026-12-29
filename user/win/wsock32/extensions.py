#!/usr/bin/env python3
"""Check statically that wsock32.dll ordinals 1141 and 1142 bind to mswsock.dll.

PYTHONPATH=CACHE/pefile.whl extensions.py WSOCK32_DLL [MSWSOCK_DLL OTHER_DLL...]

Opt-in: no build calls this. It links extensions.c in a temporary directory with clang and
lld-link, then plans its eager closure over exactly the stock Win64 DLLs named, which are only
read. Nothing is run, and no other DLL is searched for.

Every unresolved eager import is listed with its importers. The exit status is 0 only if there
are none and both ordinals reach the right code. Without mswsock.dll it is therefore 1; with it,
the closure is also planned again without it, to check that both ordinals are then blocked.
"""

from collections import defaultdict
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory

import pefile

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE.parents[1] / 'nt/modules')]
from closure import plan_closure
from validate import exports, require

CONSUMER = 'wsockextensions.exe'
EXTENSIONS = {1141: 'AcceptEx', 1142: 'GetAcceptExSockaddrs'}
USER_BASE, USER_LIMIT = 0x10000, 0x7fffffff0000


def build_consumer(work):
    definition, library = work / 'wsock32.def', work / 'wsock32.lib'
    obj, exe = work / 'extensions.obj', work / CONSUMER
    definition.write_text('LIBRARY wsock32.dll\nEXPORTS\n' + ''.join(
        f'    {name} @{ordinal} NONAME\n' for ordinal, name in EXTENSIONS.items()))
    for command in (
        ['clang', '--target=x86_64-w64-windows-gnu', '-std=c17', '-O2', '-ffreestanding', '-fno-builtin',
         '-fno-stack-protector', '-nostdinc', '-Wall', '-Wextra', '-Werror',
         '-c', HERE / 'extensions.c', '-o', obj],
        ['lld-link', '/lib', '/machine:x64', f'/def:{definition}', f'/out:{library}'],
        ['lld-link', '/machine:x64', '/subsystem:windows', '/nodefaultlib', '/dynamicbase', '/nxcompat',
         '/timestamp:0', '/entry:ExtensionsMain', f'/out:{exe}', obj, library],
    ):
        subprocess.run(command, check=True)
    return exe


def plan_consumer(paths):
    """Return the plan and the consumer's import patches by ordinal."""
    # Grants are relative to one tree. Using / lets the DLLs stay where they are.
    plan = plan_closure('/', [CONSUMER], [path.relative_to('/') for path in paths],
                        base=USER_BASE, limit=USER_LIMIT, eager_forwarders=False)
    require(CONSUMER in plan['images'], f"{CONSUMER} is unusable: {plan['blockers']}")
    record = plan['images'][CONSUMER]
    imports = sorted((patch['provider'], str(patch['symbol'])) for patch in record['imports'])
    require(imports == [('wsock32.dll', str(ordinal)) for ordinal in EXTENSIONS]
            and all(isinstance(patch['symbol'], int) for patch in record['imports'])
            and not record['delay_imports'], f'{CONSUMER}: unexpected imports: {imports}')
    return plan, {patch['symbol']: patch for patch in record['imports']}


def export_table(path):
    try:
        return exports(pefile, path)
    except AttributeError:
        raise ValueError(f'{path}: no export table') from None


def route(images, module, symbol):
    """Describe an import and the forwarders it goes through."""
    steps = []
    while True:
        step = f'{module}!#{symbol}' if isinstance(symbol, int) else f'{module}!{symbol}'
        repeated = step in steps
        steps.append(step)
        forwarders = images[module]['forwarders'] if module in images else ()
        text = next((entry['forwarder'] for entry in forwarders
                     if symbol in (entry['symbol'], entry['ordinal'])), None)
        if repeated or not text:
            return ' -> '.join(steps)
        short, _, symbol = text.partition('.')
        short = short.lower()
        module = next((name for name in images if Path(name).stem == short), f'{short}.dll')
        if symbol.startswith('#') and symbol[1:].isdecimal():
            symbol = int(symbol[1:])


def describe(blocker):
    details = ''.join(f', {key}={value!r}' for key, value in blocker.items() if key not in ('kind', 'module'))
    return f"{blocker['kind']}: {blocker['module']}{details}"


def report_gaps(plan):
    """Print every blocker with all of the eager imports that need it."""
    images = plan['images']
    needs = defaultdict(lambda: defaultdict(list))
    for name, record in images.items():
        for patch in record['imports']:
            if patch['target'] is None:
                needs[patch['blocker']][name].append(route(images, patch['provider'], patch['symbol']))
    for index, blocker in enumerate(plan['blockers']):
        print(f'GAP {describe(blocker)}')
        for importer, wanted in needs[index].items():
            print(f'    {importer} needs {", ".join(wanted)}')


def check_abi(plan, patches, paths):
    """Return the ways in which the ordinals differ from the Winsock extension ABI."""
    images, problems = plan['images'], []
    # A granted but unusable DLL is already a blocker, so only read those that were planned.
    legacy = export_table(paths['wsock32.dll']) if 'wsock32.dll' in images else None
    code = {}
    if 'mswsock.dll' in images:
        code = {name: rva for name, rva, forwarder in export_table(paths['mswsock.dll']).values()
                if name and not forwarder}

    for ordinal, name in EXTENSIONS.items():
        target = patches[ordinal]['target']
        result = (f"bound to {target['module']}+{target['rva']:#x}" if target else
                  f"BLOCKED by {describe(plan['blockers'][patches[ordinal]['blocker']])}")
        print(f"#{ordinal} {name}: {route(images, 'wsock32.dll', ordinal)}: {result}")

        if legacy is not None:
            exported, _, forwarder = legacy.get(ordinal, (None, None, None))
            module, _, symbol = (forwarder or '').partition('.')
            if (exported, module.lower(), symbol) != (name, 'mswsock', name):
                problems.append(f'wsock32.dll #{ordinal} is {legacy.get(ordinal)}, '
                                f'not {name} forwarded to MSWSOCK.{name}')
        if 'mswsock.dll' in images and name not in code:
            problems.append(f'mswsock.dll does not implement {name}')
        elif target and (target['module'], target['rva']) != ('mswsock.dll', code.get(name)):
            problems.append(f'#{ordinal} is bound to {target}, not to {name} in mswsock.dll')
    return problems


def check_omission(paths):
    """Return the ordinals that are not blocked by mswsock when mswsock.dll is withheld."""
    plan, patches = plan_consumer([path for name, path in paths.items() if name != 'mswsock.dll'])
    problems = []
    for ordinal, name in EXTENSIONS.items():
        index = patches[ordinal].get('blocker')
        blocker = None if index is None else plan['blockers'][index]
        if blocker != {'kind': 'ungranted-module', 'module': 'mswsock'}:
            problems.append(f'without mswsock.dll, #{ordinal} {name} has blocker {blocker}, not mswsock')
    if not problems:
        print('Without mswsock.dll, both ordinals are blocked by it, as expected')
    return problems


def check(arguments):
    # Resolve the directory only: a symlinked DLL keeps the module name it was given.
    paths = {}
    for argument in map(Path, arguments):
        path, name = argument.parent.resolve() / argument.name, argument.name.lower()
        require(name not in paths, f'{name} is given twice')
        paths[name] = path
    require('wsock32.dll' in paths, 'no wsock32.dll is given')
    require(CONSUMER not in paths, f'{CONSUMER} is reserved for the consumer')

    with TemporaryDirectory(prefix='wsock32-extensions.') as work:
        paths[CONSUMER] = build_consumer(Path(work).resolve())
        plan, patches = plan_consumer(paths.values())
        print(f"Closure: {', '.join(plan['images'])}")
        report_gaps(plan)
        problems = check_abi(plan, patches, paths)
        if 'mswsock.dll' in paths:
            problems += check_omission(paths)
    for problem in problems:
        print(f'MISMATCH {problem}')
    gaps = len(plan['blockers'])
    require(not gaps and not problems, f'{gaps} gaps, {len(problems)} mismatches')
    print('Both ordinals and the whole eager closure resolve')


if __name__ == '__main__':
    if len(sys.argv) < 2:
        print('usage: extensions.py WSOCK32_DLL [MSWSOCK_DLL OTHER_DLL...]', file=sys.stderr)
        sys.exit(2)
    try:
        check(sys.argv[1:])
    except (OSError, ValueError, pefile.PEFormatError, subprocess.CalledProcessError) as error:
        sys.exit(f'extensions.py: {error}')
