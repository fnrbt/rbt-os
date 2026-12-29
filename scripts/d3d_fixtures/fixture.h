// Shared by the Shader Model 3 fixtures. Each fixture is one file defining
// PipelineTest, which returns 0 or the line of the first check that failed.
// A failure inside this header is reported as 10000 + its line here.
//
// Vertex positions are pixel offsets from the screen center (160,100), y up.
// Vertex c5 scales them to clip space and pixel c7 multiplies the texel.
// Direct3D 9 puts pixel centers at integers, so Rect places every edge at n - .5,
// as far from pixel centers as possible: coverage is exactly width * height.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>

int PipelineTest(HWND hwnd);

#define CHECK(condition) do { if (!(condition)) { result = __LINE__; goto done; } } while (0)
#define OK(call) CHECK(SUCCEEDED(call))

enum { ScaleRegister = 5, TintRegister = 7, MaxQuads = 8 };

typedef struct { float x, y, z, w, u, v; } Vertex;

typedef struct {
    IDirect3D9 *d3d;
    IDirect3DDevice9 *device;
    IDirect3DVertexDeclaration9 *declaration;
    IDirect3DVertexBuffer9 *vertices;
    IDirect3DIndexBuffer9 *indices;
    IDirect3DVertexShader9 *vertexShader;
    IDirect3DPixelShader9 *pixelShader;
} Fixture;

static const DWORD vertexCode[] = {
    0xfffe0300,                                     // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
    0x0200001f, 0x80000005, 0x900f0001,             // dcl_texcoord v1
    0x0200001f, 0x80000000, 0xe00f0000,             // dcl_position o0
    0x0200001f, 0x80000005, 0xe00f0001,             // dcl_texcoord o1
    0x03000005, 0xe00f0000, 0x90e40000, 0xa0e40005, // mul o0, v0, c5
    0x02000001, 0xe00f0001, 0x90e40001,             // mov o1, v1
    0x0000ffff
};
static const DWORD pixelCode[] = {
    0xffff0300,                                     // ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,             // dcl_texcoord v0
    0x0200001f, 0x90000000, 0xa00f0800,             // dcl_2d s0
    0x03000042, 0x800f0000, 0x90e40000, 0xa0e40800, // texld r0, v0, s0
    0x03000005, 0x800f0800, 0x80e40000, 0xa0e40007, // mul oC0, r0, c7
    0x0000ffff
};
static const D3DVERTEXELEMENT9 elements[] = {
    {0, 0, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
    {0, 16, D3DDECLTYPE_FLOAT2, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_TEXCOORD, 0},
    D3DDECL_END()
};

static const float unitScale[4] = {1.f / 160.f, 1.f / 100.f, 1.f, 1.f};
static const float white[4] = {1.f, 1.f, 1.f, 1.f};

// Covers pixels left..left+width-1, top..top+height-1 when drawn with unitScale.
static void Rect(Vertex *out, int left, int top, int width, int height,
                 float u0, float v0, float u1, float v1)
{
    const float x0 = (float)left - 160.5f, x1 = x0 + (float)width;
    const float y0 = 100.5f - (float)top, y1 = y0 - (float)height;
    out[0] = (Vertex){x0, y0, .5f, 1.f, u0, v0};
    out[1] = (Vertex){x1, y0, .5f, 1.f, u1, v0};
    out[2] = (Vertex){x0, y1, .5f, 1.f, u0, v1};
    out[3] = (Vertex){x1, y1, .5f, 1.f, u1, v1};
}

static int Open(Fixture *f, HWND hwnd, const Vertex *source, UINT quads)
{
    static const WORD corner[6] = {0, 1, 2, 2, 1, 3}; // Clockwise on screen.
    // Registers the shaders must not read.
    static const float decoy[4] = {.01f, .01f, .5f, 1.f};
    int result = 0;
    CHECK(quads <= MaxQuads);
    f->d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(f->d3d);
    D3DPRESENT_PARAMETERS pp = {
        .BackBufferWidth = 320, .BackBufferHeight = 200, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = hwnd, .Windowed = TRUE,
        .EnableAutoDepthStencil = TRUE, .AutoDepthStencilFormat = D3DFMT_D16
    };
    OK(IDirect3D9_CreateDevice(f->d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, hwnd,
                               D3DCREATE_SOFTWARE_VERTEXPROCESSING, &pp, &f->device));
    IDirect3DDevice9 *const device = f->device;
    CHECK(device);

    void *data = NULL;
    OK(IDirect3DDevice9_CreateVertexBuffer(device, quads * 4 * sizeof(Vertex),
                                           D3DUSAGE_DYNAMIC | D3DUSAGE_WRITEONLY, 0, D3DPOOL_DEFAULT,
                                           &f->vertices, NULL));
    OK(IDirect3DVertexBuffer9_Lock(f->vertices, 0, 0, &data, D3DLOCK_DISCARD));
    CHECK(data);
    for (UINT i = 0; i < quads * 4; ++i) ((Vertex *)data)[i] = source[i];
    OK(IDirect3DVertexBuffer9_Unlock(f->vertices));

    data = NULL;
    OK(IDirect3DDevice9_CreateIndexBuffer(device, quads * 6 * sizeof(WORD),
                                          D3DUSAGE_DYNAMIC | D3DUSAGE_WRITEONLY, D3DFMT_INDEX16,
                                          D3DPOOL_DEFAULT, &f->indices, NULL));
    OK(IDirect3DIndexBuffer9_Lock(f->indices, 0, 0, &data, D3DLOCK_DISCARD));
    CHECK(data);
    for (UINT i = 0; i < quads * 6; ++i) ((WORD *)data)[i] = (WORD)(i / 6 * 4 + corner[i % 6]);
    OK(IDirect3DIndexBuffer9_Unlock(f->indices));

    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &f->declaration));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &f->vertexShader));
    OK(IDirect3DDevice9_CreatePixelShader(device, pixelCode, &f->pixelShader));
    OK(IDirect3DDevice9_SetVertexDeclaration(device, f->declaration));
    OK(IDirect3DDevice9_SetStreamSource(device, 0, f->vertices, 0, sizeof(Vertex)));
    OK(IDirect3DDevice9_SetIndices(device, f->indices));
    OK(IDirect3DDevice9_SetVertexShader(device, f->vertexShader));
    OK(IDirect3DDevice9_SetPixelShader(device, f->pixelShader));
    OK(IDirect3DDevice9_SetVertexShaderConstantF(device, 0, decoy, 1));
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, decoy, 1));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MINFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAGFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MIPFILTER, D3DTEXF_NONE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_TRUE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZWRITEENABLE, TRUE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZFUNC, D3DCMP_LESSEQUAL));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_CCW));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, FALSE));
done:
    return result ? 10000 + result : 0;
}

static HRESULT Begin(const Fixture *f)
{
    const HRESULT hr = IDirect3DDevice9_Clear(f->device, 0, NULL, D3DCLEAR_TARGET | D3DCLEAR_ZBUFFER,
                                              0xff102030, 1.f, 0);
    return FAILED(hr) ? hr : IDirect3DDevice9_BeginScene(f->device);
}

// Set both constants, read them back, and draw. E_FAIL means a wrong value came back.
static HRESULT Draw(const Fixture *f, UINT quad, const float *scale, const float *tint)
{
    float vs[4] = {0}, ps[4] = {0};
    HRESULT hr;
    if (FAILED(hr = IDirect3DDevice9_SetVertexShaderConstantF(f->device, ScaleRegister, scale, 1)) ||
        FAILED(hr = IDirect3DDevice9_SetPixelShaderConstantF(f->device, TintRegister, tint, 1)) ||
        FAILED(hr = IDirect3DDevice9_GetVertexShaderConstantF(f->device, ScaleRegister, vs, 1)) ||
        FAILED(hr = IDirect3DDevice9_GetPixelShaderConstantF(f->device, TintRegister, ps, 1))) return hr;
    for (int i = 0; i < 4; ++i)
        if (vs[i] != scale[i] || ps[i] != tint[i]) return E_FAIL;
    return IDirect3DDevice9_DrawIndexedPrimitive(f->device, D3DPT_TRIANGLELIST, 0, quad * 4, 4, quad * 6, 2);
}

// Zero the constants first: draws already issued must keep the values they had.
static HRESULT End(const Fixture *f)
{
    static const float zero[4] = {0};
    HRESULT hr;
    if (FAILED(hr = IDirect3DDevice9_SetVertexShaderConstantF(f->device, ScaleRegister, zero, 1)) ||
        FAILED(hr = IDirect3DDevice9_SetPixelShaderConstantF(f->device, TintRegister, zero, 1)) ||
        FAILED(hr = IDirect3DDevice9_EndScene(f->device))) return hr;
    return IDirect3DDevice9_Present(f->device, NULL, NULL, NULL, NULL);
}

static void Close(Fixture *f)
{
    if (f->pixelShader) IDirect3DPixelShader9_Release(f->pixelShader);
    if (f->vertexShader) IDirect3DVertexShader9_Release(f->vertexShader);
    if (f->declaration) IDirect3DVertexDeclaration9_Release(f->declaration);
    if (f->indices) IDirect3DIndexBuffer9_Release(f->indices);
    if (f->vertices) IDirect3DVertexBuffer9_Release(f->vertices);
    if (f->device) IDirect3DDevice9_Release(f->device);
    if (f->d3d) IDirect3D9_Release(f->d3d);
}
