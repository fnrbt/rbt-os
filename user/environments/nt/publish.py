"""Publish code-free forwarder DLLs and import libraries over OUT/rbt_nt.dll; see publish.sh.

Every logical DLL is published twice with the same exports: under its own name, for a process that
has only this environment, and as rbt_NAME.dll, which can stand beside a desktop's DLL of that name.

GNU dlltool writes each export directory as a data-only object, which lld-link adopts verbatim.
Forwarders given to lld-link itself (/def, /export) do not reliably keep sparse ordinals.
Everything is built and verified in a private directory, then moved into OUT.
"""
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile

import pefile

CANONICAL = "rbt_nt.dll"
START = "rbt_env_start"
PREFIX = "rbt_nt_"
SIDE_PREFIX = "rbt_"
RESERVED = {CANONICAL, "rbt_nt.lib", "client.dll", "client.lib", "unused.lib"}  # Ours or Builder's.
MINGW = "x86_64-w64-mingw32-"
REFERENCES = {"ntdll.dll": "dll/ntdll/ntdll.dll", "kernel32.dll": "dll/win32/kernel32/kernel32.dll"}
EXPORT, IMPORT, TLS, BOUND_IMPORT, DELAY_IMPORT, CLR = 0, 1, 9, 11, 13, 14
CODE = 0x20000020  # IMAGE_SCN_CNT_CODE | IMAGE_SCN_MEM_EXECUTE
EXECUTE = 0x20000000


def check(ok, message):
    if not ok:
        sys.exit(f"publish.py: {message}")


class Image:
    """The verified headers, exports and imports of an AMD64 DLL."""

    def __init__(self, path):
        self.name = path.name
        try:
            self.pe = pefile.PE(data=path.read_bytes(), fast_load=True)
            self.pe.parse_data_directories(directories=[EXPORT, IMPORT])
        except (OSError, pefile.PEFormatError) as error:
            sys.exit(f"publish.py: {path}: {error}")
        check(self.pe.FILE_HEADER.Machine == 0x8664 and self.pe.OPTIONAL_HEADER.Magic == 0x20B
              and self.pe.is_dll(), f"{path}: not an AMD64 DLL")

    def has(self, directory):
        entries = self.pe.OPTIONAL_HEADER.DATA_DIRECTORY
        return directory < len(entries) and bool(entries[directory].VirtualAddress
                                                 or entries[directory].Size)

    def exports(self):
        table = getattr(self.pe, "DIRECTORY_ENTRY_EXPORT", None)
        check(table, f"{self.name}: no readable export table")
        return table.symbols

    def imports(self):
        """Return [(DLL, name or None for an ordinal import)]."""
        return [(table.dll.decode("ascii").lower(), symbol.name and symbol.name.decode("ascii"))
                for table in getattr(self.pe, "DIRECTORY_ENTRY_IMPORT", ())
                for symbol in table.imports]

    def is_code(self, rva):
        return any(s.VirtualAddress <= rva < s.VirtualAddress + min(s.SizeOfRawData, s.Misc_VirtualSize)
                   and s.Characteristics & EXECUTE for s in self.pe.sections)


def load_manifest(path):
    """Return {logical DLL: {public name: ordinal}}."""
    modules, publics = {}, set()
    for number, line in enumerate(path.read_text("ascii").splitlines(), 1):
        where = f"{path}:{number}"
        fields = line.split("\t")
        check(len(fields) == 5, f"{where}: expected five tab-separated fields")
        dll, public, impl, version, ordinal = fields
        check(re.fullmatch(r"[a-z][a-z0-9_]*\.dll", dll) and dll != CANONICAL,
              f"{where}: unsafe logical filename {dll!r}")
        check(re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", public), f"{where}: unsafe name {public!r}")
        check(impl == PREFIX + public, f"{where}: implementation must be {PREFIX}{public}")
        check(version == "-", f"{where}: version must be -")
        check(re.fullmatch(r"[1-9][0-9]{0,4}", ordinal) and int(ordinal) <= 0xFFFF,
              f"{where}: invalid ordinal {ordinal!r}")
        check(public not in publics, f"{where}: duplicate implementation {impl}")
        publics.add(public)
        exports = modules.setdefault(dll, {})
        check(int(ordinal) not in exports.values(), f"{where}: duplicate ordinal {ordinal}")
        exports[public] = int(ordinal)
    check(modules, f"{path}: no exports")
    return modules


def library(dll):
    return dll.removesuffix(".dll") + ".lib"


def add_sides(modules):
    """Return the modules and their side facades. No two outputs may share a name."""
    facades = dict(modules)
    for dll, exports in modules.items():
        side = SIDE_PREFIX + dll
        check(side not in facades, f"side facade {side} collides with a logical DLL")
        facades[side] = exports
    reserved = sorted(RESERVED & {name for dll in facades for name in (dll, library(dll))})
    check(not reserved, f"facades would use reserved names: {', '.join(reserved)}")
    return facades


def check_canonical(path, modules):
    image = Image(path)
    check(not any(map(image.has, (IMPORT, BOUND_IMPORT, DELAY_IMPORT))), f"{CANONICAL} has imports")
    exports = {symbol.name: symbol for symbol in image.exports()}
    wanted = [START, *(PREFIX + public for exports_ in modules.values() for public in exports_)]
    for name in wanted:
        symbol = exports.get(name.encode())
        check(symbol and not symbol.forwarder and image.is_code(symbol.address),
              f"{CANONICAL} does not implement {name}")


def check_reference(cache, dll, exports):
    path = cache / "engine-amd64/client-amd64" / REFERENCES[dll]
    actual = {symbol.name: symbol.ordinal for symbol in Image(path).exports() if symbol.name}
    for public, ordinal in exports.items():
        found = actual.get(public.encode())
        check(found == ordinal, f"{dll}!{public}: ordinal {ordinal}, but {path} has {found}")


class Builder:
    def __init__(self, work):
        self.work = work
        # dlltool runs as; keep its temporary files private and any timestamps fixed.
        self.env = dict(os.environ, TMPDIR=str(work), SOURCE_DATE_EPOCH="0")
        self.run(MINGW + "as", "-o", "empty.o", input=b"")

    def run(self, *args, **kwargs):
        try:
            subprocess.run(args, check=True, cwd=self.work, env=self.env, **kwargs)
        except (OSError, subprocess.CalledProcessError) as error:
            sys.exit(f"publish.py: {error}")

    def dlltool(self, dll, output, option, exports):
        """Generate an import library (-l) or export object (-e). Paths are relative to work."""
        stem = output.replace(".", "_")
        (self.work / f"{stem}.def").write_text(
            "\n".join([f"LIBRARY {dll}", "EXPORTS", *exports]) + "\n", "ascii")
        self.run(MINGW + "dlltool", "-m", "i386:x86-64", "--temp-prefix", stem,
                 "-D", dll, "-d", f"{stem}.def", option, output)

    def link(self, output, *args):
        # The explicit /implib keeps lld-link from writing over a published library.
        self.run("lld-link", "/nologo", "/dll", "/noentry", "/nodefaultlib", "/machine:x64",
                 "/timestamp:0", f"/out:{output}", "/implib:unused.lib", *args)
        return Image(self.work / output)

    def facade(self, dll, exports):
        stem = dll.removesuffix(".dll")
        forwards = {public: f"{CANONICAL.removesuffix('.dll')}.{PREFIX}{public}" for public in exports}
        self.dlltool(dll, f"{stem}_exports.o", "--output-exp",
                     [f"{public} = {forwards[public]} @ {ordinal}"
                      for public, ordinal in exports.items()])
        # Forwarders alone create no load-time dependency. One DATA import, which has no thunk,
        # makes the facade hold a reference to the canonical DLL.
        anchor = PREFIX + next(iter(exports))
        self.dlltool(CANONICAL, f"{stem}_anchor.lib", "-l", [f"{anchor} DATA"])
        image = self.link(dll, f"/include:__imp_{anchor}", f"{stem}_exports.o", f"{stem}_anchor.lib")

        check(not image.pe.OPTIONAL_HEADER.AddressOfEntryPoint and not image.has(TLS)
              and not image.has(CLR), f"{dll} has an entry point")
        check(not any(s.Characteristics & CODE for s in image.pe.sections), f"{dll} contains code")
        imports = image.imports()
        check(imports == [(CANONICAL, anchor)] and not image.has(BOUND_IMPORT)
              and not image.has(DELAY_IMPORT), f"{dll}: wrong imports: {imports}")
        # The loader binary-searches names, so their order matters too.
        actual = [(s.name, s.ordinal, s.forwarder) for s in image.exports()]
        expected = [(public.encode(), exports[public], forwards[public].encode())
                    for public in sorted(exports)]
        check(actual == expected, f"{dll}: wrong export table: {actual}")
        check(image.pe.DIRECTORY_ENTRY_EXPORT.name == dll.encode(), f"{dll}: wrong internal name")
        self.clear_timestamp(dll, image.pe)

        self.dlltool(dll, f"{stem}.lib", "-l", list(exports))
        client = self.link("client.dll", *(f"/include:__imp_{public}" for public in exports),
                           "empty.o", f"{stem}.lib")
        imports = sorted(client.imports(), key=str)
        check(imports == [(dll, public) for public in sorted(exports)],
              f"{stem}.lib: wrong imports: {imports}")
        return [dll, f"{stem}.lib"]

    def clear_timestamp(self, dll, pe):
        """Zero the export directory's timestamp, which dlltool may take from the clock."""
        offset = pe.get_offset_from_rva(pe.OPTIONAL_HEADER.DATA_DIRECTORY[EXPORT].VirtualAddress)
        with open(self.work / dll, "r+b") as file:
            file.seek(offset + 4)
            file.write(bytes(4))


def main():
    check(len(sys.argv) == 3, "usage: publish.py OUT RBT_NT_CACHE")
    out, cache = (Path(arg).resolve(strict=True) for arg in sys.argv[1:])
    modules = load_manifest(out / "exports.tsv")
    facades = add_sides(modules)
    for name in (name for dll in facades for name in (dll, library(dll))):
        check(not os.path.lexists(out / name), f"{out / name} already exists; use a fresh OUT")
    check_canonical(out / CANONICAL, modules)
    for dll in REFERENCES.keys() & modules.keys():
        check_reference(cache, dll, modules[dll])

    with tempfile.TemporaryDirectory(prefix=".publish.", dir=out) as directory:
        builder = Builder(Path(directory))
        published = [name for dll, exports in facades.items() for name in builder.facade(dll, exports)]
        for name in published:
            os.rename(builder.work / name, out / name)
    for dll, exports in facades.items():
        print(f"{dll}: " + ", ".join(f"{public} @{ordinal}" for public, ordinal in exports.items()))


if __name__ == "__main__":
    main()
