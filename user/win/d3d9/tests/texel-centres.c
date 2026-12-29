// Nearest-texel tie diagnostic, written against the SDK's Direct3D 9 headers.
//
// PipelineTest returns 0, or the line of the first check that failed. It presents one
// 320x200 X8R8G8B8 frame per entry of variants[], in order. Each frame draws the near
// quad of pipeline.c, with its shaders, texture and tint, over a 0x102030 clear.
//
// Every variant covers exactly pixels x 80..239, y 50..149. Direct3D 9 samples pixel
// (x,y) at the point (x,y), so column 160 has u = .5 and row 100 has v = .5: both lie
// exactly on the edge between two texel colors, and rounding picks one. Only a variant's
// effect on that column and row is in question; all other pixels are determined.
//   - v +/- 1e-5 moves row 100 off the tie, but by only 4e-5 of a texel.
//   - The half-pixel offset moves both the column and the row half a pixel off it.
//
//   capture.sh tests/texel-centres.c OUTDIR            our engine
//   reference.sh custom OUTDIR tests/texel-centres.c   stock WineD3D
// in scripts/d3d_diff and scripts/d3d_apps. Both supply the window and entry point.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>

int PipelineTest(HWND hwnd);

enum { Width = 320, Height = 200 };

typedef struct { float x, y, z, w, u, v; } Vertex;

// The code, declaration, corners, scale and tint are those of pipeline.c.
static const DWORD vertexCode[] = {
    0xfffe0300,                                     // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
    0x0200001f, 0x80000005, 0x900f0001,             // dcl_texcoord v1
    0x0200001f, 0x80000000, 0xe00f0000,             // dcl_position o0
    0x0200001f, 0x80000005, 0xe00f0001,             // dcl_texcoord o1
    0x03000005, 0xe00f0000, 0x90e40000, 0xa0e40000, // mul o0, v0, c0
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
static const Vertex corners[4] = {
    {-1.f, 1.f, .5f, 1.f, 0.f, 0.f}, {1.f, 1.f, .5f, 1.f, 1.f, 0.f},
    {-1.f, -1.f, .5f, 1.f, 0.f, 1.f}, {1.f, -1.f, .5f, 1.f, 1.f, 1.f}
};
static const float scale[4] = {.5f, .5f, .5f, 1.f};
static const float tint[4] = {1.f, .6f, .8f, 1.f};

typedef struct {
    WORD index[6];
    D3DCULL cull;
    float pixels; // Added to screen x and y.
    float dv;
    BOOL flipV;
} Variant;

// Corners are 0 top left, 1 top right, 2 bottom left, 3 bottom right.
static const Variant variants[] = {
    {{0, 1, 2, 2, 1, 3}, D3DCULL_CCW, 0.f, 0.f, FALSE},    // baseline
    {{0, 2, 1, 2, 3, 1}, D3DCULL_NONE, 0.f, 0.f, FALSE},   // counterclockwise
    {{0, 1, 3, 0, 3, 2}, D3DCULL_CCW, 0.f, 0.f, FALSE},    // the other diagonal
    {{1, 2, 0, 1, 3, 2}, D3DCULL_CCW, 0.f, 0.f, FALSE},    // same triangles, next vertex first
    {{0, 1, 2, 2, 1, 3}, D3DCULL_CCW, 0.f, 1e-5f, FALSE},  // v + 1e-5
    {{0, 1, 2, 2, 1, 3}, D3DCULL_CCW, 0.f, -1e-5f, FALSE}, // v - 1e-5
    {{0, 1, 2, 2, 1, 3}, D3DCULL_CCW, -.5f, 0.f, FALSE},   // half a pixel left and up
    {{0, 1, 2, 2, 1, 3}, D3DCULL_CCW, 0.f, 0.f, TRUE},     // v upside down
};
enum { Variants = sizeof variants / sizeof *variants };

static Vertex place(const Variant *variant, int corner)
{
    Vertex vertex = corners[corner];
    // A pixel is 2/size in clip space, y up; the shader then multiplies by scale.
    vertex.x += variant->pixels * 2.f / Width / scale[0];
    vertex.y -= variant->pixels * 2.f / Height / scale[1];
    if (variant->flipV) vertex.v = 1.f - vertex.v;
    vertex.v += variant->dv;
    return vertex;
}

#define CHECK(condition) do { if (!(condition)) { result = __LINE__; goto done; } } while (0)
#define OK(call) CHECK(SUCCEEDED(call))
// Release an object that nothing else holds.
#define DROP(type, object) \
    do { type *held = (object); (object) = NULL; CHECK(type##_Release(held) == 0); } while (0)

int PipelineTest(HWND hwnd)
{
    int result = 0;
    IDirect3D9 *d3d = NULL;
    IDirect3DDevice9 *device = NULL;
    IDirect3DTexture9 *texture = NULL;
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

    // Red, green, blue and white quadrants of 2x2 texels.
    OK(IDirect3DDevice9_CreateTexture(device, 4, 4, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, &texture, NULL));
    D3DLOCKED_RECT locked = {0};
    OK(IDirect3DTexture9_LockRect(texture, 0, &locked, NULL, 0));
    CHECK(locked.pBits && locked.Pitch >= 16);
    for (int y = 0; y < 4; ++y) {
        DWORD *row = (DWORD *)((BYTE *)locked.pBits + y * locked.Pitch);
        for (int x = 0; x < 4; ++x)
            row[x] = y < 2 ? (x < 2 ? 0xffff0000 : 0xff00ff00) : (x < 2 ? 0xff0000ff : 0xffffffff);
    }
    OK(IDirect3DTexture9_UnlockRect(texture, 0));

    // Variant i has vertices 4i..4i+3 and indices 6i..6i+5.
    void *data = NULL;
    OK(IDirect3DDevice9_CreateVertexBuffer(device, Variants * 4 * sizeof(Vertex),
                                           D3DUSAGE_DYNAMIC | D3DUSAGE_WRITEONLY, 0, D3DPOOL_DEFAULT,
                                           &vertices, NULL));
    OK(IDirect3DVertexBuffer9_Lock(vertices, 0, 0, &data, D3DLOCK_DISCARD));
    CHECK(data);
    for (int i = 0; i < Variants * 4; ++i) ((Vertex *)data)[i] = place(&variants[i / 4], i % 4);
    OK(IDirect3DVertexBuffer9_Unlock(vertices));

    data = NULL;
    OK(IDirect3DDevice9_CreateIndexBuffer(device, Variants * 6 * sizeof(WORD),
                                          D3DUSAGE_DYNAMIC | D3DUSAGE_WRITEONLY, D3DFMT_INDEX16,
                                          D3DPOOL_DEFAULT, &indices, NULL));
    OK(IDirect3DIndexBuffer9_Lock(indices, 0, 0, &data, D3DLOCK_DISCARD));
    CHECK(data);
    for (int i = 0; i < Variants * 6; ++i) ((WORD *)data)[i] = (WORD)(i / 6 * 4 + variants[i / 6].index[i % 6]);
    OK(IDirect3DIndexBuffer9_Unlock(indices));

    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &vertexShader));
    OK(IDirect3DDevice9_CreatePixelShader(device, pixelCode, &pixelShader));

    OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    OK(IDirect3DDevice9_SetStreamSource(device, 0, vertices, 0, sizeof(Vertex)));
    OK(IDirect3DDevice9_SetIndices(device, indices));
    OK(IDirect3DDevice9_SetVertexShader(device, vertexShader));
    OK(IDirect3DDevice9_SetPixelShader(device, pixelShader));
    OK(IDirect3DDevice9_SetVertexShaderConstantF(device, 0, scale, 1));
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, tint, 1));
    OK(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)texture));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MINFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAGFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MIPFILTER, D3DTEXF_NONE));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_ADDRESSU, D3DTADDRESS_CLAMP));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_ADDRESSV, D3DTADDRESS_CLAMP));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZWRITEENABLE, FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_SCISSORTESTENABLE, FALSE));

    for (UINT i = 0; i < Variants; ++i) {
        OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, variants[i].cull));
        OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, 0xff102030, 1.f, 0));
        OK(IDirect3DDevice9_BeginScene(device));
        OK(IDirect3DDevice9_DrawIndexedPrimitive(device, D3DPT_TRIANGLELIST, 0, i * 4, 4, i * 6, 2));
        OK(IDirect3DDevice9_EndScene(device));
        OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));
    }

    OK(IDirect3DDevice9_SetTexture(device, 0, NULL));
    OK(IDirect3DDevice9_SetStreamSource(device, 0, NULL, 0, 0));
    OK(IDirect3DDevice9_SetIndices(device, NULL));
    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    DROP(IDirect3DPixelShader9, pixelShader);
    DROP(IDirect3DVertexShader9, vertexShader);
    DROP(IDirect3DIndexBuffer9, indices);
    DROP(IDirect3DVertexBuffer9, vertices);
    DROP(IDirect3DTexture9, texture);
    // Still bound to the device, so its count is not checked.
    IDirect3DVertexDeclaration9_Release(declaration);
    declaration = NULL;
    DROP(IDirect3DDevice9, device);
    DROP(IDirect3D9, d3d);

done:
    if (pixelShader) IDirect3DPixelShader9_Release(pixelShader);
    if (vertexShader) IDirect3DVertexShader9_Release(vertexShader);
    if (declaration) IDirect3DVertexDeclaration9_Release(declaration);
    if (indices) IDirect3DIndexBuffer9_Release(indices);
    if (vertices) IDirect3DVertexBuffer9_Release(vertices);
    if (texture) IDirect3DTexture9_Release(texture);
    if (device) IDirect3DDevice9_Release(device);
    if (d3d) IDirect3D9_Release(d3d);
    return result;
}
