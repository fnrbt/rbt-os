"""Build a callback-only PE and bind its imports to the pinned AMD64 NTDLL."""
from pathlib import Path
import shlex
import shutil
import struct
import subprocess
import sys

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / 'modules'))
from closure import plan_closure
from compose import BASE, DLL, PAGE, emit, link

EXE = 'callback.exe'
NTDLL = 'ntdll.dll'
USER32_LEAVES = {
    'misc/dllmain.c': 'User32DeliverUserAPC',
    'windows/window.c': 'User32CallSendAsyncProcForKernel',
}


def compile_flags(out):
    """Use the generated USER32 configuration, without running a shared build."""
    targets = {f'build win32ss/user/user32/CMakeFiles/user32.dir/{unit}.obj': unit
               for unit in USER32_LEAVES}
    targets['build ntoskrnl/CMakeFiles/ntoskrnl.dir/ke/amd64/usercall.c.obj'] = 'usercall.c'
    keys = ('DEFINES', 'FLAGS', 'INCLUDES')
    flags = {}
    current = None
    with (out / 'build.ninja').open() as ninja:
        for line in ninja:
            if line.startswith('build '):
                current = targets.get(line.partition(':')[0])
                if current:
                    flags[current] = {}
            elif current and line.startswith('  '):
                key, _, value = line.strip().partition(' = ')
                if key in keys:
                    flags[current][key] = shlex.split(value)
                    if len(flags) == len(targets) and all(len(values) == len(keys) for values in flags.values()):
                        return {unit: [arg for key in keys for arg in values[key]]
                                for unit, values in flags.items()}
    raise ValueError('missing generated compiler options')


def sender(src, cc, flags):
    # Preserve the upstream frame layout and function body, without giving
    # either participant access to the other's stack or trap frame.
    for unit, name in ((src / 'ntoskrnl/ke/amd64/usercall.c', 'usercall'),
                       (HERE / 'sender.c', 'sender')):
        subprocess.run([cc, *flags, '-ffunction-sections', '-fdata-sections',
                        '-c', unit, '-o', name + '.full.obj'], check=True)
    subprocess.run(['llvm-objcopy', '--only-section=.text$KiSetupUserCalloutFrame',
                    '--strip-unneeded', 'usercall.full.obj', 'frame.obj'], check=True)
    subprocess.run(['llvm-objcopy', '--remove-section=.text', '--remove-section=.pdata',
                    '--remove-section=.xdata', 'sender.full.obj', 'sender.obj'], check=True)
    subprocess.run(['lld-link', '/machine:x64', '/subsystem:native', '/nodefaultlib', '/opt:ref',
                    '/fixed', '/nxcompat', '/timestamp:0', f'/base:{BASE:#x}', '/entry:CallbackSender',
                    '/out:sender.exe', 'sender.obj', 'frame.obj'], check=True)
    plan = plan_closure('.', ['sender.exe'], ('sender.exe',), base=BASE, limit=BASE + 0x20000)
    pages = {}
    link('.', plan, pages)
    emit('sender.pages', pages, plan['images']['sender.exe']['entry_rva'])
    parts = [Path(name + '.pages') for name in ('sender', 'callback')]
    with open('pair.pages', 'wb') as bundle:
        sizes = [part.stat().st_size // PAGE for part in parts]
        bundle.write(struct.pack('<4sII', b'RBC1', *sizes).ljust(PAGE, bytes(1)))
        for part in parts:
            with part.open('rb') as image:
                shutil.copyfileobj(image, bundle)


def build(cache):
    src, out = cache / 'src', cache / 'out'
    cc = cache / 'tools/usr/bin/x86_64-w64-mingw32-gcc'
    user32 = src / 'win32ss/user/user32'
    leaves = []
    options = compile_flags(out)
    kernel = options.pop('usercall.c')
    for unit, flags in options.items():
        symbol = USER32_LEAVES[unit]
        leaf = symbol + '.obj'
        subprocess.run([cc, *flags, '-DWINE_NO_TRACE_MSGS', '-ffunction-sections', '-fdata-sections',
                        '-c', user32 / unit, '-o', 'user32.full.obj'], check=True)
        subprocess.run(['llvm-objcopy', f'--only-section=.text${symbol}', '--strip-unneeded',
                        'user32.full.obj', leaf], check=True)
        leaves.append(leaf)

    subprocess.run(['clang', '-target', 'x86_64-pc-windows-msvc', '-O2', '-ffreestanding',
                    '-fno-stack-protector', '-Wall', '-Wextra', '-Werror',
                    '-I', src / 'win32ss/include', '-c', HERE / 'client.c', '-o', 'client.obj'], check=True)
    subprocess.run([cc, '-D_M_AMD64', '-I', src / 'sdk/include/asm', '-I', out / 'sdk/include/asm',
                    '-c', HERE / 'enter.S', '-o', 'enter.obj'], check=True)
    ntdll_dir = out / 'dll/ntdll'
    subprocess.run(['llvm-dlltool', '-m', 'i386:x86-64', '-D', NTDLL,
                    '-d', ntdll_dir / 'libntdll_implib.def', '-l', 'ntdll.lib'], check=True)
    subprocess.run(['lld-link', '/machine:x64', '/subsystem:native', '/nodefaultlib', '/opt:ref',
                    '/fixed', '/nxcompat', '/timestamp:0', f'/base:{BASE:#x}', '/entry:CallbackClient',
                    f'/out:{EXE}', 'client.obj', 'enter.obj', *leaves, 'ntdll.lib'], check=True)

    # Only these two PE images are in the child's root. In particular, mapping
    # the leaves does not initialize USER32 or give the child any kernel image.
    subprocess.run(['llvm-objcopy', '--strip-debug', ntdll_dir / NTDLL, NTDLL], check=True)
    plan = plan_closure('.', [EXE], (EXE, NTDLL), base=BASE, limit=BASE + 0x2000000,
                        placements={EXE: BASE, NTDLL: DLL},
                        reserved=((BASE + 0x20000, BASE + 0xe00000),))
    pages = {}
    link('.', plan, pages)
    shutil.copyfile(cache / 'bridge.bin', 'bridge.bin')
    emit('callback.pages', pages, plan['images'][EXE]['entry_rva'])
    sender(src, cc, kernel)


if __name__ == '__main__':
    build(Path(sys.argv[1]))
