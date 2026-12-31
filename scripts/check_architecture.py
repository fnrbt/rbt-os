#!/usr/bin/env python3
"""Heuristic OS architecture ratchet & Core Memory Model enforcer.

Modes:
  --base BASE --work WORK FILE...   Compare explicit paths in two source trees.
  --report ROOT FILE...             Inventory all candidates in explicit files.
  --enforce-memory-model ROOT [FILE...]
      Enforce the RBT-OS Core Process, Heap & Off-Heap Memory Model
      (os/ARCHITECTURE.md):
        1. manual-buf-free: 0 manual bufRelease/bufCancelGrant/pageFreeK in
           USB/Bluetooth showcase drivers (allowlist for untouched legacy files).
        2. forbidden-noalloc: [<NoAlloc>] reserved strictly for os/ kernel/ISR/GC
           internals (0 allowed in USB/BT and ordinary driver procs).
        3. large-managed-payload: 0 managed Array.zeroCreate/create > 8192 B
           payload buffers in USB/Bluetooth drivers.
"""
import argparse
from collections import Counter
from fnmatch import fnmatch
from pathlib import Path, PurePosixPath
import re
import sys

# Known ambient entry points, not every operation whose name happens to contain Find.
LOOKUP_WORD = re.compile(r'\b(?:fwsvcRing|partFind(?:Name)?|pciFind(?:Id|Class)|procBlockOf|ipcProcOf)\b')
GLOBAL = re.compile(r'^(?:let|and)\s+(?:(?:private|internal|public|rec)\s+)*(?:mutable\s+\w+|\w+\s*(?::[^=]+)?=\s*(?:Array\.(?:create|zeroCreate|init)|ResizeArray\b|Dictionary\b|ref\b))')
ADDRESS = re.compile(r'\b\w*(?:addr(?:ess)?|phys|iova|dma|ptr)\w*\s*:\s*(?:u?int(?:32|64)?|nativeint|unativeint)\b(?!\s*<)', re.I)
RAW_IPC = re.compile(r'\b(?:ringTryWriteWake|ringWrite|ringSendBuf|msgPayloadK|kWrPtr|kRdPtr)\b')

# Core Memory Model enforcement patterns (os/ARCHITECTURE.md).
MANUAL_FREE = re.compile(r'\b(?:bufRelease(?:Locked)?|bufCancelGrant|pageFree(?:Contiguous)?K)\b')
MANUAL_FREE_DEF = re.compile(r'^\s*let\s+(?:private\s+|internal\s+)?(?:bufRelease(?:Locked)?|bufCancelGrant|pageFree(?:Contiguous)?K)\b')
NOALLOC_ATTR = re.compile(r'\[<[^\]]*\bNoAlloc(?:Arg)?\b[^\]]*>\]')
MANAGED_ARRAY_ALLOC = re.compile(
    r'\bArray\.(?:zeroCreate|create)\s*(?:<\s*([A-Za-z0-9_.\'`]+)\s*>)?\s*\(?\s*(\d+)\s*\)?'
)

SHOWCASE_STRICT_GLOBS = (
    'drivers/usb/*.fs',
    'drivers/audio/uac.fs',
    'drivers/network/usb_*.fs',
    'services/usb/*.fs',
    'services/bluetooth/*.fs',
)

# Only os/ kernel/ISR/GC/HAL internals (and explicitly allowlisted legacy ISR
# handlers outside USB/BT) may use [<NoAlloc>].
NOALLOC_ALLOWED_PREFIXES = (
    'os/',
)
LEGACY_NOALLOC_ALLOWLIST = frozenset({
    'drivers/virtio/virtio.fs',
    'drivers/network/rtl8125.fs',
    'drivers/network/igc.fs',
    'drivers/network/e1000.fs',
    'drivers/network/vnet.fs',
    'drivers/storage/nvme.fs',
    'drivers/storage/ahci.fs',
    'drivers/storage/sdhci.fs',
    'drivers/audio/hda.fs',
    'drivers/input/i2c_hid.fs',
    'drivers/input/lpss_i2c.fs',
    'drivers/platform/ec.fs',
    'drivers/graphics/intel/gpu_intel.fs',
    'drivers/graphics/intel/intel_hpd.fs',
    'drivers/graphics/amd/gpu_amd.fs',
})

MAX_MANAGED_PAYLOAD_BYTES = 8192

ELEM_SIZES = {
    'byte': 1, 'uint8': 1, 'sbyte': 1, 'int8': 1, 'bool': 1,
    'int16': 2, 'uint16': 2, 'char': 2,
    'int': 4, 'int32': 4, 'uint32': 4, 'float32': 4, 'single': 4,
    'int64': 8, 'uint64': 8, 'float': 8, 'double': 8, 'nativeint': 8, 'unativeint': 8,
}


def is_showcase_strict(rel_path: str) -> bool:
    norm = rel_path.replace('\\', '/')
    return any(fnmatch(norm, pat) for pat in SHOWCASE_STRICT_GLOBS)


def is_noalloc_allowed(rel_path: str) -> bool:
    norm = rel_path.replace('\\', '/')
    if any(norm.startswith(p) for p in NOALLOC_ALLOWED_PREFIXES):
        return True
    return norm in LEGACY_NOALLOC_ALLOWLIST


def managed_array_bytes(elem_type, count_str: str) -> int:
    count = int(count_str)
    if not elem_type:
        return count * 4
    key = elem_type.strip().lower()
    return count * ELEM_SIZES.get(key, 8)


def code_lines(text):
    """Mask nested F# comments and ordinary strings, preserving offsets/newlines."""
    out = []
    i = depth = 0
    string = False
    while i < len(text):
        c = text[i]
        pair = text[i:i+2]
        if depth:
            if pair == '(*': depth += 1; out.extend('  '); i += 2; continue
            if pair == '*)': depth -= 1; out.extend('  '); i += 2; continue
            out.append('\n' if c == '\n' else ' '); i += 1; continue
        if string:
            if c == '\n': out.append('\n'); string = False; i += 1; continue
            if c == '\\' and i + 1 < len(text): out.extend('  '); i += 2; continue
            if c == '"': string = False
            out.append(' '); i += 1; continue
        if pair == '//':
            end = text.find('\n', i)
            if end < 0: out.extend(' ' * (len(text) - i)); break
            out.extend(' ' * (end - i)); i = end; continue
        if pair == '(*': depth = 1; out.extend('  '); i += 2; continue
        if c == '"': string = True; out.append(' '); i += 1; continue
        out.append(c); i += 1
    return ''.join(out).splitlines()


def scan_memory_model(text, rel_path: str = ''):
    """Hard enforcement rules for the Core Process, Heap & Off-Heap Memory Model."""
    findings = []
    strict = is_showcase_strict(rel_path) if rel_path else False
    noalloc_ok = is_noalloc_allowed(rel_path) if rel_path else True
    for line_no, line in enumerate(code_lines(text), 1):
        stripped = line.strip()
        if not stripped:
            continue
        if strict and MANUAL_FREE.search(line) and not MANUAL_FREE_DEF.match(line):
            findings.append(('manual-buf-free', ' '.join(stripped.split()), line_no))
        if (strict or (rel_path and not noalloc_ok and rel_path.startswith(('drivers/', 'services/')))) and NOALLOC_ATTR.search(line):
            findings.append(('forbidden-noalloc', ' '.join(stripped.split()), line_no))
        if strict:
            for m in MANAGED_ARRAY_ALLOC.finditer(line):
                est = managed_array_bytes(m.group(1), m.group(2))
                if est > MAX_MANAGED_PAYLOAD_BYTES:
                    findings.append(('large-managed-payload', ' '.join(stripped.split()), line_no))
                    break
    return findings


def scan(text, rel_path: str = ''):
    findings = []
    for line_no, line in enumerate(code_lines(text), 1):
        stripped = line.strip()
        # F# modules in this tree use top-level column zero. Nested modules and
        # object mutation through an immutable global need manual review.
        rules = []
        if line and not line[0].isspace() and GLOBAL.search(line): rules.append('global-state')
        # Definitions are not lookup calls.
        if LOOKUP_WORD.search(line) and not re.match(r'^\s*let\s+(?:private\s+)?(?:fwsvcRing|partFind(?:Name)?|pciFind(?:Id|Class)|procBlockOf|ipcProcOf)\b', line): rules.append('ambient-lookup')
        if ADDRESS.search(line): rules.append('untyped-address')
        if RAW_IPC.search(line) and not re.match(r'^\s*let\s+(?:private\s+)?(?:ringTryWriteWake|ringWrite|ringSendBuf|msgPayloadK|kWrPtr|kRdPtr)\b', line): rules.append('raw-ipc-review')
        # Normalized source, rather than line numbers, survives inserted lines;
        # duplicates are counted so repeated additions are not hidden.
        for rule in rules:
            findings.append((rule, ' '.join(stripped.split()), line_no))
    if rel_path:
        findings.extend(scan_memory_model(text, rel_path))
    return findings


def checked_path(root, name, missing_ok):
    path = PurePosixPath(name)
    if path.is_absolute() or not path.parts or any(p in ('.', '..') for p in path.parts) or path.suffix != '.fs':
        raise ValueError(f'expected a relative .fs path: {name}')
    target = root.joinpath(*path.parts)
    if not target.resolve().is_relative_to(root.resolve()):
        raise ValueError(f'path escapes root: {name}')
    if not target.is_file():
        if missing_ok and not target.exists(): return ''
        raise ValueError(f'missing file: {target}')
    return target.read_text(encoding='utf-8')


def discover_showcase_files(root: Path):
    found = []
    for rel_dir in ('drivers/usb', 'drivers/audio', 'drivers/network', 'services/usb', 'services/bluetooth'):
        d = root / rel_dir
        if not d.is_dir():
            continue
        for p in sorted(d.glob('*.fs')):
            rel = p.relative_to(root).as_posix()
            if is_showcase_strict(rel):
                found.append(rel)
    return found


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    group = p.add_mutually_exclusive_group(required=True)
    group.add_argument('--base', type=Path, help='baseline source tree')
    group.add_argument('--report', type=Path, help='inventory source tree')
    group.add_argument('--enforce-memory-model', type=Path, help='enforce Core Memory Model rules across showcase USB/BT drivers (or explicit files)')
    p.add_argument('--work', type=Path, help='work source tree (required with --base)')
    p.add_argument('files', nargs='*', help='explicit paths relative to root(s)')
    a = p.parse_args(argv)

    if a.enforce_memory_model is not None:
        if a.work is not None:
            p.error('--work cannot be combined with --enforce-memory-model')
        root = a.enforce_memory_model
        if not root.is_dir():
            p.error('root must be a directory')
        files = a.files if a.files else discover_showcase_files(root)
        if len(set(files)) != len(files):
            p.error('duplicate file path')
        total = 0
        try:
            for name in files:
                text = checked_path(root, name, False)
                for rule, snippet, line in scan_memory_model(text, name):
                    print(f'{name}:{line}: {rule}: {snippet}')
                    total += 1
        except (OSError, UnicodeError, ValueError) as e:
            print(f'architecture lint: {e}', file=sys.stderr)
            return 2
        print(f'memory-model lint: {len(files)} files checked, {total} violations')
        return int(total != 0)

    if not a.files:
        p.error('the following arguments are required: files')
    if (a.base is None) != (a.work is None): p.error('--base and --work must be supplied together')
    if len(set(a.files)) != len(a.files): p.error('duplicate file path')
    root = a.report if a.report is not None else a.work
    if not root.is_dir() or (a.base is not None and not a.base.is_dir()): p.error('roots must be directories')
    total = 0
    try:
        for name in a.files:
            if a.base is not None:
                before = checked_path(a.base, name, True)
                after = checked_path(root, name, True)
                if not (a.base / name).is_file() and not (root / name).is_file():
                    raise ValueError(f'missing from both roots: {name}')
            else:
                before = ''
                after = checked_path(root, name, False)
            work = scan(after, name)
            old = Counter((rule, text) for rule, text, _ in scan(before, name))
            added = Counter((rule, text) for rule, text, _ in work) - old
            for rule, text, line in work:
                key = (rule, text)
                if added[key]:
                    print(f'{name}:{line}: {rule}: {text}')
                    added[key] -= 1
                    total += 1
    except (OSError, UnicodeError, ValueError) as e:
        print(f'architecture lint: {e}', file=sys.stderr)
        return 2
    print(f'architecture lint: {len(a.files)} explicit files, {total} ' + ('candidates' if a.report else 'new candidates'))
    return int(a.report is None and total != 0)


if __name__ == '__main__':
    sys.exit(main())
