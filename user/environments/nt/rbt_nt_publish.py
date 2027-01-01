"""Build the code-free DLLs and import libraries selected by link.py.

GNU dlltool writes each export directory as a data-only object, which lld-link adopts verbatim.
Forwarders given to lld-link itself (/def, /export) do not reliably keep sparse ordinals.
Everything is built and verified in a private directory, then moved into OUT.
"""
import os
import subprocess
import sys

try:
    import pefile
except ModuleNotFoundError:
    pefile = None

CANONICAL = "rbt_nt.dll"
START = "rbt_env_start"
PREFIX = "rbt_nt_"
RESERVED = {CANONICAL, "rbt_nt.lib", "client.dll", "client.lib", "unused.lib"}  # Ours or Builder's.
MINGW = "x86_64-w64-mingw32-"
REFERENCES = {"ntdll.dll": "dll/ntdll/ntdll.dll", "kernel32.dll": "dll/win32/kernel32/kernel32.dll"}
# Code-free RO Media Foundation facades backed zero-copy by Wave M6 VideoCodec/1 inside rbt_nt.dll.
MEDIA_FOUNDATION_FACADES = {
    "mfplat.dll": [
        "MFStartup", "MFShutdown", "MFCreateAttributes", "MFCreateMediaType",
        "MFCreateSample", "MFCreateMemoryBuffer", "MFCreateAlignedMemoryBuffer",
        "MFCreate2DMediaBuffer", "MFCreateDXGISurfaceBuffer", "MFCreateDXGIDeviceManager",
        "MFTEnumEx", "MFTEnum", "MFCreateAsyncResult", "MFCreateEventQueue",
        "MFGetStrideForBitmapInfoHeader", "MFCalculateImageSize",
        "MFLockPlatform", "MFUnlockPlatform", "MFCreateMediaBufferWrapper",
        "MFAllocateWorkQueue", "MFUnlockWorkQueue",
    ],
    "mf.dll": [
        "MFCreateMediaSession", "MFCreateSourceResolver", "MFCreateTopology",
        "MFCreateTopologyNode", "MFCreateAudioRendererActivate", "MFCreateVideoRendererActivate",
        "MFGetService", "MFEnumDeviceSources", "MFCreatePresentationClock",
        "MFCreateSystemTimeSource", "MFCreateTranscodeProfile", "MFCreateTranscodeTopology",
    ],
    "mfreadwrite.dll": [
        "MFCreateSourceReaderFromURL", "MFCreateSourceReaderFromByteStream",
        "MFCreateSourceReaderFromMediaSource", "MFCreateSinkWriterFromURL",
        "MFCreateSinkWriterFromMediaSink",
    ],
}
EXPORT, IMPORT, TLS, BOUND_IMPORT, DELAY_IMPORT, CLR = 0, 1, 9, 11, 13, 14
CODE = 0x20000020  # IMAGE_SCN_CNT_CODE | IMAGE_SCN_MEM_EXECUTE
WRITE = 0x80000000
EXECUTE = 0x20000000
SUBSYSTEMS = {"windows": 2, "console": 3, "native": 1}  # IMAGE_SUBSYSTEM_*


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


def library(dll):
    return dll.rpartition(".")[0] + ".lib"  # Of a .dll or .drv.


def check_reference(cache, dll, exports):
    path = cache / "engine-amd64/client-amd64" / REFERENCES[dll]
    actual = {symbol.name: symbol.ordinal for symbol in Image(path).exports() if symbol.name}
    for public, ordinal in exports.items():
        found = actual.get(public.encode())
        check(found == ordinal, f"{dll}!{public}: ordinal {ordinal}, but {path} has {found}")


class Builder:
    def __init__(self, work, subsystem="windows"):
        self.work = work
        self.subsystem = subsystem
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
        stem = output.replace(".", "_").replace("-", "_")
        (self.work / f"{stem}.def").write_text(
            "\n".join([f"LIBRARY {dll}", "EXPORTS", *exports]) + "\n", "ascii")
        self.run(MINGW + "dlltool", "-m", "i386:x86-64", "--temp-prefix", stem,
                 "-D", dll, "-d", f"{stem}.def", option, output)

    def link(self, output, *args):
        # The explicit /implib keeps lld-link from writing over a published library.
        self.run("lld-link", "/nologo", "/dll", "/noentry", "/nodefaultlib", "/machine:x64",
                 f"/subsystem:{self.subsystem}", "/timestamp:0", "/dynamicbase", "/fixed:no", "/nxcompat",
                 f"/out:{output}", "/implib:unused.lib", *args)
        return Image(self.work / output)

    def facade(self, dll, exports, private=(), base=None, unnamed=None):
        """Build one facade and return its filenames, relative to work.

        The import library omits the private exports, and is not built if there are no others.
        unnamed is {ordinal: public name}: further ordinals, without names, for named exports.
        The import library does not have them either.
        """
        unnamed = unnamed or {}
        lib_file = library(dll)
        stem = lib_file.removesuffix(".lib").replace("-", "_").replace(".", "_")
        forwards = {public: f"{CANONICAL.removesuffix('.dll')}.{PREFIX}{public}" for public in exports}
        # dlltool needs a name for each line, but NONAME keeps it out of the image.
        labels = {ordinal: f"RbtOrdinal{ordinal}" for ordinal in unnamed}
        check(not exports.keys() & set(labels.values()), f"{dll}: an export uses a reserved RbtOrdinal name")
        self.dlltool(dll, f"{stem}_exports.o", "--output-exp",
                     [f"{public} = {forwards[public]} @ {ordinal}"
                      for public, ordinal in exports.items()]
                     + [f"{labels[ordinal]} = {forwards[public]} @ {ordinal} NONAME"
                        for ordinal, public in unnamed.items()])
        # Forwarders alone create no load-time dependency. One DATA import, which has no thunk,
        # makes the facade hold a reference to the canonical DLL.
        anchor = PREFIX + next(iter(exports))
        self.dlltool(CANONICAL, f"{stem}_anchor.lib", "-l", [f"{anchor} DATA"])
        image = self.link(dll, *([] if base is None else [f"/base:{base:#x}"]),
                          f"/include:__imp_{anchor}", f"{stem}_exports.o", f"{stem}_anchor.lib")

        check(base is None or image.pe.OPTIONAL_HEADER.ImageBase == base, f"{dll}: wrong image base")
        check(image.pe.OPTIONAL_HEADER.Subsystem == SUBSYSTEMS[self.subsystem], f"{dll}: wrong subsystem")
        check(not image.pe.OPTIONAL_HEADER.AddressOfEntryPoint and not image.has(TLS)
              and not image.has(CLR), f"{dll} has an entry point")
        check(not any(s.Characteristics & (CODE | WRITE) for s in image.pe.sections),
              f"{dll} contains code or writable storage")
        imports = image.imports()
        check(imports == [(CANONICAL, anchor)] and not image.has(BOUND_IMPORT)
              and not image.has(DELAY_IMPORT), f"{dll}: wrong imports: {imports}")
        # The loader binary-searches names, so their order matters too.
        actual = [(s.name, s.ordinal, s.forwarder) for s in image.exports()]
        expected = [(public.encode(), exports[public], forwards[public].encode())
                    for public in sorted(exports)]
        # pefile lists the unnamed ordinals last, in order.
        expected += [(None, ordinal, forwards[unnamed[ordinal]].encode()) for ordinal in sorted(unnamed)]
        check(actual == expected, f"{dll}: wrong export table: {actual}")
        check(image.pe.DIRECTORY_ENTRY_EXPORT.name == dll.encode(), f"{dll}: wrong internal name")
        self.clear_timestamp(dll, image.pe)

        linkable = [public for public in exports if public not in private]
        if not linkable:
            return [dll]
        self.dlltool(dll, lib_file, "-l", linkable)
        client = self.link("client.dll", *(f"/include:__imp_{public}" for public in linkable),
                           "empty.o", lib_file)
        imports = sorted(client.imports(), key=str)
        check(imports == [(dll, public) for public in sorted(linkable)],
              f"{lib_file}: wrong imports: {imports}")
        return [dll, lib_file]

    def hybrid_facade(self, dll, routes, *, anchors=None, private=(), base=None, unnamed=None):
        """Build one code-free multi-target (hybrid / api-ms-win-*) facade and return its filenames.

        routes: {public_name: (ordinal, target_dll, target_symbol)}
        anchors: optional {target_dll: anchor_symbol} overriding automatic anchor selection.
        Emits one DATA anchor import per distinct target DLL.
        """
        check(routes, f"{dll}: no routes")
        unnamed = unnamed or {}
        anchors = dict(anchors or {})
        lib_file = library(dll)
        stem = lib_file.removesuffix(".lib").replace("-", "_").replace(".", "_")

        used_ordinals = set()
        forwards = {}
        target_symbols = {}
        for public, (ordinal, target_dll, target_sym) in routes.items():
            check(1 <= ordinal <= 0xFFFF and ordinal not in used_ordinals,
                  f"{dll}: invalid or duplicate ordinal {ordinal} for {public}")
            used_ordinals.add(ordinal)
            target_stem = target_dll.rpartition(".")[0]
            forwards[public] = f"{target_stem}.{target_sym}"
            target_symbols.setdefault(target_dll, []).append(target_sym)

        labels = {ordinal: f"RbtOrdinal{ordinal}" for ordinal in unnamed}
        check(not routes.keys() & set(labels.values()), f"{dll}: an export uses a reserved RbtOrdinal name")
        for ordinal in unnamed:
            check(1 <= ordinal <= 0xFFFF and ordinal not in used_ordinals,
                  f"{dll}: duplicate NONAME ordinal {ordinal}")
            used_ordinals.add(ordinal)

        exp_lines = [
            f"{public} = {forwards[public]} @ {ordinal}"
            for public, (ordinal, _, _) in sorted(routes.items())
        ] + [
            f"{labels[ordinal]} = {forwards[public]} @ {ordinal} NONAME"
            for ordinal, public in sorted(unnamed.items())
        ]
        self.dlltool(dll, f"{stem}_exports.o", "--output-exp", exp_lines)

        anchor_libs = []
        anchor_includes = []
        expected_imports = []
        for idx, target_dll in enumerate(sorted(target_symbols)):
            anchor = anchors.get(target_dll) or sorted(target_symbols[target_dll])[0]
            anchor_lib = f"{stem}_anchor_{idx}.lib"
            self.dlltool(target_dll, anchor_lib, "-l", [f"{anchor} DATA"])
            anchor_libs.append(anchor_lib)
            anchor_includes.append(f"/include:__imp_{anchor}")
            expected_imports.append((target_dll, anchor))

        image = self.link(dll, *([] if base is None else [f"/base:{base:#x}"]),
                          *anchor_includes, f"{stem}_exports.o", *anchor_libs)

        check(base is None or image.pe.OPTIONAL_HEADER.ImageBase == base, f"{dll}: wrong image base")
        check(image.pe.OPTIONAL_HEADER.Subsystem == SUBSYSTEMS[self.subsystem], f"{dll}: wrong subsystem")
        check(not image.pe.OPTIONAL_HEADER.AddressOfEntryPoint and not image.has(TLS)
              and not image.has(CLR), f"{dll} has an entry point")
        check(not any(s.Characteristics & (CODE | WRITE) for s in image.pe.sections),
              f"{dll} contains code or writable storage")
        check(image.pe.OPTIONAL_HEADER.DllCharacteristics & 0x140 == 0x140,
              f"{dll}: missing DYNAMIC_BASE or NX_COMPAT")
        imports = sorted(image.imports())
        check(imports == sorted(expected_imports) and not image.has(BOUND_IMPORT)
              and not image.has(DELAY_IMPORT), f"{dll}: wrong imports: {imports} vs {sorted(expected_imports)}")

        actual = [(s.name, s.ordinal, s.forwarder) for s in image.exports()]
        expected = [(public.encode(), routes[public][0], forwards[public].encode())
                    for public in sorted(routes)]
        expected += [(None, ordinal, forwards[unnamed[ordinal]].encode()) for ordinal in sorted(unnamed)]
        check(actual == expected, f"{dll}: wrong export table")
        check(image.pe.DIRECTORY_ENTRY_EXPORT.name == dll.encode(), f"{dll}: wrong internal name")
        self.clear_timestamp(dll, image.pe)

        linkable = sorted(public for public in routes if public not in private)
        if not linkable:
            return [dll]
        self.dlltool(dll, lib_file, "-l", linkable)
        sample = linkable if len(linkable) <= 32 else linkable[:16] + linkable[-16:]
        client = self.link("client.dll", *(f"/include:__imp_{public}" for public in sample),
                           "empty.o", lib_file)
        client_imports = sorted(client.imports(), key=str)
        check(client_imports == [(dll, public) for public in sorted(sample)],
              f"{lib_file}: wrong imports: {client_imports}")
        return [dll, lib_file]

    def clear_timestamp(self, dll, pe):
        """Zero the export directory's timestamp, which dlltool may take from the clock."""
        offset = pe.get_offset_from_rva(pe.OPTIONAL_HEADER.DATA_DIRECTORY[EXPORT].VirtualAddress)
        with open(self.work / dll, "r+b") as file:
            file.seek(offset + 4)
            file.write(bytes(4))
