"""Inventory the pinned desktop's explicitly granted PEs and their imports."""
from pathlib import Path
import json
import sys

from closure import plan_closure

# These paths are grants, not a search path. Each process must still choose
# the subset it maps; in particular kernel and user images are not one space.
ARTIFACTS = '''
base/applications/calc/calc.exe
base/applications/charmap/charmap.exe
base/applications/games/winmine/winmine.exe
base/applications/mspaint/mspaint.exe
base/applications/notepad/notepad.exe
base/applications/regedit/regedit.exe
base/services/dhcpcsvc/dhcpcsvc.dll
base/shell/explorer/explorer.exe
base/system/winlogon/winlogon.exe
dll/3rdparty/libjpeg/libjpeg.dll
dll/3rdparty/libpng/libpng.dll
dll/3rdparty/libtiff/libtiff.dll
dll/directx/wine/d3d8/d3d8.dll
dll/directx/wine/d3d9/d3d9.dll
dll/directx/wine/ddraw/ddraw.dll
dll/directx/wine/wined3d/d3dwine.dll
dll/nls/normaliz/normaliz.dll
dll/ntdll/nt_0600/ntdll_vista.dll
dll/ntdll/ntdll.dll
dll/opengl/opengl32/opengl32.dll
dll/win32/advapi32/advapi32.dll
dll/win32/advapi32_vista/advapi32_vista.dll
dll/win32/advpack/advpack.dll
dll/win32/bcrypt/bcrypt.dll
dll/win32/browseui/browseui.dll
dll/win32/combase/combase.dll
dll/win32/comctl32/comctl32.dll
dll/win32/comdlg32/comdlg32.dll
dll/win32/coml2/coml2.dll
dll/win32/crypt32/crypt32.dll
dll/win32/cryptnet/cryptnet.dll
dll/win32/cryptui/cryptui.dll
dll/win32/dbghelp/dbghelp.dll
dll/win32/devmgr/devmgr.dll
dll/win32/fmifs/fmifs.dll
dll/win32/getuname/getuname.dll
dll/win32/ieframe/ieframe.dll
dll/win32/imagehlp/imagehlp.dll
dll/win32/iphlpapi/iphlpapi.dll
dll/win32/kernel32/kernel32.dll
dll/win32/kernel32/kernel32_vista/kernel32_vista.dll
dll/win32/kernelbase/kernelbase_ros.dll
dll/win32/mlang/mlang.dll
dll/win32/mpr/mpr.dll
dll/win32/msimg32/msimg32.dll
dll/win32/msvcrt/msvcrt.dll
dll/win32/netapi32/netapi32.dll
dll/win32/newdev/newdev.dll
dll/win32/ole32/ole32.dll
dll/win32/oleaut32/oleaut32.dll
dll/win32/powrprof/powrprof.dll
dll/win32/propsys/propsys.dll
dll/win32/psapi/psapi.dll
dll/win32/rpcrt4/rpcrt4.dll
dll/win32/samlib/samlib.dll
dll/win32/secur32/secur32.dll
dll/win32/setupapi/setupapi.dll
dll/win32/shcore/shcore.dll
dll/win32/shdocvw/shdocvw.dll
dll/win32/shell32/shell32.dll
dll/win32/shlwapi/shlwapi.dll
dll/win32/urlmon/urlmon.dll
dll/win32/userenv/userenv.dll
dll/win32/usp10/usp10.dll
dll/win32/uxtheme/uxtheme.dll
dll/win32/version/version.dll
dll/win32/windowscodecs/windowscodecs.dll
dll/win32/wininet/wininet.dll
dll/win32/winmm/winmm.dll
dll/win32/wintrust/wintrust.dll
dll/win32/ws2_32/ws2_32.dll
dll/win32/ws2help/ws2help.dll
drivers/base/bootvid/bootvid.dll
hal/halx86/hal.dll
ntoskrnl/ntoskrnl.exe
subsystems/csr/csrss/csrss.exe
subsystems/csr/csrsrv/csrsrv.dll
subsystems/win/basesrv/basesrv.dll
win32ss/drivers/displays/framebuf/framebuf.dll
win32ss/drivers/font/ftfd/ftfd.dll
win32ss/gdi/gdi32/gdi32.dll
win32ss/gdi/gdi32_vista/gdi32_vista.dll
win32ss/printing/base/winspool/winspool.drv
win32ss/reactx/dxg/dxg.sys
win32ss/reactx/dxgthk/dxgthk.sys
win32ss/user/imm32/imm32.dll
win32ss/user/user32/user32.dll
win32ss/user/winsrv/winsrv.dll
win32ss/win32k.sys
'''.split()


def inventory(out):
    # Use the same resolver as the executable loader. Unreferenced forwarders
    # are not a reason to grant extra modules or invent missing exports.
    plan = plan_closure(out, [Path(path).name for path in ARTIFACTS], ARTIFACTS,
                        base=0x8000000000, limit=0x8100000000,
                        bind_delay=True, eager_forwarders=False)
    images = plan['images'].values()
    counts = {'normal': sum(len(row['imports']) for row in images),
              'delay': sum(len(row['delay_imports']) for row in images)}
    return dict(artifacts=len(images), imports=counts, blockers=plan['blockers'])


def main():
    if len(sys.argv) != 3:
        raise SystemExit('usage: desktop.py OUT OUTPUT_DIRECTORY')
    out, destination = map(Path, sys.argv[1:])
    report = inventory(out)
    destination.mkdir(parents=True, exist_ok=True)
    (destination / 'desktop-artifacts.txt').write_text('\n'.join(ARTIFACTS) + '\n')
    (destination / 'desktop-imports.json').write_text(json.dumps(report, indent=2) + '\n')
    print(json.dumps(report, indent=2))
    return bool(report['blockers'])


if __name__ == '__main__':
    sys.exit(main())
