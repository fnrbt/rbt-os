// Storage, layouts, COM vtables and ABI thunks for Programs.fs, which implements
// everything. A thunk only widens its arguments to int64 and settles the device
// reference that the F# code reports.
#define CONST_VTABLE
#define INITGUID
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d9.h>
#include <stddef.h>
#include "programs.h"

typedef IDirect3DDevice9 Device;
typedef IDirect3DVertexShader9 VertexShader;
typedef IDirect3DPixelShader9 PixelShader;
typedef IDirect3DVertexDeclaration9 Declaration;
typedef IDirect3DQuery9 Query;
static const IDirect3DVertexShader9Vtbl vertexMethods;
static const IDirect3DPixelShader9Vtbl pixelMethods;
static const IDirect3DVertexDeclaration9Vtbl declarationMethods;
static const IDirect3DQuery9Vtbl queryMethods;

enum { MaxObjects = 512, ArenaBytes = 262144, VertexCapacity = 1048576, MaxStreams = 16 };
enum { KindVertexShader = 1, KindPixelShader = 2, KindDeclaration = 3, KindQuery = 4 };

static struct Object {
    const void *vtable;
    int64_t refs, bound, kind, offset, length, inputs, outputs, samplers, constants, count, colors;
    uint32_t semantics[16];
    int64_t externals, definitions;
} objects[MaxObjects];
static _Alignas(16) BYTE arena[ArenaBytes]; // Shader code and declarations
// The last draw. A vertex has at least one float4, which bounds the corners of a draw, and so
// its indices and distinct vertices.
enum { PackSlots = VertexCapacity / 16 };
static _Alignas(16) BYTE vertices[VertexCapacity];
static uint32_t packedIndices[PackSlots], packedSlots[PackSlots];
static int64_t packedNumbers[PackSlots];

static const IID *const iids[] = {
    &IID_IUnknown, &IID_IDirect3DVertexShader9, &IID_IDirect3DPixelShader9,
    &IID_IDirect3DVertexDeclaration9, &IID_IDirect3DQuery9
};

// Packed geometry that Engine.fs keeps in a buffer of its own, and all that its contents depend on:
// arguments of the draw, and buffers by table offset and version. There are no pointers.
enum { GeometrySlots = 8 };
struct Geometry {
    int64_t handle, age; // Written by Engine.fs. The entry is free if handle is 0.
    int64_t vertexCount, indexCount;
    // The key, up to the last input used
    int64_t type, base, low, vertices, start, count; // As in State.drawType .. drawCount
    int64_t inputCount, indexBuffer, indexVersion, indexFormat;
    struct { int64_t buffer, version, offset, stride, type; } inputs[16];
};

// Everything Programs.fs keeps between calls. Its field literals are these offsets.
static struct State {
    const void *vtables[4];
    const IID *const *iids;
    struct Object *objects;
    BYTE *arena, *vertices;
    int64_t vertexCapacity;
    int64_t vertexShader, pixelShader, declaration;
    int64_t owed;
    int64_t started, depth, stack, defined[6];
    int64_t inputCount, elementCount, indexData, indexSize;
    int64_t drawType, drawBase, drawLow, drawVertices, drawStart, drawCount, drawIndexed;
    int64_t drawData, drawStride, drawIndices, drawFormat, drawOut;
    struct { int64_t buffer, offset, stride; } streams[MaxStreams];
    struct { int64_t address, stride, room, type; } sources[16];
    uint32_t locations[16];
    D3DVERTEXELEMENT9 fvfElements[14];
    float vertexF[256][4], pixelF[224][4];
    int vertexI[16][4], pixelI[16][4];
    BOOL vertexB[16], pixelB[16];
    // D3d9ProgramReset clears the constants, up to here.
    uint32_t *packedIndices;
    int64_t *packedNumbers;
    uint32_t *packedSlots;
    int64_t packedVertexCount, packedIndexCount;
    uint32_t frequencies[MaxStreams]; // D3d9ProgramReset sets these to 1.
    int64_t instanceMask, instanceInputs, instanceCount;
    int64_t divisors[16];
    int64_t geometryHit; // The entry of geometry that the last draw matches, or -1
    // D3d9ProgramReset leaves these alone: Engine.fs has to retire the handles.
    struct Geometry geometry[GeometrySlots], candidate; // candidate has the key of the last draw.
    // O(1) shader-pair validation & vertex-input resolution caches + shader mutation generation.
    int64_t shaderGen;
    int64_t lastValidVs, lastValidPs;
    int64_t lastResVs, lastResDecl, lastResFvf, lastResCount;
    int64_t lastResElems[16];
    uint32_t lastResRegs[16];
} state = {
    .geometryHit = -1,
    .frequencies = {1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1},
    .vtables = {&vertexMethods, &pixelMethods, &declarationMethods, &queryMethods}, .iids = iids,
    .objects = objects, .arena = arena, .vertices = vertices, .vertexCapacity = sizeof vertices,
    .packedIndices = packedIndices, .packedNumbers = packedNumbers, .packedSlots = packedSlots
};

// The layouts Programs.fs relies on.
#define AT(type, field, at) _Static_assert(offsetof(type, field) == (at), #type "." #field)
AT(struct Object, kind, 24);
AT(struct Object, inputs, 48);
AT(struct Object, count, 80);
AT(struct Object, colors, 88);
AT(struct Object, semantics, 96);
AT(struct Object, externals, 160);
AT(struct Object, definitions, 168);
_Static_assert(sizeof(struct Object) == 176, "objects");
AT(struct State, iids, 32);
AT(struct State, objects, 40);
AT(struct State, vertices, 56);
AT(struct State, vertexShader, 72);
AT(struct State, declaration, 88);
AT(struct State, owed, 96);
AT(struct State, started, 104);
AT(struct State, defined, 128);
AT(struct State, inputCount, 176);
AT(struct State, indexSize, 200);
AT(struct State, drawType, 208);
AT(struct State, drawIndexed, 256);
AT(struct State, drawOut, 296);
AT(struct State, streams, 304);
AT(struct State, sources, 688);
AT(struct State, locations, 1200);
AT(struct State, fvfElements, 1264);
AT(struct State, vertexF, 1376);
AT(struct State, pixelF, 5472);
AT(struct State, vertexI, 9056);
AT(struct State, pixelI, 9312);
AT(struct State, vertexB, 9568);
AT(struct State, pixelB, 9632);
AT(struct State, packedIndices, 9696);
AT(struct State, packedNumbers, 9704);
AT(struct State, packedSlots, 9712);
AT(struct State, packedVertexCount, 9720);
AT(struct State, packedIndexCount, 9728);
AT(struct State, frequencies, 9736);
AT(struct State, instanceMask, 9800);
AT(struct State, instanceInputs, 9808);
AT(struct State, instanceCount, 9816);
AT(struct State, divisors, 9824);
AT(struct State, geometryHit, 9952);
AT(struct State, geometry, 9960);
AT(struct State, candidate, 15976);
AT(struct State, shaderGen, 16728);
AT(struct State, lastValidVs, 16736);
AT(struct State, lastValidPs, 16744);
AT(struct State, lastResVs, 16752);
AT(struct State, lastResDecl, 16760);
AT(struct State, lastResFvf, 16768);
AT(struct State, lastResCount, 16776);
AT(struct State, lastResElems, 16784);
AT(struct State, lastResRegs, 16912);
_Static_assert(sizeof(struct State) == 16976, "state");
AT(struct Geometry, age, 8);
AT(struct Geometry, vertexCount, 16);
AT(struct Geometry, indexCount, 24);
AT(struct Geometry, type, 32);
AT(struct Geometry, count, 72);
AT(struct Geometry, inputCount, 80);
AT(struct Geometry, indexBuffer, 88);
AT(struct Geometry, indexVersion, 96);
AT(struct Geometry, indexFormat, 104);
AT(struct Geometry, inputs, 112);
_Static_assert(sizeof(struct Geometry) == 752, "geometry");
_Static_assert(offsetof(struct State, drawCount) - offsetof(struct State, drawType) ==
               offsetof(struct Geometry, count) - offsetof(struct Geometry, type), "draw arguments");
_Static_assert(PackSlots == 65536, "packing tables");
AT(D3DVERTEXELEMENT9, Offset, 2);
AT(D3DVERTEXELEMENT9, Type, 4);
AT(D3DVERTEXELEMENT9, Usage, 6);
_Static_assert(sizeof(D3DVERTEXELEMENT9) == 8, "vertex elements");
AT(struct ProgramPacket, ps, 16);
AT(struct ProgramPacket, psBytes, 24);
AT(struct ProgramPacket, psConstants, 40);
AT(struct ProgramPacket, vertices, 48);
AT(struct ProgramPacket, inputLocations, 80);
AT(struct ProgramPacket, samplerMask, 88);
AT(struct ProgramPacket, psConstantUsed, 104);
AT(struct ProgramPacket, colorMask, 112);
AT(struct ProgramPacket, indices, 120);
AT(struct ProgramPacket, indexCount, 128);
AT(struct ProgramPacket, instanceMask, 136);
AT(struct ProgramPacket, instanceCount, 144);
AT(struct ProgramPacket, leaseState, 152);
_Static_assert(sizeof(struct ProgramPacket) == 160, "packet");

#define P(pointer) ((int64_t)(uintptr_t)(pointer))
#define U(value) ((int64_t)(uint32_t)(value))
#define I(value) ((int64_t)(int32_t)(value))
#define S P(&state)

// Programs.fs exports.
int64_t D3d9ProgramAddRef(int64_t, int64_t);
int64_t D3d9ProgramRelease(int64_t, int64_t);
int32_t D3d9ProgramQuery(int64_t, int64_t, int64_t, int64_t);
int32_t D3d9ProgramGetDevice(int64_t, int64_t, int64_t);
int32_t D3d9ProgramSetShader(int64_t, int64_t, int64_t);
int32_t D3d9ProgramGetBinding(int64_t, int64_t, int64_t);
int32_t D3d9ProgramActive(int64_t);
int32_t D3d9ProgramVertexOutputs(int64_t);
int32_t D3d9ProgramValidate(int64_t, int64_t, int64_t);
int32_t D3d9ProgramPixelInputs(int64_t);
int32_t D3d9ProgramFixedVertex(int64_t, int64_t, int64_t);
int32_t D3d9ProgramCreateShader(int64_t, int64_t, int64_t, int64_t);
int32_t D3d9ProgramGetFunction(int64_t, int64_t, int64_t, int64_t);
int32_t D3d9ProgramSetConstants(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9ProgramGetConstants(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9ProgramCreateDeclaration(int64_t, int64_t, int64_t);
int32_t D3d9ProgramGetDeclaration(int64_t, int64_t, int64_t, int64_t);
int32_t D3d9ProgramSetDeclaration(int64_t, int64_t, int64_t);
void D3d9ProgramClearDecl(int64_t);
int32_t D3d9ProgramSetStream(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9ProgramGetStream(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
void D3d9ProgramReset(int64_t);
int32_t D3d9ProgramCreateQuery(int64_t, int64_t, int64_t);
int32_t D3d9ProgramIssue(int64_t, int64_t, int64_t);
int32_t D3d9ProgramGetData(int64_t, int64_t, int64_t, int64_t);
int32_t D3d9ProgramDraw(int64_t, int64_t);

// --- called by d3d9.c -----------------------------------------------------------

void ProgramReset(void) { D3d9ProgramReset(S); }
UINT ProgramActive(void) { return (UINT)D3d9ProgramActive(S); }
UINT ProgramVertexOutputs(void) { return (UINT)D3d9ProgramVertexOutputs(S); }
HRESULT ProgramValidate(UINT *samplerMask, UINT *colorMask)
{
    return D3d9ProgramValidate(S, P(samplerMask), P(colorMask));
}
UINT ProgramPixelInputs(void) { return (UINT)D3d9ProgramPixelInputs(S); }
HRESULT ProgramFixedVertex(struct ProgramPacket *packet, UINT *inputs)
{
    return D3d9ProgramFixedVertex(S, P(packet), P(inputs));
}
void ProgramClearDecl(void) { D3d9ProgramClearDecl(S); }
UINT ProgramFrequency(UINT stream) { return state.frequencies[stream]; }
void ProgramSetFrequency(UINT stream, UINT frequency) { state.frequencies[stream] = frequency; }
int64_t ProgramShaderGen(void) { return state.shaderGen; }

HRESULT ProgramDraw(D3DPRIMITIVETYPE type, INT base, UINT min, UINT num, UINT start, UINT primitiveCount,
                    BOOL indexed, const void *up, UINT stride, const void *indices, D3DFORMAT format,
                    struct ProgramPacket *out)
{
    state.drawType = U(type);
    state.drawBase = I(base);
    state.drawLow = U(min);
    state.drawVertices = U(num);
    state.drawStart = U(start);
    state.drawCount = U(primitiveCount);
    state.drawIndexed = U(indexed);
    state.drawData = P(up);
    state.drawStride = U(stride);
    state.drawIndices = P(indices);
    state.drawFormat = U(format);
    state.drawOut = P(out);
    return D3d9ProgramDraw(S, D3d9State());
}

// --- objects --------------------------------------------------------------------

// Pass on the device reference that a call gained or gave up; there is at most
// one. Bindings can outlive the last device reference, so they end with it.
static int64_t settle(int64_t result)
{
    const int64_t owed = state.owed;
    state.owed = 0;
    if (owed > 0) D3d9DeviceRef(TRUE);
    else if (owed < 0 && D3d9DeviceRef(FALSE) == 0) ProgramReset();
    return result;
}

#define OBJECT(prefix, type) \
    static HRESULT WINAPI prefix##Query(type *self, REFIID iid, void **out) \
    { return (HRESULT)settle(D3d9ProgramQuery(S, P(self), P(iid), P(out))); } \
    static ULONG WINAPI prefix##AddRef(type *self) { return (ULONG)settle(D3d9ProgramAddRef(S, P(self))); } \
    static ULONG WINAPI prefix##Release(type *self) { return (ULONG)settle(D3d9ProgramRelease(S, P(self))); } \
    static HRESULT WINAPI prefix##Device(type *, Device **out) \
    { return (HRESULT)settle(D3d9ProgramGetDevice(S, P(D3d9Device()), P(out))); }
#define OBJECT_SLOTS(prefix) \
    .QueryInterface = prefix##Query, .AddRef = prefix##AddRef, .Release = prefix##Release, .GetDevice = prefix##Device

OBJECT(vertex, VertexShader)
OBJECT(pixel, PixelShader)
OBJECT(declaration, Declaration)
OBJECT(query, Query)

static HRESULT WINAPI vertexFunction(VertexShader *self, void *data, UINT *size)
{
    return D3d9ProgramGetFunction(S, P(self), P(data), P(size));
}

static HRESULT WINAPI pixelFunction(PixelShader *self, void *data, UINT *size)
{
    return D3d9ProgramGetFunction(S, P(self), P(data), P(size));
}

static HRESULT WINAPI declarationElements(Declaration *self, D3DVERTEXELEMENT9 *out, UINT *count)
{
    return D3d9ProgramGetDeclaration(S, P(self), P(out), P(count));
}

static D3DQUERYTYPE WINAPI queryType(Query *) { return D3DQUERYTYPE_EVENT; }
static DWORD WINAPI queryDataSize(Query *) { return sizeof(BOOL); }

// The event is complete as soon as it has been issued, so wait here for the draws before it.
static HRESULT WINAPI queryIssue(Query *self, DWORD flags)
{
    const HRESULT drained = flags == D3DISSUE_END ? D3d9Drain() : D3D_OK;
    return D3d9ProgramIssue(P(self), U(flags), I(drained));
}

static HRESULT WINAPI queryData(Query *self, void *data, DWORD size, DWORD flags)
{
    return D3d9ProgramGetData(P(self), P(data), U(size), U(flags));
}

static const IDirect3DVertexShader9Vtbl vertexMethods = {OBJECT_SLOTS(vertex), .GetFunction = vertexFunction};
static const IDirect3DPixelShader9Vtbl pixelMethods = {OBJECT_SLOTS(pixel), .GetFunction = pixelFunction};
static const IDirect3DVertexDeclaration9Vtbl declarationMethods = {
    OBJECT_SLOTS(declaration), .GetDeclaration = declarationElements
};
static const IDirect3DQuery9Vtbl queryMethods = {
    OBJECT_SLOTS(query), .GetType = queryType, .GetDataSize = queryDataSize, .Issue = queryIssue, .GetData = queryData
};

// --- device methods ---------------------------------------------------------------

// Supplied by d3d9.c. State blocks cannot hold what is set here: the first is TRUE while
// one is being recorded, and makes EndStateBlock fail. A pure device keeps its constants
// to itself, but returns interfaces.
BOOL D3d9RefuseRecording(void);
BOOL D3d9Pure(void);
#define NOT_RECORDED() do { if (D3d9RefuseRecording()) return D3DERR_NOTAVAILABLE; } while (0)

HRESULT WINAPI ProgramSetStreamSource(Device *, UINT stream, IDirect3DVertexBuffer9 *buffer, UINT offset, UINT stride)
{
    NOT_RECORDED();
    return D3d9ProgramSetStream(S, D3d9State(), U(stream), P(buffer), U(offset), U(stride));
}

HRESULT WINAPI ProgramGetStreamSource(Device *, UINT stream, IDirect3DVertexBuffer9 **out, UINT *offset, UINT *stride)
{
    return D3d9ProgramGetStream(S, D3d9State(), U(stream), P(out), P(offset), P(stride));
}

HRESULT WINAPI ProgramCreateVertexDeclaration(Device *, const D3DVERTEXELEMENT9 *elements, Declaration **out)
{
    return (HRESULT)settle(D3d9ProgramCreateDeclaration(S, P(elements), P(out)));
}

HRESULT WINAPI ProgramSetVertexDeclaration(Device *, Declaration *declaration)
{
    NOT_RECORDED();
    return D3d9ProgramSetDeclaration(S, D3d9State(), P(declaration));
}

HRESULT WINAPI ProgramGetVertexDeclaration(Device *, Declaration **out)
{
    return (HRESULT)settle(D3d9ProgramGetBinding(S, KindDeclaration, P(out)));
}

HRESULT WINAPI ProgramCreateQuery(Device *, D3DQUERYTYPE type, Query **out)
{
    return (HRESULT)settle(D3d9ProgramCreateQuery(S, U(type), P(out)));
}

#define CONSTANTS(stage, suffix, type, registers) \
    HRESULT WINAPI ProgramSet##stage##ShaderConstant##suffix(Device *, UINT start, const type *data, UINT count) \
    { \
        NOT_RECORDED(); \
        return D3d9ProgramSetConstants(P(registers), sizeof registers / sizeof *registers, sizeof *registers, \
                                       U(start), P(data), U(count)); \
    } \
    HRESULT WINAPI ProgramGet##stage##ShaderConstant##suffix(Device *, UINT start, type *out, UINT count) \
    { \
        if (D3d9Pure()) return D3DERR_INVALIDCALL; \
        return D3d9ProgramGetConstants(P(registers), sizeof registers / sizeof *registers, sizeof *registers, \
                                       U(start), P(out), U(count)); \
    }
#define STAGE(stage, type, floats, ints, bools) \
    HRESULT WINAPI ProgramCreate##stage##Shader(Device *, const DWORD *code, type **out) \
    { return (HRESULT)settle(D3d9ProgramCreateShader(S, Kind##stage##Shader, P(code), P(out))); } \
    HRESULT WINAPI ProgramSet##stage##Shader(Device *, type *shader) \
    { \
        NOT_RECORDED(); \
        return D3d9ProgramSetShader(S, Kind##stage##Shader, P(shader)); \
    } \
    HRESULT WINAPI ProgramGet##stage##Shader(Device *, type **out) \
    { return (HRESULT)settle(D3d9ProgramGetBinding(S, Kind##stage##Shader, P(out))); } \
    CONSTANTS(stage, F, float, floats) \
    CONSTANTS(stage, I, int, ints) \
    CONSTANTS(stage, B, BOOL, bools)

STAGE(Vertex, VertexShader, state.vertexF, state.vertexI, state.vertexB)
STAGE(Pixel, PixelShader, state.pixelF, state.pixelI, state.pixelB)
