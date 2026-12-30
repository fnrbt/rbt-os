#!/usr/bin/env python3
"""Run file and Direct3D calls of one SDK client on the side facades, beside the desktop's own ntdll.dll.

usage: RBT_NT_CACHE=/abs/cache RBT_NT_DESKTOP_SPLIT=1 RBT_ENGINE_CACHE=$RBT_NT_CACHE/engine-amd64 \\
       RBT_GPU_SRC=/abs/rbt-gpu/src PYTHONPATH=$RBT_NT_CACHE/pefile.whl \\
       /usr/bin/python3 -B combined.py OUT

Run it after test.sh and graphics/test.sh, whose unchanged client objects it links into one DLL.
Every desktop DLL is granted, and the production planner, linker and projection place what the client
reaches. The real file service and a physical GPU answer every call. Its own files go to a private
directory in OUT, which it removes; dotnet and the GPU driver keep their usual caches.
"""
from contextlib import ExitStack
import ctypes
from ctypes import addressof, c_uint64
import hashlib
from pathlib import Path
import sys
from tempfile import TemporaryDirectory

import pefile

# Those beside this file. closure_test MUST precede loader, which prepends user/nt/modules to the
# module path: that directory has a different closure_test.py.
import publish
import closure_test as ct
import loader
from files import abi_test as files
from graphics import vertices

CLIENT = 'tutorial.dll'
UPSTREAM = 'ntdll.dll', 'RtlCompareMemory'  # Stateless, in a desktop DLL that needs no initialization.
SIDES = {dll: publish.SIDE_PREFIX + dll for dll in ('kernel32.dll', 'ntdll.dll', 'd3d9.dll')}
OBJECT_IMPORTS = {('rbt_kernel32.dll', 'ReadFile'), ('rbt_d3d9.dll', 'Direct3DCreate9')}  # Of the SDK objects.
SELECTED = OBJECT_IMPORTS | {('rbt_kernel32.dll', 'WriteFile'), ('rbt_kernel32.dll', 'CloseHandle'),
                             ('rbt_ntdll.dll', 'NtReadFile'), ('rbt_ntdll.dll', 'NtWriteFile'),
                             ('rbt_ntdll.dll', 'NtClose')}
SIZE = vertices.VERTICES_BYTES
STALE_COLOR = 0xff102030  # Not in the tutorial's image, so pixels that a draw did not replace show.

check, equal = ct.check, files.equal


def build_client(out, work):
    """Link both SDK objects against the published import libraries, plus one import of the desktop's.

    Imports that neither object makes are forced. Those that they do make must come from them.
    """
    builder = publish.Builder(work)
    builder.dlltool(UPSTREAM[0], 'upstream.lib', '-l', [f'{UPSTREAM[1]} DATA'])
    forced = [symbol for _, symbol in sorted(SELECTED - OBJECT_IMPORTS)] + [UPSTREAM[1]]
    image = builder.link(
        CLIENT, '/subsystem:windows', '/opt:ref',
        '/export:InitD3D=_Z7InitD3DP6HWND__', '/export:InitVB=_Z6InitVBv',
        '/export:Render=_Z6Renderv', '/export:Cleanup=_Z7Cleanupv',
        '/export:g_pVB,DATA', '/export:g_pd3dDevice,DATA', '/export:g_pD3D,DATA', '/export:read_all',
        *(f'/include:__imp_{symbol}' for symbol in forced),
        str(out / 'vertices/methods.obj'), str(out / 'avi_reader.obj'),
        *(str(out / publish.library(side)) for side in SIDES.values()), 'upstream.lib')
    imports = image.imports()
    ct.same(f'{CLIENT}: imports', set(imports), SELECTED | {UPSTREAM})
    equal(f'{CLIENT}: import count', len(imports), len(SELECTED) + 1)


class Side:
    """The image as the existing tests see it: their logical DLL names mean the side facades.

    A side facade is called only through the client's bound IAT slots; a function that the client
    does not import is an error. The client and rbt_nt.dll are called through their exports.
    """

    def __init__(self, image):
        self.image = image
        client = image.plan['images'][CLIENT]
        self.slots = {(patch['provider'], patch['symbol']):
                      c_uint64.from_address(client['base'] + patch['iat_rva']).value
                      for patch in client['imports']}

    @staticmethod
    def _physical(module):
        return CLIENT if module == 'avi_reader.dll' else SIDES.get(module, module)

    def address(self, module, symbol):
        return self.image.address(self._physical(module), symbol)

    def call(self, module, symbol, *args):
        module = self._physical(module)
        if module in SIDES.values():
            if (module, symbol) not in self.slots:
                raise LookupError(f'{CLIENT} has no IAT slot for {module}!{symbol}')
            return loader.win64(self.slots[module, symbol], *args)
        return self.image.call(module, symbol, *args)

    def matching(self, a, b, count=SIZE):
        """The desktop's RtlCompareMemory: how many leading bytes are equal."""
        return loader.win64(self.slots[UPSTREAM], a, b, count)


def check_slots(side, desktop_ntdll):
    """Require each bound slot to hold our implementation, or the desktop's own unmodified code."""
    image = side.image
    client = image.plan['images'][CLIENT]
    ct.same('bound slots', set(side.slots), SELECTED | {UPSTREAM})
    # side.slots would hide a second slot for the same import.
    equal('bound slot count', len({patch['iat_rva'] for patch in client['imports']}), len(SELECTED) + 1)
    equal('import count', len(client['imports']), len(SELECTED) + 1)
    check(not client['delay_imports'], f'{CLIENT}: unexpected delay imports')
    for dll, symbol in SELECTED:
        equal(f'slot of {dll}!{symbol}', side.slots[dll, symbol],
              image.address(publish.CANONICAL, publish.PREFIX + symbol))

    record = image.plan['images'][UPSTREAM[0]]
    equal('desktop ntdll.dll', image.out / record['path'], desktop_ntdll)
    # Parse the file independently of the planner.
    with pefile.PE(str(desktop_ntdll)) as pe:
        rva, = (entry.address for entry in pe.DIRECTORY_ENTRY_EXPORT.symbols
                if entry.name == UPSTREAM[1].encode())
        code = pe.get_data(rva, 16)
    address = side.slots[UPSTREAM]
    equal(f'slot of {"!".join(UPSTREAM)}', address, record['base'] + rva)
    equal(f'code of {"!".join(UPSTREAM)}', ctypes.string_at(address, len(code)), code)


def unbound(side, api, handle):
    """Nothing works before bootstrap, except the desktop's stateless function."""
    with api.serves():
        status, data = api.nt_read(handle, 16)
        files.error_status('NtReadFile before bootstrap', status)
        equal('data before bootstrap', data, b'')
        result, buffer = api.consume(handle, 16)
        files.failed_consumer('read_all before bootstrap', result)
        buffer.filled(0)
    equal('Direct3DCreate9 before bootstrap',
          side.call('d3d9.dll', 'Direct3DCreate9', vertices.SDK_VERSION), 0)
    equal('RtlCompareMemory before bootstrap', side.matching(buffer.at, buffer.at, 16), 16)


def bootstrap(side, api, provider, submit, transact, last_error):
    """Grant each lane once, refusing repeated grants and a frame that aliases the other storage."""
    vertices.check_binding(side, provider, submit)
    equal('second render grant', side.call('rbt_nt.dll', 'rbt_env_render', submit,
                                           addressof(vertices.scratch), vertices.SCRATCH_BYTES), -1)

    def start(frame):
        return side.call('rbt_nt.dll', 'rbt_env_start', transact, frame, last_error)

    with api.serves():
        equal('start with the frame in the scratch', start(addressof(vertices.scratch)), -1)
        equal('start with the frame in the D3D region', start(addressof(vertices.region)), -1)
        equal('start', start(addressof(api.frame)), 0)
        equal('second start', start(addressof(api.frame)), -1)


def create(tutorial):
    vertices.init_device(tutorial)
    vertices.succeed('InitVB', tutorial.call('InitVB'))
    vertices.check_vtable('vertex buffer', tutorial.buffer, vertices.BUFFER_SLOTS)


def draw(provider, tutorial):
    device = tutorial.device
    vertices.succeed('Clear', vertices.com(device, vertices.CLEAR, 0, 0, vertices.CLEAR_TARGET, STALE_COLOR,
                                           vertices.FLOAT_ONE, 0))
    frames = provider.frames
    tutorial.call('Render')
    check(provider.frames > frames, 'Render reached no GPU')
    vertices.check_triangle(vertices.read_target(provider, device))


def through_file(side, api, buffer, owner, reader):
    """Move the vertices from the locked buffer to a file and back, with no copy between. Return them."""
    address = vertices.lock(buffer)
    original = ctypes.string_at(address, SIZE)
    check(any(original), 'InitVB left the vertex buffer empty')
    reference = files.Guarded(SIZE, original)
    equal('vertices before', side.matching(address, reference.at), SIZE)
    with api.serves((files.WRITE, files.SUCCESS)):
        equal('WriteFile from the locked buffer', api.win('WriteFile', owner, address, SIZE),
              (1, SIZE, files.UNSET))
    equal('file contents', api.service.contents(owner), original)

    ctypes.memset(address, 0, SIZE)
    first = next(i for i, value in enumerate(original) if value)
    equal('vertices after clearing', side.matching(address, reference.at), first)
    with api.serves((files.READ, files.SUCCESS)):
        equal('read_all into the locked buffer',
              side.call(CLIENT, 'read_all', reader, address, SIZE) & files.LOW, 0)
    equal('vertices recovered', side.matching(address, reference.at), SIZE)
    equal('reference vertices', reference.value(), original)
    vertices.succeed('Unlock', vertices.com(buffer, vertices.UNLOCK))
    return original


def denied(api, reader, writer, owner, contents):
    with api.serves((files.READ, files.ACCESS_DENIED)):
        result, buffer = api.consume(writer, SIZE)
        files.failed_consumer('read_all of a write-only handle', result)
        buffer.filled(0)
    with api.serves((files.WRITE, files.ACCESS_DENIED)):
        equal('WriteFile to a read-only handle', api.win_write(reader, b'denied'),
              (0, 0, files.ERROR_ACCESS_DENIED))
    with api.serves((files.CLOSE, files.SUCCESS), (files.CLOSE, files.INVALID_HANDLE)):
        equal('CloseHandle', api.win_close(writer), (1, files.UNSET))
        equal('repeated CloseHandle', api.win_close(writer), (0, files.ERROR_INVALID_HANDLE))
    equal('contents after denials', api.service.contents(owner), contents)


def revoked(side, api, buffer, owner, live, original):
    """Once revoked, files are refused, and a refused read leaves the locked buffer alone."""
    files.revocation(api, owner, live)
    address = vertices.lock(buffer)
    reference = files.Guarded(SIZE, original)
    with api.serves((files.READ, files.VOLUME_DISMOUNTED)):
        files.failed_consumer('revoked read_all',
                              side.call(CLIENT, 'read_all', owner, address, SIZE) & files.LOW)
    equal('vertices after the revoked read', side.matching(address, reference.at), SIZE)
    vertices.succeed('Unlock', vertices.com(buffer, vertices.UNLOCK))


def run(side, api, provider, handles, live):
    owner, reader, writer = handles
    tutorial = vertices.Tutorial(side)
    create(tutorial)
    original = through_file(side, api, tutorial.buffer, owner, reader)
    draw(provider, tutorial)
    denied(api, reader, writer, owner, original)
    print('ok vertices through a file, denied access', flush=True)

    # Our reference outlives the tutorial's Cleanup. After its release no D3D object is left.
    vertices.check_lifetimes(side, tutorial)
    with api.serves((files.READ, files.SUCCESS)):
        equal('NtReadFile without D3D objects', api.nt_read(reader, SIZE, 0), (files.SUCCESS, original))
    print('ok files without D3D objects', flush=True)

    create(tutorial)
    revoked(side, api, tutorial.buffer, owner, live, original)
    draw(provider, tutorial)
    vertices.check_lifetimes(side, tutorial)
    create(tutorial)
    draw(provider, tutorial)
    vertices.check_lifetimes(side, tutorial)
    check(not provider.presents, f'presentations reached the GPU: {provider.presents}')
    print('ok revoked files, live and new D3D devices', flush=True)


def execute(image, desktop_ntdll, live):
    with files.Service(live) as service, vertices.Provider(status=0) as provider:
        owner = service.open(files.READ_DATA | files.WRITE_DATA, files.FILE_CREATE)
        handles = owner, service.open(files.READ_DATA), service.open(files.WRITE_DATA)
        equal('distinct handles', len(set(handles)), 3)
        # The image keeps the callback pointers, so they are freed only after it is unmapped.
        with ExitStack() as callbacks, image:
            side = Side(image)
            check_slots(side, desktop_ntdll)
            vertices.check_exports(side)
            api = files.Api(side, service)
            files.unbound(api, owner)
            unbound(side, api, owner)
            submit = callbacks.enter_context(loader.callback(4, provider.submit))
            transact = callbacks.enter_context(loader.callback(1, api.transact))
            last_error = callbacks.enter_context(loader.callback(0, lambda: addressof(api.last_error())))
            bootstrap(side, api, provider, submit, transact, last_error)
            run(side, api, provider, handles, live)
        print(image.report(), flush=True)  # Mapping the image again replaces these measurements.

    try:
        image.address(publish.CANONICAL, publish.START)
    except RuntimeError:
        pass
    else:
        raise AssertionError('an address was returned after the image was closed')
    with image:
        side = Side(image)
        check_slots(side, desktop_ntdll)
        unbound(side, files.Api(side, None), owner)
    print('ok closed image, fresh image unbound', flush=True)
    return len(api.trail), provider


def main():
    if len(sys.argv) != 2:
        sys.exit('usage: combined.py OUT')
    out = Path(sys.argv[1]).resolve(strict=True)
    native, providers, window = ct.load_desktop()
    rows = ct.read_rows(out / 'exports.tsv')
    ct.same('logical DLLs', {row.dll for row in rows}, SIDES.keys())
    desktop_ntdll, = (path for path in providers if path.name == UPSTREAM[0])
    inputs = [out / 'vertices/methods.obj', out / 'avi_reader.obj', out / ct.CANONICAL,
              *(out / name for side in SIDES.values() for name in (side, publish.library(side))), *providers]
    before = ct.stamps(inputs)

    with TemporaryDirectory(prefix='.combined-', dir=out) as directory:
        work = Path(directory)
        build_client(out, work)
        stage = work / 'stage'
        stage.mkdir()
        external = [*SIDES.values(), CLIENT]
        staged = native._stage_external([*(out / side for side in SIDES.values()), work / CLIENT], stage,
                                        [path.name for path in providers], reserved=(ct.CANONICAL,))
        equal('staged files', list(staged), external)
        with open(stage / CLIENT, 'rb') as stream:
            print(f'{CLIENT}: sha256 {hashlib.file_digest(stream, "sha256").hexdigest()}', flush=True)

        root, grants = ct.relative_grants([*(stage / name for name in staged), out / ct.CANONICAL, *providers])
        plan, planner = ct.plan_images(root, CLIENT, grants, window)
        private = [ct.CANONICAL, *external]
        ct.same('closure', plan['images'].keys(), {*private, UPSTREAM[0]})
        ct.check_facades(root, rows, planner, SIDES)
        ct.project(native, root, plan, private)
        withheld = [ct.CANONICAL, *SIDES.values(), UPSTREAM[0]]
        for name in withheld:
            ct.check_denial(root, CLIENT, name, grants, SIDES.values(), window)
        print(f'ok plan, projection and {len(withheld)} denials', flush=True)

        image = loader.Image.from_files(root, grants, CLIENT, **window)
        check(image.plan == plan, 'the loader and production plans differ')
        live = work / 'live'
        live.touch()
        calls, provider = execute(image, desktop_ntdll, live)
        ct.same('input files', ct.stamps(inputs), before)

    print(f'combined.py: PASS, {len(SELECTED)} side and 1 desktop IAT slots, {len(plan["images"])} images mapped '
          f'of {len(grants)} granted ({len(providers)} desktop), {len(withheld)} denials, {calls} file service calls, '
          f'{provider.frames} GPU submissions, {provider.readbacks} readbacks, {provider.received} bytes read back')


if __name__ == '__main__':
    main()
