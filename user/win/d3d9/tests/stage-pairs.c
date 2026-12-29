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
// what wantedDraw says. On success it reports one pass, on failure it leaves the count untouched.
// It is checked separately from the draw's own result.
//
// Standard output belongs to the protocol of blit-submit.c, so reports go to standard error: a
// line with all details for each case that fails, and summaries. The status is 1 if any failed.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>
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

static void setFixedState(void)
{
    D3DMATRIX identity = {0};
    for (int i = 0; i < 4; ++i) identity.m[i][i] = 1.f;
    OK(IDirect3DDevice9_SetTransform(device, D3DTS_WORLD, &identity));
    OK(IDirect3DDevice9_SetTransform(device, D3DTS_VIEW, &identity));
    OK(IDirect3DDevice9_SetTransform(device, D3DTS_PROJECTION, &identity));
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

static void runCases(void)
{
    static const D3DVERTEXELEMENT9 elements[] = {
        {0, offsetof(Vertex4, position), D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
        {0, offsetof(Vertex4, color), D3DDECLTYPE_D3DCOLOR, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_COLOR, 0},
        D3DDECL_END()
    };
    IDirect3DVertexDeclaration9 *declaration = NULL;
    IDirect3DSurface9 *back = NULL, *memory = NULL;
    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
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
    IDirect3DTexture9 *texture = NULL;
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
    OK(IDirect3DDevice9_CreateTexture(device, 2, 2, 1, D3DUSAGE_DYNAMIC, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT, &texture,
                                      NULL));
    OK(IDirect3DTexture9_LockRect(texture, 0, &locked, NULL, D3DLOCK_DISCARD));
    for (int y = 0; y < 2; ++y) memcpy((BYTE *)locked.pBits + y * locked.Pitch, panelTexels + y * 2, 8);
    OK(IDirect3DTexture9_UnlockRect(texture, 0));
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

    // Read back over contents that are wrong everywhere.
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, 0));
    for (int y = 0; y < Size; ++y)
        for (int x = 0; x < Size; ++x) ((DWORD *)((BYTE *)locked.pBits + y * locked.Pitch))[x] = ~want[y][x];
    OK(IDirect3DSurface9_UnlockRect(memory));
    OK(IDirect3DDevice9_GetRenderTargetData(device, back, memory));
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
    IDirect3DDevice9_Release(device);
    IDirect3D9_Release(d3d);
    DestroyWindow(window);
    fprintf(stderr,
            "stage-pairs.c: %s: as wanted, with exact pixels: %d D3D_OK, %d D3DERR_INVALIDCALL, "
            "%d D3DERR_NOTAVAILABLE; %d failed\n",
            dll(), tally.drawn, tally.invalid, tally.unavailable, tally.failed);
    const int cases = tally.drawn + tally.invalid + tally.unavailable + tally.failed;
    fprintf(stderr, "stage-pairs.c: %s: ValidateDevice as wanted in %d of %d cases\n", dll(), tally.validated, cases);
    return tally.failed || !scene;
}
