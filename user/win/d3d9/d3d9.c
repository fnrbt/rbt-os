// Storage, layouts, COM vtables and ABI thunks for D3d9.fs, which implements
// everything. A thunk only widens its arguments to int64, adds &state, and makes
// the user32 calls that the F# code asks for.
//
// By default this is all of the compact DLL. With D3D9_ENGINE it is the center of
// the desktop DLL: textures.c, programs.c and engine.c add shaders, textures and
// a renderer, which may keep draws or a clear of whole targets pending until
// something that must follow them, EngineFlush, EngineDrain or EnginePresent. The
// pass of a later draw does a pending clear if it attaches the cleared targets.
#define CONST_VTABLE
#define INITGUID
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d9.h>
#include <stddef.h>
#include "../win_protocol.h"
#include "unsupported.h"
#include "rbt_gpu_direct.h"

int _fltused;
extern unsigned long __cdecl DbgPrint(const char *fmt, ...);
static void d3d9_log_str(const char *m) { DbgPrint("%s", m); }
static void d3d9_log_hex(const char *pfx, uint64_t v) {
    DbgPrint("%s0x%08x\n", pfx, (unsigned)v);
}

// Process-private direct GPU capability block bound by RBT-OS loader (NULL on legacy path).
struct RbtDirectGpuDesc *g_rbtDirectGpu = NULL;
__attribute__((used))
const struct RbtDirectGpuAnchor rbtDirectGpuAnchor = {
    RBT_DIRECT_GPU_ANCHOR_MAGIC,
    &g_rbtDirectGpu
};

#ifdef D3D9_ENGINE
#include "textures.h"
#include "programs.h"
#include "engine.h"
// Linked into this DLL: rbt_submit_desktop.c.
BOOL WINAPI RbtSubmitGpu(HWND, const uint32_t *, UINT);
BOOL WINAPI RbtSubmitDrawGpu(HWND, const uint32_t *, UINT);
BOOL WINAPI RbtReadGpu(HWND, const uint32_t *, UINT, void *, UINT);
static BOOL arenaIsDma;
static struct {
    UINT64 gpuHandle;
    UINT lockOffset, lockBytes;
    DWORD lockFlags;
} bufferDma[4096];
#else
__declspec(dllimport) BOOL WINAPI RbtSubmitGpu(HWND, const uint32_t *, UINT);
#endif

typedef IDirect3D9 Factory;
typedef IDirect3DDevice9 Device;
typedef IDirect3DVertexBuffer9 VertexBuffer;
typedef IDirect3DIndexBuffer9 IndexBuffer;
static const IDirect3D9Vtbl factoryMethods;
static const IDirect3DDevice9Vtbl deviceMethods;
static const IDirect3DVertexBuffer9Vtbl vertexMethods;
static const IDirect3DIndexBuffer9Vtbl indexMethods;

#define COUNT(a) (sizeof(a) / sizeof *(a))
// D3d9.fs relies on this size. A transport may take more.
enum { FrameBytes = 32768 };
_Static_assert(FrameBytes <= WinGpuMaxBytes, "the transport takes a whole frame");

#ifndef D3D9_ENGINE
// Command templates encoded by the renderer's own codec at build time.
struct Patch { USHORT offset; BYTE argument, size; };
#include "d3d9-commands.inc"

struct Template {
    const BYTE *bytes;
    const struct Patch *patches;
    uint32_t size, patchCount, commands, reserved;
};
#define TEMPLATE(name) {name##Bytes, name##Patches, sizeof name##Bytes, COUNT(name##Patches), name##Commands, 0}
static const struct Template templates[] = {
    TEMPLATE(Header), TEMPLATE(Setup), TEMPLATE(Upload), TEMPLATE(FirstPass), TEMPLATE(NextPass),
    TEMPLATE(Pipeline), TEMPLATE(Draw), TEMPLATE(Flush), TEMPLATE(CreateVertices), TEMPLATE(DestroyVertices),
    TEMPLATE(CreateDepth), TEMPLATE(PlainFirstPass), TEMPLATE(PlainNextPass), TEMPLATE(PlainPipeline)
};

// Storage for vertex and index buffers, part of the zero-filled image.
#ifndef D3D9_BUFFER_BYTES
#define D3D9_BUFFER_BYTES 262144
#endif

enum { MaxRecords = 512, MaxPipelines = 128, MaxBuffers = 64 };

// The compact PE has one thread, one window and no allocator. All storage is
// static and never in the pixel grant. Vertices not uploaded yet grow down from
// the end of frame; encoding writes commands from its start. The records of a
// whole frame stay here until Present.
static uint32_t frame[FrameBytes / 4];
static _Alignas(16) BYTE arena[D3D9_BUFFER_BYTES];
static struct Record { uint32_t words[12]; } records[MaxRecords];
static struct Pipeline { int64_t key, handle, counted; } pipelines[MaxPipelines];
#else
// Vertex and index buffers live in one allocation that lasts as long as the
// device. frame holds the vertices of one fixed-function packet.
enum { MaxBuffers = 4096, ArenaBytes = 256 << 20 };
static _Alignas(16) uint32_t frame[FrameBytes / 4];
#endif

static struct Buffer {
    const void *vtable;
    int64_t refs, bound, kind, offset, length, usage, format, pool, locks, live, version;
} buffers[MaxBuffers];

#ifdef D3D9_ENGINE
// The states a block contains, one cell each, in pages of its own. D3d9.fs owns all but the
// texture stage and sampler states and the stream frequencies, which exchange() moves to and
// from their owners.
enum {
    StreamCount = 16,
    RenderStates = 210, StageCount = 8, StageStates = D3DTSS_CONSTANT + 1,
    SamplerStates = D3DSAMP_DMAPOFFSET + 1,
    CellStages = RenderStates,
    CellSamplers = CellStages + StageCount * StageStates, // Pixel samplers only
    CellViewport = CellSamplers + TexPixelStages * SamplerStates,
    CellScissor = CellViewport + 6,
    CellTransforms = CellScissor + 4,
    CellFvf = CellTransforms + 3 * 16,
    CellCount
};
struct StateBlock {
    const void *vtable;
    int64_t refs;
    _Alignas(8) BYTE marks[CellCount];
    _Alignas(8) DWORD values[CellCount];
    // The vertex samplers and stream frequencies, which D3d9.fs does not know. They come last
    // because the compact DLL shares its offsets.
    BYTE vertexMarks[TexVertexStages][SamplerStates];
    DWORD vertexValues[TexVertexStages][SamplerStates];
    BYTE frequencyMarks[StreamCount];
    UINT frequencies[StreamCount];
};
#endif
static Factory factory = {&factoryMethods};
static Device device = {&deviceMethods};

static const IID *const iids[] = {
    &IID_IUnknown, &IID_IDirect3D9, &IID_IDirect3DDevice9,
    &IID_IDirect3DResource9, &IID_IDirect3DVertexBuffer9, &IID_IDirect3DIndexBuffer9,
#ifdef D3D9_ENGINE
    &IID_IDirect3DStateBlock9
#endif
};
enum { KindFactory = 1, KindDevice = 2, KindVertex = 4, KindIndex = 5, KindBlock = 6 };

static const D3DCAPS9 caps = {
    .DeviceType = D3DDEVTYPE_HAL,
    .PresentationIntervals = D3DPRESENT_INTERVAL_IMMEDIATE,
#ifdef D3D9_ENGINE
    // Textures in the default pool can be dynamic, and D3DLOCK_DISCARD keeps earlier draws intact.
    .Caps2 = D3DCAPS2_DYNAMICTEXTURES | D3DCAPS2_CANAUTOGENMIPMAP,
    // No shader version is claimed: 0.0, with the tag of its stage. Shaders of models 2 and 3 can
    // be created, but support for both is partial: subroutines and some sampler types are missing,
    // for example, as are more than two targets. Integer and boolean constants do work: Programs.fs
    // defines them in the shader for each draw. The four vertex samplers can be set, but neither
    // VertexTextureFilterCaps nor CheckDeviceFormat reports vertex textures.
    // Two targets need the same size and format, and share the blending states and
    // COLORWRITEENABLE: none of the MRT bits of PrimitiveMiscCaps is claimed.
    // Neither are cube maps, mipmaps or lighting. The fixed-function pipeline has one
    // texture stage, which can use any of a vertex's eight coordinate sets.
    .VertexShaderVersion = D3DVS_VERSION(2, 0), .PixelShaderVersion = D3DPS_VERSION(2, 0),
    .MaxVertexShaderConst = 256,
    .PixelShader1xMaxValue = 65504.0f,
    .VS20Caps = {
        .Caps = 0,
        .DynamicFlowControlDepth = 0,
        .NumTemps = 12,
        .StaticFlowControlDepth = 4,
    },
    .PS20Caps = {
        .Caps = 0,
        .DynamicFlowControlDepth = 0,
        .NumTemps = 12,
        .StaticFlowControlDepth = 0,
        .NumInstructionSlots = 96,
    },
    .MaxVShaderInstructionsExecuted = 65535,
    .MaxPShaderInstructionsExecuted = 96,
    .MaxVertexShader30InstructionSlots = 0,
    .MaxPixelShader30InstructionSlots = 0,
    .DevCaps = D3DDEVCAPS_EXECUTESYSTEMMEMORY | D3DDEVCAPS_TLVERTEXSYSTEMMEMORY | D3DDEVCAPS_DRAWPRIMTLVERTEX |
               D3DDEVCAPS_TEXTUREVIDEOMEMORY | D3DDEVCAPS_HWRASTERIZATION | D3DDEVCAPS_HWTRANSFORMANDLIGHT |
               D3DDEVCAPS_PUREDEVICE,
    .RasterCaps = D3DPRASTERCAPS_ZTEST | D3DPRASTERCAPS_SCISSORTEST,
    .AlphaCmpCaps = D3DPCMPCAPS_NEVER | D3DPCMPCAPS_LESS | D3DPCMPCAPS_EQUAL | D3DPCMPCAPS_LESSEQUAL |
                    D3DPCMPCAPS_GREATER | D3DPCMPCAPS_NOTEQUAL | D3DPCMPCAPS_GREATEREQUAL | D3DPCMPCAPS_ALWAYS,
    .TextureCaps = D3DPTEXTURECAPS_PERSPECTIVE | D3DPTEXTURECAPS_ALPHA |
                   D3DPTEXTURECAPS_MIPMAP | D3DPTEXTURECAPS_CUBEMAP | D3DPTEXTURECAPS_MIPCUBEMAP,
    .TextureFilterCaps = D3DPTFILTERCAPS_MINFPOINT | D3DPTFILTERCAPS_MINFLINEAR |
                         D3DPTFILTERCAPS_MAGFPOINT | D3DPTFILTERCAPS_MAGFLINEAR |
                         D3DPTFILTERCAPS_MIPFPOINT | D3DPTFILTERCAPS_MIPFLINEAR,
    .CubeTextureFilterCaps = D3DPTFILTERCAPS_MINFPOINT | D3DPTFILTERCAPS_MINFLINEAR |
                             D3DPTFILTERCAPS_MAGFPOINT | D3DPTFILTERCAPS_MAGFLINEAR |
                             D3DPTFILTERCAPS_MIPFPOINT | D3DPTFILTERCAPS_MIPFLINEAR,
    .TextureAddressCaps = D3DPTADDRESSCAPS_WRAP | D3DPTADDRESSCAPS_MIRROR | D3DPTADDRESSCAPS_CLAMP |
                          D3DPTADDRESSCAPS_INDEPENDENTUV,
    .MaxTextureWidth = 4096, .MaxTextureHeight = 4096, .MaxTextureAspectRatio = 4096,
    .MaxTextureRepeat = 8192, .MaxAnisotropy = 1, .MaxVertexW = 1e10f,
    .FVFCaps = 8, .MaxTextureBlendStages = 8, .MaxSimultaneousTextures = 8,
    .TextureOpCaps = D3DTEXOPCAPS_DISABLE | D3DTEXOPCAPS_SELECTARG1 | D3DTEXOPCAPS_SELECTARG2 |
                     D3DTEXOPCAPS_MODULATE,
    .DeclTypes = D3DDTCAPS_UBYTE4 | D3DDTCAPS_UBYTE4N | D3DDTCAPS_SHORT2N | D3DDTCAPS_SHORT4N |
                 D3DDTCAPS_USHORT2N | D3DDTCAPS_USHORT4N | D3DDTCAPS_UDEC3 | D3DDTCAPS_DEC3N |
                 D3DDTCAPS_FLOAT16_2 | D3DDTCAPS_FLOAT16_4,
    .MaxPrimitiveCount = 0xfffff, .MaxStreams = 16, .NumSimultaneousRTs = 2,
    .DevCaps2 = D3DDEVCAPS2_STREAMOFFSET | D3DDEVCAPS2_VERTEXELEMENTSCANSHARESTREAMOFFSET |
                D3DDEVCAPS2_CAN_STRETCHRECT_FROM_TEXTURES,
    .StretchRectFilterCaps = D3DPTFILTERCAPS_MINFPOINT | D3DPTFILTERCAPS_MINFLINEAR |
                             D3DPTFILTERCAPS_MAGFPOINT | D3DPTFILTERCAPS_MAGFLINEAR,
#else
    .DevCaps = D3DDEVCAPS_EXECUTESYSTEMMEMORY | D3DDEVCAPS_TLVERTEXSYSTEMMEMORY | D3DDEVCAPS_DRAWPRIMTLVERTEX,
    .MaxPrimitiveCount = GpuVertexBytes / 96, .MaxStreams = 1, .NumSimultaneousRTs = 1,
    .DevCaps2 = D3DDEVCAPS2_STREAMOFFSET,
    .RasterCaps = D3DPRASTERCAPS_ZTEST,
#endif
    .PrimitiveMiscCaps = D3DPMISCCAPS_MASKZ | D3DPMISCCAPS_CULLNONE | D3DPMISCCAPS_CULLCW | D3DPMISCCAPS_CULLCCW |
                         D3DPMISCCAPS_COLORWRITEENABLE | D3DPMISCCAPS_BLENDOP,
    .ZCmpCaps = D3DPCMPCAPS_NEVER | D3DPCMPCAPS_LESS | D3DPCMPCAPS_EQUAL | D3DPCMPCAPS_LESSEQUAL |
                D3DPCMPCAPS_GREATER | D3DPCMPCAPS_NOTEQUAL | D3DPCMPCAPS_GREATEREQUAL | D3DPCMPCAPS_ALWAYS,
    .SrcBlendCaps = D3DPBLENDCAPS_ZERO | D3DPBLENDCAPS_ONE | D3DPBLENDCAPS_SRCCOLOR | D3DPBLENDCAPS_INVSRCCOLOR |
                    D3DPBLENDCAPS_SRCALPHA | D3DPBLENDCAPS_INVSRCALPHA | D3DPBLENDCAPS_DESTALPHA |
                    D3DPBLENDCAPS_INVDESTALPHA | D3DPBLENDCAPS_DESTCOLOR | D3DPBLENDCAPS_INVDESTCOLOR,
    .DestBlendCaps = D3DPBLENDCAPS_ZERO | D3DPBLENDCAPS_ONE | D3DPBLENDCAPS_SRCCOLOR | D3DPBLENDCAPS_INVSRCCOLOR |
                     D3DPBLENDCAPS_SRCALPHA | D3DPBLENDCAPS_INVSRCALPHA | D3DPBLENDCAPS_DESTALPHA |
                     D3DPBLENDCAPS_INVDESTALPHA | D3DPBLENDCAPS_DESTCOLOR | D3DPBLENDCAPS_INVDESTCOLOR,
    .ShadeCaps = D3DPSHADECAPS_COLORGOURAUDRGB | D3DPSHADECAPS_ALPHAGOURAUDBLEND,
    .MaxVertexIndex = 0xfffff, .MaxStreamStride = 2048,
    .NumberOfAdaptersInGroup = 1
};

// Everything D3d9.fs keeps between calls. Its field literals are these offsets.
static struct State {
    const struct Template *templates;
    const BYTE *loadTags, *cullTags, *compareTags, *writeTags, *maskTags, *factorTags, *opTags;
    uint32_t *frame;
    BYTE *arena;
    struct Buffer *buffers;
    struct Record *records;
    struct Pipeline *pipelines;
    const D3DCAPS9 *caps;
    Factory *factory;
    Device *device;
    const void *vtables[2];
    const IID *const *iids;
    int64_t factoryRefs, deviceRefs;
    HWND window;
    int64_t creationFlags, inScene, hasDepth, depthValid;
    int64_t fvf, vertexSize, diffuseOffset, transformed;
    int64_t recordCount, top, used, end, commands;
    int64_t lastHandle, resources, confirmed;
    int64_t arenaBytes;
    int64_t stream, streamOffset, streamStride, indices;
    int64_t viewX, viewY, viewW, viewH, minZ, maxZ;
    int64_t cull, zEnable, zWrite, zFunc, lighting, blendEnable, srcBlend, destBlend, blendOp, colorWrite;
    int64_t drawType, drawCount, drawNext, drawVertices, drawStride, drawIndices, drawIndexSize, drawBase;
    int64_t args[16];
    double composite[16];
    uint32_t scratch[8];
    uint32_t transforms[3][16];
    int64_t pipelineCount, uploadEnd, vertexBuffer, vertexBufferSize, depthTexture, depthDefined;
    int64_t full, backWidth, backHeight, targetWidth, targetHeight, alphaTest, targetDepth;
    int64_t bufferLimit, packetVertices, clientWidth, clientHeight;
    HWND focus;
    int64_t lost;
    int64_t saved[16];
    uint32_t inertStates[210];
    int64_t textured, texOffset, texChannels, packetStride;
    // From here on for the desktop DLL only
    int64_t scissorTest;
    struct StateBlock *recording;
    int64_t recordFailed; // A setter failed since BeginStateBlock.
    int64_t targetStencil;
    RECT scissor;
} state = {
#ifdef D3D9_ENGINE
    .full = 1,
#else
    .templates = templates,
    .loadTags = LoadTags, .cullTags = CullTags, .compareTags = CompareTags, .writeTags = WriteTags,
    .maskTags = MaskTags, .factorTags = FactorTags, .opTags = OpTags,
    .records = records, .pipelines = pipelines, .arena = arena, .arenaBytes = sizeof arena,
    .backWidth = WinCompactWidth, .backHeight = WinCompactHeight,
#endif
    .frame = frame, .buffers = buffers, .bufferLimit = MaxBuffers,
    .caps = &caps, .factory = &factory, .device = &device,
    .vtables = {&vertexMethods, &indexMethods}, .iids = iids
};

// The layouts D3d9.fs relies on.
#define AT(type, field, at) _Static_assert(offsetof(type, field) == (at), #type "." #field)
_Static_assert(sizeof(struct Buffer) == 96, "buffers");
AT(struct Buffer, offset, 32);
AT(struct Buffer, live, 80);
AT(struct Buffer, version, 88);
AT(struct State, frame, 64);
AT(struct State, arena, 72);
AT(struct State, buffers, 80);
AT(struct State, pipelines, 96);
AT(struct State, vtables, 128);
AT(struct State, iids, 144);
AT(struct State, window, 168);
AT(struct State, depthValid, 200);
AT(struct State, transformed, 232);
AT(struct State, commands, 272);
AT(struct State, arenaBytes, 304);
AT(struct State, indices, 336);
AT(struct State, viewX, 344);
AT(struct State, maxZ, 384);
AT(struct State, colorWrite, 464);
_Static_assert(offsetof(struct State, drawType) - offsetof(struct State, viewX) == sizeof state.saved,
               "saved states");
AT(struct State, drawBase, 528);
AT(struct State, args, 536);
AT(struct State, composite, 664);
AT(struct State, scratch, 792);
AT(struct State, transforms, 824);
AT(struct State, pipelineCount, 1016);
AT(struct State, uploadEnd, 1024);
AT(struct State, vertexBuffer, 1032);
AT(struct State, vertexBufferSize, 1040);
AT(struct State, depthTexture, 1048);
AT(struct State, depthDefined, 1056);
AT(struct State, full, 1064);
AT(struct State, backHeight, 1080);
AT(struct State, targetWidth, 1088);
AT(struct State, alphaTest, 1104);
AT(struct State, targetDepth, 1112);
AT(struct State, bufferLimit, 1120);
AT(struct State, packetVertices, 1128);
AT(struct State, clientHeight, 1144);
AT(struct State, focus, 1152);
AT(struct State, lost, 1160);
AT(struct State, saved, 1168);
AT(struct State, inertStates, 1296);
AT(struct State, textured, 2136);
AT(struct State, packetStride, 2160);
AT(struct State, scissorTest, 2168);
AT(struct State, recording, 2176);
AT(struct State, targetStencil, 2192);
AT(struct State, scissor, 2200);
_Static_assert(sizeof(RECT) == 16, "RECT");
#ifdef D3D9_ENGINE
AT(struct StateBlock, refs, 8);
AT(struct StateBlock, marks, 16);
AT(struct StateBlock, values, 776);
_Static_assert(RenderStates == COUNT(state.inertStates) && CellViewport == 698 && CellScissor == 704 &&
               CellTransforms == 708 && CellFvf == 756 && CellCount == 757, "state block cells");
AT(struct StateBlock, vertexMarks, 3804);
AT(struct StateBlock, vertexValues, 3860);
AT(struct StateBlock, frequencyMarks, 4084);
AT(struct StateBlock, frequencies, 4100);
_Static_assert(sizeof(struct StateBlock) <= 2 * 4096, "a state block fits two pages");
#endif
AT(D3DPRESENT_PARAMETERS, SwapEffect, 24);
AT(D3DPRESENT_PARAMETERS, hDeviceWindow, 32);
AT(D3DPRESENT_PARAMETERS, Windowed, 40);
AT(D3DPRESENT_PARAMETERS, AutoDepthStencilFormat, 48);
AT(D3DPRESENT_PARAMETERS, Flags, 52);
AT(D3DPRESENT_PARAMETERS, PresentationInterval, 60);
AT(D3DDEVICE_CREATION_PARAMETERS, hFocusWindow, 8);
AT(D3DDEVICE_CREATION_PARAMETERS, BehaviorFlags, 16);
AT(D3DVERTEXBUFFER_DESC, Size, 16);
AT(D3DVERTEXBUFFER_DESC, FVF, 20);
AT(D3DINDEXBUFFER_DESC, Size, 16);
AT(D3DVIEWPORT9, MinZ, 16);
_Static_assert(sizeof(D3DMATRIX) == 64 && sizeof(D3DRECT) == 16, "Direct3D layouts");

#ifndef D3D9_ENGINE
AT(struct Template, patches, 8);
AT(struct Template, size, 16);
AT(struct Template, commands, 24);
_Static_assert(sizeof(struct Template) == 32 && COUNT(templates) == 14, "templates");
_Static_assert(sizeof(struct Patch) == 4 && offsetof(struct Patch, size) == 3, "patches");
_Static_assert(sizeof(struct Record) == 48 && sizeof(struct Pipeline) == 24, "tables");
_Static_assert(GpuWidth == WinCompactWidth && GpuHeight == WinCompactHeight &&
               GpuVertexBytes == 65536 && WinCompactWidth == 320 && WinCompactHeight == 200,
               "generated target matches the window");
_Static_assert(GpuColor == 0 && GpuColorView == 1 && GpuVertexShader == 2 && GpuFragmentShader == 3 &&
               GpuHandles == 4, "setup handles");
// Space is counted for passes with depth, whether or not they use it.
_Static_assert(sizeof PlainFirstPassBytes <= sizeof FirstPassBytes &&
               sizeof PlainNextPassBytes <= sizeof NextPassBytes &&
               sizeof PlainPipelineBytes <= sizeof PipelineBytes, "templates without depth are no larger");
// The largest draw, split into uploads, must fit an empty frame: its records in
// the table, and its commands in the one batch that renders the frame.
enum {
    UploadOverhead = 20 + sizeof HeaderBytes + sizeof SetupBytes + sizeof DestroyVerticesBytes +
                     sizeof CreateVerticesBytes + sizeof UploadBytes
};
_Static_assert(UploadOverhead + 96 <= FrameBytes, "an upload holds a triangle");
enum {
    UploadTriangles = (FrameBytes - UploadOverhead) / 96,
    LargestDrawRecords = (GpuVertexBytes / 96 + UploadTriangles - 1) / UploadTriangles
};
_Static_assert(1 + LargestDrawRecords <= MaxRecords &&
               UploadOverhead + sizeof CreateDepthBytes + sizeof FirstPassBytes + sizeof FlushBytes +
               sizeof PipelineBytes + LargestDrawRecords * sizeof DrawBytes <= FrameBytes,
               "a frame holds the largest draw");
#endif

#define P(pointer) ((int64_t)(uintptr_t)(pointer))
#define U(value) ((int64_t)(uint32_t)(value))
#define I(value) ((int64_t)(int32_t)(value))
#define S P(&state)

// D3d9.fs exports.
int32_t D3d9Encode(int64_t, int64_t);
int32_t D3d9Submitted(int64_t, int64_t, int64_t);
int32_t D3d9DrawStep(int64_t);
int32_t D3d9CreateBuffer(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9Lock(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9Unlock(int64_t);
int32_t D3d9BufferDesc(int64_t, int64_t);
int32_t D3d9SetStream(int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9GetStream(int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9SetIndices(int64_t, int64_t);
int32_t D3d9GetIndices(int64_t, int64_t);
int32_t D3d9DrawUP(int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9DrawIndexedUP(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9DrawPrimitive(int64_t, int64_t, int64_t, int64_t);
int32_t D3d9DrawIndexed(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9Clear(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9ClearStep(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
void D3d9RestorePass(int64_t);
void D3d9SetTarget(int64_t, int64_t, int64_t);
int32_t D3d9CopyOut(int64_t, int64_t, int64_t);
int32_t D3d9SetRenderState(int64_t, int64_t, int64_t);
int32_t D3d9GetRenderState(int64_t, int64_t, int64_t);
int32_t D3d9SetFVF(int64_t, int64_t);
int32_t D3d9GetFVF(int64_t, int64_t);
int32_t D3d9SetViewport(int64_t, int64_t);
int32_t D3d9GetViewport(int64_t, int64_t);
int32_t D3d9SetTransform(int64_t, int64_t, int64_t);
int32_t D3d9GetTransform(int64_t, int64_t, int64_t);
int32_t D3d9MultiplyTransform(int64_t, int64_t, int64_t);
int32_t D3d9BindNothing(int64_t, int64_t);
int32_t D3d9GetNothing(int64_t, int64_t);
int32_t D3d9SetSoftwareVP(int64_t, int64_t);
int32_t D3d9BeginScene(int64_t);
int32_t D3d9EndScene(int64_t);
int32_t D3d9CheckPresent(int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9CooperativeLevel(int64_t, int64_t);
int64_t D3d9AddRef(int64_t, int64_t, int64_t);
int64_t D3d9Release(int64_t, int64_t, int64_t);
int32_t D3d9Query(int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9GetParent(int64_t, int64_t, int64_t);
int64_t D3d9CreateFactory(int64_t, int64_t);
int32_t D3d9CheckType(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9CheckFormat(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9CheckSamples(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9CheckDepth(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9GetCaps(int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9CreateDevice(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t D3d9Reset(int64_t, int64_t);
int32_t D3d9GetCreation(int64_t, int64_t);
int32_t D3d9SetScissor(int64_t, int64_t);
int32_t D3d9GetScissor(int64_t, int64_t);
void D3d9RecordCell(int64_t, int64_t, int64_t);
int32_t D3d9RecordRenderState(int64_t, int64_t, int64_t);
int32_t D3d9RecordFVF(int64_t, int64_t);
int32_t D3d9RecordViewport(int64_t, int64_t);
int32_t D3d9RecordScissor(int64_t, int64_t);
int32_t D3d9RecordTransform(int64_t, int64_t, int64_t);
int32_t D3d9ApplyBlock(int64_t, int64_t);
int32_t D3d9CaptureBlock(int64_t, int64_t);

// --- submission ---------------------------------------------------------------

enum { NeedFlush = 1 };

#ifdef D3D9_ENGINE
// The window that receives GPU work, kept until the final release has cleaned up,
// and whether there is anything to clean up.
static HWND submitWindow;
static BOOL live;

UINT64 D3d9NextHandle(void) { return (UINT64)++state.lastHandle; }
IDirect3DDevice9 *D3d9Device(void) { return &device; }
int64_t D3d9State(void) { return S; }

// For the engine: the scissor rectangle as the application set it, or FALSE if the test is off.
BOOL D3d9Scissor(RECT *out)
{
    if (!out || !state.scissorTest) return FALSE;
    *out = state.scissor;
    return TRUE;
}

// A pure device refuses to return most state, but not interfaces.
BOOL D3d9Pure(void) { return (state.creationFlags & D3DCREATE_PUREDEVICE) != 0; }

// While a state block is being recorded, setters change only the block. One that fails, or
// that sets what blocks cannot hold, makes EndStateBlock fail: applications rarely check
// setters, and must not get a block that silently lacks something.
static HRESULT recorded(HRESULT hr)
{
    if (FAILED(hr)) state.recordFailed = TRUE;
    return hr;
}
#define RECORD(call) do { if (state.recording) return recorded(call); } while (0)

BOOL D3d9RefuseRecording(void)
{
    if (!state.recording) return FALSE;
    state.recordFailed = TRUE;
    return TRUE;
}
#define NOT_RECORDED() do { if (D3d9RefuseRecording()) return D3DERR_NOTAVAILABLE; } while (0)

static int64_t stageCell(DWORD stage, DWORD type) { return CellStages + (int64_t)stage * StageStates + type; }

// Where a block keeps a sampler state, by compact stage.
struct SamplerCell { BYTE *mark; DWORD *value; };
static struct SamplerCell samplerCell(struct StateBlock *block, UINT stage, DWORD type)
{
    if (stage >= TexPixelStages) {
        const UINT vertex = stage - TexPixelStages;
        return (struct SamplerCell){&block->vertexMarks[vertex][type], &block->vertexValues[vertex][type]};
    }
    const UINT cell = CellSamplers + stage * SamplerStates + type;
    return (struct SamplerCell){&block->marks[cell], &block->values[cell]};
}

// textures.c has checked the arguments.
BOOL D3d9RecordSampler(DWORD stage, D3DSAMPLERSTATETYPE key, DWORD value)
{
    if (!state.recording) return FALSE;
    const struct SamplerCell cell = samplerCell(state.recording, TexCompactStage(stage), (DWORD)key);
    *cell.value = value;
    *cell.mark = 1;
    return TRUE;
}

static void discardRecording(void)
{
    if (state.recording) VirtualFree(state.recording, 0, MEM_RELEASE);
    state.recording = NULL;
}

// Draws and clears of whole targets reach the renderer in two steps: the engine queues them, and
// EngineFlush, or an operation that must follow them, submits what is queued through D3d9SendDraw,
// which need not wait. A queued clear can instead become the load operation of a later draw's pass.
// Partial clears and updates of sampled textures may use D3d9SendDraw too. All other submissions,
// including the queued draws or clear that EngineDrain and EnginePresent submit, wait for everything
// before them, and also fail if earlier draws or clears did.
// None of the functions that submit may flush, since the engine calls them while it does.
//
// A draw or clear can thus fail after its call has succeeded. Its results are gone, so the device is
// then lost: that is how a failure noticed where none can be returned, such as in a Release,
// reaches the application. Reset recovers. The same goes for all that D3d9SendDraw submits.

// Has D3d9SendDraw submitted anything since the last submission that waited and succeeded?
static BOOL drawsInFlight;

void D3d9Lose(void)
{
    if (!state.lost) DbgPrint("[D3D9] *** D3d9Lose() TRIGGERED (inScene=%d drawsInFlight=%d) ***\n", state.inScene, drawsInFlight);
    state.lost = TRUE;
}

// The result of a submission that waits. If it failed, it may be draws or clears before it that did.
static HRESULT waited(BOOL succeeded)
{
    if (succeeded) drawsInFlight = FALSE;
    else {
        static uint32_t wfail = 0;
        if (wfail++ < 6) DbgPrint("[D3D9] waited() FAILED (drawsInFlight=%d)\n", drawsInFlight);
        if (drawsInFlight) D3d9Lose();
    }
    return succeeded ? D3D_OK : D3DERR_DEVICELOST;
}

HRESULT D3d9Send(const UINT *data, UINT byteCount)
{
    BOOL ok = submitWindow && RbtSubmitGpu(submitWindow, data, byteCount);
    if (!ok) {
        static uint32_t sfail = 0;
        if (sfail++ < 6) DbgPrint("[D3D9] D3d9Send FAILED bytes=%u hdr=0x%08x/%u/%u/%u\n",
                                  byteCount, data ? data[0] : 0, data && byteCount>=8 ? data[1] : 0,
                                  data && byteCount>=16 ? data[3] : 0, data && byteCount>=28 ? data[6] : 0);
    }
    return waited(ok);
}

HRESULT D3d9Read(const UINT *data, UINT byteCount, void *output, UINT outputBytes)
{
    return waited(submitWindow && RbtReadGpu(submitWindow, data, byteCount, output, outputBytes));
}

static inline uint64_t d3d9_tsc(void) {
    uint32_t lo, hi;
    __asm__ __volatile__("rdtsc" : "=a"(lo), "=d"(hi));
    return ((uint64_t)hi << 32) | lo;
}
static uint64_t prof_dip_t, prof_prog_t, prof_eng_t, prof_send_t, prof_dp_t, prof_tex_t, prof_pres_t, prof_rs_t, prof_lk_t, prof_ss_t, prof_cl_t, prof_frame_start;
static uint32_t prof_dip_n, prof_dp_n, prof_send_n, prof_tex_n, prof_rs_n, prof_lk_n, prof_ss_n, prof_cl_n, prof_chunk_n, prof_win_tick;

HRESULT D3d9SendDraw(const UINT *data, UINT byteCount)
{
    uint64_t t0 = d3d9_tsc();
    // Even a submission that fails may have started.
    drawsInFlight = TRUE;
    BOOL ok = submitWindow && RbtSubmitDrawGpu(submitWindow, data, byteCount);
    prof_send_t += d3d9_tsc() - t0;
    prof_send_n++;
    if (ok) return D3D_OK;
    static uint32_t dfail = 0;
    if (dfail++ < 6) DbgPrint("[D3D9] D3d9SendDraw FAILED bytes=%u hdr=0x%08x/%u\n",
                              byteCount, data ? data[0] : 0, data && byteCount>=8 ? data[1] : 0);
    D3d9Lose();
    return D3DERR_DEVICELOST;
}

HRESULT D3d9FlushDraws(void)
{
    HRESULT hr = EngineFlush();
    if (FAILED(hr)) {
        static uint32_t ffail = 0;
        if (ffail++ < 6) DbgPrint("[D3D9] D3d9FlushDraws EngineFlush hr=0x%08x\n", (unsigned)hr);
        D3d9Lose();
    }
    return state.lost ? D3DERR_DEVICELOST : D3D_OK;
}

// Wait for what D3d9SendDraw has in flight, if anything, with a batch of no commands.
static HRESULT fence(void)
{
    if (rbtGpuDirectValid(g_rbtDirectGpu)) {
        drawsInFlight = FALSE;
        return D3D_OK;
    }
    static const UINT empty[] = {
        0x31444e52, 12, 0, 0, // Envelope: 12 bytes of commands, no grant, nothing to present
        0x53434752, 1, 0      // "RGCS", version 1, no commands
    };
    return drawsInFlight ? D3d9Send(empty, sizeof empty) : D3D_OK;
}

// Submit the pending draws or clear and wait for everything. What EngineDrain has waited for leaves
// nothing in flight, so the fence is only for when nothing was pending, or it failed.
HRESULT D3d9Drain(void)
{
    if (FAILED(EngineDrain())) D3d9Lose();
    const HRESULT fenced = fence();
    return state.lost ? D3DERR_DEVICELOST : fenced;
}

// Call after anything that may have dropped the last device reference. That can
// be the release of any object, since each holds one.
static void retire(void)
{
    if (!live || state.deviceRefs) return;
    live = FALSE; // What this calls may release references again.
    discardRecording();
    ProgramReset();
    TexShutdown();
    EngineShutdown();
    // The next device uses the same connection. It must not be the one to learn that draws of
    // this one failed, and there is no longer a device to report that.
    (void)fence();
    if (state.arena && !arenaIsDma) VirtualFree(state.arena, 0, MEM_RELEASE);
    arenaIsDma = FALSE;
    state.arena = NULL;
    state.arenaBytes = 0;
    submitWindow = NULL;
}

ULONG D3d9DeviceRef(BOOL add)
{
    if (add) return (ULONG)D3d9AddRef(S, P(&device), KindDevice);
    const ULONG refs = (ULONG)D3d9Release(S, P(&device), KindDevice);
    retire();
    return refs;
}

// The engine has executed or queued an operation, or failed to, and has taken what it needs
// from textures.c. Textures that this replaced can go: destroying one flushes the draws that
// still use it, which may lose the device.
static HRESULT rendered(HRESULT hr)
{
    TexFrameDone();
    return SUCCEEDED(hr) && state.lost ? D3DERR_DEVICELOST : hr;
}

// Every successful SetRenderTarget resets the viewport and scissor rectangle, even for the
// same target.
void D3d9TargetChanged(UINT width, UINT height) { D3d9SetTarget(S, U(width), U(height)); }

// A clear asks what depth surface there is, if any. Draws need not: Engine.fs resolves the
// targets of each one itself.
static HRESULT syncDepth(void)
{
    UINT64 color = 0, depth = UINT64_MAX;
    UINT width = 0, height = 0;
    if (state.lost) return D3DERR_DEVICELOST;
    D3DFORMAT format = D3DFMT_UNKNOWN;
    HRESULT hr = TexTargets(&color, &depth, &width, &height);
    if (SUCCEEDED(hr)) hr = TexDepthFormat(&format);
    if (FAILED(hr)) return hr;
    state.targetDepth = depth != UINT64_MAX;
    state.targetStencil = format == D3DFMT_D24S8;
    return D3D_OK;
}

// The pixel shader of the current draw if it has no vertex shader. prepareFixedVertex fills this once
// for all packets of the draw.
static struct ProgramPacket pixelPacket;

// Draw the fixed-function vertices that D3d9.fs has left in frame, with the pixel shader if one is
// bound: draws with a vertex shader do not come here. Clears have their own call, and never use it.
static HRESULT submit(BOOL)
{
    return rendered(ProgramActive() ? EngineDrawFixedPixelShader(&pixelPacket) : EngineDrawFixed(FALSE));
}

// Only draws with a vertex shader can be instanced.
static HRESULT checkFixedFrequency(void) { return ProgramFrequency(0) == 1 ? D3D_OK : D3DERR_NOTAVAILABLE; }

// Engine.fs evaluates the texture stages. It fails for what it cannot draw.
static HRESULT prepareFixed(void)
{
    const HRESULT hr = checkFixedFrequency();
    return SUCCEEDED(hr) ? EnginePrepareFixed(TexFixedBound()) : hr;
}

// Before a draw with only a pixel shader, whose vertices D3d9.fs processes.
static HRESULT prepareFixedVertex(void)
{
    if (!state.inScene) return D3DERR_INVALIDCALL;
    UINT inputs = 0;
    HRESULT hr = checkFixedFrequency();
    if (SUCCEEDED(hr)) hr = ProgramFixedVertex(&pixelPacket, &inputs);
    return SUCCEEDED(hr) ? EnginePrepareFixedVertex(inputs) : hr;
}

// Before a draw with only a vertex shader: EngineDraw supplies the pixel stage that this prepares.
static HRESULT prepareFixedPixel(void)
{
    UINT samplerMask, colorMask; // Only for ValidateDevice
    const HRESULT hr = ProgramValidate(&samplerMask, &colorMask);
    return SUCCEEDED(hr) ? EnginePrepareFixedPixel(TexFixedBound(), ProgramVertexOutputs()) : hr;
}

// Can the current shaders or texture stages draw with the current textures and targets? Needs no
// scene or vertices, and changes nothing: not even what a draw would upload or create.
static HRESULT WINAPI validateDevice(Device *, DWORD *passes)
{
    if (!passes) return D3DERR_INVALIDCALL;
    if (state.lost) return D3DERR_DEVICELOST;
    UINT samplerMask = 0, colorMask = 1; // The fixed-function pipeline writes only target 0.
    const UINT active = ProgramActive();
    HRESULT hr = active ? ProgramValidate(&samplerMask, &colorMask) : D3D_OK;
    if (SUCCEEDED(hr) && !(active & ProgramVertex)) hr = checkFixedFrequency();
    if (SUCCEEDED(hr)) {
        if (!active) hr = EngineValidateFixed(TexFixedBound(), &samplerMask);
        // A lone vertex shader is of model 2, which has no samplers: the mask is that of stage 0.
        else if (active == ProgramVertex)
            hr = EngineValidateFixedPixel(TexFixedBound(), ProgramVertexOutputs(), &samplerMask);
        else if (active == ProgramPixel) hr = EngineValidateFixedVertex(ProgramPixelInputs());
    }
    if (SUCCEEDED(hr)) hr = TexValidate(samplerMask);
    if (SUCCEEDED(hr) && (colorMask & 2)) {
        UINT64 second = UINT64_MAX;
        hr = TexSecondTarget(&second);
        if (SUCCEEDED(hr)) hr = EngineValidateSecond(colorMask, second != UINT64_MAX);
    }
    if (FAILED(hr)) return hr;
    *passes = 1;
    return D3D_OK;
}

// Draw with a vertex shader. `active` is ProgramActive(): the pixel stage may be fixed-function.
// ProgramDraw also unbinds what a UP draw must leave unset.
static IDirect3DPixelShader9 *d3d9_dummy_ps = NULL;
static uint32_t d3d9_dummy_ps_draws = 0, d3d9_fixed_px_draws = 0;
static uint32_t d3d9_trace_frame_done = 0, d3d9_trace_draws = 0;
static BOOL d3d9_tracing_frame = FALSE;
extern uint32_t d3d9_get_ps_ok(void), d3d9_get_ps_fail(void), d3d9_get_vs_ok(void), d3d9_get_vs_fail(void);
extern void ProgramDiagState(void);
extern void TexDiagBound(uint64_t samplerMask);
static HRESULT WINAPI getState(Device *, D3DRENDERSTATETYPE, DWORD *);
static void d3d9_trace_draw_detail(const char *tag, D3DPRIMITIVETYPE type, UINT vtx, UINT cnt, BOOL indexed, const struct ProgramPacket *pkt)
{
    DbgPrint("[D3D9] %s type=%u idx=%d vtx=%u cnt=%u vsB=%lld psB=%lld bl=%lld(%lld,%lld,%lld) z=%lld/%lld/%lld fog=%u/%u/%08x at=%lld/%u/%u cw=0x%llx cull=%lld samp=0x%llx cm=0x%llx\n",
             tag, (unsigned)type, indexed, vtx, cnt,
             pkt ? (long long)pkt->vsBytes : 0LL, pkt ? (long long)pkt->psBytes : 0LL,
             (long long)state.blendEnable, (long long)state.srcBlend, (long long)state.destBlend, (long long)state.blendOp,
             (long long)state.zEnable, (long long)state.zWrite, (long long)state.zFunc,
             (unsigned)state.inertStates[D3DRS_FOGENABLE], (unsigned)state.inertStates[D3DRS_FOGTABLEMODE], (unsigned)state.inertStates[D3DRS_FOGCOLOR],
             (long long)state.alphaTest, (unsigned)state.inertStates[D3DRS_ALPHAFUNC], (unsigned)state.inertStates[D3DRS_ALPHAREF],
             (unsigned long long)state.colorWrite, (long long)state.cull,
             pkt ? (unsigned long long)pkt->samplerMask : 0ULL,
             pkt ? (unsigned long long)pkt->colorMask : 0ULL);
    if (pkt && pkt->samplerMask) TexDiagBound(pkt->samplerMask);
}
static struct {
    int64_t vsB, psB;
    uint64_t samp;
    int64_t bl, sb, db, ze, zw, zf, cw;
    uint32_t fog, draws, tris;
} d3d9_pass_seen[64];
static uint32_t d3d9_pass_count = 0;
static uint32_t d3d9_terrain_seen = 0;
static void d3d9_dump_gamelog_once(void)
{
    static BOOL dumped = FALSE;
    if (dumped) return;
    dumped = TRUE;
    static const char *const paths[] = { "P:\\Documents\\Game.log", "G:\\Game.log", "G:\\Bin64\\Game.log", "C:\\Game.log" };
    for (int pi = 0; pi < 4; ++pi) {
        HANDLE h = CreateFileA(paths[pi], GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
        if (h == INVALID_HANDLE_VALUE) continue;
        DWORD sz = GetFileSize(h, NULL);
        DbgPrint("[D3D9] === GAMELOG %s (size=%u) ===\n", paths[pi], (unsigned)sz);
        static char buf[65536];
        DWORD total = 0, rd = 0;
        uint32_t printed = 0;
        char line[256];
        UINT lpos = 0;
        while (ReadFile(h, buf, sizeof buf, &rd, NULL) && rd > 0 && total < 1048576) {
            total += rd;
            for (DWORD i = 0; i < rd; ++i) {
                char c = buf[i];
                if (c == '\r') continue;
                if (c == '\n' || lpos >= sizeof(line) - 1) {
                    line[lpos] = 0;
                    if (lpos > 0 && printed < 90) {
                        BOOL want = FALSE;
                        for (UINT k = 0; k + 3 < lpos && !want; ++k) {
                            if ((line[k] == 'T' || line[k] == 't') && line[k+1] == 'e' && line[k+2] == 'r' && line[k+3] == 'r') want = TRUE;
                            else if ((line[k] == 'C' || line[k] == 'c') && line[k+1] == 'o' && line[k+2] == 'v' && line[k+3] == 'e') want = TRUE;
                            else if ((line[k] == 'E' || line[k] == 'e') && line[k+1] == 'r' && line[k+2] == 'r' && line[k+3] == 'o') want = TRUE;
                            else if ((line[k] == 'W' || line[k] == 'w') && line[k+1] == 'a' && line[k+2] == 'r' && line[k+3] == 'n') want = TRUE;
                            else if ((line[k] == 'P' || line[k] == 'p') && line[k+1] == 'o' && line[k+2] == 'o' && line[k+3] == 'l') want = TRUE;
                            else if ((line[k] == 'S' || line[k] == 's') && line[k+1] == 't' && line[k+2] == 'r' && line[k+3] == 'e') want = TRUE;
                            else if (line[k] == 'D' && line[k+1] == 'X' && line[k+2] == 'T') want = TRUE;
                            else if (line[k] == '3' && line[k+1] == 'D' && line[k+2] == 'C') want = TRUE;
                        }
                        if (want) {
                            DbgPrint("[CRYLOG] %s\n", line);
                            printed++;
                        }
                    }
                    lpos = 0;
                } else {
                    line[lpos++] = c;
                }
            }
        }
        CloseHandle(h);
        DbgPrint("[D3D9] === END GAMELOG (%u lines) ===\n", printed);
        break;
    }
}
static void d3d9_record_trace_pass(D3DPRIMITIVETYPE type, UINT vtx, UINT cnt, BOOL indexed, const struct ProgramPacket *pkt)
{
    if (!d3d9_tracing_frame || !pkt) return;
    d3d9_trace_draws++;
    if (pkt->psBytes == 652 && d3d9_terrain_seen < 12) {
        d3d9_terrain_seen++;
        DbgPrint("[D3D9] TERRAIN-DRAW #%u vtx=%u cnt=%u samp=0x%llx\n", d3d9_terrain_seen, vtx, cnt, (unsigned long long)pkt->samplerMask);
        TexDiagBound(pkt->samplerMask);
    }
    uint32_t fog = state.inertStates[D3DRS_FOGENABLE];
    for (uint32_t i = 0; i < d3d9_pass_count; ++i) {
        if (d3d9_pass_seen[i].vsB == pkt->vsBytes && d3d9_pass_seen[i].psB == pkt->psBytes &&
            d3d9_pass_seen[i].samp == pkt->samplerMask && d3d9_pass_seen[i].bl == state.blendEnable &&
            d3d9_pass_seen[i].sb == state.srcBlend && d3d9_pass_seen[i].db == state.destBlend &&
            d3d9_pass_seen[i].ze == state.zEnable && d3d9_pass_seen[i].zw == state.zWrite &&
            d3d9_pass_seen[i].zf == state.zFunc && d3d9_pass_seen[i].cw == state.colorWrite &&
            d3d9_pass_seen[i].fog == fog) {
            d3d9_pass_seen[i].draws++;
            d3d9_pass_seen[i].tris += cnt;
            return;
        }
    }
    if (d3d9_pass_count < 64) {
        uint32_t idx = d3d9_pass_count++;
        d3d9_pass_seen[idx].vsB = pkt->vsBytes; d3d9_pass_seen[idx].psB = pkt->psBytes;
        d3d9_pass_seen[idx].samp = pkt->samplerMask; d3d9_pass_seen[idx].bl = state.blendEnable;
        d3d9_pass_seen[idx].sb = state.srcBlend; d3d9_pass_seen[idx].db = state.destBlend;
        d3d9_pass_seen[idx].ze = state.zEnable; d3d9_pass_seen[idx].zw = state.zWrite;
        d3d9_pass_seen[idx].zf = state.zFunc; d3d9_pass_seen[idx].cw = state.colorWrite;
        d3d9_pass_seen[idx].fog = fog; d3d9_pass_seen[idx].draws = 1; d3d9_pass_seen[idx].tris = cnt;
        char tag[24];
        tag[0] = 'P'; tag[1] = 'A'; tag[2] = 'S'; tag[3] = 'S'; tag[4] = '#';
        tag[5] = (char)('0' + (idx / 10)); tag[6] = (char)('0' + (idx % 10)); tag[7] = 0;
        d3d9_trace_draw_detail(tag, type, vtx, cnt, indexed, pkt);
    }
}
static HRESULT drawProgram(UINT active, D3DPRIMITIVETYPE type, INT base, UINT low, UINT vertices, UINT start,
                           UINT count, BOOL indexed, const void *up, UINT stride, const void *indices,
                           D3DFORMAT format)
{
    static struct ProgramPacket packet;
    if (!state.inScene) return D3DERR_INVALIDCALL;
    BOOL usedDummyPs = FALSE;
    HRESULT hr = active & ProgramPixel ? D3D_OK : prepareFixedPixel();
    if (SUCCEEDED(hr) && !(active & ProgramPixel)) d3d9_fixed_px_draws++;
    if (FAILED(hr) && !(active & ProgramPixel) && state.colorWrite == 0) {
        // Depth-only Z-prepass / shadow pass (VS bound, PS = NULL): bind a minimal ps_2_0
        // (sampling s0 when alphaTest is active so alpha-tested rocks/foliage discard properly).
        static IDirect3DPixelShader9 *d3d9_alpha_dummy_ps = NULL;
        IDirect3DPixelShader9 *chosen = NULL;
        if (state.alphaTest) {
            if (!d3d9_alpha_dummy_ps) {
                static const DWORD alphaDummyPs[] = {
                    0xffff0200u,
                    0x0200001fu, 0x80000000u, 0xb0030000u, // dcl t0.xy
                    0x0200001fu, 0x90000000u, 0xa00f0800u, // dcl_2d s0
                    0x03000042u, 0x800f0000u, 0xb0e40000u, 0xa0e40800u, // texld r0, t0, s0
                    0x02000001u, 0x800f0800u, 0x80e40000u, // mov oC0, r0
                    0x0000ffffu
                };
                (void)ProgramCreatePixelShader(&device, alphaDummyPs, &d3d9_alpha_dummy_ps);
            }
            chosen = d3d9_alpha_dummy_ps;
        }
        if (!chosen) {
            if (!d3d9_dummy_ps) {
                static const DWORD dummyPs[] = {
                    0xffff0200u,
                    0x05000051u, 0xa00f0000u, 0x00000000u, 0x00000000u, 0x00000000u, 0x3f800000u,
                    0x02000001u, 0x800f0800u, 0xa0e40000u,
                    0x0000ffffu
                };
                (void)ProgramCreatePixelShader(&device, dummyPs, &d3d9_dummy_ps);
            }
            chosen = d3d9_dummy_ps;
        }
        if (chosen && SUCCEEDED(ProgramSetPixelShader(&device, chosen))) {
            usedDummyPs = TRUE;
            d3d9_dummy_ps_draws++;
            hr = D3D_OK;
        }
    }
    if (FAILED(hr)) {
        static uint32_t pf = 0;
        if (pf++ < 8) DbgPrint("[D3D9] drawProgram prepareFixedPixel hr=0x%08x\n", (unsigned)hr);
        return hr;
    }
    if ((type == D3DPT_TRIANGLELIST || type == D3DPT_TRIANGLESTRIP) && count > 1536) {
        prof_chunk_n++;
        UINT done = 0;
        const SIZE_T idxStride = (format == D3DFMT_INDEX32) ? 4u : 2u;
        const UINT elemMul = (type == D3DPT_TRIANGLELIST) ? 3u : 1u;
        while (done < count) {
            UINT batch = count - done;
            if (batch > 1536) batch = 1536; // Even count preserves TRIANGLESTRIP winding parity
            const void *batchUp = (!indexed && up) ? (const unsigned char *)up + (SIZE_T)done * elemMul * stride : up;
            const void *batchIdx = (indexed && indices) ? (const unsigned char *)indices + (SIZE_T)done * elemMul * idxStride : indices;
            UINT batchStart = ((indexed && indices) || (!indexed && up)) ? start : start + done * elemMul;
            uint64_t tp0 = d3d9_tsc();
            hr = ProgramDraw(type, base, low, vertices, batchStart, batch, indexed, batchUp, stride, batchIdx, format, &packet);
            prof_prog_t += d3d9_tsc() - tp0;
            if (FAILED(hr)) {
                static uint32_t pd = 0;
                if (pd++ < 8) {
                    DbgPrint("[D3D9] drawProgram(chunk) ProgramDraw hr=0x%08x type=%u cnt=%u/%u idx=%d\n", (unsigned)hr, type, batch, count, indexed);
                    ProgramDiagState();
                }
                if (usedDummyPs) (void)ProgramSetPixelShader(&device, NULL);
                return hr;
            }
            uint64_t te0 = d3d9_tsc();
            hr = EngineDraw(&packet);
            prof_eng_t += d3d9_tsc() - te0;
            if (FAILED(hr)) {
                static uint32_t ed = 0;
                if (ed++ < 8) {
                    DbgPrint("[D3D9] drawProgram(chunk) EngineDraw hr=0x%08x type=%u cnt=%u idx=%d\n", (unsigned)hr, type, batch, indexed);
                    d3d9_trace_draw_detail("FAIL-ED-CHUNK", type, vertices, batch, indexed, &packet);
                }
            }
            hr = rendered(hr);
            if (FAILED(hr)) {
                if (usedDummyPs) (void)ProgramSetPixelShader(&device, NULL);
                return hr;
            }
            done += batch;
        }
        d3d9_record_trace_pass(type, vertices, count, indexed, &packet);
        if (usedDummyPs) (void)ProgramSetPixelShader(&device, NULL);
        return D3D_OK;
    }
    uint64_t tp0 = d3d9_tsc();
    hr = ProgramDraw(type, base, low, vertices, start, count, indexed, up, stride, indices, format, &packet);
    prof_prog_t += d3d9_tsc() - tp0;
    if (FAILED(hr)) {
        static uint32_t pd = 0;
        if (pd++ < 8) {
            DbgPrint("[D3D9] drawProgram ProgramDraw hr=0x%08x type=%u cnt=%u idx=%d fvf=0x%llx\n", (unsigned)hr, type, count, indexed, (unsigned long long)state.fvf);
            ProgramDiagState();
        }
        if (usedDummyPs) (void)ProgramSetPixelShader(&device, NULL);
        return hr;
    }
    uint64_t te0 = d3d9_tsc();
    hr = EngineDraw(&packet);
    prof_eng_t += d3d9_tsc() - te0;
    d3d9_record_trace_pass(type, vertices, count, indexed, &packet);
    if (FAILED(hr)) {
        static uint32_t ed = 0;
        if (ed++ < 8) {
            DbgPrint("[D3D9] drawProgram EngineDraw hr=0x%08x type=%u cnt=%u idx=%d\n", (unsigned)hr, type, count, indexed);
            d3d9_trace_draw_detail("FAIL-ED", type, vertices, count, indexed, &packet);
        }
    }
    if (usedDummyPs) (void)ProgramSetPixelShader(&device, NULL);
    return rendered(hr);
}
// Drawing cannot go on after draws were lost in the middle of a scene: the renderer may lack
// objects that they were to create. A failed Reset has ended the scene.
#define DRAW_PROGRAM(...) do { \
        if (state.lost && state.inScene) return D3DERR_DEVICELOST; \
        const UINT active = ProgramActive(); \
        if (active & ProgramVertex) return drawProgram(active, __VA_ARGS__); \
        const HRESULT ready = active ? prepareFixedVertex() : prepareFixed(); \
        if (FAILED(ready)) return ready; \
    } while (0)
#else
static void retire(void) {}
#define DRAW_PROGRAM(...) ((void)0)
#define RECORD(call) ((void)0)
#define NOT_RECORDED() ((void)0)

// Render and present the whole frame, or only upload its pending vertices.
static HRESULT submit(BOOL present)
{
    const UINT size = (UINT)D3d9Encode(S, present);
    return D3d9Submitted(S, RbtSubmitGpu(state.window, frame, size), present);
}
#endif

// Continue a draw whose vertices need more than one upload, or packet. Each step
// takes at least one more triangle, so this ends.
static HRESULT finishDraw(HRESULT hr)
{
    while (hr == NeedFlush) {
        hr = submit(FALSE);
        if (SUCCEEDED(hr)) hr = D3d9DrawStep(S);
    }
    return hr;
}

static uint32_t d3d9_present_count = 0;
static uint32_t d3d9_clr_ok = 0, d3d9_clr_fail = 0, d3d9_last_fill = 0;
static uint32_t d3d9_dp_ok = 0, d3d9_dp_fail = 0;
static uint32_t d3d9_dip_ok = 0, d3d9_dip_fail = 0;
static uint32_t d3d9_dup_ok = 0, d3d9_dup_fail = 0;
static uint32_t d3d9_diup_ok = 0, d3d9_diup_fail = 0;
static uint32_t d3d9_tex_ok = 0, d3d9_tex_fail = 0;
static uint32_t d3d9_rt_ok = 0, d3d9_rt_fail = 0;
static uint32_t d3d9_vb_ok = 0, d3d9_vb_fail = 0, d3d9_ib_ok = 0, d3d9_ib_fail = 0;
static uint32_t d3d9_rej_count = 0;

static uint32_t d3d9_stex_nonnull = 0, d3d9_stex_null = 0;
static uint32_t d3d9_crt_ok = 0, d3d9_crt_fail = 0;
static uint32_t d3d9_cds_ok = 0, d3d9_cds_fail = 0;
static uint32_t d3d9_ccube_ok = 0, d3d9_ccube_fail = 0;

static HRESULT WINAPI diagCreateCubeTexture(Device *dev, UINT edge, UINT levels, DWORD usage,
                                            D3DFORMAT fmt, D3DPOOL pool, IDirect3DCubeTexture9 **out, HANDLE *shared)
{
    DWORD effUsage = usage & ~(DWORD)D3DUSAGE_AUTOGENMIPMAP;
    UINT effLevels = (usage & D3DUSAGE_AUTOGENMIPMAP) && levels == 0 ? 1 : levels;
    HRESULT hr = TexDeviceCreateCubeTexture(dev, edge, effLevels, effUsage, fmt, pool, out, shared);
    if (SUCCEEDED(hr)) d3d9_ccube_ok++;
    else { d3d9_ccube_fail++; if (d3d9_ccube_fail <= 8) DbgPrint("[D3D9] CreateCubeTex FAIL #%u edge=%u lv=%u use=0x%x fmt=0x%x pool=%u hr=0x%08x\n", d3d9_ccube_fail, edge, levels, (unsigned)usage, (unsigned)fmt, (unsigned)pool, (unsigned)hr); }
    return hr;
}

static HRESULT WINAPI getViewport(Device *, D3DVIEWPORT9 *);
static HRESULT WINAPI setViewport(Device *, const D3DVIEWPORT9 *);
static HRESULT WINAPI getState(Device *, D3DRENDERSTATETYPE, DWORD *);
static HRESULT WINAPI setState(Device *, D3DRENDERSTATETYPE, DWORD);
static void d3d9ClearNewTarget(IDirect3DSurface9 *surf, UINT w, UINT h)
{
    if (!surf || !w || !h) return;
    IDirect3DSurface9 *oldRt0 = NULL, *oldRt1 = NULL, *oldDs = NULL;
    D3DVIEWPORT9 oldVp = {0};
    DWORD oldScissor = 0;
    (void)TexDeviceGetRenderTarget(&device, 0, &oldRt0);
    (void)TexDeviceGetRenderTarget(&device, 1, &oldRt1);
    (void)TexDeviceGetDepthStencilSurface(&device, &oldDs);
    (void)getViewport(&device, &oldVp);
    (void)getState(&device, D3DRS_SCISSORTESTENABLE, &oldScissor);
    if (oldScissor) (void)setState(&device, D3DRS_SCISSORTESTENABLE, FALSE);
    (void)TexDeviceSetRenderTarget(&device, 1, NULL);
    (void)TexDeviceSetDepthStencilSurface(&device, NULL);
    if (SUCCEEDED(TexDeviceSetRenderTarget(&device, 0, surf))) {
        D3DVIEWPORT9 vp = { 0, 0, w, h, 0.0f, 1.0f };
        (void)setViewport(&device, &vp);
        (void)EngineClear(D3DCLEAR_TARGET, 0, 1.0f, 0);
        (void)EngineFlush();
    }
    if (oldRt0) { (void)TexDeviceSetRenderTarget(&device, 0, oldRt0); oldRt0->lpVtbl->Release(oldRt0); }
    if (oldRt1) { (void)TexDeviceSetRenderTarget(&device, 1, oldRt1); oldRt1->lpVtbl->Release(oldRt1); }
    if (oldDs)  { (void)TexDeviceSetDepthStencilSurface(&device, oldDs); oldDs->lpVtbl->Release(oldDs); }
    if (oldVp.Width && oldVp.Height) (void)setViewport(&device, &oldVp);
    if (oldScissor) (void)setState(&device, D3DRS_SCISSORTESTENABLE, oldScissor);
}

static HRESULT WINAPI diagCreateRenderTarget(Device *dev, UINT w, UINT h, D3DFORMAT fmt, D3DMULTISAMPLE_TYPE ms,
                                             DWORD mq, BOOL lockable, IDirect3DSurface9 **out, HANDLE *shared)
{
    HRESULT hr = TexDeviceCreateRenderTarget(dev, w, h, fmt, ms, mq, lockable, out, shared);
    if (SUCCEEDED(hr)) {
        d3d9_crt_ok++;
        if (d3d9_crt_ok <= 16)
            DbgPrint("[D3D9] CreateRT #%u %ux%u fmt=0x%x\n", d3d9_crt_ok, w, h, (unsigned)fmt);
        if (out && *out) d3d9ClearNewTarget(*out, w, h);
    }
    else { d3d9_crt_fail++; if (d3d9_crt_fail <= 6) DbgPrint("[D3D9] CreateRT FAIL #%u %ux%u fmt=%u hr=0x%08x\n", d3d9_crt_fail, w, h, (unsigned)fmt, (unsigned)hr); }
    return hr;
}

static HRESULT WINAPI diagCreateDepthStencil(Device *dev, UINT w, UINT h, D3DFORMAT fmt, D3DMULTISAMPLE_TYPE ms,
                                             DWORD mq, BOOL discard, IDirect3DSurface9 **out, HANDLE *shared)
{
    HRESULT hr = TexDeviceCreateDepthStencilSurface(dev, w, h, fmt, ms, mq, discard, out, shared);
    if (SUCCEEDED(hr)) d3d9_cds_ok++;
    else { d3d9_cds_fail++; if (d3d9_cds_fail <= 6) DbgPrint("[D3D9] CreateDS FAIL #%u %ux%u fmt=%u hr=0x%08x\n", d3d9_cds_fail, w, h, (unsigned)fmt, (unsigned)hr); }
    return hr;
}

static HRESULT WINAPI diagCreateTexture(Device *dev, UINT w, UINT h, UINT levels, DWORD usage,
                                        D3DFORMAT fmt, D3DPOOL pool, IDirect3DTexture9 **out, HANDLE *shared)
{
    DWORD effUsage = usage & ~(DWORD)D3DUSAGE_AUTOGENMIPMAP;
    UINT effLevels = (usage & D3DUSAGE_AUTOGENMIPMAP) && levels == 0 ? 1 : levels;
    HRESULT hr = TexDeviceCreateTexture(dev, w, h, effLevels, effUsage, fmt, pool, out, shared);
    if (SUCCEEDED(hr)) {
        d3d9_tex_ok++;
        if (w == 256 && h == 256 && fmt == D3DFMT_DXT5) {
            static uint32_t dxt5_256 = 0;
            dxt5_256++;
            if (dxt5_256 <= 4 || dxt5_256 == 128 || dxt5_256 == 256)
                DbgPrint("[D3D9] CreateTex(256 DXT5) #%u lv=%u->%u use=0x%x->0x%x pool=%u\n",
                         dxt5_256, levels, effLevels, (unsigned)usage, (unsigned)effUsage, (unsigned)pool);
        }
        if ((effUsage & D3DUSAGE_RENDERTARGET) && out && *out) {
            static uint32_t rt_tex_n = 0;
            rt_tex_n++;
            if (rt_tex_n <= 4 || (w != 1024 || h != 1024))
                DbgPrint("[D3D9] CreateTexRT #%u %ux%u fmt=0x%x lv=%u\n", rt_tex_n, w, h, (unsigned)fmt, effLevels);
            IDirect3DSurface9 *s = NULL;
            if (SUCCEEDED((*out)->lpVtbl->GetSurfaceLevel(*out, 0, &s)) && s) {
                d3d9ClearNewTarget(s, w, h);
                s->lpVtbl->Release(s);
            }
        }
    } else {
        d3d9_tex_fail++;
        if (d3d9_tex_fail <= 16)
            DbgPrint("[D3D9] CreateTexture FAIL #%u %ux%u lv=%u use=0x%x fmt=0x%x pool=%u hr=0x%08x\n",
                     d3d9_tex_fail, w, h, levels, (unsigned)usage, (unsigned)fmt, (unsigned)pool, (unsigned)hr);
    }
    return hr;
}

static HRESULT WINAPI diagSetRenderTarget(Device *dev, DWORD idx, IDirect3DSurface9 *rt)
{
    HRESULT hr = TexDeviceSetRenderTarget(dev, idx, rt);
    if (SUCCEEDED(hr)) d3d9_rt_ok++;
    else {
        d3d9_rt_fail++;
        if (d3d9_rt_fail <= 8)
            DbgPrint("[D3D9] SetRenderTarget FAIL #%u idx=%u rt=%p hr=0x%08x\n",
                     d3d9_rt_fail, (unsigned)idx, (void *)rt, (unsigned)hr);
    }
    return hr;
}

static HRESULT WINAPI clear(Device *, DWORD count, const D3DRECT *rects, DWORD flags,
                            D3DCOLOR fill, float z, [[maybe_unused]] DWORD stencil)
{
    uint64_t tcl0 = d3d9_tsc();
    const union { float f; uint32_t u; } depth = {.f = z};
    d3d9_last_fill = fill;
#ifdef D3D9_ENGINE
    HRESULT hr = syncDepth();
    if (FAILED(hr)) { d3d9_clr_fail++; prof_cl_t += d3d9_tsc() - tcl0; prof_cl_n++; return hr; }
    hr = D3d9Clear(S, U(count), P(rects), U(flags), U(fill), U(depth.u));
    if (hr == D3D_OK) {
        hr = rendered(EngineClear(flags, fill, z, stencil));
        if (SUCCEEDED(hr)) d3d9_clr_ok++; else d3d9_clr_fail++;
        prof_cl_t += d3d9_tsc() - tcl0; prof_cl_n++;
        return hr;
    }
    while (hr == NeedFlush) {
        hr = D3d9ClearStep(S, U(count), P(rects), U(flags), U(fill), U(depth.u));
        if (hr != NeedFlush) break;
        hr = rendered(EngineDrawFixed(TRUE));
        D3d9RestorePass(S);
        if (SUCCEEDED(hr)) hr = NeedFlush;
    }
    if (SUCCEEDED(hr)) d3d9_clr_ok++; else d3d9_clr_fail++;
    prof_cl_t += d3d9_tsc() - tcl0; prof_cl_n++;
    return hr;
#else
    for (;;) {
        HRESULT hr = D3d9Clear(S, U(count), P(rects), U(flags), U(fill), U(depth.u));
        if (hr != NeedFlush) return hr;
        hr = submit(FALSE);
        if (FAILED(hr)) return hr;
    }
#endif
}

extern void ProgramBeginFrame(void);
extern void ProgramMarkBufferWrite(size_t idx);
extern void ProgramMarkBufferWriteRange(size_t idx, uint32_t offset, uint32_t size, uint64_t len, uint32_t flags);
extern uint32_t d3d9_get_evt_issues(void);
extern uint32_t d3d9_get_occ_issues(void);
static HRESULT WINAPI present(Device *, const RECT *src, const RECT *dst, HWND override, const RGNDATA *dirty)
{
    ProgramBeginFrame();
    if (d3d9_present_count < 5 || d3d9_present_count == 10 || (d3d9_present_count % 120) == 0)
        DbgPrint("[D3D9-STAT] pres=%u clr=%u/%u fill=0x%08x dp=%u/%u dip=%u/%u fixPx=%u dumPs=%u vs=%u/%u ps=%u/%u vb=%u/%u ib=%u/%u tex=%u/%u cube=%u/%u crt=%u/%u cds=%u/%u\n",
                 d3d9_present_count, d3d9_clr_ok, d3d9_clr_fail, d3d9_last_fill,
                 d3d9_dp_ok, d3d9_dp_fail, d3d9_dip_ok, d3d9_dip_fail, d3d9_fixed_px_draws, d3d9_dummy_ps_draws,
                 d3d9_get_vs_ok(), d3d9_get_vs_fail(), d3d9_get_ps_ok(), d3d9_get_ps_fail(),
                 d3d9_vb_ok, d3d9_vb_fail, d3d9_ib_ok, d3d9_ib_fail,
                 d3d9_tex_ok, d3d9_tex_fail, d3d9_ccube_ok, d3d9_ccube_fail,
                 d3d9_crt_ok, d3d9_crt_fail, d3d9_cds_ok, d3d9_cds_fail);
    d3d9_present_count++;
    if ((d3d9_present_count % 60) == 0) {
        uint64_t nowTsc = d3d9_tsc();
        uint32_t nowTick = GetTickCount();
        if (prof_frame_start && nowTick > prof_win_tick) {
            uint64_t totTsc = nowTsc - prof_frame_start;
            uint64_t winUs = (uint64_t)(nowTick - prof_win_tick) * 1000ULL;
            if (totTsc > 0 && winUs > 0) {
                uint64_t frUs = winUs / 60ULL;
                uint64_t dipUs = (prof_dip_t * winUs) / (totTsc * 60ULL);
                uint64_t progUs = (prof_prog_t * winUs) / (totTsc * 60ULL);
                uint64_t engUs = (prof_eng_t * winUs) / (totTsc * 60ULL);
                uint64_t sendUs = (prof_send_t * winUs) / (totTsc * 60ULL);
                uint64_t dpUs = (prof_dp_t * winUs) / (totTsc * 60ULL);
                uint64_t texUs = (prof_tex_t * winUs) / (totTsc * 60ULL);
                uint64_t presUs = (prof_pres_t * winUs) / (totTsc * 60ULL);
                uint64_t rsUs = (prof_rs_t * winUs) / (totTsc * 60ULL);
                uint64_t lkUs = (prof_lk_t * winUs) / (totTsc * 60ULL);
                uint64_t ssUs = (prof_ss_t * winUs) / (totTsc * 60ULL);
                uint64_t clUs = (prof_cl_t * winUs) / (totTsc * 60ULL);
                uint64_t engCpuUs = engUs > sendUs ? engUs - sendUs : 0;
                uint64_t sumUs = dipUs + dpUs + texUs + presUs + rsUs + lkUs + ssUs + clUs;
                uint64_t otherUs = frUs > sumUs ? frUs - sumUs : 0;
                DbgPrint("[D3D9-PROF] pres=%u fr=%llums | dip=%llums(%u,chk=%u) [prog=%llums engCpu=%llums send=%llums(%u)] dp=%llums(%u) tex=%llums(%u) rs=%llums(%u) lk=%llums(%u) ss=%llums(%u) cl=%llums(%u) pres=%llums | cryOther=%llums evt=%u occ=%u\n",
                         d3d9_present_count, (unsigned long long)(frUs/1000),
                         (unsigned long long)(dipUs/1000), prof_dip_n/60, prof_chunk_n/60,
                         (unsigned long long)(progUs/1000), (unsigned long long)(engCpuUs/1000),
                         (unsigned long long)(sendUs/1000), prof_send_n/60,
                         (unsigned long long)(dpUs/1000), prof_dp_n/60,
                         (unsigned long long)(texUs/1000), prof_tex_n/60,
                         (unsigned long long)(rsUs/1000), prof_rs_n/60,
                         (unsigned long long)(lkUs/1000), prof_lk_n/60,
                         (unsigned long long)(ssUs/1000), prof_ss_n/60,
                         (unsigned long long)(clUs/1000), prof_cl_n/60,
                         (unsigned long long)(presUs/1000), (unsigned long long)(otherUs/1000),
                         d3d9_get_evt_issues(), d3d9_get_occ_issues());
                extern void EngineProfDump(uint64_t totTsc, uint64_t winUs);
                extern void ProgProfDump(uint64_t totTsc, uint64_t winUs);
                EngineProfDump(totTsc, winUs);
                ProgProfDump(totTsc, winUs);
            }
        }
        prof_frame_start = nowTsc;
        prof_win_tick = nowTick;
        prof_dip_t = prof_prog_t = prof_eng_t = prof_send_t = prof_dp_t = prof_tex_t = prof_pres_t = prof_rs_t = prof_lk_t = prof_ss_t = prof_cl_t = 0;
        prof_dip_n = prof_dp_n = prof_send_n = prof_tex_n = prof_rs_n = prof_lk_n = prof_ss_n = prof_cl_n = prof_chunk_n = 0;
    }
    if (d3d9_tracing_frame) {
        d3d9_tracing_frame = FALSE;
        d3d9_trace_frame_done = 1;
        d3d9_dump_gamelog_once();
        DbgPrint("[D3D9] === END FRAME TRACE (%u draws, %u unique passes) ===\n", d3d9_trace_draws, d3d9_pass_count);
        for (uint32_t i = 0; i < d3d9_pass_count; ++i) {
            DbgPrint("[D3D9]   SUM #%u: draws=%u tris=%u vsB=%lld psB=%lld samp=0x%llx bl=%lld(%lld,%lld) z=%lld/%lld/%lld cw=0x%llx fog=%u\n",
                     i, d3d9_pass_seen[i].draws, d3d9_pass_seen[i].tris,
                     (long long)d3d9_pass_seen[i].vsB, (long long)d3d9_pass_seen[i].psB,
                     (unsigned long long)d3d9_pass_seen[i].samp,
                     (long long)d3d9_pass_seen[i].bl, (long long)d3d9_pass_seen[i].sb, (long long)d3d9_pass_seen[i].db,
                     (long long)d3d9_pass_seen[i].ze, (long long)d3d9_pass_seen[i].zw, (long long)d3d9_pass_seen[i].zf,
                     (unsigned long long)d3d9_pass_seen[i].cw, d3d9_pass_seen[i].fog);
        }
    } else if (0 && !d3d9_trace_frame_done && d3d9_present_count >= 470 && d3d9_dip_ok >= 400) {
        d3d9_tracing_frame = TRUE;
        d3d9_trace_draws = 0;
        d3d9_pass_count = 0;
        DbgPrint("[D3D9] === BEGIN FRAME TRACE (pres=%u dip=%u) ===\n", d3d9_present_count, d3d9_dip_ok);
    }
    const HRESULT hr = D3d9CheckPresent(S, P(src), P(dst), P(override), P(dirty));
    if (FAILED(hr)) return hr;
#ifdef D3D9_ENGINE
    uint64_t tpr0 = d3d9_tsc();
    HRESULT phr = rendered(EnginePresent());
    prof_pres_t += d3d9_tsc() - tpr0;
    return phr;
#else
    // A failed upload fails the Present, and loses the frame in the same way.
    if (hr == NeedFlush && FAILED(submit(FALSE))) return D3d9Submitted(S, FALSE, TRUE);
    return submit(TRUE);
#endif
}

static HRESULT WINAPI drawUP(Device *, D3DPRIMITIVETYPE type, UINT count, const void *data, UINT stride)
{
    HRESULT hr;
#ifdef D3D9_ENGINE
    if (!data) { d3d9_dup_fail++; return D3DERR_INVALIDCALL; }
    if (state.lost && state.inScene) { d3d9_dup_fail++; return D3DERR_DEVICELOST; }
    const UINT active = ProgramActive();
    if (active & ProgramVertex) {
        hr = drawProgram(active, type, 0, 0, 0, 0, count, FALSE, data, stride, NULL, D3DFMT_UNKNOWN);
        if (SUCCEEDED(hr)) d3d9_dup_ok++;
        else { d3d9_dup_fail++; if (d3d9_dup_fail <= 8) DbgPrint("[D3D9] DrawUP(prog) FAIL #%u type=%u cnt=%u hr=0x%08x\n", d3d9_dup_fail, type, count, (unsigned)hr); }
        return hr;
    }
    hr = active ? prepareFixedVertex() : prepareFixed();
    if (FAILED(hr)) { d3d9_dup_fail++; if (d3d9_dup_fail <= 8) DbgPrint("[D3D9] DrawUP(prep) FAIL #%u active=%u hr=0x%08x\n", d3d9_dup_fail, active, (unsigned)hr); return hr; }
#endif
    hr = finishDraw(D3d9DrawUP(S, U(type), U(count), P(data), U(stride)));
    if (SUCCEEDED(hr)) d3d9_dup_ok++;
    else { d3d9_dup_fail++; if (d3d9_dup_fail <= 8) DbgPrint("[D3D9] DrawUP(fix) FAIL #%u type=%u cnt=%u hr=0x%08x\n", d3d9_dup_fail, type, count, (unsigned)hr); }
    return hr;
}

static HRESULT WINAPI drawIndexedUP(Device *, D3DPRIMITIVETYPE type, UINT low, UINT vertices, UINT count,
                                    const void *indices, D3DFORMAT format, const void *data, UINT stride)
{
    HRESULT hr;
#ifdef D3D9_ENGINE
    if (!data || !indices) { d3d9_diup_fail++; return D3DERR_INVALIDCALL; }
    if (state.lost && state.inScene) { d3d9_diup_fail++; return D3DERR_DEVICELOST; }
    const UINT active = ProgramActive();
    if (active & ProgramVertex) {
        hr = drawProgram(active, type, 0, low, vertices, 0, count, TRUE, data, stride, indices, format);
        if (SUCCEEDED(hr)) d3d9_diup_ok++;
        else { d3d9_diup_fail++; if (d3d9_diup_fail <= 8) DbgPrint("[D3D9] DrawIdxUP(prog) FAIL #%u type=%u cnt=%u hr=0x%08x\n", d3d9_diup_fail, type, count, (unsigned)hr); }
        return hr;
    }
    hr = active ? prepareFixedVertex() : prepareFixed();
    if (FAILED(hr)) { d3d9_diup_fail++; if (d3d9_diup_fail <= 8) DbgPrint("[D3D9] DrawIdxUP(prep) FAIL #%u active=%u hr=0x%08x\n", d3d9_diup_fail, active, (unsigned)hr); return hr; }
#endif
    hr = finishDraw(D3d9DrawIndexedUP(S, U(type), U(low), U(vertices), U(count), P(indices), U(format),
                                      P(data), U(stride)));
    if (SUCCEEDED(hr)) d3d9_diup_ok++;
    else { d3d9_diup_fail++; if (d3d9_diup_fail <= 8) DbgPrint("[D3D9] DrawIdxUP(fix) FAIL #%u type=%u cnt=%u hr=0x%08x\n", d3d9_diup_fail, type, count, (unsigned)hr); }
    return hr;
}

static HRESULT WINAPI drawPrimitive(Device *, D3DPRIMITIVETYPE type, UINT start, UINT count)
{
    uint64_t td0 = d3d9_tsc();
    HRESULT hr;
#ifdef D3D9_ENGINE
    if (state.lost && state.inScene) { d3d9_dp_fail++; return D3DERR_DEVICELOST; }
    const UINT active = ProgramActive();
    if (active & ProgramVertex) {
        hr = drawProgram(active, type, 0, 0, 0, start, count, FALSE, NULL, 0, NULL, D3DFMT_UNKNOWN);
        prof_dp_t += d3d9_tsc() - td0; prof_dp_n++;
        if (SUCCEEDED(hr)) {
            d3d9_dp_ok++;
            if (d3d9_dp_ok <= 5) DbgPrint("[D3D9] DrawPrim(prog) OK #%u active=%u type=%u start=%u cnt=%u\n", d3d9_dp_ok, active, type, start, count);
        } else { d3d9_dp_fail++; if (d3d9_dp_fail <= 8) DbgPrint("[D3D9] DrawPrim(prog) FAIL #%u type=%u cnt=%u hr=0x%08x\n", d3d9_dp_fail, type, count, (unsigned)hr); }
        return hr;
    }
    hr = active ? prepareFixedVertex() : prepareFixed();
    if (FAILED(hr)) { d3d9_dp_fail++; if (d3d9_dp_fail <= 8) DbgPrint("[D3D9] DrawPrim(prep) FAIL #%u active=%u hr=0x%08x\n", d3d9_dp_fail, active, (unsigned)hr); return hr; }
#endif
    hr = finishDraw(D3d9DrawPrimitive(S, U(type), U(start), U(count)));
    prof_dp_t += d3d9_tsc() - td0; prof_dp_n++;
    if (SUCCEEDED(hr)) d3d9_dp_ok++;
    else { d3d9_dp_fail++; if (d3d9_dp_fail <= 8) DbgPrint("[D3D9] DrawPrim(fix) FAIL #%u type=%u cnt=%u hr=0x%08x\n", d3d9_dp_fail, type, count, (unsigned)hr); }
    return hr;
}

static HRESULT WINAPI drawIndexed(Device *, D3DPRIMITIVETYPE type, INT base, UINT low, UINT vertices,
                                  UINT start, UINT count)
{
    uint64_t td0 = d3d9_tsc();
    HRESULT hr;
#ifdef D3D9_ENGINE
    if (state.lost && state.inScene) { d3d9_dip_fail++; return D3DERR_DEVICELOST; }
    const UINT active = ProgramActive();
    if (active & ProgramVertex) {
        hr = drawProgram(active, type, base, low, vertices, start, count, TRUE, NULL, 0, NULL, D3DFMT_UNKNOWN);
        prof_dip_t += d3d9_tsc() - td0; prof_dip_n++;
        if (SUCCEEDED(hr)) {
            d3d9_dip_ok++;
            if (d3d9_dip_ok <= 8)
                DbgPrint("[D3D9] DrawIdx(prog) OK #%u active=%u type=%u vtx=%u cnt=%u\n", d3d9_dip_ok, active, type, vertices, count);
        }
        else { d3d9_dip_fail++; if (d3d9_dip_fail <= 8) DbgPrint("[D3D9] DrawIdx(prog) FAIL #%u type=%u cnt=%u hr=0x%08x\n", d3d9_dip_fail, type, count, (unsigned)hr); }
        return hr;
    }
    hr = active ? prepareFixedVertex() : prepareFixed();
    if (FAILED(hr)) { d3d9_dip_fail++; if (d3d9_dip_fail <= 8) DbgPrint("[D3D9] DrawIdx(prep) FAIL #%u active=%u hr=0x%08x\n", d3d9_dip_fail, active, (unsigned)hr); return hr; }
#endif
    hr = finishDraw(D3d9DrawIndexed(S, U(type), I(base), U(low), U(vertices), U(start), U(count)));
    prof_dip_t += d3d9_tsc() - td0; prof_dip_n++;
    if (SUCCEEDED(hr)) d3d9_dip_ok++;
    else { d3d9_dip_fail++; if (d3d9_dip_fail <= 8) DbgPrint("[D3D9] DrawIdx(fix) FAIL #%u type=%u cnt=%u hr=0x%08x\n", d3d9_dip_fail, type, count, (unsigned)hr); }
    return hr;
}

// --- IDirect3D9 ---------------------------------------------------------------

IDirect3D9 *WINAPI Direct3DCreate9(UINT version)
{
    return (IDirect3D9 *)(uintptr_t)D3d9CreateFactory(S, U(version));
}

#define UNKNOWN(prefix, type, kind) \
    static HRESULT WINAPI prefix##Query(type *self, REFIID iid, void **out) \
    { return D3d9Query(S, P(self), kind, P(iid), P(out)); } \
    static ULONG WINAPI prefix##AddRef(type *self) { return (ULONG)D3d9AddRef(S, P(self), kind); } \
    static ULONG WINAPI prefix##Release(type *self) \
    { \
        const ULONG refs = (ULONG)D3d9Release(S, P(self), kind); \
        retire(); \
        return refs; \
    }
UNKNOWN(factory, Factory, KindFactory)
UNKNOWN(device, Device, KindDevice)
UNKNOWN(vertex, VertexBuffer, KindVertex)
UNKNOWN(index, IndexBuffer, KindIndex)

static uint32_t d3d9_ct_logs = 0;
static HRESULT WINAPI checkType(Factory *, UINT adapter, D3DDEVTYPE type, D3DFORMAT display,
                                D3DFORMAT buffer, BOOL windowed)
{
    HRESULT hr = D3d9CheckType(S, U(adapter), U(type), U(display), U(buffer), U(windowed));
    if (d3d9_ct_logs < 12) {
        d3d9_ct_logs++;
        DbgPrint("[D3D9] CheckDeviceType ad=%u type=%u disp=%u buf=%u win=%d -> 0x%08x\n",
                 adapter, (unsigned)type, (unsigned)display, (unsigned)buffer, (int)windowed, (unsigned)hr);
    }
    return hr;
}

static HRESULT WINAPI checkFormat(Factory *, UINT adapter, D3DDEVTYPE type, D3DFORMAT display,
                                  DWORD usage, D3DRESOURCETYPE resource, D3DFORMAT format)
{
    const HRESULT hr = D3d9CheckFormat(S, U(adapter), U(type), U(display), U(usage), U(resource), U(format));
    HRESULT out = hr;
#ifdef D3D9_ENGINE
    // That covers the swap chain. textures.c knows the rest, for the same adapter.
    if (FAILED(out) && SUCCEEDED(D3d9CheckType(S, U(adapter), U(type), U(display), U(display), TRUE))) {
        D3DRESOURCETYPE qres = (resource == D3DRTYPE_CUBETEXTURE) ? D3DRTYPE_TEXTURE : resource;
        DWORD quse = usage & ~(DWORD)D3DUSAGE_AUTOGENMIPMAP;
        if (TexFormat(qres, format, quse)) out = D3D_OK;
        else if (resource == D3DRTYPE_SURFACE && format == D3DFMT_A16B16G16R16F &&
                 (usage & ~(DWORD)(D3DUSAGE_RENDERTARGET | D3DUSAGE_QUERY_POSTPIXELSHADER_BLENDING)) == 0)
            out = D3D_OK;
    }
#endif
    static struct { uint32_t res, use, fmt; } seen[128];
    static uint32_t nseen = 0;
    uint32_t i;
    for (i = 0; i < nseen; i++)
        if (seen[i].res == (uint32_t)resource && seen[i].use == (uint32_t)usage && seen[i].fmt == (uint32_t)format)
            break;
    if (i == nseen && nseen < 128) {
        seen[nseen].res = (uint32_t)resource;
        seen[nseen].use = (uint32_t)usage;
        seen[nseen].fmt = (uint32_t)format;
        nseen++;
        DbgPrint("[D3D9] CheckFmt #%u res=%u use=0x%x fmt=0x%x -> 0x%08x\n",
                 nseen, (unsigned)resource, (unsigned)usage, (unsigned)format, (unsigned)out);
    }
    return out;
}

static HRESULT WINAPI checkSamples(Factory *, UINT adapter, D3DDEVTYPE type, D3DFORMAT format,
                                   BOOL windowed, D3DMULTISAMPLE_TYPE samples, DWORD *levels)
{
    return D3d9CheckSamples(S, U(adapter), U(type), U(format), U(windowed), U(samples), P(levels));
}

static HRESULT WINAPI checkDepth(Factory *, UINT adapter, D3DDEVTYPE type,
                                 D3DFORMAT display, D3DFORMAT buffer, D3DFORMAT z)
{
    return D3d9CheckDepth(S, U(adapter), U(type), U(display), U(buffer), U(z));
}

static HRESULT WINAPI getCaps(Factory *, UINT adapter, D3DDEVTYPE type, D3DCAPS9 *out)
{
    return D3d9GetCaps(S, U(adapter), U(type), P(out), sizeof *out);
}

static UINT WINAPI adapterCount(Factory *) { return 1; }
static HRESULT WINAPI registerSoftware(Factory *, void *) { return D3DERR_NOTAVAILABLE; }

#ifdef D3D9_ENGINE
// A back buffer without a size takes that of the client area.
static void measure(HWND window)
{
    RECT client = {0, 0, 0, 0};
    if (!window || !GetClientRect(window, &client)) client.right = client.bottom = 0;
    state.clientWidth = client.right;
    state.clientHeight = client.bottom;
}

// Create the back buffer that D3d9.fs has accepted. Until this succeeds, only
// another Reset is possible.
static HRESULT startTargets(const D3DPRESENT_PARAMETERS *pp)
{
    const UINT width = pp->BackBufferWidth, height = pp->BackBufferHeight;
    const D3DFORMAT depth = pp->EnableAutoDepthStencil ? pp->AutoDepthStencilFormat : D3DFMT_UNKNOWN;
    ProgramReset();
    HRESULT hr = TexReset(&device, width, height, pp->BackBufferFormat, depth);
    if (SUCCEEDED(hr)) hr = EngineReset(width, height, depth);
    // D3d9.fs has cleared this, so it is set if destroying the old textures failed.
    if (SUCCEEDED(hr) && state.lost) hr = D3DERR_DEVICELOST;
    state.lost = FAILED(hr);
    return hr;
}

static HRESULT WINAPI createDevice(Factory *, UINT adapter, D3DDEVTYPE type, HWND focus,
                                   DWORD flags, D3DPRESENT_PARAMETERS *pp, Device **out)
{
    const HWND window = pp && pp->hDeviceWindow ? pp->hDeviceWindow : focus;
    measure(window);
    d3d9_log_hex("[D3D9] CreateDevice flags=", flags);
    if (pp) {
        d3d9_log_hex("[D3D9]   BackBufferWidth=", pp->BackBufferWidth);
        d3d9_log_hex("[D3D9]   BackBufferHeight=", pp->BackBufferHeight);
        d3d9_log_hex("[D3D9]   BackBufferFormat=", pp->BackBufferFormat);
        d3d9_log_hex("[D3D9]   BackBufferCount=", pp->BackBufferCount);
        d3d9_log_hex("[D3D9]   SwapEffect=", pp->SwapEffect);
        d3d9_log_hex("[D3D9]   Windowed=", pp->Windowed);
        d3d9_log_hex("[D3D9]   AutoDepthFmt=", pp->EnableAutoDepthStencil ? pp->AutoDepthStencilFormat : 0);
        d3d9_log_hex("[D3D9]   Flags=", pp->Flags);
        d3d9_log_hex("[D3D9]   Interval=", pp->PresentationInterval);
    }
    HRESULT hr = D3d9CreateDevice(S, U(adapter), U(type), P(window), IsWindow(window), U(flags), P(pp), P(out));
    d3d9_log_hex("[D3D9]   D3d9CreateDevice hr=", (uint32_t)hr);
    if (FAILED(hr)) return hr;
    live = TRUE;
    submitWindow = window;
    state.focus = focus;
    arenaIsDma = FALSE;
    // Direct zero-copy path: back vertex/index buffer arena directly with GPU-mapped DMA staging memory
    // so IDirect3DVertexBuffer9::Lock and IDirect3DIndexBuffer9::Lock return GPU-visible pointers!
    state.arena = (BYTE *)rbtGpuDirectDmaAlloc(g_rbtDirectGpu, ArenaBytes, 4096);
    if (state.arena) {
        arenaIsDma = TRUE;
    } else {
        /* Place the D3D9 VB/IB arena in high sparse (0x8100000000+) to keep
         * sub-4 GiB LOW_SPARSE free for CrySystem's 32-bit-pointer node_alloc. */
        state.arena = VirtualAlloc((LPVOID)0x8100000000ULL, ArenaBytes, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
        if (!state.arena) state.arena = VirtualAlloc(NULL, ArenaBytes, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    }
    state.arenaBytes = state.arena ? ArenaBytes : 0;
    hr = state.arena ? startTargets(pp) : E_OUTOFMEMORY;
    d3d9_log_hex("[D3D9]   startTargets hr=", (uint32_t)hr);
    if (FAILED(hr)) {
        *out = NULL;
        deviceRelease(&device);
    } else {
        d3d9_log_str("[D3D9] CreateDevice SUCCEEDED!\n");
    }
    return hr;
}

static HRESULT WINAPI reset(Device *, D3DPRESENT_PARAMETERS *pp)
{
    // Finish the old frame first. If its draws turn out to have failed, this Reset reports that
    // the device is lost, and the next one recovers. A device already lost has nothing to add.
    const BOOL wasLost = state.lost != 0;
    const HRESULT drained = D3d9Drain();
    if (FAILED(drained) && !wasLost) {
        state.inScene = FALSE;
        return drained;
    }
    measure(state.window);
    const HRESULT hr = D3d9Reset(S, P(pp));
    if (SUCCEEDED(hr)) {
        // Finished state blocks hold no resources, so they survive.
        discardRecording();
        return startTargets(pp);
    }
    // Even a refused Reset loses the device, and ends any scene, until one succeeds.
    state.lost = TRUE;
    state.inScene = FALSE;
    return hr;
}

// What is not known, such as the PCI identity, is zero.
static const D3DADAPTER_IDENTIFIER9 adapterIdentity = {
    .Driver = "d3d9.dll", .Description = "RBT Direct3D 9", .DeviceName = "\\\\.\\DISPLAY1"
};

static HRESULT WINAPI identifier(Factory *, UINT adapter, DWORD flags, D3DADAPTER_IDENTIFIER9 *out)
{
    if (adapter || (flags & ~(DWORD)D3DENUM_WHQL_LEVEL)) return D3DERR_INVALIDCALL;
    return D3d9CopyOut(P(out), P(&adapterIdentity), sizeof adapterIdentity);
}

// Only the current mode: there is no full screen. Refresh rate 0 is the default one.
static HRESULT WINAPI displayMode(Factory *, UINT adapter, D3DDISPLAYMODE *out)
{
    if (adapter || !out) return D3DERR_INVALIDCALL;
    const int width = GetSystemMetrics(SM_CXSCREEN), height = GetSystemMetrics(SM_CYSCREEN);
    if (width <= 0 || height <= 0) return D3DERR_NOTAVAILABLE;
    out->Width = (UINT)width;
    out->Height = (UINT)height;
    out->RefreshRate = 0;
    out->Format = D3DFMT_X8R8G8B8;
    return D3D_OK;
}

static UINT WINAPI modeCount(Factory *, UINT adapter, D3DFORMAT format)
{
    return adapter == 0 && format == D3DFMT_X8R8G8B8;
}

static HRESULT WINAPI enumModes(Factory *self, UINT adapter, D3DFORMAT format, UINT mode, D3DDISPLAYMODE *out)
{
    return mode < modeCount(self, adapter, format) ? displayMode(self, adapter, out) : D3DERR_INVALIDCALL;
}

static HMONITOR WINAPI monitor(Factory *, UINT adapter)
{
    return adapter ? NULL : MonitorFromPoint((POINT){0, 0}, MONITOR_DEFAULTTOPRIMARY);
}

// Presenting ignores alpha.
static HRESULT WINAPI conversion(Factory *, UINT adapter, D3DDEVTYPE type, D3DFORMAT from, D3DFORMAT to)
{
    if (adapter) return D3DERR_INVALIDCALL;
    return type == D3DDEVTYPE_HAL && to == D3DFMT_X8R8G8B8 && (from == to || from == D3DFMT_A8R8G8B8)
        ? D3D_OK : D3DERR_NOTAVAILABLE;
}
#else
static HRESULT WINAPI createDevice(Factory *, UINT adapter, D3DDEVTYPE type, HWND focus,
                                   DWORD flags, D3DPRESENT_PARAMETERS *pp, Device **out)
{
    return D3d9CreateDevice(S, U(adapter), U(type), P(focus), IsWindow(focus), U(flags), P(pp), P(out));
}

static HRESULT WINAPI reset(Device *, D3DPRESENT_PARAMETERS *pp) { return D3d9Reset(S, P(pp)); }
static UINT WINAPI modeCount(Factory *, UINT, D3DFORMAT) { return 0; }
static HMONITOR WINAPI monitor(Factory *, UINT) { return NULL; }
static HRESULT WINAPI identifier(Factory *, UINT, DWORD, D3DADAPTER_IDENTIFIER9 *) { return D3DERR_NOTAVAILABLE; }
static HRESULT WINAPI enumModes(Factory *, UINT, D3DFORMAT, UINT, D3DDISPLAYMODE *) { return D3DERR_INVALIDCALL; }
static HRESULT WINAPI displayMode(Factory *, UINT, D3DDISPLAYMODE *) { return D3DERR_NOTAVAILABLE; }
static HRESULT WINAPI conversion(Factory *, UINT, D3DDEVTYPE, D3DFORMAT, D3DFORMAT) { return D3DERR_NOTAVAILABLE; }
#endif

static const IDirect3D9Vtbl factoryMethods = {
    .QueryInterface = factoryQuery, .AddRef = factoryAddRef, .Release = factoryRelease,
    .RegisterSoftwareDevice = registerSoftware, .GetAdapterCount = adapterCount,
    .GetAdapterIdentifier = identifier, .GetAdapterModeCount = modeCount,
    .EnumAdapterModes = enumModes, .GetAdapterDisplayMode = displayMode,
    .CheckDeviceType = checkType, .CheckDeviceFormat = checkFormat,
    .CheckDeviceMultiSampleType = checkSamples, .CheckDepthStencilMatch = checkDepth,
    .CheckDeviceFormatConversion = conversion, .GetDeviceCaps = getCaps,
    .GetAdapterMonitor = monitor, .CreateDevice = createDevice,
};

// --- vertex and index buffers ---------------------------------------------------

// Buffers have no private data. Priorities apply to managed video memory, of
// which there is none, so SetPriority reports the previous priority of zero.
#ifdef D3D9_ENGINE
static HRESULT d3d9LockWithDma(void *self, UINT offset, UINT size, void **out, DWORD flags)
{
    uint64_t t0 = d3d9_tsc();
    const HRESULT hr = D3d9Lock(S, P(self), U(offset), U(size), P(out), U(flags));
    if (SUCCEEDED(hr)) {
        const struct Buffer *b = (const struct Buffer *)self;
        const size_t idx = (size_t)(b - buffers);
        if (idx < MaxBuffers) {
            if (!(flags & 0x10U)) {
                ProgramMarkBufferWriteRange(idx, offset, size, (uint64_t)b->length, flags);
            }
            if (arenaIsDma) {
                bufferDma[idx].lockOffset = offset;
                bufferDma[idx].lockBytes = size ? size : (UINT)(b->length - offset);
                bufferDma[idx].lockFlags = flags;
            }
        }
    }
    prof_lk_t += d3d9_tsc() - t0;
    prof_lk_n++;
    return hr;
}

static HRESULT d3d9UnlockWithDma(void *self)
{
    uint64_t t0 = d3d9_tsc();
    const HRESULT hr = D3d9Unlock(P(self));
    if (SUCCEEDED(hr) && arenaIsDma) {
        const struct Buffer *b = (const struct Buffer *)self;
        const size_t idx = (size_t)(b - buffers);
        struct RbtDirectGpuDesc *desc = rbtGpuDirectValid(g_rbtDirectGpu);
        if (desc && idx < MaxBuffers && !(bufferDma[idx].lockFlags & D3DLOCK_READONLY) && bufferDma[idx].lockBytes) {
            if (!bufferDma[idx].gpuHandle) bufferDma[idx].gpuHandle = D3d9NextHandle();
            const BYTE *ptr = state.arena + b->offset + bufferDma[idx].lockOffset;
            const uint64_t gpuVa = rbtGpuDirectDmaGpuVa(desc, ptr);
            if (gpuVa) {
                rbtGpuDirectEmitDmaBuf(desc, bufferDma[idx].gpuHandle, gpuVa,
                                       (uint64_t)bufferDma[idx].lockOffset,
                                       (uint64_t)bufferDma[idx].lockBytes);
            }
        }
    }
    prof_lk_t += d3d9_tsc() - t0;
    return hr;
}
#define BUFFER_LOCK_CALL(self, offset, size, out, flags) d3d9LockWithDma(self, offset, size, out, flags)
#define BUFFER_UNLOCK_CALL(self) d3d9UnlockWithDma(self)
#else
#define BUFFER_LOCK_CALL(self, offset, size, out, flags) D3d9Lock(S, P(self), U(offset), U(size), P(out), U(flags))
#define BUFFER_UNLOCK_CALL(self) D3d9Unlock(P(self))
#endif

#define BUFFER(prefix, type, descType) \
    static HRESULT WINAPI prefix##Device(type *, Device **out) \
    { return D3d9GetParent(S, KindDevice, P(out)); } \
    static HRESULT WINAPI prefix##SetData(type *, REFGUID, const void *, DWORD, DWORD) { return D3DERR_NOTAVAILABLE; } \
    static HRESULT WINAPI prefix##GetData(type *, REFGUID, void *, DWORD *) { return D3DERR_NOTFOUND; } \
    static HRESULT WINAPI prefix##FreeData(type *, REFGUID) { return D3DERR_NOTFOUND; } \
    static DWORD WINAPI prefix##SetPriority(type *, DWORD) { return 0; } \
    static DWORD WINAPI prefix##GetPriority(type *) { return 0; } \
    static void WINAPI prefix##PreLoad(type *) {} \
    static HRESULT WINAPI prefix##Lock(type *self, UINT offset, UINT size, void **out, DWORD flags) \
    { return BUFFER_LOCK_CALL(self, offset, size, out, flags); } \
    static HRESULT WINAPI prefix##Unlock(type *self) { return BUFFER_UNLOCK_CALL(self); } \
    static HRESULT WINAPI prefix##Desc(type *self, descType *out) { return D3d9BufferDesc(P(self), P(out)); }
#define BUFFER_SLOTS(prefix) \
    .QueryInterface = prefix##Query, .AddRef = prefix##AddRef, .Release = prefix##Release, \
    .GetDevice = prefix##Device, .SetPrivateData = prefix##SetData, .GetPrivateData = prefix##GetData, \
    .FreePrivateData = prefix##FreeData, .SetPriority = prefix##SetPriority, .GetPriority = prefix##GetPriority, \
    .PreLoad = prefix##PreLoad, .Lock = prefix##Lock, .Unlock = prefix##Unlock, .GetDesc = prefix##Desc

BUFFER(vertex, VertexBuffer, D3DVERTEXBUFFER_DESC)
BUFFER(index, IndexBuffer, D3DINDEXBUFFER_DESC)
static D3DRESOURCETYPE WINAPI vertexType(VertexBuffer *) { return D3DRTYPE_VERTEXBUFFER; }
static D3DRESOURCETYPE WINAPI indexType(IndexBuffer *) { return D3DRTYPE_INDEXBUFFER; }
static const IDirect3DVertexBuffer9Vtbl vertexMethods = {BUFFER_SLOTS(vertex), .GetType = vertexType};
static const IDirect3DIndexBuffer9Vtbl indexMethods = {BUFFER_SLOTS(index), .GetType = indexType};

// --- IDirect3DDevice9 -------------------------------------------------------------

static HRESULT WINAPI createVertexBuffer(Device *, UINT length, DWORD usage, DWORD fvf, D3DPOOL pool,
                                         VertexBuffer **out, HANDLE *shared)
{
    DWORD effUsage = usage & ~(DWORD)0x1c0u; /* strip POINTS/RTPATCHES/NPATCHES */
    HRESULT hr = D3d9CreateBuffer(S, KindVertex, U(length), U(effUsage), U(fvf), U(pool), P(out), P(shared));
    if (SUCCEEDED(hr)) d3d9_vb_ok++;
    else {
        d3d9_vb_fail++;
        if (d3d9_vb_fail <= 20)
            DbgPrint("[D3D9] CreateVB FAIL #%u len=%u use=0x%x fvf=0x%x pool=%u hr=0x%08x (ok=%u)\n",
                     d3d9_vb_fail, length, (unsigned)usage, (unsigned)fvf, (unsigned)pool, (unsigned)hr, d3d9_vb_ok);
    }
    return hr;
}

static HRESULT WINAPI createIndexBuffer(Device *, UINT length, DWORD usage, D3DFORMAT format, D3DPOOL pool,
                                        IndexBuffer **out, HANDLE *shared)
{
    DWORD effUsage = usage & ~(DWORD)0x1c0u;
    HRESULT hr = D3d9CreateBuffer(S, KindIndex, U(length), U(effUsage), U(format), U(pool), P(out), P(shared));
    if (SUCCEEDED(hr)) d3d9_ib_ok++;
    else {
        d3d9_ib_fail++;
        if (d3d9_ib_fail <= 20)
            DbgPrint("[D3D9] CreateIB FAIL #%u len=%u use=0x%x fmt=0x%x pool=%u hr=0x%08x (ok=%u)\n",
                     d3d9_ib_fail, length, (unsigned)usage, (unsigned)format, (unsigned)pool, (unsigned)hr, d3d9_ib_ok);
    }
    return hr;
}

static HRESULT WINAPI setIndices(Device *, IndexBuffer *buffer)
{
    extern uint64_t prof_st_t; extern uint32_t prof_st_n;
    uint64_t t0 = d3d9_tsc();
    NOT_RECORDED();
    HRESULT hr = D3d9SetIndices(S, P(buffer));
    prof_st_t += d3d9_tsc() - t0; prof_st_n++;
    return hr;
}

static HRESULT WINAPI getIndices(Device *, IndexBuffer **out) { return D3d9GetIndices(S, P(out)); }

static HRESULT WINAPI setTransform(Device *, D3DTRANSFORMSTATETYPE key, const D3DMATRIX *matrix)
{
    RECORD(D3d9RecordTransform(S, U(key), P(matrix)));
    return D3d9SetTransform(S, U(key), P(matrix));
}

static HRESULT WINAPI getTransform(Device *, D3DTRANSFORMSTATETYPE key, D3DMATRIX *out)
{
    return D3d9GetTransform(S, U(key), P(out));
}

static HRESULT WINAPI multiplyTransform(Device *, D3DTRANSFORMSTATETYPE key, const D3DMATRIX *matrix)
{
    NOT_RECORDED(); // The product would depend on the matrix at the time of Apply.
    return D3d9MultiplyTransform(S, U(key), P(matrix));
}

static HRESULT WINAPI setViewport(Device *, const D3DVIEWPORT9 *viewport)
{
    RECORD(D3d9RecordViewport(S, P(viewport)));
    return D3d9SetViewport(S, P(viewport));
}

static HRESULT WINAPI getViewport(Device *, D3DVIEWPORT9 *out)
{
    return D3d9GetViewport(S, P(out));
}

static HRESULT WINAPI setFVF(Device *, DWORD value)
{
    RECORD(D3d9RecordFVF(S, U(value)));
    const HRESULT hr = D3d9SetFVF(S, U(value));
#ifdef D3D9_ENGINE
    if (SUCCEEDED(hr)) ProgramClearDecl();
#endif
    return hr;
}

static HRESULT WINAPI getFVF(Device *, DWORD *out) { return D3d9GetFVF(S, P(out)); }

static HRESULT WINAPI setState(Device *, D3DRENDERSTATETYPE key, DWORD value)
{
    uint64_t t0 = d3d9_tsc();
    RECORD(D3d9RecordRenderState(S, U(key), U(value)));
    HRESULT hr = D3d9SetRenderState(S, U(key), U(value));
    prof_rs_t += d3d9_tsc() - t0; prof_rs_n++;
    return hr;
}

static HRESULT WINAPI getState(Device *, D3DRENDERSTATETYPE key, DWORD *out)
{
    return D3d9GetRenderState(S, U(key), P(out));
}

#ifdef D3D9_ENGINE
// Only the engine knows which values are valid, so set the state and restore it at once.
static HRESULT recordStage(DWORD stage, DWORD type, DWORD value)
{
    DWORD current = 0;
    HRESULT hr = EngineGetStage(stage, type, &current);
    if (SUCCEEDED(hr)) hr = EngineSetStage(stage, type, value);
    if (FAILED(hr)) return hr;
    D3d9RecordCell(S, stageCell(stage, type), U(value));
    return EngineSetStage(stage, type, current);
}

static HRESULT WINAPI setStageState(Device *, DWORD stage, D3DTEXTURESTAGESTATETYPE type, DWORD value)
{
    uint64_t t0 = d3d9_tsc();
    RECORD(recordStage(stage, (DWORD)type, value));
    HRESULT hr = EngineSetStage(stage, (DWORD)type, value);
    prof_ss_t += d3d9_tsc() - t0; prof_ss_n++;
    return hr;
}

static HRESULT WINAPI getStageState(Device *, DWORD stage, D3DTEXTURESTAGESTATETYPE type, DWORD *out)
{
    return D3d9Pure() ? D3DERR_INVALIDCALL : EngineGetStage(stage, (DWORD)type, out);
}

// textures.c hands valid values to D3d9RecordSampler.
static HRESULT WINAPI setSamplerState(Device *self, DWORD stage, D3DSAMPLERSTATETYPE type, DWORD value)
{
    uint64_t t0 = d3d9_tsc();
    RECORD(TexDeviceSetSamplerState(self, stage, type, value));
    HRESULT hr = TexDeviceSetSamplerState(self, stage, type, value);
    prof_ss_t += d3d9_tsc() - t0; prof_ss_n++;
    return hr;
}

static HRESULT WINAPI setTexture(Device *self, DWORD stage, IDirect3DBaseTexture9 *texture)
{
    NOT_RECORDED();
    uint64_t t0 = d3d9_tsc();
    HRESULT hr = TexDeviceSetTexture(self, stage, texture);
    prof_tex_t += d3d9_tsc() - t0; prof_tex_n++;
    return hr;
}

static HRESULT WINAPI setScissorRect(Device *, const RECT *rect)
{
    RECORD(D3d9RecordScissor(S, P(rect)));
    return D3d9SetScissor(S, P(rect));
}

static HRESULT WINAPI getScissorRect(Device *, RECT *out) { return D3d9GetScissor(S, P(out)); }

// Stream 0 can hold indexed data and a number of instances, the other streams instance data and
// a divisor. 1 restores the default of any one stream.
static HRESULT checkFrequency(UINT stream, UINT frequency)
{
    const UINT indexed = (UINT)D3DSTREAMSOURCE_INDEXEDDATA, instanced = (UINT)D3DSTREAMSOURCE_INSTANCEDATA;
    const UINT flags = frequency & (indexed | instanced), count = frequency & ~(indexed | instanced);
    if (stream >= StreamCount || !count) return D3DERR_INVALIDCALL;
    // Without a flag, larger values need software vertex processing, which the engine lacks.
    if (!flags) return count == 1 ? D3D_OK : D3DERR_NOTAVAILABLE;
    return flags == (stream ? instanced : indexed) ? D3D_OK : D3DERR_INVALIDCALL;
}

static HRESULT recordFrequency(UINT stream, UINT frequency)
{
    const HRESULT hr = checkFrequency(stream, frequency);
    if (FAILED(hr)) return hr;
    state.recording->frequencies[stream] = frequency;
    state.recording->frequencyMarks[stream] = 1;
    return D3D_OK;
}

static HRESULT WINAPI setStreamFrequency(Device *, UINT stream, UINT frequency)
{
    RECORD(recordFrequency(stream, frequency));
    const HRESULT hr = checkFrequency(stream, frequency);
    if (SUCCEEDED(hr)) ProgramSetFrequency(stream, frequency);
    return hr;
}

static HRESULT WINAPI getStreamFrequency(Device *, UINT stream, UINT *out)
{
    if (D3d9Pure() || stream >= StreamCount || !out) return D3DERR_INVALIDCALL;
    *out = ProgramFrequency(stream);
    return D3D_OK;
}

// --- IDirect3DStateBlock9 ---------------------------------------------------------

typedef IDirect3DStateBlock9 StateBlock;

// Each block holds one device reference until its last release.
static HRESULT WINAPI blockQuery(StateBlock *self, REFIID iid, void **out)
{
    return D3d9Query(S, P(self), KindBlock, P(iid), P(out));
}

static ULONG WINAPI blockAddRef(StateBlock *self) { return (ULONG)D3d9AddRef(S, P(self), KindBlock); }

static ULONG WINAPI blockRelease(StateBlock *self)
{
    const ULONG refs = (ULONG)D3d9Release(S, P(self), KindBlock);
    if (!refs) {
        VirtualFree(self, 0, MEM_RELEASE);
        D3d9DeviceRef(FALSE);
    }
    return refs;
}

static HRESULT WINAPI blockDevice(StateBlock *, Device **out) { return D3d9GetParent(S, KindDevice, P(out)); }

// Move the block's texture stage and sampler states and stream frequencies to their owners, or
// from them.
static HRESULT exchange(struct StateBlock *block, BOOL capture)
{
    HRESULT hr = D3D_OK;
    for (DWORD stage = 0; stage < StageCount; ++stage)
        for (DWORD type = 0; type < StageStates && SUCCEEDED(hr); ++type) {
            const int64_t cell = stageCell(stage, type);
            if (!block->marks[cell]) continue;
            hr = capture ? EngineGetStage(stage, type, &block->values[cell])
                         : EngineSetStage(stage, type, block->values[cell]);
        }
    for (UINT stage = 0; stage < TexStages; ++stage)
        for (DWORD type = 0; type < SamplerStates && SUCCEEDED(hr); ++type) {
            const struct SamplerCell cell = samplerCell(block, stage, type);
            const D3DSAMPLERSTATETYPE key = (D3DSAMPLERSTATETYPE)type;
            if (!*cell.mark) continue;
            hr = capture ? TexReadSampler(TexPublicStage(stage), key, cell.value)
                         : TexDeviceSetSamplerState(&device, TexPublicStage(stage), key, *cell.value);
        }
    for (UINT stream = 0; stream < StreamCount && SUCCEEDED(hr); ++stream) {
        if (!block->frequencyMarks[stream]) continue;
        // Recording has checked the value.
        if (capture) block->frequencies[stream] = ProgramFrequency(stream);
        else ProgramSetFrequency(stream, block->frequencies[stream]);
    }
    return hr;
}

static HRESULT WINAPI blockCapture(StateBlock *self)
{
    struct StateBlock *block = (struct StateBlock *)self;
    if (block->marks[CellFvf] && !state.fvf) {
        // A vertex declaration has replaced the FVF, and blocks cannot hold one.
        IDirect3DVertexDeclaration9 *declaration = NULL;
        const HRESULT hr = ProgramGetVertexDeclaration(&device, &declaration);
        if (FAILED(hr)) return hr;
        if (declaration) {
            declaration->lpVtbl->Release(declaration);
            return D3DERR_NOTAVAILABLE;
        }
    }
    const HRESULT hr = D3d9CaptureBlock(S, P(block));
    return SUCCEEDED(hr) ? exchange(block, TRUE) : hr;
}

static HRESULT WINAPI blockApply(StateBlock *self)
{
    struct StateBlock *block = (struct StateBlock *)self;
    const HRESULT hr = D3d9ApplyBlock(S, P(block));
    if (FAILED(hr)) return hr;
    if (block->marks[CellFvf]) ProgramClearDecl();
    return exchange(block, FALSE);
}

static const IDirect3DStateBlock9Vtbl blockMethods = {
    .QueryInterface = blockQuery, .AddRef = blockAddRef, .Release = blockRelease,
    .GetDevice = blockDevice, .Capture = blockCapture, .Apply = blockApply
};

static HRESULT WINAPI beginStateBlock(Device *)
{
    if (state.recording) return D3DERR_INVALIDCALL;
    state.recordFailed = FALSE;
    state.recording = VirtualAlloc(NULL, sizeof *state.recording, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    return state.recording ? D3D_OK : E_OUTOFMEMORY;
}

static HRESULT WINAPI endStateBlock(Device *, StateBlock **out)
{
    if (!out) return D3DERR_INVALIDCALL;
    *out = NULL;
    if (!state.recording) return D3DERR_INVALIDCALL;
    if (state.recordFailed) {
        discardRecording();
        return D3DERR_NOTAVAILABLE;
    }
    struct StateBlock *block = state.recording;
    state.recording = NULL;
    block->vtable = &blockMethods;
    block->refs = 1;
    D3d9DeviceRef(TRUE);
    *out = (StateBlock *)block;
    return D3D_OK;
}
#else
static HRESULT WINAPI setStream(Device *, UINT stream, VertexBuffer *buffer, UINT offset, UINT stride)
{
    return D3d9SetStream(S, U(stream), P(buffer), U(offset), U(stride));
}

static HRESULT WINAPI getStream(Device *, UINT stream, VertexBuffer **out, UINT *offset, UINT *stride)
{
    return D3d9GetStream(S, U(stream), P(out), P(offset), P(stride));
}

static HRESULT WINAPI setTexture(Device *, DWORD stage, IDirect3DBaseTexture9 *texture)
{
    return D3d9BindNothing(U(stage), P(texture));
}

static HRESULT WINAPI getTexture(Device *, DWORD stage, IDirect3DBaseTexture9 **out)
{
    return D3d9GetNothing(U(stage), P(out));
}

static HRESULT WINAPI setVertexShader(Device *, IDirect3DVertexShader9 *shader) { return D3d9BindNothing(0, P(shader)); }
static HRESULT WINAPI getVertexShader(Device *, IDirect3DVertexShader9 **out) { return D3d9GetNothing(0, P(out)); }
static HRESULT WINAPI setPixelShader(Device *, IDirect3DPixelShader9 *shader) { return D3d9BindNothing(0, P(shader)); }
static HRESULT WINAPI getPixelShader(Device *, IDirect3DPixelShader9 **out) { return D3d9GetNothing(0, P(out)); }
#endif

static HRESULT WINAPI beginScene(Device *) { return D3d9BeginScene(S); }
static HRESULT WINAPI endScene(Device *) { return D3d9EndScene(S); }
static HRESULT WINAPI cooperativeLevel(Device *) { return D3d9CooperativeLevel(S, IsWindow(state.window)); }
static HRESULT WINAPI getDirect3D(Device *, Factory **out) { return D3d9GetParent(S, KindFactory, P(out)); }
static HRESULT WINAPI setSoftwareVP(Device *, BOOL software) { return D3d9SetSoftwareVP(S, U(software)); }

static HRESULT WINAPI deviceCaps(Device *, D3DCAPS9 *out)
{
    return D3d9GetCaps(S, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, P(out), sizeof *out);
}

static HRESULT WINAPI getCreationParameters(Device *, D3DDEVICE_CREATION_PARAMETERS *out)
{
    return D3d9GetCreation(S, P(out));
}

// These slots have no HRESULT. The device owns neither cursor nor display gamma,
// and has no higher-order primitives. The renderer does not report its memory, so
// none is claimed; the compact device has no textures anyway.
static UINT WINAPI textureMemory(Device *)
{
    static uint32_t tm = 0;
    if (tm++ < 4) DbgPrint("[D3D9] GetAvailableTextureMem called -> 512MB\n");
    return 512u * 1024u * 1024u;
}
#ifdef D3D9_ENGINE
static BOOL WINAPI softwareVP(Device *) { return (state.creationFlags & D3DCREATE_SOFTWARE_VERTEXPROCESSING) != 0; }

static HRESULT WINAPI deviceDisplayMode(Device *, UINT chain, D3DDISPLAYMODE *out)
{
    return chain ? D3DERR_INVALIDCALL : displayMode(&factory, 0, out);
}
#else
static BOOL WINAPI softwareVP(Device *) { return TRUE; }
#endif
static UINT WINAPI chainCount(Device *) { return 1; }
static float WINAPI nPatchMode(Device *) { return 0.f; }
static BOOL WINAPI showCursor(Device *, BOOL) { return FALSE; }
static void WINAPI cursorPosition(Device *, INT, INT, DWORD) {}
static void WINAPI setGamma(Device *, UINT, DWORD, const D3DGAMMARAMP *) {}
static void WINAPI getGamma(Device *, UINT, D3DGAMMARAMP *) {}

#define REJECT(name, ...) \
    static HRESULT WINAPI reject##name(Device * __VA_OPT__(,) __VA_ARGS__) { \
        d3d9_rej_count++; \
        if (d3d9_rej_count <= 15) DbgPrint("[D3D9] REJECT %s (#%u)\n", #name, d3d9_rej_count); \
        return D3DERR_NOTAVAILABLE; \
    }
UNSUPPORTED_DEVICE_METHODS(REJECT)
#ifdef D3D9_ENGINE
#define REJECT_SETTER(name, ...) \
    static HRESULT WINAPI reject##name(Device * __VA_OPT__(,) __VA_ARGS__) \
    { NOT_RECORDED(); return D3DERR_NOTAVAILABLE; }
#define REJECT_GETTER(name, ...) \
    static HRESULT WINAPI reject##name(Device * __VA_OPT__(,) __VA_ARGS__) \
    { return D3d9Pure() ? D3DERR_INVALIDCALL : D3DERR_NOTAVAILABLE; }
UNSUPPORTED_STATE_SETTERS(REJECT_SETTER)
UNSUPPORTED_STATE_GETTERS(REJECT_GETTER)
#undef REJECT_SETTER
#undef REJECT_GETTER
#else
UNSUPPORTED_STATE_SETTERS(REJECT)
UNSUPPORTED_STATE_GETTERS(REJECT)
#endif
#undef REJECT

static const IDirect3DDevice9Vtbl deviceMethods = {
    .QueryInterface = deviceQuery, .AddRef = deviceAddRef, .Release = deviceRelease,
    .TestCooperativeLevel = cooperativeLevel, .GetAvailableTextureMem = textureMemory,
    .GetDirect3D = getDirect3D, .GetDeviceCaps = deviceCaps, .GetCreationParameters = getCreationParameters,
    .SetCursorPosition = cursorPosition, .ShowCursor = showCursor, .GetNumberOfSwapChains = chainCount,
    .Reset = reset, .Present = present, .SetGammaRamp = setGamma, .GetGammaRamp = getGamma,
    .CreateVertexBuffer = createVertexBuffer, .CreateIndexBuffer = createIndexBuffer,
    .BeginScene = beginScene, .EndScene = endScene, .Clear = clear,
    .SetTransform = setTransform, .GetTransform = getTransform, .MultiplyTransform = multiplyTransform,
    .SetViewport = setViewport, .GetViewport = getViewport,
    .SetRenderState = setState, .GetRenderState = getState,
    .SetSoftwareVertexProcessing = setSoftwareVP, .GetSoftwareVertexProcessing = softwareVP,
    .GetNPatchMode = nPatchMode, .DrawPrimitive = drawPrimitive, .DrawIndexedPrimitive = drawIndexed,
    .DrawPrimitiveUP = drawUP, .DrawIndexedPrimitiveUP = drawIndexedUP, .SetFVF = setFVF, .GetFVF = getFVF,
    .SetIndices = setIndices, .GetIndices = getIndices,
#ifdef D3D9_ENGINE
    .GetDisplayMode = deviceDisplayMode,
    .SetTextureStageState = setStageState, .GetTextureStageState = getStageState,
    .CreateTexture = diagCreateTexture, .CreateCubeTexture = diagCreateCubeTexture,
    .GetBackBuffer = TexDeviceGetBackBuffer, .CreateRenderTarget = diagCreateRenderTarget,
    .CreateDepthStencilSurface = diagCreateDepthStencil,
    .CreateOffscreenPlainSurface = TexDeviceCreateOffscreenPlainSurface,
    .SetRenderTarget = diagSetRenderTarget, .GetRenderTarget = TexDeviceGetRenderTarget,
    .SetDepthStencilSurface = TexDeviceSetDepthStencilSurface,
    .GetDepthStencilSurface = TexDeviceGetDepthStencilSurface,
    .UpdateTexture = TexDeviceUpdateTexture, .UpdateSurface = TexDeviceUpdateSurface,
    .GetRenderTargetData = TexDeviceGetRenderTargetData, .StretchRect = TexDeviceStretchRect,
    .ColorFill = TexDeviceColorFill,
    .EvictManagedResources = TexDeviceEvictManagedResources,
    // These two setters go through d3d9.c for the sake of state blocks.
    .SetTexture = setTexture, .GetTexture = TexDeviceGetTexture,
    .SetSamplerState = setSamplerState, .GetSamplerState = TexDeviceGetSamplerState,
    D3D9_PROGRAM_METHODS // Ends with a comma.
    .SetScissorRect = setScissorRect, .GetScissorRect = getScissorRect,
    .SetStreamSourceFreq = setStreamFrequency, .GetStreamSourceFreq = getStreamFrequency,
    .BeginStateBlock = beginStateBlock, .EndStateBlock = endStateBlock,
    .ValidateDevice = validateDevice,
#else
    .SetTexture = setTexture, .GetTexture = getTexture,
    .SetVertexShader = setVertexShader, .GetVertexShader = getVertexShader,
    .SetStreamSource = setStream, .GetStreamSource = getStream,
    .SetPixelShader = setPixelShader, .GetPixelShader = getPixelShader,
#endif
#define SLOT(name, ...) .name = reject##name,
    UNSUPPORTED_DEVICE_METHODS(SLOT)
    UNSUPPORTED_STATE_SETTERS(SLOT)
    UNSUPPORTED_STATE_GETTERS(SLOT)
#undef SLOT
};
