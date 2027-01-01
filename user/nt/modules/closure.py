"""Plan static linking of explicitly granted AMD64 PEs; do not map or initialize them."""
from bisect import insort
from collections import defaultdict
from dataclasses import dataclass
from pathlib import Path
import re
from struct import pack_into

import pefile

PAGE = 0x1000
IMAGE_ALIGNMENT = 0x10000
_EXPORT, _IMPORT, _RELOC, _TLS, _DELAY = 0, 1, 5, 9, 13
_MODULE = re.compile(r'[a-z0-9_][a-z0-9_.+-]*', re.ASCII)

KERNEL32_ARTIFACTS = (
    'dll/win32/kernel32/kernel32.dll',
    'dll/ntdll/ntdll.dll',
    'dll/ntdll/nt_0600/ntdll_vista.dll',
)
WIN32K_ARTIFACTS = (
    'win32ss/win32k.sys',
    'win32ss/drivers/font/ftfd/ftfd.dll',
    'hal/halx86/hal.dll',
    'ntoskrnl/ntoskrnl.exe',
    'drivers/base/bootvid/bootvid.dll',
)


def _module(name):
    name = name.lower()
    if not _MODULE.fullmatch(name):
        raise ValueError(f'invalid module name {name!r}')
    return name


def _align(value, alignment):
    return (value + alignment - 1) & -alignment
 
 
def _import_tables(record, bind_delay):
    return ((record['imports'], record['delay_imports']) if bind_delay
            else (record['imports'],))


def _imports(pe, directory, attr, *, delay=False):
    """Return the import records and the RVAs of their IAT terminator slots."""
    result = []
    terminators = set()
    # Eager slots are bound before any code runs, so a DWORD boundary is enough.
    # Delay slots are replaced atomically at run time and need natural alignment.
    iat_alignment = 8 if delay else 4
    entries = getattr(pe, attr, ())
    rva = directory.VirtualAddress
    desc_size = 32 if delay else 20
    # pefile can skip corrupt descriptors/thunks. Verify there is no gap
    # between the records it returned and the terminator on disk.
    for entry in entries:
        if entry.struct.get_file_offset() != pe.get_offset_from_rva(rva):
            raise ValueError('skipped import descriptor')
        rva += desc_size
        if delay:
            if entry.struct.grAttrs != 1:
                raise ValueError('unsupported delay import attributes')
            iat, lookup = entry.struct.pIAT, entry.struct.pINT
        else:
            iat, lookup = entry.struct.FirstThunk, entry.struct.OriginalFirstThunk
        lookup = lookup or iat
        provider = _module(entry.dll.decode('ascii'))
        size = pe.OPTIONAL_HEADER.SizeOfImage
        count = len(entry.imports)
        # GNU import archives can put both the lookup records and the eager
        # PE32+ destination slots on a DWORD boundary, e.g. when linked by LLD.
        if not (count and iat and iat % iat_alignment == 0 and iat + 8 * (count + 1) <= size
                and lookup and lookup % 4 == 0 and lookup + 8 * (count + 1) <= size):
            raise ValueError('invalid import thunk range')
        for i, symbol in enumerate(entry.imports):
            iat_rva = iat + i * 8
            if symbol.address - pe.OPTIONAL_HEADER.ImageBase != iat_rva:
                raise ValueError('skipped import thunk')
            # pefile can also fill .name heuristically on an ordinal import.
            key = symbol.ordinal if symbol.import_by_ordinal else symbol.name.decode('ascii')
            result.append({'provider': provider, 'symbol': key, 'iat_rva': iat_rva})
        if pe.get_data(lookup + count * 8, 8) != bytes(8):
            raise ValueError('missing import thunk terminator')
        terminators.add(iat + count * 8)
    # GNU PE delay descriptors report their size without the terminating record.
    end = directory.VirtualAddress + directory.Size
    if rva and ((rva if delay else rva + desc_size) > end
                or pe.get_data(rva, desc_size) != bytes(desc_size)):
        raise ValueError('missing import descriptor terminator')
    slots = {entry['iat_rva'] for entry in result}
    if len(slots) != len(result) or (not delay and slots & terminators):
        raise ValueError('overlapping import thunks')
    return result, terminators


@dataclass
class _Image:
    record: dict
    exports: dict


def _read_image(path, relative):
    with pefile.PE(path, fast_load=True) as pe:
        opt = pe.OPTIONAL_HEADER
        if pe.FILE_HEADER.Machine != 0x8664 or opt.Magic != 0x20b:
            raise ValueError('expected AMD64 PE32+')
        if (opt.SectionAlignment != PAGE or opt.SizeOfImage < PAGE
                or opt.SizeOfImage % PAGE or opt.AddressOfEntryPoint >= opt.SizeOfImage
                or opt.ImageBase % IMAGE_ALIGNMENT):
            raise ValueError('invalid AMD64 image layout')
        directories = opt.DATA_DIRECTORY
        if len(directories) <= _DELAY:
            raise ValueError('missing AMD64 data directories')
        for index in (_EXPORT, _IMPORT, _RELOC, _TLS, _DELAY):
            directory = directories[index]
            rva, size = directory.VirtualAddress, directory.Size
            if (bool(rva) != bool(size) or (rva and rva + size > opt.SizeOfImage)):
                raise ValueError(f'invalid PE data directory {index}')
        pe.parse_data_directories(directories=[_EXPORT, _IMPORT, _RELOC, _DELAY])
        imports, eager_ends = _imports(pe, directories[_IMPORT], 'DIRECTORY_ENTRY_IMPORT')
        delay_imports, delay_ends = _imports(pe, directories[_DELAY],
                                             'DIRECTORY_ENTRY_DELAY_IMPORT', delay=True)
        eager_slots = {patch['iat_rva'] for patch in imports}
        delay_slots = {patch['iat_rva'] for patch in delay_imports}
        if eager_slots & delay_slots or eager_ends & delay_slots:
            raise ValueError('overlapping eager and delay IATs')
        # Slots can start on any DWORD, so distinct RVAs may still share bytes.
        # Once sorted, only neighbors need checking, terminators included.
        starts = sorted(eager_slots | eager_ends | delay_slots | delay_ends)
        if any(after - before < 8 for before, after in zip(starts, starts[1:])):
            raise ValueError('partially overlapping import thunks')

        exports = {}
        forwarders = []
        table = getattr(pe, 'DIRECTORY_ENTRY_EXPORT', None)
        if directories[_EXPORT].Size and table is None:
            raise ValueError('invalid export table')
        if table is not None:
            if sum(symbol.name is not None for symbol in table.symbols) != table.struct.NumberOfNames:
                raise ValueError('incomplete named export table')
            export_rva = directories[_EXPORT].VirtualAddress
            export_end = export_rva + directories[_EXPORT].Size
            for symbol in table.symbols:
                ordinal, rva = symbol.ordinal, symbol.address
                key = ordinal if symbol.name is None else symbol.name.decode('ascii')
                text = None
                if export_rva <= rva < export_end:
                    raw = symbol.forwarder or b''
                    # The string, including its NUL, must be inside the export table.
                    end = rva + len(raw)
                    text = (raw.decode('ascii') if end < export_end
                            and pe.get_data(end, 1) == b'\0' else '')
                    forwarders.append({'symbol': key, 'ordinal': ordinal, 'forwarder': text})
                elif not (0 < rva < opt.SizeOfImage and pe.get_section_by_rva(rva) is not None):
                    raise ValueError(f'invalid export RVA for {key!r}')
                value = ordinal, rva, text
                if key in exports or exports.setdefault(ordinal, value) != value:
                    raise ValueError(f'conflicting export {key!r}')
                exports[key] = value

        consumed = 0
        relocations = defaultdict(int)
        for block in getattr(pe, 'DIRECTORY_ENTRY_BASERELOC', ()):
            size = block.struct.SizeOfBlock
            if size != 8 + 2 * len(block.entries):
                raise ValueError('incomplete relocation block')
            consumed += size
            for reloc in block.entries:
                if reloc.type == 10 and reloc.rva + 8 > opt.SizeOfImage:
                    raise ValueError('invalid DIR64 relocation target')
                relocations[reloc.type] += 1
        if consumed != directories[_RELOC].Size:
            raise ValueError('incomplete relocation directory')
        return _Image({
            'path': relative.as_posix(), 'base': None, 'preferred_base': opt.ImageBase,
            'size': opt.SizeOfImage, 'entry_rva': opt.AddressOfEntryPoint,
            'tls_rva': directories[_TLS].VirtualAddress,
            'relocations_stripped': bool(pe.FILE_HEADER.Characteristics & 1),
            'relocation_types': sorted(relocations), 'dir64_count': relocations.get(10, 0),
            'imports': imports, 'delay_imports': delay_imports, 'forwarders': forwarders,
        }, exports)


def _load_groups(edges):
    """Return dependency-first strongly connected groups, not an init order."""
    indices, low = {}, {}
    stack, on_stack, groups = [], set(), []

    def visit(name):
        indices[name] = low[name] = len(indices)
        stack.append(name)
        on_stack.add(name)
        for dep in sorted(edges[name]):
            if dep not in indices:
                visit(dep)
                low[name] = min(low[name], low[dep])
            elif dep in on_stack:
                low[name] = min(low[name], indices[dep])
        if low[name] == indices[name]:
            group = []
            while True:
                member = stack.pop()
                on_stack.remove(member)
                group.append(member)
                if member == name:
                    break
            groups.append(sorted(group))

    for name in sorted(edges):
        if name not in indices:
            visit(name)
    return groups


class _Planner:
    def __init__(self, out, artifacts, bindings, bind_delay, eager_forwarders):
        self.bindings = bindings
        self.bind_delay = bind_delay
        self.eager_forwarders = eager_forwarders
        self.out = Path(out).resolve()
        self.artifacts = {}
        self.short_names = defaultdict(list)
        for artifact in artifacts:
            path = Path(artifact)
            name = _module(path.name)
            if path.is_absolute() or '..' in path.parts or name in self.artifacts:
                raise ValueError(f'invalid or duplicate artifact grant {artifact!r}')
            self.artifacts[name] = path
            self.short_names[Path(name).stem].append(name)
        self.images = {}
        self.edges = {}
        self.unavailable = {}
        self.forward_to = {}
        self.address_failure = {}
        self.blockers = []
        self._blocker_ids = {}

    def block(self, kind, module, **details):
        key = kind, module, tuple(details.items())
        if key not in self._blocker_ids:
            self._blocker_ids[key] = len(self.blockers)
            self.blockers.append({'kind': kind, 'module': module, **details})
        return self._blocker_ids[key]

    def forward(self, module, ordinal, text):
        short, dot, symbol = text.partition('.')
        short = short.lower()
        if not dot or not _MODULE.fullmatch(short) or not symbol:
            return self.block('invalid-forwarder', module, ordinal=ordinal, forwarder=text)
        if symbol.startswith('#'):
            number = symbol[1:]
            if not number.isdecimal() or len(number) > 5 or int(number) > 0xffff:
                return self.block('invalid-forwarder', module, ordinal=ordinal, forwarder=text)
            symbol = int(number)
        candidates = self.short_names.get(short, ())
        if not candidates:
            return self.block('ungranted-module', short)
        if len(candidates) != 1:
            return self.block('ambiguous-forwarder-module', short,
                              candidates=tuple(sorted(candidates)))
        return candidates[0], symbol

    def read(self, name):
        relative = self.artifacts.get(name)
        if relative is None:
            self.unavailable[name] = self.block('ungranted-module', name)
            return None
        path = self.out / relative
        if not path.resolve().is_relative_to(self.out):
            self.unavailable[name] = self.block('artifact-outside-tree', name,
                                                path=relative.as_posix())
            return None
        try:
            return _read_image(path, relative)
        except FileNotFoundError:
            self.unavailable[name] = self.block('missing-artifact', name, path=relative.as_posix())
        except OSError as error:
            self.unavailable[name] = self.block('unreadable-artifact', name, reason=error.strerror)
        except (pefile.PEFormatError, ValueError, IndexError) as error:
            self.unavailable[name] = self.block('invalid-image', name, reason=str(error))
        return None

    def discover(self, roots):
        pending = [(name, None) for name in reversed(roots)]
        while pending:
            name, symbol = pending.pop()
            if name in self.unavailable:
                continue
            image = self.images.get(name)
            if image is None:
                image = self.read(name)
                if image is None:
                    continue
                self.images[name] = image
                deps = self.edges[name] = set()
                for imports in _import_tables(image.record, self.bind_delay):
                    for patch in imports:
                        key = name, patch['provider'], patch['symbol']
                        if key in self.bindings:
                            patch['provider'] = _module(self.bindings[key])
                        deps.add(patch['provider'])
                        pending.append((patch['provider'], patch['symbol']))
                if self.eager_forwarders:
                    pending.extend((name, export['symbol']) for export in image.record['forwarders'])
            entry = image.exports.get(symbol)
            if entry is None:
                continue
            ordinal, _, text = entry
            key = name, ordinal
            if text is not None and key not in self.forward_to:
                target = self.forward_to[key] = self.forward(name, ordinal, text)
                if isinstance(target, tuple):
                    self.edges[name].add(target[0])
                    pending.append(target)

    def assign(self, base, limit, placements, occupied, fixed_windows=()):
        movable = []
        for name, image in sorted(self.images.items()):
            record = image.record
            preferred = record['preferred_base']
            unsupported = tuple(kind for kind in record['relocation_types'] if kind not in (0, 10))
            fixed = record['relocations_stripped'] or unsupported
            start = placements.get(name, preferred if fixed else None)
            if start is None:
                # Like ReactOS LdrRelocateImageWithBias, an empty directory without
                # IMAGE_FILE_RELOCS_STRIPPED needs no fixups, not a dummy relocation.
                movable.append(name)
                continue
            end = start + record['size']
            in_bounds = ((base <= start and end <= limit)
                         or (fixed and not unsupported
                             and any(wlo <= start and end <= whi for wlo, whi in fixed_windows)))
            if ((fixed and start != preferred) or not in_bounds
                    or any(start < hi and lo < end for lo, hi in occupied)):
                kind = ('unsupported-relocation' if unsupported else
                        'fixed-base-unavailable' if fixed else 'requested-base-unavailable')
                self.address_failure[name] = self.block(kind, name, base=start,
                                                        preferred_base=preferred,
                                                        unsupported_types=unsupported)
                continue
            record['base'] = start
            insort(occupied, (start, end))
        for name in movable:
            record = self.images[name].record
            size = record['size']
            cursor = base
            for lo, hi in occupied:
                if cursor + size <= lo:
                    break
                if cursor < hi:
                    cursor = _align(hi, IMAGE_ALIGNMENT)
            if cursor + size > limit:
                self.address_failure[name] = self.block('address-space-exhausted', name, size=size)
                continue
            record['base'] = cursor
            insort(occupied, (cursor, cursor + size))

    def resolve(self, module, symbol):
        seen = {}
        while True:
            if module in self.unavailable:
                return self.unavailable[module]
            image = self.images[module]
            entry = image.exports.get(symbol)
            if entry is None:
                return self.block('missing-export', module, symbol=symbol)
            ordinal, rva, text = entry
            if text is None:
                if module in self.address_failure:
                    return self.address_failure[module]
                return {'module': module, 'rva': rva, 'va': image.record['base'] + rva}
            key = module, ordinal
            if key in seen:
                loop = tuple(seen)[seen[key]:]
                first = min(range(len(loop)), key=loop.__getitem__)
                cycle = loop[first:] + loop[:first]
                return self.block('forwarder-cycle', cycle[0][0], cycle=cycle)
            seen[key] = len(seen)
            target = self.forward_to[key]
            if isinstance(target, int):
                return target
            module, symbol = target

    def finish(self, roots, base, limit, placements, occupied, fixed_windows=()):
        self.discover(roots)
        self.assign(base, limit, placements, occupied, fixed_windows)
        images = {name: image.record for name, image in sorted(self.images.items())}
        for name, record in images.items():
            for imports in _import_tables(record, self.bind_delay):
                for patch in imports:
                    self.set_target(patch, self.resolve(patch['provider'], patch['symbol']))
            for export in record['forwarders']:
                if (name, export['ordinal']) in self.forward_to:
                    self.set_target(export, self.resolve(name, export['symbol']))
        edges = {name: deps & images.keys() for name, deps in self.edges.items()}
        groups = _load_groups(edges)
        return {
            'roots': roots, 'base': base, 'limit': limit, 'images': images,
            'load_groups': groups,
            'cycles': [group for group in groups if len(group) > 1 or group[0] in edges[group[0]]],
            'blockers': self.blockers,
        }

    @staticmethod
    def set_target(record, result):
        if isinstance(result, int):
            record['target'] = None
            record['blocker'] = result
        else:
            record['target'] = result


def plan_closure(out, roots, artifacts, *, base, limit, placements=None, bindings=None,
                 bind_delay=False, eager_forwarders=True, reserved=(), fixed_windows=()):
    """Plan the eager imports and forwarders of explicitly granted AMD64 PEs.

    Set bind_delay to include delay imports as hard dependencies and resolve
    their slots, rather than just inventorying them. With eager_forwarders=False,
    only follow exports reached by those imports; other forwarders are inventoried
    but not resolved. Bindings redirect only a specific (importer, provider,
    symbol) triple to another granted PE.
    The aligned VA window is [base, limit); placements fix specific image bases,
    and reserved holds page-aligned half-open VA ranges unavailable to images.
    Map and relocate all images before patching any IATs. TLS, entry points and
    OS setup still require runtime work; load_groups is not an init order.
    Blocker indices refer to the plan's blockers list; never map a blocked plan.
    """
    canonical = 0 <= base < limit <= 1 << 47 or 0xffff800000000000 <= base < limit <= 1 << 64
    if not canonical or base % IMAGE_ALIGNMENT or limit % PAGE:
        raise ValueError('invalid AMD64 address window')
    roots = list(dict.fromkeys(_module(name) for name in roots))
    if not roots:
        raise ValueError('no closure roots')
    occupied = sorted(reserved)
    if any(not base <= start < end <= limit or start % PAGE or end % PAGE
           for start, end in occupied):
        raise ValueError('invalid reserved address range')
    planner = _Planner(out, artifacts, bindings or {}, bind_delay, eager_forwarders)
    required = {}
    for name, address in (placements or {}).items():
        name = _module(name)
        if name not in planner.artifacts or name in required or address % IMAGE_ALIGNMENT:
            raise ValueError(f'invalid placement for {name!r}')
        required[name] = address
    return planner.finish(roots, base, limit, required, occupied, fixed_windows)


def bind_iat(image, record, *, bind_delay=False):
    """Patch mapped IATs. Delay slots require an explicit opt-in at both steps."""
    tables = _import_tables(record, bind_delay)
    if (record['base'] is None or len(image) != record['size']
            or any(patch.get('target') is None for imports in tables for patch in imports)):
        raise ValueError('IAT binding requires a mapped image and resolved imports')
    for imports in tables:
        for patch in imports:
            pack_into('<Q', image, patch['iat_rva'], patch['target']['va'])
