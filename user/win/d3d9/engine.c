// Storage, layouts and ABI thunks for Engine.fs, which implements everything.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d9.h>
#include <stddef.h>
#include <stdint.h>
#include "engine.h"
#include "programs.h"
#include "textures.h"
#include "rbt_gpu_direct.h"

extern struct RbtDirectGpuDesc *g_rbtDirectGpu;
int64_t ProgramShaderGen(void);

enum {
    ShaderSlots = 2048, PipelineSlots = 2048, FrameCapacity = 196608,
    // Pending draws: the commands inside their pass, then the envelope. Its commands are put
    // together right before the grant, which draws have already filled.
    PassCapacity = 196608, CommandSpace = 395264, GrantCapacity = 3 << 20, MaxBatchDraws = 1024,
    SamplerSlots = 20, // As in ProgramPacket.samplerMask: 16 of the pixel shader, 4 of the vertex shader
    MaxBatchLeases = 256 // Most geometry leases that one batch can reference or create
};
// The header has four words and a length for each grant: the shared buffer and any new geometry.
_Static_assert(CommandSpace >= FrameCapacity + PassCapacity + 16 + 4 * (1 + MaxBatchLeases) + 4 &&
                   CommandSpace % 256 == 0,
               "both streams, the envelope header and padding fit before the grant");
_Static_assert(CommandSpace + GrantCapacity <= 4 << 20, "the transport takes a whole batch");
_Static_assert(PassCapacity >= MaxBatchDraws * 160 + 1024, "the pass holds all draws, Finish and the destroys");

static _Alignas(16) BYTE frame[FrameCapacity];
static _Alignas(16) BYTE pass[PassCapacity];
static _Alignas(16) BYTE batch[CommandSpace + GrantCapacity];
static struct Shader { int64_t handle, bytes, hashA, hashB; } shaders[ShaderSlots];
static struct EnginePipeline { int64_t handle, layout, vertex, pixel, state, inputs; } pipelines[PipelineSlots];
// O(1) shader & pipeline lookup indexes + 64-slot zero-hash pointer cache
static uint32_t shaderIndex[8192];
static uint32_t pipelineIndex[8192];
static struct ShaderPtrCache { int64_t data, bytes, alpha, gen, handle; } shaderFast[64];

// Everything Engine.fs keeps between calls. Its field literals are these offsets.
static struct Engine {
    BYTE *frame;
    struct Shader *shaders;
    struct EnginePipeline *pipelines;
    int64_t used, commands, first, failed, status;
    int64_t width, height, color, colorView, depth, depthView;
    int64_t fixedVertex, fixedPixel, nullTexture, nullView, nullSampler;
    int64_t nextShader, nextPipeline;
    int64_t targetColor, targetDepth, targetWidth, targetHeight, depthMismatch;
    uint32_t extent[2];
    int64_t pipeline, layout;
    uint32_t view[6];
    uint64_t views[SamplerSlots], samplers[SamplerSlots];
    // The batch of pending draws. passFrame, passUsed and passLimit describe the stream that is
    // not selected; frame, used and limit the one that is.
    BYTE *grant;
    int64_t limit;
    BYTE *passFrame;
    int64_t passUsed, passLimit;
    int64_t open, buffer, bufferLimit, sizeAt, passHead, bytes, vertexAt, pixelAt, group, draws;
    uint32_t quad[6][8];
    uint32_t stages[8][33]; // By D3DTEXTURESTAGESTATETYPE
    int64_t combine;
    uint32_t locations[4];
    uint32_t vertexCode[29], pixelCode[23];
    uint32_t depthFormat;
    int32_t scissor[4]; // RECT
    uint32_t clip[4];
    uint32_t plainCode[8];
    uint32_t transformCode[34], plainTransformCode[25];
    uint32_t colorFormat;
    int64_t targetSecond, passSecond;
    struct ProgramPacket packet;
    // What the pending draws have in common, and the state, views and samplers of the last one
    int64_t batchPipeline, batchColor, batchSecond, batchDepth;
    int64_t resources, indexed, groupCount;
    uint32_t batchView[6], batchClip[4];
    uint64_t batchViews[SamplerSlots], batchSamplers[SamplerSlots];
    int64_t groups[64];
    // Conservative totals for all pending draws; bufferLimit is for the resources of the last one.
    int64_t headroom, slots;
    int64_t work; // Corners times instances of all pending draws
    // Kept geometry. Programs.fs has the table, at `geometry` once a draw has used it. What the
    // batch creates fills the grant from its end down, in this order.
    int64_t geometry, coldBytes, coldCount;
    int64_t leases; // Mask of the table's entries that pending draws use
    int64_t geometryClock;
    int64_t coldHandles[8], coldSizes[8];
    // The pending clear of whole targets, as it was issued: none if clearFlags is 0. The targets are
    // view handles.
    int64_t clearFlags, clearColor, clearSecond, clearDepth, clearDepthFormat;
    int64_t clearFill, clearZ, clearStencil;
    // For draws with one application shader: what a fixed-function pixel stage reads, the tokens of
    // the engine's own stage, and the packet of a draw whose pixel stage is fixed-function
    int64_t linkedInputs;
    uint32_t stageCode[120];
    struct ProgramPacket linkedPacket;
    // For fixed-function vertices with a pixel shader: their locations, the size of the vertex shader
    // in stageCode, and where D3d9.fs finds what follows position and diffuse color
    uint32_t linkedLocations[11];
    int64_t linkedCodeBytes;
    struct Attributes {
        int64_t triangles; // That fit in one packet
        struct { int64_t offset, channels; } entries[9]; // Specular color and eight coordinate sets
    } attributes;
    // Extended batch tracking (appended to preserve offsets 0..4703)
    int64_t batchViewCount;
    uint64_t batchUniqueViews[512];
    int64_t batchGroupsEx[MaxBatchDraws];
    int64_t coldHandlesEx[MaxBatchLeases], coldSizesEx[MaxBatchLeases];
    int64_t batchLeases[MaxBatchLeases];
    // O(1) shader & pipeline lookup caches (offsets >= 23144)
    uint32_t *shaderIndex;
    uint32_t *pipelineIndex;
    struct ShaderPtrCache *shaderFast;
    int64_t engineShaderGen;
    int64_t lastPipeVertex, lastPipePixel, lastPipeState, lastPipeInputs, lastPipeEntry;
} engine = {
    .frame = frame, .shaders = shaders, .pipelines = pipelines,
    .shaderIndex = shaderIndex, .pipelineIndex = pipelineIndex, .shaderFast = shaderFast,
    .grant = batch + CommandSpace, .limit = FrameCapacity, .passFrame = pass, .passLimit = PassCapacity,
    // Shader model 3 for textured fixed-function draws. Opcodes carry their operand
    // count in bits 24-27.
    .locations = {0, 1, 2},
    .vertexCode = {
        0xfffe0300,                         // vs_3_0
        0x0200001f, 0x80000000, 0x900f0000, // dcl_position v0
        0x0200001f, 0x8000000a, 0x900f0001, // dcl_color v1
        0x0200001f, 0x80000005, 0x900f0002, // dcl_texcoord v2
        0x0200001f, 0x80000000, 0xe00f0000, // dcl_position o0
        0x0200001f, 0x8000000a, 0xe00f0001, // dcl_color o1
        0x0200001f, 0x80000005, 0xe00f0002, // dcl_texcoord o2
        0x02000001, 0xe00f0000, 0x90e40000, // mov o0, v0
        0x02000001, 0xe00f0001, 0x90e40001, // mov o1, v1
        0x02000001, 0xe00f0002, 0x90e40002, // mov o2, v2
        0x0000ffff
    },
    // Engine.fs appends the instructions that combine r0 and v0 into oC0.
    .pixelCode = {
        0xffff0300,                                    // ps_3_0
        0x0200001f, 0x8000000a, 0x900f0000,            // dcl_color v0
        0x0200001f, 0x80000005, 0x900f0001,            // dcl_texcoord v1
        0x0200001f, 0x90000000, 0xa00f0800,            // dcl_2d s0
        0x03000042, 0x800f0000, 0x90e40001, 0xa0e40800 // texld r0, v1, s0
    },
    // For untextured draws that the GPU transforms or that have an alpha test. The worker links
    // stages by location, and the passthrough vertex shader has its color at 0. That is
    // TEXCOORD0; COLOR0 would be 8.
    .plainCode = {
        0xffff0300,                         // ps_3_0
        0x0200001f, 0x80000005, 0x900f0000, // dcl_texcoord v0
        0x02000001, 0x800f0800, 0x90e40000, // mov oC0, v0
        0x0000ffff
    },
    // Untransformed vertices. c0-c3 are the columns of world * view, and c4-c7 those of the
    // projection with the half-pixel offset.
    .transformCode = {
        0xfffe0300,                                     // vs_3_0
        0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
        0x0200001f, 0x8000000a, 0x900f0001,             // dcl_color v1
        0x0200001f, 0x80000005, 0x900f0002,             // dcl_texcoord v2
        0x0200001f, 0x80000000, 0xe00f0000,             // dcl_position o0
        0x0200001f, 0x8000000a, 0xe00f0001,             // dcl_color o1
        0x0200001f, 0x80000005, 0xe00f0002,             // dcl_texcoord o2
        0x03000014, 0x800f0000, 0x90e40000, 0xa0e40000, // m4x4 r0, v0, c0
        0x03000014, 0xe00f0000, 0x80e40000, 0xa0e40004, // m4x4 o0, r0, c4
        0x02000001, 0xe00f0001, 0x90e40001,             // mov o1, v1
        0x02000001, 0xe00f0002, 0x90e40002,             // mov o2, v2
        0x0000ffff
    },
    // The same for plainCode, which takes the color as TEXCOORD0.
    .plainTransformCode = {
        0xfffe0300,                                     // vs_3_0
        0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
        0x0200001f, 0x8000000a, 0x900f0001,             // dcl_color v1
        0x0200001f, 0x80000000, 0xe00f0000,             // dcl_position o0
        0x0200001f, 0x80000005, 0xe00f0001,             // dcl_texcoord o1
        0x03000014, 0x800f0000, 0x90e40000, 0xa0e40000, // m4x4 r0, v0, c0
        0x03000014, 0xe00f0000, 0x80e40000, 0xa0e40004, // m4x4 o0, r0, c4
        0x02000001, 0xe00f0001, 0x90e40001,             // mov o1, v1
        0x0000ffff
    }
};

#define COUNT(a) (sizeof(a) / sizeof *(a))
#define AT(type, field, at) _Static_assert(offsetof(type, field) == (at), #type "." #field)
_Static_assert(sizeof(struct Shader) == 32 && sizeof(struct EnginePipeline) == 48, "tables");
AT(struct Engine, used, 24);
AT(struct Engine, status, 56);
AT(struct Engine, colorView, 88);
AT(struct Engine, depthView, 104);
AT(struct Engine, fixedPixel, 120);
AT(struct Engine, nullSampler, 144);
AT(struct Engine, nextPipeline, 160);
AT(struct Engine, targetColor, 168);
AT(struct Engine, depthMismatch, 200);
AT(struct Engine, extent, 208);
AT(struct Engine, pipeline, 216);
AT(struct Engine, layout, 224);
AT(struct Engine, view, 232);
AT(struct Engine, views, 256);
AT(struct Engine, samplers, 416);
AT(struct Engine, grant, 576);
AT(struct Engine, limit, 584);
AT(struct Engine, passFrame, 592);
AT(struct Engine, passUsed, 600);
AT(struct Engine, passLimit, 608);
AT(struct Engine, open, 616);
AT(struct Engine, buffer, 624);
AT(struct Engine, bufferLimit, 632);
AT(struct Engine, sizeAt, 640);
AT(struct Engine, passHead, 648);
AT(struct Engine, bytes, 656);
AT(struct Engine, vertexAt, 664);
AT(struct Engine, pixelAt, 672);
AT(struct Engine, group, 680);
AT(struct Engine, draws, 688);
AT(struct Engine, quad, 696);
AT(struct Engine, stages, 888);
AT(struct Engine, combine, 1944);
AT(struct Engine, locations, 1952);
AT(struct Engine, vertexCode, 1968);
AT(struct Engine, pixelCode, 2084);
AT(struct Engine, depthFormat, 2176);
AT(struct Engine, scissor, 2180);
AT(struct Engine, clip, 2196);
AT(struct Engine, plainCode, 2212);
AT(struct Engine, transformCode, 2244);
AT(struct Engine, plainTransformCode, 2380);
AT(struct Engine, colorFormat, 2480);
AT(struct Engine, targetSecond, 2488);
AT(struct Engine, passSecond, 2496);
AT(struct Engine, packet, 2504);
AT(struct Engine, batchPipeline, 2664);
AT(struct Engine, batchColor, 2672);
AT(struct Engine, batchSecond, 2680);
AT(struct Engine, batchDepth, 2688);
AT(struct Engine, resources, 2696);
AT(struct Engine, indexed, 2704);
AT(struct Engine, groupCount, 2712);
AT(struct Engine, batchView, 2720);
AT(struct Engine, batchClip, 2744);
AT(struct Engine, batchViews, 2760);
AT(struct Engine, batchSamplers, 2920);
AT(struct Engine, groups, 3080);
AT(struct Engine, headroom, 3592);
AT(struct Engine, slots, 3600);
AT(struct Engine, work, 3608);
AT(struct Engine, geometry, 3616);
AT(struct Engine, coldBytes, 3624);
AT(struct Engine, coldCount, 3632);
AT(struct Engine, leases, 3640);
AT(struct Engine, geometryClock, 3648);
AT(struct Engine, coldHandles, 3656);
AT(struct Engine, coldSizes, 3720);
AT(struct Engine, clearFlags, 3784);
AT(struct Engine, clearColor, 3792);
AT(struct Engine, clearSecond, 3800);
AT(struct Engine, clearDepth, 3808);
AT(struct Engine, clearDepthFormat, 3816);
AT(struct Engine, clearFill, 3824);
AT(struct Engine, clearZ, 3832);
AT(struct Engine, clearStencil, 3840);
AT(struct Engine, linkedInputs, 3848);
AT(struct Engine, stageCode, 3856);
AT(struct Engine, linkedPacket, 4336);
AT(struct Engine, linkedLocations, 4496);
AT(struct Engine, linkedCodeBytes, 4544);
AT(struct Engine, attributes, 4552);
AT(struct Attributes, entries, 8);
_Static_assert(sizeof engine.attributes.entries == 9 * 16, "attribute entries");
AT(struct Engine, batchViewCount, 4704);
AT(struct Engine, batchUniqueViews, 4712);
AT(struct Engine, batchGroupsEx, 8808);
AT(struct Engine, coldHandlesEx, 17000);
AT(struct Engine, coldSizesEx, 19048);
AT(struct Engine, batchLeases, 21096);
AT(struct Engine, shaderIndex, 23144);
AT(struct Engine, pipelineIndex, 23152);
AT(struct Engine, shaderFast, 23160);
AT(struct Engine, engineShaderGen, 23168);
AT(struct Engine, lastPipeVertex, 23176);
AT(struct Engine, lastPipePixel, 23184);
AT(struct Engine, lastPipeState, 23192);
AT(struct Engine, lastPipeInputs, 23200);
AT(struct Engine, lastPipeEntry, 23208);
_Static_assert(sizeof(struct ShaderPtrCache) == 40, "ShaderPtrCache");
_Static_assert(sizeof(struct Engine) == 23216, "struct Engine");
// Version, input and output declarations, two M4X4, a MOV for all but the position, end, and for table
// or vertex fog a declaration and at most a DP3, an RSQ and a MUL
_Static_assert(COUNT(engine.stageCode) == 1 + 2 * 3 * COUNT(engine.linkedLocations) + 2 * 4 +
                                              3 * (COUNT(engine.linkedLocations) - 1) + 1 + 3 + 4 + 3 + 4,
               "the largest vertex shader for a pixel shader fits");
_Static_assert(COUNT(engine.linkedLocations) == 2 + COUNT(engine.attributes.entries),
               "position, diffuse color and all attributes have locations");
_Static_assert(D3DRS_COLORWRITEENABLE1 == 190, "color write masks");
_Static_assert(sizeof(D3DFORMAT) == 4 && D3DFMT_UNKNOWN == 0 && D3DFMT_X8R8G8B8 == 22 && D3DFMT_D24S8 == 75 &&
               D3DFMT_A16B16G16R16F == 113, "D3DFORMAT");
_Static_assert(sizeof(RECT) == sizeof engine.scissor && offsetof(RECT, top) == 4 && offsetof(RECT, right) == 8 &&
               offsetof(RECT, bottom) == 12, "RECT");
_Static_assert(D3DCLEAR_TARGET == 1 && D3DCLEAR_ZBUFFER == 2 && D3DCLEAR_STENCIL == 4, "clear flags");
_Static_assert(sizeof engine.vertexCode == 116 && sizeof engine.pixelCode == 92 && sizeof engine.plainCode == 32 &&
               sizeof engine.transformCode == 136 && sizeof engine.plainTransformCode == 100,
               "fixed-function shaders");
_Static_assert(D3DRS_ALPHAREF == 24 && D3DRS_ALPHAFUNC == 25 && D3DCMP_NEVER == 1 && D3DCMP_ALWAYS == 8, "alpha test");
_Static_assert(D3DTSS_CONSTANT == 32 && D3DTSS_TEXCOORDINDEX == 11 && D3DTSS_TEXTURETRANSFORMFLAGS == 24 &&
               D3DTSS_RESULTARG == 28, "texture stage states");
_Static_assert((uint32_t)D3DERR_WRONGTEXTUREFORMAT == 0x88760818 &&
               (uint32_t)D3DERR_UNSUPPORTEDCOLOROPERATION == 0x88760819 &&
               (uint32_t)D3DERR_UNSUPPORTEDCOLORARG == 0x8876081a &&
               (uint32_t)D3DERR_UNSUPPORTEDALPHAOPERATION == 0x8876081b &&
               (uint32_t)D3DERR_UNSUPPORTEDALPHAARG == 0x8876081c &&
               (uint32_t)D3DERR_TOOMANYOPERATIONS == 0x8876081d &&
               (uint32_t)D3DERR_CONFLICTINGRENDERSTATE == 0x88760821, "validation errors");
AT(struct ProgramPacket, vs, 0);
AT(struct ProgramPacket, vsBytes, 8);
AT(struct ProgramPacket, ps, 16);
AT(struct ProgramPacket, psBytes, 24);
AT(struct ProgramPacket, vsConstants, 32);
AT(struct ProgramPacket, psConstants, 40);
AT(struct ProgramPacket, vertices, 48);
AT(struct ProgramPacket, vertexBytes, 56);
AT(struct ProgramPacket, vertexCount, 64);
AT(struct ProgramPacket, inputCount, 72);
AT(struct ProgramPacket, inputLocations, 80);
AT(struct ProgramPacket, samplerMask, 88);
AT(struct ProgramPacket, vsConstantUsed, 96);
AT(struct ProgramPacket, psConstantUsed, 104);
AT(struct ProgramPacket, colorMask, 112);
AT(struct ProgramPacket, indices, 120);
AT(struct ProgramPacket, indexCount, 128);
AT(struct ProgramPacket, instanceMask, 136);
AT(struct ProgramPacket, instanceCount, 144);
AT(struct ProgramPacket, leaseState, 152);
_Static_assert(sizeof(struct ProgramPacket) == 160, "struct ProgramPacket");

#define E ((int64_t)(uintptr_t)&engine)

// Engine.fs exports.
int32_t EngineCoreReset(int64_t, int64_t, int64_t, int64_t);
int32_t EngineCoreShutdown(int64_t);
int32_t EngineCoreClear(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t EngineCoreDraw(int64_t, int64_t, int64_t);
int32_t EngineCoreFlush(int64_t);
int32_t EngineCoreDrain(int64_t);
int32_t EngineCorePresent(int64_t);
int32_t EngineCoreSetStage(int64_t, int64_t, int64_t, int64_t);
int32_t EngineCoreGetStage(int64_t, int64_t, int64_t, int64_t);
int32_t EngineCorePrepareFixed(int64_t, int64_t, int64_t);
int32_t EngineCoreValidateFixed(int64_t, int64_t);
int32_t EngineCoreValidateSecond(int64_t, int64_t, int64_t);
int32_t EngineCoreDrawFixed(int64_t, int64_t, int64_t);
int32_t EngineCoreValidateFixedPixel(int64_t, int64_t, int64_t);
int32_t EngineCorePrepareFixedPixel(int64_t, int64_t, int64_t);
int32_t EngineCoreValidateFixedVertex(int64_t);
int32_t EngineCorePrepareFixedVertex(int64_t, int64_t, int64_t);
int32_t EngineCoreDrawFixedPixelShader(int64_t, int64_t, int64_t);

// Imported by Engine.fs as win64:NAME. HRESULTs are sign-extended.
int64_t EngineSend(int64_t data, int64_t bytes)
{
    return D3d9Send((const UINT *)(uintptr_t)data, (UINT)bytes);
}

int64_t EngineSendDraw(int64_t data, int64_t bytes)
{
    return D3d9SendDraw((const UINT *)(uintptr_t)data, (UINT)bytes);
}

// Draws, or a clear, that are waited for. The calls that issued them have already succeeded, so a
// failure loses the device, as in D3d9SendDraw, even if no earlier draws are in flight.
int64_t EngineSendFinalDraw(int64_t data, int64_t bytes)
{
    const HRESULT hr = D3d9Send((const UINT *)(uintptr_t)data, (UINT)bytes);
    if (FAILED(hr)) D3d9Lose();
    return hr;
}

int64_t EngineNextHandle(int64_t unused)
{
    (void)unused;
    return (int64_t)D3d9NextHandle();
}

int64_t EngineTargets(int64_t color, int64_t depth, int64_t width, int64_t height)
{
    return TexTargets((UINT64 *)(uintptr_t)color, (UINT64 *)(uintptr_t)depth,
                      (UINT *)(uintptr_t)width, (UINT *)(uintptr_t)height);
}

int64_t EngineSecondTarget(int64_t view) { return TexSecondTarget((UINT64 *)(uintptr_t)view); }

int64_t EnginePrepare(int64_t stage, int64_t view, int64_t sampler)
{
    return TexPrepare((UINT)stage, (UINT64 *)(uintptr_t)view, (UINT64 *)(uintptr_t)sampler);
}

int64_t EngineDepthFormat(int64_t format) { return TexDepthFormat((D3DFORMAT *)(uintptr_t)format); }
int64_t EngineColorFormat(int64_t format) { return TexColorFormat((D3DFORMAT *)(uintptr_t)format); }
int64_t EngineScissor(int64_t rect) { return D3d9Scissor((RECT *)(uintptr_t)rect) != FALSE; }
int64_t EngineDrawBudget(int64_t samplers, int64_t attachments)
{
    return TexDrawBudget((UINT)samplers, (UINT)attachments);
}

// F# has no division by a variable.
int64_t EngineTriangles(int64_t bytes, int64_t stride) { return bytes > 0 ? bytes / (3 * stride) : 0; }

// Generation counter for Programs.fs shader bytecode mutations (O(1) zero-hash fast path).
int64_t EngineProgramShaderGen(void) { return ProgramShaderGen(); }

// O(1) DirectGpuContext pipeline cache bridge into shared-.text Rbt.Gpu.rbo (returns slot+1 or 0).
int64_t EngineDirectCacheLookup(int64_t vertex, int64_t pixel, int64_t state, int64_t inputs)
{
    const uint64_t keyA = ((uint64_t)vertex & 0xFFFFFFFFULL) | (((uint64_t)pixel & 0xFFFFFFFFULL) << 32);
    return (int64_t)rbtGpuDirectCacheLookup(g_rbtDirectGpu, keyA, (uint64_t)state, (uint64_t)inputs);
}

void EngineDirectCacheInsert(int64_t vertex, int64_t pixel, int64_t state, int64_t inputs, int64_t slotPlusOne)
{
    const uint64_t keyA = ((uint64_t)vertex & 0xFFFFFFFFULL) | (((uint64_t)pixel & 0xFFFFFFFFULL) << 32);
    (void)rbtGpuDirectCacheInsert(g_rbtDirectGpu, keyA, (uint64_t)state, (uint64_t)inputs, (uint64_t)slotPlusOne);
}

HRESULT EngineReset(UINT width, UINT height, D3DFORMAT depthFormat)
{
    return EngineCoreReset(E, width, height, (uint32_t)depthFormat);
}
void EngineShutdown(void) { EngineCoreShutdown(E); }
HRESULT EngineFlush(void) { extern void EngineProfMarkTexFlush(void); EngineProfMarkTexFlush(); return EngineCoreFlush(E); }
HRESULT EngineDrain(void) { return EngineCoreDrain(E); }
HRESULT EnginePresent(void) { return EngineCorePresent(E); }
UINT64 EngineBackTexture(void) { return (UINT64)engine.color; }

// --- Performance profiling counters (printed every 60 frames from d3d9.c) ---
static inline uint64_t eng_tsc(void) {
    uint32_t lo, hi;
    __asm__ __volatile__("rdtsc" : "=a"(lo), "=d"(hi));
    return ((uint64_t)hi << 32) | lo;
}
// Flush reasons: 0=other,1=target,2=slots,3=cap896k,4=headroom,5=cold32,6=draws,7=frame,8=shpipe,9=clear,10=tex,11=pres
static uint32_t ep_flush[12];
static uint64_t ep_flush_draws, ep_flush_bytes, ep_flush_cold, ep_flush_slots, ep_flush_views;
static uint32_t ep_next_reason = 0;
static uint64_t ep_draw_n, ep_vs_bytes, ep_ps_bytes, ep_vtx_bytes, ep_kept_n, ep_regroup_n, ep_newv_n, ep_newp_n;
static uint64_t ep_t_shader, ep_t_pipe, ep_t_tex, ep_t_append, ep_t_flush, ep_t_t0;
void EngineProfMarkTexFlush(void) { if (engine.open || engine.clearFlags) ep_next_reason = 10; }
int64_t EngineProfReason(int64_t r) { ep_next_reason = (uint32_t)r; return 0; }
int64_t EngineProfFlushed(int64_t draws, int64_t bytes, int64_t cold, int64_t slots, int64_t views) {
    uint32_t r = ep_next_reason < 12 ? ep_next_reason : 0;
    ep_flush[r]++;
    ep_flush_draws += (uint64_t)draws;
    ep_flush_bytes += (uint64_t)bytes;
    ep_flush_cold += (uint64_t)cold;
    ep_flush_slots += (uint64_t)slots;
    ep_flush_views += (uint64_t)views;
    ep_next_reason = 0;
    return 0;
}
int64_t EngineProfDraw(int64_t vsBytes, int64_t psBytes, int64_t vtxBytes, int64_t kept, int64_t flags) {
    ep_draw_n++;
    ep_vs_bytes += (uint64_t)vsBytes;
    ep_ps_bytes += (uint64_t)psBytes;
    ep_vtx_bytes += (uint64_t)vtxBytes;
    if (kept) ep_kept_n++;
    if (flags & 1) ep_regroup_n++;
    if (flags & 2) ep_newv_n++;
    if (flags & 4) ep_newp_n++;
    return 0;
}
int64_t EngineProfTick(int64_t slot) {
    uint64_t now = eng_tsc();
    uint64_t dt = now - ep_t_t0;
    if (slot == 1) ep_t_shader += dt;
    else if (slot == 2) ep_t_pipe += dt;
    else if (slot == 3) ep_t_tex += dt;
    else if (slot == 4) ep_t_append += dt;
    else if (slot == 5) ep_t_flush += dt;
    ep_t_t0 = now;
    return 0;
}
extern unsigned long __cdecl DbgPrint(const char *fmt, ...);
void EngineProfDump(uint64_t totTsc, uint64_t winUs) {
    uint64_t shUs = totTsc ? (ep_t_shader * winUs) / (totTsc * 60ULL) : 0;
    uint64_t piUs = totTsc ? (ep_t_pipe * winUs) / (totTsc * 60ULL) : 0;
    uint64_t txUs = totTsc ? (ep_t_tex * winUs) / (totTsc * 60ULL) : 0;
    uint64_t apUs = totTsc ? (ep_t_append * winUs) / (totTsc * 60ULL) : 0;
    uint64_t flUs = totTsc ? (ep_t_flush * winUs) / (totTsc * 60ULL) : 0;
    DbgPrint("[ENG-PROF] flushes/fr: tot=%u [tgt=%u slt=%u cap=%u hdr=%u cld=%u drw=%u frm=%u shp=%u clr=%u tex=%u prs=%u oth=%u]\n",
             (ep_flush[0]+ep_flush[1]+ep_flush[2]+ep_flush[3]+ep_flush[4]+ep_flush[5]+ep_flush[6]+ep_flush[7]+ep_flush[8]+ep_flush[9]+ep_flush[10]+ep_flush[11])/60,
             ep_flush[1]/60, ep_flush[2]/60, ep_flush[3]/60, ep_flush[4]/60, ep_flush[5]/60,
             ep_flush[6]/60, ep_flush[7]/60, ep_flush[8]/60, ep_flush[9]/60, ep_flush[10]/60, ep_flush[11]/60, ep_flush[0]/60);
    DbgPrint("[ENG-PROF] payload/fr: draws=%llu BBytes=%lluKB cold=%lluKB | vsC=%lluKB psC=%lluKB vtx=%lluKB kept=%llu%% reg=%llu%% newV=%llu%% newP=%llu%% | sh=%llums pi=%llums tx=%llums ap=%llums fl=%llums\n",
             (unsigned long long)(ep_draw_n/60), (unsigned long long)(ep_flush_bytes/(60*1024)), (unsigned long long)(ep_flush_cold/(60*1024)),
             (unsigned long long)(ep_vs_bytes/(60*1024)), (unsigned long long)(ep_ps_bytes/(60*1024)), (unsigned long long)(ep_vtx_bytes/(60*1024)),
             ep_draw_n ? (unsigned long long)(ep_kept_n*100/ep_draw_n) : 0ULL,
             ep_draw_n ? (unsigned long long)(ep_regroup_n*100/ep_draw_n) : 0ULL,
             ep_draw_n ? (unsigned long long)(ep_newv_n*100/ep_draw_n) : 0ULL,
             ep_draw_n ? (unsigned long long)(ep_newp_n*100/ep_draw_n) : 0ULL,
             (unsigned long long)(shUs/1000), (unsigned long long)(piUs/1000),
             (unsigned long long)(txUs/1000), (unsigned long long)(apUs/1000), (unsigned long long)(flUs/1000));
    for (int i = 0; i < 12; ++i) ep_flush[i] = 0;
    ep_flush_draws = ep_flush_bytes = ep_flush_cold = ep_flush_slots = ep_flush_views = 0;
    ep_draw_n = ep_vs_bytes = ep_ps_bytes = ep_vtx_bytes = ep_kept_n = ep_regroup_n = ep_newv_n = ep_newp_n = 0;
    ep_t_shader = ep_t_pipe = ep_t_tex = ep_t_append = ep_t_flush = 0;
}

HRESULT EngineClear(DWORD flags, D3DCOLOR fill, float z, DWORD stencil)
{
    const union { float f; uint32_t u; } depth = {.f = z};
    return EngineCoreClear(E, D3d9State(), flags, fill, depth.u, stencil);
}

HRESULT EngineDraw(const struct ProgramPacket *packet)
{
    return EngineCoreDraw(E, D3d9State(), (int64_t)(uintptr_t)packet);
}

HRESULT EngineSetStage(DWORD stage, DWORD type, DWORD value) { return EngineCoreSetStage(E, stage, type, value); }

HRESULT EngineGetStage(DWORD stage, DWORD type, DWORD *out)
{
    return EngineCoreGetStage(E, stage, type, (int64_t)(uintptr_t)out);
}

HRESULT EnginePrepareFixed(BOOL bound) { return EngineCorePrepareFixed(E, D3d9State(), bound != 0); }

HRESULT EngineValidateFixed(BOOL bound, UINT *samplerMask)
{
    const int32_t combine = EngineCoreValidateFixed(E, bound != 0); // Positive if stage 0 samples
    if (combine < 0) return combine;
    *samplerMask = combine != 0;
    return S_OK;
}

HRESULT EngineValidateSecond(UINT colorMask, BOOL secondBound)
{
    return EngineCoreValidateSecond(D3d9State(), colorMask, secondBound != 0);
}

HRESULT EngineDrawFixed(BOOL clearing) { return EngineCoreDrawFixed(E, D3d9State(), clearing != 0); }

HRESULT EngineValidateFixedPixel(BOOL bound, UINT outputs, UINT *samplerMask)
{
    const int32_t inputs = EngineCoreValidateFixedPixel(E, bound != 0, outputs); // Bits 0-7 are coordinates
    if (inputs < 0) return inputs;
    *samplerMask = (inputs & 0xff) != 0;
    return S_OK;
}

HRESULT EnginePrepareFixedPixel(BOOL bound, UINT outputs)
{
    return EngineCorePrepareFixedPixel(E, bound != 0, outputs);
}

HRESULT EngineValidateFixedVertex(UINT inputs) { return EngineCoreValidateFixedVertex(inputs); }
HRESULT EnginePrepareFixedVertex(UINT inputs) { return EngineCorePrepareFixedVertex(E, D3d9State(), inputs); }

HRESULT EngineDrawFixedPixelShader(const struct ProgramPacket *packet)
{
    return EngineCoreDrawFixedPixelShader(E, D3d9State(), (int64_t)(uintptr_t)packet);
}
