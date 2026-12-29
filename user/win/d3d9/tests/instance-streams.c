// Instancing consumer, written against the SDK's Direct3D 9 headers: indexed draws that take
// geometry from stream 0, and a translation and a color per instance from streams 1 and 15.
//
// This runs with Wine's builtin d3d9.dll and then with ours, as sm2.c does. Standard output belongs
// to the protocol of blit-submit.c, so all messages go to standard error. The first failure ends the
// program with status 1. Lines with "measured" are what a call did, whether or not that is checked.
//
// With PIPELINE_NATIVE, for scripts/d3d_diff/capture.sh, it needs no C runtime and leaves out only
// main, the messages and the readback. PipelineTest returns 0, or the line of the first check that
// failed. It presents the same scene twice, before and after a Reset; "expected" below describes it.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>
#include <stddef.h>
#ifndef PIPELINE_NATIVE
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#endif

int PipelineTest(HWND window);

enum { Width = 256, Height = 128, Streams = 16, PlaceStream = 1, TintStream = 15 };
#define COUNT(a) (sizeof(a) / sizeof *(a))
#define INDEXED(count) ((UINT)D3DSTREAMSOURCE_INDEXEDDATA | (count))
#define INSTANCED(divisor) ((UINT)D3DSTREAMSOURCE_INSTANCEDATA | (divisor))

static IDirect3D9 *d3d;
static IDirect3DDevice9 *device;

#ifdef PIPELINE_NATIVE
static const BOOL builtin = FALSE;
#define NOTE(...) ((void)0)
static void begin(const char *name) { (void)name; }
#else
static BOOL builtin;
static const char *step = "start";
#define NOTE(...) ((void)fprintf(stderr, "instance-streams.c: " __VA_ARGS__))

static void begin(const char *name)
{
    step = name;
    NOTE("%s: %s\n", builtin ? "builtin" : "ours", step);
}
#endif

// Every function that can fail returns 0 or the line of the check. The program ends then, so
// nothing is cleaned up.
static int failure(int line, const char *what, HRESULT got, HRESULT wanted)
{
#ifdef PIPELINE_NATIVE
    (void)what, (void)got, (void)wanted;
#else
    fprintf(stderr, "instance-streams.c:%d: %s: %s: %s: got %08lx, want %08lx\n", line, builtin ? "builtin" : "ours",
            step, what, (DWORD)got, (DWORD)wanted);
#endif
    return line;
}
#define EXPECT(what, call, wanted) \
    do { \
        const HRESULT result_ = (call); \
        if (result_ != (wanted)) return failure(__LINE__, what, result_, wanted); \
    } while (0)
#define OK(call) EXPECT(#call, call, D3D_OK)
#define INVALID(call) EXPECT(#call, call, D3DERR_INVALIDCALL)
#define CHECK(condition) EXPECT(#condition, (condition) ? D3D_OK : E_FAIL, D3D_OK)
#define RUN(test) do { const int line_ = (test); if (line_) return line_; } while (0)

// --- shaders --------------------------------------------------------------------------------

static const DWORD vertexCode[] = {
    0xfffe0300,                                     // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
    0x0200001f, 0x80000005, 0x900f0001,             // dcl_texcoord v1
    0x0200001f, 0x8000000a, 0x900f0002,             // dcl_color v2
    0x0200001f, 0x80000000, 0xe00f0000,             // dcl_position o0
    0x0200001f, 0x8000000a, 0xe00f0001,             // dcl_color o1
    0x02000001, 0x800f0000, 0x90e40001,             // mov r0, v1 (an instruction can read only one v#)
    0x03000002, 0xe00f0000, 0x90e40000, 0x80e40000, // add o0, v0, r0
    0x02000001, 0xe00f0001, 0x90e40002,             // mov o1, v2
    0x0000ffff                                      // end
};
static const DWORD pixelCode[] = {
    0xffff0300,                         // ps_3_0
    0x0200001f, 0x8000000a, 0x900f0000, // dcl_color v0
    0x02000001, 0x800f0800, 0x90e40000, // mov oC0, v0
    0x0000ffff                          // end
};

// --- buffers --------------------------------------------------------------------------------

// All strides are padded, and differ. The guards are NaNs, and nearly transparent as colors.
#define GUARD 0x7fc00000
typedef struct { DWORD before; float position[4]; DWORD after; } Corner;
typedef struct { float translation[4]; DWORD after[3]; } Place;
typedef struct { DWORD before; D3DCOLOR color; DWORD after; } Tint;

// Bytes before element 0 of each buffer. None is a multiple of its stride.
enum { CornerLead = 20, PlaceLead = 12, TintLead = 8 };
#define CORNERS(n) (CornerLead + (n) * (UINT)sizeof(Corner))
#define PLACES(n) (PlaceLead + (n) * (UINT)sizeof(Place))
#define TINTS(n) (TintLead + (n) * (UINT)sizeof(Tint))

// Elements 0 to 2 of each buffer are bait: only a wrong or a refused draw reads them. The plain
// draw reads elements 3 to 6 of all three. The places of draw C and its tints end their buffers.
// The expanded elements repeat those that advance every 2 instances; see drawScene.
enum {
    BaitPlace = 0, PlainPlace = 3, ExpandedPlaceC = 7, PlaceA = 12, PlaceB = 18, PlaceC = 23, PlaceCount = 26,
    BaitTint = 0, PlainTint = 3, ExpandedTintAB = 7, TintAB = 13, TintC = 16, TintCount = 21,
    CornerCount = 19, IndexCount = 15
};
#define BAIT 0xffff00ff

static const struct { int left, top; } places[PlaceCount] = {
    {8, 100}, {48, 104}, {88, 98},                               // bait, on background
    {200, 100}, {200, 100}, {200, 100}, {200, 100},              // plain: one for each vertex
    {20, 70}, {20, 70}, {80, 74}, {80, 74}, {140, 68},           // C, expanded for 5 instances
    {8, 6}, {46, 9}, {84, 5}, {122, 8}, {160, 4}, {198, 7},      // A
    {12, 36}, {52, 40}, {92, 35}, {132, 39}, {172, 37},          // B
    {20, 70}, {80, 74}, {140, 68}                                // C
};
static const D3DCOLOR tints[TintCount] = {
    BAIT, BAIT, BAIT,
    0xffe0e0e0, 0xffe0e0e0, 0xffe0e0e0, 0xffe0e0e0,              // plain
    0xffd04020, 0xffd04020, 0xff20b050, 0xff20b050, 0xff3060e0, 0xff3060e0, // A and B, expanded for 6 instances
    0xffd04020, 0xff20b050, 0xff3060e0,                          // A and B
    0xff806010, 0xfff0c030, 0xff108080, 0xff30e0d0, 0xffa050f0   // C
};

// The first index of a quad is MinVertexIndex, not 0. Quad geometry starts at vertex base + lowest.
struct Quad { INT base; UINT lowest, start; int width, height; };
static const struct Quad plainQuad = {2, 1, 9, 40, 16}; // vertices 3 to 6
static const struct Quad quadA = {5, 2, 3, 24, 16};     // 7 to 10
static const struct Quad quadB = {10, 1, 9, 16, 20};    // 11 to 14
static const struct Quad quadC = {13, 2, 3, 32, 12};    // 15 to 18
static const WORD indices[IndexCount] = {
    0, 0, 0,          // skipped by StartIndexLocation
    2, 3, 4, 4, 3, 5, // from 3
    1, 2, 3, 3, 2, 4  // from 9
};

static struct {
    IDirect3DVertexBuffer9 *corners, *places, *tints;
    IDirect3DIndexBuffer9 *indices;
    IDirect3DVertexDeclaration9 *declaration;
    IDirect3DVertexShader9 *vertex;
    IDirect3DPixelShader9 *pixel;
} objects;

static int createVertices(const void *data, UINT lead, UINT size, IDirect3DVertexBuffer9 **buffer)
{
    void *bytes = NULL;
    OK(IDirect3DDevice9_CreateVertexBuffer(device, lead + size, D3DUSAGE_WRITEONLY, 0, D3DPOOL_MANAGED, buffer, NULL));
    CHECK(*buffer);
    OK(IDirect3DVertexBuffer9_Lock(*buffer, 0, 0, &bytes, 0));
    CHECK(bytes);
    __builtin_memset(bytes, 0xcc, lead);
    __builtin_memcpy((BYTE *)bytes + lead, data, size);
    OK(IDirect3DVertexBuffer9_Unlock(*buffer));
    return 0;
}

static void putQuad(Corner *corners, const struct Quad *quad)
{
    for (int i = 0; i < 4; ++i)
        corners[quad->base + (int)quad->lowest + i] = (Corner){
            GUARD, {i & 1 ? 2.f * (float)quad->width / Width : 0.f, i & 2 ? -2.f * (float)quad->height / Height : 0.f,
                    .5f, 1.f}, GUARD
        };
}

static int createObjects(void)
{
    static const D3DVERTEXELEMENT9 elements[] = {
        {0, offsetof(Corner, position), D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
        {PlaceStream, offsetof(Place, translation), D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_TEXCOORD, 0},
        {TintStream, offsetof(Tint, color), D3DDECLTYPE_D3DCOLOR, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_COLOR, 0},
        D3DDECL_END()
    };
    Corner corner[CornerCount];
    Place place[PlaceCount];
    Tint tint[TintCount];
    void *bytes = NULL;

    // Vertices 0 to 2 cover the whole target, wherever they are placed.
    for (int i = 0; i < 3; ++i)
        corner[i] = (Corner){GUARD, {i == 1 ? 12.f : -4.f, i == 2 ? 12.f : -4.f, .5f, 1.f}, GUARD};
    putQuad(corner, &plainQuad);
    putQuad(corner, &quadA);
    putQuad(corner, &quadB);
    putQuad(corner, &quadC);
    // Pixel centers are at integers, so an edge half a pixel before the first one is as far as
    // possible from all centers. With these dimensions, every coordinate and sum is exact.
    for (int i = 0; i < PlaceCount; ++i)
        place[i] = (Place){
            {(float)(2 * places[i].left - 1) / Width - 1.f, 1.f - (float)(2 * places[i].top - 1) / Height, 0.f, 0.f},
            {GUARD, GUARD, GUARD}
        };
    for (int i = 0; i < TintCount; ++i) tint[i] = (Tint){GUARD, tints[i], GUARD};

    RUN(createVertices(corner, CornerLead, sizeof corner, &objects.corners));
    RUN(createVertices(place, PlaceLead, sizeof place, &objects.places));
    RUN(createVertices(tint, TintLead, sizeof tint, &objects.tints));
    OK(IDirect3DDevice9_CreateIndexBuffer(device, sizeof indices, D3DUSAGE_WRITEONLY, D3DFMT_INDEX16, D3DPOOL_MANAGED,
                                          &objects.indices, NULL));
    OK(IDirect3DIndexBuffer9_Lock(objects.indices, 0, 0, &bytes, 0));
    CHECK(bytes);
    __builtin_memcpy(bytes, indices, sizeof indices);
    OK(IDirect3DIndexBuffer9_Unlock(objects.indices));
    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &objects.declaration));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &objects.vertex));
    OK(IDirect3DDevice9_CreatePixelShader(device, pixelCode, &objects.pixel));
    return 0;
}

// --- stream state ---------------------------------------------------------------------------

static int checkFrequency(UINT stream, UINT wanted)
{
    UINT value = ~wanted;
    OK(IDirect3DDevice9_GetStreamSourceFreq(device, stream, &value));
    if (value != wanted) NOTE("stream %u: frequency %08x, want %08x\n", stream, value, wanted);
    CHECK(value == wanted);
    return 0;
}

static int setFrequency(UINT stream, UINT value)
{
    OK(IDirect3DDevice9_SetStreamSourceFreq(device, stream, value));
    return checkFrequency(stream, value);
}

// All sixteen, so that a setting that reaches another stream shows.
static int checkFrequencies(UINT corners, UINT place, UINT tint)
{
    for (UINT i = 0; i < Streams; ++i)
        RUN(checkFrequency(i, i == 0 ? corners : i == PlaceStream ? place : i == TintStream ? tint : 1));
    return 0;
}

static int setFrequencies(UINT corners, UINT place, UINT tint)
{
    RUN(setFrequency(0, corners));
    RUN(setFrequency(PlaceStream, place));
    return setFrequency(TintStream, tint);
}

static int checkStream(UINT stream, IDirect3DVertexBuffer9 *wanted, UINT wantedOffset, UINT wantedStride)
{
    IDirect3DVertexBuffer9 *buffer = (void *)1;
    UINT offset = ~wantedOffset, stride = ~wantedStride;
    OK(IDirect3DDevice9_GetStreamSource(device, stream, &buffer, &offset, &stride));
    if (buffer != wanted || offset != wantedOffset || stride != wantedStride)
        NOTE("stream %u: buffer %p, offset %u, stride %u; want %p, %u, %u\n", stream, (void *)buffer, offset, stride,
             (void *)wanted, wantedOffset, wantedStride);
    CHECK(buffer == wanted && offset == wantedOffset && stride == wantedStride);
    if (buffer) IDirect3DVertexBuffer9_Release(buffer);
    return 0;
}

static int setPlaces(UINT first)
{
    OK(IDirect3DDevice9_SetStreamSource(device, PlaceStream, objects.places, PLACES(first), sizeof(Place)));
    return checkStream(PlaceStream, objects.places, PLACES(first), sizeof(Place));
}

static int setTints(UINT first)
{
    OK(IDirect3DDevice9_SetStreamSource(device, TintStream, objects.tints, TINTS(first), sizeof(Tint)));
    return checkStream(TintStream, objects.tints, TINTS(first), sizeof(Tint));
}

// All sixteen streams and the indices, for ours only: Wine may keep the offset of an unbound stream.
static int checkBindings(UINT firstPlace, UINT firstTint)
{
    IDirect3DIndexBuffer9 *bound = (void *)1;
    for (UINT i = 0; i < Streams; ++i) {
        if (i == 0) RUN(checkStream(i, objects.corners, CORNERS(0), sizeof(Corner)));
        else if (i == PlaceStream) RUN(checkStream(i, objects.places, PLACES(firstPlace), sizeof(Place)));
        else if (i == TintStream) RUN(checkStream(i, objects.tints, TINTS(firstTint), sizeof(Tint)));
        else RUN(checkStream(i, NULL, 0, 0));
    }
    OK(IDirect3DDevice9_GetIndices(device, &bound));
    CHECK(bound == objects.indices);
    IDirect3DIndexBuffer9_Release(bound);
    return 0;
}

// Ours must refuse each with this result, and keep the settings of all streams. Wine's results are
// only measured. It may index its state with a stream that is out of range, so it does not get these.
// Wine also refused 0 without a flag, both flags, and instance data on stream 0, and kept the previous
// value. But it accepted and stored indexed data on stream 1, and a count of 0 with either flag alone.
static int testFrequencies(void)
{
    const UINT both = INDEXED(0) | INSTANCED(0);
    const UINT before[2] = {INDEXED(6), INSTANCED(2)}; // of streams 0 and 1
    const struct { const char *name; UINT stream, value; HRESULT wanted; } cases[] = {
        {"zero", 0, 0, D3DERR_INVALIDCALL},
        {"zero", 1, 0, D3DERR_INVALIDCALL},
        {"instance data on stream 0", 0, INSTANCED(1), D3DERR_INVALIDCALL},
        {"indexed data on another stream", 1, INDEXED(1), D3DERR_INVALIDCALL},
        {"indexed data on another stream", TintStream, INDEXED(3), D3DERR_INVALIDCALL},
        {"both flags", 0, both | 1, D3DERR_INVALIDCALL},
        {"both flags", 1, both | 1, D3DERR_INVALIDCALL},
        {"both flags, count 0", 0, both, D3DERR_INVALIDCALL},
        {"both flags, count 0", 1, both, D3DERR_INVALIDCALL},
        {"indexed data, count 0", 0, INDEXED(0), D3DERR_INVALIDCALL},
        {"instance data, divisor 0", 1, INSTANCED(0), D3DERR_INVALIDCALL},
        {"stream out of range", Streams, 1, D3DERR_INVALIDCALL},
        {"stream out of range", Streams, INSTANCED(1), D3DERR_INVALIDCALL},
        {"stream out of range", ~0u, 1, D3DERR_INVALIDCALL},
        // Valid, but only with software vertex processing, which ours lacks
        {"no flag, above 1", 0, 2, D3DERR_NOTAVAILABLE},
        {"no flag, above 1", 1, 2, D3DERR_NOTAVAILABLE},
        {"no flag, above 1", 1, 3, D3DERR_NOTAVAILABLE},
        {"no flag, above 1", TintStream, 2, D3DERR_NOTAVAILABLE}
    };
    begin("frequency defaults of a new device");
    RUN(checkFrequencies(1, 1, 1));
    begin("frequency setter");
    RUN(setFrequencies(before[0], before[1], 1));
    for (size_t i = 0; i < COUNT(cases); ++i) {
        const UINT stream = cases[i].stream, value = cases[i].value;
        if (stream < Streams) {
            UINT after = 0;
            const HRESULT hr = IDirect3DDevice9_SetStreamSourceFreq(device, stream, value);
            OK(IDirect3DDevice9_GetStreamSourceFreq(device, stream, &after));
            NOTE("%s: measured: %s: set stream %u to %08x: result %08lx, frequency now %08x\n",
                 builtin ? "builtin" : "ours", cases[i].name, stream, value, (DWORD)hr, after);
            if (!builtin) EXPECT(cases[i].name, hr, cases[i].wanted);
        } else if (builtin) {
            NOTE("builtin: %s: set stream %u to %08x: skipped\n", cases[i].name, stream, value);
        } else {
            UINT after = 0x5a5a5a5a;
            const HRESULT hr = IDirect3DDevice9_SetStreamSourceFreq(device, stream, value);
            const HRESULT get = IDirect3DDevice9_GetStreamSourceFreq(device, stream, &after);
            NOTE("ours: measured: %s: set stream %u to %08x: result %08lx; get: result %08lx, output %08x\n",
                 cases[i].name, stream, value, (DWORD)hr, (DWORD)get, after);
            EXPECT(cases[i].name, hr, cases[i].wanted);
            EXPECT("GetStreamSourceFreq out of range", get, D3DERR_INVALIDCALL);
            CHECK(after == 0x5a5a5a5a);
        }
        if (!builtin) RUN(checkFrequencies(before[0], before[1], 1));
        // Wine may have accepted the value.
        RUN(setFrequencies(before[0], before[1], 1));
        RUN(checkFrequencies(before[0], before[1], 1));
    }
    return setFrequencies(1, 1, 1);
}

// --- drawing --------------------------------------------------------------------------------

static HRESULT drawQuad(const struct Quad *quad)
{
    return IDirect3DDevice9_DrawIndexedPrimitive(device, D3DPT_TRIANGLELIST, quad->base, quad->lowest, 4, quad->start, 2);
}

// For ours only, as Wine passes such draws on to OpenGL. Each would paint something if any of its
// instances were drawn: the bait tint on earlier panels, or a panel on background.
static int testRefusedDraws(void)
{
    void *bytes = NULL;
    begin("refused: places end before the last of 7 instances");
    RUN(setPlaces(PlaceC)); // Three places, for up to six instances
    RUN(setTints(BaitTint));
    RUN(setFrequencies(INDEXED(7), INSTANCED(2), INSTANCED(1)));
    INVALID(drawQuad(&quadC));
    OK(IDirect3DDevice9_TestCooperativeLevel(device));

    begin("refused: tints end before the last of 6 instances");
    RUN(setPlaces(BaitPlace));
    RUN(setTints(TintC)); // Five tints
    RUN(setFrequency(0, INDEXED(6)));
    INVALID(drawQuad(&quadC));
    OK(IDirect3DDevice9_TestCooperativeLevel(device));

    begin("refused: locked instance buffer");
    RUN(setTints(BaitTint));
    RUN(setFrequency(0, INDEXED(3)));
    OK(IDirect3DVertexBuffer9_Lock(objects.places, 0, 0, &bytes, 0));
    INVALID(drawQuad(&quadC));
    OK(IDirect3DVertexBuffer9_Unlock(objects.places));
    OK(IDirect3DDevice9_TestCooperativeLevel(device));

    // Instancing needs indices. From vertex 7, this would show even if every stream advanced with the
    // vertex.
    begin("refused: DrawPrimitive with indexed data");
    INVALID(IDirect3DDevice9_DrawPrimitive(device, D3DPT_TRIANGLESTRIP, 7, 2));
    OK(IDirect3DDevice9_TestCooperativeLevel(device));
    RUN(checkFrequencies(INDEXED(3), INSTANCED(2), INSTANCED(1)));

    // All but the vertex data is valid. The application's indices equal the first ones of the bound
    // buffer, and all are in the vertex range. So a fallback to the bound vertices would succeed and
    // paint three instances in the bait tint, whichever indices it took.
    begin("refused: DrawIndexedPrimitiveUP without vertex data");
    RUN(checkBindings(BaitPlace, BaitTint));
    INVALID(IDirect3DDevice9_DrawIndexedPrimitiveUP(device, D3DPT_TRIANGLELIST, 0, 6, 3, indices, D3DFMT_INDEX16, NULL,
                                                    sizeof(Corner)));
    OK(IDirect3DDevice9_TestCooperativeLevel(device));
    RUN(checkBindings(BaitPlace, BaitTint)); // A successful one would unbind stream 0 and the indices.
    return checkFrequencies(INDEXED(3), INSTANCED(2), INSTANCED(1));
}

// One scene without a readback until its end. Each draw changes only what its comments name.
//
// Wine 9.0 uses divisor 1 for all instance data, whatever the application set:
// https://github.com/wine-mirror/wine/blob/wine-9.0/dlls/wined3d/context.c#L238-L241
// So it cannot be the reference for divisor 2, and would read past the compact elements at the ends of
// the buffers. "expanded" makes the same draws with divisor 1 and repeated elements instead, for the
// same image. It selects only the two offsets and the divisors that go with them.
static int drawScene(BOOL expanded, BOOL refusals)
{
    const UINT everyTwo = INSTANCED(expanded ? 1 : 2);
    begin(expanded ? "bind, for divisor 1 and expanded elements" : "bind, for divisor 2 and compact elements");
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_NONE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, FALSE));
    OK(IDirect3DDevice9_SetVertexDeclaration(device, objects.declaration));
    OK(IDirect3DDevice9_SetVertexShader(device, objects.vertex));
    OK(IDirect3DDevice9_SetPixelShader(device, objects.pixel));
    OK(IDirect3DDevice9_SetIndices(device, objects.indices));
    OK(IDirect3DDevice9_SetStreamSource(device, 0, objects.corners, CORNERS(0), sizeof(Corner)));
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, 0xff101820, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));

    begin("draw A: 6 instances, a tint for every 2");
    RUN(setPlaces(PlaceA));
    RUN(setTints(expanded ? ExpandedTintAB : TintAB));
    RUN(setFrequencies(INDEXED(6), INSTANCED(1), everyTwo));
    OK(drawQuad(&quadA));

    begin("draw B: 5 instances, other places"); // The tints start again.
    RUN(setPlaces(PlaceB));
    RUN(setFrequency(0, INDEXED(5)));
    OK(drawQuad(&quadB));

    begin("draw C: 5 instances, a place for every 2"); // In each place, the last tint remains.
    RUN(setPlaces(expanded ? ExpandedPlaceC : PlaceC));
    RUN(setTints(TintC));
    RUN(setFrequency(PlaceStream, everyTwo));
    RUN(setFrequency(TintStream, INSTANCED(1)));
    OK(drawQuad(&quadC));
    RUN(checkFrequencies(INDEXED(5), everyTwo, INSTANCED(1)));

    // All streams advance with the vertex again, and the base vertex applies to them all. As an
    // instance stream, either would start with bait.
    begin("plain draw");
    RUN(setPlaces(0));
    RUN(setTints(0));
    RUN(setFrequencies(1, 1, 1));
    OK(drawQuad(&plainQuad));
    RUN(checkStream(0, objects.corners, CORNERS(0), sizeof(Corner))); // bound once, before draw A

    if (refusals) RUN(testRefusedDraws());
    begin("end of scene");
    OK(IDirect3DDevice9_EndScene(device));
    return 0;
}

// --- expected frame -------------------------------------------------------------------------

#ifndef PIPELINE_NATIVE
// Everything but the background. Right and bottom are exclusive. This is written out here, not
// computed, for the test to be independent of its input.
static const struct { int left, top, right, bottom; DWORD color; } expected[] = {
    // A
    {  8,   6,  32,  22, 0xffd04020}, { 46,   9,  70,  25, 0xffd04020}, { 84,   5, 108,  21, 0xff20b050},
    {122,   8, 146,  24, 0xff20b050}, {160,   4, 184,  20, 0xff3060e0}, {198,   7, 222,  23, 0xff3060e0},
    // B
    { 12,  36,  28,  56, 0xffd04020}, { 52,  40,  68,  60, 0xffd04020}, { 92,  35, 108,  55, 0xff20b050},
    {132,  39, 148,  59, 0xff20b050}, {172,  37, 188,  57, 0xff3060e0},
    // C: tints 1, 3 and 4 of its five
    { 20,  70,  52,  82, 0xfff0c030}, { 80,  74, 112,  86, 0xff30e0d0}, {140,  68, 172,  80, 0xffa050f0},
    // Plain
    {200, 100, 240, 116, 0xffe0e0e0}
};

// Read the target back over different contents, and compare every pixel. The X byte is undefined in
// Direct3D, but ours promises to read it as opaque.
static int verify(void)
{
    static DWORD want[Height][Width];
    IDirect3DSurface9 *back = NULL, *memory = NULL;
    D3DLOCKED_RECT locked = {0};
    int wrong = 0, left = Width, top = Height, right = 0, bottom = 0;
    begin("verify");
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) want[y][x] = 0xff101820;
    for (size_t i = 0; i < COUNT(expected); ++i)
        for (int y = expected[i].top; y < expected[i].bottom; ++y)
            for (int x = expected[i].left; x < expected[i].right; ++x) want[y][x] = expected[i].color;

    OK(IDirect3DDevice9_GetBackBuffer(device, 0, 0, D3DBACKBUFFER_TYPE_MONO, &back));
    OK(IDirect3DDevice9_CreateOffscreenPlainSurface(device, Width, Height, D3DFMT_X8R8G8B8, D3DPOOL_SYSTEMMEM, &memory,
                                                    NULL));
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, 0));
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) ((DWORD *)((BYTE *)locked.pBits + y * locked.Pitch))[x] = ~want[y][x];
    OK(IDirect3DSurface9_UnlockRect(memory));
    OK(IDirect3DDevice9_GetRenderTargetData(device, back, memory));
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, D3DLOCK_READONLY));
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) {
            DWORD got = ((const DWORD *)((const BYTE *)locked.pBits + y * locked.Pitch))[x];
            if (builtin) got |= 0xff000000;
            if (got == want[y][x]) continue;
            if (wrong++ < 8)
                NOTE("%s: pixel %d,%d: got %08lx, want %08lx\n", builtin ? "builtin" : "ours", x, y, got, want[y][x]);
            if (x < left) left = x;
            if (x >= right) right = x + 1;
            if (y < top) top = y;
            if (y >= bottom) bottom = y + 1;
        }
    OK(IDirect3DSurface9_UnlockRect(memory));
    if (wrong) NOTE("%d wrong pixels, all within %d,%d to %d,%d\n", wrong, left, top, right, bottom);
    CHECK(!wrong);
    IDirect3DSurface9_Release(memory);
    IDirect3DSurface9_Release(back); // The swap chain owns it, and Reset needs it released.
    return 0;
}
#endif

// --- device ---------------------------------------------------------------------------------

// Reset and CreateDevice may write to their parameters, so every call gets new ones.
static D3DPRESENT_PARAMETERS parameters(HWND window)
{
    return (D3DPRESENT_PARAMETERS){
        .BackBufferWidth = Width, .BackBufferHeight = Height, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = window, .Windowed = TRUE
    };
}

static int showScene(BOOL expanded, BOOL refusals)
{
    RUN(drawScene(expanded, refusals));
#ifndef PIPELINE_NATIVE
    RUN(verify()); // Present discards the contents.
#endif
    begin("present");
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));
    return 0;
}

// The expanded scene with both libraries, then the compact one with ours only. The native capture
// wants one frame on each side of the Reset, and gets the compact one.
static int showScenes(BOOL refusals)
{
#ifndef PIPELINE_NATIVE
    RUN(showScene(TRUE, FALSE));
#endif
    if (!builtin) RUN(showScene(FALSE, refusals));
    return 0;
}

// A buffer in the default pool blocks Reset although it was never bound. The managed ones do not.
static int testReset(HWND window)
{
    IDirect3DVertexBuffer9 *blocker = NULL;
    D3DPRESENT_PARAMETERS pp = parameters(window);
    begin("refused Reset");
    RUN(setFrequencies(INDEXED(6), INSTANCED(3), INSTANCED(2))); // for Reset to replace
    RUN(setFrequency(2, INSTANCED(7)));
    OK(IDirect3DDevice9_CreateVertexBuffer(device, 64, D3DUSAGE_WRITEONLY, 0, D3DPOOL_DEFAULT, &blocker, NULL));
    CHECK(blocker);
    INVALID(IDirect3DDevice9_Reset(device, &pp));
    EXPECT("TestCooperativeLevel", IDirect3DDevice9_TestCooperativeLevel(device), D3DERR_DEVICENOTRESET);

    begin("Reset");
    CHECK(IDirect3DVertexBuffer9_Release(blocker) == 0);
    pp = parameters(window);
    OK(IDirect3DDevice9_Reset(device, &pp));
    OK(IDirect3DDevice9_TestCooperativeLevel(device));
    return checkFrequencies(1, 1, 1);
}

static int releaseObjects(void)
{
    begin("release");
    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    OK(IDirect3DDevice9_SetIndices(device, NULL));
    OK(IDirect3DDevice9_SetStreamSource(device, 0, NULL, 0, 0));
    OK(IDirect3DDevice9_SetStreamSource(device, PlaceStream, NULL, 0, 0));
    OK(IDirect3DDevice9_SetStreamSource(device, TintStream, NULL, 0, 0));
    CHECK(IDirect3DPixelShader9_Release(objects.pixel) == 0);
    CHECK(IDirect3DVertexShader9_Release(objects.vertex) == 0);
    CHECK(IDirect3DIndexBuffer9_Release(objects.indices) == 0);
    CHECK(IDirect3DVertexBuffer9_Release(objects.tints) == 0);
    CHECK(IDirect3DVertexBuffer9_Release(objects.places) == 0);
    CHECK(IDirect3DVertexBuffer9_Release(objects.corners) == 0);
    IDirect3DVertexDeclaration9_Release(objects.declaration); // still bound
    return 0;
}

int PipelineTest(HWND window)
{
    begin("create");
    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    D3DPRESENT_PARAMETERS pp = parameters(window);
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, window, D3DCREATE_HARDWARE_VERTEXPROCESSING,
                               &pp, &device));
    CHECK(device);
    RUN(createObjects());
    RUN(testFrequencies());

    RUN(showScenes(TRUE));
    RUN(testReset(window));
    RUN(showScenes(FALSE)); // the same objects, not filled again

    RUN(releaseObjects());
    CHECK(IDirect3DDevice9_Release(device) == 0);
    CHECK(IDirect3D9_Release(d3d) == 0);
    return 0;
}

#ifndef PIPELINE_NATIVE
int main(void)
{
    const char *overrides = getenv("WINEDLLOVERRIDES");
    builtin = overrides && strstr(overrides, "d3d9=b");
    if (!builtin && !(overrides && strstr(overrides, "d3d9=n"))) {
        NOTE("WINEDLLOVERRIDES must select a d3d9.dll\n");
        return 1;
    }
    const HWND window = CreateWindowW(L"STATIC", L"instance-streams", WS_POPUP, 0, 0, Width, Height, NULL, NULL,
                                      GetModuleHandleW(NULL), NULL);
    if (!window) {
        NOTE("no window\n");
        return 1;
    }
    if (PipelineTest(window)) return 1; // It has said why.
    if (!DestroyWindow(window)) {
        NOTE("DestroyWindow failed\n");
        return 1;
    }
    begin("passed");
    return 0;
}
#endif
