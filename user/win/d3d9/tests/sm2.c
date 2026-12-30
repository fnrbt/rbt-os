// Shader model 2 consumer, written against the SDK's Direct3D 9 headers: vs_2_0 and ps_2_0
// linked through oT0 and oD0, before and after draws in the same scene in which one stage or both
// are fixed function.
//
// "blit.sh sm2" runs this program with Wine's builtin d3d9.dll and then with ours. Standard
// output belongs to the protocol of blit-submit.c, so all messages go to standard error. The
// first failure ends the program with status 1.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

enum { Width = 320, Height = 200, PanelWidth = 64, PanelHeight = 48 };
#define COUNT(a) (sizeof(a) / sizeof *(a))

static IDirect3D9 *d3d;
static IDirect3DDevice9 *device;
static BOOL builtin;

static void expect(int line, const char *what, HRESULT got, HRESULT wanted)
{
    if (got == wanted) return;
    fprintf(stderr, "sm2.c:%d: %s: %s: got %08lx, want %08lx\n", line, builtin ? "builtin" : "ours", what,
            (DWORD)got, (DWORD)wanted);
    exit(1);
}
#define OK(call) expect(__LINE__, #call, (call), D3D_OK)
#define CHECK(condition) expect(__LINE__, #condition, (condition) ? D3D_OK : E_FAIL, D3D_OK)
// The call must fail in this way and clear its output pointer.
#define REFUSED(out, call, wanted) \
    do { (out) = (void *)1; expect(__LINE__, #call, (call), wanted); CHECK(!(out)); } while (0)

// --- shaders --------------------------------------------------------------------------------

// The refused cases below refer to the tokens by index.
static const DWORD vertexCode[] = {
    0xfffe0200,                                     //  0: vs_2_0
    0x0200001f, 0x80000000, 0x900f0000,             //  1: dcl_position v0
    0x0200001f, 0x80000005, 0x900f0001,             //  4: dcl_texcoord v1
    0x0200001f, 0x8000000a, 0x900f0002,             //  7: dcl_color v2
    0x03000002, 0xc00f0000, 0x90e40000, 0xa0e40004, // 10: add oPos, v0, c4
    0x02000001, 0xe0030000, 0x90e40001,             // 14: mov oT0.xy, v1
    0x02000001, 0xd00f0000, 0x90e40002,             // 17: mov oD0, v2
    0x0000ffff                                      // 20: end
};
static const DWORD pixelCode[] = {
    0xffff0200,                                     //  0: ps_2_0
    0x0200001f, 0x80000000, 0xb0030000,             //  1: dcl t0.xy
    0x0200001f, 0x80000000, 0x900f0000,             //  4: dcl v0
    0x0200001f, 0x90000000, 0xa00f0800,             //  7: dcl_2d s0
    0x03000042, 0x800f0000, 0xb0e40000, 0xa0e40800, // 10: texld r0, t0, s0
    0x03000005, 0x800f0001, 0x80e40000, 0x90e40000, // 14: mul r1, r0, v0
    0x03000005, 0x800f0000, 0x80e40001, 0xa0e40003, // 18: mul r0, r1, c3
    0x02000001, 0x800f0800, 0x80e40000,             // 22: mov oC0, r0
    0x0000ffff                                      // 25: end
};

// The same shaders in model 3, for testPairs. Texture coordinates have all four components.
static const DWORD vertexCode3[] = {
    0xfffe0300,                                     // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
    0x0200001f, 0x80000005, 0x900f0001,             // dcl_texcoord v1
    0x0200001f, 0x8000000a, 0x900f0002,             // dcl_color v2
    0x0200001f, 0x80000000, 0xe00f0000,             // dcl_position o0
    0x0200001f, 0x80000005, 0xe00f0001,             // dcl_texcoord o1
    0x0200001f, 0x8000000a, 0xe00f0002,             // dcl_color o2
    0x03000002, 0xe00f0000, 0x90e40000, 0xa0e40004, // add o0, v0, c4
    0x02000001, 0xe00f0001, 0x90e40001,             // mov o1, v1
    0x02000001, 0xe00f0002, 0x90e40002,             // mov o2, v2
    0x0000ffff                                      // end
};
static const DWORD pixelCode3[] = {
    0xffff0300,                                     // ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,             // dcl_texcoord v0
    0x0200001f, 0x8000000a, 0x900f0001,             // dcl_color v1
    0x0200001f, 0x90000000, 0xa00f0800,             // dcl_2d s0
    0x03000042, 0x800f0000, 0x90e40000, 0xa0e40800, // texld r0, v0, s0
    0x03000005, 0x800f0001, 0x80e40000, 0x90e40001, // mul r1, r0, v1
    0x03000005, 0x800f0000, 0x80e40001, 0xa0e40003, // mul r0, r1, c3
    0x02000001, 0x800f0800, 0x80e40000,             // mov oC0, r0
    0x0000ffff                                      // end
};

// One fault each, made by replacing one or two tokens of the valid code or removing a declaration.
struct Refused {
    const char *name;
    HRESULT wanted;
    struct { size_t at; DWORD was, now; } edits[2]; // now == 0: no edit
};
// Instead of a new token: remove the three tokens of the declaration that starts here.
#define REMOVE 0xffffffff

static const struct Refused refusedVertex[] = {
    {"vs_2_1", D3DERR_NOTAVAILABLE, {{0, 0xfffe0200, 0xfffe0201}}},
    {"mov of length 1", D3DERR_INVALIDCALL, {{14, 0x02000001, 0x01000001}}},
    {"mov r12.xy, v1", D3DERR_INVALIDCALL, {{15, 0xe0030000, 0x8003000c}}},
    {"mov oT8.xy, v1", D3DERR_INVALIDCALL, {{15, 0xe0030000, 0xe0030008}}},
    {"mov oD2, v2", D3DERR_INVALIDCALL, {{18, 0xd00f0000, 0xd00f0002}}},
    {"predicated mov", D3DERR_INVALIDCALL, {{14, 0x02000001, 0x12000001}}},
    {"no dcl_position v0", D3DERR_INVALIDCALL, {{1, 0x0200001f, REMOVE}}},
    {"no dcl_texcoord v1", D3DERR_INVALIDCALL, {{4, 0x0200001f, REMOVE}}},
    {"no dcl_color v2", D3DERR_INVALIDCALL, {{7, 0x0200001f, REMOVE}}}
};
static const struct Refused refusedPixel[] = {
    {"ps_2_1", D3DERR_NOTAVAILABLE, {{0, 0xffff0200, 0xffff0201}}},
    {"texld of length 2", D3DERR_INVALIDCALL, {{10, 0x03000042, 0x02000042}}},
    // Declared and used
    {"t8", D3DERR_INVALIDCALL, {{3, 0xb0030000, 0xb0030008}, {12, 0xb0e40000, 0xb0e40008}}},
    {"v2", D3DERR_INVALIDCALL, {{6, 0x900f0000, 0x900f0002}, {17, 0x90e40000, 0x90e40002}}},
    // Written and read
    {"r12", D3DERR_INVALIDCALL, {{15, 0x800f0001, 0x800f000c}, {20, 0x80e40001, 0x80e4000c}}},
    {"mul r0, r1, c32", D3DERR_INVALIDCALL, {{21, 0xa0e40003, 0xa0e40020}}},
    {"predicated mul", D3DERR_INVALIDCALL, {{14, 0x03000005, 0x13000005}}},
    {"no dcl t0", D3DERR_INVALIDCALL, {{1, 0x0200001f, REMOVE}}},
    {"no dcl v0", D3DERR_INVALIDCALL, {{4, 0x0200001f, REMOVE}}},
    {"no dcl_2d s0", D3DERR_INVALIDCALL, {{7, 0x0200001f, REMOVE}}},
    {"dcl_cube s0 with dcl t0.xy", D3DERR_INVALIDCALL, {{8, 0x90000000, 0x98000000}}}
};

static void edit(DWORD *code, size_t count, const struct Refused *refused)
{
    fprintf(stderr, "sm2.c: refused shader: %s\n", refused->name);
    for (size_t i = 0; i < COUNT(refused->edits); ++i) {
        const size_t at = refused->edits[i].at;
        if (!refused->edits[i].now) continue;
        CHECK(code[at] == refused->edits[i].was);
        if (refused->edits[i].now == REMOVE)
            memmove(code + at, code + at + 3, (count - at - 3) * sizeof *code);
        else
            code[at] = refused->edits[i].now;
    }
}

// Wine need not validate, so this is for ours only.
static void testRefusedShaders(void)
{
    IDirect3DVertexShader9 *vertex;
    IDirect3DPixelShader9 *pixel;
    REFUSED(vertex, IDirect3DDevice9_CreateVertexShader(device, pixelCode, &vertex), D3DERR_INVALIDCALL);
    REFUSED(pixel, IDirect3DDevice9_CreatePixelShader(device, vertexCode, &pixel), D3DERR_INVALIDCALL);
    for (size_t i = 0; i < COUNT(refusedVertex); ++i) {
        DWORD code[COUNT(vertexCode)];
        memcpy(code, vertexCode, sizeof code);
        edit(code, COUNT(code), &refusedVertex[i]);
        REFUSED(vertex, IDirect3DDevice9_CreateVertexShader(device, code, &vertex), refusedVertex[i].wanted);
    }
    for (size_t i = 0; i < COUNT(refusedPixel); ++i) {
        DWORD code[COUNT(pixelCode)];
        memcpy(code, pixelCode, sizeof code);
        edit(code, COUNT(code), &refusedPixel[i]);
        REFUSED(pixel, IDirect3DDevice9_CreatePixelShader(device, code, &pixel), refusedPixel[i].wanted);
    }
}

// The source of a scalar instruction needs a replicated swizzle. Only ours has to refuse another.
static void testScalarSource(void)
{
    static const DWORD valid[] = {
        0xfffe0200,                                     //  0: vs_2_0
        0x0200001f, 0x80000000, 0x900f0000,             //  1: dcl_position v0
        0x02000006, 0x800f0000, 0xa0000000,             //  4: rcp r0, c0.x
        0x03000005, 0xc00f0000, 0x90e40000, 0x80e40000, //  7: mul oPos, v0, r0
        0x0000ffff                                      // 11: end
    };
    static const struct Refused identity = {"rcp r0, c0.xyzw", D3DERR_INVALIDCALL, {{6, 0xa0000000, 0xa0e40000}}};
    IDirect3DVertexShader9 *vertex = NULL;
    DWORD code[COUNT(valid)];
    OK(IDirect3DDevice9_CreateVertexShader(device, valid, &vertex));
    CHECK(vertex);
    CHECK(IDirect3DVertexShader9_Release(vertex) == 0);
    if (builtin) return;
    memcpy(code, valid, sizeof code);
    edit(code, COUNT(code), &identity);
    REFUSED(vertex, IDirect3DDevice9_CreateVertexShader(device, code, &vertex), identity.wanted);
}

// pixelCode with a cube sampler, which both must accept.
static void testCubeSampler(void)
{
    IDirect3DPixelShader9 *pixel = NULL;
    DWORD code[COUNT(pixelCode)];
    memcpy(code, pixelCode, sizeof code);
    CHECK(code[3] == 0xb0030000 && code[8] == 0x90000000);
    code[3] = 0xb0070000; // dcl t0.xyz
    code[8] = 0x98000000; // dcl_cube s0
    OK(IDirect3DDevice9_CreatePixelShader(device, code, &pixel));
    CHECK(pixel);
    CHECK(IDirect3DPixelShader9_Release(pixel) == 0);
}

// GetFunction must report the size of the code, and copy all of it and no more.
#define CHECK_FUNCTION(type, shader, code) \
    do { \
        DWORD copy[COUNT(code) + 1]; \
        UINT size = 0; \
        memset(copy, 0xcc, sizeof copy); \
        OK(type##_GetFunction(shader, NULL, &size)); \
        CHECK(size == sizeof(code)); \
        OK(type##_GetFunction(shader, copy, &size)); \
        CHECK(size == sizeof(code) && !memcmp(copy, code, sizeof(code))); \
        CHECK(copy[COUNT(code)] == 0xcccccccc); \
    } while (0)

// These must be the bound shaders. The caller holds the only other reference to each.
static void checkBound(IDirect3DVertexShader9 *vertex, IDirect3DPixelShader9 *pixel)
{
    IDirect3DVertexShader9 *boundVertex = (void *)1;
    IDirect3DPixelShader9 *boundPixel = (void *)1;
    OK(IDirect3DDevice9_GetVertexShader(device, &boundVertex));
    OK(IDirect3DDevice9_GetPixelShader(device, &boundPixel));
    CHECK(boundVertex == vertex);
    CHECK(boundPixel == pixel);
    if (boundVertex) CHECK(IDirect3DVertexShader9_Release(boundVertex) == 1);
    if (boundPixel) CHECK(IDirect3DPixelShader9_Release(boundPixel) == 1);
}

// --- expected frame -------------------------------------------------------------------------

// The tint is .6 red, .4 green and 1 blue, and texel channels are multiples of 5, so all products
// are whole. They are written out here, not computed, for the test to be independent of its input:
//   texel       c8321e  32c85a  6464f0  fa964b
//   times tint  78141e  1e505a  3c28f0  963c4b
static const D3DCOLOR texels[4] = {0xffc8321e, 0xff32c85a, 0xff6464f0, 0xfffa964b};
static const D3DCOLOR tint = 0xff9966ff, background = 0xff0b1725, fixedColor = 0xff2060a0;

// Everything but the background. Right and bottom are exclusive.
static const struct { int left, top, right, bottom; DWORD color; } expected[] = {
    // First panel: red and green
    { 16,  12,  48,  36, 0x781400}, { 48,  12,  80,  36, 0x1e5000},
    { 16,  36,  48,  60, 0x3c2800}, { 48,  36,  80,  60, 0x963c00},
    // Second panel: red and green
    {232,  28, 264,  52, 0x781400}, {264,  28, 296,  52, 0x1e5000},
    {232,  52, 264,  76, 0x3c2800}, {264,  52, 296,  76, 0x963c00},
    // Third panel: green and blue
    { 24, 132,  56, 156, 0x00141e}, { 56, 132,  88, 156, 0x00505a},
    { 24, 156,  56, 180, 0x0028f0}, { 56, 156,  88, 180, 0x003c4b},
    // Fixed-function vertices with the pixel shader: green and blue
    {112,  12, 144,  36, 0x00141e}, {144,  12, 176,  36, 0x00505a},
    {112,  36, 144,  60, 0x0028f0}, {144,  36, 176,  60, 0x003c4b},
    // Fixed function
    {112,  84, 176, 116, 0x2060a0},
    // The vertex shader with fixed-function pixels: all channels, as c3 does not apply
    {112, 132, 144, 156, 0x78141e}, {144, 132, 176, 156, 0x1e505a},
    {112, 156, 144, 180, 0x3c28f0}, {144, 156, 176, 180, 0x963c4b},
    // Last panel: green and blue
    {200, 124, 232, 148, 0x00141e}, {232, 124, 264, 148, 0x00505a},
    {200, 148, 232, 172, 0x0028f0}, {232, 148, 264, 172, 0x003c4b}
};

// Read the target back over different contents, and compare every pixel. The X byte is undefined in
// Direct3D. Ours promises to read it as opaque, and as everything drawn here has an alpha of 255,
// it must be 255 on both.
static void verify(IDirect3DSurface9 *target)
{
    static DWORD want[Height][Width];
    IDirect3DSurface9 *memory = NULL;
    D3DLOCKED_RECT locked = {0};
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) want[y][x] = 0xff0b1725;
    for (size_t i = 0; i < COUNT(expected); ++i)
        for (int y = expected[i].top; y < expected[i].bottom; ++y)
            for (int x = expected[i].left; x < expected[i].right; ++x) want[y][x] = 0xff000000 | expected[i].color;

    OK(IDirect3DDevice9_CreateOffscreenPlainSurface(device, Width, Height, D3DFMT_X8R8G8B8, D3DPOOL_SYSTEMMEM, &memory,
                                                    NULL));
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, 0));
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) ((DWORD *)((BYTE *)locked.pBits + y * locked.Pitch))[x] = ~want[y][x];
    OK(IDirect3DSurface9_UnlockRect(memory));
    OK(IDirect3DDevice9_GetRenderTargetData(device, target, memory));
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, D3DLOCK_READONLY));
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) {
            const DWORD got = ((const DWORD *)((const BYTE *)locked.pBits + y * locked.Pitch))[x];
            if (got == want[y][x]) continue;
            fprintf(stderr, "sm2.c: %s: pixel %d,%d: got %08lx, want %08lx\n", builtin ? "builtin" : "ours", x, y, got,
                    want[y][x]);
            exit(1);
        }
    OK(IDirect3DSurface9_UnlockRect(memory));
    IDirect3DSurface9_Release(memory);
}

// --- drawing --------------------------------------------------------------------------------

typedef struct { float position[4], texcoord[2]; D3DCOLOR color; } PanelVertex;
typedef struct { float x, y, z, rhw; D3DCOLOR color; } ScreenVertex;
typedef struct { float x, y, z, rhw; D3DCOLOR color; float u, v; } ScreenPanelVertex;

// Pixel centers are at integers. Edges are at an integer plus a quarter, so that no center is on
// an edge or between two texels.
static void placePanel(int left, int top)
{
    const float offset[4] = {
        2.f * ((float)left - .75f) / Width - 1.f, 1.f - 2.f * ((float)top - .75f) / Height, .5f, 0.f
    };
    OK(IDirect3DDevice9_SetVertexShaderConstantF(device, 4, offset, 1));
}

static void maskChannels(float red, float green, float blue)
{
    const float mask[4] = {red, green, blue, 1.f};
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 3, mask, 1));
}

// All panels have the same vertices: only c4 places them.
static HRESULT drawPanel(void)
{
    const float right = 2.f * PanelWidth / Width, bottom = -2.f * PanelHeight / Height;
    const PanelVertex vertices[6] = {
        {{0.f, 0.f, 0.f, 1.f}, {0.f, 0.f}, tint},
        {{right, 0.f, 0.f, 1.f}, {1.f, 0.f}, tint},
        {{0.f, bottom, 0.f, 1.f}, {0.f, 1.f}, tint},
        {{0.f, bottom, 0.f, 1.f}, {0.f, 1.f}, tint},
        {{right, 0.f, 0.f, 1.f}, {1.f, 0.f}, tint},
        {{right, bottom, 0.f, 1.f}, {1.f, 1.f}, tint}
    };
    return IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLELIST, 2, vertices, sizeof *vertices);
}

static HRESULT drawScreen(int left, int top, int right, int bottom, D3DCOLOR color)
{
    ScreenVertex vertices[4];
    for (int i = 0; i < 4; ++i)
        vertices[i] = (ScreenVertex){
            (float)(i & 1 ? right : left) - .75f, (float)(i & 2 ? bottom : top) - .75f, .5f, 1.f, color
        };
    return IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2, vertices, sizeof *vertices);
}

// The panel in screen coordinates, for D3DFVF_XYZRHW | D3DFVF_DIFFUSE | D3DFVF_TEX1
static HRESULT drawScreenPanel(int left, int top)
{
    ScreenPanelVertex vertices[4];
    for (int i = 0; i < 4; ++i) {
        const int x = i & 1, y = i >> 1;
        vertices[i] = (ScreenPanelVertex){
            (float)(left + x * PanelWidth) - .75f, (float)(top + y * PanelHeight) - .75f, .5f, 1.f, tint,
            (float)x, (float)y
        };
    }
    return IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2, vertices, sizeof *vertices);
}

static IDirect3DTexture9 *createTexture(void)
{
    IDirect3DTexture9 *texture = NULL;
    D3DLOCKED_RECT locked = {0};
    OK(IDirect3DDevice9_CreateTexture(device, 2, 2, 1, D3DUSAGE_DYNAMIC, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT, &texture,
                                      NULL));
    OK(IDirect3DTexture9_LockRect(texture, 0, &locked, NULL, D3DLOCK_DISCARD));
    CHECK(locked.pBits && locked.Pitch >= 8);
    for (int y = 0; y < 2; ++y) memcpy((BYTE *)locked.pBits + y * locked.Pitch, texels + y * 2, 8);
    OK(IDirect3DTexture9_UnlockRect(texture, 0));
    return texture;
}

// Valid shaders that must not be drawn with together. Those of mixed versions agree on all varyings,
// and each of them does draw with a partner of its own version. For ours only. The caller has bound
// everything that a draw needs, including the two shaders, which are bound again at the end.
static void testPairs(IDirect3DVertexShader9 *vertex, IDirect3DPixelShader9 *pixel)
{
    IDirect3DVertexShader9 *secondary = NULL, *vertex2 = NULL, *vertex3 = NULL;
    IDirect3DPixelShader9 *pixel3 = NULL;
    DWORD code[COUNT(vertexCode)];
    memcpy(code, vertexCode, sizeof code);
    CHECK(code[18] == 0xd00f0000);
    code[18] = 0xd00f0001; // mov oD1, v2
    OK(IDirect3DDevice9_CreateVertexShader(device, code, &secondary));
    memcpy(code, vertexCode, sizeof code);
    CHECK(code[15] == 0xe0030000);
    code[15] = 0xe00f0000; // mov oT0, v1: all that pixelCode3 declares
    OK(IDirect3DDevice9_CreateVertexShader(device, code, &vertex2));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode3, &vertex3));
    OK(IDirect3DDevice9_CreatePixelShader(device, pixelCode3, &pixel3));

    const struct { const char *name; IDirect3DVertexShader9 *vertex; IDirect3DPixelShader9 *pixel; HRESULT wanted; }
    pairs[] = {
        {"vs_2_0, ps_2_0", vertex2, pixel, D3D_OK},
        {"vs_3_0, ps_3_0", vertex3, pixel3, D3D_OK},
        {"vs_2_0 with oD1 only, ps_2_0 with v0", secondary, pixel, D3DERR_INVALIDCALL},
        {"vs_2_0, ps_3_0", vertex2, pixel3, D3DERR_INVALIDCALL},
        {"vs_3_0, ps_2_0", vertex3, pixel, D3DERR_INVALIDCALL}
    };
    placePanel(16, 12);
    maskChannels(1.f, 1.f, 1.f);
    OK(IDirect3DDevice9_BeginScene(device));
    for (size_t i = 0; i < COUNT(pairs); ++i) {
        fprintf(stderr, "sm2.c: pair: %s\n", pairs[i].name);
        OK(IDirect3DDevice9_SetVertexShader(device, pairs[i].vertex));
        OK(IDirect3DDevice9_SetPixelShader(device, pairs[i].pixel));
        expect(__LINE__, "drawPanel()", drawPanel(), pairs[i].wanted);
    }
    OK(IDirect3DDevice9_EndScene(device));

    OK(IDirect3DDevice9_SetVertexShader(device, vertex));
    OK(IDirect3DDevice9_SetPixelShader(device, pixel));
    checkBound(vertex, pixel);
    CHECK(IDirect3DVertexShader9_Release(secondary) == 0);
    CHECK(IDirect3DVertexShader9_Release(vertex2) == 0);
    CHECK(IDirect3DVertexShader9_Release(vertex3) == 0);
    CHECK(IDirect3DPixelShader9_Release(pixel3) == 0);
}

// One scene without a flush or readback until its end. On the way from shaders to fixed function
// and back, it draws with only one shader bound, each time in a place of its own.
static void drawScene(IDirect3DVertexDeclaration9 *declaration, IDirect3DVertexShader9 *vertex,
                      IDirect3DPixelShader9 *pixel, IDirect3DTexture9 *texture)
{
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, background, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));
    placePanel(16, 12);
    maskChannels(1.f, 1.f, 0.f);
    OK(drawPanel());
    placePanel(232, 28); // c3 stays
    OK(drawPanel());
    placePanel(24, 132);
    maskChannels(0.f, 1.f, 1.f);
    OK(drawPanel());

    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetFVF(device, D3DFVF_XYZRHW | D3DFVF_DIFFUSE | D3DFVF_TEX1));
    checkBound(NULL, pixel);
    OK(drawScreenPanel(112, 12)); // pixel shader only; c3 stays

    OK(IDirect3DDevice9_SetTexture(device, 0, NULL));
    OK(IDirect3DDevice9_SetFVF(device, D3DFVF_XYZRHW | D3DFVF_DIFFUSE));
    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    checkBound(NULL, NULL);
    OK(drawScreen(112, 84, 176, 116, fixedColor));

    OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    OK(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)texture));
    OK(IDirect3DDevice9_SetVertexShader(device, vertex));
    checkBound(vertex, NULL);
    // Multiply as the pixel shader does, but without c3.
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_COLOROP, D3DTOP_MODULATE));
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_COLORARG2, D3DTA_TEXTURE));
    placePanel(112, 132);
    OK(drawPanel()); // vertex shader only

    OK(IDirect3DDevice9_SetPixelShader(device, pixel));
    checkBound(vertex, pixel);
    placePanel(200, 124); // c3 stays, across the draws without a pixel shader
    OK(drawPanel());
    OK(IDirect3DDevice9_EndScene(device));
}

static void testShaders(void)
{
    static const D3DVERTEXELEMENT9 elements[] = {
        {0, offsetof(PanelVertex, position), D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
        {0, offsetof(PanelVertex, texcoord), D3DDECLTYPE_FLOAT2, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_TEXCOORD, 0},
        {0, offsetof(PanelVertex, color), D3DDECLTYPE_D3DCOLOR, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_COLOR, 0},
        D3DDECL_END()
    };
    IDirect3DSurface9 *back = NULL;
    IDirect3DVertexDeclaration9 *declaration = NULL;
    IDirect3DVertexShader9 *vertex = NULL;
    IDirect3DPixelShader9 *pixel = NULL;
    IDirect3DTexture9 *texture = createTexture();
    OK(IDirect3DDevice9_GetBackBuffer(device, 0, 0, D3DBACKBUFFER_TYPE_MONO, &back));
    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &vertex));
    OK(IDirect3DDevice9_CreatePixelShader(device, pixelCode, &pixel));
    CHECK_FUNCTION(IDirect3DVertexShader9, vertex, vertexCode);
    CHECK_FUNCTION(IDirect3DPixelShader9, pixel, pixelCode);

    OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    OK(IDirect3DDevice9_SetVertexShader(device, vertex));
    OK(IDirect3DDevice9_SetPixelShader(device, pixel));
    testScalarSource();
    testCubeSampler();
    if (!builtin) testRefusedShaders(); // must leave the bound shaders alone
    checkBound(vertex, pixel);

    OK(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)texture));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MINFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAGFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_NONE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_LIGHTING, FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, FALSE));
    // For the draw with both stages fixed function. drawScene changes it for the vertex shader alone.
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_COLOROP, D3DTOP_SELECTARG1));
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_COLORARG1, D3DTA_DIFFUSE));
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_ALPHAOP, D3DTOP_SELECTARG1));
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_ALPHAARG1, D3DTA_DIFFUSE));

    if (!builtin) testPairs(vertex, pixel); // drawScene clears what this draws
    drawScene(declaration, vertex, pixel, texture);
    verify(back); // Present discards the contents.
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    OK(IDirect3DDevice9_SetTexture(device, 0, NULL));
    CHECK(IDirect3DPixelShader9_Release(pixel) == 0);
    CHECK(IDirect3DVertexShader9_Release(vertex) == 0);
    CHECK(IDirect3DTexture9_Release(texture) == 0);
    // The declaration is still bound, and the swap chain owns the back buffer.
    IDirect3DVertexDeclaration9_Release(declaration);
    IDirect3DSurface9_Release(back);
}

int main(void)
{
    const char *overrides = getenv("WINEDLLOVERRIDES");
    builtin = overrides && strstr(overrides, "d3d9=b");
    CHECK(builtin || (overrides && strstr(overrides, "d3d9=n")));

    const HWND window = CreateWindowW(L"STATIC", L"sm2", WS_POPUP, 0, 0, Width, Height, NULL, NULL,
                                      GetModuleHandleW(NULL), NULL);
    CHECK(window);
    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    D3DPRESENT_PARAMETERS pp = {
        .BackBufferWidth = Width, .BackBufferHeight = Height, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = window, .Windowed = TRUE
    };
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, window, D3DCREATE_SOFTWARE_VERTEXPROCESSING,
                               &pp, &device));
    CHECK(device);
    testShaders();

    CHECK(IDirect3DDevice9_Release(device) == 0);
    CHECK(IDirect3D9_Release(d3d) == 0);
    CHECK(DestroyWindow(window));
    return 0;
}
