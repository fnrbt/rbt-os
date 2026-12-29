// Which vertex and pixel stages draw together: shader model 2, shader model 3 and fixed function
// in every combination, written against the SDK's Direct3D 9 headers.
//
// WINEDLLOVERRIDES tells which d3d9.dll this runs with, as in sm2.c. Draws must return:
//                                          builtin   ours
//   2+2, 3+3, FF+FF (the controls)         D3D_OK    D3D_OK
//   2+3, 3+2                               D3D_OK    D3DERR_INVALIDCALL
//   one programmable stage, the other FF   D3D_OK    D3DERR_NOTAVAILABLE
// A draw that succeeds must leave exactly its own pixels, and a rejected one must change none.
//
// The two rejections differ in kind. Hardware does not allow model 3 to be mixed with another
// shader model, so refusing 2+3 and 3+2 is correct, although Wine is lenient and draws them:
// https://learn.microsoft.com/en-us/windows/win32/direct3dhlsl/shader-model-3
// Model 2 with a fixed-function stage is legal, and genuinely missing from ours. Whoever adds it
// must change wantedDraw.
//
// ValidateDevice must report one pass with the builtin DLL. Ours does not support it, so there
// its result is only reported.
//
// Standard output belongs to the protocol of blit-submit.c, so reports go to standard error: a
// line with all details for each case that fails, and a summary. The status is 1 if any failed.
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
    int validated;         // Cases in which ValidateDevice reported one pass
    HRESULT notValidated;  // Its last result in any other case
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
    return v->model && p->model ? D3DERR_INVALIDCALL : D3DERR_NOTAVAILABLE;
}

// Adds the case to the tally, and reports it if it fails.
static void runCase(const VertexStage *v, const PixelStage *p, enum AlphaTest alpha,
                    IDirect3DVertexDeclaration9 *declaration, IDirect3DSurface9 *back, IDirect3DSurface9 *memory)
{
    const DWORD mask = (v->model ? 0xffff00 : 0xffffff) & (p->model ? 0x00ffff : 0xffffff);
    const DWORD wantedAlpha = (diffuse >> 24) >> (!!v->model + !!p->model);
    const DWORD outside = background & 0xffffff;
    D3DLOCKED_RECT locked = {0};
    DWORD passes = 0;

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

    const BOOL validated = validate == D3D_OK && passes == 1;
    if (validated) ++tally.validated;
    else tally.notValidated = validate;

    const HRESULT wanted = wantedDraw(v, p);
    if (SUCCEEDED(input) && SUCCEEDED(bindVertex) && SUCCEEDED(bindPixel) && SUCCEEDED(end) && SUCCEEDED(read) &&
        SUCCEEDED(present) && draw == wanted && (validated || !builtin) && !wrongInside && !wrongOutside) {
        ++*(draw == D3D_OK ? &tally.drawn : draw == D3DERR_INVALIDCALL ? &tally.invalid : &tally.unavailable);
        return;
    }
    ++tally.failed;
    fprintf(stderr,
            "FAIL %s %s+%s alpha=%s%s: draw %08lx, want %08lx; input %08lx vs %08lx ps %08lx "
            "validate %08lx (%lu passes) end %08lx read %08lx present %08lx; center %06lx, drawn would be %06lx, "
            "exterior %06lx, background %06lx; wrong pixels: %d inside, %d outside\n",
            dll(), v->name, p->name, alphaNames[alpha], v->model == p->model ? " (control)" : "", (DWORD)draw,
            (DWORD)wanted, (DWORD)input, (DWORD)bindVertex, (DWORD)bindPixel, (DWORD)validate, passes, (DWORD)end,
            (DWORD)read, (DWORD)present, center, drawn, exterior, outside, wrongInside, wrongOutside);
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
    IDirect3DDevice9_Release(device);
    IDirect3D9_Release(d3d);
    DestroyWindow(window);
    fprintf(stderr,
            "stage-pairs.c: %s: as wanted, with exact pixels: %d D3D_OK, %d D3DERR_INVALIDCALL, "
            "%d D3DERR_NOTAVAILABLE; %d failed\n",
            dll(), tally.drawn, tally.invalid, tally.unavailable, tally.failed);
    const int cases = tally.drawn + tally.invalid + tally.unavailable + tally.failed;
    fprintf(stderr, "stage-pairs.c: %s: ValidateDevice reported one pass in %d of %d cases", dll(), tally.validated,
            cases);
    if (tally.validated < cases) fprintf(stderr, "; last other result %08lx", (DWORD)tally.notValidated);
    fprintf(stderr, "\n");
    return tally.failed != 0;
}
