"""Run Microsoft's Tutorial 2 methods on the NT image and check the pixels a physical GPU returns.

Usage: vertices.py ABSOLUTE_OUT [--deny-present]; see test.sh. Every render request goes to a
real environments/graphics/serve.sh process, and every reply comes from it.

--deny-present instead claims an exporter that the provider does not have, and checks that the
provider itself refuses to present. That ends the provider, so it needs a process of its own.
"""
import ctypes
from ctypes import addressof, c_float, c_int32, c_uint32, c_uint64, c_void_p
from math import hypot, nan
from pathlib import Path
import struct
import subprocess
import sys
import uuid

import pefile

import loader

WIDTH, HEIGHT = 320, 300
IMAGE_BYTES = WIDTH * HEIGHT * 4
STATE_BYTES = 135168  # Native COM state; the readback area follows it.
REGION_BYTES = STATE_BYTES + IMAGE_BYTES
SCRATCH_BYTES = 2 << 20
SDK_VERSION = 32
SERVE = Path(__file__).resolve().parents[2] / 'graphics/serve.sh'

E_NOINTERFACE = 0x80004002
D3DERR_DEVICELOST = 0x88760868
D3DERR_NOTAVAILABLE = 0x8876086A
D3DERR_INVALIDCALL = 0x8876086C
IID_IDIRECT3DDEVICE9 = uuid.UUID('d0223b96-bf7a-43fd-92bd-a43b0d82b9eb')
IID_ICLASSFACTORY = uuid.UUID('00000001-0000-0000-c000-000000000046')  # Not a device interface

# Vtable slots
QUERY_INTERFACE, RELEASE = 0, 2
PRESENT, GET_BACK_BUFFER, GET_RENDER_TARGET_DATA, CREATE_OFFSCREEN = 17, 18, 32, 36  # Device
CLEAR, SET_STREAM_SOURCE, GET_STREAM_SOURCE = 43, 100, 101  # Device
COOPERATIVE_LEVEL, TEXTURE_MEMORY, DEVICE_CAPS, SWAP_CHAINS = 3, 4, 7, 15  # Device
CREATE_TEXTURE, CREATE_INDEX_BUFFER, CREATE_QUERY = 23, 27, 118  # Device
BEGIN_SCENE, END_SCENE, DRAW_INDEXED, DRAW_INDEXED_UP = 41, 42, 82, 84  # Device
SET_NPATCH_MODE, GET_NPATCH_MODE, SET_INDICES, GET_INDICES = 79, 80, 104, 105  # Device
RESET, SET_RENDER_STATE, GET_RENDER_STATE = 16, 57, 58  # Device
CHECK_DEVICE_TYPE, FACTORY_CAPS = 9, 14  # Factory
GET_DEVICE, LOCK, UNLOCK = 3, 11, 12  # Vertex and index buffer
PRELOAD, LOCK_RECT, UNLOCK_RECT, GET_DC, RELEASE_DC = 9, 13, 14, 15, 16  # Surface

# Methods in each interface
FACTORY_SLOTS, DEVICE_SLOTS, BUFFER_SLOTS, SURFACE_SLOTS = 17, 119, 14, 17

A8R8G8B8, X8R8G8B8, INDEX16, INDEX32 = 21, 22, 101, 102
POOL_DEFAULT, POOL_MANAGED, POOL_SYSTEMMEM = 0, 1, 2
LOCK_READONLY, CLEAR_TARGET, DEVTYPE_HAL, QUERYTYPE_EVENT, TRIANGLELIST = 16, 1, 1, 8, 4
FLOAT_ONE = 0x3f800000
CAPS_BYTES = 304
CULL_CAPS = 0x70  # D3DPMISCCAPS_CULLNONE, CULLCW and CULLCCW
RS_CULLMODE, CULL_NONE, CULL_CCW = 22, 1, 3
SWAPEFFECT_DISCARD = 1
VERTEX_STRIDE, VERTICES_BYTES = 20, 60  # The tutorial's buffer: XYZRHW and DIFFUSE, three times

# The tutorial's vertices in pixels, with RGB colors, on its clear color.
TRIANGLE = (((150, 50), (255, 0, 0)), ((250, 250), (0, 255, 0)), ((50, 250), (0, 255, 255)))
BACKGROUND = (0, 0, 255)
INTERIOR = ((150, 52), (150, 100), (120, 150), (180, 150), (150, 183), (150, 240), (55, 248), (245, 248))
TOLERANCE = 2  # Per 8-bit channel
EDGE_MARGIN = 0.25  # Pixels nearer to an edge than this may fall on either side.

# Donated to native code, so these live as long as the process. ctypes zeroes them.
region = (c_uint64 * (REGION_BYTES // 8))()
scratch = (c_uint64 * (SCRATCH_BYTES // 8))()
# The headless window's identity: an address only we know, not a display.
SCREEN = addressof(region) + STATE_BYTES


def expect(condition, message):
    if not condition:
        raise AssertionError(message)


class LockedRect(ctypes.Structure):
    _fields_ = [('pitch', c_int32), ('bits', c_uint64)]


class Provider:
    """The GPU process. It must exit with `status` and send nothing more for the block to succeed."""

    def __init__(self, status=0):
        self.status = status
        self.frames = self.sent = self.readbacks = self.received = 0
        self.presents = []  # (presentId, result) of each frame that asked to present

    def __enter__(self):
        self.process = subprocess.Popen(['bash', str(SERVE)], stdin=subprocess.PIPE,
                                        stdout=subprocess.PIPE)
        return self

    def __exit__(self, kind, *_):
        process = self.process
        if kind is not None:
            process.kill()
            process.wait()
            process.stdout.close()
            try:
                process.stdin.close()
            except BrokenPipeError:
                pass  # An unsent request; the block already failed.
            return
        try:
            process.stdin.close()
            trailing = process.stdout.read()
            status = process.wait(timeout=60)
        finally:
            if process.poll() is None:
                process.kill()
                process.wait()
            process.stdout.close()
        expect(status == self.status, f'provider exited with status {status}, not {self.status}')
        expect(not trailing, f'provider sent {len(trailing)} bytes after its last reply')

    def _read(self, size):
        data = self.process.stdout.read(size)
        if len(data) != size:
            raise EOFError(f'provider closed its output after {len(data)} of {size} bytes')
        return data

    def submit(self, address, length, destination, capacity):
        """The render callback: forward one RND1 envelope and return the provider's result."""
        expect(address > 0 and 16 <= length <= SCRATCH_BYTES and capacity >= 0,
               f'malformed submission: {length} bytes at {address:#x}, capacity {capacity}')
        frame = ctypes.string_at(address, length)
        expect(frame[:4] == b'RND1', f'bad envelope magic {frame[:4]!r}')
        self.process.stdin.write(frame)
        self.process.stdin.flush()
        self.frames += 1
        self.sent += length
        result, = struct.unpack('<q', self._read(8))
        grants, present = struct.unpack_from('<II', frame, 8)
        if grants >> 31:  # A wide presentId: its high half follows.
            present |= struct.unpack_from('<I', frame, 16)[0] << 32
        if present:
            self.presents.append((present, result))
        if result > 0:
            expect(destination > 0 and result <= capacity,
                   f'provider returned {result} bytes for a capacity of {capacity}')
            ctypes.memmove(destination, self._read(result), result)
            self.readbacks += 1
            self.received += result
        return result


def method(this, slot):
    expect(this, f'method {slot} called on a null object')
    address = c_uint64.from_address(c_uint64.from_address(this).value + 8 * slot).value
    expect(address, f'vtable slot {slot} is not implemented')
    return address


def check_vtable(what, this, slots):
    expect(this, f'no {what}')
    methods = (c_uint64 * slots).from_address(c_uint64.from_address(this).value)
    empty = [slot for slot, address in enumerate(methods) if not address]
    expect(not empty, f'{what}: null vtable slots {empty}')


def com(this, slot, *args):
    return loader.win64(method(this, slot), this, *args) & 0xffffffff


FFI_FLOAT = addressof(ctypes.c_byte.in_dll(loader._ffi, 'ffi_type_float'))


def com_float(this, slot, result, *floats):
    """Call a method with float32 arguments after `this`, storing into a c_float or c_uint64 result."""
    count = 1 + len(floats)
    values = [c_uint64(this), *map(c_float, floats)]
    types = (c_void_p * count)(loader._ffi_uint64, *[FFI_FLOAT] * len(floats))
    pointers = (c_void_p * count)(*map(addressof, values))
    returned = FFI_FLOAT if isinstance(result, c_float) else loader._ffi_uint64
    cif = loader._Cif()
    status = loader._prep_cif(cif, loader._FFI_WIN64, count, returned, types)
    expect(status == 0, f'ffi_prep_cif failed for slot {slot}: status {status}')
    loader._ffi_call(cif, method(this, slot), addressof(result), pointers)
    return result.value


def returns(what, result, wanted):
    result &= 0xffffffff
    expect(result == wanted, f'{what} returned {result:#010x}, not {wanted:#010x}')


def succeed(what, result):
    returns(what, result, 0)


def fail(what, result):
    result &= 0xffffffff
    expect(result & 0x80000000, f'{what} returned {result:#010x} instead of failing')
    return result


def release(what, this):
    refs = com(this, RELEASE)
    expect(refs == 0, f'{what}: {refs} references left after the last Release')


class Tutorial:
    """The sample's functions and globals."""

    def __init__(self, image):
        self.image = image

    def call(self, name, *args):
        return self.image.call('tutorial.dll', name, *args)

    def _global(self, name):
        return c_uint64.from_address(self.image.address('tutorial.dll', name))

    device = property(lambda self: self._global('g_pd3dDevice').value)
    buffer = property(lambda self: self._global('g_pVB').value)
    factory = property(lambda self: self._global('g_pD3D').value)

    def cleanup(self):
        self.call('Cleanup')
        # It leaves its pointers dangling. Clear them, so that no later step uses one.
        for name in ('g_pVB', 'g_pd3dDevice', 'g_pD3D'):
            self._global(name).value = 0


def check_imports(path):
    with pefile.PE(str(path)) as pe:
        imports = [(entry.dll.decode().lower(), symbol.name and symbol.name.decode())
                   for table in ('DIRECTORY_ENTRY_IMPORT', 'DIRECTORY_ENTRY_DELAY_IMPORT')
                   for entry in getattr(pe, table, ()) for symbol in entry.imports]
    expect(imports == [('d3d9.dll', 'Direct3DCreate9')], f'unexpected client imports: {imports}')
    print('client: unmodified Tutorial 2 methods, sole import d3d9.dll!Direct3DCreate9')


def read_target(provider, device):
    """Copy the back buffer to a system memory surface; return its rows as tight BGRX bytes."""
    received = provider.received
    source, copy = c_uint64(), c_uint64()
    succeed('GetBackBuffer', com(device, GET_BACK_BUFFER, 0, 0, 0, addressof(source)))
    succeed('CreateOffscreenPlainSurface', com(device, CREATE_OFFSCREEN, WIDTH, HEIGHT, X8R8G8B8,
                                               POOL_SYSTEMMEM, addressof(copy), 0))
    check_vtable('back buffer', source.value, SURFACE_SLOTS)
    check_vtable('offscreen surface', copy.value, SURFACE_SLOTS)
    succeed('GetRenderTargetData', com(device, GET_RENDER_TARGET_DATA, source.value, copy.value))

    locked, again = LockedRect(), LockedRect()
    succeed('LockRect', com(copy.value, LOCK_RECT, addressof(locked), 0, LOCK_READONLY))
    fail('second LockRect', com(copy.value, LOCK_RECT, addressof(again), 0, LOCK_READONLY))
    expect(locked.bits and locked.pitch >= WIDTH * 4, f'bad lock: pitch {locked.pitch}, bits {locked.bits:#x}')
    rows = [ctypes.string_at(locked.bits + y * locked.pitch, WIDTH * 4) for y in range(HEIGHT)]
    succeed('UnlockRect', com(copy.value, UNLOCK_RECT))
    release('offscreen surface', copy.value)
    release('back buffer', source.value)

    received = provider.received - received
    expect(received == IMAGE_BYTES, f'the GPU returned {received} bytes, not {IMAGE_BYTES}')
    return rows


def rgb(rows, x, y):
    blue, green, red = rows[y][4 * x:4 * x + 3]
    return red, green, blue


def edge(a, b, p):
    """Twice the signed area of a, b, p; positive on the inner side of TRIANGLE's edges."""
    return (b[0] - a[0]) * (p[1] - a[1]) - (p[0] - a[0]) * (b[1] - a[1])


def check_triangle(rows):
    """Compare every pixel but those on an edge. Direct3D 9 centers are at integer coordinates."""
    corners = [corner for corner, _ in TRIANGLE]
    # Edge i is opposite vertex i, so its function is that vertex's barycentric weight.
    edges = [(corners[(i + 1) % 3], corners[(i + 2) % 3]) for i in range(3)]
    margins = [EDGE_MARGIN * hypot(b[0] - a[0], b[1] - a[1]) for a, b in edges]
    area = edge(*corners)
    colors = [color for _, color in TRIANGLE]
    inside = outside = worst = 0
    for y in range(HEIGHT):
        for x in range(WIDTH):
            weights = [edge(a, b, (x, y)) for a, b in edges]
            if all(w > m for w, m in zip(weights, margins)):
                wanted = [sum(w * color[c] for w, color in zip(weights, colors)) / area for c in range(3)]
                inside += 1
            elif any(w < -m for w, m in zip(weights, margins)):
                wanted = BACKGROUND
                outside += 1
            else:
                continue
            actual = rgb(rows, x, y)
            error = max(abs(a - w) for a, w in zip(actual, wanted))
            expect(error <= TOLERANCE, f'pixel ({x}, {y}) is {actual}, expected '
                                       f'{tuple(round(w, 1) for w in wanted)}')
            worst = max(worst, error)
    print('pixels:', ' '.join(f'({x},{y})={rgb(rows, x, y)}' for x, y in INTERIOR))
    print(f'triangle: {inside} inside, {outside} outside, largest channel error {worst:.2f}')


def reset(device):
    """Reset to a windowed swap chain of the client's size; return the result and the parameters."""
    parameters = (c_uint32 * 16)()  # D3DPRESENT_PARAMETERS, 64 bytes
    parameters[24 // 4] = SWAPEFFECT_DISCARD
    parameters[40 // 4] = 1  # Windowed
    return com(device, RESET, addressof(parameters)), parameters


def refuse_reset(provider, device, held):
    frames = provider.frames
    returns(f'Reset with a {held} held', reset(device)[0], D3DERR_INVALIDCALL)
    expect(provider.frames == frames, f'Reset with a {held} held reached the GPU')
    succeed(f'TestCooperativeLevel after Reset with a {held} held', com(device, COOPERATIVE_LEVEL))


def check_reset(provider, device):
    """Reset the device. The draws that follow show that its new target works."""
    def cull_mode():
        value = c_uint32()
        succeed('GetRenderState', com(device, GET_RENDER_STATE, RS_CULLMODE, addressof(value)))
        return value.value

    surface, dc = c_uint64(), c_uint64(1)  # A refused GetDC must clear this.
    succeed('GetBackBuffer', com(device, GET_BACK_BUFFER, 0, 0, 0, addressof(surface)))
    frames = provider.frames
    returns('GetDC', com(surface.value, GET_DC, addressof(dc)), D3DERR_NOTAVAILABLE)
    expect(dc.value == 0, f'a refused GetDC left {dc.value:#x} in its output')
    returns('ReleaseDC', com(surface.value, RELEASE_DC, dc.value), D3DERR_NOTAVAILABLE)
    com(surface.value, PRELOAD)  # A void hint; the back buffer is always resident.
    expect(provider.frames == frames, 'GetDC, ReleaseDC or PreLoad reached the GPU')
    refuse_reset(provider, device, 'back buffer')
    release('back buffer', surface.value)

    succeed('SetRenderState', com(device, SET_RENDER_STATE, RS_CULLMODE, CULL_NONE))
    cull = cull_mode()
    expect(cull == CULL_NONE, f'cull mode is {cull} after setting {CULL_NONE}')
    result, parameters = reset(device)
    succeed('Reset', result)
    actual = tuple(parameters[:4])  # Width, height, format, back buffer count
    expect(actual == (WIDTH, HEIGHT, X8R8G8B8, 1), f'Reset stored parameters {actual}')
    cull = cull_mode()
    expect(cull == CULL_CCW, f'cull mode is {cull} after Reset, not the default {CULL_CCW}')
    print('reset: refused while the back buffer is held, then default size and state restored')


def draw_and_check(provider, tutorial):
    succeed('InitVB', tutorial.call('InitVB'))
    check_vtable('vertex buffer', tutorial.buffer, BUFFER_SLOTS)
    refuse_reset(provider, tutorial.device, 'default pool vertex buffer')
    frames = provider.frames
    tutorial.call('Render')
    expect(provider.frames > frames, 'Render reached no GPU')
    frames = provider.frames
    returns('Present without an exporter', com(tutorial.device, PRESENT, 0, 0, 0, 0), D3DERR_NOTAVAILABLE)
    expect(provider.frames == frames, 'Present without an exporter reached the GPU')
    check_triangle(read_target(provider, tutorial.device))
    print('present: D3DERR_NOTAVAILABLE without a submission, target still readable')


def check_query(device):
    def query(iid):
        data = ctypes.create_string_buffer(iid.bytes_le, 16)
        found = c_uint64(1)  # A failed query must clear this.
        return com(device, QUERY_INTERFACE, addressof(data), addressof(found)), found.value

    result, found = query(IID_IDIRECT3DDEVICE9)
    succeed('QueryInterface(IID_IDirect3DDevice9)', result)
    expect(found == device, f'QueryInterface returned {found:#x}, not the device {device:#x}')
    refs = com(found, RELEASE)
    expect(refs == 1, f'{refs} device references left after releasing the queried one, not 1')
    result, found = query(IID_ICLASSFACTORY)
    returns('QueryInterface(IID_IClassFactory)', result, E_NOINTERFACE)
    expect(found == 0, f'a failed QueryInterface left {found:#x} in its output')
    print('query: IID_IDirect3DDevice9 is the device itself, an unrelated IID is E_NOINTERFACE')


def check_methods(provider, factory, device):
    """Queries and refusals. The draws that follow show that none of them harmed the device."""
    frames = provider.frames
    ours, theirs = (ctypes.create_string_buffer(fill * CAPS_BYTES, CAPS_BYTES) for fill in (b'\x55', b'\xaa'))
    succeed('device GetDeviceCaps', com(device, DEVICE_CAPS, addressof(ours)))
    succeed('factory GetDeviceCaps', com(factory, FACTORY_CAPS, 0, DEVTYPE_HAL, addressof(theirs)))
    expect(ours.raw == theirs.raw, 'the device and factory caps differ, or are not fully written')
    for name, offset, wanted in (('MaxTextureWidth', 88, 0), ('MaxStreams', 188, 1),
                                 ('VertexShaderVersion', 196, 0), ('PixelShaderVersion', 204, 0)):
        value, = struct.unpack_from('<I', ours, offset)
        expect(value == wanted, f'caps: {name} is {value:#x}, not {wanted}')
    cull, = struct.unpack_from('<I', ours, 32)
    expect(cull & CULL_CAPS == CULL_CAPS, f'caps: PrimitiveMiscCaps {cull:#x} lacks a cull mode')

    def check_type(back_buffer):
        return com(factory, CHECK_DEVICE_TYPE, 0, DEVTYPE_HAL, X8R8G8B8, back_buffer, 1)

    succeed('CheckDeviceType(X8R8G8B8)', check_type(X8R8G8B8))
    returns('CheckDeviceType(A8R8G8B8)', check_type(A8R8G8B8), D3DERR_NOTAVAILABLE)
    returns('GetAvailableTextureMem', com(device, TEXTURE_MEMORY), 0)
    returns('GetNumberOfSwapChains', com(device, SWAP_CHAINS), 1)

    texture, query = c_uint64(1), c_uint64(1)  # A refusal must clear these.
    returns('CreateTexture', com(device, CREATE_TEXTURE, 8, 8, 1, 0, A8R8G8B8, POOL_MANAGED,
                                 addressof(texture), 0), D3DERR_NOTAVAILABLE)
    returns('CreateQuery', com(device, CREATE_QUERY, QUERYTYPE_EVENT, addressof(query)), D3DERR_NOTAVAILABLE)
    expect(texture.value == query.value == 0,
           f'refused creations left {texture.value:#x} and {query.value:#x} in their outputs')

    returns('SetNPatchMode', com_float(device, SET_NPATCH_MODE, c_uint64(), 2.0), D3DERR_NOTAVAILABLE)
    segments = com_float(device, GET_NPATCH_MODE, c_float(nan))
    expect(segments == 0.0, f'GetNPatchMode returned {segments}, not 0.0')

    succeed('TestCooperativeLevel', com(device, COOPERATIVE_LEVEL))
    expect(provider.frames == frames, 'a query or refused method reached the GPU')
    print('methods: vtables full, caps agree, textures, queries and N-patches refused, device not lost')


def stream_source(device):
    """(buffer, offset, stride) of stream 0, with a reference on the buffer"""
    bound, offset, stride = c_uint64(1), c_uint32(1), c_uint32(1)
    succeed('GetStreamSource', com(device, GET_STREAM_SOURCE, 0, addressof(bound), addressof(offset),
                                   addressof(stride)))
    return bound.value, offset.value, stride.value


def bound_indices(device):
    """The index buffer, with a reference on it"""
    bound = c_uint64(1)
    succeed('GetIndices', com(device, GET_INDICES, addressof(bound)))
    return bound.value


def lock(buffer, flags=0):
    bits = c_uint64()
    succeed('Lock', com(buffer, LOCK, 0, 0, addressof(bits), flags))
    expect(bits.value, 'Lock succeeded without an address')
    return bits.value


def draw_scene(provider, device, slot, *args, rejected=()):
    """Draw on a blue target and check the triangle; first make the `rejected` calls of the slot."""
    succeed('Clear', com(device, CLEAR, 0, 0, CLEAR_TARGET, 0xff0000ff, FLOAT_ONE, 0))
    succeed('BeginScene', com(device, BEGIN_SCENE))
    frames = provider.frames
    for bad in rejected:
        returns(f'draw {bad}', com(device, slot, *bad), D3DERR_INVALIDCALL)
    expect(provider.frames == frames, 'a rejected draw reached the GPU')
    succeed(f'draw {args}', com(device, slot, *args))
    expect(provider.frames > frames, 'an indexed draw reached no GPU')
    succeed('EndScene', com(device, END_SCENE))
    check_triangle(read_target(provider, device))


def check_indexed(provider, tutorial):
    """Draw the tutorial's own vertices through an index buffer, then from application memory."""
    device, buffer = tutorial.device, tutorial.buffer
    created = c_uint64()
    succeed('CreateIndexBuffer', com(device, CREATE_INDEX_BUFFER, 6, 0, INDEX16, POOL_DEFAULT,
                                     addressof(created), 0))
    indices = created.value
    check_vtable('index buffer', indices, BUFFER_SLOTS)
    ctypes.memmove(lock(indices), struct.pack('<3H', 1, 2, 3), 6)
    succeed('index Unlock', com(indices, UNLOCK))
    succeed('SetIndices', com(device, SET_INDICES, indices))
    bound = bound_indices(device)
    expect(bound == indices, f'GetIndices returned {bound:#x}, not {indices:#x}')
    refs = com(bound, RELEASE)
    expect(refs == 1, f'{refs} index buffer references left, not 1')

    # Like a compiler, leave the upper half of the negative INT clear. Vertices 1 to 3 are 0 to 2.
    base = -1 & 0xffffffff
    draw_scene(provider, device, DRAW_INDEXED, TRIANGLELIST, base, 1, 3, 0, 1, rejected=(
        (TRIANGLELIST, base, 2, 3, 0, 1),    # Index 1 is below the range,
        (TRIANGLELIST, base, 1, 2, 0, 1),    # index 3 is above it,
        (TRIANGLELIST, base, 1, 3, 1, 1)))   # and the buffer has no fourth index.

    vertices = (c_uint32 * (VERTICES_BYTES // 4))()
    ctypes.memmove(vertices, lock(buffer, LOCK_READONLY), VERTICES_BYTES)
    succeed('vertex Unlock', com(buffer, UNLOCK))
    order = (c_uint32 * 3)(0, 1, 2)
    draw_scene(provider, device, DRAW_INDEXED_UP, TRIANGLELIST, 0, 3, 1, addressof(order), INDEX32,
               addressof(vertices), VERTEX_STRIDE)
    stream, bound = stream_source(device), bound_indices(device)
    expect(stream == (0, 0, 0) and bound == 0, f'DrawIndexedPrimitiveUP left stream {stream}, indices {bound:#x}')

    succeed('SetStreamSource', com(device, SET_STREAM_SOURCE, 0, buffer, 0, VERTEX_STRIDE))
    release('index buffer', indices)
    succeed('TestCooperativeLevel', com(device, COOPERATIVE_LEVEL))
    print('indexed: INDEX16 buffer with base -1 and INDEX32 user memory drawn, bad ranges not submitted')


def check_lifetimes(image, tutorial):
    """Our reference from GetStreamSource must keep the buffer and its device alive."""
    device, buffer = tutorial.device, tutorial.buffer
    bound, offset, stride = stream_source(device)
    expect((bound, offset, stride) == (buffer, 0, VERTEX_STRIDE),
           f'stream 0 is {bound:#x}, offset {offset}, stride {stride}')
    tutorial.cleanup()
    owner = c_uint64()
    succeed('GetDevice', com(buffer, GET_DEVICE, addressof(owner)))
    expect(owner.value == device, 'the buffer changed its device')
    com(owner.value, RELEASE)
    release('vertex buffer', buffer)
    release('fresh factory', image.call('d3d9.dll', 'Direct3DCreate9', SDK_VERSION))


def check_exports(image):
    ordinal, name = (image.address('d3d9.dll', symbol) for symbol in (37, 'Direct3DCreate9'))
    canonical = image.address('rbt_nt.dll', 'rbt_nt_Direct3DCreate9')
    expect(ordinal == name == canonical, f'Direct3DCreate9 is {ordinal:#x} by ordinal, {name:#x} by name '
                                         f'and {canonical:#x} in rbt_nt.dll')
    print('exports: d3d9.dll ordinal 37 and Direct3DCreate9 are rbt_nt_Direct3DCreate9')


def grant(image, entry, submit):
    result = image.call('rbt_nt.dll', entry, submit, addressof(scratch), SCRATCH_BYTES)
    expect(result == 0, f'{entry} returned {result}')


def bind(image, memory=region, size=REGION_BYTES):
    return image.call('rbt_nt.dll', 'rbt_env_bind_d3d9', addressof(memory), size, SCREEN, WIDTH, HEIGHT)


def init_device(tutorial):
    succeed('InitD3D', tutorial.call('InitD3D', SCREEN))
    check_vtable('factory', tutorial.factory, FACTORY_SLOTS)
    check_vtable('device', tutorial.device, DEVICE_SLOTS)


def check_binding(image, provider, submit):
    def create(version):
        return image.call('d3d9.dll', 'Direct3DCreate9', version)

    expect(create(SDK_VERSION) == 0, 'Direct3DCreate9 succeeded without a grant')
    expect(bind(image) == 0, 'binding succeeded without a render lane')
    grant(image, 'rbt_env_render', submit)
    expect(create(SDK_VERSION) == 0, 'Direct3DCreate9 succeeded without a binding')
    expect(bind(image, size=4096) == 0, 'binding accepted a region that is too small')
    expect(bind(image, scratch) == 0, 'binding accepted a region that overlaps the render scratch')
    expect(bind(image) == 1, 'a valid binding was refused')
    expect(bind(image) == 0, 'a second binding was accepted')
    expect(create(SDK_VERSION - 1) == 0, 'Direct3DCreate9 accepted SDK version 31')
    expect(provider.frames == 0, 'setup reached the GPU before there was a device')
    print('grants: missing, undersized, overlapping and repeated bindings and SDK version 31 refused')


def run(image, provider, submit):
    tutorial = Tutorial(image)
    check_exports(image)
    check_binding(image, provider, submit)

    fail('InitD3D on another window', tutorial.call('InitD3D', SCREEN + 8))
    expect(tutorial.device == 0, 'a failed InitD3D left a device')
    tutorial.cleanup()

    init_device(tutorial)
    check_query(tutorial.device)
    check_methods(provider, tutorial.factory, tutorial.device)
    check_reset(provider, tutorial.device)
    draw_and_check(provider, tutorial)
    check_indexed(provider, tutorial)
    check_lifetimes(image, tutorial)

    # A new device must work. Its first image differs from the last one, so stale pixels show.
    init_device(tutorial)
    succeed('Clear', com(tutorial.device, CLEAR, 0, 0, CLEAR_TARGET, 0xff102030, FLOAT_ONE, 0))
    rows = read_target(provider, tutorial.device)
    wrong = sum(rgb(rows, x, y) != (0x10, 0x20, 0x30) for y in range(HEIGHT) for x in range(WIDTH))
    expect(wrong == 0, f'{wrong} pixels of the second device do not have the clear color')
    draw_and_check(provider, tutorial)
    check_lifetimes(image, tutorial)
    expect(not provider.presents, f'presentations reached the GPU: {provider.presents}')
    print('lifetimes: buffer kept its device, last releases returned 0, second device rendered')


def run_denied(image, provider, submit):
    """Present through a lane that claims an exporter. The provider's refusal is its last reply."""
    grant(image, 'rbt_env_render_present', submit)
    expect(bind(image) == 1, 'a valid binding was refused')
    tutorial = Tutorial(image)
    init_device(tutorial)
    expect(not provider.presents, f'InitD3D presented: {provider.presents}')
    frames = provider.frames
    result = com(tutorial.device, PRESENT, 0, 0, 0, 0)
    # The provider is gone: check what happened, but call nothing that could submit again.
    expect(provider.frames == frames + 1, f'Present made {provider.frames - frames} submissions, not 1')
    expect(len(provider.presents) == 1, 'Present submitted a frame without a presentId')
    present, reply = provider.presents[0]
    expect(reply == -1, f'the provider answered presentId {present} with {reply}, not -1')
    returns('Present refused by the provider', result, D3DERR_DEVICELOST)
    print(f'denied: the provider answered presentId {present} with -1, Present returned D3DERR_DEVICELOST')


def main():
    args = sys.argv[1:]
    if not args or not Path(args[0]).is_absolute() or args[1:] not in ([], ['--deny-present']):
        sys.exit('usage: vertices.py ABSOLUTE_OUT [--deny-present]')
    out, deny = Path(args[0]), len(args) == 2
    check_imports(out / 'tutorial.dll')
    # serve.sh exits with 1 after it refuses a frame.
    with Provider(status=1 if deny else 0) as provider:
        with loader.Image(out, consumers=['tutorial.dll']) as image, \
                loader.callback(4, provider.submit) as submit:
            (run_denied if deny else run)(image, provider, submit)
            print(image.report())
    print(f'provider: {provider.frames} submissions, {provider.sent} bytes sent, {provider.readbacks} '
          f'readbacks, {provider.received} bytes received, exit {provider.status}')


if __name__ == '__main__':
    main()
