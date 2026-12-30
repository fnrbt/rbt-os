#!/usr/bin/env python3
"""Statically inventory an AMD64 Crysis install against explicitly granted DLLs.

Run with PYTHONPATH=$CACHE/pefile.whl. No inventoried image is executed. Only the
providers named by the options are granted; none are searched for.
Exit status: 0 no eager gaps or launch blockers, 1 either is present, 2 invalid input.
Not a claim the game runs.
"""
import argparse
import base64
from collections import defaultdict
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import sys
from xml.etree import ElementTree

import pefile

REPO = Path(__file__).resolve().parents[1]
sys.path.append(str(REPO / 'user/nt/modules'))
import closure  # noqa: E402

USER_BASE, USER_LIMIT = 0x10000, 0x7fffffff0000
# These depend on our hypothetical address layout, not on whether an export exists.
PLACEMENT_KINDS = {'unsupported-relocation', 'fixed-base-unavailable',
                   'requested-base-unavailable', 'address-space-exhausted'}
RUNTIME_HINTS = {
    'crysystem.dll': 'likely loaded at runtime',
    'crygame.dll': 'likely loaded at runtime',
    'cryrenderd3d9.dll': 'likely renderer for Direct3D 9',
    'cryrenderd3d10.dll': 'optional renderer for Direct3D 10',
    'crysoundsystem.dll': 'likely audio middleware, judging by name only',
}
AUDIO_APIS = {
    'WinMM': r'winmm\.dll',
    'DirectSound': r'dsound\.dll',
    'WASAPI': r'(mmdevapi|audioses)\.dll',
    'XAudio2': r'xaudiod?2(_\w+)?\.dll',
    'OpenAL': r'(openal(32|64)?|soft_oal|wrap_oal)\.dll',
}
AUDIO_NOTES = {
    'WinMM': 'also exports timers and joystick input; check the symbols for audio use',
    'DirectSound': 'the game likely loads dsound.dll dynamically; '
                   'a possible grant, not a proven requirement',
    'WASAPI': 'normally activated through COM, which leaves no import of these DLLs',
    'XAudio2': 'versions before 2.8 are activated through COM, which leaves no import',
}
DYNAMIC_LOOKUPS = {
    'LoadLibraryA', 'LoadLibraryW', 'LoadLibraryExA', 'LoadLibraryExW', 'LdrLoadDll',
    'GetProcAddress', 'LdrGetProcedureAddress',
    'CoCreateInstance', 'CoCreateInstanceEx', 'CoGetClassObject',
}
UNVERIFIED = [
    'LoadLibrary targets', 'GetProcAddress lookups',
    'behavior of any resolved export, DLL initialization, or the game itself',
]

# Cry*.dll files the DX9 client does not load by name. Hard imports still count.
ALTERNATIVES = re.compile(r'd3d10|rendernull|editor|server|dedicated')
# The installed DX9 client. A launch must have selected all of these. The list
# grants nothing: a file that no import reaches still needs an explicit grant.
CLIENT_IMAGES = '''
crysis.exe cry3dengine.dll cryaction.dll cryaisystem.dll cryanimation.dll cryentitysystem.dll
cryfont.dll crygame.dll cryinput.dll crymovie.dll crynetwork.dll cryphysics.dll
cryrenderd3d9.dll cryscriptsystem.dll crysoundsystem.dll crysystem.dll
fmod_event64.dll fmod_event_net64.dll fmodex64.dll
'''.split()

ASM = '{urn:schemas-microsoft-com:asm.v1}'
DSIG = '{http://www.w3.org/2000/09/xmldsig#}'
DIGEST_LENGTHS = {'sha1': 40, 'sha256': 64}  # In hex digits.
DIGEST_METHODS = {
    'http://www.w3.org/2000/09/xmldsig#sha1': 'sha1',
    'http://www.w3.org/2001/04/xmlenc#sha256': 'sha256',
    'http://www.w3.org/2000/09/xmldsig#sha256': 'sha256',  # Nonstandard, but unambiguous.
}
WHOLE_FILE = 'urn:schemas-microsoft-com:HashTransforms.Identity'
MANIFEST_MAX = 1 << 16
# Lowercase, as _identity returns them.
CRT_IDENTITY = {'type': 'win32', 'name': 'microsoft.vc80.crt', 'version': '8.0.50727.762',
                'processorarchitecture': 'amd64', 'publickeytoken': '1fc8b3b9a1e18e3b'}
# A private assembly is found by this name, beside the program.
CRT_MANIFEST = 'microsoft.vc80.crt.manifest'
CRT_DLL = re.compile(r'msvc[rpm]80\.dll')
# Without these exports a manifest cannot take effect. Having them proves nothing more.
ACTIVATION_EXPORTS = {
    'ntdll.dll': ('RtlCreateActivationContext', 'RtlActivateActivationContext',
                  'RtlFindActivationContextSectionString'),
    'kernel32.dll': ('CreateActCtxW',),
}
# The opt-in side-by-side common controls: the installed version for each requested
# one, and a reference's only attributes, spelled as the loader needs them, with
# their lowercase values.
COMMON_CONTROLS_IMAGE = 'comctl32.dll'
COMMON_CONTROLS_NAME = 'microsoft.windows.common-controls'
COMMON_CONTROLS_VERSIONS = {'5.82.0.0': '5.82.2600.2982', '6.0.0.0': '6.0.2600.2982'}
COMMON_CONTROLS_REFERENCE = {
    'type': ('win32',), 'name': (COMMON_CONTROLS_NAME,), 'version': tuple(COMMON_CONTROLS_VERSIONS),
    'processorArchitecture': ('*', 'amd64'), 'publicKeyToken': ('6595b64144ccf1df',), 'language': ('*', 'neutral'),
}
COMMON_CONTROLS_UNVERIFIED = 'whether the guest loader activates the common-controls assemblies'
GATE_UNVERIFIED = [
    *UNVERIFIED,
    'image placement and mapping, which only the image build checks',
    'whether the raw bytes of all files fit the boot volume; only their number is checked',
    'whether the guest loader finds the CRT manifest and activates its context',
    'optional system features that need the modules in system_optional_gaps',
]


def _real(path):
    path = Path(path)
    if path.is_symlink():
        raise ValueError(f'symlink not accepted: {path}')
    return path.resolve(strict=True)


def _child(directory, name):
    matches = [p for p in directory.iterdir() if p.name.lower() == name.lower()]
    if len(matches) > 1:
        raise ValueError(f'ambiguous {name} in {directory}')
    return _real(matches[0]) if matches else None


def _flat(directory, suffixes):
    return [_real(p) for p in sorted(directory.iterdir())
            if p.suffix.lower() in suffixes and (p.is_symlink() or p.is_file())]


def locate(root: Path):
    """Return (install root, Bin64 directory, Crysis.exe) for a root or Bin64 itself."""
    root = _real(root)
    if not root.is_dir():
        raise ValueError(f'not a directory: {root}')
    nested = _child(root, 'Bin64')
    if root.name.lower() == 'bin64' and _child(root, 'Crysis.exe'):
        if nested:
            raise ValueError(f'ambiguous Bin64 in {root}')
        install, bin64 = root.parent, root
    else:
        install, bin64 = root, nested
    exe = _child(bin64, 'Crysis.exe') if bin64 and bin64.is_dir() else None
    if exe is None or not exe.is_file():
        raise ValueError(f'no Bin64/Crysis.exe in {root}')
    return install, bin64, exe


def _header(path):
    try:
        with pefile.PE(str(path), fast_load=True) as pe:
            return {
                'machine': pe.FILE_HEADER.Machine, 'magic': pe.OPTIONAL_HEADER.Magic,
                'characteristics': pe.FILE_HEADER.Characteristics,
                'entry_rva': pe.OPTIONAL_HEADER.AddressOfEntryPoint,
                'preferred_base': pe.OPTIONAL_HEADER.ImageBase,
                'image_size': pe.OPTIONAL_HEADER.SizeOfImage,
            }
    except (pefile.PEFormatError, AttributeError) as error:
        raise ValueError(f'invalid PE {path}: {error}') from error


def validate_exe(path):
    """Return header facts, or raise ValueError unless path is a runnable AMD64 EXE."""
    header = _header(path)
    if header['machine'] != 0x8664 or header['magic'] != 0x20b:
        raise ValueError(f'expected AMD64 PE32+: {path}')
    if header['characteristics'] & 0x2002 != 0x0002:
        raise ValueError(f'expected an executable, non-DLL image: {path}')
    if not 0 < header['entry_rva'] < header['image_size']:
        raise ValueError(f'invalid entry point: {path}')
    return header


def _describe(path, source):
    row = {'path': str(path), 'source': source}
    try:
        header = _header(path)
        machine = header['machine']
        row['machine'] = pefile.MACHINE_TYPE.get(machine, hex(machine))
        if machine != 0x8664 or header['magic'] != 0x20b:
            row['invalid'] = 'expected AMD64 PE32+'
        closure._module(path.name)
    except (OSError, ValueError) as error:
        row['invalid'] = str(error)
    return row


def _follow(plan, stems, module, symbol):
    """Follow the forwarders of an import whose final export is known to exist."""
    chain = []
    while text := next((f['forwarder'] for f in plan['images'][module]['forwarders']
                        if symbol in (f['symbol'], f['ordinal'])), None):
        chain.append(text)
        short, _, symbol = text.partition('.')
        module = stems[short.lower()]
        if symbol.startswith('#'):
            symbol = int(symbol[1:])
    return module, symbol, chain


def _imports(plan, stems, names, table):
    """Group rows as importer -> provider -> imports; integer symbols are ordinals."""
    result = {}
    for name in names:
        providers = defaultdict(list)
        for item in plan['images'][name][table]:
            row = {'symbol': item['symbol']}
            blocker = None if item['target'] else plan['blockers'][item['blocker']]
            if blocker and blocker['kind'] not in PLACEMENT_KINDS:
                row.update(status='missing', gap=blocker)
            else:
                module, symbol, chain = _follow(plan, stems, item['provider'], item['symbol'])
                row.update(status='unplaced' if blocker else 'resolved',
                           module=module, export=symbol)
                if chain:
                    row['forwarders'] = chain
                if item['target']:
                    row['rva'] = item['target']['rva']
            providers[item['provider']].append(row)
        if providers:
            result[name] = providers
    return result


def _split(blockers):
    gaps = [b for b in blockers if b['kind'] not in PLACEMENT_KINDS]
    return gaps, [b for b in blockers if b['kind'] in PLACEMENT_KINDS]


def inventory(exe, artifacts=(), providers=()):
    """Report static closure of any EXE. Adjacent artifacts shadow same-named providers."""
    exe = _real(exe)
    header = validate_exe(exe)
    root = closure._module(exe.name)
    granted, files, shadowed = {}, [], []
    for source, paths in (('exe', [exe]), ('local', artifacts), ('provider', providers)):
        for path in dict.fromkeys(map(_real, paths)):
            row = _describe(path, source)
            files.append(row)
            name = path.name.lower()
            previous = granted.get(name)
            if previous and source == 'provider' and previous[1] != 'provider':
                shadowed.append(str(path))
            elif previous:
                raise ValueError(f'ambiguous module {name}: {previous[0]}, {path}')
            elif closure._MODULE.fullmatch(name):
                granted[name] = path, source

    paths = {name: path for name, (path, _) in granted.items()}
    out = os.path.commonpath([path.parent for path in paths.values()])
    grants = [path.relative_to(out) for path in paths.values()]
    stems = {Path(name).stem: name for name in paths}
    local = [name for name, (_, source) in granted.items() if source == 'local']

    def plan(roots, bind_delay):
        return closure.plan_closure(
            out, roots, grants, base=USER_BASE, limit=USER_LIMIT,
            placements={root: header['preferred_base']}, bind_delay=bind_delay,
            eager_forwarders=False)

    eager = plan([root], False)
    full = plan([root, *local], True)
    reached = list(eager['images'])
    extra = [name for name in full['images'] if name not in eager['images']]
    gaps, placement = _split(eager['blockers'])
    more_gaps, more_placement = _split(full['blockers'])
    return {
        'exe': str(exe),
        'files': files,
        'shadowed_providers': shadowed,
        'eager': {
            'modules': {name: str(paths[name]) for name in reached},
            'imports': _imports(eager, stems, reached, 'imports'),
            'gaps': gaps,
            'hypothetical_placement_errors': placement,
        },
        'delay_imports': _imports(full, stems, reached, 'delay_imports'),
        'optional': {
            'unreached_local': [name for name in local if name not in eager['images']],
            'modules': {name: str(paths[name]) for name in extra},
            'imports': _imports(full, stems, extra, 'imports'),
            'delay_imports': _imports(full, stems, extra, 'delay_imports'),
        },
        # Gaps beyond the eager ones, from delay imports and unreached local DLLs.
        'non_eager_gaps': [gap for gap in more_gaps if gap not in gaps],
        'non_eager_hypothetical_placement_errors': [
            error for error in more_placement if error not in placement],
        'unverified': UNVERIFIED,
    }


def audio_lookup(report):
    """Summarize audio DLL imports and files already present in an inventory() report."""
    sources = {}
    for row in report['files']:  # Bin64 files precede the providers they shadow.
        sources.setdefault(Path(row['path']).name.lower(), row['source'])
    eager, optional = report['eager'], report['optional']
    edges = [(reach, importer, provider, rows)
             for reach, table in (('eager', eager['imports']),
                                  ('delay', report['delay_imports']),
                                  ('optional', optional['imports']),
                                  ('optional-delay', optional['delay_imports']))
             for importer, providers in table.items() for provider, rows in providers.items()]

    apis = {}
    for api, pattern in AUDIO_APIS.items():
        imports = []
        for reach, importer, provider, rows in edges:
            if not re.fullmatch(pattern, provider):
                continue
            symbols, gaps = defaultdict(list), []
            for row in rows:
                symbols[row['status']].append(row['symbol'])
                if 'gap' in row and row['gap'] not in gaps:
                    gaps.append(row['gap'])
            imports.append({'importer': importer, 'importer_source': sources[importer],
                            'reach': reach, 'provider': provider,
                            'symbols': symbols, 'gaps': gaps})
        files = [row for row in report['files']
                 if re.fullmatch(pattern, Path(row['path']).name.lower())]
        if any(row['importer_source'] != 'provider' for row in imports):
            status = 'imported'
        elif imports:
            status = 'imported-by-provider-only'
        else:
            status = 'file-only' if files else 'absent'
        apis[api] = {'status': status, 'imports': imports, 'files': files}
        if api in AUDIO_NOTES:
            apis[api]['note'] = AUDIO_NOTES[api]

    dynamic = defaultdict(set)
    for _, importer, _, rows in edges:
        names = DYNAMIC_LOOKUPS.intersection(row['symbol'] for row in rows)
        if names and sources[importer] != 'provider':
            dynamic[importer] |= names
    return {
        'apis': apis,
        'dynamic_lookups': {
            'note': 'these Bin64 modules can load DLLs at runtime; targets are unknown, so '
                    'file-only or absent does not mean unused',
            'modules': {name: sorted(names) for name, names in dynamic.items()},
        },
        # Their imports could not be read, so nothing above accounts for them.
        'uninspected_bin64': [name for name, source in sources.items() if source != 'provider'
                              and name not in eager['modules']
                              and name not in optional['modules']],
    }


def _engine_path():
    engine = str(REPO / 'harness/nt-host/engine')
    if engine not in sys.path:
        sys.path.append(engine)


def _desktop(cache):
    """Return exactly the DLL grants the NT desktop projects from an engine cache."""
    _engine_path()
    from native import desktop_providers  # needs user/nt/modules, added above
    return desktop_providers(_real(cache))


@contextmanager
def _environment(**settings):
    """Temporarily set environment variables, or unset those given as None."""
    def apply(values):
        for name, value in values.items():
            if value is None:
                os.environ.pop(name, None)
            else:
                os.environ[name] = value

    saved = {name: os.environ.get(name) for name in settings}
    apply(settings)
    try:
        yield
    finally:
        apply(saved)


@contextmanager
def _split_native(engine_cache):
    """Provide native.py as build.sh runs it for an external program.

    That is always with the split client tree, whatever the caller's own
    environment selects.
    """
    _engine_path()
    with _environment(RBT_NT_DESKTOP_SPLIT='1', RBT_ENGINE_CACHE=str(engine_cache),
                      NT_CAPDLLS=None, NT_PUZZLES=None):
        import native
        if native.CAPDLLS:
            raise ValueError('native.py was already loaded with NT_CAPDLLS=1')
        yield native


def launch_profile(cache, engine_cache):
    """Return (system DLL paths, files left for one external program, boot volume file limit).

    This is what build.sh projects for an external program. The files left are
    for the EXE, its DLLs and data; native.py already deducted all others.
    """
    with _split_native(engine_cache) as native:
        return native.desktop_providers(_real(cache)), native.desktop_external_capacity(), native.MEDIA_FILE_MAX


def _common_controls_profile(cache, engine_cache, provided):
    """Return native.py's verified common-controls profile, which must describe the projected DLL."""
    with _split_native(engine_cache) as native:
        profile = native.common_controls_profile(_real(cache))
    image = provided.get(COMMON_CONTROLS_IMAGE)
    if image is None or profile['image'] != str(image):
        raise ValueError(f'the common-controls profile is for {profile["image"]}, but the desktop projects {image}')
    return profile


class _ManifestTree(ElementTree.TreeBuilder):
    def doctype(self, name, pubid, system):
        raise ValueError('document type declarations are not accepted')


def _parse_manifest(data):
    if len(data) > MANIFEST_MAX:
        raise ValueError(f'manifest exceeds {MANIFEST_MAX} bytes')
    parser = ElementTree.XMLParser(target=_ManifestTree())
    try:
        parser.feed(data)
        root = parser.close()
    except (ElementTree.ParseError, LookupError) as error:
        raise ValueError(f'invalid manifest XML: {error}') from error
    if root.tag != f'{ASM}assembly' or root.get('manifestVersion') != '1.0':
        raise ValueError('not a version 1.0 assembly manifest')
    return root


def _attributes(element):
    """Return attributes by lowercase name; raise ValueError if two differ only in case."""
    result = {}
    for name, value in element.attrib.items():
        if name.lower() in result:
            raise ValueError(f'ambiguous attribute {name!r}')
        result[name.lower()] = value
    return result


def _identity(element):
    return {name: value.lower() for name, value in _attributes(element).items()}


def _identity_errors(identity):
    errors = [f'{name} is {identity.get(name)!r}, not {value!r}'
              for name, value in CRT_IDENTITY.items() if identity.get(name) != value]
    if identity.get('language', '*') not in ('', '*', 'neutral'):
        errors.append(f'language is {identity["language"]!r}, not neutral')
    return errors


def read_crt_manifest(path):
    """Return {DLL name: file element}; raise ValueError unless this is the CRT's manifest."""
    if path.name.lower() != CRT_MANIFEST:
        raise ValueError(f'the file must be named Microsoft.VC80.CRT.manifest, not {path.name}')
    with open(path, 'rb') as source:
        root = _parse_manifest(source.read(MANIFEST_MAX + 1))
    identities = root.findall(f'{ASM}assemblyIdentity')
    if len(identities) != 1:
        raise ValueError(f'expected one assembly identity, found {len(identities)}')
    if errors := _identity_errors(_identity(identities[0])):
        raise ValueError(f'wrong assembly identity: {"; ".join(errors)}')
    if root.find(f'{ASM}dependency') is not None:
        raise ValueError('the CRT manifest must not depend on other assemblies')
    files = {}
    for element in root.findall(f'{ASM}file'):
        name = element.get('name', '').lower()
        if not CRT_DLL.fullmatch(name) or name in files:
            raise ValueError(f'unexpected or duplicate CRT file {name!r}')
        if 'loadfrom' in _attributes(element):
            raise ValueError(f'{name}: loadFrom redirection is not accepted')
        files[name] = element
    return files


def _common_controls_version(dependency, assemblies):
    """Return the installed common-controls version for a supported dependentAssembly element, or None."""
    # Only a sole, empty identity is supported: no redirects, policy or other content.
    if len(dependency) != 1 or dependency.attrib or len(dependency[0]):
        return None
    identity = dependency[0]
    if any((text or '').strip() for text in (dependency.text, identity.text, identity.tail)):
        return None
    fields = {'language': '*', **identity.attrib}
    # The loader compares attribute names, and the value of type, case-sensitively.
    if (fields.keys() != COMMON_CONTROLS_REFERENCE.keys() or fields['type'] != 'win32'
            or any(value.lower() not in COMMON_CONTROLS_REFERENCE[name] for name, value in fields.items())):
        return None
    version = COMMON_CONTROLS_VERSIONS[fields['version']]
    return version if version in assemblies else None


def _assembly_requests(path, assemblies=None):
    """Return (identity, common-controls version or None) for each request in an image's own manifest.

    Only a request that the loader would find has a version, which is one of assemblies.
    """
    resource = 1 if path.suffix.lower() == '.exe' else 2  # The IDs the loader uses.
    with pefile.PE(str(path), fast_load=True) as pe:
        pe.parse_data_directories(directories=[2])
        table = getattr(pe, 'DIRECTORY_ENTRY_RESOURCE', None)
        if table is None:
            if pe.OPTIONAL_HEADER.DATA_DIRECTORY[2].Size:
                raise ValueError('unreadable resource directory')
            return []
        found = [language.data.struct
                 for kind in table.entries if kind.id == 24  # RT_MANIFEST
                 for item in kind.directory.entries if item.id == resource
                 for language in item.directory.entries]
        if len(found) > 1:
            raise ValueError(f'{len(found)} manifests with resource ID {resource}')
        if not found:
            return []
        data = pe.get_data(found[0].OffsetToData, found[0].Size)
        if len(data) != found[0].Size:
            raise ValueError('truncated manifest resource')
    requests, root = [], _parse_manifest(data)
    direct = set(root.findall(f'{ASM}dependency/{ASM}dependentAssembly')) if assemblies else ()
    for dependency in root.iter(f'{ASM}dependentAssembly'):
        identities = dependency.findall(f'{ASM}assemblyIdentity')
        if len(identities) != 1:
            raise ValueError('a dependent assembly needs exactly one identity')
        request, version = _identity(identities[0]), None
        if dependency in direct and request.get('name') == COMMON_CONTROLS_NAME:
            version = _common_controls_version(dependency, assemblies)
        requests.append((request, version))
    return requests


def _declared_digests(element):
    """Return (source, algorithm, hex digest) rows; raise ValueError if any cannot be verified."""
    rows, attributes = [], _attributes(element)
    if attributes.keys() & {'hash', 'hashalg'}:
        rows.append(('hash attribute', attributes.get('hashalg', 'sha1').lower(),
                     attributes.get('hash', '').lower()))
    for holder in element.iter():
        methods, values = holder.findall(f'{DSIG}DigestMethod'), holder.findall(f'{DSIG}DigestValue')
        if not methods and not values and holder.tag.rpartition('}')[2].lower() != 'hash':
            continue
        if len(methods) != 1 or len(values) != 1 or len(values[0]):
            raise ValueError('a hash element needs exactly one digest method and value')
        if any(transform.get('Algorithm') != WHOLE_FILE for transform in holder.iter(f'{DSIG}Transform')):
            raise ValueError('unsupported hash transform')
        method = methods[0].get('Algorithm')
        try:
            digest = base64.b64decode(''.join((values[0].text or '').split()), validate=True).hex()
        except ValueError as error:
            raise ValueError(f'DigestValue is not base64: {error}') from error
        rows.append(('DigestValue', DIGEST_METHODS.get(method, method), digest))
    for source, algorithm, digest in rows:
        if algorithm not in DIGEST_LENGTHS:
            raise ValueError(f'{source}: unsupported algorithm {algorithm!r}')
        if not re.fullmatch(f'[0-9a-f]{{{DIGEST_LENGTHS[algorithm]}}}', digest):
            raise ValueError(f'{source}: malformed {algorithm} digest {digest!r}')
    return rows


def _digest_evidence(path, element):
    """Compare a CRT file with every digest its entry declares. Return (evidence, problem or None)."""
    try:
        declared = _declared_digests(element)
    except ValueError as error:
        return 'unverifiable', str(error)
    if not declared:
        return 'not declared', None
    hashes = {algorithm: hashlib.new(algorithm) for _, algorithm, _ in declared}
    with open(path, 'rb') as source:
        while chunk := source.read(1 << 20):
            for state in hashes.values():
                state.update(chunk)
    actual = {algorithm: state.hexdigest() for algorithm, state in hashes.items()}
    wrong = [f'{source} is {digest}, but the file has {algorithm} {actual[algorithm]}'
             for source, algorithm, digest in declared if digest != actual[algorithm]]
    return ('no match', '; '.join(wrong)) if wrong else ('match', None)


def _activation(images, private, manifest, main, common_controls=None):
    """Check the CRT manifest against its consumers. Return (report, findings).

    The DX9 client always needs the manifest, and main's own request for it,
    even if no selected image imports the CRT. Only with a verified
    common_controls profile are references to its assemblies supported.
    """
    findings, consumers, needed, bindings = [], {}, set(), {}
    assemblies = common_controls['assemblies'] if common_controls else None
    for name, path in private.items():
        if name not in images:
            continue  # Unreadable, which is a finding of its own.
        needs = {row['provider'] for table in ('imports', 'delay_imports')
                 for row in images[name][table] if CRT_DLL.fullmatch(row['provider'])}
        needed |= needs
        try:
            requests = _assembly_requests(path, assemblies)
        except (AttributeError, ValueError, pefile.PEFormatError) as error:
            findings.append({'kind': 'invalid-embedded-manifest', 'module': name, 'reason': str(error)})
            requests = None
        if assemblies and requests:
            bound = {version for _, version in requests if version}
            if len(bound) == 1:  # One image cannot use both versions.
                bindings[name], = bound
        asked = False
        for request, version in requests or ():
            if version and name in bindings:
                continue
            if request.get('name') != CRT_IDENTITY['name']:
                findings.append({'kind': 'unsupported-assembly-request', 'module': name, 'request': request})
                continue
            asked = True
            # In a reference, never a definition, the loader reads exactly '*' as its own architecture.
            if request.get('processorarchitecture') == '*':
                request['processorarchitecture'] = 'amd64'
            if errors := _identity_errors(request):
                findings.append({'kind': 'mismatched-crt-request', 'module': name, 'reason': '; '.join(errors)})
        # The CRT's own DLLs find each other as members of one assembly.
        must_ask = name == main or needs and not CRT_DLL.fullmatch(name)
        if must_ask and not asked and requests is not None:
            findings.append({'kind': 'missing-crt-request', 'module': name, 'needs': sorted(needs)})
        if needs or asked:
            consumers[name] = {'files': sorted(needs), 'own_request': asked}

    report = {'manifest': str(manifest) if manifest else None, 'consumers': consumers, 'files': {}}
    if common_controls:
        report['common_controls'] = {**common_controls, 'bindings': bindings}
    if manifest is None:
        findings.append({'kind': 'missing-crt-manifest', 'module': CRT_MANIFEST})
        return report, findings
    try:
        files = read_crt_manifest(manifest)
    except ValueError as error:
        findings.append({'kind': 'invalid-crt-manifest', 'path': str(manifest), 'reason': str(error)})
        return report, findings
    granted = {name for name in private if CRT_DLL.fullmatch(name)}
    findings += [{'kind': 'unbound-crt-file', 'module': name, 'reason': 'the manifest does not list it'}
                 for name in sorted((needed | granted) - files.keys())]
    # The assembly may list files that nobody needs. Those are neither granted nor checked.
    for name, element in files.items():
        digest, problem = _digest_evidence(private[name], element) if name in granted else (None, None)
        report['files'][name] = {'granted': name in granted, 'digest': digest}
        if problem:
            kind = 'unverifiable-crt-digest' if digest == 'unverifiable' else 'crt-digest-mismatch'
            findings.append({'kind': kind, 'module': name, 'path': str(private[name]), 'reason': problem})
    return report, findings


def _missing_activation_exports(plan, system, private):
    """Report required exports of the projected DLLs that are absent or forward to nothing."""
    findings, images = [], plan['images']
    for module, symbols in ACTIVATION_EXPORTS.items():
        exports, unresolved = {}, {}
        if module in images and module in system and module not in private:  # So the planner could read it.
            exports = closure._read_image(system[module], Path(module)).exports
            broken = {row['symbol']: plan['blockers'][row['blocker']]
                      for row in images[module]['forwarders'] if row['target'] is None}
            unresolved = {symbol: broken[symbol] for symbol in symbols
                          if symbol in broken and broken[symbol]['kind'] not in PLACEMENT_KINDS}
        if missing := [symbol for symbol in symbols if symbol not in exports or symbol in unresolved]:
            finding = {'kind': 'missing-activation-support', 'module': module, 'symbols': missing}
            if unresolved:
                finding['unresolved_forwarders'] = unresolved
            findings.append(finding)
    return findings


def private_grants(bin64, explicit):
    """Return the DLLs beside the EXE and the explicitly granted ones, each as {name: path}."""
    _engine_path()
    import app
    local, extra = {}, {}
    for path in _flat(bin64, {'.dll'}):
        if other := local.get(path.name.lower()):
            raise ValueError(f'ambiguous local DLLs: {other}, {path}')
        local[path.name.lower()] = path
    for path in explicit:
        if not path.is_absolute():
            raise ValueError(f'--dll must be absolute: {path}')
        path = _real(path)
        name = path.name.lower()
        if not path.is_file() or not app._image_name(name, '.dll'):
            raise ValueError(f'--dll is not a DLL file: {path}')
        # The engine's spooler exception is for explicit grants only. Do not
        # discover drivers in Bin64, or let a grant shadow a local namesake.
        beside = _child(bin64, name) if name == app.SPOOLER_DLL else local.get(name)
        if name in extra or beside not in (None, path):
            raise ValueError(f'ambiguous DLL {name}: {extra.get(name) or beside}, {path}')
        extra[name] = path
    if 'd3d9.dll' not in extra:
        raise ValueError('a first-party d3d9.dll must be granted with --dll')
    return local, extra


def _export_table(path):
    """Return the name that an image's export table gives it, or None, and its exported names."""
    with pefile.PE(str(path), fast_load=True) as pe:
        pe.parse_data_directories(directories=[0])
        table = getattr(pe, 'DIRECTORY_ENTRY_EXPORT', None)
        if table is None:
            return None, set()
        own = pe.get_string_at_rva(table.struct.Name) or b''
        return own.decode('ascii', 'replace').lower() or None, {symbol.name for symbol in table.symbols}


def _substitutions(dlls, local, extra, install, reactos, images):
    """Report selected DLLs that nobody approved, or that are not the DLL they are named after."""
    findings = []
    for path in dlls:
        name, reasons = path.name.lower(), []
        if name in CLIENT_IMAGES:
            if path != local.get(name):
                reasons.append('this client image must come from Bin64')
        elif name not in extra:
            findings.append({'kind': 'ungranted-local-dll', 'module': name, 'path': str(path)})
        elif name in images:  # Otherwise unreadable, which is a finding of its own.
            own, symbols = _export_table(path)
            if own != name:
                reasons.append(f'its export table calls it {own}' if own else 'no export table names it')
            if name == 'd3d9.dll':
                if any(path.is_relative_to(tree) for tree in (install, *reactos)):
                    reasons.append('d3d9.dll must be first-party, not from the install or ReactOS')
                if any(row['provider'] == 'wined3d.dll' for row in images[name]['imports']):
                    reasons.append('Wine d3d9.dll is not accepted')
                if b'Direct3DCreate9' not in symbols:
                    reasons.append('it does not export Direct3DCreate9')
        findings +=[{'kind': 'unapproved-substitution', 'module': name, 'path': str(path), 'reason': reason}
                     for reason in reasons]
    return findings


def _closure_findings(plan, private, local):
    """Return (findings, modules that only optional system features lack)."""
    needed = defaultdict(list)
    for name, record in plan['images'].items():
        # A delay import or unused forwarder of a system DLL is an optional
        # feature. Those of the selected images have to resolve as well.
        for table in ('imports', 'delay_imports', 'forwarders') if name in private else ('imports',):
            for row in record[table]:
                if row['target'] is None:
                    wanted = (f'forwards {row["symbol"]} to {row["forwarder"]}' if table == 'forwarders'
                              else f'needs {row["provider"]}!{row["symbol"]}')
                    needed[row['blocker']].append(f'{name} {wanted}')
    findings, optional = [], set()
    for index, blocker in enumerate(plan['blockers']):
        module = blocker['module']
        if blocker['kind'] in PLACEMENT_KINDS:
            continue
        # The roots are the private images and, if opted in, the common controls.
        if index not in needed and (module not in plan['roots'] or module in plan['images']):
            optional.add(module)
            continue
        finding = {**blocker, 'required_by': needed.get(index, [])}
        if module in local and module not in private:
            finding['in_install'] = str(local[module])  # Needs an explicit grant.
        findings.append(finding)
    return findings, sorted(optional)


def _import_counts(images, names):
    """Count the distinct symbols that these images import from each provider."""
    symbols = defaultdict(set)
    for name in names:
        if name in images:
            for table in ('imports', 'delay_imports'):
                for row in images[name][table]:
                    symbols[row['provider']].add(row['symbol'])
    return {provider: len(found) for provider, found in sorted(symbols.items())}


def _check_launch_files(exe, dlls, manifest):
    """Apply the image build's own checks to exactly the files it would be given."""
    _engine_path()
    import app
    data = [manifest] if manifest else []
    if colon := next((path for path in (*dlls, *data) if ':' in str(path)), None):
        raise ValueError(f'path must not contain a colon: {colon}')
    images = (app._file('RBT_NT_APP', str(exe), '.exe'),
              *(app._file('RBT_NT_DLLS', str(path), '.dll') for path in dlls))
    files = tuple(app._file('RBT_NT_DATA', str(path)) for path in data)
    app._check(app.External(images, files, '', app.SYSTEM, False), 'RBT_NT_DLLS', 'RBT_NT_DATA', 'RBT_NT_CWD')


def _image_type_findings(images, private, main):
    """Report selected images that are not DLLs, apart from main, or not user mode."""
    _engine_path()
    # native.py reads these when imported. As in launch_profile, the caller's must not matter.
    with _environment(NT_CAPDLLS=None, NT_PUZZLES=None):
        from native import _user_subsystem
    findings = []
    for name, path in private.items():
        if name not in images:
            continue  # Unreadable, which is a finding of its own.
        with pefile.PE(str(path), fast_load=True) as pe:
            if name != main and not pe.is_dll():
                findings.append({'kind': 'not-a-dll', 'module': name, 'path': str(path)})
            try:
                _user_subsystem(name, pe)
            except ValueError as error:
                findings.append({'kind': 'unsupported-subsystem', 'module': name, 'path': str(path),
                                 'reason': str(error)})
    return findings


def launch_gate(install, bin64, exe, explicit, manifest, system, room, reactos=(), *, common_controls=None):
    """Statically check everything a DX9 launch would be given. This runs nothing.

    explicit and manifest are the --dll and --manifest grants. system lists the
    DLLs the desktop projects, and room is how many more files its boot volume
    holds. reactos lists trees that must not supply d3d9.dll. common_controls
    opts in to the side-by-side common controls: it holds launch_profile's
    arguments, from which this obtains the verified profile itself. Invalid
    grants or an unverified profile raise an error; anything wrong with valid
    ones is in 'findings', and 'passed' means only that there are none.
    """
    validate_exe(exe)
    if manifest:
        if not manifest.is_absolute():
            raise ValueError(f'--manifest must be absolute: {manifest}')
        manifest = _real(manifest)
    local, extra = private_grants(bin64, explicit)
    main = exe.name.lower()
    granted = {main: exe} | {name: path for name, path in local.items()
                             if closure._MODULE.fullmatch(name)} | extra

    findings, provided = [], {}
    for path in dict.fromkeys(system):
        name = path.name.lower()
        if name in provided:
            raise ValueError(f'ambiguous system DLL {name}: {provided[name]}, {path}')
        if name in granted:
            findings.append({'kind': 'desktop-provider-collision', 'module': name,
                             'local': str(granted[name]), 'provider': str(path)})
        if path.is_file():
            provided[name] = _real(path)
        else:
            findings.append({'kind': 'missing-system-provider', 'module': name, 'path': str(path)})
    profile = _common_controls_profile(*common_controls, provided) if common_controls else None

    def plan(images, roots, full):
        paths = images.values()
        out = os.path.commonpath([path.parent for path in paths])
        return closure.plan_closure(out, roots, [path.relative_to(out) for path in paths],
                                    base=USER_BASE, limit=USER_LIMIT, bind_delay=full, eager_forwarders=full)

    # Only eager imports of private images select further DLLs of the install, so
    # this first plan has no system DLLs. Needs of a system DLL, a delay import or
    # an unused forwarder never grant a file by themselves; they become findings.
    runtime = [name for name in granted if name.startswith('cry') and not ALTERNATIVES.search(name)]
    eager = plan(granted, [main, *runtime, *extra], False)
    reached = eager['images'].keys() | {blocker['module'] for blocker in eager['blockers']}
    private = {name: path for name, path in sorted(granted.items()) if name in reached}
    dlls = [path for name, path in private.items() if name != main]
    _check_launch_files(exe, dlls, manifest)  # Before anything opens the manifest.
    roots = list(private)
    if profile:  # A manifest can request the common controls for a DLL that is only loaded at run time.
        roots.append(COMMON_CONTROLS_IMAGE)
    full = plan(provided | private, roots, True)
    images = full['images']

    findings += [{'kind': 'missing-client-image', 'module': name,
                  'in_install': str(local[name]) if name in local else None}
                 for name in CLIENT_IMAGES if name not in private]
    closure_findings, optional = _closure_findings(full, private, local)
    findings += closure_findings
    findings += _image_type_findings(images, private, main)
    findings += _substitutions(dlls, local, extra, install, reactos, images)
    activation, activation_findings = _activation(images, private, manifest, main, profile)
    findings += activation_findings
    findings += _missing_activation_exports(full, provided, private)

    files = len(private) + bool(manifest)
    if files > room:
        findings.append({'kind': 'boot-volume-file-limit', 'files': files, 'available': room})
    # A client image is part of the game even if --dll also names it.
    game = [name for name in private if name in CLIENT_IMAGES or name not in extra]
    return {
        'status': 'blocked' if findings else 'passed',
        'findings': findings,
        'exe': str(exe),
        'private_dlls': [str(path) for path in dlls],
        # Eager imports of the private images that no private image provides.
        'expected_from_system': sorted({row['provider'] for image in eager['images'].values()
                                        for row in image['imports']} - private.keys()),
        'absent_likely_runtime_dlls': [name for name in RUNTIME_HINTS
                                       if name not in private and not ALTERNATIVES.search(name)],
        'manifest': str(manifest) if manifest else None,
        'system_modules': [name for name in images if name not in private],
        'activation': activation,
        'boot_volume_files': {
            'needed': files, 'available': room,
            'note': 'number of files only (EXE, DLLs and manifest); raw bytes and placement are unverified'},
        # Distinct symbols per provider: of the EXE alone, then of all game images including it.
        'imports': {'exe': _import_counts(images, [main]), 'game_modules': _import_counts(images, game)},
        'fixed_base_images': {name: hex(images[name]['preferred_base']) for name in private
                              if name in images and images[name]['relocations_stripped']},
        'system_optional_gaps': optional,
        'unverified': [*GATE_UNVERIFIED, COMMON_CONTROLS_UNVERIFIED] if profile else GATE_UNVERIFIED,
    }


def crysis_report(root, providers=(), desktop=()):
    """Inventory an install. A local DLL named like a desktop grant blocks launch."""
    install, bin64, exe = locate(root)
    local = _flat(bin64, {'.dll'})
    desktop = list(desktop)
    report = inventory(exe, local, [*providers, *desktop])
    names = {path.name.lower() for path in local}
    game = _child(install, 'Game')
    adjacent = {path.name.lower(): path for path in (exe, *local)}
    report['launch_blockers'] = [
        {'kind': 'desktop-provider-collision', 'module': path.name.lower(),
         'local': str(adjacent[path.name.lower()]), 'provider': str(path)}
        for path in dict.fromkeys(desktop) if path.name.lower() in adjacent]
    report['install_root'] = str(install)
    report['audio'] = audio_lookup(report)
    report['hints'] = {
        'game_data_dir': str(game) if game and game.is_dir() else None,
        'benchmark_scripts_not_run': [
            str(path) for directory in (install, bin64) for path in _flat(directory, {'.bat'})
            if 'bench' in path.name.lower()],
        'runtime_modules': {name: {'present': name in names, 'note': note}
                            for name, note in RUNTIME_HINTS.items()},
    }
    return report


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('install_root', type=Path, metavar='INSTALL_ROOT',
                        help='Crysis install directory, or its Bin64 directory')
    parser.add_argument('--provider-dir', type=Path, action='append', default=[], metavar='DIR',
                        help='grant the DLL/DRV files directly in DIR, not subdirectories '
                             '(repeatable)')
    parser.add_argument('--provider', type=Path, action='append', default=[], metavar='PATH',
                        help='grant one provider file (repeatable)')
    parser.add_argument('--desktop-cache', type=Path, metavar='CACHE',
                        help='also grant exactly the DLLs the NT desktop projects from this '
                             'engine cache; a game-local file with the same name is reported '
                             'in launch_blockers')
    args = parser.parse_args(argv)
    try:
        providers = [path for directory in args.provider_dir
                     for path in _flat(_real(directory), {'.dll', '.drv'})]
        desktop = _desktop(args.desktop_cache) if args.desktop_cache else []
        report = crysis_report(args.install_root, providers + args.provider, desktop)
    except (ImportError, OSError, ValueError) as error:
        print(f'crysis_inventory: {error}', file=sys.stderr)
        return 2
    json.dump(report, sys.stdout, indent=2)
    print()
    return 1 if report['eager']['gaps'] or report['launch_blockers'] else 0


if __name__ == '__main__':
    sys.exit(main())
