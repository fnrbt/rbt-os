#!/usr/bin/env python3
"""Publish the PE namespaces over rbtx_nt.dll in the cwd, then build and verify both probes."""
import subprocess
import sys
from pathlib import Path
from struct import unpack_from

HERE = Path(__file__).resolve().parent
MANIFEST = HERE.parent / "exports.tsv"
STEMS = "rbtx_base", "rbtx_window", "rbtx_draw"
KIND = "rbtx_kind"
KERNEL32 = """ExitProcess LoadLibraryA FreeLibrary GetProcAddress GetModuleHandleA GetModuleHandleExA
    CreateEventA SetEvent WaitForSingleObject CloseHandle GetLastError""".split()
MINGW = "x86_64-w64-mingw32-"


def check(ok, message):
    if not ok:
        sys.exit(f"publish.py: {message}")


def run(*args, **kwargs):
    subprocess.run(args, check=True, **kwargs)


def link(*args):
    run("lld-link", "/nologo", "/nodefaultlib", "/machine:x64", "/timestamp:0", *args)


def write_def(path, exports, header=""):
    Path(path).write_text("\n".join([*header.splitlines(), "EXPORTS", *exports]) + "\n")


def import_lib(lib, dll, exports):
    definition = Path(lib).with_suffix(".def")
    write_def(definition, exports)
    run(MINGW + "dlltool", "-D", dll, "-d", str(definition), "-l", lib)


class PE:
    """The headers, exports and imports of a PE32+ x64 image."""

    def __init__(self, path):
        self.data = Path(path).read_bytes()
        pe, = self.read("<I", 0x3C)
        machine, count, _, _, _, opt_size, flags = self.read("<HHIIIHH", pe + 4)
        opt = pe + 24
        check(self.data[pe:pe + 4] == b"PE\0\0" and machine == 0x8664
              and self.read("<H", opt) == (0x20B,), f"{path}: not a PE32+ x64 image")
        self.is_dll = bool(flags & 0x2000)
        self.entry, = self.read("<I", opt + 16)
        dirs, = self.read("<I", opt + 108)
        self.dirs = [self.read("<II", opt + 112 + 8 * i) for i in range(dirs)]
        # (virtual address, raw size, raw offset, characteristics)
        self.sections = [self.read("<12xIII12xI", opt + opt_size + 40 * i) for i in range(count)]
        self.has_code = any(s[3] & 0x20000020 for s in self.sections)  # CNT_CODE | MEM_EXECUTE

    def read(self, fmt, offset):
        return unpack_from(fmt, self.data, offset)

    def at(self, rva):
        for va, size, raw, _ in self.sections:
            if va <= rva < va + size:
                return raw + rva - va
        raise ValueError(f"unmapped RVA {rva:#x}")

    def string(self, rva):
        start = self.at(rva)
        return self.data[start:self.data.index(0, start)].decode("ascii")

    def exports(self):
        """Return (DLL name, {name: ordinal}, {ordinal: forward target or None})."""
        start, size = self.dirs[0]
        check(size, "missing export directory")
        dll, base, nfuncs, nnames, funcs, names, ordinals = self.read("<12x7I", self.at(start))
        slots = {base + i: self.string(rva) if start <= rva < start + size else None
                 for i, rva in enumerate(self.read(f"<{nfuncs}I", self.at(funcs))) if rva}
        named = {}
        if nnames:
            rvas = self.read(f"<{nnames}I", self.at(names))
            indices = self.read(f"<{nnames}H", self.at(ordinals))
            named = {self.string(rva): base + i for rva, i in zip(rvas, indices)}
        return self.string(dll), named, slots

    def imports(self):
        """Return {lowercase DLL name: {imported name or ordinal}}."""
        rva, size = self.dirs[1]
        result = {}
        while size:
            lookup, _, _, dll, address = self.read("<5I", self.at(rva))
            if not dll:
                break
            symbols = result.setdefault(self.string(dll).lower(), set())
            thunk = self.at(lookup or address)
            while value := self.read("<Q", thunk)[0]:
                symbols.add(value & 0xFFFF if value >> 63 else self.string(value + 2))
                thunk += 8
            rva += 20
        return result


def load_manifest():
    modules = {stem: {} for stem in STEMS}
    for line in MANIFEST.read_text().splitlines():
        if not line:
            continue
        _elf, stem, public, impl, _arity = line.split("\t")
        check(stem in modules, f"unknown PE stem {stem}")
        check(public not in modules[stem], f"duplicate export {stem}!{public}")
        modules[stem][public] = impl
    for stem, exports in modules.items():
        check(KIND in exports, f"{stem} lacks {KIND}")
    return {stem: dict(sorted(exports.items())) for stem, exports in modules.items()}


def publish(stem, exports):
    """Build and verify one forwarder DLL; return the imports expected of the static probe."""
    ordinals = {public: i for i, public in enumerate(exports, 1)}
    write_def(f"{stem}.def", (f"{public}=rbtx_nt.{impl} @{ordinals[public]}"
                              for public, impl in exports.items()), f"LIBRARY {stem}.dll")
    # Wine 9 can load a forward target on first resolution without recording that this DLL owns a
    # reference, leaking rbtx_nt.dll after FreeLibrary. One ordinary import creates that ownership
    # edge at load time. Its IAT slot is never called: rbtx_kind itself is still forwarded.
    link("/dll", "/noentry", f"/def:{stem}.def", f"/out:{stem}.dll", f"/implib:{stem}.lib",
         f"/include:__imp_{exports[KIND]}", "empty.o", "rbtx_nt_kind.lib")
    # Every module exports rbtx_kind, so the probe binds each by ordinal under a distinct symbol.
    import_lib(f"{stem}_probe.lib", f"{stem}.dll",
               (f"{stem}_kind @{i} NONAME" if public == KIND else f"{public} @{i}"
                for public, i in ordinals.items()))

    image = PE(f"{stem}.dll")
    check(image.is_dll and not image.entry and not image.has_code,
          f"{stem}.dll is not a code-free DLL")
    imports = image.imports()
    check(imports == {"rbtx_nt.dll": {exports[KIND]}}, f"{stem}.dll: wrong imports: {imports}")
    dll, named, slots = image.exports()
    check(dll.lower() == f"{stem}.dll", f"{stem}.dll calls itself {dll}")
    check(named == ordinals, f"{stem}.dll: wrong name/ordinal table: {named}")
    check(slots == {ordinals[public]: f"rbtx_nt.{impl}" for public, impl in exports.items()},
          f"{stem}.dll: wrong forwards: {slots}")
    return {ordinals[KIND]} | (ordinals.keys() - {KIND})


def build_client(name, libs, expected):
    run(MINGW + "as", "-o", f"{name}.o", f"{name}.s")
    link("/entry:start", "/subsystem:console", f"/out:{name}.exe", f"{name}.o", "kernel32.lib", *libs)
    image = PE(f"{name}.exe")
    check(not image.is_dll, f"{name}.exe is marked as a DLL")
    imports = image.imports()
    kernel = imports.pop("kernel32.dll", set())
    check(kernel and kernel <= set(KERNEL32), f"{name}.exe: wrong kernel32 imports: {kernel}")
    check(imports == expected, f"{name}.exe: imports {imports}, expected {expected}")
    print(f"{name}.exe: {len(kernel)} kernel32 imports, "
          f"{sum(map(len, imports.values()))} namespace imports")


def main():
    modules = load_manifest()
    canonical = PE("rbtx_nt.dll")
    check(canonical.is_dll, "rbtx_nt.dll is not a DLL")
    _, named, slots = canonical.exports()
    impls = {impl for exports in modules.values() for impl in exports.values()}
    bad = sorted(impl for impl in impls if impl not in named or slots.get(named[impl]))
    check(not bad, f"rbtx_nt.dll does not implement: {', '.join(bad)}")
    print(f"rbtx_nt.dll: {len(impls)} canonical implementations")

    run(MINGW + "as", "-o", "empty.o", input=b"")
    # DATA emits only the IAT entry, with no jump thunk, so the facades stay code-free.
    import_lib("rbtx_nt_kind.lib", "rbtx_nt.dll",
               (f"{impl} DATA" for impl in sorted({e[KIND] for e in modules.values()})))
    expected = {}
    for stem, exports in modules.items():
        expected[f"{stem}.dll"] = publish(stem, exports)
        print(f"{stem}.dll: {len(exports)} forwards, {KIND} @{list(exports).index(KIND) + 1}")

    import_lib("kernel32.lib", "kernel32.dll", KERNEL32)
    for name in "static", "dynamic":
        Path(f"{name}.s").unlink(missing_ok=True)
    run(sys.executable, str(HERE / "probe.py"), str(MANIFEST))
    build_client("static", [f"{stem}_probe.lib" for stem in STEMS], expected)
    build_client("dynamic", [], {})


if __name__ == "__main__":
    main()
