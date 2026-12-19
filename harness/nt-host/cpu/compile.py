import pathlib
import shlex
import subprocess
import sys

cache, work, platform, unit = map(pathlib.Path, sys.argv[1:5])
out = cache / 'out'
here = pathlib.Path(__file__).resolve().parent
upstream = cache / 'src' / 'ntoskrnl'
local = unit.is_absolute() or unit.parent == pathlib.Path('.')
target_unit = 'ke/thrdschd.c' if local else unit
target = f'ntoskrnl/CMakeFiles/ntoskrnl.dir/{target_unit}.obj'
source = here / unit if local else upstream / unit
if len(sys.argv) == 6:
    # Private patched source, still compiled with the original target's flags.
    source = pathlib.Path(sys.argv[5]).resolve()
commands = subprocess.check_output(['ninja', '-t', 'commands', target], cwd=out, text=True)
args = shlex.split(commands.splitlines()[-1])
if args[-2:] != ['-c', str(upstream / target_unit)]:
    raise SystemExit(f'Unexpected command for {target}')

front = []
it = iter(args[:-2])
for arg in it:
    if arg in ('-MT', '-MF', '-o'):
        next(it)
    elif arg not in ('-MD',):
        front.append(arg)
front += ['-g0', '-fno-ident', '-ffunction-sections', '-fdata-sections',
          '-Wno-unused-function', '-Wno-unused-variable']
if unit.suffix == '.c':
    front += ['-include', str(platform), '-S']
else:
    front += ['-E', '-P']
subprocess.run(front + ['-o', str(work / (unit.name + '.win.s')), str(source)], cwd=out, check=True)
