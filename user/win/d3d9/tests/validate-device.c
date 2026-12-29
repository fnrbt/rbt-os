// ValidateDevice, written against the SDK's Direct3D 9 headers. "blit.sh validate-device" runs this
// with Wine's builtin d3d9.dll and then with ours; WINEDLLOVERRIDES tells which, as in sm2.c.
//
// Wine checks the filters of all samplers and the size of the depth surface, and nothing else.
// Ours must also report the texture stages that it cannot draw:
//                                             builtin                    ours
//   MINFILTER or MAGFILTER D3DTEXF_NONE       UNSUPPORTEDTEXTUREFILTER   the setter fails, D3D_OK
//   a stage that ours cannot draw             D3D_OK                     see stageCases
//   the same, disabled or behind shaders      D3D_OK                     D3D_OK
//   depth surface smaller than the target     CONFLICTINGRENDERSTATE     CONFLICTINGRENDERSTATE
//   sampled texture locked for writing        not called                 CONFLICTINGRENDERSTATE
//   render target 1 unlike target 0           not called                 CONFLICTINGRENDERSTATE
//   sRGB reads of a sampled HDR texture       not called                 WRONGTEXTUREFORMAT
//   ps_3_0 writes oC1 without target 1        not called                 CONFLICTINGRENDERSTATE
//   cube texture at a sampler of a ps_3_0     not called                 WRONGTEXTUREFORMAT
//   after a failed Reset                      not called                 DEVICELOST
//
// Success must report one pass, and failure must leave the output alone. What ours reports as
// invalid, it must also refuse to draw; the builtin DLL gets no such draws. Each correction is
// validated and draws a panel of its own color, and in the end every pixel of the frame is checked.
//
// Standard output belongs to the protocol of blit-submit.c, so all messages go to standard error.
// The first failure ends the program with status 1.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

// Panels fill a grid of cells in order. The texture has a texel for each cell.
enum { Columns = 8, Rows = 4, Cell = 16, Margin = 2, Width = Columns * Cell, Height = Rows * Cell };
#define COUNT(a) (sizeof(a) / sizeof *(a))

static IDirect3DDevice9 *device;
static BOOL builtin;
static const char *current = "start"; // The case, for messages

static void expect(int line, const char *what, HRESULT got, HRESULT wanted)
{
    if (got == wanted) return;
    fprintf(stderr, "validate-device.c:%d: %s: %s: %s: got %08lx, want %08lx\n", line, builtin ? "builtin" : "ours",
            current, what, (DWORD)got, (DWORD)wanted);
    exit(1);
}
#define EXPECT(call, wanted) expect(__LINE__, #call, (call), (wanted))
#define OK(call) EXPECT(call, D3D_OK)
#define CHECK(condition) expect(__LINE__, #condition, (condition) ? D3D_OK : E_FAIL, D3D_OK)

// Validation must not change what the next one finds, so repeat it.
static void validate(int line, HRESULT wanted)
{
    const DWORD poison = 0xdeadbeef;
    for (int i = 0; i < 3; ++i) {
        DWORD passes = poison;
        expect(line, "ValidateDevice", IDirect3DDevice9_ValidateDevice(device, &passes), wanted);
        if (passes == (wanted == D3D_OK ? 1 : poison)) continue;
        fprintf(stderr, "validate-device.c:%d: %s: %s: ValidateDevice returned %08lx and %08lx passes\n", line,
                builtin ? "builtin" : "ours", current, (DWORD)wanted, passes);
        exit(1);
    }
}
#define VALIDATE(wanted) validate(__LINE__, (wanted))

// --- shaders --------------------------------------------------------------------------------

// Position and color pass through both stages.
static const DWORD vertexCode2[] = {
    0xfffe0200,                         // vs_2_0
    0x0200001f, 0x80000000, 0x900f0000, // dcl_position v0
    0x0200001f, 0x8000000a, 0x900f0001, // dcl_color v1
    0x02000001, 0xc00f0000, 0x90e40000, // mov oPos, v0
    0x02000001, 0xd00f0000, 0x90e40001, // mov oD0, v1
    0x0000ffff                          // end
};
static const DWORD pixelCode2[] = {
    0xffff0200,                         // ps_2_0
    0x0200001f, 0x80000000, 0x900f0000, // dcl v0
    0x02000001, 0x800f0000, 0x90e40000, // mov r0, v0
    0x02000001, 0x800f0800, 0x80e40000, // mov oC0, r0
    0x0000ffff                          // end
};
static const DWORD vertexCode3[] = {
    0xfffe0300,                         // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000, // dcl_position v0
    0x0200001f, 0x8000000a, 0x900f0001, // dcl_color v1
    0x0200001f, 0x80000000, 0xe00f0000, // dcl_position o0
    0x0200001f, 0x8000000a, 0xe00f0001, // dcl_color o1
    0x02000001, 0xe00f0000, 0x90e40000, // mov o0, v0
    0x02000001, 0xe00f0001, 0x90e40001, // mov o1, v1
    0x0000ffff                          // end
};
static const DWORD pixelCode3[] = {
    0xffff0300,                         // ps_3_0
    0x0200001f, 0x8000000a, 0x900f0000, // dcl_color v0
    0x02000001, 0x800f0000, 0x90e40000, // mov r0, v0
    0x02000001, 0x800f0800, 0x80e40000, // mov oC0, r0
    0x0000ffff                          // end
};
// The color goes to target 0, and the center of texel (4, 2) of sampler 3 to target 1.
static const DWORD pixelCodeTwo[] = {
    0xffff0300,                                                             // ps_3_0
    0x05000051, 0xa00f0000, 0x3f100000, 0x3f200000, 0x00000000, 0x00000000, // def c0, .5625, .625, 0, 0
    0x0200001f, 0x8000000a, 0x900f0000,                                     // dcl_color v0
    0x0200001f, 0x90000000, 0xa00f0803,                                     // dcl_2d s3
    0x02000001, 0x800f0000, 0xa0e40000,                                     // mov r0, c0
    0x03000042, 0x800f0000, 0x80e40000, 0xa0e40803,                         // texld r0, r0, s3
    0x02000001, 0x800f0800, 0x90e40000,                                     // mov oC0, v0
    0x02000001, 0x800f0801, 0x80e40000,                                     // mov oC1, r0
    0x0000ffff                                                              // end
};

// --- drawing--------------------------------------------------------------------------------

typedef struct { float position[4]; D3DCOLOR color; float texcoord[2]; } Vertex;
enum { PlainFvf = D3DFVF_XYZRHW | D3DFVF_DIFFUSE, TexturedFvf = PlainFvf | D3DFVF_TEX1 };

// Where the color of a panel comes from. With Texel, the diffuse color is wrong in every channel.
enum Source { Diffuse, Texel, Shaded };

static const D3DCOLOR background = 0xff102030;
static int panels; // Drawn in this frame

// Distinct, since the factors are odd
static D3DCOLOR panelColor(int i)
{
    return D3DCOLOR_XRGB((i * 37 + 40) & 255, (i * 91 + 20) & 255, (i * 53 + 70) & 255);
}

// Pixel centers are at integers. Edges are at halves, so that no center is on one.
static HRESULT drawQuad(int left, int top, int right, int bottom, enum Source source, D3DCOLOR color, int texel)
{
    Vertex vertices[4];
    for (int i = 0; i < 4; ++i) {
        const float x = (float)(i & 1 ? right : left) - .5f, y = (float)(i & 2 ? bottom : top) - .5f;
        vertices[i] = (Vertex){
            {x, y, .5f, 1.f}, color,
            {((float)(texel % Columns) + .5f) / Columns, ((float)(texel / Columns) + .5f) / Rows}
        };
        if (source != Shaded) continue;
        vertices[i].position[0] = 2.f * x / Width - 1.f;
        vertices[i].position[1] = 1.f - 2.f * y / Height;
    }
    return IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2, vertices, sizeof *vertices);
}

static void drawPanel(int line, enum Source source)
{
    const int i = panels++, left = i % Columns * Cell, top = i / Columns * Cell;
    CHECK(i < Columns * Rows);
    const D3DCOLOR color = source == Texel ? ~panelColor(i) : panelColor(i);
    expect(line, "drawPanel", drawQuad(left + Margin, top + Margin, left + Cell - Margin, top + Cell - Margin, source,
                                       color, i), D3D_OK);
}
#define PANEL(source) drawPanel(__LINE__, (source))

// Ours must refuse to draw what it reported as invalid. If it does draw, this ruins the frame.
static void refuseDraw(int line, HRESULT wanted)
{
    if (!builtin) expect(line, "refused draw", drawQuad(0, 0, Width, Height, Diffuse, 0xffff00ff, 0), wanted);
}
#define REFUSE_DRAW(wanted) refuseDraw(__LINE__, (wanted))

static void beginFrame(void)
{
    panels = 0;
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, background, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));
}

// Read the frame back over contents that are wrong everywhere, compare it, and present it.
static void endFrame(void)
{
    static DWORD want[Height][Width];
    IDirect3DSurface9 *back = NULL, *memory = NULL;
    D3DLOCKED_RECT locked = {0};
    OK(IDirect3DDevice9_EndScene(device));
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) {
            const int i = y / Cell * Columns + x / Cell, u = x % Cell, v = y % Cell;
            const BOOL inside = i < panels && u >= Margin && u < Cell - Margin && v >= Margin && v < Cell - Margin;
            want[y][x] = (inside ? panelColor(i) : background) & 0xffffff;
        }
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
            const DWORD got = ((const DWORD *)((const BYTE *)locked.pBits + y * locked.Pitch))[x] & 0xffffff;
            if (got == want[y][x]) continue;
            fprintf(stderr, "validate-device.c: %s: %s: pixel %d,%d (panel %d of %d): got %06lx, want %06lx\n",
                    builtin ? "builtin" : "ours", current, x, y, y / Cell * Columns + x / Cell, panels, got,
                    want[y][x]);
            exit(1);
        }
    OK(IDirect3DSurface9_UnlockRect(memory));
    IDirect3DSurface9_Release(memory);
    IDirect3DSurface9_Release(back);
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));
}

// --- state ----------------------------------------------------------------------------------

enum Bound { Unbound, Flat, Cube, BoundCount };
static IDirect3DBaseTexture9 *textures[BoundCount];

static void createTextures(void)
{
    IDirect3DTexture9 *flat = NULL;
    IDirect3DCubeTexture9 *cube = NULL;
    D3DLOCKED_RECT locked = {0};
    OK(IDirect3DDevice9_CreateTexture(device, Columns, Rows, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, &flat, NULL));
    OK(IDirect3DTexture9_LockRect(flat, 0, &locked, NULL, 0));
    for (int i = 0; i < Columns * Rows; ++i)
        ((DWORD *)((BYTE *)locked.pBits + i / Columns * locked.Pitch))[i % Columns] = panelColor(i);
    OK(IDirect3DTexture9_UnlockRect(flat, 0));
    // Never sampled, so it needs no contents
    OK(IDirect3DDevice9_CreateCubeTexture(device, 4, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, &cube, NULL));
    textures[Flat] = (IDirect3DBaseTexture9 *)flat;
    textures[Cube] = (IDirect3DBaseTexture9 *)cube;
}

static void setStage(DWORD stage, D3DTEXTURESTAGESTATETYPE type, DWORD value)
{
    OK(IDirect3DDevice9_SetTextureStageState(device, stage, type, value));
}

// The valid state that the cases start from and return to: only the texture's color, on all channels
// that are compared.
static void setValidStages(void)
{
    static const struct { DWORD stage; D3DTEXTURESTAGESTATETYPE type; DWORD value; } states[] = {
        {0, D3DTSS_COLOROP, D3DTOP_SELECTARG1}, {0, D3DTSS_COLORARG1, D3DTA_TEXTURE}, {0, D3DTSS_COLORARG2, D3DTA_CURRENT},
        {0, D3DTSS_ALPHAOP, D3DTOP_SELECTARG1}, {0, D3DTSS_ALPHAARG1, D3DTA_DIFFUSE}, {0, D3DTSS_ALPHAARG2, D3DTA_CURRENT},
        {0, D3DTSS_TEXTURETRANSFORMFLAGS, D3DTTFF_DISABLE}, {1, D3DTSS_COLOROP, D3DTOP_DISABLE},
        {1, D3DTSS_COLORARG1, D3DTA_CURRENT}, {1, D3DTSS_ALPHAOP, D3DTOP_DISABLE}
    };
    for (size_t i = 0; i < COUNT(states); ++i) setStage(states[i].stage, states[i].type, states[i].value);
    OK(IDirect3DDevice9_SetTexture(device, 0, textures[Flat]));
    OK(IDirect3DDevice9_SetFVF(device, TexturedFvf));
}

static void setRenderStates(void)
{
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_NONE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_LIGHTING, FALSE));
}

// --- cases ----------------------------------------------------------------------------------

// The builtin DLL takes the filter and then fails to validate. Ours refuses it and keeps the old one.
static void testFilters(void)
{
    static const struct { const char *name; DWORD sampler; D3DSAMPLERSTATETYPE type; DWORD valid; } cases[] = {
        {"MINFILTER none, sampler 0", 0, D3DSAMP_MINFILTER, D3DTEXF_POINT},
        {"MAGFILTER none, unused sampler 5", 5, D3DSAMP_MAGFILTER, D3DTEXF_LINEAR} // Not the default
    };
    for (size_t i = 0; i < COUNT(cases); ++i) {
        DWORD value = 0xdeadbeef;
        current = cases[i].name;
        OK(IDirect3DDevice9_SetSamplerState(device, cases[i].sampler, cases[i].type, cases[i].valid));
        VALIDATE(D3D_OK);
        EXPECT(IDirect3DDevice9_SetSamplerState(device, cases[i].sampler, cases[i].type, D3DTEXF_NONE),
               builtin ? D3D_OK : D3DERR_INVALIDCALL);
        OK(IDirect3DDevice9_GetSamplerState(device, cases[i].sampler, cases[i].type, &value));
        CHECK(value == (builtin ? (DWORD)D3DTEXF_NONE : cases[i].valid));
        VALIDATE(builtin ? D3DERR_UNSUPPORTEDTEXTUREFILTER : D3D_OK);

        OK(IDirect3DDevice9_SetSamplerState(device, cases[i].sampler, cases[i].type, cases[i].valid));
        VALIDATE(D3D_OK);
        PANEL(Texel);
    }
}

// One change each to the valid stages. All are legal in Direct3D; ours does not implement them.
static const struct {
    const char *name;
    enum Bound texture;
    DWORD stage;
    D3DTEXTURESTAGESTATETYPE type;
    DWORD value;
    HRESULT ours;
} stageCases[] = {
    // The first two change only the texture.
    {"no texture", Unbound, 0, D3DTSS_COLORARG1, D3DTA_TEXTURE, D3DERR_WRONGTEXTUREFORMAT},
    {"cube texture", Cube, 0, D3DTSS_COLORARG1, D3DTA_TEXTURE, D3DERR_WRONGTEXTUREFORMAT},
    {"COLOROP ADD", Flat, 0, D3DTSS_COLOROP, D3DTOP_ADD, D3DERR_UNSUPPORTEDCOLOROPERATION},
    {"ALPHAOP ADD", Flat, 0, D3DTSS_ALPHAOP, D3DTOP_ADD, D3DERR_UNSUPPORTEDALPHAOPERATION},
    {"COLORARG1 TFACTOR", Flat, 0, D3DTSS_COLORARG1, D3DTA_TFACTOR, D3DERR_UNSUPPORTEDCOLORARG},
    {"ALPHAARG1 TFACTOR", Flat, 0, D3DTSS_ALPHAARG1, D3DTA_TFACTOR, D3DERR_UNSUPPORTEDALPHAARG},
    {"second stage", Flat, 1, D3DTSS_COLOROP, D3DTOP_SELECTARG1, D3DERR_TOOMANYOPERATIONS},
    {"texture transform", Flat, 0, D3DTSS_TEXTURETRANSFORMFLAGS, D3DTTFF_COUNT2, D3DERR_CONFLICTINGRENDERSTATE}
};

static void testStages(void)
{
    for (size_t i = 0; i < COUNT(stageCases); ++i) {
        current = stageCases[i].name;
        OK(IDirect3DDevice9_SetTexture(device, 0, textures[stageCases[i].texture]));
        setStage(stageCases[i].stage, stageCases[i].type, stageCases[i].value);
        VALIDATE(builtin ? D3D_OK : stageCases[i].ours);
        REFUSE_DRAW(D3DERR_NOTAVAILABLE);

        // Disabling the color of stage 0 disables all of it, and all later stages.
        setStage(0, D3DTSS_COLOROP, D3DTOP_DISABLE);
        VALIDATE(D3D_OK);
        PANEL(Diffuse);

        setValidStages();
        VALIDATE(D3D_OK);
        PANEL(Texel);
    }
}

// Shaders replace the stages, so an unsupported one matters only once they are gone. Nor does it
// matter that a cube texture is still bound, since these shaders sample nothing.
static void testShaders(void)
{
    static const D3DVERTEXELEMENT9 elements[] = {
        {0, offsetof(Vertex, position), D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
        {0, offsetof(Vertex, color), D3DDECLTYPE_D3DCOLOR, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_COLOR, 0},
        D3DDECL_END()
    };
    static const struct { const char *name; const DWORD *vertex, *pixel; } pairs[] = {
        {"vs_2_0, ps_2_0", vertexCode2, pixelCode2},
        {"vs_3_0, ps_3_0", vertexCode3, pixelCode3}
    };
    IDirect3DVertexDeclaration9 *declaration = NULL;
    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    for (size_t i = 0; i < COUNT(pairs); ++i) {
        IDirect3DVertexShader9 *vertex = NULL;
        IDirect3DPixelShader9 *pixel = NULL;
        current = pairs[i].name;
        OK(IDirect3DDevice9_CreateVertexShader(device, pairs[i].vertex, &vertex));
        OK(IDirect3DDevice9_CreatePixelShader(device, pairs[i].pixel, &pixel));
        setStage(0, D3DTSS_COLOROP, D3DTOP_ADD);
        OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
        OK(IDirect3DDevice9_SetVertexShader(device, vertex));
        OK(IDirect3DDevice9_SetPixelShader(device, pixel));
        OK(IDirect3DDevice9_SetTexture(device, 0, textures[Cube]));
        VALIDATE(D3D_OK);
        PANEL(Shaded);

        OK(IDirect3DDevice9_SetTexture(device, 0, textures[Flat]));
        OK(IDirect3DDevice9_SetVertexShader(device, NULL));
        OK(IDirect3DDevice9_SetPixelShader(device, NULL));
        OK(IDirect3DDevice9_SetFVF(device, TexturedFvf));
        VALIDATE(builtin ? D3D_OK : D3DERR_UNSUPPORTEDCOLOROPERATION);
        setValidStages();
        VALIDATE(D3D_OK);
        PANEL(Texel);
        IDirect3DVertexShader9_Release(vertex);
        IDirect3DPixelShader9_Release(pixel);
    }
    IDirect3DVertexDeclaration9_Release(declaration);
}

// A pixel shader that samples s3 and writes oC1 needs a 2D texture there and render target 1. The
// builtin DLL gets only the valid state. The frame shows target 0; target 1 is not read back.
static void testSecondOutput(void)
{
    static const D3DVERTEXELEMENT9 elements[] = {
        {0, offsetof(Vertex, position), D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
        {0, offsetof(Vertex, color), D3DDECLTYPE_D3DCOLOR, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_COLOR, 0},
        D3DDECL_END()
    };
    IDirect3DVertexDeclaration9 *declaration = NULL;
    IDirect3DVertexShader9 *vertex = NULL;
    IDirect3DPixelShader9 *pixel = NULL;
    IDirect3DSurface9 *second = NULL;
    current = "oC1 without render target 1";
    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode3, &vertex));
    OK(IDirect3DDevice9_CreatePixelShader(device, pixelCodeTwo, &pixel));
    OK(IDirect3DDevice9_CreateRenderTarget(device, Width, Height, D3DFMT_X8R8G8B8, D3DMULTISAMPLE_NONE, 0, FALSE,
                                           &second, NULL));
    OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    OK(IDirect3DDevice9_SetVertexShader(device, vertex));
    OK(IDirect3DDevice9_SetPixelShader(device, pixel));
    OK(IDirect3DDevice9_SetTexture(device, 3, textures[Flat]));
    if (!builtin) VALIDATE(D3DERR_CONFLICTINGRENDERSTATE);
    REFUSE_DRAW(D3DERR_NOTAVAILABLE);

    OK(IDirect3DDevice9_SetRenderTarget(device, 1, second));
    if (!builtin) {
        current = "cube texture at s3";
        OK(IDirect3DDevice9_SetTexture(device, 3, textures[Cube]));
        VALIDATE(D3DERR_WRONGTEXTUREFORMAT);
        REFUSE_DRAW(D3DERR_NOTAVAILABLE);
        OK(IDirect3DDevice9_SetTexture(device, 3, textures[Flat]));
    }
    current = "oC1 and s3";
    VALIDATE(D3D_OK);
    PANEL(Shaded);

    OK(IDirect3DDevice9_SetRenderTarget(device, 1, NULL));
    OK(IDirect3DDevice9_SetTexture(device, 3, NULL));
    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    setValidStages();
    VALIDATE(D3D_OK);
    IDirect3DSurface9_Release(second);
    IDirect3DPixelShader9_Release(pixel);
    IDirect3DVertexShader9_Release(vertex);
    IDirect3DVertexDeclaration9_Release(declaration);
}

static void testDepth(void)
{
    IDirect3DSurface9 *depth = NULL;
    current = "small depth surface";
    OK(IDirect3DDevice9_CreateDepthStencilSurface(device, 16, 16, D3DFMT_D16, D3DMULTISAMPLE_NONE, 0, FALSE, &depth,
                                                  NULL));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_TRUE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZWRITEENABLE, TRUE));
    OK(IDirect3DDevice9_SetDepthStencilSurface(device, depth));
    VALIDATE(D3DERR_CONFLICTINGRENDERSTATE);
    REFUSE_DRAW(D3DERR_INVALIDCALL);

    OK(IDirect3DDevice9_SetDepthStencilSurface(device, NULL));
    VALIDATE(D3D_OK);
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    VALIDATE(D3D_OK);
    PANEL(Texel);
    IDirect3DSurface9_Release(depth);
}

// Resources whose current state rules out a draw, though every setter succeeded. Only for ours.
static void testResources(void)
{
    static const struct { const char *name; UINT width, height; D3DFORMAT format; } targets[] = {
        {"second target of another size", Width / 2, Height, D3DFMT_X8R8G8B8},
        {"second target of another format", Width, Height, D3DFMT_A8R8G8B8}
    };
    IDirect3DTexture9 *flat = (IDirect3DTexture9 *)textures[Flat], *hdr = NULL;
    D3DLOCKED_RECT locked = {0};

    current = "texture locked for writing";
    OK(IDirect3DTexture9_LockRect(flat, 0, &locked, NULL, 0));
    VALIDATE(D3DERR_CONFLICTINGRENDERSTATE);
    REFUSE_DRAW(D3DERR_INVALIDCALL);
    OK(IDirect3DTexture9_UnlockRect(flat, 0)); // With its old contents
    VALIDATE(D3D_OK);
    PANEL(Texel);

    for (size_t i = 0; i < COUNT(targets); ++i) {
        IDirect3DSurface9 *second = NULL;
        current = targets[i].name;
        OK(IDirect3DDevice9_CreateRenderTarget(device, targets[i].width, targets[i].height, targets[i].format,
                                               D3DMULTISAMPLE_NONE, 0, FALSE, &second, NULL));
        OK(IDirect3DDevice9_SetRenderTarget(device, 1, second));
        VALIDATE(D3DERR_CONFLICTINGRENDERSTATE);
        REFUSE_DRAW(D3DERR_INVALIDCALL);
        OK(IDirect3DDevice9_SetRenderTarget(device, 1, NULL));
        VALIDATE(D3D_OK);
        PANEL(Texel);
        IDirect3DSurface9_Release(second);
    }

    current = "sRGB reads of an HDR texture"; // Never sampled, so it needs no contents
    OK(IDirect3DDevice9_CreateTexture(device, Columns, Rows, 1, D3DUSAGE_RENDERTARGET, D3DFMT_A16B16G16R16F,
                                      D3DPOOL_DEFAULT, &hdr, NULL));
    OK(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)hdr));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_SRGBTEXTURE, TRUE));
    VALIDATE(D3DERR_WRONGTEXTUREFORMAT);
    REFUSE_DRAW(D3DERR_NOTAVAILABLE);
    setStage(0, D3DTSS_COLOROP, D3DTOP_DISABLE);
    VALIDATE(D3D_OK);
    PANEL(Diffuse);
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_SRGBTEXTURE, FALSE));
    setValidStages();
    VALIDATE(D3D_OK);
    PANEL(Texel);
    IDirect3DTexture9_Release(hdr);
}

static D3DPRESENT_PARAMETERS parameters(HWND window)
{
    return (D3DPRESENT_PARAMETERS){
        .BackBufferWidth = Width, .BackBufferHeight = Height, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = window, .Windowed = TRUE
    };
}

// A buffer in the default pool makes Reset fail, which loses the device until one succeeds.
static void testReset(HWND window)
{
    IDirect3DVertexBuffer9 *blocker = NULL;
    D3DPRESENT_PARAMETERS pp = parameters(window);
    current = "failed Reset";
    OK(IDirect3DDevice9_CreateVertexBuffer(device, 64, D3DUSAGE_WRITEONLY, 0, D3DPOOL_DEFAULT, &blocker, NULL));
    EXPECT(IDirect3DDevice9_Reset(device, &pp), D3DERR_INVALIDCALL);
    if (!builtin) {
        EXPECT(IDirect3DDevice9_TestCooperativeLevel(device), D3DERR_DEVICENOTRESET);
        VALIDATE(D3DERR_DEVICELOST);
    }

    current = "Reset";
    CHECK(IDirect3DVertexBuffer9_Release(blocker) == 0);
    pp = parameters(window);
    OK(IDirect3DDevice9_Reset(device, &pp));
    VALIDATE(D3D_OK);
    setRenderStates();
    setValidStages();
    beginFrame();
    VALIDATE(D3D_OK);
    PANEL(Texel);
    endFrame();
}

int main(void)
{
    const char *overrides = getenv("WINEDLLOVERRIDES");
    builtin = overrides && strstr(overrides, "d3d9=b");
    CHECK(builtin || (overrides && strstr(overrides, "d3d9=n")));

    const HWND window = CreateWindowW(L"STATIC", L"validate-device", WS_POPUP, 0, 0, Width, Height, NULL, NULL,
                                      GetModuleHandleW(NULL), NULL);
    CHECK(window);
    IDirect3D9 *d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    D3DPRESENT_PARAMETERS pp = parameters(window);
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, window, D3DCREATE_HARDWARE_VERTEXPROCESSING,
                               &pp, &device));

    current = "new device"; // No scene, streams, vertex format or texture
    VALIDATE(D3D_OK);
    if (!builtin) EXPECT(IDirect3DDevice9_ValidateDevice(device, NULL), D3DERR_INVALIDCALL); // Wine would crash

    createTextures();
    setRenderStates();
    beginFrame();
    current = "untextured";
    OK(IDirect3DDevice9_SetFVF(device, PlainFvf));
    setStage(0, D3DTSS_COLOROP, D3DTOP_SELECTARG1);
    setStage(0, D3DTSS_COLORARG1, D3DTA_DIFFUSE);
    setStage(0, D3DTSS_ALPHAARG1, D3DTA_DIFFUSE);
    VALIDATE(D3D_OK);
    PANEL(Diffuse);
    current = "textured";
    setValidStages();
    VALIDATE(D3D_OK);
    PANEL(Texel);

    testFilters();
    testStages();
    testShaders();
    testDepth();
    testSecondOutput();
    if (!builtin) testResources();
    current = "frame";
    endFrame();
    testReset(window);

    current = "release";
    OK(IDirect3DDevice9_SetTexture(device, 0, NULL));
    CHECK(textures[Flat]->lpVtbl->Release(textures[Flat]) == 0);
    CHECK(textures[Cube]->lpVtbl->Release(textures[Cube]) == 0);
    CHECK(IDirect3DDevice9_Release(device) == 0);
    CHECK(IDirect3D9_Release(d3d) == 0);
    CHECK(DestroyWindow(window));
    fprintf(stderr, "validate-device.c: %s: all cases passed\n", builtin ? "builtin" : "ours");
    return 0;
}
