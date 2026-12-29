// Which of MINFILTER and MAGFILTER do the texture instructions of ps_3_0 select? Every panel samples
// the same point of a black and white 2x1 texture at its center: point filtering gives black and
// linear filtering a quarter. The first two rows are controls with equal filters. In the last row,
// with MIN POINT and MAG LINEAR, the color tells which filter the instruction selected.
//
// For "blit.sh sm3-filter", which runs this program with Wine's builtin d3d9.dll and then with
// ours. Both must give the same exact colors. Ours must also refuse some invalid shaders. Standard
// output belongs to the protocol of blit-submit.c, so all messages go to standard error. All
// measurements are logged before any of them can fail the program.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

enum { Width = 320, Height = 200, PanelSize = 16 };
#define COUNT(a) (sizeof(a) / sizeof *(a))

static IDirect3DDevice9 *device;
static BOOL builtin;

static void expect(int line, const char *what, HRESULT got)
{
    if (got == D3D_OK) return;
    fprintf(stderr, "sm3-filter.c:%d: %s: %s: got %08lx\n", line, builtin ? "builtin" : "ours", what, (DWORD)got);
    exit(1);
}
#define OK(call) expect(__LINE__, #call, (call))
#define CHECK(condition) expect(__LINE__, #condition, (condition) ? D3D_OK : E_FAIL)

// --- shaders --------------------------------------------------------------------------------

static const DWORD vertexCode[] = {
    0xfffe0300,                         // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000, // dcl_position v0
    0x0200001f, 0x80000000, 0xe00f0000, // dcl_position o0
    0x02000001, 0xe00f0000, 0x90e40000, // mov o0, v0
    0x0000ffff                          // end
};

// c0.x: x of the panel's center. c1: (du/dx, 0, 0, 0). c2: (.375, .5, 0, LOD or bias).
// c3: (explicit du/dx, 0, 0, 0). The pixel shaders differ in the texture instruction only.
#define PIXEL_BEGIN \
    0xffff0300,                                                 /* ps_3_0 */ \
    0x0200001f, 0x80000000, 0x90031000,                         /* dcl vPos.xy */ \
    0x0200001f, 0x90000000, 0xa00f0800,                         /* dcl_2d s0 */ \
    0x03000002, 0x80010000, 0x90001000, 0xa1000000,             /* add r0.x, vPos.x, -c0.x */ \
    0x04000004, 0x800f0000, 0x80000000, 0xa0e40001, 0xa0e40002  /* mad r0, r0.x, c1, c2 */
#define PIXEL_END \
    0x02000001, 0x800f0800, 0x80e40001,                         /* mov oC0, r1 */ \
    0x0000ffff                                                  /* end */

static const DWORD texldCode[] = {
    PIXEL_BEGIN,
    0x03000042, 0x800f0001, 0x80e40000, 0xa0e40800, // texld r1, r0, s0
    PIXEL_END
};
static const DWORD texldlCode[] = {
    PIXEL_BEGIN,
    0x0300005f, 0x800f0001, 0x80e40000, 0xa0e40800, // texldl r1, r0, s0
    PIXEL_END
};
static const DWORD texlddCode[] = {
    PIXEL_BEGIN,
    0x0500005d, 0x800f0001, 0x80e40000, 0xa0e40800, 0xa0e40003, 0xa0550003, // texldd r1, r0, s0, c3, c3.y
    PIXEL_END
};
static const DWORD texldbCode[] = {
    PIXEL_BEGIN,
    0x03020042, 0x800f0001, 0x80e40000, 0xa0e40800, // texldb r1, r0, s0
    PIXEL_END
};

enum { Texld, Texldl, Texldd, Texldb, ShaderCount };
static const DWORD *const shaders[ShaderCount] = {
    [Texld] = texldCode, [Texldl] = texldlCode, [Texldd] = texlddCode, [Texldb] = texldbCode
};

// Each has one defect in its texture instruction. All instruction lengths match their operands, and
// all shaders have an end token.
static const struct { const char *name; DWORD code[26]; } invalid[] = {
    {"texld controls=3", {
        PIXEL_BEGIN,
        0x03030042, 0x800f0001, 0x80e40000, 0xa0e40800,
        PIXEL_END}},
    {"texldd controls=1", {
        PIXEL_BEGIN,
        0x0501005d, 0x800f0001, 0x80e40000, 0xa0e40800, 0xa0e40003, 0xa0550003,
        PIXEL_END}},
    {"texldd without ddy", {
        PIXEL_BEGIN,
        0x0400005d, 0x800f0001, 0x80e40000, 0xa0e40800, 0xa0e40003,
        PIXEL_END}},
    {"texldd with undeclared s1", {
        PIXEL_BEGIN,
        0x0500005d, 0x800f0001, 0x80e40000, 0xa0e40801, 0xa0e40003, 0xa0550003,
        PIXEL_END}},
    {"texldd with c3 as sampler", {
        PIXEL_BEGIN,
        0x0500005d, 0x800f0001, 0x80e40000, 0xa0e40003, 0xa0e40003, 0xa0550003,
        PIXEL_END}}
};

// Log every result, and return the number of failures.
static int testInvalid(void)
{
    int failures = 0;
    for (size_t i = 0; i < COUNT(invalid); ++i) {
        IDirect3DPixelShader9 *shader = (IDirect3DPixelShader9 *)&device; // Must be cleared
        const HRESULT got = IDirect3DDevice9_CreatePixelShader(device, invalid[i].code, &shader);
        const BOOL good = got == D3DERR_INVALIDCALL && !shader;
        failures += !good;
        fprintf(stderr, "sm3-filter.c: ours: %s: %08lx, pointer %s: %s\n", invalid[i].name, (DWORD)got,
                shader ? "not cleared" : "cleared", good ? "ok" : "FAIL, want D3DERR_INVALIDCALL, cleared");
    }
    return failures;
}

// --- panels ---------------------------------------------------------------------------------

enum { Black = 0x000000, Quarter = 0x404040 }; // Point and linear filtering: .25 * 255 rounds to 0x40.

// A du/dx of .0625 is .125 texels per pixel, and one of 2 is 4 texels per pixel.
// "mixed" is the color with MIN POINT and MAG LINEAR.
static const struct { const char *name; int shader; float dudx, w, ddx; DWORD mixed; } cases[] = {
    {"texld du/dx=.0625", Texld, .0625f, 0.f, 0.f, Quarter},
    {"texld du/dx=2", Texld, 2.f, 0.f, 0.f, Black},
    {"texldl w=-4", Texldl, .0625f, -4.f, 0.f, Quarter},
    {"texldl w=0", Texldl, .0625f, 0.f, 0.f, Quarter},
    {"texldl w=.25", Texldl, .0625f, .25f, 0.f, Black},
    {"texldl w=.75", Texldl, .0625f, .75f, 0.f, Black},
    {"texldl w=4", Texldl, .0625f, 4.f, 0.f, Black},
    {"texldd ddx=.0625", Texldd, .0625f, 0.f, .0625f, Quarter},
    {"texldd ddx=2", Texldd, .0625f, 0.f, 2.f, Black},
    {"texldb w=-6", Texldb, .0625f, -6.f, 0.f, Quarter},
    {"texldb w=6", Texldb, .0625f, 6.f, 0.f, Black}
};
enum { PointPoint, LinearLinear, PointLinear };
static const struct { const char *name; DWORD min, mag; } filters[] = {
    [PointPoint] = {"min=point mag=point", D3DTEXF_POINT, D3DTEXF_POINT},
    [LinearLinear] = {"min=linear mag=linear", D3DTEXF_LINEAR, D3DTEXF_LINEAR},
    [PointLinear] = {"min=point mag=linear", D3DTEXF_POINT, D3DTEXF_LINEAR}
};
static const DWORD background = 0x0b1725;

static int panelLeft(size_t column) { return 6 + 29 * (int)column; }
static int panelTop(size_t row) { return 20 + 60 * (int)row; }

// Pixel centers are at integers. Edges are at an integer plus a quarter, so that none is on an edge.
static void drawPanel(size_t row, size_t column)
{
    const int left = panelLeft(column), top = panelTop(row);
    const float constants[4][4] = {
        {(float)(left + PanelSize / 2), 0.f, 0.f, 0.f},
        {cases[column].dudx, 0.f, 0.f, 0.f},
        {.375f, .5f, 0.f, cases[column].w},
        {cases[column].ddx, 0.f, 0.f, 0.f}
    };
    float vertices[4][4];
    for (int i = 0; i < 4; ++i) {
        vertices[i][0] = 2.f * ((float)(left + (i & 1 ? PanelSize : 0)) - .75f) / Width - 1.f;
        vertices[i][1] = 1.f - 2.f * ((float)(top + (i & 2 ? PanelSize : 0)) - .75f) / Height;
        vertices[i][2] = .5f;
        vertices[i][3] = 1.f;
    }
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, constants[0], 4));
    OK(IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2, vertices, sizeof *vertices));
}

// Log every measurement, and return the number of failures.
static int measure(IDirect3DSurface9 *target)
{
    static DWORD pixels[Height][Width];
    IDirect3DSurface9 *memory = NULL;
    D3DLOCKED_RECT locked = {0};
    int failures = 0, damaged = 0;
    OK(IDirect3DDevice9_CreateOffscreenPlainSurface(device, Width, Height, D3DFMT_X8R8G8B8, D3DPOOL_SYSTEMMEM, &memory,
                                                    NULL));
    // Neither the background nor any accepted result, in case the readback does nothing
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, 0));
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) ((DWORD *)((BYTE *)locked.pBits + y * locked.Pitch))[x] = 0xff5ac33c;
    OK(IDirect3DSurface9_UnlockRect(memory));
    OK(IDirect3DDevice9_GetRenderTargetData(device, target, memory));
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, D3DLOCK_READONLY));
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x)
            pixels[y][x] = ((const DWORD *)((const BYTE *)locked.pBits + y * locked.Pitch))[x] & 0xffffff;
    OK(IDirect3DSurface9_UnlockRect(memory));
    IDirect3DSurface9_Release(memory);

    for (size_t row = 0; row < COUNT(filters); ++row)
        for (size_t column = 0; column < COUNT(cases); ++column) {
            const int left = panelLeft(column), top = panelTop(row);
            const DWORD rgb = pixels[top + PanelSize / 2][left + PanelSize / 2];
            const DWORD want = row == PointPoint ? Black : row == LinearLinear ? Quarter : cases[column].mixed;
            failures += rgb != want;
            fprintf(stderr, "sm3-filter.c: %s: %s: %s: %06lx, want %06lx: %s\n", builtin ? "builtin" : "ours",
                    filters[row].name, cases[column].name, rgb, want, rgb == want ? "ok" : "FAIL");
            // What is left after this must be background.
            for (int y = top; y < top + PanelSize; ++y)
                for (int x = left; x < left + PanelSize; ++x) pixels[y][x] = background;
        }
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) {
            if (pixels[y][x] == background) continue;
            if (!damaged++) fprintf(stderr, "sm3-filter.c: first damaged pixel %d,%d: %06lx\n", x, y, pixels[y][x]);
        }
    fprintf(stderr, "sm3-filter.c: %s: background %06lx: %d damaged pixels\n", builtin ? "builtin" : "ours",
            background, damaged);
    return failures + damaged;
}

static void testFilters(void)
{
    static const D3DVERTEXELEMENT9 elements[] = {
        {0, 0, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
        D3DDECL_END()
    };
    static const DWORD texels[2] = {0xff000000, 0xffffffff};
    IDirect3DSurface9 *back = NULL;
    IDirect3DVertexDeclaration9 *declaration = NULL;
    IDirect3DVertexShader9 *vertex = NULL;
    IDirect3DPixelShader9 *pixel[ShaderCount] = {0};
    IDirect3DTexture9 *texture = NULL;
    D3DLOCKED_RECT locked = {0};
    OK(IDirect3DDevice9_CreateTexture(device, 2, 1, 1, D3DUSAGE_DYNAMIC, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT, &texture,
                                      NULL));
    OK(IDirect3DTexture9_LockRect(texture, 0, &locked, NULL, D3DLOCK_DISCARD));
    memcpy(locked.pBits, texels, sizeof texels);
    OK(IDirect3DTexture9_UnlockRect(texture, 0));
    OK(IDirect3DDevice9_GetBackBuffer(device, 0, 0, D3DBACKBUFFER_TYPE_MONO, &back));
    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &vertex));
    for (size_t i = 0; i < COUNT(shaders); ++i)
        OK(IDirect3DDevice9_CreatePixelShader(device, shaders[i], &pixel[i]));

    OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    OK(IDirect3DDevice9_SetVertexShader(device, vertex));
    OK(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)texture));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_ADDRESSU, D3DTADDRESS_CLAMP));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_ADDRESSV, D3DTADDRESS_CLAMP));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MIPFILTER, D3DTEXF_NONE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_NONE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, FALSE));

    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, 0xff000000 | background, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));
    for (size_t row = 0; row < COUNT(filters); ++row) {
        OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MINFILTER, filters[row].min));
        OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAGFILTER, filters[row].mag));
        for (size_t column = 0; column < COUNT(cases); ++column) {
            OK(IDirect3DDevice9_SetPixelShader(device, pixel[cases[column].shader]));
            drawPanel(row, column);
        }
    }
    OK(IDirect3DDevice9_EndScene(device));
    const int failures = measure(back); // Present discards the contents.
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));
    CHECK(failures == 0);

    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    OK(IDirect3DDevice9_SetTexture(device, 0, NULL));
    for (size_t i = 0; i < COUNT(pixel); ++i)
        CHECK(IDirect3DPixelShader9_Release(pixel[i]) == 0);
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

    const HWND window = CreateWindowW(L"STATIC", L"sm3-filter", WS_POPUP, 0, 0, Width, Height, NULL, NULL,
                                      GetModuleHandleW(NULL), NULL);
    CHECK(window);
    IDirect3D9 *d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    D3DPRESENT_PARAMETERS pp = {
        .BackBufferWidth = Width, .BackBufferHeight = Height, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = window, .Windowed = TRUE
    };
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, window, D3DCREATE_SOFTWARE_VERTEXPROCESSING,
                               &pp, &device));
    CHECK(device);
    const int accepted = builtin ? 0 : testInvalid(); // Checked after the measurements are logged
    testFilters();
    CHECK(accepted == 0);

    CHECK(IDirect3DDevice9_Release(device) == 0);
    CHECK(IDirect3D9_Release(d3d) == 0);
    CHECK(DestroyWindow(window));
    return 0;
}
