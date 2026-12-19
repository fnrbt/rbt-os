#!/usr/bin/env python3
"""Inventory pinned ReactOS module manifests and Wine-format export specs.

Usage: python3 inventory.py ABSOLUTE_SCRATCH_DIR
Requires ../reactos-source.sh and Python 3. The scratch directory contains only
transient downloads; no generated inventory is written into the source tree.
Counts are declaration-level unions, not a configured build or runtime exports.
"""
import collections
import pathlib
import re
import subprocess
import sys
import tempfile

HERE = pathlib.Path(__file__).resolve().parent
MODULES = ("ntdll", "kernel32", "user32", "gdi32", "comctl32")
COMMAND = re.compile(r"(?im)^\s*(list|add_library|add_asm_files|target_link_libraries|add_importlibs|add_delay_importlibs|add_dependencies|add_subdirectory|set_module_type)\s*\(([^()]*)\)")
SOURCE = re.compile(r"(?<![\w.])(?:\$\{REACTOS_SOURCE_DIR\}/)?[\w./-]+\.(?:c|S|s)(?![\w.])")

# Fixed source anchors are evidence, not an attempt to infer C semantics.
EVIDENCE = {
    "dll/ntdll/ldr/ldrinit.c": ("Peb->LoaderLock = &LdrpLoaderLock", "LdrpInitializeProcess(Context"),
    "dll/win32/kernel32/client/dllmain.c": ("CsrClientConnectToServer(SessionDir", "Peb->ReadOnlyStaticServerData[BASESRV_SERVERDLL_INDEX]"),
    "win32ss/user/user32/misc/dllmain.c": ("NtCurrentPeb()->KernelCallbackTable = apfnDispatch", "Status = NtUserProcessConnect", "gSharedInfo = UserCon->siClient", "return GdiDllInitialize"),
    "win32ss/gdi/gdi32/main/dllmain.c": ("GdiHandleTable = NtCurrentTeb()->ProcessEnvironmentBlock->GdiSharedHandleTable", "if (!NtGdiInit()) return FALSE"),
    "win32ss/user/ntuser/main.c": (
        "KeAddSystemServiceTable(Win32kSSDT", "PsEstablishWin32Callouts(&CalloutData)",
        "GlobalUserHeap = UserCreateHeap(", "MapGlobalUserHeap(Process",
        "Status = GdiProcessCreate(Process)", "Status = co_IntClientThreadSetup()",
        "NT_ROF(InitGdiHandleTable())", "NT_ROF(InitInputImpl())"),
    "win32ss/CMakeLists.txt": ("set_module_type(win32k ", "add_importlibs(win32k "),
    "win32ss/sys-stubs.S": ("SyscallId = HEX(1000)", '#include "w32ksvc64.h"'),
    "win32ss/drivers/displays/framebuf/surface.c": (
        "IOCTL_VIDEO_SET_CURRENT_MODE", "IOCTL_VIDEO_MAP_VIDEO_MEMORY",
        "EngCreateBitmap(", "EngAssociateSurface(", "IOCTL_VIDEO_UNMAP_VIDEO_MEMORY"),
    "win32ss/user/ntuser/callback.c": ("KeUserModeCallback(USER32_CALLBACK_WINDOWPROC", "KeUserModeCallback(USER32_CALLBACK_HOOKPROC", "KeUserModeCallback(USER32_CALLBACK_CLIENTTHREADSTARTUP"),
    "win32ss/gdi/ntgdi/gdiobj.c": ("InitGdiHandleTable(void)",),
    "dll/win32/comctl32/commctrl.c": ("BOOL WINAPI DllMain(", "GlobalAddAtomW (strCC32SubclassInfo)", "CreatePatternBrush (COMCTL32_hPattern55AABitmap)", "InitializeClasses();"),
    "dll/win32/comctl32/dsa.c": ("hdsa = Alloc (sizeof(*hdsa))", "lpTemp = ReAlloc (hdsa->pData, nSize)", "return Free (hdsa)"),
}


def inventory(module, cmake, spec):
    # Strip CMake comments. Keep all conditional branches: architecture and
    # version alternatives are declarations, not simultaneous build inputs.
    cmake = re.sub(r"(?m)#.*$", "", cmake)
    commands = [(name.lower(), body.split()) for name, body in COMMAND.findall(cmake)]
    lists = collections.defaultdict(list)
    for name, args in commands:
        if name == "list" and len(args) >= 3 and args[0].upper() == "APPEND":
            lists[args[1]].extend(args[2:])
    sources = []
    for name, args in commands:
        if name == "add_library" and args and args[0] == module:
            for arg in args[1:]:
                var = re.fullmatch(r"\$\{(\w+)\}", arg)
                if var:
                    sources.extend(lists[var.group(1)])
                else:
                    sources.append(arg)
        if name == "add_asm_files" and args and args[0] == module + "_asm":
            sources.extend(lists["ASM_SOURCE"])
    # Generated stubs are intentionally not counted as upstream source files.
    files = sorted({s for s in sources if SOURCE.fullmatch(s) and
                    not s.startswith("${CMAKE_CURRENT_BINARY_DIR}")})
    counts = collections.Counter()
    for line in spec.splitlines():
        line = line.split(";", 1)[0].split("#", 1)[0].strip()
        if not line:
            continue
        fields = line.split()
        if not re.fullmatch(r"@|\d+", fields[0]) or len(fields) < 3:
            raise ValueError(f"unrecognized {module} spec line: {line}")
        if fields[1] == "stub" or "-stub" in fields:
            counts["stub"] += 1
        elif re.search(r"\)\s+[\w-]+\.[\w@?$-]+(?:\s|$)", line):
            counts["forwarded"] += 1
        else:
            counts["other"] += 1
    print(f"\n{module}: {len(files)} distinct declared C/assembly paths (all branches)")
    print("  sources: " + " ".join(files))
    print(f"  spec declarations: {sum(counts.values())} total; {counts['other']} non-forwarded non-stub; {counts['forwarded']} forwarded; {counts['stub']} stub")
    for name, args in commands:
        if name == "add_subdirectory" or (args and args[0] == module and name in {
            "target_link_libraries", "add_importlibs", "add_delay_importlibs",
            "add_dependencies", "set_module_type"
        }):
            print(f"  {name}({' '.join(args)})")


def session_boundary(sources):
    # The order, not the comments, defines the syscall numbers. Arity does
    # not describe pointer lifetimes or authorize dispatch of a request.
    entries = re.findall(r"^\s*SVC_\((\w+),\s*(\d+)\)", sources["win32ss/w32ksvc64.h"], re.M)
    services = {name: (index, arity) for index, (name, arity) in enumerate(entries, 0x1000)}
    if len(services) != len(entries):
        raise ValueError("duplicate Win32k service")
    print(f"\nAMD64: {len(entries)} declared service slots internal to the GUI cluster")
    for name in ("UserProcessConnect", "UserCreateWindowEx", "UserGetMessage",
                 "UserDispatchMessage", "UserBeginPaint", "GdiPatBlt", "UserEndPaint"):
        number, arguments = services[name]
        print(f"  {number:#06x} Nt{name} ({arguments} arguments)")
    entry = sources["win32ss/user/ntuser/main.c"].split("\nDriverEntry(", 1)[1]
    print("  Win32k executive callouts:")
    for field, target in re.findall(r"^\s*CalloutData\.(\w+)\s*=\s*(\w+);", entry, re.M):
        print(f"    {field} -> {target}")


def main():
    if len(sys.argv) != 2 or not pathlib.Path(sys.argv[1]).is_absolute():
        sys.exit(f"usage: {sys.argv[0]} ABSOLUTE_SCRATCH_DIR")
    scratch = pathlib.Path(sys.argv[1])
    scratch.mkdir(parents=True, exist_ok=True)
    helper = HERE.parent / "reactos-source.sh"
    entries = []
    for line in (HERE / "sources.sha256").read_text().splitlines():
        if line and not line.startswith("#"):
            digest, path = line.split()
            entries.append((digest, path))
    with tempfile.TemporaryDirectory(prefix="reactos-inventory-", dir=scratch) as tmp:
        fetched = {}
        for digest, path in entries:
            dest = pathlib.Path(tmp) / path
            dest.parent.mkdir(parents=True, exist_ok=True)
            subprocess.run(["bash", str(helper), path, digest, str(dest)], check=True)
            fetched[path] = dest.read_bytes().decode("latin-1")
        print("ReactOS 57f246028d7c0d0c4d31742f81d1becc991ff727")
        print("Manifest-level unions across all conditions; subdirectories and linked libraries are not expanded.")
        print("Spec counts include architecture/version alternatives, ordinal-only and extern declarations; -stub and stub take precedence over forwards.")
        for module in MODULES:
            prefix = {"ntdll": "dll/ntdll", "kernel32": "dll/win32/kernel32",
                      "user32": "win32ss/user/user32", "gdi32": "win32ss/gdi/gdi32",
                      "comctl32": "dll/win32/comctl32"}[module]
            spec = f"{prefix}/{'def/' if module == 'ntdll' else ''}{module}.spec"
            inventory(module, fetched[f"{prefix}/CMakeLists.txt"], fetched[spec])
        session_boundary(fetched)
        print("\nSelected startup and library-slice evidence (source anchors):")
        for path, needles in EVIDENCE.items():
            lines = fetched[path].splitlines()
            for needle in needles:
                matches = [(number, line.strip()) for number, line in enumerate(lines, 1) if needle in line]
                if not matches:
                    raise ValueError(f"missing evidence {path}: {needle}")
                number, line = matches[0]
                print(f"  {path}:{number}: {line}")


if __name__ == "__main__":
    main()
