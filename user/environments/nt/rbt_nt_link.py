"""Link provider fragments into one canonical OUT/rbt_nt.dll, then publish its facades; see link.sh.

A fragment is a directory. Tables are tab-separated without headers; lists have one item per line.
  exports.tsv  logical DLL, public name, COFF implementation, -, PRIVATE or NONAME, ordinal. Required.
               A NONAME row repeats a named row's first three fields, and gives that export one
               more ordinal, without a name. Import libraries do not have it.
  forwards.tsv optional: non-canonical pass-through forwarders for hybrid or api-ms-win-* facades:
               logical DLL, public name, target DLL, target symbol, ordinal.
  anchors.tsv  optional: logical DLL, target DLL, DATA anchor symbol for hybrid facades.
  sources.txt  absolute F# files. All fragments' files are compiled once, into one runtime.
  objects.txt  absolute COFF objects and static libraries.
  imports.txt  absolute import libraries of genuine system DLLs.
  private.txt  symbols that only rbt_nt.dll exports, under their own names.
  entry.txt    the provider's DllMain, under a unique name.
  disable.txt  its unique name for DisableThreadLibraryCalls, which Startup.fs then implements.
  bases.tsv    logical DLL, preferred base of its facade.
  opt-ref.txt  if present, in any fragment, the whole link discards unreferenced sections. For the
               vkd3d profile only. The contents are ignored.

OUT must not hold any file that this writes. exports.tsv is written last, so it marks a complete
OUT. A failure leaves the intermediate files, but no rbt_nt.dll: one that was linked and then
refused becomes rbt_nt.dll.rejected.
"""
import argparse
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import sys
import tempfile

import rbt_nt_publish as publish
from rbt_nt_publish import CANONICAL, MINGW, PREFIX

IDENT = r"[A-Za-z_][A-Za-z0-9_]*"
LOGICAL = r"[a-z][a-z0-9_-]*\.dll|winspool\.drv"
KEYWORDS = set("BASE CONSTANT DATA EXPORTS HEAPSIZE LIBRARY NAME NONAME PRIVATE STACKSIZE VERSION".split())
ENTRY = "RbtNtMain"
DEFAULT_BASE = 0x180000000
REJECTED = CANONICAL + ".rejected"
DYNAMIC_BASE, NX_COMPAT = 0x40, 0x100
MAX_ENTRIES = 62  # Startup.fs keeps one bit for each in an int64.


def check(ok, message):
    if not ok:
        sys.exit(f"link.py: {message}")


def parse_base(text, where):
    check(re.fullmatch(r"0x[0-9a-fA-F]{1,12}", text), f"{where}: not a hexadecimal base: {text!r}")
    base = int(text, 16)
    check(0 < base < 1 << 47 and base % 0x10000 == 0, f"{where}: base is not 64 KiB aligned user space: {text}")
    return base


def absolute(text, where):
    """Return an absolute path that is safe in a response file and a source list."""
    path = Path(text)
    check(path.is_absolute() and ".." not in path.parts and text.isprintable()
          and not set(text) & set('"\\'), f"{where}: unsafe or relative path {text!r}")
    return path


def read_lines(path, required=False):
    if not required and not os.path.lexists(path):
        return []
    try:
        lines = path.read_bytes().decode("utf-8").split("\n")
    except (OSError, UnicodeError) as error:
        sys.exit(f"link.py: {path}: {error}")
    if not lines[-1]:
        lines.pop()
    for number, line in enumerate(lines, 1):
        check(line.strip() and "\r" not in line, f"{path}:{number}: blank line or carriage return")
    return lines


def read_paths(path, suffixes):
    for number, line in enumerate(read_lines(path), 1):
        where = f"{path}:{number}"
        file = absolute(line, where)
        check(file.suffix.lower() in suffixes, f"{where}: expected {' or '.join(suffixes)}: {line}")
        check(file.is_file(), f"{where}: no such file: {line}")
        yield line


def read_names(path):
    for number, line in enumerate(read_lines(path), 1):
        check(re.fullmatch(IDENT, line), f"{path}:{number}: unsafe symbol {line!r}")
        yield line


def read_symbol(path):
    """Return the only symbol in the file, or None without a file."""
    if not os.path.lexists(path):
        return None
    names = list(read_names(path))
    check(len(names) == 1, f"{path}: expected exactly one symbol")
    return names[0]


class Inputs:
    """The validated union of all fragments, in their order."""

    def __init__(self, fragments):
        self.sources, self.objects, self.imports = {}, {}, {}  # Paths. Ordered sets.
        self.modules = {}  # {logical DLL: {public: ordinal}}
        self.forwards = {} # {logical DLL: {public: (ordinal, target_dll, target_symbol)}}
        self.anchors = {}  # {logical DLL: {target_dll: anchor_symbol}}
        self.hidden = {}   # {logical DLL: its PRIVATE publics}
        self.unnamed = {}  # {logical DLL: {NONAME ordinal: public}}
        self.aliases = []  # [(where, logical DLL, public, COFF symbol)] of the NONAME rows
        self.opt_ref = False
        self.exports = {}  # {canonical name: COFF symbol}
        self.entries = []  # [(DllMain, its DisableThreadLibraryCalls or None)]
        self.bases = {}
        private = {}
        for fragment in fragments:
            self.read_exports(fragment / "exports.tsv")
            self.read_forwards(fragment / "forwards.tsv")
            self.read_anchors(fragment / "anchors.tsv")
            self.sources.update(dict.fromkeys(read_paths(fragment / "sources.txt", (".fs",))))
            self.objects.update(dict.fromkeys(read_paths(fragment / "objects.txt", (".obj", ".o", ".lib", ".a"))))
            self.imports.update(dict.fromkeys(read_paths(fragment / "imports.txt", (".lib", ".a"))))
            for name in read_names(fragment / "private.txt"):
                check(name not in private, f"{fragment}: duplicate private export {name}")
                private[name] = name
            entry, disable = (read_symbol(fragment / name) for name in ("entry.txt", "disable.txt"))
            check(entry or not disable, f"{fragment}: disable.txt without entry.txt")
            if entry:
                self.entries.append((entry, disable))
            self.read_bases(fragment / "bases.tsv")
            marker = fragment / "opt-ref.txt"
            if os.path.lexists(marker):
                check(marker.is_file(), f"{marker}: not a file")
                self.opt_ref = True

        for where, dll, public, impl in self.aliases:
            check(public in self.modules.get(dll, {}), f"{where}: NONAME without a named export {dll}!{public}")
            named = self.exports[PREFIX + public]
            check(named == impl, f"{where}: {dll}!{public} is {named}, not {impl}")
        for name in private:
            check(name not in self.exports, f"private export {name} is also a facade's canonical name")
        self.exports.update(private)
        unknown = self.bases.keys() - set(self.all_facades())
        check(not unknown, f"bases for DLLs without exports: {', '.join(sorted(unknown))}")
        self.check_startup()

    def all_facades(self):
        return list(dict.fromkeys([*self.modules, *self.forwards]))

    def read_exports(self, path):
        lines = read_lines(path, required=True)
        check(lines, f"{path}: no exports")
        for number, line in enumerate(lines, 1):
            where = f"{path}:{number}"
            fields = line.split("\t")
            check(len(fields) == 5, f"{where}: expected five tab-separated fields")
            dll, public, impl, kind, ordinal = fields
            check(re.fullmatch(LOGICAL, dll), f"{where}: unsafe logical filename {dll!r}")
            check(re.fullmatch(IDENT, public) and public not in KEYWORDS, f"{where}: unsafe name {public!r}")
            check(re.fullmatch(IDENT, impl), f"{where}: unsafe implementation {impl!r}")
            check(kind in ("-", "PRIVATE", "NONAME"), f"{where}: expected -, PRIVATE or NONAME, not {kind!r}")
            check(re.fullmatch(r"[1-9][0-9]{0,4}", ordinal) and int(ordinal) <= 0xFFFF,
                  f"{where}: invalid ordinal {ordinal!r}")
            used = {*self.modules.get(dll, {}).values(), *self.unnamed.get(dll, ()),
                    *(ord_ for ord_, _, _ in self.forwards.get(dll, {}).values())}
            check(int(ordinal) not in used, f"{where}: duplicate ordinal {ordinal} in {dll}")
            if kind == "NONAME":  # Its named row may still follow.
                self.unnamed.setdefault(dll, {})[int(ordinal)] = public
                self.aliases.append((where, dll, public, impl))
                continue
            exports = self.modules.setdefault(dll, {})
            check(public not in exports and public not in self.forwards.get(dll, {}),
                  f"{where}: duplicate export {dll}!{public}")
            exports[public] = int(ordinal)
            if kind == "PRIVATE":
                self.hidden.setdefault(dll, set()).add(public)
            # Two DLLs may share a name only if they share its implementation.
            other = self.exports.setdefault(PREFIX + public, impl)
            check(other == impl, f"{where}: {PREFIX}{public} is already {other}, not {impl}")

    def read_forwards(self, path):
        for number, line in enumerate(read_lines(path), 1):
            where = f"{path}:{number}"
            fields = line.split("\t")
            check(len(fields) == 5, f"{where}: expected five tab-separated fields")
            dll, public, target_dll, target_sym, ordinal = fields
            check(re.fullmatch(LOGICAL, dll), f"{where}: unsafe logical filename {dll!r}")
            check(re.fullmatch(LOGICAL, target_dll) and target_dll != CANONICAL,
                  f"{where}: unsafe or canonical forward target {target_dll!r}")
            check(re.fullmatch(IDENT, public) and public not in KEYWORDS, f"{where}: unsafe name {public!r}")
            check(re.fullmatch(IDENT, target_sym), f"{where}: unsafe target symbol {target_sym!r}")
            check(re.fullmatch(r"[1-9][0-9]{0,4}", ordinal) and int(ordinal) <= 0xFFFF,
                  f"{where}: invalid ordinal {ordinal!r}")
            ord_int = int(ordinal)
            used = {*self.modules.get(dll, {}).values(), *self.unnamed.get(dll, ()),
                    *(o for o, _, _ in self.forwards.get(dll, {}).values())}
            check(ord_int not in used, f"{where}: duplicate ordinal {ordinal} in {dll}")
            check(public not in self.modules.get(dll, {}) and public not in self.forwards.get(dll, {}),
                  f"{where}: duplicate export {dll}!{public}")
            self.forwards.setdefault(dll, {})[public] = (ord_int, target_dll, target_sym)

    def read_anchors(self, path):
        for number, line in enumerate(read_lines(path), 1):
            where = f"{path}:{number}"
            fields = line.split("\t")
            check(len(fields) == 3, f"{where}: expected three tab-separated fields")
            dll, target_dll, symbol = fields
            check(re.fullmatch(LOGICAL, dll), f"{where}: unsafe logical filename {dll!r}")
            check(re.fullmatch(LOGICAL, target_dll), f"{where}: unsafe target DLL {target_dll!r}")
            check(re.fullmatch(IDENT, symbol), f"{where}: unsafe anchor symbol {symbol!r}")
            by_target = self.anchors.setdefault(dll, {})
            check(target_dll not in by_target or by_target[target_dll] == symbol,
                  f"{where}: conflicting anchor for {dll} -> {target_dll}")
            by_target[target_dll] = symbol

    def read_bases(self, path):
        for number, line in enumerate(read_lines(path), 1):
            where = f"{path}:{number}"
            fields = line.split("\t")
            check(len(fields) == 2, f"{where}: expected two tab-separated fields")
            check(fields[0] not in self.bases, f"{where}: duplicate base for {fields[0]}")
            self.bases[fields[0]] = parse_base(fields[1], where)

    def check_startup(self):
        check(len(self.entries) <= MAX_ENTRIES, f"more than {MAX_ENTRIES} entry points")
        disables = [disable for _, disable in self.entries if disable]
        names = [entry for entry, _ in self.entries] + disables
        check(len(names) == len(set(names)), "entry.txt and disable.txt symbols are not unique")
        check("DisableThreadLibraryCalls" not in names, "disable.txt must use a renamed symbol")
        exported = {*self.exports, *self.exports.values()}
        check(ENTRY not in exported | set(names), f"{ENTRY} is reserved")
        clash = exported & set(disables)
        check(not clash, f"disable.txt symbols are exported: {', '.join(sorted(clash))}")

    def facade_files(self):
        """Return every published facade filename."""
        files = []
        for dll in self.all_facades():
            files.append(dll)
            total = len(self.modules.get(dll, {})) + len(self.forwards.get(dll, {}))
            if len(self.hidden.get(dll, ())) < total:
                files.append(publish.library(dll))
        check(len(files) == len(set(files)), "two facades would share an import library")
        reserved = sorted(publish.RESERVED & set(files))
        check(not reserved, f"facades would use reserved names: {', '.join(reserved)}")
        return files

    def forwards_manifest(self):
        rows = []
        for dll, routes in self.forwards.items():
            for public, (ordinal, target_dll, target_sym) in sorted(routes.items()):
                rows.append(f"{dll}\t{public}\t{target_dll}\t{target_sym}\t{ordinal}\n")
        return "".join(rows)

    def manifest(self):
        rows = []
        for dll, exports in self.modules.items():
            hidden = self.hidden.get(dll, ())
            rows += [(dll, public, "PRIVATE" if public in hidden else "-", ordinal)
                     for public, ordinal in exports.items()]
            rows += [(dll, public, "NONAME", ordinal) for ordinal, public in self.unnamed.get(dll, {}).items()]
        return "".join(f"{dll}\t{public}\t{PREFIX}{public}\t{kind}\t{ordinal}\n"
                       for dll, public, kind, ordinal in rows)


STARTUP_HEAD = '''\
/// Generated by link.py. Do not edit.
/// Runs each provider's DllMain, under the loader lock, for the one image that they share.
module NtStartup

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read64")>]
let private ptrRead64 (addr: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write64")>]
let private ptrWrite64 (addr: int64) (value: int64) : unit = failwith "intrinsic"
'''

STARTUP_STATE = '''
// Startup uses only these zeroed image-local cells, never module data or the heap.

/// How many providers are attached. They are always the first ones.
[<CompilerIntrinsic("nativeCell:ntStartupAttached")>]
let private attachedCell () : int64 = failwith "intrinsic"

/// The bit of the provider whose process attach is running, or 0.
[<CompilerIntrinsic("nativeCell:ntStartupAttaching")>]
let private attachingCell () : int64 = failwith "intrinsic"

/// The bits of the providers that asked for no thread events.
[<CompilerIntrinsic("nativeCell:ntStartupMuted")>]
let private mutedCell () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("nativeCell:ntStartupImage")>]
let private imageCell () : int64 = failwith "intrinsic"
'''

STARTUP_DISABLE = '''
/// DisableThreadLibraryCalls for {entry} alone.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "{disable}")>]
let disable{index} (instance: int64) : int64 =
    if ptrRead64 (attachingCell ()) = {bit}L && instance = ptrRead64 (imageCell ()) then
        ptrWrite64 (mutedCell ()) (ptrRead64 (mutedCell ()) ||| {bit}L)
        1L
    else
        0L
'''

STARTUP_BODY = '''
let private threadEvent (index: int) (instance: int64) (reason: int64) (arg: int64) : unit =
    if (ptrRead64 (mutedCell ()) &&& (1L <<< index)) = 0L then
        let _result = call index instance reason arg
        ()

/// Detaches the attached providers, the last one first.
let private detach (instance: int64) (arg: int64) : unit =
    while ptrRead64 (attachedCell ()) > 0L do
        let index = ptrRead64 (attachedCell ()) - 1L
        ptrWrite64 (attachedCell ()) index
        let _result = call (int index) instance 0L arg
        ()

let private attach (instance: int64) (arg: int64) : int64 =
    if ptrRead64 (attachedCell ()) <> 0L then
        0L
    else
        ptrWrite64 (imageCell ()) instance
        ptrWrite64 (mutedCell ()) 0L
        let mutable ok = true
        while ok && ptrRead64 (attachedCell ()) < @COUNT@L do
            let index = int (ptrRead64 (attachedCell ()))
            ptrWrite64 (attachingCell ()) (1L <<< index)
            let result = call index instance 1L arg
            ptrWrite64 (attachingCell ()) 0L
            // A BOOL is only the low half of the register.
            if (result &&& 0xFFFFFFFFL) <> 0L then
                ptrWrite64 (attachedCell ()) (int64 index + 1L)
            else
                ok <- false
        if ok then
            1L
        else
            detach instance 0L
            0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "@ENTRY@")>]
let ntMain (instance: int64) (reason: int64) (arg: int64) : int64 =
    let event = reason &&& 0xFFFFFFFFL
    if event = 1L then
        attach instance arg
    else
        if event = 0L then
            detach instance arg
        elif event = 2L && ptrRead64 (attachedCell ()) = @COUNT@L then
            let mutable index = 0
            while index < @COUNT@ do
                threadEvent index instance event arg
                index <- index + 1
        elif event = 3L && ptrRead64 (attachedCell ()) = @COUNT@L then
            let mutable index = @COUNT@
            while index > 0 do
                index <- index - 1
                threadEvent index instance event arg
        1L
'''


def startup_source(entries):
    parts = [STARTUP_HEAD]
    for index, (entry, _) in enumerate(entries):
        parts.append(f'\n[<CompilerIntrinsic("win64:{entry}")>]\n'
                     f"let private fn{index} (instance: int64) (reason: int64) (arg: int64) : int64 = "
                     'failwith "intrinsic"\n')
    parts.append(STARTUP_STATE)
    for index, (entry, disable) in enumerate(entries):
        if disable:
            parts.append(STARTUP_DISABLE.format(entry=entry, disable=disable, index=index, bit=1 << index))
    parts.append("\nlet private call (index: int) (instance: int64) (reason: int64) (arg: int64) : int64 =\n")
    for index in range(len(entries)):
        parts.append(f"    {'elif' if index else 'if'} index = {index} then fn{index} instance reason arg\n")
    parts.append("    else 0L\n")
    parts.append(STARTUP_BODY.replace("@COUNT@", str(len(entries))).replace("@ENTRY@", ENTRY))
    return "".join(parts)


def external_symbols(path):
    """Return the external symbols that an AMD64 COFF object defines, and those that it needs."""
    data, defined, needed = path.read_bytes(), set(), set()
    try:
        machine, _, _, table, count = struct.unpack_from("<HHIII", data)
        check(machine == 0x8664, f"{path}: not an AMD64 COFF object")
        strings, index = table + 18 * count, 0
        while index < count:
            name, value, section, _, storage, aux = struct.unpack_from("<8sIhHBB", data, table + 18 * index)
            index += 1 + aux
            if storage != 2:  # IMAGE_SYM_CLASS_EXTERNAL
                continue
            if name[:4] == bytes(4):
                start = strings + int.from_bytes(name[4:], "little")
                name = data[start:data.index(b"\0", start)]
            (needed if section == 0 and value == 0 else defined).add(name.rstrip(b"\0").decode("utf-8"))
    except (struct.error, ValueError) as error:
        sys.exit(f"link.py: {path}: malformed COFF object: {error}")
    return defined, needed


def check_reuse(path, inputs, startup):
    """Refuse a prebuilt runtime whose startup is not for these fragments. The link cannot tell."""
    defined, needed = external_symbols(path)
    check((ENTRY in defined) == bool(inputs.entries),
          f"{path}: {'has no' if inputs.entries else 'has an unwanted'} {ENTRY}")
    for entry, disable in inputs.entries:
        check(needed & {entry, "__imp_" + entry}, f"{path}: its startup does not call {entry}")
        check(not disable or disable in defined, f"{path}: does not implement {disable}")
    # Only the source beside it shows the order of the calls.
    beside = path.parent / "Startup.fs"
    if startup and beside.is_file():
        check(beside.read_text("utf-8") == startup, f"{beside}: differs from the startup of these fragments")


def compiler():
    rbtc = os.environ.get("RBTC", "")
    if not rbtc:
        root = Path(__file__).resolve().parents[3]
        env = os.environ.copy()
        env.pop("PYTHONPATH", None)
        rbtc = subprocess.check_output(["tools/build/b", "path", "rbtc"], cwd=root, env=env, text=True).strip()
    check(rbtc.startswith("/") and os.path.isfile(rbtc), "RBTC must be the absolute path of the F# compiler")
    if rbtc.endswith(".dll"):
        check(shutil.which("dotnet"), "missing tool: dotnet")
        return ["dotnet", rbtc]
    check(os.access(rbtc, os.X_OK), f"RBTC is not executable: {rbtc}")
    return [rbtc]


def link_arguments(out, inputs, base, managed, subsystem):
    """Return the arguments of lld-link, in response file order."""
    args = [f"/out:{out / CANONICAL}", "/dll", "/machine:x64", f"/subsystem:{subsystem}", "/timestamp:0",
            "/dynamicbase", "/fixed:no", "/nxcompat", "/opt:ref" if inputs.opt_ref else "/opt:noref",
            "/nodefaultlib", "/noimplib",
            f"/base:{base:#x}", f"/entry:{ENTRY}" if inputs.entries else "/noentry"]
    if inputs.opt_ref:
        # /opt:ref would also fold identical functions, which must keep distinct addresses.
        args.append("/opt:noicf")
        # Otherwise lld-link may discard symbols that are only reached through an import alias.
        roots = [name for pair in inputs.entries for name in pair if name]
        args += [f"/include:{name}" for name in dict.fromkeys([*roots, *inputs.exports.values()])]
    args += [f"/export:{name}" if name == symbol else f"/export:{name}={symbol}"
             for name, symbol in inputs.exports.items()]
    if managed:
        args.append(str(managed))
    return args + list(dict.fromkeys([*inputs.objects, *inputs.imports]))


def verify(path, inputs, base, subsystem):
    image = publish.Image(path)
    header = image.pe.OPTIONAL_HEADER
    check(header.Subsystem == publish.SUBSYSTEMS[subsystem], f"{CANONICAL}: wrong subsystem")
    symbols = image.exports()
    names = [symbol.name.decode("ascii") if symbol.name else f"#{symbol.ordinal}" for symbol in symbols]
    wrong = sorted(set(names) ^ inputs.exports.keys())
    check(not wrong and len(names) == len(inputs.exports), f"{CANONICAL}: wrong exports: {', '.join(wrong)}")
    for name, symbol in zip(names, symbols):
        check(not symbol.forwarder and image.is_code(symbol.address), f"{CANONICAL}: {name} is not code")

    entry = header.AddressOfEntryPoint
    check(bool(entry) == bool(inputs.entries), f"{CANONICAL}: wrong entry point {entry:#x}")
    check(not entry or (image.is_code(entry) and entry not in {symbol.address for symbol in symbols}),
          f"{CANONICAL}: the entry point is exported or not code")
    check(not any(s.Characteristics & publish.EXECUTE and s.Characteristics & publish.WRITE for s in image.pe.sections),
          f"{CANONICAL}: a section is both writable and executable")
    check(not any(map(image.has, (publish.TLS, publish.CLR, publish.BOUND_IMPORT, publish.DELAY_IMPORT))),
          f"{CANONICAL}: has TLS, a CLR header, or bound or delayed imports")
    check(header.ImageBase == base and not image.pe.FILE_HEADER.TimeDateStamp
          and header.DllCharacteristics & DYNAMIC_BASE and header.DllCharacteristics & NX_COMPAT,
          f"{CANONICAL}: wrong base, timestamp or DLL characteristics")

    imported_pairs = image.imports()
    imported = {dll for dll, _ in imported_pairs}
    for dll, sym in imported_pairs:
        check(dll != CANONICAL, f"{CANONICAL}: imports itself")
        if dll in inputs.modules or dll in inputs.forwards:
            fwd_routes = inputs.forwards.get(dll, {})
            check(sym in fwd_routes and fwd_routes[sym][1] != CANONICAL,
                  f"{CANONICAL}: imports its own facade: {dll}!{sym}")
    return sorted(imported)


def write_new(path, data):
    try:
        with open(path, "xb") as file:
            file.write(data)
    except OSError as error:
        sys.exit(f"link.py: {error}")


def parse_args():
    parser = argparse.ArgumentParser(prog="link.sh", allow_abbrev=False)
    parser.add_argument("out", metavar="ABS_OUT")
    group = parser.add_mutually_exclusive_group()
    group.add_argument("--compact", metavar="0xBASE", help="certified stateless providers only: no heap or unwind data")
    group.add_argument("--base", metavar="0xBASE")
    parser.add_argument("--stateless", action="store_true", help="prove heap independence but retain unwind data")
    parser.add_argument("--subsystem", choices=publish.SUBSYSTEMS, default="windows")
    parser.add_argument("--reuse", metavar="ABS_MANAGED.obj", help="link this runtime instead of compiling one")
    parser.add_argument("fragments", metavar="ABS_FRAGMENT", nargs="+")
    return parser.parse_args()


def main():
    args = parse_args()
    out = absolute(args.out, "OUT")
    fragments = [absolute(fragment, "fragment") for fragment in args.fragments]
    check(len(fragments) == len(set(fragments)), "a fragment is listed twice")
    for fragment in fragments:
        check(fragment.is_dir(), f"not a fragment directory: {fragment}")
    compact = args.compact is not None
    text = args.compact if compact else args.base
    base = DEFAULT_BASE if text is None else parse_base(text, "--compact" if compact else "--base")

    inputs = Inputs(fragments)
    stateless = compact or args.stateless
    check(not (compact and args.stateless), "--compact already requires heap independence")
    check(not (stateless and args.reuse), "stateless profiles must compile their own heap-independent object")
    check(not (stateless and inputs.entries), "stateless projections forbid entry.txt")
    facades = inputs.facade_files()
    startup = startup_source(inputs.entries) if inputs.entries else None
    if startup:
        inputs.sources[str(out / "Startup.fs")] = None
    reuse = absolute(args.reuse, "--reuse") if args.reuse is not None else None
    if reuse:
        check(reuse.is_file(), f"no such file: {reuse}")
        check_reuse(reuse, inputs, startup)
    managed = out / "managed.obj" if inputs.sources or reuse else None
    rbtc = compiler() if managed and not reuse else None

    for tool in ("lld-link", MINGW + "dlltool", MINGW + "as"):
        check(shutil.which(tool), f"missing tool: {tool}")
    if managed and compact:
        objcopy = shutil.which("llvm-objcopy") or shutil.which(MINGW + "objcopy")
        check(objcopy, "missing tool: llvm-objcopy")

    if not os.path.lexists(out):
        check(out.parent.is_dir(), f"no such directory: {out.parent}")
        out.mkdir()
    check(out.is_dir(), f"not a directory: {out}")
    for name in ("exports.tsv", "forwards.tsv", "sources.txt", "Startup.fs", "managed.obj", "link.rsp",
                 CANONICAL, REJECTED, *facades):
        check(not os.path.lexists(out / name), f"{out / name} already exists; use a fresh OUT")

    with tempfile.TemporaryDirectory(prefix=".link.", dir=out) as directory:
        builder = publish.Builder(Path(directory), args.subsystem)
        if startup:
            write_new(out / "Startup.fs", startup.encode())
        write_new(out / "sources.txt", "".join(f"{source}\n" for source in inputs.sources).encode())
        if reuse:
            write_new(managed, reuse.read_bytes())
        elif managed:
            builder.run(*rbtc, "--shared", *(["--no-heap"] if stateless else []), "--target", "x86_64-windows",
                        "--define", "RBT_NT", "--emit-obj", "--sources-from", str(out / "sources.txt"),
                        "-o", str(managed))
            check(managed.is_file() and managed.stat().st_size, "the compiler wrote no managed.obj")
        if managed and compact:
            builder.run(objcopy, "--remove-section=.pdata", "--remove-section=.xdata", str(managed))

        arguments = link_arguments(out, inputs, base, managed, args.subsystem)
        write_new(out / "link.rsp", "".join(f'"{argument}"\n' for argument in arguments).encode())
        try:
            builder.run("lld-link", f"@{out / 'link.rsp'}")
            imported = verify(out / CANONICAL, inputs, base, args.subsystem)
            built = []
            for dll in inputs.all_facades():
                if dll in inputs.forwards:
                    routes = {pub: (ord_, CANONICAL, PREFIX + pub)
                              for pub, ord_ in inputs.modules.get(dll, {}).items()}
                    routes.update(inputs.forwards[dll])
                    built.extend(builder.hybrid_facade(
                        dll, routes,
                        anchors=inputs.anchors.get(dll),
                        private=inputs.hidden.get(dll, ()),
                        base=inputs.bases.get(dll),
                        unnamed=inputs.unnamed.get(dll),
                    ))
                else:
                    built.extend(builder.facade(
                        dll, inputs.modules[dll], inputs.hidden.get(dll, ()),
                        inputs.bases.get(dll), inputs.unnamed.get(dll),
                    ))
            check(sorted(built) == sorted(facades), f"unexpected facades: {built}")
            for name in built:
                os.link(builder.work / name, out / name)  # Unlike a rename, never replaces a file.
            if inputs.forwards:
                write_new(out / "forwards.tsv", inputs.forwards_manifest().encode())
            write_new(out / "exports.tsv", inputs.manifest().encode())
        except BaseException:
            if os.path.lexists(out / CANONICAL):
                os.rename(out / CANONICAL, out / REJECTED)
            raise

    print(f"{out / CANONICAL}: base {base:#x}, {len(inputs.exports)} exports, {len(inputs.entries)} entry points, "
          f"{len(inputs.all_facades())} facades, imports {', '.join(imported) or 'nothing'}")


if __name__ == "__main__":
    main()
