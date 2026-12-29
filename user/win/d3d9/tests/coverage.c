// Alpha test and sRGB texture consumer, written against the SDK's Direct3D 9 headers.
//
// PipelineTest returns 0, or the line of the first check that failed. It presents once,
// 320x200 X8R8G8B8, and does not read pixels back; coverage.json describes the frame.
// Every edge is half way between pixel centers, which Direct3D 9 puts at integers, so
// regions are exact. Draws write only RGB: alpha stays 255 from the clear, while the
// alpha test still sees the alpha that the pixel shader or stage 0 produced.
//
// Eight cells per row, 16 pixels wide, at x = 8 + 20 * column:
//   y 8..19    shader alpha 0x40, ref 0x80   column n uses D3DCMPFUNC n + 1
//   y 24..35   shader alpha 0xc0, ref 0x80   likewise
//   y 40..51   shader alpha 0, ref 0         likewise; equal without any rounding
//   y 56..67   shader alpha 1, ref 0xff      likewise
//   y 72..83   shader alpha 0x80             shaderSteps
//   y 128..143 fixed function, no texture    plainSteps
//   y 152..167 fixed function, textured      texturedSteps; four columns of 4 pixels
// Depth and clears, y 8..39 and 48..79:
//   x 180..219, y 8    a discarded near quad changes neither color nor depth
//   x 232..271, y 8    a near quad that passes hides a later, farther one
//   x 180..219, y 48   one draw, half discarded; a farther quad fills the holes
//   x 232..271, y 48   Clear clipped by the scissor, while the alpha test is NEVER
//   x 280..311, y 48   the same with a rectangle, which the scissor clips too
// sRGB reads of one texture, 40 pixels wide at x = 8 + 48 * n, y 96..119. Texel columns
// are gray 0x80, white, gray, black; 0x80 decodes to 55.04 / 255, so it becomes 0x37:
//   off, on, off, on with an alpha test that passes only if alpha is not decoded
// Magenta anywhere means that the depth test let through what it should have hidden.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>

int PipelineTest(HWND hwnd);

typedef struct { float x, y, z, w, u, v; } Vertex;
typedef struct { float x, y, z, rhw; D3DCOLOR color; } PlainVertex;
typedef struct { float x, y, z, rhw; D3DCOLOR color; float u, v; } TexturedVertex;

enum {
    Width = 320, Height = 200, Columns = 8, CellWidth = 16,
    PlainFvf = D3DFVF_XYZRHW | D3DFVF_DIFFUSE, TexturedFvf = PlainFvf | D3DFVF_TEX1,
    RgbOnly = D3DCOLORWRITEENABLE_RED | D3DCOLORWRITEENABLE_GREEN | D3DCOLORWRITEENABLE_BLUE
};
static const D3DCOLOR hidden = 0xffff00ff;
static const D3DCOLOR white = 0xffffffff;

// Shader quads: five rows of cells, then these.
enum { FunctionRows = 4, GridRows = 5, GridQuads = GridRows * Columns };
enum {
    KeptBase = GridQuads, KeptNear, KeptMiddle, PassedNear, PassedFar, CutoutNear, CutoutFar,
    ScissorCover, RectCover, Srgb0, Srgb1, Srgb2, Srgb3, QuadCount
};
typedef struct { int left, top, width, height; float z; } Placement;
static const Placement placements[QuadCount - GridQuads] = {
    {180, 8, 40, 32, .75f}, {180, 8, 40, 32, .25f}, {180, 8, 20, 32, .5f},
    {232, 8, 40, 32, .25f}, {232, 8, 40, 32, .5f},
    {180, 48, 40, 32, .25f}, {180, 48, 40, 32, .5f},
    {232, 48, 40, 32, .5f}, {280, 48, 32, 32, .5f},
    {8, 96, 40, 24, .5f}, {56, 96, 40, 24, .5f}, {104, 96, 40, 24, .5f}, {152, 96, 40, 24, .5f}
};

static const DWORD vertexCode[] = {
    0xfffe0300,                                     // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
    0x0200001f, 0x80000005, 0x900f0001,             // dcl_texcoord v1
    0x0200001f, 0x80000000, 0xe00f0000,             // dcl_position o0
    0x0200001f, 0x80000005, 0xe00f0001,             // dcl_texcoord o1
    0x02000001, 0xe00f0000, 0x90e40000,             // mov o0, v0
    0x02000001, 0xe00f0001, 0x90e40001,             // mov o1, v1
    0x0000ffff
};
static const DWORD pixelCode[] = {
    0xffff0300,                                     // ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,             // dcl_texcoord v0
    0x0200001f, 0x90000000, 0xa00f0800,             // dcl_2d s0
    0x03000042, 0x800f0000, 0x90e40000, 0xa0e40800, // texld r0, v0, s0
    0x03000005, 0x800f0800, 0x80e40000, 0xa0e40000, // mul oC0, r0, c0
    0x0000ffff
};
static const D3DVERTEXELEMENT9 elements[] = {
    {0, 0, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
    {0, 16, D3DDECLTYPE_FLOAT2, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_TEXCOORD, 0},
    D3DDECL_END()
};

// Texel columns, the same in every row.
static const DWORD whiteTexels[4] = {0xffffffff, 0xffffffff, 0xffffffff, 0xffffffff};
static const DWORD cutoutTexels[4] = {0x40cc3300, 0xc0009966, 0x403366ff, 0xc0ffcc00};
static const DWORD grayTexels[4] = {0x80808080, 0xffffffff, 0x80808080, 0xff000000};

// The first four rows. Each draw changes the reference, every fourth the function.
static const struct { DWORD ref; D3DCOLOR color; } functionRows[FunctionRows] = {
    {0x80, 0x40e04020}, {0x80, 0xc020c060}, {0x00, 0x004080ff}, {0xff, 0xffffc020}
};

typedef struct { BOOL enable; DWORD func, ref; D3DCOLOR color; } Step;
static const Step shaderSteps[Columns] = {
    {TRUE, D3DCMP_GREATER, 0x40, 0x80c060e0},  // drawn
    {TRUE, D3DCMP_GREATER, 0xc0, 0x80c060e0},
    {FALSE, D3DCMP_GREATER, 0xc0, 0x80c060e0}, // drawn
    {TRUE, D3DCMP_GREATER, 0xc0, 0x80c060e0},
    {TRUE, D3DCMP_LESS, 0xc0, 0x80c060e0},     // drawn
    {TRUE, D3DCMP_LESS, 0x40, 0x80c060e0},
    {FALSE, D3DCMP_NEVER, 0x40, 0x80c060e0},   // drawn
    {TRUE, D3DCMP_NEVER, 0x40, 0x80c060e0}
};
// The first three differ in the reference alone, so a shader cached for the first must
// not serve the second, and may serve the third.
static const Step plainSteps[Columns] = {
    {TRUE, D3DCMP_GREATER, 0x40, 0x80f09030},  // drawn
    {TRUE, D3DCMP_GREATER, 0xc0, 0x80f09030},
    {TRUE, D3DCMP_GREATER, 0x40, 0x80f09030},  // drawn
    {TRUE, D3DCMP_LESS, 0x40, 0x80f09030},
    {TRUE, D3DCMP_LESS, 0xc0, 0x80f09030},     // drawn
    {FALSE, D3DCMP_LESS, 0x40, 0x80f09030},    // drawn
    {TRUE, D3DCMP_LESS, 0x40, 0x80f09030},
    {TRUE, D3DCMP_EQUAL, 0xff, 0xfff09030}     // drawn
};
// Alpha is the texel's, 0x40 or 0xc0 by column, and the diffuse alpha of 0 is unused.
// The last step multiplies the two: 0x20 or 0x60.
static const Step texturedSteps[Columns] = {
    {TRUE, D3DCMP_GREATER, 0x80, 0x00ffffff},  // columns 1 and 3
    {TRUE, D3DCMP_GREATER, 0xe0, 0x00ffffff},
    {TRUE, D3DCMP_GREATER, 0x20, 0x00ffffff},  // all
    {TRUE, D3DCMP_LESS, 0x80, 0x00ffffff},     // columns 0 and 2
    {FALSE, D3DCMP_LESS, 0x20, 0x00ffffff},    // all
    {TRUE, D3DCMP_LESS, 0x20, 0x00ffffff},
    {TRUE, D3DCMP_GREATER, 0x80, 0x00ffffff},  // columns 1 and 3
    {TRUE, D3DCMP_GREATER, 0x30, 0x80ffffff}   // columns 1 and 3
};

static int cellLeft(int column) { return 8 + 20 * column; }

// Covers pixels left..left+width-1, top..top+height-1 of the target.
static void writeQuad(Vertex *out, const Placement *p)
{
    for (int i = 0; i < 4; ++i) {
        const int x = p->left + (i & 1 ? p->width : 0), y = p->top + (i & 2 ? p->height : 0);
        out[i].x = ((float)x - 160.5f) / 160.f;
        out[i].y = (100.5f - (float)y) / 100.f;
        out[i].z = p->z;
        out[i].w = 1.f;
        out[i].u = i & 1 ? 1.f : 0.f;
        out[i].v = i & 2 ? 1.f : 0.f;
    }
}

static HRESULT createTexture(IDirect3DDevice9 *device, const DWORD *columns, IDirect3DTexture9 **out)
{
    D3DLOCKED_RECT locked;
    HRESULT hr = IDirect3DDevice9_CreateTexture(device, 4, 4, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, out, NULL);
    if (FAILED(hr) || FAILED(hr = IDirect3DTexture9_LockRect(*out, 0, &locked, NULL, 0))) return hr;
    for (int y = 0; y < 4; ++y)
        for (int x = 0; x < 4; ++x)
            ((DWORD *)((BYTE *)locked.pBits + y * locked.Pitch))[x] = columns[x];
    return IDirect3DTexture9_UnlockRect(*out, 0);
}

static BOOL setState(IDirect3DDevice9 *device, D3DRENDERSTATETYPE state, DWORD value)
{
    DWORD got = ~value;
    return SUCCEEDED(IDirect3DDevice9_SetRenderState(device, state, value)) &&
           SUCCEEDED(IDirect3DDevice9_GetRenderState(device, state, &got)) && got == value;
}

static BOOL setAlphaTest(IDirect3DDevice9 *device, BOOL enable, DWORD func, DWORD ref)
{
    return setState(device, D3DRS_ALPHATESTENABLE, (DWORD)enable) && setState(device, D3DRS_ALPHAFUNC, func) &&
           setState(device, D3DRS_ALPHAREF, ref);
}

static BOOL setSrgb(IDirect3DDevice9 *device, DWORD value)
{
    DWORD got = ~value;
    return SUCCEEDED(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_SRGBTEXTURE, value)) &&
           SUCCEEDED(IDirect3DDevice9_GetSamplerState(device, 0, D3DSAMP_SRGBTEXTURE, &got)) && got == value;
}

// Draw one indexed quad with the shaders, multiplying the texture by a color.
static HRESULT drawShader(IDirect3DDevice9 *device, UINT quad, D3DCOLOR color)
{
    const float tint[4] = {
        (float)(color >> 16 & 255) / 255.f, (float)(color >> 8 & 255) / 255.f,
        (float)(color & 255) / 255.f, (float)(color >> 24) / 255.f
    };
    const HRESULT hr = IDirect3DDevice9_SetPixelShaderConstantF(device, 0, tint, 1);
    if (FAILED(hr)) return hr;
    return IDirect3DDevice9_DrawIndexedPrimitive(device, D3DPT_TRIANGLELIST, 0, quad * 4, 4, quad * 6, 2);
}

// Draw one 16x16 cell with the fixed function. The FVF is already set.
static HRESULT drawFixed(IDirect3DDevice9 *device, BOOL textured, int left, int top, D3DCOLOR color)
{
    PlainVertex plain[4];
    TexturedVertex withUv[4];
    for (int i = 0; i < 4; ++i) {
        const float x = (float)(left + (i & 1 ? CellWidth : 0)) - .5f;
        const float y = (float)(top + (i & 2 ? CellWidth : 0)) - .5f;
        plain[i] = (PlainVertex){x, y, .5f, 1.f, color};
        withUv[i] = (TexturedVertex){x, y, .5f, 1.f, color, i & 1 ? 1.f : 0.f, i & 2 ? 1.f : 0.f};
    }
    return textured ? IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2, withUv, sizeof withUv[0])
                    : IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2, plain, sizeof plain[0]);
}

#define CHECK(condition) do { if (!(condition)) { result = __LINE__; goto done; } } while (0)
#define OK(call) CHECK(SUCCEEDED(call))
// Release an object that nothing else holds.
#define DROP(type, object) \
    do { type *held = (object); (object) = NULL; CHECK(type##_Release(held) == 0); } while (0)
#define TEXTURE(texture) OK(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)(texture)))
#define STAGE(state, value) OK(IDirect3DDevice9_SetTextureStageState(device, 0, state, value))

int PipelineTest(HWND hwnd)
{
    static const WORD corner[6] = {0, 1, 2, 2, 1, 3}; // Clockwise on screen.
    int result = 0;
    IDirect3D9 *d3d = NULL;
    IDirect3DDevice9 *device = NULL;
    IDirect3DTexture9 *solid = NULL, *cutout = NULL, *gray = NULL;
    IDirect3DVertexDeclaration9 *declaration = NULL;
    IDirect3DVertexBuffer9 *vertices = NULL;
    IDirect3DIndexBuffer9 *indices = NULL;
    IDirect3DVertexShader9 *vertexShader = NULL;
    IDirect3DPixelShader9 *pixelShader = NULL;

    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    D3DPRESENT_PARAMETERS pp = {
        .BackBufferWidth = Width, .BackBufferHeight = Height, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = hwnd, .Windowed = TRUE,
        .EnableAutoDepthStencil = TRUE, .AutoDepthStencilFormat = D3DFMT_D16
    };
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, hwnd,
                               D3DCREATE_SOFTWARE_VERTEXPROCESSING, &pp, &device));
    CHECK(device);

    OK(createTexture(device, whiteTexels, &solid));
    OK(createTexture(device, cutoutTexels, &cutout));
    OK(createTexture(device, grayTexels, &gray));

    void *data = NULL;
    OK(IDirect3DDevice9_CreateVertexBuffer(device, QuadCount * 4 * sizeof(Vertex), D3DUSAGE_DYNAMIC | D3DUSAGE_WRITEONLY,
                                           0, D3DPOOL_DEFAULT, &vertices, NULL));
    OK(IDirect3DVertexBuffer9_Lock(vertices, 0, 0, &data, D3DLOCK_DISCARD));
    CHECK(data);
    for (int i = 0; i < QuadCount; ++i) {
        const Placement cell = {cellLeft(i % Columns), 8 + 16 * (i / Columns), CellWidth, 12, .5f};
        writeQuad((Vertex *)data + i * 4, i < GridQuads ? &cell : &placements[i - GridQuads]);
    }
    OK(IDirect3DVertexBuffer9_Unlock(vertices));

    data = NULL;
    OK(IDirect3DDevice9_CreateIndexBuffer(device, QuadCount * 6 * sizeof(WORD), D3DUSAGE_DYNAMIC | D3DUSAGE_WRITEONLY,
                                          D3DFMT_INDEX16, D3DPOOL_DEFAULT, &indices, NULL));
    OK(IDirect3DIndexBuffer9_Lock(indices, 0, 0, &data, D3DLOCK_DISCARD));
    CHECK(data);
    for (int i = 0; i < QuadCount * 6; ++i) ((WORD *)data)[i] = (WORD)(i / 6 * 4 + corner[i % 6]);
    OK(IDirect3DIndexBuffer9_Unlock(indices));

    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &vertexShader));
    OK(IDirect3DDevice9_CreatePixelShader(device, pixelCode, &pixelShader));
    OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    OK(IDirect3DDevice9_SetStreamSource(device, 0, vertices, 0, sizeof(Vertex)));
    OK(IDirect3DDevice9_SetIndices(device, indices));
    OK(IDirect3DDevice9_SetVertexShader(device, vertexShader));
    OK(IDirect3DDevice9_SetPixelShader(device, pixelShader));

    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MINFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAGFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MIPFILTER, D3DTEXF_NONE));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_ADDRESSU, D3DTADDRESS_CLAMP));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_ADDRESSV, D3DTADDRESS_CLAMP));
    CHECK(setSrgb(device, FALSE));
    CHECK(setState(device, D3DRS_LIGHTING, FALSE));
    CHECK(setState(device, D3DRS_CULLMODE, D3DCULL_CCW));
    CHECK(setState(device, D3DRS_ZENABLE, D3DZB_TRUE));
    CHECK(setState(device, D3DRS_ZWRITEENABLE, TRUE));
    CHECK(setState(device, D3DRS_ZFUNC, D3DCMP_LESSEQUAL));
    CHECK(setState(device, D3DRS_ALPHABLENDENABLE, FALSE));
    CHECK(setState(device, D3DRS_SRGBWRITEENABLE, FALSE));
    CHECK(setState(device, D3DRS_COLORWRITEENABLE, RgbOnly)); // Does not affect Clear.
    CHECK(setState(device, D3DRS_SCISSORTESTENABLE, FALSE));

    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET | D3DCLEAR_ZBUFFER, 0xff102030, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));

    // Every function below, above and at the reference.
    TEXTURE(solid);
    for (int column = 0; column < Columns; ++column)
        for (int row = 0; row < FunctionRows; ++row) {
            CHECK(setAlphaTest(device, TRUE, (DWORD)column + D3DCMP_NEVER, functionRows[row].ref));
            OK(drawShader(device, (UINT)(row * Columns + column), functionRows[row].color));
        }
    for (int column = 0; column < Columns; ++column) {
        const Step *step = &shaderSteps[column];
        CHECK(setAlphaTest(device, step->enable, step->func, step->ref));
        OK(drawShader(device, (UINT)(FunctionRows * Columns + column), step->color));
    }

    // A discarded pixel keeps color and depth: the middle quad is behind the discarded one.
    CHECK(setAlphaTest(device, TRUE, D3DCMP_GREATER, 0x80));
    OK(drawShader(device, KeptBase, 0xff6060a0));
    OK(drawShader(device, KeptNear, 0x40ff00ff));
    OK(drawShader(device, KeptMiddle, 0xfff0f040));
    // One that passes writes both.
    OK(drawShader(device, PassedNear, 0xc000a0a0));
    OK(drawShader(device, PassedFar, hidden));
    // Both within a single draw.
    TEXTURE(cutout);
    OK(drawShader(device, CutoutNear, white));
    TEXTURE(solid);
    OK(drawShader(device, CutoutFar, 0xff800040));

    // Clear ignores the alpha test, for color and depth. It covers all of the scissor
    // rectangle, then the intersection of that with its own.
    const RECT scissor = {232, 48, 272, 80}, tallScissor = {280, 40, 312, 80};
    const D3DRECT wide = {272, 48, 320, 88};
    CHECK(setAlphaTest(device, TRUE, D3DCMP_NEVER, 0xff));
    CHECK(setState(device, D3DRS_SCISSORTESTENABLE, TRUE));
    OK(IDirect3DDevice9_SetScissorRect(device, &scissor));
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET | D3DCLEAR_ZBUFFER, 0xffa0e0ff, 0.f, 0));
    OK(IDirect3DDevice9_SetScissorRect(device, &tallScissor));
    OK(IDirect3DDevice9_Clear(device, 1, &wide, D3DCLEAR_TARGET | D3DCLEAR_ZBUFFER, 0xffff80a0, 0.f, 0));
    CHECK(setState(device, D3DRS_SCISSORTESTENABLE, FALSE));
    CHECK(setState(device, D3DRS_ALPHATESTENABLE, FALSE));
    OK(drawShader(device, ScissorCover, hidden));
    OK(drawShader(device, RectCover, hidden));

    // The texture stays bound: only the sampler state changes.
    TEXTURE(gray);
    OK(drawShader(device, Srgb0, white));
    CHECK(setSrgb(device, TRUE));
    OK(drawShader(device, Srgb1, white));
    CHECK(setSrgb(device, FALSE));
    OK(drawShader(device, Srgb2, white));
    CHECK(setSrgb(device, TRUE));
    CHECK(setAlphaTest(device, TRUE, D3DCMP_GREATER, 0x60)); // Alpha 0x80 would decode to 0x37.
    OK(drawShader(device, Srgb3, white));
    CHECK(setSrgb(device, FALSE));

    // Fixed function without a texture
    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    TEXTURE(NULL);
    OK(IDirect3DDevice9_SetFVF(device, PlainFvf));
    STAGE(D3DTSS_COLOROP, D3DTOP_SELECTARG1);
    STAGE(D3DTSS_COLORARG1, D3DTA_DIFFUSE);
    STAGE(D3DTSS_ALPHAOP, D3DTOP_SELECTARG1);
    STAGE(D3DTSS_ALPHAARG1, D3DTA_DIFFUSE);
    for (int column = 0; column < Columns; ++column) {
        const Step *step = &plainSteps[column];
        CHECK(setAlphaTest(device, step->enable, step->func, step->ref));
        OK(drawFixed(device, FALSE, cellLeft(column), 128, step->color));
    }

    // Fixed function with one
    TEXTURE(cutout);
    OK(IDirect3DDevice9_SetFVF(device, TexturedFvf));
    STAGE(D3DTSS_COLORARG1, D3DTA_TEXTURE);
    STAGE(D3DTSS_ALPHAARG1, D3DTA_TEXTURE);
    STAGE(D3DTSS_ALPHAARG2, D3DTA_DIFFUSE);
    for (int column = 0; column < Columns; ++column) {
        const Step *step = &texturedSteps[column];
        if (column == Columns - 1) STAGE(D3DTSS_ALPHAOP, D3DTOP_MODULATE);
        CHECK(setAlphaTest(device, step->enable, step->func, step->ref));
        OK(drawFixed(device, TRUE, cellLeft(column), 152, step->color));
    }

    OK(IDirect3DDevice9_EndScene(device));
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    TEXTURE(NULL);
    OK(IDirect3DDevice9_SetStreamSource(device, 0, NULL, 0, 0));
    OK(IDirect3DDevice9_SetIndices(device, NULL));
    DROP(IDirect3DPixelShader9, pixelShader);
    DROP(IDirect3DVertexShader9, vertexShader);
    DROP(IDirect3DVertexDeclaration9, declaration); // SetFVF has unbound it.
    DROP(IDirect3DIndexBuffer9, indices);
    DROP(IDirect3DVertexBuffer9, vertices);
    DROP(IDirect3DTexture9, gray);
    DROP(IDirect3DTexture9, cutout);
    DROP(IDirect3DTexture9, solid);
    DROP(IDirect3DDevice9, device);
    DROP(IDirect3D9, d3d);

done:
    if (pixelShader) IDirect3DPixelShader9_Release(pixelShader);
    if (vertexShader) IDirect3DVertexShader9_Release(vertexShader);
    if (declaration) IDirect3DVertexDeclaration9_Release(declaration);
    if (indices) IDirect3DIndexBuffer9_Release(indices);
    if (vertices) IDirect3DVertexBuffer9_Release(vertices);
    if (gray) IDirect3DTexture9_Release(gray);
    if (cutout) IDirect3DTexture9_Release(cutout);
    if (solid) IDirect3DTexture9_Release(solid);
    if (device) IDirect3DDevice9_Release(device);
    if (d3d) IDirect3D9_Release(d3d);
    return result;
}
