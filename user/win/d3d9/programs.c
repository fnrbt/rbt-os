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

enum { MaxObjects = 4096, ArenaBytes = 4 << 20, VertexCapacity = 1048576, MaxStreams = 16 };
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
enum { GeometrySlots = 8192 };
struct Geometry {
    int64_t handle, age; // Written by Engine.fs. The entry is free if handle is 0.
    int64_t vertexCount, indexCount;
    // The key, up to the last input used
    int64_t type, base, low, vertices, start, count; // As in State.drawType .. drawCount
    int64_t inputCount, indexBuffer, indexVersion, indexFormat;
    struct { int64_t buffer, version, offset, stride, type; } inputs[16];
};

// Everything Programs.fs keeps between calls. Its field literals are these offsets.
static struct Geometry geometryTable[GeometrySlots];
static uint64_t seenGeo[4096];
static uint32_t seenGeoFrame[4096];
static uint32_t seenFrame[4096]; // last write frame per struct Buffer[4096] slot
static uint32_t bufChunkVer[4096][64];
static uint32_t bufChunkFrame[4096][64];
static uint32_t currentGeoFrame = 1;
void ProgramBeginFrame(void) { currentGeoFrame++; }
void ProgramMarkBufferWrite(size_t idx) { if (idx < 4096) seenFrame[idx] = currentGeoFrame; }
void ProgramMarkBufferWriteRange(size_t idx, uint32_t offset, uint32_t size, uint64_t len, uint32_t flags) {
    if (idx >= 4096) return;
    seenFrame[idx] = currentGeoFrame;
    if (len == 0) return;
    static uint32_t lkLog = 0;
    if (currentGeoFrame > 440 && lkLog < 12) {
        extern unsigned long __cdecl DbgPrint(const char *fmt, ...);
        lkLog++;
        DbgPrint("[D3D9-LK] #%u buf=%zu off=%u sz=%u len=%llu flg=0x%x\n",
                 lkLog, idx, offset, size, (unsigned long long)len, flags);
    }
    uint64_t start = (flags & 0x2000u) ? 0ULL : (uint64_t)offset; // D3DLOCK_DISCARD = 0x2000
    uint64_t end = (size == 0 || (flags & 0x2000u)) ? len : (start + (uint64_t)size);
    if (end > len) end = len;
    if (start >= end) return;
    uint64_t chunkSz = (len + 63ULL) / 64ULL;
    if (chunkSz < 4096ULL) chunkSz = 4096ULL;
    uint32_t c0 = (uint32_t)(start / chunkSz);
    uint32_t c1 = (uint32_t)((end - 1ULL) / chunkSz);
    if (c0 > 63u) c0 = 63u;
    if (c1 > 63u) c1 = 63u;
    for (uint32_t c = c0; c <= c1; ++c) {
        bufChunkVer[idx][c]++;
        bufChunkFrame[idx][c] = currentGeoFrame;
    }
}
int64_t ProgramRangeVersion(int64_t slot, int64_t len, int64_t start, int64_t end) {
    if (slot < 0 || slot >= 4096 || len <= 0) return -1;
    if (start < 0) start = 0;
    if (end <= start) end = start + 1;
    if (end > len) end = len;
    uint64_t ulen = (uint64_t)len;
    uint64_t chunkSz = (ulen + 63ULL) / 64ULL;
    if (chunkSz < 4096ULL) chunkSz = 4096ULL;
    uint32_t c0 = (uint32_t)((uint64_t)start / chunkSz);
    uint32_t c1 = (uint32_t)((uint64_t)(end - 1) / chunkSz);
    if (c0 > 63u) c0 = 63u;
    if (c1 > 63u) c1 = 63u;
    uint64_t ver = 0x243f6a8885a308d3ULL ^ ((uint64_t)c0 << 8) ^ (uint64_t)c1;
    for (uint32_t c = c0; c <= c1; ++c) {
        uint32_t cf = bufChunkFrame[slot][c];
        if (cf != 0u && currentGeoFrame - cf < 2u) return -1;
        ver = (ver ^ (uint64_t)bufChunkVer[slot][c]) * 0x9e3779b97f4a7c15ULL;
        ver ^= ver >> 29;
    }
    return (int64_t)(ver & 0x7fffffffffffffffULL);
}

static inline uint64_t prog_tsc(void) {
    uint32_t lo, hi;
    __asm__ __volatile__("rdtsc" : "=a"(lo), "=d"(hi));
    return ((uint64_t)hi << 32) | lo;
}
static uint64_t pp_t_res, pp_t_spec, pp_t_hit, pp_t_miss, pp_t_dyn, pp_t0;
static uint32_t pp_n_hit, pp_n_miss, pp_n_dyn;
static uint32_t pp_dyn_r[8]; // 0=nonIdx,1=up,2=inst,3=dynIB,4=seenIB,5=dynVB,6=seenVB,7=ok
static uint64_t pp_vtx_packed, pp_idx_packed;
uint64_t prof_cf_t, prof_sh_t, prof_st_t, prof_qr_t;
uint32_t prof_cf_n, prof_sh_n, prof_st_n, prof_qr_n;
int64_t ProgProfDynReason(int64_t r) {
    if (r >= 0 && r < 8) pp_dyn_r[r]++;
    return 0;
}
static inline float fast_half_to_float(uint16_t h) {
    uint32_t sign = ((uint32_t)(h & 0x8000u)) << 16;
    uint32_t exp = (h >> 10) & 31u;
    uint32_t frac = h & 0x3FFu;
    uint32_t bits;
    if (exp == 0u) {
        if (frac == 0u) bits = sign;
        else {
            float v = (float)frac * 5.9604644775390625e-8f;
            union { float f; uint32_t u; } u = { v };
            bits = sign | u.u;
        }
    } else if (exp == 31u) {
        bits = sign | 0x7F800000u | (frac << 13);
    } else {
        bits = sign | ((exp + 112u) << 23) | (frac << 13);
    }
    union { uint32_t u; float f; } u = { bits };
    return u.f;
}
static inline void fast_fetch_elem(int64_t kind, const uint8_t *src, float *dst) {
    switch (kind) {
    case 0: // FLOAT1
        dst[0] = *(const float *)src; dst[1] = 0.0f; dst[2] = 0.0f; dst[3] = 1.0f; return;
    case 1: // FLOAT2
        dst[0] = ((const float *)src)[0]; dst[1] = ((const float *)src)[1]; dst[2] = 0.0f; dst[3] = 1.0f; return;
    case 2: // FLOAT3
        dst[0] = ((const float *)src)[0]; dst[1] = ((const float *)src)[1]; dst[2] = ((const float *)src)[2]; dst[3] = 1.0f; return;
    case 3: // FLOAT4
        __builtin_memcpy(dst, src, 16); return;
    case 4: { // D3DCOLOR (BGRA in memory -> RGBA)
        const float inv = 1.0f / 255.0f;
        dst[0] = src[2] * inv; dst[1] = src[1] * inv; dst[2] = src[0] * inv; dst[3] = src[3] * inv; return;
    }
    case 5: // UBYTE4
        dst[0] = (float)src[0]; dst[1] = (float)src[1]; dst[2] = (float)src[2]; dst[3] = (float)src[3]; return;
    case 6: { // SHORT2
        const int16_t *p = (const int16_t *)src;
        dst[0] = (float)p[0]; dst[1] = (float)p[1]; dst[2] = 0.0f; dst[3] = 1.0f; return;
    }
    case 7: { // SHORT4
        const int16_t *p = (const int16_t *)src;
        dst[0] = (float)p[0]; dst[1] = (float)p[1]; dst[2] = (float)p[2]; dst[3] = (float)p[3]; return;
    }
    case 8: { // UBYTE4N
        const float inv = 1.0f / 255.0f;
        dst[0] = src[0] * inv; dst[1] = src[1] * inv; dst[2] = src[2] * inv; dst[3] = src[3] * inv; return;
    }
    case 9: { // SHORT2N
        const int16_t *p = (const int16_t *)src;
        const float inv = 1.0f / 32767.0f;
        dst[0] = p[0] <= -32767 ? -1.0f : p[0] * inv;
        dst[1] = p[1] <= -32767 ? -1.0f : p[1] * inv;
        dst[2] = 0.0f; dst[3] = 1.0f; return;
    }
    case 10: { // SHORT4N
        const int16_t *p = (const int16_t *)src;
        const float inv = 1.0f / 32767.0f;
        dst[0] = p[0] <= -32767 ? -1.0f : p[0] * inv;
        dst[1] = p[1] <= -32767 ? -1.0f : p[1] * inv;
        dst[2] = p[2] <= -32767 ? -1.0f : p[2] * inv;
        dst[3] = p[3] <= -32767 ? -1.0f : p[3] * inv; return;
    }
    case 11: { // USHORT2N
        const uint16_t *p = (const uint16_t *)src;
        const float inv = 1.0f / 65535.0f;
        dst[0] = p[0] * inv; dst[1] = p[1] * inv; dst[2] = 0.0f; dst[3] = 1.0f; return;
    }
    case 12: { // USHORT4N
        const uint16_t *p = (const uint16_t *)src;
        const float inv = 1.0f / 65535.0f;
        dst[0] = p[0] * inv; dst[1] = p[1] * inv; dst[2] = p[2] * inv; dst[3] = p[3] * inv; return;
    }
    case 13: { // UDEC3
        uint32_t v = *(const uint32_t *)src;
        dst[0] = (float)(v & 1023u); dst[1] = (float)((v >> 10) & 1023u); dst[2] = (float)((v >> 20) & 1023u); dst[3] = 1.0f; return;
    }
    case 14: { // DEC3N
        uint32_t v = *(const uint32_t *)src;
        const float inv = 1.0f / 511.0f;
        int32_t s0 = ((int32_t)(v << 22)) >> 22;
        int32_t s1 = ((int32_t)(v << 12)) >> 22;
        int32_t s2 = ((int32_t)(v << 2)) >> 22;
        dst[0] = s0 <= -511 ? -1.0f : s0 * inv;
        dst[1] = s1 <= -511 ? -1.0f : s1 * inv;
        dst[2] = s2 <= -511 ? -1.0f : s2 * inv;
        dst[3] = 1.0f; return;
    }
    case 15: { // FLOAT16_2
        const uint16_t *p = (const uint16_t *)src;
        dst[0] = fast_half_to_float(p[0]); dst[1] = fast_half_to_float(p[1]); dst[2] = 0.0f; dst[3] = 1.0f; return;
    }
    default: { // FLOAT16_4 (16)
        const uint16_t *p = (const uint16_t *)src;
        dst[0] = fast_half_to_float(p[0]); dst[1] = fast_half_to_float(p[1]);
        dst[2] = fast_half_to_float(p[2]); dst[3] = fast_half_to_float(p[3]); return;
    }
    }
}
static inline int64_t fast_corner_elem(int64_t kind, int64_t t, int64_t c) {
    if (kind == 4) return t * 3 + c;
    if (kind == 5) return t + ((t & 1) ? (c == 0 ? 1 : (c == 1 ? 0 : 2)) : c);
    return c == 0 ? 0 : t + c;
}
int64_t ProgProfMark(int64_t kind, int64_t vtx, int64_t idx) {
    uint64_t now = prog_tsc();
    uint64_t dt = now - pp_t0;
    if (kind == 1) pp_t_res += dt;
    else if (kind == 2) pp_t_spec += dt;
    else if (kind == 3) { pp_t_hit += dt; pp_n_hit++; }
    else if (kind == 4) { pp_t_miss += dt; pp_n_miss++; pp_vtx_packed += (uint64_t)vtx; pp_idx_packed += (uint64_t)idx; }
    else if (kind == 5) { pp_t_dyn += dt; pp_n_dyn++; pp_vtx_packed += (uint64_t)vtx; pp_idx_packed += (uint64_t)idx; }
    pp_t0 = now;
    return 0;
}
void ProgProfDump(uint64_t totTsc, uint64_t winUs) {
    extern unsigned long __cdecl DbgPrint(const char *fmt, ...);
    uint64_t resMs = totTsc ? (pp_t_res * winUs) / (totTsc * 60000ULL) : 0;
    uint64_t spcMs = totTsc ? (pp_t_spec * winUs) / (totTsc * 60000ULL) : 0;
    uint64_t hitMs = totTsc ? (pp_t_hit * winUs) / (totTsc * 60000ULL) : 0;
    uint64_t misMs = totTsc ? (pp_t_miss * winUs) / (totTsc * 60000ULL) : 0;
    uint64_t dynMs = totTsc ? (pp_t_dyn * winUs) / (totTsc * 60000ULL) : 0;
    uint64_t cfMs = totTsc ? (prof_cf_t * winUs) / (totTsc * 60000ULL) : 0;
    uint64_t shMs = totTsc ? (prof_sh_t * winUs) / (totTsc * 60000ULL) : 0;
    uint64_t stMs = totTsc ? (prof_st_t * winUs) / (totTsc * 60000ULL) : 0;
    uint64_t qrMs = totTsc ? (prof_qr_t * winUs) / (totTsc * 60000ULL) : 0;
    DbgPrint("[PROG-PROF] res=%llums spec=%llums | hit=%llums(%u) miss=%llums(%u) dyn=%llums(%u) packed=%lluK_v/%lluK_i | dynWhy=[nonIdx=%u up=%u inst=%u dynIB=%u seenIB=%u dynVB=%u seenVB=%u] | cf=%llums(%u) sh=%llums(%u) st=%llums(%u) qr=%llums(%u)\n",
             (unsigned long long)resMs, (unsigned long long)spcMs,
             (unsigned long long)hitMs, pp_n_hit/60, (unsigned long long)misMs, pp_n_miss/60,
             (unsigned long long)dynMs, pp_n_dyn/60,
             (unsigned long long)(pp_vtx_packed/60000ULL), (unsigned long long)(pp_idx_packed/60000ULL),
             pp_dyn_r[0]/60, pp_dyn_r[1]/60, pp_dyn_r[2]/60, pp_dyn_r[3]/60, pp_dyn_r[4]/60, pp_dyn_r[5]/60, pp_dyn_r[6]/60,
             (unsigned long long)cfMs, prof_cf_n/60, (unsigned long long)shMs, prof_sh_n/60,
             (unsigned long long)stMs, prof_st_n/60, (unsigned long long)qrMs, prof_qr_n/60);
    pp_t_res = pp_t_spec = pp_t_hit = pp_t_miss = pp_t_dyn = 0;
    pp_n_hit = pp_n_miss = pp_n_dyn = 0;
    for (int i = 0; i < 8; ++i) pp_dyn_r[i] = 0;
    pp_vtx_packed = pp_idx_packed = 0;
    prof_cf_t = prof_sh_t = prof_st_t = prof_qr_t = 0;
    prof_cf_n = prof_sh_n = prof_st_n = prof_qr_n = 0;
}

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
    struct Geometry *geometry;
    struct Geometry candidate; // candidate has the key of the last draw.
    uint64_t *seenGeo; // 2-hit cross-frame admission filter for geometry leases
    uint32_t *seenFrame;
    uint32_t *curFramePtr;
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
    .packedIndices = packedIndices, .packedNumbers = packedNumbers, .packedSlots = packedSlots,
    .geometry = geometryTable, .seenGeo = seenGeo, .seenFrame = seenFrame, .curFramePtr = &currentGeoFrame
};

int64_t ProgramIndexHash64(int64_t elements) {
    const uint8_t *p = (const uint8_t *)(uintptr_t)state.indexData;
    size_t bytes = (size_t)elements * (size_t)state.indexSize;
    uint64_t h = 0x517cc1b727220a95ULL ^ (uint64_t)bytes;
    while (bytes >= 8) {
        uint64_t w;
        __builtin_memcpy(&w, p, 8);
        h = (h ^ w) * 0x9e3779b97f4a7c15ULL;
        h ^= h >> 29;
        p += 8;
        bytes -= 8;
    }
    while (bytes > 0) {
        h = (h ^ *p++) * 0x9e3779b97f4a7c15ULL;
        bytes--;
    }
    return (int64_t)(h | 0x8000000000000000ULL);
}
int64_t ProgramAdmitGeo(int64_t hash) {
    uint64_t h = (uint64_t)hash;
    uint32_t idx = (uint32_t)(h & 4095u);
    if (seenGeo[idx] == h && seenGeoFrame[idx] != 0u && seenGeoFrame[idx] != currentGeoFrame) return 1;
    if (seenGeo[idx] != h) {
        seenGeo[idx] = h;
        seenGeoFrame[idx] = currentGeoFrame;
    }
    return 0;
}
int64_t ProgramPackIndexedFast(int64_t unused) {
    (void)unused;
    const int64_t kind = state.drawType;
    const int64_t triangles = state.drawCount;
    const int64_t inputs = state.inputCount;
    const int64_t idxSize = state.indexSize;
    const uint8_t *idxData = (const uint8_t *)(uintptr_t)state.indexData;
    const int64_t drawStart = state.drawStart;
    const int64_t drawBase = state.drawBase;
    const int64_t drawLow = state.drawLow;
    const int64_t drawHigh = drawLow + state.drawVertices;
    const int64_t strideF = inputs * 4;
    float *const vtxBase = (float *)state.vertices;
    uint32_t *const pSlots = state.packedSlots;
    int64_t *const pNums = state.packedNumbers;
    uint32_t *dstIdx = state.packedIndices;
    int64_t count = 0;

    if (kind == 4 && idxSize == 2) {
        const uint16_t *i16 = (const uint16_t *)idxData;
        const int64_t corners = triangles * 3;
        for (int64_t e = 0; e < corners; ++e) {
            int64_t raw = (int64_t)i16[e];
            if (raw < drawLow || raw >= drawHigh) return (int64_t)(int32_t)D3DERR_INVALIDCALL;
            int64_t v = drawBase + raw;
            if (v < 0) return (int64_t)(int32_t)D3DERR_INVALIDCALL;
            uint32_t slot = (uint32_t)(v & (PackSlots - 1));
            uint32_t known = pSlots[slot];
            if ((int64_t)known < count && pNums[known] == v) {
                dstIdx[e] = known;
            } else {
                float *out = vtxBase + count * strideF;
                for (int64_t i = 0; i < inputs; ++i) {
                    int64_t off = v * state.sources[i].stride;
                    if (off > state.sources[i].room) return (int64_t)(int32_t)D3DERR_INVALIDCALL;
                    fast_fetch_elem(state.sources[i].type, (const uint8_t *)(uintptr_t)state.sources[i].address + off, out + i * 4);
                }
                pNums[count] = v;
                pSlots[slot] = (uint32_t)count;
                dstIdx[e] = (uint32_t)count;
                count++;
            }
        }
        state.packedVertexCount = count;
        state.packedIndexCount = (count == corners) ? 0 : corners;
        return 0;
    }

    for (int64_t t = 0; t < triangles; ++t) {
        for (int64_t c = 0; c < 3; ++c) {
            int64_t elem = fast_corner_elem(kind, t, c);
            int64_t v;
            if (idxSize == 0) {
                v = drawStart + elem;
            } else {
                int64_t raw = (idxSize == 2) ? (int64_t)((const uint16_t *)idxData)[elem]
                                             : (int64_t)((const uint32_t *)idxData)[elem];
                if (raw < drawLow || raw >= drawHigh) return (int64_t)(int32_t)D3DERR_INVALIDCALL;
                v = drawBase + raw;
                if (v < 0) return (int64_t)(int32_t)D3DERR_INVALIDCALL;
            }
            uint32_t slot = (uint32_t)(v & (PackSlots - 1));
            uint32_t known = pSlots[slot];
            if ((int64_t)known < count && pNums[known] == v) {
                *dstIdx++ = known;
            } else {
                float *out = vtxBase + count * strideF;
                for (int64_t i = 0; i < inputs; ++i) {
                    int64_t off = v * state.sources[i].stride;
                    if (off > state.sources[i].room) return (int64_t)(int32_t)D3DERR_INVALIDCALL;
                    fast_fetch_elem(state.sources[i].type, (const uint8_t *)(uintptr_t)state.sources[i].address + off, out + i * 4);
                }
                pNums[count] = v;
                pSlots[slot] = (uint32_t)count;
                *dstIdx++ = (uint32_t)count;
                count++;
            }
        }
    }
    const int64_t corners = triangles * 3;
    state.packedVertexCount = count;
    state.packedIndexCount = (count == corners) ? 0 : corners;
    return 0;
}
int64_t ProgramPackTrianglesFast(int64_t unused) {
    (void)unused;
    const int64_t kind = state.drawType;
    const int64_t triangles = state.drawCount;
    const int64_t inputs = state.inputCount;
    const int64_t drawStart = state.drawStart;
    const int64_t strideF = inputs * 4;
    float *out = (float *)state.vertices;
    for (int64_t t = 0; t < triangles; ++t) {
        for (int64_t c = 0; c < 3; ++c) {
            int64_t v = drawStart + fast_corner_elem(kind, t, c);
            for (int64_t i = 0; i < inputs; ++i) {
                int64_t off = v * state.sources[i].stride;
                if (off > state.sources[i].room) return (int64_t)(int32_t)D3DERR_INVALIDCALL;
                fast_fetch_elem(state.sources[i].type, (const uint8_t *)(uintptr_t)state.sources[i].address + off, out + i * 4);
            }
            out += strideF;
        }
    }
    state.packedVertexCount = triangles * 3;
    state.packedIndexCount = 0;
    return 0;
}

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
AT(struct State, candidate, 9968);
AT(struct State, seenGeo, 10720);
AT(struct State, seenFrame, 10728);
AT(struct State, curFramePtr, 10736);
AT(struct State, shaderGen, 10744);
AT(struct State, lastValidVs, 10752);
AT(struct State, lastValidPs, 10760);
AT(struct State, lastResVs, 10768);
AT(struct State, lastResDecl, 10776);
AT(struct State, lastResFvf, 10784);
AT(struct State, lastResCount, 10792);
AT(struct State, lastResElems, 10800);
AT(struct State, lastResRegs, 10928);
_Static_assert(sizeof(struct State) == 10992, "state");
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

static D3DQUERYTYPE WINAPI queryType(Query *self)
{
    const struct Object *o = (const struct Object *)self;
    return o->offset == (int64_t)D3DQUERYTYPE_OCCLUSION ? D3DQUERYTYPE_OCCLUSION : D3DQUERYTYPE_EVENT;
}
static DWORD WINAPI queryDataSize(Query *self)
{
    const struct Object *o = (const struct Object *)self;
    return o->offset == (int64_t)D3DQUERYTYPE_OCCLUSION ? (DWORD)sizeof(DWORD) : (DWORD)sizeof(BOOL);
}

// Present already synchronizes each frame; avoid redundant mid-frame D3d9Drain stalls on EVENT queries.
static uint32_t d3d9_evt_issues = 0, d3d9_occ_issues = 0;
static HRESULT WINAPI queryIssue(Query *self, DWORD flags)
{
    uint64_t t0 = prog_tsc();
    const struct Object *o = (const struct Object *)self;
    if (o->offset == (int64_t)D3DQUERYTYPE_OCCLUSION) d3d9_occ_issues++;
    else d3d9_evt_issues++;
    HRESULT hr = D3d9ProgramIssue(P(self), U(flags), I(D3D_OK));
    prof_qr_t += prog_tsc() - t0; prof_qr_n++;
    return hr;
}
uint32_t d3d9_get_evt_issues(void) { return d3d9_evt_issues; }
uint32_t d3d9_get_occ_issues(void) { return d3d9_occ_issues; }

static HRESULT WINAPI queryData(Query *self, void *data, DWORD size, DWORD flags)
{
    uint64_t t0 = prog_tsc();
    HRESULT hr = D3d9ProgramGetData(P(self), P(data), U(size), U(flags));
    prof_qr_t += prog_tsc() - t0; prof_qr_n++;
    return hr;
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
    uint64_t t0 = prog_tsc();
    NOT_RECORDED();
    HRESULT hr = D3d9ProgramSetStream(S, D3d9State(), U(stream), P(buffer), U(offset), U(stride));
    prof_st_t += prog_tsc() - t0; prof_st_n++;
    return hr;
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
    uint64_t t0 = prog_tsc();
    NOT_RECORDED();
    HRESULT hr = D3d9ProgramSetDeclaration(S, D3d9State(), P(declaration));
    prof_sh_t += prog_tsc() - t0; prof_sh_n++;
    return hr;
}

HRESULT WINAPI ProgramGetVertexDeclaration(Device *, Declaration **out)
{
    return (HRESULT)settle(D3d9ProgramGetBinding(S, KindDeclaration, P(out)));
}

extern unsigned long __cdecl DbgPrint(const char *fmt, ...);

HRESULT WINAPI ProgramCreateQuery(Device *, D3DQUERYTYPE type, Query **out)
{
    static uint32_t occCount = 0;
    if (type == D3DQUERYTYPE_OCCLUSION && occCount++ < 8)
        DbgPrint("[D3D9] CreateQuery(OCCLUSION) #%u out=%p\n", occCount, out);
    return (HRESULT)settle(D3d9ProgramCreateQuery(S, U(type), P(out)));
}

#define CONSTANTS(stage, suffix, type, registers) \
    HRESULT WINAPI ProgramSet##stage##ShaderConstant##suffix(Device *, UINT start, const type *data, UINT count) \
    { \
        uint64_t t0 = prog_tsc(); \
        NOT_RECORDED(); \
        const UINT limit = (UINT)(sizeof registers / sizeof *registers); \
        if (!data || start >= limit || count > limit - start) return D3DERR_INVALIDCALL; \
        if (count) __builtin_memcpy((char *)(registers) + (size_t)start * sizeof *registers, data, (size_t)count * sizeof *registers); \
        prof_cf_t += prog_tsc() - t0; prof_cf_n++; \
        return D3D_OK; \
    } \
    HRESULT WINAPI ProgramGet##stage##ShaderConstant##suffix(Device *, UINT start, type *out, UINT count) \
    { \
        if (D3d9Pure()) return D3DERR_INVALIDCALL; \
        const UINT limit = (UINT)(sizeof registers / sizeof *registers); \
        if (!out || start >= limit || count > limit - start) return D3DERR_INVALIDCALL; \
        if (count) __builtin_memcpy(out, (const char *)(registers) + (size_t)start * sizeof *registers, (size_t)count * sizeof *registers); \
        return D3D_OK; \
    }
static uint32_t d3d9_vs_ok = 0, d3d9_vs_fail = 0, d3d9_ps_ok = 0, d3d9_ps_fail = 0, d3d9_ps2x_ok = 0, d3d9_big_sh = 0;
uint32_t d3d9_get_ps_ok(void) { return d3d9_ps_ok; }
uint32_t d3d9_get_ps_fail(void) { return d3d9_ps_fail; }
uint32_t d3d9_get_vs_ok(void) { return d3d9_vs_ok; }
uint32_t d3d9_get_vs_fail(void) { return d3d9_vs_fail; }
static void d3d9_diag_shader(const char *tag, uint32_t idx, HRESULT hr, DWORD origVer, const DWORD *code)
{
    if (!code) return;
    UINT n = 1, hasVol = 0, hasCube = 0, hasTexldb = 0, hasOc1 = 0, hasCent = 0, maxOp = 0;
    UINT maxTemp = 0, maxConst = 0, maxSrcMod = 0, hasRel = 0, hasPred = 0, hasFlow = 0, badMask = 0, badDstMod = 0;
    UINT nInst = 0;
    DWORD firstSusOp = 0, firstSusPos = 0, firstSusTok0 = 0, firstSusTok1 = 0, firstSusTok2 = 0;
    while (n < 4096) {
        UINT pos = n;
        DWORD tok = code[n++];
        DWORD op = tok & 0xFFFFu;
        if (op == 0xFFFFu) break;
        if (op == 0xFFFEu) { n += (tok >> 16) & 0x7FFFu; continue; }
        UINT len = (tok >> 24) & 15u;
        if (tok & 0x10000000u) hasPred++;
        if (op == 25u || op == 26u || op == 27u || op == 38u || op == 40u || op == 41u) hasFlow++;
        if (op == 31u && len == 2u && n + 1 < 4096) {
            DWORD info = code[n], dst = code[n + 1];
            DWORD rtype = ((dst >> 28) & 7u) | (((dst >> 8) & 0x18u));
            if (rtype == 10u) {
                DWORD tt = (info >> 27) & 15u;
                if (tt == 4u) hasVol++;
                if (tt == 3u) hasCube++;
            }
            if (dst & 0x400000u) hasCent++;
        } else {
            if (op != 81u && op != 47u && op != 48u) nInst++;
            if (op == 66u && ((tok >> 16) & 255u) == 2u) hasTexldb++;
            if (len >= 1u && n < 4096) {
                DWORD dst = code[n];
                DWORD rtype = ((dst >> 28) & 7u) | (((dst >> 8) & 0x18u));
                DWORD rnum = dst & 0x7FFu;
                if (rtype == 0u && rnum > maxTemp) maxTemp = rnum;
                if (rtype == 2u && rnum > maxConst) maxConst = rnum;
                if (rtype == 8u && rnum >= 1u) hasOc1++;
                if (rtype == 8u && ((dst >> 16) & 15u) != 15u) badMask++;
                if (dst & 0xFC00000u) badDstMod++;
                if (dst & 0x2000u) hasRel++;
                for (UINT k = 1; k < len && n + k < 4096; ++k) {
                    DWORD src = code[n + k];
                    DWORD stype = ((src >> 28) & 7u) | (((src >> 8) & 0x18u));
                    DWORD snum = src & 0x7FFu;
                    DWORD smod = (src >> 24) & 15u;
                    if (stype == 0u && snum > maxTemp) maxTemp = snum;
                    if (stype == 2u && snum > maxConst) maxConst = snum;
                    if (smod > maxSrcMod) maxSrcMod = smod;
                    if (src & 0x2000u) hasRel++;
                    if (!firstSusOp && (smod > 1u || (stype == 0u && snum >= 12u) || (stype == 2u && snum >= 32u))) {
                        firstSusOp = op; firstSusPos = pos;
                        firstSusTok0 = tok; firstSusTok1 = dst; firstSusTok2 = src;
                    }
                }
                if (!firstSusOp && ((rtype == 0u && rnum >= 12u) || (rtype == 2u && rnum >= 32u) || (dst & 0xFC00000u) || (op >= 82u))) {
                    firstSusOp = op; firstSusPos = pos;
                    firstSusTok0 = tok; firstSusTok1 = dst; firstSusTok2 = (len >= 2u ? code[n+1] : 0u);
                }
            }
            if (op > maxOp) maxOp = op;
        }
        n += len;
    }
    DbgPrint("[D3D9] %s FAIL #%u origVer=0x%08x hr=0x%08x dw=%u failByte=%lld inst=%u vol=%u cube=%u tldb=%u oc1=%u cent=%u maxOp=%u\n",
             tag, idx, origVer, (unsigned)hr, n, (long long)state.drawStart, nInst, hasVol, hasCube, hasTexldb, hasOc1, hasCent, maxOp);
    if (hasVol == 0 && idx <= 4) {
        UINT failDw = (UINT)(state.drawStart / 4);
        UINT s0 = failDw > 24 ? failDw - 24 : 0;
        UINT s1 = failDw + 8 < n ? failDw + 8 : n;
        DbgPrint("[D3D9]   sh#%u around failDw=%u (range %u..%u):\n", idx, failDw, s0, s1);
        for (UINT k = s0; k < s1; k += 4) {
            DbgPrint("[D3D9]     @%u: %08x %08x %08x %08x\n", k,
                     k < n ? code[k] : 0u, k + 1 < n ? code[k + 1] : 0u,
                     k + 2 < n ? code[k + 2] : 0u, k + 3 < n ? code[k + 3] : 0u);
        }
    }
}
void ProgramDiagState(void)
{
    struct Object *vs = (struct Object *)(uintptr_t)state.vertexShader;
    struct Object *ps = (struct Object *)(uintptr_t)state.pixelShader;
    struct Object *dl = (struct Object *)(uintptr_t)state.declaration;
    DbgPrint("[D3D9]   ProgState vs=%p(len=%lld,in=0x%llx,out=0x%llx) ps=%p(len=%lld,in=0x%llx,samp=0x%llx) decl=%p(in=%lld,cnt=%lld) freq0=0x%x\n",
             (void *)vs, vs ? (long long)vs->length : 0LL, vs ? (unsigned long long)vs->inputs : 0ULL, vs ? (unsigned long long)vs->outputs : 0ULL,
             (void *)ps, ps ? (long long)ps->length : 0LL, ps ? (unsigned long long)ps->inputs : 0ULL, ps ? (unsigned long long)ps->samplers : 0ULL,
             (void *)dl, dl ? (long long)dl->inputs : 0LL, dl ? (long long)dl->count : 0LL,
             state.frequencies[0]);
}
static uint32_t d3d9_shader_dwords(const DWORD *code)
{
    if (!code) return 0;
    UINT n = 1;
    while (n < 16384) {
        DWORD tok = code[n++];
        if ((tok & 0xFFFFu) == 0xFFFFu) return n;
        if ((tok & 0xFFFFu) == 0xFFFEu) n += (tok >> 16) & 0x7FFFu;
    }
    return n;
}
static DWORD d3d9_sm2x_scratch[4096];
static const DWORD *d3d9_normalize_sm2x(const DWORD *code)
{
    if (!code) return code;
    DWORD ver = code[0];
    if (ver != 0xffff0201u && ver != 0xfffe0201u) return code;
    d3d9_sm2x_scratch[0] = (ver & 0xFFFF0000u) | 0x0200u;
    UINT n = 1;
    while (n < 4095) {
        DWORD tok = code[n];
        d3d9_sm2x_scratch[n++] = tok;
        if ((tok & 0xFFFFu) == 0xFFFFu) return d3d9_sm2x_scratch;
        if ((tok & 0xFFFFu) == 0xFFFEu) {
            UINT c = (tok >> 16) & 0x7FFFu;
            if (n + c >= 4096) return code;
            for (UINT k = 0; k < c; ++k) { d3d9_sm2x_scratch[n] = code[n]; ++n; }
        }
    }
    return code;
}
#define STAGE(stage, type, floats, ints, bools) \
    HRESULT WINAPI ProgramCreate##stage##Shader(Device *, const DWORD *code, type **out) \
    { \
        const DWORD *useCode = d3d9_normalize_sm2x(code); \
        uint32_t dwords = d3d9_shader_dwords(useCode); \
        HRESULT hr = (HRESULT)settle(D3d9ProgramCreateShader(S, Kind##stage##Shader, P(useCode), P(out))); \
        uint32_t ver = code ? code[0] : 0; \
        if (SUCCEEDED(hr) && dwords > 350 && d3d9_big_sh < 20) { \
            d3d9_big_sh++; \
            DbgPrint("[D3D9] BigShader #%u stage=%s ver=0x%08x dwords=%u\n", d3d9_big_sh, #stage, ver, dwords); \
        } \
        if (Kind##stage##Shader == KindVertexShader) { \
            if (SUCCEEDED(hr)) { d3d9_vs_ok++; if (d3d9_vs_ok <= 5 || (d3d9_vs_ok % 50) == 0) DbgPrint("[D3D9] CreateVS #%u ver=0x%08x OK\n", d3d9_vs_ok, ver); } \
            else { d3d9_vs_fail++; if (d3d9_vs_fail <= 12) d3d9_diag_shader("CreateVS", d3d9_vs_fail, hr, ver, useCode); } \
        } else { \
            if (SUCCEEDED(hr)) { \
                d3d9_ps_ok++; \
                if (ver == 0xffff0201u) d3d9_ps2x_ok++; \
                if (d3d9_ps_ok <= 5 || (d3d9_ps_ok % 50) == 0) DbgPrint("[D3D9] CreatePS #%u ver=0x%08x OK (ps2x=%u)\n", d3d9_ps_ok, ver, d3d9_ps2x_ok); \
            } else { \
                d3d9_ps_fail++; \
                if (d3d9_ps_fail <= 16) d3d9_diag_shader("CreatePS", d3d9_ps_fail, hr, ver, useCode); \
            } \
        } \
        return hr; \
    } \
    HRESULT WINAPI ProgramSet##stage##Shader(Device *, type *shader) \
    { \
        uint64_t t0 = prog_tsc(); \
        NOT_RECORDED(); \
        HRESULT hr = D3d9ProgramSetShader(S, Kind##stage##Shader, P(shader)); \
        prof_sh_t += prog_tsc() - t0; prof_sh_n++; \
        return hr; \
    } \
    HRESULT WINAPI ProgramGet##stage##Shader(Device *, type **out) \
    { return (HRESULT)settle(D3d9ProgramGetBinding(S, Kind##stage##Shader, P(out))); } \
    CONSTANTS(stage, F, float, floats) \
    CONSTANTS(stage, I, int, ints) \
    CONSTANTS(stage, B, BOOL, bools)

STAGE(Vertex, VertexShader, state.vertexF, state.vertexI, state.vertexB)
STAGE(Pixel, PixelShader, state.pixelF, state.pixelI, state.pixelB)
