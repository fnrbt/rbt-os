#!/usr/bin/env bash
set -euo pipefail
[[ $# == 2 && $1 == /* && $2 == /* ]] || {
    echo 'usage: build.sh ABSOLUTE_REACTOS_CACHE ABSOLUTE_OUT' >&2
    exit 2
}
cache=$1
out=$2
here=$(cd -- "$(dirname -- "$0")" && pwd)
mkdir -p "$out"
scratch=$(mktemp -d "$out/.calc.XXXXXXXX")
trap 'rm -rf -- "$scratch"' EXIT
export TMPDIR=$scratch
python3 -s -B - "$cache" "$out" "$scratch" "$here/../app-start.c" <<'PY'
import shlex
import subprocess as sp
import sys
from pathlib import Path

cache, out, scratch, launcher = map(Path, sys.argv[1:])
launcher = launcher.resolve()
build = cache / 'out'
source = cache / 'src'
tools = cache / 'tools/usr/bin'
prefix = 'x86_64-w64-mingw32-'
app = Path('base/applications/calc')
objects = app / 'CMakeFiles/calc.dir'
exe = app / 'calc.exe'
units = ('convert', 'fun_ieee', 'rpn_ieee', 'utl_ieee', 'winmain', 'htmlhelp', 'theme')
targets = [objects / (unit + '.c.obj') for unit in units]
targets += [objects / 'resource.rc.res', exe]

# Replay only the Calculator rules, in a private directory. Ninja is queried
# rather than invoked to build, so its outputs and dependency log are unchanged.
commands = sp.check_output(['ninja', '-C', build, '-t', 'commands', '-s', *targets],
                           text=True).splitlines()
if len(commands) != len(targets):
    raise ValueError('unexpected ReactOS Calculator rules')
(scratch / objects).mkdir(parents=True)

for target, rule in zip(targets[:-1], commands[:-1]):
    command = shlex.split(rule)
    compiler = 'windres' if target.suffix == '.res' else 'gcc'
    if command[0] != str(tools / (prefix + compiler)) or str(target) not in command:
        raise ValueError(f'unexpected ReactOS Calculator rule for {target}')
    if compiler == 'windres':
        # CMake's generated windres command needs its dependency-file placeholder
        # substituted by Ninja; no dependency file is needed for this replay.
        command = [arg for arg in command if arg not in (
            '--preprocessor-arg=-MMD', '--preprocessor-arg=-MF',
            '--preprocessor-arg=DEPFILE', '--preprocessor-arg=-MT',
            f'--preprocessor-arg={target}')]
    else:
        command[1:1] = [f'-fdebug-prefix-map={scratch}=.',
                        f'-fdebug-prefix-map={build}=ros-build']
        if target.name == 'winmain.c.obj':
            launch = command[:command.index('-MD')]
    sp.run(command, cwd=scratch, check=True)

wrapper = shlex.split(commands[-1])
if wrapper[:3] != [':', '&&', str(tools / (prefix + 'g++'))] or wrapper[-2:] != ['&&', ':']:
    raise ValueError('unexpected ReactOS Calculator link rule')
link = wrapper[2:-2]
if link[link.index('-o') + 1] != str(exe):
    raise ValueError('unexpected ReactOS Calculator link output')
for i, arg in enumerate(link):
    if not arg.endswith('.a') or arg.startswith('-') or Path(arg).is_absolute():
        continue
    library = build / arg
    if not library.is_file():
        # The module cache need not have built every stock import archive.
        # Regenerate these two from their original specs without writing there.
        name = {'libcomctl32.a': 'comctl32', 'libshell32.a': 'shell32'}.get(library.name)
        if name is None:
            raise FileNotFoundError(library)
        definition = scratch / f'{name}.def'
        sp.run([build / 'host-tools/bin/spec2def', '--version=0x502', f'-n={name}.dll',
                '-a=x86_64', '--implib', f'-d={definition}',
                source / 'dll/win32' / name / f'{name}.spec'], cwd=scratch, check=True)
        library = scratch / library.name
        sp.run([tools / (prefix + 'dlltool'), '--def', definition, '--kill-at',
                '--output-lib', library.name, '-t', f'lib{name}'], cwd=scratch, check=True)
    link[i] = str(library)

link.insert(1, '-Wl,--no-insert-timestamp')
sp.run(link, cwd=scratch, check=True)

# Incremental loader profile: change only the PE entry point, not any of the
# Calculator source, resources, or DLL import libraries.
start = objects / 'app-start.c.obj'
sp.run([*launch, f'-fdebug-prefix-map={launcher.parent}=user/win/apps',
        '-c', launcher, '-o', start], cwd=scratch, check=True)
link[link.index('-Wl,-entry,wWinMainCRTStartup')] = '-Wl,-entry,AppStart'
link[link.index('-o') + 1] = str(app / 'calc-direct.exe')
link.insert(link.index(str(targets[0])), str(start))
sp.run(link, cwd=scratch, check=True)

for name in ('calc.exe', 'calc-direct.exe'):
    (scratch / app / name).replace(out / name)
PY
