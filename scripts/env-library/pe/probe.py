#!/usr/bin/env python3
"""Generate the Win64 static-import and runtime-loading probes for the rbtx DLLs.

usage: probe.py EXPORTS.tsv        writes ./static.s and ./dynamic.s

The TSV is headerless: ELFstem, PEstem, public name, canonical impl, arity.
Assemble with x86_64-w64-mingw32-as and link with
lld-link /entry:start /subsystem:console /nodefaultlib.

The two programs must run concurrently in one Wine prefix; they rendezvous on two
named events. Exit code 0 is success. Any other code N is the failed check that is
described beside the label fail_N in the generated assembly. No check uses 124, which
timeout(1) returns for a hung probe.
"""
import sys
from itertools import combinations
from pathlib import Path
from typing import NamedTuple

BASE, WINDOW, DRAW = STEMS = ("rbtx_base", "rbtx_window", "rbtx_draw")
KINDS = {BASE: 1, WINDOW: 2, DRAW: 3}
CANONICAL = "rbtx_nt.dll"
ROOT = CANONICAL.removesuffix(".dll")  # as a stem, so its own reference lives in h_rbtx_nt

ARG_REGS = ("rcx", "rdx", "r8", "r9")
JUMP_UNLESS = {"==": "jne", "!=": "je", ">": "jle"}
MAX_EXIT_CODE = 240
TIMEOUT_EXIT_CODE = 124  # reserved for timeout(1)

FROM_ADDRESS_UNCHANGED_REFCOUNT = 6
WAIT_MS = 15000

STATIC_TINT = 0x11223344
DYNAMIC_TINT = 0xA1B2C3D4
ROOTED_TINT = 0x0F1E2D3C
REPAINT = 0x55667788
MAX_TINT = 0xFFFFFFFF

# The first surface is 3x2 pixels: three qwords, with a guard qword on either side.
WIDTH, HEIGHT = 3, 2
PIXEL_BYTES = WIDTH * HEIGHT * 4
PIXEL_QWORDS = PIXEL_BYTES // 8
GUARD = 0x5AC35AC35AC35AC3

CHURN_CYCLES = 800_000  # enough managed Surface records to exceed 16 MiB
MEMCMP_INVALID = -256
MAX_ADDRESS = 0x7FFFFFFFFFFFFFFF  # adding a count of 2 overflows a signed qword


class Export(NamedTuple):
    stem: str
    public: str
    impl: str
    arity: int

    @property
    def symbol(self):
        """Link name; rbtx_kind is in every DLL, so it is qualified by the stem."""
        return f"{self.stem}_kind" if self.public == "rbtx_kind" else self.public


def read_exports(path):
    """Return {stem: exports sorted by public name}, so ordinal = index + 1."""
    exports = {stem: [] for stem in STEMS}
    for line in Path(path).read_text(encoding="ascii").splitlines():
        if line:
            _elf, stem, public, impl, arity = line.split("\t")
            exports[stem].append(Export(stem, public, impl, int(arity)))
    return {stem: sorted(rows, key=lambda e: e.public) for stem, rows in exports.items()}


class Program:
    """Assembly under construction.

    An operand is an int (immediate), "&label" (address) or "label" (qword in memory).
    All state lives in memory, so nothing depends on a register surviving a call.
    """

    def __init__(self, name, exports):
        self.name = name
        self.static = name == "static"
        self.exports = exports
        self.arity = {e.symbol: e.arity for rows in exports.values() for e in rows}
        self.code, self.failures = [], {}
        self.strings, self.slots = {}, {}

    # Instructions

    def emit(self, text):
        self.code.append(f"    {text}")

    def section(self, title):
        self.code += ["", f"# {title}"]

    def load(self, reg, operand):
        if isinstance(operand, int):
            fits_imm32 = -(1 << 31) <= operand < 1 << 31
            self.emit(f"{'mov' if fits_imm32 else 'movabs'} {reg}, {operand:#x}")
        elif operand.startswith("&"):
            self.emit(f"lea {reg}, [rip + {operand[1:]}]")
        else:
            self.emit(f"mov {reg}, qword ptr [rip + {operand}]")

    def save(self, slot, source="rax"):
        self.slots[slot] = True
        self.emit(f"mov qword ptr [rip + {slot}], {source}")

    def string(self, text):
        return "&" + self.strings.setdefault(text, f"str_{len(self.strings)}")

    # Calls: IAT entries and saved pointers are both called through memory.

    def call(self, target, *args):
        assert len(args) <= len(ARG_REGS), "stack arguments are not supported"
        for reg, operand in zip(ARG_REGS, args):
            self.load(reg, operand)
        self.emit(f"call qword ptr [rip + {target}]")

    def api(self, name, *args):
        self.call(f"__imp_{name}", *args)

    def lib(self, symbol, *args):
        if self.arity.get(symbol) != len(args):
            sys.exit(f"{symbol}: probe passes {len(args)} args, TSV says {self.arity.get(symbol)}")
        self.call(f"__imp_{symbol}" if self.static else f"p_{symbol}", *args)

    # Checks: rax survives them, so several can follow one call.

    def failure(self, what):
        code = len(self.failures) + 1
        if code >= TIMEOUT_EXIT_CODE:
            code += 1
        if code > MAX_EXIT_CODE:
            sys.exit(f"{self.name}: checks need exit codes above {MAX_EXIT_CODE}")
        self.failures[code] = what
        return code

    def expect(self, what, op, value, reg="rax", code=None):
        code = code or self.failure(what)
        if isinstance(value, int) and reg == "rax":
            self.load("r10", value)
            self.emit("cmp rax, r10")
        elif isinstance(value, int):
            self.emit(f"cmp {reg}, {value:#x}")
        else:
            self.emit(f"cmp {reg}, qword ptr [rip + {value}]")
        self.emit(f"{JUMP_UNLESS[op]} fail_{code}  # {what}")

    def expect_true(self, what):
        """A Win32 BOOL is only 32 bits wide."""
        self.expect(what, "!=", 0, reg="eax")

    def expect_canvas(self, what, tint=None):
        """Compare the guards and pixels directly; tint None means never painted."""
        pixels = GUARD if tint is None else tint << 32 | tint
        code = self.failure(what)
        for i, value in enumerate([GUARD, *[pixels] * PIXEL_QWORDS, GUARD]):
            self.load("rax", f"canvas + {8 * i}")
            self.expect(what, "==", value, code=code)

    # Output

    def render(self):
        lines = [
            f"# Generated by probe.py: {self.name} client. Exit code N is explained at fail_N.",
            ".intel_syntax noprefix",
            ".text",
            ".globl start",
            ".seh_proc start",
            "start:",
            "    sub rsp, 40  # 32-byte shadow space, plus 8 to realign the stack to 16",
            "    .seh_stackalloc 40",
            "    .seh_endprologue",
            *self.code,
            "",
            "    xor ecx, ecx",
            "exit:",
            "    call qword ptr [rip + __imp_ExitProcess]",
            "    int3",
            "",
        ]
        for code, what in self.failures.items():
            lines += [f"fail_{code}:  # {what}", f"    mov ecx, {code}", "    jmp exit"]
        lines += [".seh_endproc", "", '.section .rdata,"dr"']
        lines += [f'{label}: .asciz "{text}"' for text, label in self.strings.items()]
        lines += ["", ".data", ".balign 8"]
        lines += [f"{slot}: .quad 0" for slot in self.slots]
        lines += [
            f"canvas: .quad {GUARD:#x}",
            "pixels: .quad " + ", ".join([f"{GUARD:#x}"] * PIXEL_QWORDS),
            f"    .quad {GUARD:#x}",
        ]
        return "\n".join(lines) + "\n"


# Loader checks

def load_library(p, stem):
    dll = p.string(f"{stem}.dll")
    p.api("LoadLibraryA", dll)
    p.expect(f"LoadLibraryA({stem}.dll) is non-null", "!=", 0)
    p.save(f"h_{stem}")
    expect_loaded(p, stem, "after LoadLibraryA")


def expect_loaded(p, stem, when):
    p.api("GetModuleHandleA", p.string(f"{stem}.dll"))
    p.expect(f"{stem}.dll is loaded at the same handle {when}", "==", f"h_{stem}")


def expect_unloaded(p, stem, when):
    p.api("GetModuleHandleA", p.string(f"{stem}.dll"))
    p.expect(f"{stem}.dll is gone {when}", "==", 0)


def free_library(p, stem):
    p.api("FreeLibrary", f"h_{stem}")
    p.expect_true(f"FreeLibrary({stem}.dll) succeeds")


def close_facades(p, when):
    """Free every public DLL, then check that all of them are gone."""
    for stem in STEMS:
        free_library(p, stem)
    for stem in STEMS:
        expect_unloaded(p, stem, when)


def resolve(p, stem, ordinals=True):
    """Look every export up by name, leaving the pointer in p_<symbol>.

    The ordinal lookups must agree; skipping them saves one exit code per export.
    """
    for ordinal, e in enumerate(p.exports[stem], 1):
        p.api("GetProcAddress", f"h_{stem}", p.string(e.public))
        p.expect(f"{stem}!{e.public} resolves by name", "!=", 0)
        p.save(f"p_{e.symbol}")
        if p.static:
            p.expect(f"IAT entry {e.symbol} equals GetProcAddress", "==", f"__imp_{e.symbol}")
        if ordinals:
            p.api("GetProcAddress", f"h_{stem}", ordinal)
            p.expect(f"{stem} ordinal {ordinal} is {e.public}", "==", f"p_{e.symbol}")


def check_owner(p, stem):
    """Every public pointer must be the canonical export itself, inside rbtx_nt.dll."""
    for e in p.exports[stem]:
        p.api("GetProcAddress", "h_canonical", p.string(e.impl))
        p.expect(f"{stem}!{e.public} is {CANONICAL}!{e.impl}", "==", f"p_{e.symbol}")
        p.load("rax", 0)
        p.save("owner")
        p.api("GetModuleHandleExA", FROM_ADDRESS_UNCHANGED_REFCOUNT, f"p_{e.symbol}", "&owner")
        p.expect_true(f"GetModuleHandleExA finds the owner of {e.symbol}")
        p.load("rax", "owner")
        p.expect(f"{e.symbol} is owned by {CANONICAL}", "==", "h_canonical")


def check_missing(p, stem):
    own = {e.public for e in p.exports[stem]}
    foreign = next(e.public for rows in p.exports.values() for e in rows if e.public not in own)
    beyond = len(own) + 1
    for what, key in [
        ("absent name", p.string("rbtx_no_such_export")),
        (f"out-of-range ordinal {beyond}", beyond),
        (f"other DLL's name {foreign}", p.string(foreign)),
    ]:
        p.api("GetProcAddress", f"h_{stem}", key)
        p.expect(f"{stem} rejects {what}", "==", 0)


def check_loading(p):
    p.section("Load the public DLLs and resolve every export")
    for stem in STEMS:
        load_library(p, stem)
    for a, b in combinations(STEMS, 2):
        p.load("rax", f"h_{a}")
        p.expect(f"{a} and {b} have distinct handles", "!=", f"h_{b}")
    for stem in STEMS:
        resolve(p, stem)

    p.section("Trace every pointer to the canonical DLL")
    # Looked up only now: a loader may defer a forwarder's target to first resolution.
    p.api("GetModuleHandleA", p.string(CANONICAL))
    p.expect(f"{CANONICAL} is loaded", "!=", 0)
    p.save("h_canonical")
    for stem in STEMS:
        check_owner(p, stem)

    p.section("Lookups that must fail")
    for stem in STEMS:
        check_missing(p, stem)


# Library behaviour

def check_kinds(p, when):
    for stem, kind in KINDS.items():
        p.lib(f"{stem}_kind", 0)
        p.expect(f"{stem} rbtx_kind is {kind} {when}", "==", kind)


def check_memcmp(p):
    p.section("rbtx_memcmp")
    low, high = p.string("same\\001"), p.string("same\\377")
    for what, a, b, size, result in [
        ("equal bytes", low, low, 5, 0),
        ("difference past the length", low, high, 4, 0),
        ("zero length", low, high, 0, 0),
        ("0x01 against 0xff", low, high, 5, 0x01 - 0xFF),
        ("0xff against 0x01", high, low, 5, 0xFF - 0x01),
        ("null left, zero length", 0, low, 0, 0),
        ("null right, zero length", low, 0, 0, 0),
        ("null left", 0, low, 1, MEMCMP_INVALID),
        ("null right", low, 0, 1, MEMCMP_INVALID),
        ("negative length", low, low, -1, MEMCMP_INVALID),
        ("overflowing left range", MAX_ADDRESS, low, 2, MEMCMP_INVALID),
        ("overflowing right range", low, MAX_ADDRESS, 2, MEMCMP_INVALID),
    ]:
        p.lib("rbtx_memcmp", a, b, size)
        p.expect(f"memcmp of {what} is {result}", "==", result)


def expect_tint(p, surface, tint, when):
    p.lib("rbtx_tint", surface)
    p.expect(f"tint of {surface} is {tint:#x} {when}", "==", tint)


def paint(p, surface, tint, result, what, pixels="&pixels", capacity=PIXEL_BYTES):
    p.lib("rbtx_paint", surface, tint, pixels, capacity)
    p.expect(f"paint {what} returns {result:#x}", "==", result)


def destroy(p, surface, result, what):
    p.lib("rbtx_destroy", surface)
    p.expect(f"destroy {what} returns {result}", "==", result)


def create_first(p, tint, where="in this process"):
    p.lib("rbtx_create", WIDTH, HEIGHT, tint)
    p.expect(f"first surface {where} has ID 1", "==", 1)
    p.save("first")
    expect_tint(p, "first", tint, "after create")


def create_another(p, name, width, height, tint, others):
    p.lib("rbtx_create", width, height, tint)
    p.expect(f"create {name} returns a positive ID", ">", 0)
    p.save(name)
    for other in others:
        p.expect(f"{name} ID differs from {other}", "!=", other)
    expect_tint(p, name, tint, "after create")


def check_surfaces(p, tint):
    """Exercise the surface API; `first` stays live and ends with its original tint."""
    p.section("Invalid surfaces")
    for what, args in [
        ("zero width", (0, 1, 0)),
        ("width 4097", (4097, 1, 0)),
        ("zero height", (1, 0, 0)),
        ("height 4097", (1, 4097, 0)),
        ("tint -1", (1, 1, -1)),
        ("tint 2^32", (1, 1, MAX_TINT + 1)),
    ]:
        p.lib("rbtx_create", *args)
        p.expect(f"create rejects {what}", "==", 0)

    p.section("Two live surfaces, and paints that must change nothing")
    create_another(p, "second", 4096, 1, MAX_TINT, ["first"])
    paint(p, "first", REPAINT, -1, "to null pixels", pixels=0)
    paint(p, "first", REPAINT, -1, "one byte short", capacity=PIXEL_BYTES - 1)
    paint(p, "first", REPAINT, -1, "with negative capacity", capacity=-1)
    paint(p, "first", -1, -1, "with tint -1")
    paint(p, "first", MAX_TINT + 1, -1, "with tint 2^32")
    paint(p, 0, REPAINT, -1, "of ID 0")
    paint(p, "second", REPAINT, -1, "of the larger surface into a short buffer")
    p.expect_canvas("rejected paints leave the buffer untouched")
    expect_tint(p, "first", tint, "after rejected paints")
    expect_tint(p, "second", MAX_TINT, "after rejected paints")

    p.section("Successful paints")
    paint(p, "first", REPAINT, tint, "into an exact buffer")
    p.expect_canvas("exact paint fills the pixels and keeps the guards", REPAINT)
    expect_tint(p, "first", REPAINT, "after paint")
    expect_tint(p, "second", MAX_TINT, "after painting first")
    # This capacity covers the trailing guard, which must still survive.
    paint(p, "first", tint, REPAINT, "into a larger buffer", capacity=PIXEL_BYTES + 8)
    p.expect_canvas("paint writes only width * height pixels", tint)

    p.section("A stale ID stays dead after its slot is reused")
    destroy(p, "second", 1, "second")
    create_another(p, "third", WIDTH, HEIGHT, 0, ["first", "second"])
    expect_tint(p, "second", -1, "once stale")
    paint(p, "second", REPAINT, -1, "of a stale ID")
    destroy(p, "second", 0, "a stale ID")
    p.expect_canvas("stale paint leaves the buffer untouched", tint)
    expect_tint(p, "third", 0, "after stale calls")
    paint(p, "third", REPAINT, 0, "of third")
    p.expect_canvas("third surface paints", REPAINT)
    destroy(p, "third", 1, "third")
    expect_tint(p, "first", tint, "after the others are destroyed")


def churn_surfaces(p, tint):
    """Create and destroy surfaces in a native loop while `first` stays live."""
    p.section(f"{CHURN_CYCLES} create/destroy cycles with first retained")
    p.load("rax", CHURN_CYCLES)
    p.save("churn_left")
    p.code.append("churn_loop:")
    p.lib("rbtx_create", 1, 1, 0)
    p.expect("every churn create returns a positive ID", ">", 0)
    p.save("churned")
    destroy(p, "churned", 1, "every churned surface")
    p.emit("dec qword ptr [rip + churn_left]")
    p.emit("jnz churn_loop")
    expect_tint(p, "first", tint, "after churn")


# Rendezvous

def open_events(p):
    p.section("Named manual-reset events; whichever process is first creates them")
    for event in ("static_ready", "dynamic_ready"):
        p.api("CreateEventA", 0, 1, 0, p.string(f"rbtx_probe_{event}"))
        p.expect(f"CreateEventA({event}) succeeds", "!=", 0)
        p.save(event)


def signal(p, event):
    p.api("SetEvent", event)
    p.expect_true(f"SetEvent({event}) succeeds")


def wait(p, event):
    p.api("WaitForSingleObject", event, WAIT_MS)
    p.expect(f"{event} is signalled within {WAIT_MS} ms", "==", 0, reg="eax")


def close_events(p):
    p.section("Close the events")
    for event in ("static_ready", "dynamic_ready"):
        p.api("CloseHandle", event)
        p.expect_true(f"CloseHandle({event}) succeeds")


# Process-lifetime root

def open_rooted_facades(p, when):
    """Load and re-resolve every public DLL while the application holds the root."""
    for stem in STEMS:
        load_library(p, stem)
    for stem in STEMS:
        resolve(p, stem, ordinals=False)
    expect_loaded(p, ROOT, when)


def check_rooted_lifetime(p):
    """An application reference to the canonical DLL must keep its state alive while
    no public DLL is loaded. Requires the canonical DLL to be unloaded on entry.
    """
    p.section("Root the canonical DLL explicitly, then open the public DLLs")
    load_library(p, ROOT)
    open_rooted_facades(p, "under the first public DLLs")
    create_first(p, DYNAMIC_TINT, "in the rooted canonical DLL")
    paint(p, "first", ROOTED_TINT, DYNAMIC_TINT, "under the root")
    p.expect_canvas("paint under the root fills the pixels", ROOTED_TINT)
    expect_tint(p, "first", ROOTED_TINT, "after paint under the root")

    p.section("Close every public DLL; only the root remains")
    close_facades(p, "while the root is held")
    expect_loaded(p, ROOT, "with no public DLL loaded")

    p.section("Reopen them; the surface must have survived")
    open_rooted_facades(p, "under the reopened public DLLs")
    check_kinds(p, "after reopening under the root")
    expect_tint(p, "first", ROOTED_TINT, "after reopening under the root")
    paint(p, "first", REPAINT, ROOTED_TINT, "after reopening under the root")
    p.expect_canvas("paint after reopening fills the pixels", REPAINT)
    expect_tint(p, "first", REPAINT, "after the reopened paint")
    destroy(p, "first", 1, "first under the root")

    p.section("Close them again, then drop the root")
    close_facades(p, "after the reopened public DLLs are freed")
    expect_loaded(p, ROOT, "until the root is freed")
    free_library(p, ROOT)
    expect_unloaded(p, ROOT, "after the root is freed")


# The two programs

def static_program(exports):
    p = Program("static", exports)
    check_loading(p)
    open_events(p)
    check_kinds(p, "through the IAT")
    check_memcmp(p)

    p.section("Hold ID 1 while the dynamic process creates its own ID 1")
    create_first(p, STATIC_TINT)
    signal(p, "static_ready")
    wait(p, "dynamic_ready")
    expect_tint(p, "first", STATIC_TINT, "after the other process made its ID 1")
    check_surfaces(p, STATIC_TINT)
    churn_surfaces(p, STATIC_TINT)

    p.section("Drop the explicit references; the IAT keeps the DLLs loaded")
    for stem in STEMS:
        free_library(p, stem)
        expect_loaded(p, stem, "after FreeLibrary")
    check_kinds(p, "after FreeLibrary")
    paint(p, "first", REPAINT, STATIC_TINT, "after FreeLibrary")
    p.expect_canvas("paint after FreeLibrary fills the pixels", REPAINT)
    expect_tint(p, "first", REPAINT, "after FreeLibrary")
    destroy(p, "first", 1, "first")
    close_events(p)
    return p


def dynamic_program(exports):
    p = Program("dynamic", exports)
    check_loading(p)
    open_events(p)
    check_kinds(p, "through resolved pointers")
    check_memcmp(p)

    p.section("Create this process's ID 1 while the static process holds its own")
    wait(p, "static_ready")
    create_first(p, DYNAMIC_TINT)
    signal(p, "dynamic_ready")
    check_surfaces(p, DYNAMIC_TINT)

    p.section("Unload the window DLL while its surface is live")
    free_library(p, WINDOW)
    expect_unloaded(p, WINDOW, "after FreeLibrary")
    for stem in (BASE, DRAW):
        expect_loaded(p, stem, "without the window DLL")
    paint(p, "first", REPAINT, DYNAMIC_TINT, "without the window DLL")
    p.expect_canvas("paint without the window DLL fills the pixels", REPAINT)

    p.section("Reload it; the surface state must have been retained")
    load_library(p, WINDOW)
    resolve(p, WINDOW)
    check_owner(p, WINDOW)
    expect_tint(p, "first", REPAINT, "after the window DLL is reloaded")
    destroy(p, "first", 1, "first")

    p.section("Release everything; without a root the canonical DLL must go too")
    close_facades(p, "after the last FreeLibrary")
    expect_unloaded(p, ROOT, "after the last public DLL unloads")

    check_rooted_lifetime(p)
    close_events(p)
    return p


def main():
    if len(sys.argv) != 2:
        sys.exit("usage: probe.py EXPORTS.tsv")
    exports = read_exports(sys.argv[1])
    programs = [static_program(exports), dynamic_program(exports)]
    for program in programs:
        Path(f"{program.name}.s").write_text(program.render(), encoding="ascii")


if __name__ == "__main__":
    main()
