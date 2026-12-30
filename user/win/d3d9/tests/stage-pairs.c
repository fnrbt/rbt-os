// Which vertex and pixel stages draw together: shader model 2, shader model 3 and fixed function
// in every combination, written against the SDK's Direct3D 9 headers.
//
// WINEDLLOVERRIDES tells which d3d9.dll this runs with, as in sm2.c. Draws must return:
//                                          builtin   ours
//   2+2, 3+3, FF+FF (the controls)         D3D_OK    D3D_OK
//   2+FF, FF+2                             D3D_OK    D3D_OK
//   2+3, 3+2                               D3D_OK    D3DERR_INVALIDCALL
//   3+FF, FF+3                             D3D_OK    D3DERR_NOTAVAILABLE
// A draw that succeeds must leave exactly its own pixels, and a rejected one must change none.
//
// Model 2 with a fixed-function stage is legal. Model 3 must not be mixed with anything else, so
// ours refuses all of its mixes, although Wine is lenient and draws them:
// https://learn.microsoft.com/en-us/windows/win32/direct3dhlsl/shader-model-3
//
// After these cases, one scene switches between model 2 and fixed function draw by draw, with a
// texture, constants, transforms, scissor, alpha test and blending. wantedDraw decides there too.
//
// ValidateDevice, called immediately before each draw, must predict it: with both DLLs it returns
// what the draw should, with two exceptions below. On success it reports one pass, on failure it leaves the count untouched.
// It is checked separately from the draw's own result.
//
// Then ps_2_0 reads the specular color and t0 to t7 from fixed-function vertices of many formats.
// SPECULARENABLE must not affect it, but makes the fixed pixel stage add the specular color.
// One shader samples s0 at t0 and s3 at t7, which vary across the quad.
//
// The next grid adds the specular color of fixed-function vertices and of vs_2_0 to several texture
// stage results, and once with fog.
//
// Two grids of 64 cells then test fog, with the fixed pixel stage and with ps_2_0: table fog, which
// overrides any vertex mode, vertex fog, and the fog without a mode, whose factor comes with the
// vertices. The modes and FOGENABLE can be set in any order. Ours refuses fog with an unknown mode, or
// with an infinite or NaN parameter that the mode in effect reads; Wine is not asked.
// Depth varies across the quad in the cells with a mode. A small third grid varies the oFog of
// vs_2_0 beyond 0 and 1: it must be clamped at the vertices, before interpolation. It also has the
// cells in which ps_2_0 reads a specular color with an alpha of its own under vertex fog. Another 64
// cells test which depth table fog reads, over all kinds of vertices, and its unusual parameters. Four
// grids do the same for vertex fog alone, for both pixel stages, by depth and by range. The next
// changes the fog color and c31 of ps_2_0 between draws with fog, and has the cases with two targets. Fog
// applies only to the first, whose alpha decides the alpha test for both. While ps_2_0 writes oC1:
//                                          builtin   ours
//   no second target                       D3D_OK    D3DERR_NOTAVAILABLE
//   its write mask unlike the first's      D3D_OK    D3DERR_NOTAVAILABLE
// Only for these two does ValidateDevice differ from the draw: ours returns
// D3DERR_CONFLICTINGRENDERSTATE.
//
// Last, a sum above 1 must reach a floating-point target unclamped, and so must the outputs of
// ps_2_0 for two of them, again with fog in the first only.
//
// Standard output belongs to the protocol of blit-submit.c, so reports go to standard error: a
// line with all details for each case that fails, and summaries. The status is 1 if any failed.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>
#include <math.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

enum { Size = 64, Low = 16, High = 48 }; // The quad covers pixels Low to High - 1 on both axes.
#define COUNT(a) (sizeof(a) / sizeof *(a))

static IDirect3DDevice9 *device;
static BOOL builtin;

// For the summary
static struct {
    int drawn, invalid, unavailable; // Cases that passed, by the result of the draw
    int failed;
    int validated; // Cases in which ValidateDevice did as wanted, whatever the draw did
} tally;

static const char *dll(void) { return builtin ? "builtin" : "ours"; }

static void require(int line, const char *what, HRESULT got)
{
    if (SUCCEEDED(got)) return;
    fprintf(stderr, "stage-pairs.c:%d: %s: %s: %08lx\n", line, dll(), what, (DWORD)got);
    exit(1);
}
#define OK(call) require(__LINE__, #call, (call))
#define CHECK(condition) require(__LINE__, #condition, (condition) ? D3D_OK : E_FAIL)

// Each vertex shader multiplies the color by c4, each pixel shader by c3.
static const DWORD vertex2[] = {
    0xfffe0200,                                     // vs_2_0
    0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
    0x0200001f, 0x8000000a, 0x900f0001,             // dcl_color v1
    0x02000001, 0xc00f0000, 0x90e40000,             // mov oPos, v0
    0x03000005, 0xd00f0000, 0x90e40001, 0xa0e40004, // mul oD0, v1, c4
    0x0000ffff                                      // end
};
static const DWORD vertex3[] = {
    0xfffe0300,                                     // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
    0x0200001f, 0x8000000a, 0x900f0001,             // dcl_color v1
    0x0200001f, 0x80000000, 0xe00f0000,             // dcl_position o0
    0x0200001f, 0x8000000a, 0xe00f0002,             // dcl_color o2
    0x02000001, 0xe00f0000, 0x90e40000,             // mov o0, v0
    0x03000005, 0xe00f0002, 0x90e40001, 0xa0e40004, // mul o2, v1, c4
    0x0000ffff                                      // end
};
static const DWORD pixel2[] = {
    0xffff0200,                                     // ps_2_0
    0x0200001f, 0x80000000, 0x900f0000,             // dcl v0
    0x03000005, 0x800f0000, 0x90e40000, 0xa0e40003, // mul r0, v0, c3
    0x02000001, 0x800f0800, 0x80e40000,             // mov oC0, r0
    0x0000ffff                                      // end
};
static const DWORD pixel3[] = {
    0xffff0300,                                     // ps_3_0
    0x0200001f, 0x8000000a, 0x900f0000,             // dcl_color v0
    0x03000005, 0x800f0000, 0x90e40000, 0xa0e40003, // mul r0, v0, c3
    0x02000001, 0x800f0800, 0x80e40000,             // mov oC0, r0
    0x0000ffff                                      // end
};

// The vertex shader removes blue, the pixel shader red, and each halves alpha. Every set of
// programmable stages thus has its own color; alpha is 192, 96 or 48.
#define diffuse 0xc04080e0ul // a macro, for static initializers
static const D3DCOLOR background = 0xff102030;
static const float vertexMask[4] = {1.f, 1.f, 0.f, .5f}, pixelMask[4] = {0.f, 1.f, 1.f, .5f};

typedef struct { float position[4]; D3DCOLOR color; } Vertex4; // Also XYZRHW
typedef struct { float position[3]; D3DCOLOR color; } Vertex3;

// Pixel centers are at integers, so edges at a half have no center on them.
#define SCREEN_LOW (Low - .5f)
#define SCREEN_HIGH (High - .5f)
#define CLIP(screen) (2.f * (screen) / Size - 1.f)
#define X0 CLIP(SCREEN_LOW)
#define X1 CLIP(SCREEN_HIGH)
static const Vertex4 clipQuad[4] = {
    {{X0, -X0, .5f, 1.f}, diffuse}, {{X1, -X0, .5f, 1.f}, diffuse},
    {{X0, -X1, .5f, 1.f}, diffuse}, {{X1, -X1, .5f, 1.f}, diffuse}
};
static const Vertex3 fixedQuad[4] = {
    {{X0, -X0, .5f}, diffuse}, {{X1, -X0, .5f}, diffuse},
    {{X0, -X1, .5f}, diffuse}, {{X1, -X1, .5f}, diffuse}
};
static const Vertex4 screenQuad[4] = {
    {{SCREEN_LOW, SCREEN_LOW, .5f, 1.f}, diffuse}, {{SCREEN_HIGH, SCREEN_LOW, .5f, 1.f}, diffuse},
    {{SCREEN_LOW, SCREEN_HIGH, .5f, 1.f}, diffuse}, {{SCREEN_HIGH, SCREEN_HIGH, .5f, 1.f}, diffuse}
};

// model == 0: fixed function
typedef struct {
    const char *name;
    int model;
    DWORD fvf; // 0: use the declaration
    const void *vertices;
    UINT stride;
    const DWORD *code;
    IDirect3DVertexShader9 *shader;
} VertexStage;
typedef struct { const char *name; int model; const DWORD *code; IDirect3DPixelShader9 *shader; } PixelStage;

static VertexStage vertexStages[] = {
    {"VS2", 2, 0, clipQuad, sizeof *clipQuad, vertex2, NULL},
    {"VS3", 3, 0, clipQuad, sizeof *clipQuad, vertex3, NULL},
    {"FF(XYZ)", 0, D3DFVF_XYZ | D3DFVF_DIFFUSE, fixedQuad, sizeof *fixedQuad, NULL, NULL},
    {"FF(XYZRHW)", 0, D3DFVF_XYZRHW | D3DFVF_DIFFUSE, screenQuad, sizeof *screenQuad, NULL, NULL}
};
static PixelStage pixelStages[] = {{"PS2", 2, pixel2, NULL}, {"PS3", 3, pixel3, NULL}, {"FF", 0, NULL, NULL}};

enum AlphaTest { AlphaOff, AlphaPass, AlphaFail, AlphaCount };
static const char *const alphaNames[AlphaCount] = {"off", "pass", "fail"};

// The table at the top
static HRESULT wantedDraw(const VertexStage *v, const PixelStage *p)
{
    if (builtin || v->model == p->model) return D3D_OK;
    if (v->model != 3 && p->model != 3) return D3D_OK; // model 2 with fixed function
    return v->model && p->model ? D3DERR_INVALIDCALL : D3DERR_NOTAVAILABLE;
}

// ValidateDevice must return what the draw should, and write the pass count only on success.
#define PASS_POISON 0xdeadbeeful
static DWORD wantedPasses(HRESULT wanted) { return SUCCEEDED(wanted) ? 1 : PASS_POISON; }
static BOOL validatedAs(HRESULT wanted, HRESULT got, DWORD passes)
{
    return got == wanted && passes == wantedPasses(wanted);
}

// Adds the case to the tally, and reports it if it fails.
static void runCase(const VertexStage *v, const PixelStage *p, enum AlphaTest alpha,
                    IDirect3DVertexDeclaration9 *declaration, IDirect3DSurface9 *back, IDirect3DSurface9 *memory)
{
    const DWORD mask = (v->model ? 0xffff00 : 0xffffff) & (p->model ? 0x00ffff : 0xffffff);
    const DWORD wantedAlpha = (diffuse >> 24) >> (!!v->model + !!p->model);
    const DWORD outside = background & 0xffffff;
    D3DLOCKED_RECT locked = {0};
    DWORD passes = PASS_POISON;

    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHATESTENABLE, alpha != AlphaOff));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHAFUNC, D3DCMP_GREATEREQUAL));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHAREF,
                                       alpha == AlphaFail ? wantedAlpha + 16 : wantedAlpha - 16));
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, background, 1.f, 0));

    const HRESULT input = v->fvf ? IDirect3DDevice9_SetFVF(device, v->fvf)
                                 : IDirect3DDevice9_SetVertexDeclaration(device, declaration);
    const HRESULT bindVertex = IDirect3DDevice9_SetVertexShader(device, v->shader);
    const HRESULT bindPixel = IDirect3DDevice9_SetPixelShader(device, p->shader);
    OK(IDirect3DDevice9_BeginScene(device));
    const HRESULT validate = IDirect3DDevice9_ValidateDevice(device, &passes);
    const HRESULT draw = IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2, v->vertices, v->stride);
    const HRESULT end = IDirect3DDevice9_EndScene(device);

    // Read back over contents that no case expects.
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, 0));
    for (int y = 0; y < Size; ++y)
        for (int x = 0; x < Size; ++x) ((DWORD *)((BYTE *)locked.pBits + y * locked.Pitch))[x] = 0xffff00ff;
    OK(IDirect3DSurface9_UnlockRect(memory));
    const HRESULT read = IDirect3DDevice9_GetRenderTargetData(device, back, memory);

    const DWORD drawn = alpha == AlphaFail ? outside : diffuse & mask;
    const DWORD inside = SUCCEEDED(draw) ? drawn : outside;
    DWORD center = 0, exterior = 0;
    int wrongInside = 0, wrongOutside = 0;
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, D3DLOCK_READONLY));
    for (int y = 0; y < Size; ++y)
        for (int x = 0; x < Size; ++x) {
            const DWORD got = ((const DWORD *)((const BYTE *)locked.pBits + y * locked.Pitch))[x] & 0xffffff;
            if (x >= Low && x < High && y >= Low && y < High)
                wrongInside += got != inside;
            else
                wrongOutside += got != outside;
            if (x == Size / 2 && y == Size / 2) center = got;
            if (x == Low / 2 && y == Low / 2) exterior = got;
        }
    OK(IDirect3DSurface9_UnlockRect(memory));
    const HRESULT present = IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL);

    const HRESULT wanted = wantedDraw(v, p);
    const BOOL validated = validatedAs(wanted, validate, passes);
    tally.validated += validated;
    if (SUCCEEDED(input) && SUCCEEDED(bindVertex) && SUCCEEDED(bindPixel) && SUCCEEDED(end) && SUCCEEDED(read) &&
        SUCCEEDED(present) && draw == wanted && validated && !wrongInside && !wrongOutside) {
        ++*(draw == D3D_OK ? &tally.drawn : draw == D3DERR_INVALIDCALL ? &tally.invalid : &tally.unavailable);
        return;
    }
    ++tally.failed;
    fprintf(stderr,
            "FAIL %s %s+%s alpha=%s%s: draw %08lx, want %08lx; input %08lx vs %08lx ps %08lx "
            "validate %08lx passes %08lx, want %08lx passes %08lx; end %08lx read %08lx present %08lx; center %06lx, drawn would be %06lx, "
            "exterior %06lx, background %06lx; wrong pixels: %d inside, %d outside\n",
            dll(), v->name, p->name, alphaNames[alpha], v->model == p->model ? " (control)" : "", (DWORD)draw,
            (DWORD)wanted, (DWORD)input, (DWORD)bindVertex, (DWORD)bindPixel, (DWORD)validate, passes, (DWORD)wanted,
            wantedPasses(wanted), (DWORD)end, (DWORD)read, (DWORD)present, center, drawn, exterior, outside, wrongInside, wrongOutside);
}

static void resetTransforms(void)
{
    D3DMATRIX identity = {0};
    for (int i = 0; i < 4; ++i) identity.m[i][i] = 1.f;
    OK(IDirect3DDevice9_SetTransform(device, D3DTS_WORLD, &identity));
    OK(IDirect3DDevice9_SetTransform(device, D3DTS_VIEW, &identity));
    OK(IDirect3DDevice9_SetTransform(device, D3DTS_PROJECTION, &identity));
}

static void setFixedState(void)
{
    resetTransforms();
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_NONE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_LIGHTING, FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, FALSE));
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_COLOROP, D3DTOP_SELECTARG1));
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_COLORARG1, D3DTA_DIFFUSE));
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_ALPHAOP, D3DTOP_SELECTARG1));
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_ALPHAARG1, D3DTA_DIFFUSE));
    OK(IDirect3DDevice9_SetVertexShaderConstantF(device, 4, vertexMask, 1));
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 3, pixelMask, 1));
}

static const D3DVERTEXELEMENT9 vertex4Elements[] = {
    {0, offsetof(Vertex4, position), D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
    {0, offsetof(Vertex4, color), D3DDECLTYPE_D3DCOLOR, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_COLOR, 0},
    D3DDECL_END()
};

static void runCases(void)
{
    IDirect3DVertexDeclaration9 *declaration = NULL;
    IDirect3DSurface9 *back = NULL, *memory = NULL;
    OK(IDirect3DDevice9_CreateVertexDeclaration(device, vertex4Elements, &declaration));
    OK(IDirect3DDevice9_GetBackBuffer(device, 0, 0, D3DBACKBUFFER_TYPE_MONO, &back));
    OK(IDirect3DDevice9_CreateOffscreenPlainSurface(device, Size, Size, D3DFMT_X8R8G8B8, D3DPOOL_SYSTEMMEM, &memory,
                                                    NULL));
    for (size_t i = 0; i < COUNT(vertexStages); ++i)
        if (vertexStages[i].code)
            OK(IDirect3DDevice9_CreateVertexShader(device, vertexStages[i].code, &vertexStages[i].shader));
    for (size_t i = 0; i < COUNT(pixelStages); ++i)
        if (pixelStages[i].code)
            OK(IDirect3DDevice9_CreatePixelShader(device, pixelStages[i].code, &pixelStages[i].shader));
    setFixedState();

    for (size_t i = 0; i < COUNT(vertexStages); ++i)
        for (size_t j = 0; j < COUNT(pixelStages); ++j) {
            const VertexStage *v = &vertexStages[i];
            const PixelStage *p = &pixelStages[j];
            const BOOL mixed = v->model && p->model && v->model != p->model;
            // Mixed models draw without the alpha test only.
            for (int alpha = AlphaOff; alpha < (mixed ? AlphaPass : AlphaCount); ++alpha)
                runCase(v, p, (enum AlphaTest)alpha, declaration, back, memory);
        }

    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    for (size_t i = 0; i < COUNT(vertexStages); ++i)
        if (vertexStages[i].shader) IDirect3DVertexShader9_Release(vertexStages[i].shader);
    for (size_t i = 0; i < COUNT(pixelStages); ++i)
        if (pixelStages[i].shader) IDirect3DPixelShader9_Release(pixelStages[i].shader);
    IDirect3DSurface9_Release(memory);
    IDirect3DSurface9_Release(back);
    IDirect3DVertexDeclaration9_Release(declaration);
}

// --- one scene of model 2 and fixed function --------------------------------------------------

// c0 scales and c1 moves, in separate instructions: vs_2_0 can read one constant register in each.
static const DWORD panelVertexCode[] = {
    0xfffe0200,                                     // vs_2_0
    0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
    0x0200001f, 0x8000000a, 0x900f0001,             // dcl_color v1
    0x0200001f, 0x80000005, 0x900f0002,             // dcl_texcoord v2
    0x03000005, 0x800f0000, 0x90e40000, 0xa0e40000, // mul r0, v0, c0
    0x03000002, 0xc00f0000, 0x80e40000, 0xa0e40001, // add oPos, r0, c1
    0x02000001, 0xe0030000, 0x90e40002,             // mov oT0.xy, v2
    0x02000001, 0xd00f0000, 0x90e40001,             // mov oD0, v1
    0x0000ffff                                      // end
};
static const DWORD panelPixelCode[] = {
    0xffff0200,                                     // ps_2_0
    0x0200001f, 0x80000000, 0xb0030000,             // dcl t0.xy
    0x0200001f, 0x80000000, 0x900f0000,             // dcl v0
    0x0200001f, 0x90000000, 0xa00f0800,             // dcl_2d s0
    0x03000042, 0x800f0000, 0xb0e40000, 0xa0e40800, // texld r0, t0, s0
    0x03000005, 0x800f0001, 0x80e40000, 0x90e40000, // mul r1, r0, v0
    0x03000005, 0x800f0000, 0x80e40001, 0xa0e40000, // mul r0, r1, c0
    0x02000001, 0x800f0800, 0x80e40000,             // mov oC0, r0
    0x0000ffff                                      // end
};

// Panels are in rows of three. Their edges are at halves, so no pixel center is on an edge or
// between two texels. With this aspect ratio none is on the diagonal either.
enum {
    PanelWidth = 16, PanelHeight = 12, Columns = 3,
    CutLeft = 3, CutTop = 2, CutRight = 13, CutBottom = 9 // The scissor within a panel leaves some of each texel.
};
typedef struct { float position[3]; D3DCOLOR color; float texcoord[2]; } PanelVertex;
typedef struct { float position[4]; D3DCOLOR color; float texcoord[2]; } PanelScreenVertex;

enum { ByShader, ByWorld, OnScreen };
static VertexStage panelVertexStages[] = {
    {"VS2", 2, 0, NULL, sizeof(PanelVertex), panelVertexCode, NULL},
    {"FF(XYZ)", 0, D3DFVF_XYZ | D3DFVF_DIFFUSE | D3DFVF_TEX1, NULL, sizeof(PanelVertex), NULL, NULL},
    {"FF(XYZRHW)", 0, D3DFVF_XYZRHW | D3DFVF_DIFFUSE | D3DFVF_TEX1, NULL, sizeof(PanelScreenVertex), NULL, NULL}
};
enum { Fixed, Shaded };
static PixelStage panelPixelStages[] = {{"FF", 0, NULL, NULL}, {"PS2", 2, panelPixelCode, NULL}};

// All factors are 0 or 1, so products are bitwise ANDs. Added to the background, no channel overflows.
static const D3DCOLOR panelTexels[4] = {0xff604020, 0x00208060, 0x00c0a040, 0xffa0c080};
static const float panelMask[4] = {1.f, 0.f, 1.f, 1.f}; // The pixel shader's c0, and as a color:
#define PANEL_MASK 0xffff00fful

static const struct Panel {
    int vertex, pixel;
    BOOL modulate; // Stage 0 is TEXTURE * DIFFUSE, not TEXTURE. A pixel shader must ignore it.
    BOOL tested, blended, cut;
    D3DCOLOR color;
} panels[] = {
    // vertex   pixel   modulate tested blended cut
    {ByWorld,  Fixed,  TRUE,  FALSE, FALSE, FALSE, 0xffffff00}, // control
    {ByShader, Fixed,  FALSE, TRUE,  FALSE, FALSE, 0x00ff0000}, // The alpha tested is the texture's.
    {ByShader, Fixed,  TRUE,  FALSE, FALSE, FALSE, 0xff00ffff},
    {ByWorld,  Shaded, FALSE, FALSE, FALSE, FALSE, 0xffffff00},
    {ByShader, Shaded, FALSE, FALSE, FALSE, FALSE, 0xff00ffff}, // control
    {OnScreen, Shaded, FALSE, FALSE, FALSE, FALSE, 0xffffffff},
    {ByShader, Fixed,  TRUE,  TRUE,  TRUE,  FALSE, 0xffff00ff},
    {ByWorld,  Shaded, FALSE, TRUE,  TRUE,  TRUE,  0xff00ffff},
    {OnScreen, Fixed,  TRUE,  FALSE, FALSE, TRUE,  0xff00ff00}, // control
    {ByShader, Fixed,  FALSE, FALSE, TRUE,  TRUE,  0xff0000ff},
    {OnScreen, Shaded, FALSE, TRUE,  FALSE, TRUE,  0xffff00ff},
    {ByShader, Shaded, FALSE, TRUE,  TRUE,  TRUE,  0xffffffff}  // control
};

static int panelLeft(size_t i) { return 2 + 20 * (int)(i % Columns); }
static int panelTop(size_t i) { return 2 + 15 * (int)(i / Columns); }

// What a successful draw of the panel does to the image
static void expectPanel(DWORD want[Size][Size], size_t i)
{
    const struct Panel *panel = &panels[i];
    for (int y = 0; y < PanelHeight; ++y)
        for (int x = 0; x < PanelWidth; ++x) {
            DWORD *pixel = &want[panelTop(i) + y][panelLeft(i) + x];
            DWORD color = panelTexels[(y >= PanelHeight / 2) * 2 + (x >= PanelWidth / 2)];
            if (panel->pixel == Shaded) color &= panel->color & PANEL_MASK;
            else if (panel->modulate) color &= panel->color;
            if (panel->cut && (x < CutLeft || x >= CutRight || y < CutTop || y >= CutBottom)) continue;
            if (panel->tested && color >> 24 < 128) continue;
            *pixel = (panel->blended ? *pixel : 0) + (color & 0xffffff);
        }
}

// The world matrix and c1 change only for the stage that uses them. For the others they are stale,
// and would misplace the panel. ValidateDevice comes after all state changes, right before the draw,
// so an answer left over from an earlier panel shows.
static HRESULT drawPanel(size_t i, IDirect3DVertexDeclaration9 *declaration, HRESULT *validate, DWORD *passes)
{
    static const float scale[4] = {2.f * PanelWidth / Size, -2.f * PanelHeight / Size, 1.f, 1.f};
    const struct Panel *panel = &panels[i];
    const VertexStage *v = &panelVertexStages[panel->vertex];
    const float left = (float)panelLeft(i) - .5f, top = (float)panelTop(i) - .5f;
    const float offset[4] = {CLIP(left), -CLIP(top), 0.f, 0.f};
    const RECT cut = {panelLeft(i) + CutLeft, panelTop(i) + CutTop, panelLeft(i) + CutRight, panelTop(i) + CutBottom};
    const DWORD operation = panel->modulate ? D3DTOP_MODULATE : D3DTOP_SELECTARG1;
    PanelVertex unit[4];
    PanelScreenVertex screen[4];
    for (int corner = 0; corner < 4; ++corner) {
        const float x = (float)(corner & 1), y = (float)(corner >> 1);
        unit[corner] = (PanelVertex){{x, y, .5f}, panel->color, {x, y}};
        screen[corner] = (PanelScreenVertex){
            {left + x * PanelWidth, top + y * PanelHeight, .5f, 1.f}, panel->color, {x, y}
        };
    }

    if (panel->vertex == ByShader) {
        OK(IDirect3DDevice9_SetVertexShaderConstantF(device, 0, scale, 1));
        OK(IDirect3DDevice9_SetVertexShaderConstantF(device, 1, offset, 1));
    } else if (panel->vertex == ByWorld) {
        D3DMATRIX world = {0};
        for (int k = 0; k < 4; ++k) world.m[k][k] = scale[k];
        world.m[3][0] = offset[0];
        world.m[3][1] = offset[1];
        OK(IDirect3DDevice9_SetTransform(device, D3DTS_WORLD, &world));
    }
    if (v->fvf) OK(IDirect3DDevice9_SetFVF(device, v->fvf));
    else OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    OK(IDirect3DDevice9_SetVertexShader(device, v->shader));
    OK(IDirect3DDevice9_SetPixelShader(device, panelPixelStages[panel->pixel].shader));
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_COLOROP, operation));
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_ALPHAOP, operation));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHATESTENABLE, panel->tested));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, panel->blended));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_SCISSORTESTENABLE, panel->cut));
    if (panel->cut) OK(IDirect3DDevice9_SetScissorRect(device, &cut));
    *passes = PASS_POISON;
    *validate = IDirect3DDevice9_ValidateDevice(device, passes);
    return IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2,
                                            panel->vertex == OnScreen ? (const void *)screen : unit, v->stride);
}

static IDirect3DTexture9 *createTexture(const D3DCOLOR texels[4])
{
    IDirect3DTexture9 *texture = NULL;
    D3DLOCKED_RECT locked = {0};
    OK(IDirect3DDevice9_CreateTexture(device, 2, 2, 1, D3DUSAGE_DYNAMIC, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT, &texture,
                                      NULL));
    OK(IDirect3DTexture9_LockRect(texture, 0, &locked, NULL, D3DLOCK_DISCARD));
    for (int y = 0; y < 2; ++y) memcpy((BYTE *)locked.pBits + y * locked.Pitch, texels + y * 2, 8);
    OK(IDirect3DTexture9_UnlockRect(texture, 0));
    return texture;
}

static void setPanelState(IDirect3DTexture9 *texture)
{
    OK(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)texture));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MINFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAGFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_COLORARG1, D3DTA_TEXTURE));
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_COLORARG2, D3DTA_DIFFUSE));
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_ALPHAARG1, D3DTA_TEXTURE));
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_ALPHAARG2, D3DTA_DIFFUSE));
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_TEXCOORDINDEX, 0));
    OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_TEXTURETRANSFORMFLAGS, D3DTTFF_DISABLE));
    OK(IDirect3DDevice9_SetTextureStageState(device, 1, D3DTSS_COLOROP, D3DTOP_DISABLE));
    OK(IDirect3DDevice9_SetTextureStageState(device, 1, D3DTSS_ALPHAOP, D3DTOP_DISABLE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHAFUNC, D3DCMP_GREATEREQUAL));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHAREF, 128));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_SRCBLEND, D3DBLEND_ONE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_DESTBLEND, D3DBLEND_ONE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_BLENDOP, D3DBLENDOP_ADD));
    // Set once: it must survive the draws without a pixel shader.
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, panelMask, 1));
}

// Reads the surface back over contents that are wrong everywhere.
static void readBack(IDirect3DSurface9 *surface, IDirect3DSurface9 *memory, DWORD want[Size][Size])
{
    D3DLOCKED_RECT locked = {0};
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, 0));
    for (int y = 0; y < Size; ++y)
        for (int x = 0; x < Size; ++x) ((DWORD *)((BYTE *)locked.pBits + y * locked.Pitch))[x] = ~want[y][x];
    OK(IDirect3DSurface9_UnlockRect(memory));
    OK(IDirect3DDevice9_GetRenderTargetData(device, surface, memory));
}

// Draws all panels in one scene, with no flush or readback before its end, and compares the whole
// image. The image follows from wantedDraw, never from what the draws returned.
static BOOL runScene(void)
{
    static const D3DVERTEXELEMENT9 elements[] = {
        {0, offsetof(PanelVertex, position), D3DDECLTYPE_FLOAT3, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
        {0, offsetof(PanelVertex, color), D3DDECLTYPE_D3DCOLOR, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_COLOR, 0},
        {0, offsetof(PanelVertex, texcoord), D3DDECLTYPE_FLOAT2, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_TEXCOORD, 0},
        D3DDECL_END()
    };
    static DWORD want[Size][Size];
    IDirect3DVertexShader9 **vertex = &panelVertexStages[ByShader].shader;
    IDirect3DPixelShader9 **pixel = &panelPixelStages[Shaded].shader;
    IDirect3DVertexDeclaration9 *declaration = NULL;
    IDirect3DSurface9 *back = NULL, *memory = NULL;
    D3DLOCKED_RECT locked = {0};
    HRESULT results[COUNT(panels)], validations[COUNT(panels)];
    DWORD passes[COUNT(panels)];
    int drawn = 0, wrongResults = 0, wrongValidations = 0, wrongPixels = 0;

    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    OK(IDirect3DDevice9_CreateVertexShader(device, panelVertexCode, vertex));
    OK(IDirect3DDevice9_CreatePixelShader(device, panelPixelCode, pixel));
    OK(IDirect3DDevice9_GetBackBuffer(device, 0, 0, D3DBACKBUFFER_TYPE_MONO, &back));
    OK(IDirect3DDevice9_CreateOffscreenPlainSurface(device, Size, Size, D3DFMT_X8R8G8B8, D3DPOOL_SYSTEMMEM, &memory,
                                                    NULL));
    IDirect3DTexture9 *texture = createTexture(panelTexels);
    setPanelState(texture);

    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, background, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));
    for (size_t i = 0; i < COUNT(panels); ++i) results[i] = drawPanel(i, declaration, &validations[i], &passes[i]);
    OK(IDirect3DDevice9_EndScene(device));

    for (int y = 0; y < Size; ++y)
        for (int x = 0; x < Size; ++x) want[y][x] = background & 0xffffff;
    for (size_t i = 0; i < COUNT(panels); ++i) {
        const VertexStage *v = &panelVertexStages[panels[i].vertex];
        const PixelStage *p = &panelPixelStages[panels[i].pixel];
        const HRESULT wanted = wantedDraw(v, p);
        if (SUCCEEDED(wanted)) {
            expectPanel(want, i);
            ++drawn;
        }
        if (!validatedAs(wanted, validations[i], passes[i])) {
            ++wrongValidations;
            fprintf(stderr,
                    "FAIL %s scene, panel %d, %s+%s: validate %08lx passes %08lx, want %08lx passes %08lx; "
                    "draw %08lx\n",
                    dll(), (int)i, v->name, p->name, (DWORD)validations[i], passes[i], (DWORD)wanted,
                    wantedPasses(wanted), (DWORD)results[i]);
        }
        if (results[i] == wanted) continue;
        ++wrongResults;
        fprintf(stderr, "FAIL %s scene, panel %d, %s+%s: draw %08lx, want %08lx\n", dll(), (int)i, v->name, p->name,
                (DWORD)results[i], (DWORD)wanted);
    }

    readBack(back, memory, want);
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, D3DLOCK_READONLY));
    for (int y = 0; y < Size; ++y)
        for (int x = 0; x < Size; ++x) {
            const DWORD got = ((const DWORD *)((const BYTE *)locked.pBits + y * locked.Pitch))[x] & 0xffffff;
            if (got != want[y][x] && !wrongPixels++)
                fprintf(stderr, "FAIL %s scene: first wrong pixel %d,%d: got %06lx, want %06lx\n", dll(), x, y, got,
                        want[y][x]);
        }
    OK(IDirect3DSurface9_UnlockRect(memory));
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));
    fprintf(stderr,
            "stage-pairs.c: %s: scene: %d draws wanted, %d rejections; %d wrong results, %d wrong validations, "
            "%d wrong pixels\n",
            dll(), drawn, (int)COUNT(panels) - drawn, wrongResults, wrongValidations, wrongPixels);

    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    OK(IDirect3DDevice9_SetTexture(device, 0, NULL));
    IDirect3DVertexShader9_Release(*vertex);
    IDirect3DPixelShader9_Release(*pixel);
    IDirect3DTexture9_Release(texture);
    IDirect3DSurface9_Release(memory);
    IDirect3DSurface9_Release(back);
    IDirect3DVertexDeclaration9_Release(declaration);
    return !wrongResults && !wrongValidations && !wrongPixels;
}

// --- fixed-function varyings read by ps_2_0 ----------------------------------------------------

static const DWORD readV1[] = {
    0xffff0200,                         // ps_2_0
    0x0200001f, 0x80000000, 0x900f0001, // dcl v1
    0x02000001, 0x800f0000, 0x90e40001, // mov r0, v1
    0x02000001, 0x800f0800, 0x80e40000, // mov oC0, r0
    0x0000ffff                          // end
};
static const DWORD readT0[] = {
    0xffff0200,                         // ps_2_0
    0x0200001f, 0x80000000, 0xb00f0000, // dcl t0
    0x02000001, 0x800f0000, 0xb0e40000, // mov r0, t0
    0x02000001, 0x800f0800, 0x80e40000, // mov oC0, r0
    0x0000ffff                          // end
};
static const DWORD readT7[] = {
    0xffff0200,                         // ps_2_0
    0x0200001f, 0x80000000, 0xb00f0007, // dcl t7
    0x02000001, 0x800f0000, 0xb0e40007, // mov r0, t7
    0x02000001, 0x800f0800, 0x80e40000, // mov oC0, r0
    0x0000ffff                          // end
};
static const DWORD readSparse[] = {
    0xffff0200,                         // ps_2_0
    0x0200001f, 0x80000000, 0xb00f0000, // dcl t0
    0x0200001f, 0x80000000, 0xb00f0007, // dcl t7
    0x02000001, 0x80050000, 0xb0000000, // mov r0.xz, t0.x
    0x02000001, 0x800a0000, 0xb0550007, // mov r0.yw, t7.y
    0x02000001, 0x800f0800, 0x80e40000, // mov oC0, r0
    0x0000ffff                          // end
};
static const DWORD readSampled[] = {
    0xffff0200,                                     // ps_2_0
    0x0200001f, 0x80000000, 0xb0030000,             // dcl t0.xy
    0x0200001f, 0x80000000, 0xb0030007,             // dcl t7.xy
    0x0200001f, 0x90000000, 0xa00f0800,             // dcl_2d s0
    0x0200001f, 0x90000000, 0xa00f0803,             // dcl_2d s3
    0x03000042, 0x800f0000, 0xb0e40000, 0xa0e40800, // texld r0, t0, s0
    0x03000042, 0x800f0001, 0xb0e40007, 0xa0e40803, // texld r1, t7, s3
    0x02000001, 0x800a0000, 0x80e40001,             // mov r0.yw, r1
    0x02000001, 0x800f0800, 0x80e40000,             // mov oC0, r0
    0x0000ffff                                      // end
};
static const DWORD readTinted[] = {
    0xffff0200,                                     // ps_2_0
    0x0200001f, 0x80000000, 0xb0030000,             // dcl t0.xy
    0x0200001f, 0x90000000, 0xa00f0800,             // dcl_2d s0
    0x03000042, 0x800f0000, 0xb0e40000, 0xa0e40800, // texld r0, t0, s0
    0x03000005, 0x800f0000, 0x80e40000, 0xa0e4001f, // mul r0, r0, c31
    0x02000001, 0x800f0800, 0x80e40000,             // mov oC0, r0
    0x0000ffff                                      // end
};
static const DWORD readTintedTwice[] = {
    0xffff0200,                                     // ps_2_0
    0x0200001f, 0x80000000, 0xb0030000,             // dcl t0.xy
    0x0200001f, 0x90000000, 0xa00f0800,             // dcl_2d s0
    0x03000042, 0x800f0000, 0xb0e40000, 0xa0e40800, // texld r0, t0, s0
    0x03000005, 0x800f0000, 0x80e40000, 0xa0e4001f, // mul r0, r0, c31
    0x02000001, 0x800f0800, 0x80e40000,             // mov oC0, r0
    0x02000001, 0x800f0801, 0x80e40000,             // mov oC1, r0
    0x0000ffff                                      // end
};
static const DWORD readSum[] = {
    0xffff0200,                                                             // ps_2_0
    0x0200001f, 0x80000000, 0xb00f0000, 0x0200001f, 0x80000000, 0xb00f0001, // dcl t0, dcl t1
    0x0200001f, 0x80000000, 0xb00f0002, 0x0200001f, 0x80000000, 0xb00f0003, // dcl t2, dcl t3
    0x0200001f, 0x80000000, 0xb00f0004, 0x0200001f, 0x80000000, 0xb00f0005, // dcl t4, dcl t5
    0x0200001f, 0x80000000, 0xb00f0006, 0x0200001f, 0x80000000, 0xb00f0007, // dcl t6, dcl t7
    0x02000001, 0x800f0000, 0xb0e40000,                                     // mov r0, t0
    0x03000002, 0x800f0000, 0x80e40000, 0xb0e40001,                         // add r0, r0, t1
    0x03000002, 0x800f0000, 0x80e40000, 0xb0e40002,                         // add r0, r0, t2
    0x03000002, 0x800f0000, 0x80e40000, 0xb0e40003,                         // add r0, r0, t3
    0x03000002, 0x800f0000, 0x80e40000, 0xb0e40004,                         // add r0, r0, t4
    0x03000002, 0x800f0000, 0x80e40000, 0xb0e40005,                         // add r0, r0, t5
    0x03000002, 0x800f0000, 0x80e40000, 0xb0e40006,                         // add r0, r0, t6
    0x03000002, 0x800f0000, 0x80e40000, 0xb0e40007,                         // add r0, r0, t7
    0x02000001, 0x800f0800, 0x80e40000,                                     // mov oC0, r0
    0x0000ffff                                                              // end
};
static const DWORD readAll[] = {
    0xffff0200,                                                             // ps_2_0
    0x0200001f, 0x80000000, 0x900f0000, 0x0200001f, 0x80000000, 0x900f0001, // dcl v0, dcl v1
    0x0200001f, 0x80000000, 0xb00f0000, 0x0200001f, 0x80000000, 0xb00f0001, // dcl t0, dcl t1
    0x0200001f, 0x80000000, 0xb00f0002, 0x0200001f, 0x80000000, 0xb00f0003, // dcl t2, dcl t3
    0x0200001f, 0x80000000, 0xb00f0004, 0x0200001f, 0x80000000, 0xb00f0005, // dcl t4, dcl t5
    0x0200001f, 0x80000000, 0xb00f0006, 0x0200001f, 0x80000000, 0xb00f0007, // dcl t6, dcl t7
    0x02000001, 0x800f0000, 0xb0e40000,                                     // mov r0, t0
    0x03000002, 0x800f0000, 0x80e40000, 0xb0e40001,                         // add r0, r0, t1
    0x03000002, 0x800f0000, 0x80e40000, 0xb0e40002,                         // add r0, r0, t2
    0x03000002, 0x800f0000, 0x80e40000, 0xb0e40003,                         // add r0, r0, t3
    0x03000002, 0x800f0000, 0x80e40000, 0xb0e40004,                         // add r0, r0, t4
    0x03000002, 0x800f0000, 0x80e40000, 0xb0e40005,                         // add r0, r0, t5
    0x03000002, 0x800f0000, 0x80e40000, 0xb0e40006,                         // add r0, r0, t6
    0x03000002, 0x800f0000, 0x80e40000, 0xb0e40007,                         // add r0, r0, t7
    0x03000005, 0x800f0000, 0x80e40000, 0x90e40000,                         // mul r0, r0, v0
    0x03000005, 0x800f0000, 0x80e40000, 0x90e40001,                         // mul r0, r0, v1
    0x02000001, 0x800f0800, 0x80e40000,                                     // mov oC0, r0
    0x0000ffff                                                              // end
};
static const DWORD readConstant[] = {
    0xffff0200,                         // ps_2_0
    0x02000001, 0x800f0000, 0xa0e40000, // mov r0, c0
    0x02000001, 0x800f0800, 0x80e40000, // mov oC0, r0
    0x0000ffff                          // end
};

// pixel2 that also writes a depth, which table fog must not read
static const DWORD depthPixelCode[] = {
    0xffff0200,                                                             // ps_2_0
    0x0200001f, 0x80000000, 0x900f0000,                                     // dcl v0
    0x05000051, 0xa00f0005, 0x3f600000, 0x3f600000, 0x3f600000, 0x3f600000, // def c5, .875 (all four)
    0x03000005, 0x800f0000, 0x90e40000, 0xa0e40003,                         // mul r0, v0, c3
    0x02000001, 0x800f0001, 0xa0e40005,                                     // mov r1, c5
    0x02000001, 0x800f0800, 0x80e40000,                                     // mov oC0, r0
    0x02000001, 0x900f0800, 0x80000001,                                     // mov oDepth, r1.x
    0x0000ffff                                                              // end
};

enum { V1, T0, T7, Sparse, Sampled, Tinted, TintedTwice, Sum, All, Constant, Masked, MaskedDepth, Masked3, NoShader };
static PixelStage varyingStages[] = {
    {"v1", 2, readV1, NULL}, {"t0", 2, readT0, NULL}, {"t7", 2, readT7, NULL},
    {"t0.x t7.y t0.x t7.y", 2, readSparse, NULL}, {"s0(t0).rb s3(t7).ga", 2, readSampled, NULL},
    {"s0(t0)*c31", 2, readTinted, NULL}, {"s0(t0)*c31 to oC0 and oC1", 2, readTintedTwice, NULL},
    {"t0+..+t7", 2, readSum, NULL}, {"(t0+..+t7)*v0*v1", 2, readAll, NULL},
    {"c0", 2, readConstant, NULL}, {"v0*c3", 2, pixel2, NULL}, {"v0*c3 and oDepth", 2, depthPixelCode, NULL},
    {"PS3 v0*c3", 3, pixel3, NULL}, {"FF", 0, NULL, NULL}
};

// Values of specular. Gradient: its alpha runs from 0 at the left edge to 0xfc at the right one, and
// for FullGradient to 0xff. SpecularOnly and PayloadOnly: the vertices have no diffuse color, and
// specularOnly or payload everywhere.
enum { Gradient = 2, FullGradient, SpecularOnly, PayloadOnly };
static const D3DCOLOR specularOnly = 0x550f365a; // As a fog factor, 1/3
static const D3DCOLOR payload = 0x90103450;

// What the vertices lack reads as 0, except w of a set that has fewer than four components: 1.
static const struct Varying {
    int stage;
    const char *sizes; // The number of components of each texture coordinate set, from set 0
    int specular; // Do the vertices have that color? FALSE, TRUE or a value above
    D3DCOLOR want;
} varyings[] = {
    {V1,     "",         TRUE,  0x4d123456},
    {V1,     "22222222", TRUE,  0x4d123456},
    {V1,     "",         FALSE, 0x00000000},
    {V1,     "22222222", FALSE, 0x00000000},
    {T0,     "2",        FALSE, 0xff111200},
    {T0,     "4",        FALSE, 0x14111213},
    {T7,     "22222222", FALSE, 0xff818200},
    {T7,     "44444444", FALSE, 0x84818283},
    {T7,     "13222224", FALSE, 0x84818283},
    {T7,     "2",        FALSE, 0x00000000},
    {Sparse, "22222222", FALSE, 0x82118211},
    {Sparse, "13222224", FALSE, 0x82118211},
    {Sparse, "2",        FALSE, 0x00110011},
    {Sampled, "22222222", FALSE, 0}, // sampledColor instead
    {Sum,    "22222222", FALSE, 0xff79ae00},
    {Sum,    "44444444", FALSE, 0xc079ae32},
    {Sum,    "13222224", FALSE, 0xff79ae02},
    {All,    "44444444", TRUE,  0xc0000032}, // Without v0 green would remain, without v1 red.
    {All,    "13222224", TRUE,  0xff000002},
    {NoShader, "",       TRUE,  diffuse} // With SPECULARENABLE: specularSum
};
static const D3DCOLOR specularSum = 0xc052b4ff; // diffuse + 0x123456, saturated, with the alpha of diffuse

// In units of 1/255. Elsewhere component k of set i is 0x10 * (i + 1) + k + 1, but those sums saturate.
static const BYTE sumTexcoords[8][4] = {
    {1, 0, 3, 10}, {3, 5, 1, 13}, {7, 9, 4, 17}, {11, 14, 6, 21},
    {16, 20, 8, 25}, {21, 30, 11, 31}, {28, 41, 16, 35}, {34, 55, 1, 40}
};

// Each draw covers the middle of its own cell of the image, and must leave the rest of it.
enum { CellPitch = 8, CellLow = 2, CellHigh = 6, CellColumns = Size / CellPitch, Cells = CellColumns * CellColumns };

// The texture in s3; s0 has panelTexels. In each channel these differ from each other, from all of
// panelTexels, and from 0 and 255.
static const D3DCOLOR sampledTexels[4] = {0x4d90e010, 0x87301050, 0xb3f070a0, 0xd25090d0};

// t0 runs from 0 to 1 across the quad and t7 from 1 to 0, so t7 selects the opposite texel. Pixel
// centers are at odd eighths, never between two texels. x and y are within the cell.
static D3DCOLOR sampledColor(int x, int y)
{
    const int texel = (y >= CellPitch / 2) * 2 + (x >= CellPitch / 2);
    return (panelTexels[texel] & 0x00ff00ff) | (sampledTexels[3 - texel] & 0xff00ff00);
}

// What else varies from the left edge to the right one: z from 0 to 1, not .5 everywhere, or all
// texture coordinates from -.5 to 1.5. NearDepth: nothing varies, but z is .25.
enum Ramp { NoRamp, DepthRamp, TexcoordRamp, NearDepth };

// The corners of the quad in a cell, on the screen
static float cellX(int cell, int corner)
{
    return (float)(cell % CellColumns * CellPitch + (corner & 1 ? CellHigh : CellLow)) - .5f;
}
static float cellY(int cell, int corner)
{
    return (float)(cell / CellColumns * CellPitch + (corner & 2 ? CellHigh : CellLow)) - .5f;
}

static HRESULT drawQuad(const void *vertices, UINT stride, HRESULT *validate, DWORD *passes)
{
    *passes = PASS_POISON;
    *validate = IDirect3DDevice9_ValidateDevice(device, passes);
    return IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2, vertices, stride);
}

static HRESULT drawVarying(const struct Varying *row, BOOL onScreen, enum Ramp ramp, int cell, HRESULT *validate,
                           DWORD *passes)
{
    static const DWORD formats[] = {
        0, D3DFVF_TEXTUREFORMAT1, D3DFVF_TEXTUREFORMAT2, D3DFVF_TEXTUREFORMAT3, D3DFVF_TEXTUREFORMAT4
    };
    D3DCOLOR colors[2] = {row->stage == All ? 0xffff00ff : diffuse, row->stage == All ? 0xff00ffff : 0x4d123456};
    const int sets = (int)strlen(row->sizes);
    const int firstColor = row->specular >= SpecularOnly;
    float vertices[4 * (4 + 2 + 8 * 4)] = {0}, *out = vertices;
    DWORD fvf = (onScreen ? D3DFVF_XYZRHW : D3DFVF_XYZ) | (firstColor ? 0 : D3DFVF_DIFFUSE) |
                (row->specular ? D3DFVF_SPECULAR : 0) | (DWORD)sets << D3DFVF_TEXCOUNT_SHIFT;
    if (firstColor) colors[1] = row->specular == PayloadOnly ? payload : specularOnly;
    for (int i = 0; i < sets; ++i) fvf |= formats[row->sizes[i] - '0'] << (16 + 2 * i);

    for (int corner = 0; corner < 4; ++corner) {
        const float x = cellX(cell, corner), y = cellY(cell, corner);
        *out++ = onScreen ? x : CLIP(x);
        *out++ = onScreen ? y : -CLIP(y);
        *out++ = ramp == DepthRamp ? (float)(corner & 1) : ramp == NearDepth ? .25f : .5f;
        if (onScreen) *out++ = 1.f;
        if (row->specular == Gradient) colors[1] = corner & 1 ? 0xfc123456 : 0x00123456;
        if (row->specular == FullGradient) colors[1] = corner & 1 ? 0xff123456 : 0x00123456;
        for (int i = firstColor; i < 1 + !!row->specular; ++i) memcpy(out++, &colors[i], sizeof *colors);
        for (int i = 0; i < sets; ++i)
            for (int k = 0; k < row->sizes[i] - '0'; ++k)
                if (ramp == TexcoordRamp)
                    *out++ = corner & 1 ? 1.5f : -.5f;
                else if (row->stage >= Sampled && row->stage <= TintedTwice && (i == 0 || i == 7))
                    *out++ = (float)((corner >> k & 1) ^ (i == 7));
                else
                    *out++ = (float)(row->stage >= Sum ? sumTexcoords[i][k] : 0x10 * (i + 1) + k + 1) / 255.f;
    }

    OK(IDirect3DDevice9_SetFVF(device, fvf));
    OK(IDirect3DDevice9_SetPixelShader(device, varyingStages[row->stage].shader));
    return drawQuad(vertices, (UINT)((out - vertices) / 4 * sizeof *vertices), validate, passes);
}

static void checkState(D3DRENDERSTATETYPE key, DWORD want)
{
    DWORD state = PASS_POISON;
    CHECK(IDirect3DDevice9_GetRenderState(device, key, &state) == D3D_OK);
    CHECK(state == want);
}

// Sets a state. If the value is unsupported, the state must be 0 now, FALSE or D3DFOG_NONE; setting it
// must fail and leave it 0. Setting 0 must always succeed, whatever the state is.
static void setSwitch(D3DRENDERSTATETYPE key, DWORD value, BOOL supported)
{
    CHECK(IDirect3DDevice9_SetRenderState(device, key, value) ==
          (value && !supported ? D3DERR_INVALIDCALL : D3D_OK));
    checkState(key, supported ? value : 0);
}
// The value must be refused, and the state keep the one it has.
static void refuseState(D3DRENDERSTATETYPE key, DWORD value)
{
    DWORD kept = PASS_POISON;
    OK(IDirect3DDevice9_GetRenderState(device, key, &kept));
    CHECK(IDirect3DDevice9_SetRenderState(device, key, value) == D3DERR_INVALIDCALL);
    checkState(key, kept);
}
static void setSpecular(BOOL enable) { setSwitch(D3DRS_SPECULARENABLE, enable, TRUE); }
static void setFog(BOOL enable) { setSwitch(D3DRS_FOGENABLE, enable, TRUE); }

// One scene of draws, each in its own cell. All must succeed, unless what the cell wants is changed.
static struct {
    IDirect3DSurface9 *back, *targets[2], *memory;
    int targetCount;
    DWORD want[2][Size][Size]; // By target
    struct {
        const char *vertex, *state; // For reports
        struct Varying row;
        HRESULT wantedDraw, wantedValidate, draw, validate;
        DWORD passes;
    } cells[Cells];
    int count;
} grid;

// Only the first target is bound; a second one is cleared and compared too.
static void beginGrid(int targetCount)
{
    grid.count = 0;
    grid.targetCount = targetCount;
    // Alpha shows the fourth component. The back buffer has none, so draw to a target that does.
    OK(IDirect3DDevice9_GetRenderTarget(device, 0, &grid.back));
    OK(IDirect3DDevice9_CreateOffscreenPlainSurface(device, Size, Size, D3DFMT_A8R8G8B8, D3DPOOL_SYSTEMMEM,
                                                    &grid.memory, NULL));
    for (size_t i = 0; i < COUNT(varyingStages); ++i)
        if (varyingStages[i].code)
            OK(IDirect3DDevice9_CreatePixelShader(device, varyingStages[i].code, &varyingStages[i].shader));
    setFixedState();
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHATESTENABLE, FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_SCISSORTESTENABLE, FALSE));
    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    for (int target = targetCount - 1; target >= 0; --target) {
        OK(IDirect3DDevice9_CreateRenderTarget(device, Size, Size, D3DFMT_A8R8G8B8, D3DMULTISAMPLE_NONE, 0, FALSE,
                                               &grid.targets[target], NULL));
        OK(IDirect3DDevice9_SetRenderTarget(device, 0, grid.targets[target]));
        OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, background, 1.f, 0));
        for (int y = 0; y < Size; ++y)
            for (int x = 0; x < Size; ++x) grid.want[target][y][x] = background;
    }
    OK(IDirect3DDevice9_BeginScene(device));
}

// Takes the next cell, which wants the row. The caller draws in it.
static int addCell(const char *vertex, const char *state, struct Varying row)
{
    const int cell = grid.count++;
    const int left = cell % CellColumns * CellPitch, top = cell / CellColumns * CellPitch;
    CHECK(cell < Cells);
    grid.cells[cell].vertex = vertex;
    grid.cells[cell].state = state;
    grid.cells[cell].row = row;
    grid.cells[cell].wantedDraw = grid.cells[cell].wantedValidate = D3D_OK;
    for (int y = CellLow; y < CellHigh; ++y)
        for (int x = CellLow; x < CellHigh; ++x)
            grid.want[0][top + y][left + x] = row.stage == Sampled ? sampledColor(x, y) : row.want;
    return cell;
}

// Draws the row in the next cell, with the vertex shader that is set.
static void drawCell(const char *vertex, const char *state, struct Varying row, BOOL onScreen, enum Ramp ramp)
{
    const int cell = addCell(vertex, state, row);
    grid.cells[cell].draw = drawVarying(&row, onScreen, ramp, cell, &grid.cells[cell].validate,
                                        &grid.cells[cell].passes);
}

// Replaces what the last cell should have in a target: the color of each column.
static void expectCell(int target, const D3DCOLOR columns[CellHigh - CellLow])
{
    const int cell = grid.count - 1;
    const int left = cell % CellColumns * CellPitch, top = cell / CellColumns * CellPitch;
    for (int y = CellLow; y < CellHigh; ++y)
        for (int x = CellLow; x < CellHigh; ++x) grid.want[target][top + y][left + x] = columns[x - CellLow];
}

// Compares one whole target, and with the first one all results. Reports and counts the wrong cells.
static int compareTarget(const char *name, int target)
{
    DWORD (*const want)[Size] = grid.want[target];
    D3DLOCKED_RECT locked = {0};
    int failed = 0;
    readBack(grid.targets[target], grid.memory, want);
    OK(IDirect3DSurface9_LockRect(grid.memory, &locked, NULL, D3DLOCK_READONLY));
    for (int cell = 0; cell < Cells; ++cell) {
        int wrong = 0, wrongX = 0, wrongY = 0;
        DWORD wrongPixel = 0;
        for (int i = 0; i < CellPitch * CellPitch; ++i) {
            const int x = cell % CellColumns * CellPitch + i % CellPitch;
            const int y = cell / CellColumns * CellPitch + i / CellPitch;
            const DWORD got = ((const DWORD *)((const BYTE *)locked.pBits + y * locked.Pitch))[x];
            if (got == want[y][x] || wrong++) continue;
            wrongX = x;
            wrongY = y;
            wrongPixel = got;
        }
        const BOOL drawn = cell < grid.count;
        const HRESULT wantDraw = grid.cells[cell].wantedDraw, wantValidate = grid.cells[cell].wantedValidate;
        const HRESULT draw = grid.cells[cell].draw, validate = grid.cells[cell].validate;
        const DWORD passes = grid.cells[cell].passes;
        if (!wrong && (target || !drawn || (draw == wantDraw && validatedAs(wantValidate, validate, passes)))) continue;
        ++failed;
        if (drawn) {
            const struct Varying *row = &grid.cells[cell].row;
            fprintf(stderr, "FAIL %s %s, %s, %s, sizes \"%s\", specular color %d, %s: "
                    "draw %08lx validate %08lx passes %08lx, want draw %08lx validate %08lx passes %08lx; ",
                    dll(), name, grid.cells[cell].vertex, grid.cells[cell].state, row->sizes, row->specular,
                    varyingStages[row->stage].name, (DWORD)draw, (DWORD)validate, passes, (DWORD)wantDraw,
                    (DWORD)wantValidate, wantedPasses(wantValidate));
        } else
            fprintf(stderr, "FAIL %s %s, unused cell %d: ", dll(), name, cell);
        fprintf(stderr, "%d wrong pixels in target %d", wrong, target);
        if (wrong)
            fprintf(stderr, ", first %d,%d: got %08lx, want %08lx", wrongX, wrongY, wrongPixel, want[wrongY][wrongX]);
        fprintf(stderr, "\n");
    }
    OK(IDirect3DSurface9_UnlockRect(grid.memory));
    return failed;
}

static BOOL endGrid(const char *name)
{
    int failed = 0;
    OK(IDirect3DDevice9_EndScene(device));
    for (int target = 0; target < grid.targetCount; ++target) failed += compareTarget(name, target);
    fprintf(stderr, "stage-pairs.c: %s: %s: %d draws tried, %d failed cells\n", dll(), name, grid.count, failed);

    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    OK(IDirect3DDevice9_SetRenderTarget(device, 0, grid.back));
    for (size_t i = 0; i < COUNT(varyingStages); ++i)
        if (varyingStages[i].shader) IDirect3DPixelShader9_Release(varyingStages[i].shader);
    IDirect3DSurface9_Release(grid.memory);
    for (int target = 0; target < grid.targetCount; ++target) IDirect3DSurface9_Release(grid.targets[target]);
    IDirect3DSurface9_Release(grid.back);
    return !failed;
}

static BOOL runVaryings(void)
{
    IDirect3DTexture9 *const textures[2] = {createTexture(panelTexels), createTexture(sampledTexels)};
    beginGrid(1);
    for (DWORD i = 0; i < 2; ++i) {
        OK(IDirect3DDevice9_SetTexture(device, i * 3, (IDirect3DBaseTexture9 *)textures[i]));
        OK(IDirect3DDevice9_SetSamplerState(device, i * 3, D3DSAMP_MINFILTER, D3DTEXF_POINT));
        OK(IDirect3DDevice9_SetSamplerState(device, i * 3, D3DSAMP_MAGFILTER, D3DTEXF_POINT));
    }
    for (int onScreen = 0; onScreen < 2; ++onScreen)
        for (size_t i = 0; i < COUNT(varyings); ++i)
            for (int turn = 0; turn < (varyings[i].stage == V1 || varyings[i].stage == NoShader ? 2 : 1); ++turn) {
                // Without a shader TRUE comes first: it is set while the last row's shader is still bound.
                const BOOL fixed = varyings[i].stage == NoShader, specular = fixed ? !turn : turn;
                struct Varying row = varyings[i];
                if (fixed && specular) row.want = specularSum;
                setSpecular(specular);
                drawCell(onScreen ? "XYZRHW" : "XYZ", specular ? "specular on" : "specular off", row, onScreen, NoRamp);
            }
    setSpecular(FALSE);
    const BOOL exact = endGrid("varyings");
    for (DWORD i = 0; i < 2; ++i) {
        OK(IDirect3DDevice9_SetTexture(device, i * 3, NULL));
        IDirect3DTexture9_Release(textures[i]);
    }
    return exact;
}

// --- the specular color added to the texture stages --------------------------------------------

// The fixed-function vertices of drawVarying, already in clip space, passed on with one or both colors
static const DWORD diffuseVertexCode[] = {
    0xfffe0200,                         // vs_2_0
    0x0200001f, 0x80000000, 0x900f0000, // dcl_position v0
    0x0200001f, 0x8000000a, 0x900f0001, // dcl_color v1
    0x0200001f, 0x80000005, 0x900f0002, // dcl_texcoord v2
    0x02000001, 0xc00f0000, 0x90e40000, // mov oPos, v0
    0x02000001, 0xd00f0000, 0x90e40001, // mov oD0, v1
    0x02000001, 0xe0030000, 0x90e40002, // mov oT0.xy, v2
    0x0000ffff                          // end
};
static const DWORD specularVertexCode[] = {
    0xfffe0200,                         // vs_2_0
    0x0200001f, 0x80000000, 0x900f0000, // dcl_position v0
    0x0200001f, 0x8000000a, 0x900f0001, // dcl_color v1
    0x0200001f, 0x80000005, 0x900f0002, // dcl_texcoord v2
    0x0200001f, 0x8001000a, 0x900f0003, // dcl_color1 v3
    0x02000001, 0xc00f0000, 0x90e40000, // mov oPos, v0
    0x02000001, 0xd00f0000, 0x90e40001, // mov oD0, v1
    0x02000001, 0xe0030000, 0x90e40002, // mov oT0.xy, v2
    0x02000001, 0xd00f0001, 0x90e40003, // mov oD1, v3
    0x0000ffff                          // end
};

// Without a fog mode the alpha of the specular color is the fog factor: 0 if there is none, and with
// a vertex shader that writes no oFog. Fog applies to the sum before it is clamped.
#define FOG_COLOR 0x00880044
static const struct Source {
    const char *name;
    const DWORD *code; // NULL: fixed function
    BOOL onScreen, specular;
    D3DCOLOR fogged; // What the row with fog draws
} sources[] = {
    {"XYZ",             NULL,               FALSE, TRUE,  0xc078368d},
    {"XYZRHW",          NULL,               TRUE,  TRUE,  0xc078368d},
    {"VS2 with oD1",    specularVertexCode, FALSE, TRUE,  0xc0880044},
    {"XYZ",             NULL,               FALSE, FALSE, 0xc0880044},
    {"XYZRHW",          NULL,               TRUE,  FALSE, 0xc0880044},
    {"VS2 without oD1", diffuseVertexCode,  FALSE, FALSE, 0xc0880044}
};

static const D3DCOLOR sumTexels[4] = {0x40ff00ff, 0x40ff00ff, 0x40ff00ff, 0x40ff00ff};
static const float guardConstant[4] = {165 / 255.f, 60 / 255.f, 195 / 255.f, 90 / 255.f}; // 0x5aa53cc3

// Stage 0; the second argument is always the diffuse color. Every row follows the state of the last.
#define TEXEL D3DTOP_SELECTARG1, D3DTA_TEXTURE
#define COLOR D3DTOP_SELECTARG1, D3DTA_DIFFUSE
#define PRODUCT D3DTOP_MODULATE, D3DTA_TEXTURE
#define DISABLED D3DTOP_DISABLE, D3DTA_DIFFUSE
static const struct Addition {
    const char *name;
    DWORD colorOp, colorArg, alphaOp, alphaArg;
    int stage;
    BOOL enable, fog;
    D3DCOLOR with, without; // The specular color of the vertices; no row's alpha depends on it.
} additions[] = {
    {"texture",                TEXEL,    TEXEL,    NoShader, TRUE,  FALSE, 0x40ff34ff, 0x40ff00ff},
    {"product, diffuse alpha", PRODUCT,  COLOR,    NoShader, TRUE,  FALSE, 0xc05234ff, 0xc04000e0},
    {"diffuse",                COLOR,    COLOR,    NoShader, TRUE,  FALSE, 0xc052b4ff, 0xc04080e0},
    {"stage disabled",         DISABLED, DISABLED, NoShader, TRUE,  FALSE, 0xc052b4ff, 0xc04080e0},
    {"diffuse, specular off",  COLOR,    COLOR,    NoShader, FALSE, FALSE, 0xc04080e0, 0xc04080e0},
    {"pixel shader",           COLOR,    COLOR,    Constant, TRUE,  FALSE, 0x5aa53cc3, 0x5aa53cc3},
    {"product, texture alpha", PRODUCT,  TEXEL,    NoShader, TRUE,  FALSE, 0x405234ff, 0x404000e0},
    {"product",                PRODUCT,  PRODUCT,  NoShader, TRUE,  FALSE, 0x305234ff, 0x304000e0},
    {"product, specular off",  PRODUCT,  PRODUCT,  NoShader, FALSE, FALSE, 0x304000e0, 0x304000e0},
    {"diffuse, fog",           COLOR,    COLOR,    NoShader, TRUE,  TRUE,  0, 0} // Source.fogged instead
};

static BOOL runAdditions(void)
{
    IDirect3DVertexShader9 *shaders[COUNT(sources)] = {0};
    IDirect3DTexture9 *texture = createTexture(sumTexels);
    for (size_t i = 0; i < COUNT(sources); ++i)
        if (sources[i].code) OK(IDirect3DDevice9_CreateVertexShader(device, sources[i].code, &shaders[i]));
    beginGrid(1);
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, guardConstant, 1));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGCOLOR, FOG_COLOR));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGTABLEMODE, D3DFOG_NONE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGVERTEXMODE, D3DFOG_NONE));

    for (size_t i = 0; i < COUNT(sources); ++i) {
        const struct Source *source = &sources[i];
        OK(IDirect3DDevice9_SetVertexShader(device, shaders[i]));
        for (size_t j = 0; j < COUNT(additions); ++j) {
            const struct Addition *a = &additions[j];
            const BOOL textured = a->colorArg == D3DTA_TEXTURE || a->alphaArg == D3DTA_TEXTURE;
            const D3DCOLOR want = a->fog ? source->fogged : source->specular ? a->with : a->without;
            // Bound only for the rows that sample it
            OK(IDirect3DDevice9_SetTexture(device, 0, textured ? (IDirect3DBaseTexture9 *)texture : NULL));
            OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_COLOROP, a->colorOp));
            OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_COLORARG1, a->colorArg));
            OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_ALPHAOP, a->alphaOp));
            OK(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_ALPHAARG1, a->alphaArg));
            setSpecular(a->enable);
            setFog(a->fog);
            drawCell(source->name, a->name, (struct Varying){a->stage, "2", source->specular, want}, source->onScreen,
                     NoRamp);
            setFog(FALSE);
        }
    }
    setSpecular(FALSE);
    const BOOL exact = endGrid("additions");
    OK(IDirect3DDevice9_SetTexture(device, 0, NULL));
    IDirect3DTexture9_Release(texture);
    for (size_t i = 0; i < COUNT(sources); ++i)
        if (shaders[i]) IDirect3DVertexShader9_Release(shaders[i]);
    return exact;
}

// --- fog ---------------------------------------------------------------------------------------

// diffuseVertexCode and specularVertexCode with a constant fog factor
static const DWORD diffuseFogVertexCode[] = {
    0xfffe0200,                                                             // vs_2_0
    0x0200001f, 0x80000000, 0x900f0000,                                     // dcl_position v0
    0x0200001f, 0x8000000a, 0x900f0001,                                     // dcl_color v1
    0x0200001f, 0x80000005, 0x900f0002,                                     // dcl_texcoord v2
    0x05000051, 0xa00f0005, 0x3f300000, 0x3f300000, 0x3f300000, 0x3f300000, // def c5, .6875 (all four)
    0x02000001, 0xc00f0000, 0x90e40000,                                     // mov oPos, v0
    0x02000001, 0xd00f0000, 0x90e40001,                                     // mov oD0, v1
    0x02000001, 0xe0030000, 0x90e40002,                                     // mov oT0.xy, v2
    0x02000001, 0xc0010001, 0xa0000005,                                     // mov oFog.x, c5.x
    0x0000ffff                                                              // end
};
static const DWORD specularFogVertexCode[] = {
    0xfffe0200,                                                             // vs_2_0
    0x0200001f, 0x80000000, 0x900f0000,                                     // dcl_position v0
    0x0200001f, 0x8000000a, 0x900f0001,                                     // dcl_color v1
    0x0200001f, 0x80000005, 0x900f0002,                                     // dcl_texcoord v2
    0x0200001f, 0x8001000a, 0x900f0003,                                     // dcl_color1 v3
    0x05000051, 0xa00f0005, 0x3f300000, 0x3f300000, 0x3f300000, 0x3f300000, // def c5, .6875 (all four)
    0x02000001, 0xc00f0000, 0x90e40000,                                     // mov oPos, v0
    0x02000001, 0xd00f0000, 0x90e40001,                                     // mov oD0, v1
    0x02000001, 0xe0030000, 0x90e40002,                                     // mov oT0.xy, v2
    0x02000001, 0xd00f0001, 0x90e40003,                                     // mov oD1, v3
    0x02000001, 0xc0010001, 0xa0000005,                                     // mov oFog.x, c5.x
    0x0000ffff                                                              // end
};

// The fog factor is the first texture coordinate, once with only oFog.x written and once with all of oFog.
static const DWORD diffuseRampVertexCode[] = {
    0xfffe0200,                         // vs_2_0
    0x0200001f, 0x80000000, 0x900f0000, // dcl_position v0
    0x0200001f, 0x8000000a, 0x900f0001, // dcl_color v1
    0x0200001f, 0x80000005, 0x900f0002, // dcl_texcoord v2
    0x02000001, 0xc00f0000, 0x90e40000, // mov oPos, v0
    0x02000001, 0xd00f0000, 0x90e40001, // mov oD0, v1
    0x02000001, 0xc0010001, 0x90000002, // mov oFog.x, v2.x
    0x0000ffff                          // end
};
static const DWORD specularRampVertexCode[] = {
    0xfffe0200,                         // vs_2_0
    0x0200001f, 0x80000000, 0x900f0000, // dcl_position v0
    0x0200001f, 0x8000000a, 0x900f0001, // dcl_color v1
    0x0200001f, 0x80000005, 0x900f0002, // dcl_texcoord v2
    0x0200001f, 0x8001000a, 0x900f0003, // dcl_color1 v3
    0x02000001, 0xc00f0000, 0x90e40000, // mov oPos, v0
    0x02000001, 0xd00f0000, 0x90e40001, // mov oD0, v1
    0x02000001, 0xd00f0001, 0x90e40003, // mov oD1, v3
    0x02000001, 0xc00f0001, 0x90000002, // mov oFog, v2.x
    0x0000ffff                          // end
};

#define SAME(color) {color, color, color, color}
static const struct FogSource {
    const char *name;
    const DWORD *code; // NULL: fixed function
    BOOL ramped;       // Draw with TexcoordRamp
    BOOL onScreen;
    int specular;
    D3DCOLOR fogged[4], sum[4]; // The columns with fog but no mode, without and with the specular color added
} fogSources[] = {
    {"XYZ, gradient", NULL, FALSE, FALSE, Gradient,
     {0xc07f1057, 0xc06d2f7e, 0xc05c4fa4, 0xc04a6fcb}, {0xc0811662, 0xc074439e, 0xc0676fd9, 0xc0599cff}},
    {"XYZ",           NULL, FALSE, FALSE, FALSE, SAME(0xc0880044), SAME(0xc0880044)},
    {"XYZRHW, gradient", NULL, FALSE, TRUE, Gradient,
     {0xc07f1057, 0xc06d2f7e, 0xc05c4fa4, 0xc04a6fcb}, {0xc0811662, 0xc074439e, 0xc0676fd9, 0xc0599cff}},
    {"XYZRHW",        NULL, FALSE, TRUE,  FALSE, SAME(0xc0880044), SAME(0xc0880044)},
    {"VS2 oD0",           diffuseVertexCode,     FALSE, FALSE, FALSE, SAME(0xc0880044), SAME(0xc0880044)},
    {"VS2 oD0 oD1",       specularVertexCode,    FALSE, FALSE, TRUE,  SAME(0xc0880044), SAME(0xc0880044)},
    {"VS2 oD0 oFog",      diffuseFogVertexCode,  FALSE, FALSE, FALSE, SAME(0xc05658af), SAME(0xc05658af)},
    {"VS2 oD0 oD1 oFog",  specularFogVertexCode, FALSE, FALSE, TRUE,  SAME(0xc05658af), SAME(0xc0637cea)}
};

// These have their own grid and fog color, with which no channel is near a rounding tie. The factors
// are 1/8, 3/8, 5/8 and 7/8. Clamping only after interpolation would give 0, 1/4, 3/4 and 1.
#define RAMP_FOG_COLOR 0x00880240
static const struct FogSource rampSources[] = {
    {"VS2 oD0 oFog.x ramp", diffuseRampVertexCode, TRUE, FALSE, FALSE,
     {0xc07f1254, 0xc06d317c, 0xc05b51a4, 0xc04970cc}, {0xc07f1254, 0xc06d317c, 0xc05b51a4, 0xc04970cc}},
    {"VS2 oD0 oD1 oFog ramp", specularRampVertexCode, TRUE, FALSE, TRUE,
     {0xc07f1254, 0xc06d317c, 0xc05b51a4, 0xc04970cc}, {0xc081185f, 0xc074459c, 0xc06671da, 0xc0599eff}}
};

// From depths of 1/8, 3/8, 5/8 and 7/8, with these bits of .25f, .75f and 2.f
#define FOG_START 0x3e800000
#define FOG_END 0x3f400000
#define FOG_DENSITY 0x40000000
#define LINEAR_COLUMNS {0xc04080e0, 0xc05260b9, 0xc076206b, 0xc0880044}
#define EXP2_COLUMNS {0xc04478d7, 0xc05f499d, 0xc0791b65, 0xc085064b}
static const struct FogRow {
    const char *name;
    BOOL fog;
    DWORD table, vertex; // The modes
    BOOL specular;
    BOOL tested; // The alpha test then rejects every pixel.
    D3DCOLOR byDepth[4]; // The columns if a mode computes the factor
} fogRows[] = {
    // name                       fog    table          vertex         specular tested
    {"fog off, specular on",      FALSE, D3DFOG_NONE,   D3DFOG_NONE,   TRUE,  FALSE, {0}},
    {"fog, specular off",         TRUE,  D3DFOG_NONE,   D3DFOG_NONE,   FALSE, FALSE, {0}}, // PlainFog
    {"fog, specular on",          TRUE,  D3DFOG_NONE,   D3DFOG_NONE,   TRUE,  FALSE, {0}}, // SpecularFog
    {"fog, alpha test fails",     TRUE,  D3DFOG_NONE,   D3DFOG_NONE,   TRUE,  TRUE,  {0}},
    {"vertex LINEAR",             TRUE,  D3DFOG_NONE,   D3DFOG_LINEAR, FALSE, FALSE, LINEAR_COLUMNS},
    {"table LINEAR",              TRUE,  D3DFOG_LINEAR, D3DFOG_NONE,   FALSE, FALSE, LINEAR_COLUMNS},
    {"table LINEAR, vertex EXP",  TRUE,  D3DFOG_LINEAR, D3DFOG_EXP,    FALSE, FALSE, LINEAR_COLUMNS},
    {"table EXP2",                TRUE,  D3DFOG_EXP2,   D3DFOG_NONE,   FALSE, FALSE, EXP2_COLUMNS}
};
enum { PlainFog = 1, SpecularFog = 2 }; // The rows that rampSources are drawn with
_Static_assert(COUNT(fogSources) * COUNT(fogRows) == Cells, "each fog case has a cell");

static const D3DRENDERSTATETYPE modes[2] = {D3DRS_FOGTABLEMODE, D3DRS_FOGVERTEXMODE};

static void drawFog(const struct FogSource *source, const struct FogRow *row, int stage)
{
    const DWORD values[2] = {row->table, row->vertex};
    const BOOL moded = row->table || row->vertex;
    // The vertex mode only applies to vertices that are transformed here.
    const BOOL byDepth = row->table || (row->vertex && !source->code && !source->onScreen);
    const BOOL added = row->specular && stage == NoShader;
    D3DCOLOR want[4];
    for (int x = 0; x < 4; ++x)
        if (row->tested) want[x] = background;
        else if (!row->fog) want[x] = added && source->specular ? specularSum : diffuse;
        else if (byDepth) want[x] = row->byDepth[x];
        else want[x] = added ? source->sum[x] : source->fogged[x];

    setSpecular(row->specular);
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHATESTENABLE, row->tested));
    for (int i = 0; i < 2; ++i) setSwitch(modes[i], values[i], TRUE);
    setFog(row->fog);
    if (row->fog) {
        // The other order: the modes change while fog is on, and end as the row has them.
        setSwitch(D3DRS_FOGVERTEXMODE, D3DFOG_NONE, TRUE);
        setSwitch(D3DRS_FOGTABLEMODE, D3DFOG_NONE, TRUE);
        setSwitch(D3DRS_FOGVERTEXMODE, D3DFOG_LINEAR, TRUE);
        setSwitch(D3DRS_FOGVERTEXMODE, D3DFOG_NONE, TRUE);
        setSwitch(D3DRS_FOGTABLEMODE, D3DFOG_LINEAR, TRUE);
        setSwitch(D3DRS_FOGVERTEXMODE, D3DFOG_EXP, TRUE);
        setSwitch(D3DRS_FOGTABLEMODE, D3DFOG_NONE, TRUE); // Leaves fog with the vertex mode
        checkState(D3DRS_FOGVERTEXMODE, D3DFOG_EXP);
        setSwitch(D3DRS_FOGVERTEXMODE, D3DFOG_NONE, TRUE);
        setSwitch(D3DRS_FOGTABLEMODE, D3DFOG_NONE, TRUE);
        for (int i = 0; i < 2; ++i) setSwitch(modes[i], values[i], TRUE);
    }
    // None of this may have changed another state.
    checkState(D3DRS_FOGENABLE, row->fog);
    for (int i = 0; i < 2; ++i) checkState(modes[i], values[i]);

    drawCell(source->name, row->name, (struct Varying){stage, "2", source->specular, background}, source->onScreen,
             moded ? DepthRamp : source->ramped ? TexcoordRamp : NoRamp);
    expectCell(0, want);

    setFog(FALSE);
    for (int i = 0; i < 2; ++i) setSwitch(modes[i], D3DFOG_NONE, TRUE);
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHATESTENABLE, FALSE));
}

// ps_2_0 returns the specular color while the vertex mode computes a factor of 3/4 from z, .25. That
// must not replace the alpha of the color, which is the factor itself only for XYZRHW vertices.
#define VERTEX_FOG_COLOR 0x00880040
static void drawPayloads(void)
{
    static const struct {
        const char *name;
        BOOL onScreen, specular;
        DWORD reference; // Of the alpha test, or 0 if it is off
        D3DCOLOR want;
    } rows[] = {
        {"vertex LINEAR",                              FALSE, FALSE, 0,   0x902e274c},
        {"vertex LINEAR, specular on, alpha passes",   FALSE, TRUE,  128, 0x902e274c},
        {"vertex LINEAR, alpha fails",                 FALSE, FALSE, 224, 0xff102030}, // background
        {"vertex LINEAR",                              TRUE,  FALSE, 0,   0x90441d49}
    };
    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGCOLOR, VERTEX_FOG_COLOR));
    setSwitch(D3DRS_FOGVERTEXMODE, D3DFOG_LINEAR, TRUE);
    setFog(TRUE);
    for (size_t i = 0; i < COUNT(rows); ++i) {
        setSpecular(rows[i].specular);
        OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHATESTENABLE, rows[i].reference != 0));
        OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHAREF, rows[i].reference));
        drawCell(rows[i].onScreen ? "XYZRHW, specular only" : "XYZ, specular only", rows[i].name,
                 (struct Varying){V1, "", PayloadOnly, rows[i].want}, rows[i].onScreen, NearDepth);
    }
    setFog(FALSE);
    setSwitch(D3DRS_FOGVERTEXMODE, D3DFOG_NONE, TRUE);
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHATESTENABLE, FALSE));
}

static BOOL runFog(void)
{
    static const float ones[4] = {1.f, 1.f, 1.f, 1.f};
    static const DWORD oneBits = 0x3f800000;
    static const struct { int stage; const char *name; } grids[2] = {{NoShader, "fog, FF"}, {Masked, "fog, PS2"}};
    IDirect3DVertexShader9 *shaders[COUNT(fogSources)] = {0}, *rampShaders[COUNT(rampSources)] = {0};
    BOOL exact = TRUE;
    for (size_t i = 0; i < COUNT(fogSources); ++i)
        if (fogSources[i].code) OK(IDirect3DDevice9_CreateVertexShader(device, fogSources[i].code, &shaders[i]));
    for (size_t i = 0; i < COUNT(rampSources); ++i)
        OK(IDirect3DDevice9_CreateVertexShader(device, rampSources[i].code, &rampShaders[i]));

    for (size_t k = 0; k < COUNT(grids); ++k) {
        beginGrid(1);
        OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 3, ones, 1));
        OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHAFUNC, D3DCMP_GREATEREQUAL));
        OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHAREF, 224));
        OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGCOLOR, FOG_COLOR));
        OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGSTART, FOG_START));
        OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGEND, FOG_END));
        OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGDENSITY, FOG_DENSITY));
        OK(IDirect3DDevice9_SetRenderState(device, D3DRS_RANGEFOGENABLE, FALSE));
        for (size_t i = 0; i < COUNT(fogSources); ++i) {
            OK(IDirect3DDevice9_SetVertexShader(device, shaders[i]));
            for (size_t j = 0; j < COUNT(fogRows); ++j) drawFog(&fogSources[i], &fogRows[j], grids[k].stage);
        }
        setSpecular(FALSE);
        exact &= endGrid(grids[k].name);
    }
    // Back to the defaults
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGSTART, 0)); // 0.f
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGEND, oneBits));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGDENSITY, oneBits));

    beginGrid(1);
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 3, ones, 1));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGCOLOR, RAMP_FOG_COLOR));
    for (size_t i = 0; i < COUNT(rampSources); ++i) {
        OK(IDirect3DDevice9_SetVertexShader(device, rampShaders[i]));
        for (size_t k = 0; k < COUNT(grids); ++k)
            for (int j = PlainFog; j <= SpecularFog; ++j) drawFog(&rampSources[i], &fogRows[j], grids[k].stage);
    }
    drawPayloads();
    setSpecular(FALSE);
    exact &= endGrid("fog, oFog ramp and COLOR1");

    for (size_t i = 0; i < COUNT(fogSources); ++i)
        if (shaders[i]) IDirect3DVertexShader9_Release(shaders[i]);
    for (size_t i = 0; i < COUNT(rampSources); ++i) IDirect3DVertexShader9_Release(rampShaders[i]);
    return exact;
}

// Which depth table fog reads: z of XYZRHW vertices, |z| in eye space of XYZ ones, taken at the vertices,
// and with vs_2_0 the z it writes, not divided by w. Model 3 has no such fog. z runs from 0 at the left
// edge to 1 at the right one, or to `right`; vertices that are not XYZRHW have x, y multiplied by w.
enum { Crossing = 4, Perspective = 6 }; // The routes with their own matrices
static const struct Route {
    const char *name;
    const DWORD *code; // NULL: fixed function
    DWORD fvf;         // 0: use the declaration
    int stage;
    float w[2], right; // w at the left and right edges
    double depth[4];   // What fog reads in each column
} routes[] = {
    {"XYZRHW", NULL, D3DFVF_XYZRHW | D3DFVF_DIFFUSE, NoShader, {1.f, 1.f}, 1.f, {.125, .375, .625, .875}},
    {"XYZ", NULL, D3DFVF_XYZ | D3DFVF_DIFFUSE, Masked, {1.f, 1.f}, 1.f, {.125, .375, .625, .875}},
    {"VS2, w 2", vertex2, 0, Masked, {2.f, 2.f}, 1.f, {.125, .375, .625, .875}},
    {"VS2, w 2", vertex2, 0, MaskedDepth, {2.f, 2.f}, 1.f, {.125, .375, .625, .875}},
    {"XYZ, eye z -.5 to .5", NULL, D3DFVF_XYZ | D3DFVF_DIFFUSE, NoShader, {1.f, 1.f}, 1.f, {.5, .5, .5, .5}},
    {"VS3", vertex3, 0, Masked3, {1.f, 1.f}, 1.f, {0}},
    {"XYZ, perspective", NULL, D3DFVF_XYZ | D3DFVF_DIFFUSE, NoShader, {1.f, 2.f}, 1.f,
     {1 / 15., 3 / 13., 5 / 11., 7 / 9.}},
    {"VS2, perspective", vertex2, 0, Masked, {1.f, 2.f}, 2.f, {2 / 15., 6 / 13., 10 / 11., 14 / 9.}}
};

static const struct TableRow {
    const char *name;
    DWORD table, vertex;
    float start, end, density;
    BOOL range;
} tableRows[] = {
    {"LINEAR 0 to 1",         D3DFOG_LINEAR, D3DFOG_NONE, 0.f, 1.f, 1.f,  FALSE},
    {"LINEAR 1 to 0",         D3DFOG_LINEAR, D3DFOG_NONE, 1.f, 0.f, 1.f,  FALSE},
    {"LINEAR .5 to .5",       D3DFOG_LINEAR, D3DFOG_NONE, .5f, .5f, 1.f,  FALSE}, // All fog
    {"EXP 1",                 D3DFOG_EXP,    D3DFOG_NONE, 0.f, 1.f, 1.f,  FALSE},
    {"EXP -1",                D3DFOG_EXP,    D3DFOG_NONE, 0.f, 1.f, -1.f, FALSE},
    {"EXP2 -1",               D3DFOG_EXP2,   D3DFOG_NONE, 0.f, 1.f, -1.f, FALSE},
    {"EXP 0",                 D3DFOG_EXP,    D3DFOG_NONE, 0.f, 1.f, 0.f,  FALSE},
    {"LINEAR, vertex EXP, range", D3DFOG_LINEAR, D3DFOG_EXP, 0.f, 1.f, 1.f, TRUE} // As the first
};
_Static_assert(COUNT(routes) * COUNT(tableRows) == Cells, "each table fog case has a cell");

static DWORD floatBits(float value)
{
    DWORD bits;
    memcpy(&bits, &value, sizeof bits);
    return bits;
}

// The fog factor at a depth, by the table mode or else by the vertex mode
static double fogFactor(const struct TableRow *row, double depth)
{
    const DWORD mode = row->table ? row->table : row->vertex;
    const double power = row->density * depth;
    double factor;
    if (mode == D3DFOG_EXP) factor = exp(-power);
    else if (mode == D3DFOG_EXP2) factor = exp(-power * power);
    else factor = row->start == row->end ? 0. : (row->end - depth) / (row->end - row->start);
    return factor < 0. ? 0. : factor > 1. ? 1. : factor;
}

// diffuse with fog. Ties round up, as measured with Wine.
static D3DCOLOR foggedDiffuse(double factor, D3DCOLOR fogColor)
{
    D3DCOLOR color = diffuse & 0xff000000;
    for (int shift = 0; shift < 24; shift += 8) {
        const double own = diffuse >> shift & 0xff, fog = fogColor >> shift & 0xff;
        color |= (DWORD)(fog + (own - fog) * factor + .5) << shift;
    }
    return color;
}

static void setFogRow(const struct TableRow *row, BOOL range, BOOL fog)
{
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGSTART, floatBits(row->start)));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGEND, floatBits(row->end)));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGDENSITY, floatBits(row->density)));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_RANGEFOGENABLE, range));
    setSwitch(D3DRS_FOGVERTEXMODE, row->vertex, TRUE);
    setSwitch(D3DRS_FOGTABLEMODE, row->table, TRUE);
    setFog(fog);
}
static void clearFogModes(void)
{
    setFog(FALSE);
    setSwitch(D3DRS_FOGTABLEMODE, D3DFOG_NONE, TRUE);
    setSwitch(D3DRS_FOGVERTEXMODE, D3DFOG_NONE, TRUE);
}
static void resetFogParameters(void)
{
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGSTART, floatBits(0.f)));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGEND, floatBits(1.f)));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGDENSITY, floatBits(1.f)));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_RANGEFOGENABLE, FALSE));
}

static void drawTableFog(const struct Route *route, const struct TableRow *row)
{
    const BOOL onScreen = (route->fvf & D3DFVF_POSITION_MASK) == D3DFVF_XYZRHW;
    const D3DCOLOR color = diffuse;
    float vertices[4 * 5] = {0}, *out = vertices;
    D3DCOLOR want[4];
    for (int x = 0; x < 4; ++x)
        want[x] = route->stage == Masked3 ? diffuse : foggedDiffuse(fogFactor(row, route->depth[x]), FOG_COLOR);
    setFogRow(row, row->range, TRUE);

    const int cell = addCell(route->name, row->name, (struct Varying){route->stage, "", FALSE, background});
    expectCell(0, want);
    for (int corner = 0; corner < 4; ++corner) {
        const float x = cellX(cell, corner), y = cellY(cell, corner), w = route->w[corner & 1];
        *out++ = onScreen ? x : CLIP(x) * w;
        *out++ = onScreen ? y : -CLIP(y) * w;
        *out++ = corner & 1 ? route->right : 0.f;
        if (onScreen || !route->fvf) *out++ = w;
        memcpy(out++, &color, sizeof color);
    }
    grid.cells[cell].draw = drawQuad(vertices, (UINT)((out - vertices) / 4 * sizeof *vertices),
                                     &grid.cells[cell].validate, &grid.cells[cell].passes);
    clearFogModes();
}

// Only for ours. While fog is off any parameter can be stored, but then fog cannot be enabled with it.
// modeKey is one of `modes`.
static void refuseNonfinite(D3DRENDERSTATETYPE modeKey)
{
    static const struct { DWORD mode; D3DRENDERSTATETYPE key; } uses[] = {
        {D3DFOG_LINEAR, D3DRS_FOGSTART}, {D3DFOG_LINEAR, D3DRS_FOGEND},
        {D3DFOG_EXP, D3DRS_FOGDENSITY}, {D3DFOG_EXP2, D3DRS_FOGDENSITY}
    };
    static const DWORD nonfinite[] = {0x7f800000, 0xff800000, 0x7fc00000}; // The infinities and a NaN
    for (size_t i = 0; i < COUNT(uses); ++i)
        for (size_t j = 0; j < COUNT(nonfinite); ++j) {
            const D3DRENDERSTATETYPE key = uses[i].key;
            DWORD kept = PASS_POISON;
            OK(IDirect3DDevice9_GetRenderState(device, key, &kept));
            setSwitch(modeKey, uses[i].mode, TRUE);
            setFog(TRUE);
            refuseState(key, nonfinite[j]);
            checkState(D3DRS_FOGENABLE, TRUE);
            setFog(FALSE);

            setSwitch(key, nonfinite[j], TRUE);
            refuseState(D3DRS_FOGENABLE, TRUE);
            checkState(key, nonfinite[j]);
            checkState(modeKey, uses[i].mode);
            if (modeKey == D3DRS_FOGVERTEXMODE) {
                // A table mode that does not read the parameter allows fog, but then has to stay.
                setSwitch(D3DRS_FOGTABLEMODE, uses[i].mode == D3DFOG_LINEAR ? D3DFOG_EXP : D3DFOG_LINEAR, TRUE);
                setFog(TRUE);
                refuseState(D3DRS_FOGTABLEMODE, D3DFOG_NONE);
                setFog(FALSE);
                setSwitch(D3DRS_FOGTABLEMODE, D3DFOG_NONE, TRUE);
            }
            setSwitch(key, kept, TRUE);
            setFog(TRUE);
            setFog(FALSE);
            setSwitch(modeKey, D3DFOG_NONE, TRUE);
        }
    // Nor can fog have a mode that does not exist.
    setFog(TRUE);
    setSwitch(modeKey, D3DFOG_LINEAR + 1, FALSE);
    setFog(FALSE);
}

static BOOL runTableFog(void)
{
    static const float ones[4] = {1.f, 1.f, 1.f, 1.f};
    // Fog must not read the depth that this range makes of z.
    static const D3DVIEWPORT9 narrow = {0, 0, Size, Size, .25f, .75f}, whole = {0, 0, Size, Size, 0.f, 1.f};
    IDirect3DVertexShader9 *shaders[COUNT(routes)] = {0};
    IDirect3DVertexDeclaration9 *declaration = NULL;
    OK(IDirect3DDevice9_CreateVertexDeclaration(device, vertex4Elements, &declaration));
    for (size_t i = 0; i < COUNT(routes); ++i)
        if (routes[i].code) OK(IDirect3DDevice9_CreateVertexShader(device, routes[i].code, &shaders[i]));
    if (!builtin)
        for (int i = 0; i < 2; ++i) refuseNonfinite(modes[i]);

    beginGrid(1);
    OK(IDirect3DDevice9_SetViewport(device, &narrow));
    OK(IDirect3DDevice9_SetVertexShaderConstantF(device, 4, ones, 1));
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 3, ones, 1));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZWRITEENABLE, FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGCOLOR, FOG_COLOR));
    setSpecular(FALSE);
    for (size_t i = 0; i < COUNT(routes); ++i) {
        D3DMATRIX world = {0}, projection = {0};
        for (int k = 0; k < 4; ++k) world.m[k][k] = projection.m[k][k] = 1.f;
        if (i == Crossing) { // Eye z is z - .5, but clip z is z again, and w is 2.
            world.m[3][2] = -.5f;
            projection.m[3][2] = .5f;
            projection.m[0][0] = projection.m[1][1] = projection.m[3][3] = 2.f;
        } else if (i == Perspective) { // Clip z is 2z, and w is 1 + z.
            projection.m[2][2] = 2.f;
            projection.m[2][3] = 1.f;
        }
        OK(IDirect3DDevice9_SetTransform(device, D3DTS_WORLD, &world));
        OK(IDirect3DDevice9_SetTransform(device, D3DTS_PROJECTION, &projection));
        if (routes[i].fvf) OK(IDirect3DDevice9_SetFVF(device, routes[i].fvf));
        else OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
        OK(IDirect3DDevice9_SetVertexShader(device, shaders[i]));
        OK(IDirect3DDevice9_SetPixelShader(device, varyingStages[routes[i].stage].shader));
        for (size_t j = 0; j < COUNT(tableRows); ++j) drawTableFog(&routes[i], &tableRows[j]);
    }

    // Back to the defaults. The last route left the matrices at identity.
    resetFogParameters();
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZWRITEENABLE, TRUE));
    OK(IDirect3DDevice9_SetViewport(device, &whole));
    const BOOL exact = endGrid("table fog");
    for (size_t i = 0; i < COUNT(routes); ++i)
        if (shaders[i]) IDirect3DVertexShader9_Release(shaders[i]);
    IDirect3DVertexDeclaration9_Release(declaration);
    return exact;
}

// Vertex fog without a table mode, for XYZ vertices: it reads |z| in eye space or, with RANGEFOGENABLE,
// the distance from the eye, taken at the vertices. In the model x is -.375 or .375, y is -.5 or .5, and
// z runs from 0 at the left edge to 1 at the right one. The projection moves the quad into its cell.
#define BY_DEPTH {0xc04970cc, 0xc05b50a4, 0xc06d307c, 0xc07f1054}
#define BY_RANGE {0xc0722771, 0xc07c155b, 0xc0860445, 0xc0880040}
static const struct EyeRoute {
    const char *name;
    float w;                    // Of all vertices
    float worldZ, viewZ;        // Eye z is (z + worldZ) * viewZ,
    float clipScale, clipShift; // and clip z that * clipScale + clipShift.
    D3DCOLOR linear[2][4]; // The columns with LINEAR 0 to 1 as measured with Wine, by depth and by range
} eyeRoutes[] = {
    {"XYZ, w 1",             1.f, 0.f,  1.f,  .5f,  .25f, {BY_DEPTH, BY_RANGE}},
    {"XYZ, w 2",             2.f, 0.f,  1.f,  .5f,  .25f, {BY_DEPTH, BY_RANGE}},
    {"XYZ, eye z -.5 to .5", 2.f, -.5f, 1.f,  1.f,  .5f,  {SAME(0xc0644090), SAME(0xc07a1a60)}},
    {"XYZ, eye z 0 to -1",   1.f, 0.f,  -1.f, -1.f, 0.f,  {BY_DEPTH, BY_RANGE}}
};

// The factor of these comes with the vertices, whatever the vertex mode, its parameters and the range.
// The specular color itself is never added here, so there is no sum.
static const struct FogSource factorRoutes[] = {
    {"XYZRHW, full gradient", NULL, FALSE, TRUE, FullGradient, {0xc07f1054, 0xc06d307c, 0xc05b50a4, 0xc04970cc}, {0}},
    {"XYZRHW",                NULL, FALSE, TRUE, FALSE, SAME(0xc0880040), {0}},
    {"VS2 oD0 oD1", specularVertexCode, FALSE, FALSE, TRUE, SAME(0xc0880040), {0}},
    {"VS2 oD0 oD1 oFog ramp", specularRampVertexCode, TRUE, FALSE, TRUE,
     {0xc07f1054, 0xc06d307c, 0xc05b50a4, 0xc04970cc}, {0}}
};

enum { FogOff, FullLinear }; // The first rows
static const struct TableRow vertexRows[] = { // The grid decides about range.
    {"fog off, vertex LINEAR",  D3DFOG_NONE, D3DFOG_LINEAR, 0.f,  1.f,  1.f,  FALSE},
    {"vertex LINEAR 0 to 1",    D3DFOG_NONE, D3DFOG_LINEAR, 0.f,  1.f,  1.f,  FALSE},
    {"vertex LINEAR .25 to .75", D3DFOG_NONE, D3DFOG_LINEAR, .25f, .75f, 1.f, FALSE},
    {"vertex LINEAR 1 to 0",    D3DFOG_NONE, D3DFOG_LINEAR, 1.f,  0.f,  1.f,  FALSE},
    {"vertex LINEAR .5 to .5",  D3DFOG_NONE, D3DFOG_LINEAR, .5f,  .5f,  1.f,  FALSE}, // All fog
    {"vertex EXP 1",            D3DFOG_NONE, D3DFOG_EXP,    0.f,  1.f,  1.f,  FALSE},
    {"vertex EXP2 2",           D3DFOG_NONE, D3DFOG_EXP2,   0.f,  1.f,  2.f,  FALSE},
    {"vertex EXP -1",           D3DFOG_NONE, D3DFOG_EXP,    0.f,  1.f,  -1.f, FALSE}
};
_Static_assert((COUNT(eyeRoutes) + COUNT(factorRoutes)) * COUNT(vertexRows) == Cells, "each vertex fog case has a cell");

static void drawEyeFog(const struct EyeRoute *route, size_t rowIndex, int stage, BOOL range)
{
    const struct TableRow *row = &vertexRows[rowIndex];
    const int cell = addCell(route->name, row->name, (struct Varying){stage, "", FALSE, diffuse});
    const float centerX = (cellX(cell, 0) + cellX(cell, 1)) / 2.f, centerY = (cellY(cell, 0) + cellY(cell, 2)) / 2.f;
    D3DMATRIX world = {0}, view = {0}, projection = {0};
    Vertex3 vertices[4];
    double edges[2]; // What fog reads there

    for (int k = 0; k < 4; ++k) world.m[k][k] = view.m[k][k] = 1.f;
    world.m[3][2] = route->worldZ;
    view.m[2][2] = route->viewZ;
    projection.m[0][0] = route->w * .0625f / .375f; // Half a quad is two of 64 pixels.
    projection.m[1][1] = route->w * .0625f / .5f;
    projection.m[2][2] = route->clipScale;
    projection.m[3][0] = route->w * CLIP(centerX);
    projection.m[3][1] = route->w * -CLIP(centerY);
    projection.m[3][2] = route->clipShift;
    projection.m[3][3] = route->w;
    OK(IDirect3DDevice9_SetTransform(device, D3DTS_WORLD, &world));
    OK(IDirect3DDevice9_SetTransform(device, D3DTS_VIEW, &view));
    OK(IDirect3DDevice9_SetTransform(device, D3DTS_PROJECTION, &projection));

    for (int side = 0; side < 2; ++side) {
        const double z = ((double)side + route->worldZ) * route->viewZ;
        edges[side] = range ? sqrt(.375 * .375 + .5 * .5 + z * z) : fabs(z);
    }
    if (rowIndex != FogOff) {
        D3DCOLOR want[4];
        for (int x = 0; x < 4; ++x) {
            const double distance = edges[0] + (edges[1] - edges[0]) * (2 * x + 1) / 8.;
            want[x] = foggedDiffuse(fogFactor(row, distance), VERTEX_FOG_COLOR);
        }
        if (rowIndex == FullLinear) CHECK(!memcmp(want, route->linear[range], sizeof want));
        expectCell(0, want);
    }

    for (int corner = 0; corner < 4; ++corner)
        vertices[corner] = (Vertex3){
            {corner & 1 ? .375f : -.375f, corner & 2 ? -.5f : .5f, (float)(corner & 1)}, diffuse
        };
    OK(IDirect3DDevice9_SetFVF(device, D3DFVF_XYZ | D3DFVF_DIFFUSE));
    OK(IDirect3DDevice9_SetPixelShader(device, varyingStages[stage].shader));
    setFogRow(row, range, rowIndex != FogOff);
    grid.cells[cell].draw = drawQuad(vertices, sizeof *vertices, &grid.cells[cell].validate, &grid.cells[cell].passes);
    clearFogModes();
}

static BOOL runVertexFog(void)
{
    static const float ones[4] = {1.f, 1.f, 1.f, 1.f};
    static const struct { int stage; BOOL range; const char *name; } grids[] = {
        {NoShader, FALSE, "vertex fog, FF"}, {NoShader, TRUE, "vertex fog, FF, range"},
        {Masked, FALSE, "vertex fog, PS2"}, {Masked, TRUE, "vertex fog, PS2, range"}
    };
    IDirect3DVertexShader9 *shaders[COUNT(factorRoutes)] = {0};
    BOOL exact = TRUE;
    for (size_t i = 0; i < COUNT(factorRoutes); ++i)
        if (factorRoutes[i].code) OK(IDirect3DDevice9_CreateVertexShader(device, factorRoutes[i].code, &shaders[i]));

    for (size_t k = 0; k < COUNT(grids); ++k) {
        beginGrid(1);
        OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 3, ones, 1));
        OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGCOLOR, VERTEX_FOG_COLOR));
        setSpecular(FALSE);
        for (size_t i = 0; i < COUNT(eyeRoutes); ++i)
            for (size_t j = 0; j < COUNT(vertexRows); ++j) drawEyeFog(&eyeRoutes[i], j, grids[k].stage, grids[k].range);
        resetTransforms();
        for (size_t i = 0; i < COUNT(factorRoutes); ++i) {
            const struct FogSource *source = &factorRoutes[i];
            OK(IDirect3DDevice9_SetVertexShader(device, shaders[i]));
            for (size_t j = 0; j < COUNT(vertexRows); ++j) {
                setFogRow(&vertexRows[j], grids[k].range, j != FogOff);
                drawCell(source->name, vertexRows[j].name,
                         (struct Varying){grids[k].stage, "2", source->specular, diffuse}, source->onScreen,
                         source->ramped ? TexcoordRamp : DepthRamp);
                if (j != FogOff) expectCell(0, source->fogged);
                clearFogModes();
            }
        }
        resetFogParameters();
        exact &= endGrid(grids[k].name);
    }
    for (size_t i = 0; i < COUNT(factorRoutes); ++i)
        if (shaders[i]) IDirect3DVertexShader9_Release(shaders[i]);
    return exact;
}

// ps_2_0 multiplies a texture by c31, the last constant it can read. The vertices have only a specular
// color: its alpha is the fog factor, and the rest must never show, although SPECULARENABLE is on.
#define BLUE_FOG 0x006030c0
#define GOLD_FOG 0x00c09000
static const D3DCOLOR tintedTexels[4] = {0xc0f06030, 0xc0f06030, 0xc0f06030, 0xc0f06030};
enum { White, Magenta };
static const struct { float constant[4]; D3DCOLOR plain; } tints[] = {
    {{1.f, 1.f, 1.f, 1.f}, 0xc0f06030}, {{1.f, 0.f, 1.f, 1.f}, 0xc0f00030}
};

// All but One use the shader that also writes oC1. Unbound has no second target for it, and RedOnly
// lets it write only red there: ours refuses both. The second target must never have fog.
enum Targets { One, Two, Unbound, RedOnly };

// Each row follows the state of the last, and sets the fog color and c31 only if they differ.
static const struct TintRow {
    const char *name;
    BOOL fog;
    enum Targets targets;
    enum AlphaTest alpha;
    D3DCOLOR fogColor;
    int tint;
    D3DCOLOR want; // In the first target, if the draw succeeds and passes the alpha test
} tintRows[] = {
    // name                             fog    targets  alpha      fogColor  tint     want
    {"fog off",                         FALSE, One,     AlphaOff,  BLUE_FOG, White,   0xc0f06030},
    {"fog on",                          TRUE,  One,     AlphaOff,  BLUE_FOG, White,   0xc0904090},
    {"new fog color",                   TRUE,  One,     AlphaOff,  GOLD_FOG, White,   0xc0d08010},
    {"new c31",                         TRUE,  One,     AlphaOff,  GOLD_FOG, Magenta, 0xc0d06010},
    {"first fog color again",           TRUE,  One,     AlphaOff,  BLUE_FOG, Magenta, 0xc0902090},
    {"first c31 again",                 TRUE,  One,     AlphaOff,  BLUE_FOG, White,   0xc0904090},
    {"fog, alpha test passes",          TRUE,  One,     AlphaPass, GOLD_FOG, White,   0xc0d08010},
    {"fog, alpha test fails",           TRUE,  One,     AlphaFail, GOLD_FOG, White,   0xc0d08010},
    {"two targets, fog off",            FALSE, Two,     AlphaOff,  GOLD_FOG, White,   0xc0f06030},
    {"two targets, fog",                TRUE,  Two,     AlphaOff,  BLUE_FOG, White,   0xc0904090},
    {"two targets, fog, new c31",       TRUE,  Two,     AlphaOff,  BLUE_FOG, Magenta, 0xc0902090},
    {"two targets, fog, alpha passes",  TRUE,  Two,     AlphaPass, BLUE_FOG, Magenta, 0xc0902090},
    {"two targets, fog, alpha fails",   TRUE,  Two,     AlphaFail, BLUE_FOG, Magenta, 0xc0902090},
    {"oC1 without a target, fog",       TRUE,  Unbound, AlphaOff,  BLUE_FOG, White,   0xc0904090},
    {"oC1 with a red mask, fog",        TRUE,  RedOnly, AlphaOff,  GOLD_FOG, Magenta, 0xc0d06010},
    {"two targets again, fog",          TRUE,  Two,     AlphaOff,  GOLD_FOG, Magenta, 0xc0d06010},
    {"two targets, fog off again",      FALSE, Two,     AlphaOff,  BLUE_FOG, Magenta, 0xc0f00030},
    {"one target again, fog",           TRUE,  One,     AlphaOff,  BLUE_FOG, Magenta, 0xc0902090},
    {"one target again, new fog color", TRUE,  One,     AlphaOff,  GOLD_FOG, Magenta, 0xc0d06010},
    {"one target again, fog off",       FALSE, One,     AlphaOff,  GOLD_FOG, White,   0xc0f06030}
};

static BOOL runTints(void)
{
    // For c32, which ps_2_0 cannot read. It is set once, and no draw may change what the device returns.
    static const float unread[4] = {.125f, -2.5f, 3.75f, .6875f};
    IDirect3DTexture9 *texture = createTexture(tintedTexels);
    beginGrid(2);
    OK(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)texture));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MINFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAGFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHAFUNC, D3DCMP_GREATEREQUAL));
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 32, unread, 1));
    setSwitch(D3DRS_FOGTABLEMODE, D3DFOG_NONE, TRUE);
    setSwitch(D3DRS_FOGVERTEXMODE, D3DFOG_NONE, TRUE);
    setSpecular(TRUE);

    for (size_t i = 0; i < COUNT(tintRows); ++i) {
        const struct TintRow *row = &tintRows[i], *last = i ? row - 1 : NULL;
        const BOOL refused = !builtin && (row->targets == Unbound || row->targets == RedOnly);
        const BOOL drawn = !refused && row->alpha != AlphaFail;
        const DWORD written = !drawn ? 0 : row->targets == Two ? 0xffffffff : row->targets == RedOnly ? 0xff0000 : 0;
        const D3DCOLOR second = (tints[row->tint].plain & written) | (background & ~written);
        float constants[2][4] = {{0}};

        if (!last || last->fogColor != row->fogColor)
            OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGCOLOR, row->fogColor));
        if (!last || last->tint != row->tint)
            OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 31, tints[row->tint].constant, 1));
        OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHATESTENABLE, row->alpha != AlphaOff));
        OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHAREF, row->alpha == AlphaFail ? 224 : 128));
        OK(IDirect3DDevice9_SetRenderTarget(device, 1, row->targets == Two || row->targets == RedOnly
                                                           ? grid.targets[1] : NULL));
        checkState(D3DRS_COLORWRITEENABLE, 15);
        setSwitch(D3DRS_COLORWRITEENABLE1, row->targets == RedOnly ? D3DCOLORWRITEENABLE_RED : 15, TRUE);
        setFog(row->fog);
        drawCell("XYZRHW, specular only", row->name,
                 (struct Varying){row->targets == One ? Tinted : TintedTwice, "2", SpecularOnly,
                                  drawn ? row->want : background},
                 TRUE, NoRamp);
        expectCell(1, (const D3DCOLOR[])SAME(second));
        if (refused) {
            grid.cells[grid.count - 1].wantedDraw = D3DERR_NOTAVAILABLE;
            grid.cells[grid.count - 1].wantedValidate = D3DERR_CONFLICTINGRENDERSTATE;
        }

        OK(IDirect3DDevice9_GetPixelShaderConstantF(device, 31, constants[0], 2));
        CHECK(!memcmp(constants[0], tints[row->tint].constant, sizeof constants[0]));
        CHECK(!memcmp(constants[1], unread, sizeof constants[1]));
    }

    setFog(FALSE);
    setSpecular(FALSE);
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHATESTENABLE, FALSE));
    OK(IDirect3DDevice9_SetRenderTarget(device, 1, NULL));
    const BOOL exact = endGrid("fog, PS2 constants and targets");
    OK(IDirect3DDevice9_SetTexture(device, 0, NULL));
    IDirect3DTexture9_Release(texture);
    return exact;
}

#define HDR_FVF (D3DFVF_XYZRHW | D3DFVF_DIFFUSE | D3DFVF_SPECULAR | D3DFVF_TEX1)
typedef struct { float position[4]; D3DCOLOR color, specular; float texcoord[2]; } HdrVertex;
static const HdrVertex hdrQuad[4] = {
    {{-.5f, -.5f, .5f, 1.f}, 0xffffffff, 0xffff0000, {0.f, 0.f}},
    {{Size - .5f, -.5f, .5f, 1.f}, 0xffffffff, 0xffff0000, {1.f, 0.f}},
    {{-.5f, Size - .5f, .5f, 1.f}, 0xffffffff, 0xffff0000, {0.f, 1.f}},
    {{Size - .5f, Size - .5f, .5f, 1.f}, 0xffffffff, 0xffff0000, {1.f, 1.f}}
};

// The first draw adds white and red without a pixel shader: 2, 1, 1 in a floating-point target. The
// second shows a quarter of that in the back buffer, where a sum clamped to 1 would be 404040.
static BOOL runHdr(void)
{
    static const float quarter[4] = {.25f, .25f, .25f, .25f};
    static const DWORD wanted = 0x804040;
    static DWORD want[Size][Size];
    IDirect3DTexture9 *scene = NULL;
    IDirect3DSurface9 *targets[2] = {NULL, NULL}, *memory = NULL; // The scene, then the back buffer
    IDirect3DPixelShader9 *shader = NULL;
    D3DLOCKED_RECT locked = {0};
    int wrongResults = 0, wrongPixels = 0;

    OK(IDirect3DDevice9_CreateTexture(device, Size, Size, 1, D3DUSAGE_RENDERTARGET, D3DFMT_A16B16G16R16F,
                                      D3DPOOL_DEFAULT, &scene, NULL));
    OK(IDirect3DTexture9_GetSurfaceLevel(scene, 0, &targets[0]));
    OK(IDirect3DDevice9_GetRenderTarget(device, 0, &targets[1]));
    OK(IDirect3DDevice9_CreateOffscreenPlainSurface(device, Size, Size, D3DFMT_X8R8G8B8, D3DPOOL_SYSTEMMEM, &memory,
                                                    NULL));
    OK(IDirect3DDevice9_CreatePixelShader(device, panelPixelCode, &shader));
    setFixedState();
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, quarter, 1));
    OK(IDirect3DDevice9_SetFVF(device, HDR_FVF));
    setSpecular(TRUE);

    OK(IDirect3DDevice9_BeginScene(device));
    for (int i = 0; i < 2; ++i) {
        DWORD passes = PASS_POISON;
        OK(IDirect3DDevice9_SetRenderTarget(device, 0, targets[i]));
        OK(IDirect3DDevice9_SetTexture(device, 0, i ? (IDirect3DBaseTexture9 *)scene : NULL));
        OK(IDirect3DDevice9_SetPixelShader(device, i ? shader : NULL));
        OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, background, 1.f, 0));
        const HRESULT validate = IDirect3DDevice9_ValidateDevice(device, &passes);
        const HRESULT draw = IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2, hdrQuad,
                                                              sizeof *hdrQuad);
        if (draw == D3D_OK && validatedAs(D3D_OK, validate, passes)) continue;
        ++wrongResults;
        fprintf(stderr, "FAIL %s HDR, draw %d: draw %08lx validate %08lx passes %08lx\n", dll(), i, (DWORD)draw,
                (DWORD)validate, passes);
    }
    OK(IDirect3DDevice9_EndScene(device));
    setSpecular(FALSE);

    for (int y = 0; y < Size; ++y)
        for (int x = 0; x < Size; ++x) want[y][x] = wanted;
    readBack(targets[1], memory, want);
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, D3DLOCK_READONLY));
    for (int y = 0; y < Size; ++y)
        for (int x = 0; x < Size; ++x) {
            const DWORD got = ((const DWORD *)((const BYTE *)locked.pBits + y * locked.Pitch))[x] & 0xffffff;
            if (got != wanted && !wrongPixels++)
                fprintf(stderr, "FAIL %s HDR: first wrong pixel %d,%d: got %06lx, want %06lx\n", dll(), x, y, got,
                        wanted);
        }
    OK(IDirect3DSurface9_UnlockRect(memory));
    fprintf(stderr, "stage-pairs.c: %s: HDR: 2 draws tried, %d wrong results, %d wrong pixels\n", dll(), wrongResults,
            wrongPixels);

    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    OK(IDirect3DDevice9_SetTexture(device, 0, NULL));
    IDirect3DPixelShader9_Release(shader);
    IDirect3DSurface9_Release(memory);
    for (int i = 0; i < 2; ++i) IDirect3DSurface9_Release(targets[i]);
    IDirect3DTexture9_Release(scene);
    return !wrongResults && !wrongPixels;
}

static const DWORD twoConstants[] = {
    0xffff0200,                         // ps_2_0
    0x02000001, 0x800f0000, 0xa0e40000, // mov r0, c0
    0x02000001, 0x800f0001, 0xa0e40001, // mov r1, c1
    0x02000001, 0x800f0800, 0x80e40000, // mov oC0, r0
    0x02000001, 0x800f0801, 0x80e40001, // mov oC1, r1
    0x0000ffff                          // end
};

// Two draws with fog write 3 to two floating-point targets: the left half passes the alpha test, with
// an alpha in the second target that would not, and the right half fails it. Two more show a quarter
// of the first target in the upper half of an image, and of the second in the lower one.
static BOOL runHdrFog(void)
{
    // Left, top, right and bottom. The last two keep clear of ties between two rows of texels.
    static const float edges[4][4] = {
        {-.5f, -.5f, 31.5f, 63.5f}, {31.5f, -.5f, 63.5f, 63.5f}, {-.5f, -.75f, 63.5f, 31.25f}, {-.5f, 31.25f, 63.5f, 63.25f}
    };
    static const float outputs[2][4] = {{3.f, 0.f, 0.f, .75f}, {0.f, 0.f, 3.f, .125f}};
    static const float quarter[4] = {.25f, .25f, .25f, 1.f};
    static const D3DCOLOR quadrants[2][2] = {{0xbf402200, 0xff000000}, {0x200000bf, 0xff000000}};
    static DWORD want[Size][Size];
    IDirect3DTexture9 *scenes[2] = {NULL, NULL};
    IDirect3DSurface9 *targets[3] = {NULL, NULL, NULL}, *back = NULL, *memory = NULL; // The scenes, then the image
    IDirect3DPixelShader9 *shaders[2] = {NULL, NULL}; // For the scenes, then for the image
    D3DLOCKED_RECT locked = {0};
    int wrongResults = 0, wrongPixels = 0;

    OK(IDirect3DDevice9_GetRenderTarget(device, 0, &back));
    for (int i = 0; i < 2; ++i) {
        OK(IDirect3DDevice9_CreateTexture(device, Size, Size, 1, D3DUSAGE_RENDERTARGET, D3DFMT_A16B16G16R16F,
                                          D3DPOOL_DEFAULT, &scenes[i], NULL));
        OK(IDirect3DTexture9_GetSurfaceLevel(scenes[i], 0, &targets[i]));
    }
    OK(IDirect3DDevice9_CreateRenderTarget(device, Size, Size, D3DFMT_A8R8G8B8, D3DMULTISAMPLE_NONE, 0, FALSE,
                                           &targets[2], NULL));
    OK(IDirect3DDevice9_CreateOffscreenPlainSurface(device, Size, Size, D3DFMT_A8R8G8B8, D3DPOOL_SYSTEMMEM, &memory,
                                                    NULL));
    OK(IDirect3DDevice9_CreatePixelShader(device, twoConstants, &shaders[0]));
    OK(IDirect3DDevice9_CreatePixelShader(device, panelPixelCode, &shaders[1]));
    for (int i = 2; i >= 0; --i) { // Leaves the first scene bound
        OK(IDirect3DDevice9_SetRenderTarget(device, 0, targets[i]));
        OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, i == 2 ? background : 0xff000000, 1.f, 0));
    }
    OK(IDirect3DDevice9_SetRenderTarget(device, 1, targets[1]));

    setFixedState();
    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetPixelShader(device, shaders[0]));
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, outputs[0], 2));
    OK(IDirect3DDevice9_SetFVF(device, HDR_FVF));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MINFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAGFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHATESTENABLE, TRUE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHAFUNC, D3DCMP_GREATEREQUAL));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_FOGCOLOR, 0x0000cc00));
    setSwitch(D3DRS_FOGTABLEMODE, D3DFOG_NONE, TRUE);
    setSwitch(D3DRS_FOGVERTEXMODE, D3DFOG_NONE, TRUE);
    setFog(TRUE);

    OK(IDirect3DDevice9_BeginScene(device));
    for (int i = 0; i < 4; ++i) {
        HdrVertex quad[4];
        DWORD passes = PASS_POISON;
        memcpy(quad, hdrQuad, sizeof quad);
        for (int corner = 0; corner < 4; ++corner) {
            quad[corner].position[0] = edges[i][corner & 1 ? 2 : 0];
            quad[corner].position[1] = edges[i][corner & 2 ? 3 : 1];
            quad[corner].specular = specularOnly; // The fog factor is 1/3.
        }
        if (i < 2) OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHAREF, i ? 224 : 128));
        else OK(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)scenes[i - 2]));
        if (i == 2) {
            setFog(FALSE);
            OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHATESTENABLE, FALSE));
            OK(IDirect3DDevice9_SetRenderTarget(device, 1, NULL));
            OK(IDirect3DDevice9_SetRenderTarget(device, 0, targets[2]));
            OK(IDirect3DDevice9_SetPixelShader(device, shaders[1]));
            OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, quarter, 1));
        }
        const HRESULT validate = IDirect3DDevice9_ValidateDevice(device, &passes);
        const HRESULT draw = IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2, quad, sizeof *quad);
        if (draw == D3D_OK && validatedAs(D3D_OK, validate, passes)) continue;
        ++wrongResults;
        fprintf(stderr, "FAIL %s HDR fog, draw %d: draw %08lx validate %08lx passes %08lx\n", dll(), i, (DWORD)draw,
                (DWORD)validate, passes);
    }
    OK(IDirect3DDevice9_EndScene(device));

    for (int y = 0; y < Size; ++y)
        for (int x = 0; x < Size; ++x) want[y][x] = quadrants[y >= Size / 2][x >= Size / 2];
    readBack(targets[2], memory, want);
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, D3DLOCK_READONLY));
    for (int y = 0; y < Size; ++y)
        for (int x = 0; x < Size; ++x) {
            const DWORD got = ((const DWORD *)((const BYTE *)locked.pBits + y * locked.Pitch))[x];
            if (got != want[y][x] && !wrongPixels++)
                fprintf(stderr, "FAIL %s HDR fog: first wrong pixel %d,%d: got %08lx, want %08lx\n", dll(), x, y, got,
                        want[y][x]);
        }
    OK(IDirect3DSurface9_UnlockRect(memory));
    fprintf(stderr, "stage-pairs.c: %s: HDR fog: 4 draws tried, %d wrong results, %d wrong pixels\n", dll(),
            wrongResults, wrongPixels);

    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    OK(IDirect3DDevice9_SetTexture(device, 0, NULL));
    OK(IDirect3DDevice9_SetRenderTarget(device, 0, back));
    for (int i = 0; i < 2; ++i) IDirect3DPixelShader9_Release(shaders[i]);
    IDirect3DSurface9_Release(memory);
    for (int i = 0; i < 3; ++i) IDirect3DSurface9_Release(targets[i]);
    for (int i = 0; i < 2; ++i) IDirect3DTexture9_Release(scenes[i]);
    IDirect3DSurface9_Release(back);
    return !wrongResults && !wrongPixels;
}

int main(void)
{
    const char *overrides = getenv("WINEDLLOVERRIDES");
    builtin = overrides && strstr(overrides, "d3d9=b");
    CHECK(builtin || (overrides && strstr(overrides, "d3d9=n")));

    const HWND window = CreateWindowW(L"STATIC", L"stage-pairs", WS_POPUP, 0, 0, Size, Size, NULL, NULL,
                                      GetModuleHandleW(NULL), NULL);
    CHECK(window);
    IDirect3D9 *d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    D3DPRESENT_PARAMETERS pp = {
        .BackBufferWidth = Size, .BackBufferHeight = Size, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = window, .Windowed = TRUE
    };
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, window, D3DCREATE_HARDWARE_VERTEXPROCESSING,
                               &pp, &device));
    runCases();
    const BOOL scene = runScene();
    const BOOL varyingsExact = runVaryings();
    const BOOL additionsExact = runAdditions();
    const BOOL fog = runFog();
    const BOOL tableFog = runTableFog();
    const BOOL vertexFog = runVertexFog();
    const BOOL tintsExact = runTints();
    const BOOL hdr = runHdr();
    const BOOL hdrFog = runHdrFog();
    IDirect3DDevice9_Release(device);
    IDirect3D9_Release(d3d);
    DestroyWindow(window);
    fprintf(stderr,
            "stage-pairs.c: %s: as wanted, with exact pixels: %d D3D_OK, %d D3DERR_INVALIDCALL, "
            "%d D3DERR_NOTAVAILABLE; %d failed\n",
            dll(), tally.drawn, tally.invalid, tally.unavailable, tally.failed);
    const int cases = tally.drawn + tally.invalid + tally.unavailable + tally.failed;
    fprintf(stderr, "stage-pairs.c: %s: ValidateDevice as wanted in %d of %d cases\n", dll(), tally.validated, cases);
    return tally.failed || !scene || !varyingsExact || !additionsExact || !fog || !tableFog || !vertexFog ||
           !tintsExact || !hdr || !hdrFog;
}
