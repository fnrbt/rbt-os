"""Static evidence for delay-only providers behind the Crysis DX9 system closure.

PYTHONPATH=user/nt/modules:<pefile dir> python3 -B scripts/crysis_delay.py \
    dx9.json inventory.json stock.sha256 stock_dir candidate.sha256 [extra.dll|extra.drv ...]

Parses PEs only; nothing is executed. Runtime demand is unknown and no output is approval.
"""
import argparse
from collections import Counter, defaultdict
import hashlib
import json
import os
from pathlib import Path
import re
import sys

import closure

ROOT = '_crysis_static_root'
BASE, LIMIT = 0x10000, 0x7ffffffe0000
CRT = {'msvcr80.dll', 'msvcp80.dll'}
EXPECTED = {'pairs': 461, 'real_images': 44, 'delay_only_providers': 14}
EDGE_CLASSES = {
    'eager.imports': ('eager', 'imports'),
    'optional.imports': ('optional', 'imports'),
    'delay_imports': ('delay_imports',),
    'optional.delay_imports': ('optional', 'delay_imports'),
}
DIGEST_LINE = re.compile(r'([0-9a-f]{64}) [ *](.+)')


def symbol_key(symbol):
    return (0, symbol, '') if isinstance(symbol, int) else (1, 0, symbol)


def pair_key(pair):
    return pair[0], symbol_key(pair[1])


def sha256(path):
    with open(path, 'rb') as file:
        return hashlib.file_digest(file, 'sha256').hexdigest()


def add_file(layer, path, label, expected=None):
    path = path.parent.resolve() / path.name
    name = closure._module(path.name)
    if name in layer:
        raise ValueError(f'duplicate {label} basename {name!r}')
    digest = sha256(path)
    if expected not in (None, digest):
        raise ValueError(f'{label} digest mismatch: {path}')
    layer[name] = {'path': str(path), 'sha256': digest, 'layer': label}


def read_layer(manifest, label, root=None):
    layer = {}
    for line in Path(manifest).read_text().splitlines():
        match = DIGEST_LINE.fullmatch(line)
        if not match:
            raise ValueError(f'invalid {label} digest line {line!r}')
        path = Path(match[2])
        if path.is_absolute() != (root is None) or '..' in path.parts:
            raise ValueError(f'invalid {label} path {match[2]!r}')
        add_file(layer, path if root is None else Path(root) / path, label, match[1])
    return layer


class Planner(closure._Planner):
    def __init__(self, files, requests):
        paths = [Path(entry['path']) for entry in files.values()]
        # Include symlink targets, so the planner's containment check accepts them.
        out = os.path.commonpath([str(parent) for path in paths
                                  for parent in (path.parent, path.resolve().parent)])
        super().__init__(out, [os.path.relpath(path, out) for path in paths], {}, False, False)
        if ROOT in self.artifacts:
            raise ValueError('synthetic root collides with an artifact')
        self.requests = requests
        self.plan = self.finish([ROOT], BASE, LIMIT, {}, [])
        self.results = {(patch['provider'], patch['symbol']): patch
                        for patch in self.images[ROOT].record['imports']}

    def read(self, name):
        if name != ROOT:
            return super().read(name)
        return closure._Image(dict(
            path=name, base=None, preferred_base=65536, size=4096, relocations_stripped=False,
            relocation_types=[], imports=[dict(provider=p, symbol=s) for p, s in self.requests],
            delay_imports=[], forwarders=[]), {})

    def real(self):
        return {name: image for name, image in sorted(self.images.items()) if name != ROOT}

    def target(self, pair):
        target = self.results[pair]['target']
        return target and {'module': target['module'], 'rva': target['rva']}

    def chain(self, module, symbol):
        """Follow the forwarders the planner actually used, one step per export."""
        steps, seen = [], set()
        while True:
            step = {'module': module, 'symbol': symbol}
            steps.append(step)
            image = self.images.get(module)
            if image is None:
                step['end'] = 'module-unavailable'
                return steps
            entry = image.exports.get(symbol)
            if entry is None:
                step['end'] = 'missing-export'
                return steps
            ordinal, rva, text = entry
            step['ordinal'] = ordinal
            if text is None:
                step.update(rva=rva, end='export')
                return steps
            step['forwarder'] = text
            target = self.forward_to.get((module, ordinal))
            if (module, ordinal) in seen or not isinstance(target, tuple):
                step['end'] = 'forwarder-cycle' if (module, ordinal) in seen else 'forwarder-blocked'
                return steps
            seen.add((module, ordinal))
            module, symbol = target

    def reach(self, start):
        seen, pending = set(), [start]
        while pending:
            name = pending.pop()
            if name not in seen:
                seen.add(name)
                pending.extend(self.edges.get(name, ()))
        return seen

    def unresolved(self):
        """consumer -> provider -> unresolved eager IAT slots, without the synthetic root."""
        result = {}
        for name, image in self.real().items():
            groups = defaultdict(list)
            for patch in image.record['imports']:
                if patch['target'] is None:
                    groups[patch['provider']].append({
                        'symbol': patch['symbol'], 'iat_rva': patch['iat_rva'],
                        'blocker': patch['blocker']})
            if groups:
                result[name] = dict(groups)
        return result

    def gaps(self, provider, unresolved):
        reached = self.reach(provider)
        return {
            'reached_modules': sorted(reached),
            'unavailable_modules': {name: self.blockers[self.unavailable[name]]
                                    for name in sorted(reached & self.unavailable.keys())},
            'unresolved_eager': {
                consumer: {dep: [slot['symbol'] for slot in slots] for dep, slots in groups.items()}
                for consumer, groups in unresolved.items() if consumer in reached},
            'blocked_forwarders': [
                {'module': name, 'ordinal': ordinal, 'blocker': self.blockers[target]}
                for (name, ordinal), target in sorted(self.forward_to.items(), key=lambda x: x[0])
                if name in reached and isinstance(target, int)],
            'address_failures': {name: self.blockers[self.address_failure[name]]
                                 for name in sorted(reached & self.address_failure.keys())},
        }


def normalized(path):
    return path.replace('\\', '/').lower()


def basename(path):
    return normalized(path).rsplit('/', 1)[-1]


class Inventory:
    def __init__(self, document, named_roots):
        self.document = document
        self.named_roots = named_roots
        self.by_path, self.by_name = defaultdict(list), defaultdict(list)
        for file in document['files']:
            entry = {key: file.get(key) for key in ('path', 'source', 'machine')}
            self.by_path[normalized(file['path'])].append(entry)
            self.by_name[basename(file['path'])].append(entry)

    def local_files(self, name):
        return [file for file in self.by_name.get(name, ()) if file['source'] in ('exe', 'local')]

    def consumer(self, name):
        files = self.by_path.get(normalized(name)) or self.by_name.get(basename(name), [])
        sources = sorted({str(file['source']) for file in files})
        return {
            'consumer': name, 'listed': bool(files), 'sources': sources,
            'origin': 'local' if {'exe', 'local'} & set(sources) else 'system',
            'role': 'named-root' if basename(name) in self.named_roots else 'outside',
        }

    def edges(self, providers):
        """Return class presence and counts, and provider -> class -> exact hits."""
        summary = {}
        hits = {provider: {label: [] for label in EDGE_CLASSES} for provider in providers}
        for label, keys in EDGE_CLASSES.items():
            table = self.document
            for key in keys:
                table = table.get(key) if isinstance(table, dict) else None
            counts = Counter()
            for consumer, imports in sorted((table or {}).items()):
                for provider, entries in sorted(imports.items()):
                    if basename(provider) not in hits:
                        continue
                    hit = self.consumer(consumer)
                    hit['entries'] = len(entries)
                    hit['symbols'] = sorted({entry['symbol'] for entry in entries}, key=symbol_key)
                    hits[basename(provider)][label].append(hit)
                    counts[f"{hit['origin']}/{hit['role']}"] += 1
            summary[label] = {'present': table is not None, 'edges': sum(counts.values()),
                              'edges_by_origin_and_role': dict(counts)}
        return summary, hits


def delay_edges(images, keep):
    """provider -> consumer -> delay IAT slots."""
    result = defaultdict(lambda: defaultdict(list))
    for consumer, image in images.items():
        for patch in image.record['delay_imports']:
            if keep(patch['provider']):
                result[patch['provider']][consumer].append(
                    {'symbol': patch['symbol'], 'iat_rva': patch['iat_rva']})
    return result


def analyze(args):
    dx9 = json.loads(Path(args.dx9).read_text())
    named_roots = set(dx9['dx9_named_roots'])
    if any(name != name.lower() for name in named_roots):
        raise ValueError('dx9_named_roots must be lower-case')
    inventory = Inventory(json.loads(Path(args.inventory).read_text()), named_roots)

    selected = read_layer(args.stock_sha256, 'stock', args.stock_dir)
    selected.update(read_layer(args.candidate_sha256, 'candidate'))
    extras = {}
    for extra in map(Path, args.extra):
        if extra.suffix.lower() not in ('.dll', '.drv'):
            raise ValueError(f'extra is not a .dll or .drv: {extra}')
        add_file(extras, extra, 'experimental')
    if collisions := sorted(extras.keys() & selected.keys()):
        raise ValueError(f'extras collide with selected files: {collisions}')
    files = {**selected, **dict(sorted(extras.items()))}

    base_pairs = sorted({(closure._module(provider), symbol)
                         for provider, symbols in dx9['symbols'].items()
                         if provider.lower() not in named_roots | CRT
                         for symbol in symbols}, key=pair_key)
    baseline = Planner(selected, base_pairs)
    if baseline.blockers:
        raise ValueError('baseline is not clean: ' + json.dumps(baseline.blockers))
    loaded = baseline.real()
    delayed = delay_edges(loaded, lambda provider: provider not in loaded)
    actual = {'pairs': len(base_pairs), 'real_images': len(loaded),
              'delay_only_providers': len(delayed)}
    if actual != EXPECTED:
        raise ValueError(f'baseline mismatch: expected {EXPECTED}, got {actual}')

    delay_pairs = sorted({(provider, slot['symbol']) for provider, consumers in delayed.items()
                          for slots in consumers.values() for slot in slots}, key=pair_key)
    combined = Planner(files, base_pairs + delay_pairs)
    unresolved = combined.unresolved()
    edge_summary, edge_hits = inventory.edges(delayed)

    providers = []
    for provider, consumers in delayed.items():
        symbols = []
        for pair in (pair for pair in delay_pairs if pair[0] == provider):
            target = combined.target(pair)
            entry = {'symbol': pair[1], 'target': target, 'chain': combined.chain(*pair)}
            if target is None:
                entry['blocker'] = combined.blockers[combined.results[pair]['blocker']]
            symbols.append(entry)
        resolved = {entry['symbol'] for entry in symbols if entry['target']}
        slots = [slot for group in consumers.values() for slot in group]
        gaps = combined.gaps(provider, unresolved)
        providers.append({
            'provider': provider,
            'counts': {
                'system_importers': len(consumers),
                'requested_symbols': len(symbols), 'resolved_symbols': len(resolved),
                'iat_slots': len(slots),
                'resolved_iat_slots': sum(slot['symbol'] in resolved for slot in slots)},
            'baseline': {'loaded': False, 'available': provider in selected,
                         'file': selected.get(provider)},
            'local_inventory_files': inventory.local_files(provider),
            'experimental_file': extras.get(provider),
            'consumers': consumers,
            'direct_symbols': symbols,
            'direct_resolution_complete': len(resolved) == len(symbols),
            'transitive_eager_clean': not any(gaps[key] for key in gaps if key != 'reached_modules'),
            'transitive_gaps': gaps,
            'inventory_edges': edge_hits[provider],
        })
    providers.sort(key=lambda p: (-p['counts']['system_importers'],
                                  -p['counts']['requested_symbols'], p['provider']))
    for priority, provider in enumerate(providers, 1):
        provider['priority'] = priority

    images = combined.real()
    new = {name: image for name, image in images.items() if name not in loaded}
    secondary = [
        {'consumer': consumer, 'provider': provider, 'slots': slots, 'bound': False,
         'provider_loaded': provider in images, 'provider_granted': provider in files}
        for provider, consumers in delay_edges(new, lambda _: True).items()
        for consumer, slots in consumers.items()]
    secondary.sort(key=lambda edge: (edge['consumer'], edge['provider']))

    def total(key):
        return sum(provider['counts'][key] for provider in providers)

    return {
        'status': {'evidence': 'static-only', 'runtime_demand': 'unknown', 'approval': False,
                   'experimental_files': 'unapproved system evidence only'},
        'inputs': {key: sha256(getattr(args, key))
                   for key in ('dx9', 'inventory', 'stock_sha256', 'candidate_sha256')},
        'baseline': {
            **actual, 'clean': True, 'images': {name: files[name] for name in loaded},
            'delay_iat_slots': sum(len(image.record['delay_imports']) for image in loaded.values()),
        },
        'delay_only': {
            'requested_pairs': len(delay_pairs), 'resolved_pairs': total('resolved_symbols'),
            'iat_slots': total('iat_slots'), 'resolved_iat_slots': total('resolved_iat_slots'),
            'providers': providers,
        },
        'combined': {
            'requested_pairs': len(combined.results),
            'resolved_pairs': sum(combined.target(pair) is not None for pair in combined.results),
            'real_images': len(images),
            'baseline_targets_changed': [
                {'provider': pair[0], 'symbol': pair[1], 'before': baseline.target(pair),
                 'after': combined.target(pair)}
                for pair in base_pairs if baseline.target(pair) != combined.target(pair)],
            'new_images': {name: files[name] for name in new},
            'unresolved_eager_iat_slots': sum(len(slots) for groups in unresolved.values()
                                              for slots in groups.values()),
            'unresolved_eager': unresolved,
            'blockers': combined.blockers,
            'secondary_delay_edges': secondary,
        },
        'inventory_edge_classes': edge_summary,
        'experimental_files': extras,
    }


def main():
    parser = argparse.ArgumentParser(description='Static Crysis delay-import evidence (JSON).')
    for name in ('dx9', 'inventory', 'stock_sha256', 'stock_dir', 'candidate_sha256'):
        parser.add_argument(name)
    parser.add_argument('extra', nargs='*', help='unapproved experimental .dll or .drv')
    try:
        report = analyze(parser.parse_args())
    except (OSError, ValueError) as error:
        sys.exit(f'crysis_delay: {error}')
    json.dump(report, sys.stdout, indent=2, sort_keys=True)
    print()


if __name__ == '__main__':
    main()
