// Draw with shaders that D3DXCompileShader of our d3dx9_34 compiled, on a real Direct3D 9 device, and check
// the pixel. The color depends on a macro and on a constant that is set by name through ID3DXConstantTable.
//
// compile-wine.sh builds and runs this with D3DX_TEXTURES=1. It links the d3dx9_34.lib of build.sh, and has
// Wine load only the native d3dx9_34 and its builtin d3d9. compile.c checks bytecode and reflection.
//
// Exits with 0 if all is as expected, or 1 if not.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d9.h>
#include <d3dx9.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

enum { Side = 16 };
#define EXPECTED 0x80402010u
#define CLEAR 0xc8fa05f0u // far from EXPECTED in every channel

#define TRY(call) \
    do { \
        const HRESULT result = (call); \
        if (FAILED(result)) { \
            printf("line %d: %s: %08lx\n", __LINE__, #call, (unsigned long)result); \
            goto done; \
        } \
    } while (0)
#define REQUIRE(condition) \
    do { \
        if (!(condition)) { \
            printf("line %d: not true: %s\n", __LINE__, #condition); \
            goto done; \
        } \
    } while (0)
#define RELEASE(object) do { if (object) (object)->lpVtbl->Release(object); } while (0)

static const char vertexSource[] = "float4 main(float4 position : POSITION0) : POSITION0 { return position; }\n";
static const char pixelSource[] = "uniform float4 Tint;\nfloat4 main() : COLOR0 { return Tint * SCALE; }\n";

static HRESULT compile(const char *source, const char *profile, ID3DXBuffer **code, ID3DXConstantTable **table)
{
    static const D3DXMACRO defines[] = {{"SCALE", "0.25"}, {NULL, NULL}};
    ID3DXBuffer *messages = NULL;
    const HRESULT result = D3DXCompileShader(source, (UINT)strlen(source), defines, NULL, "main", profile, 0, code,
                                             &messages, table);
    if (messages) printf("%s: %.*s\n", profile, (int)messages->lpVtbl->GetBufferSize(messages),
                         (const char *)messages->lpVtbl->GetBufferPointer(messages));
    RELEASE(messages);
    return SUCCEEDED(result) && (!*code || (table && !*table)) ? E_UNEXPECTED : result;
}

int main(void)
{
    static const D3DXVECTOR4 tint = {0x40 / 255.0f / 0.25f, 0x20 / 255.0f / 0.25f, 0x10 / 255.0f / 0.25f,
                                     0x80 / 255.0f / 0.25f};
    static const D3DVERTEXELEMENT9 elements[] = {
        {0, 0, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0}, D3DDECL_END()
    };
    static const float triangle[3][4] = {{-1, 1, 0.5f, 1}, {3, 1, 0.5f, 1}, {-1, -3, 0.5f, 1}}; // covers the target
    IDirect3D9 *d3d = NULL;
    IDirect3DDevice9 *device = NULL;
    IDirect3DSurface9 *target = NULL, *copy = NULL;
    IDirect3DVertexDeclaration9 *declaration = NULL;
    IDirect3DVertexShader9 *vertexShader = NULL;
    IDirect3DPixelShader9 *pixelShader = NULL;
    ID3DXBuffer *vertexCode = NULL, *pixelCode = NULL;
    ID3DXConstantTable *table = NULL;
    D3DPRESENT_PARAMETERS parameters = {.BackBufferWidth = Side, .BackBufferHeight = Side, .Windowed = TRUE,
                                        .SwapEffect = D3DSWAPEFFECT_DISCARD};
    D3DLOCKED_RECT lock;
    D3DXHANDLE handle;
    DWORD pixel;
    int status = 1;

    HWND window = CreateWindowA("STATIC", "", WS_OVERLAPPEDWINDOW, 0, 0, 64, 64, NULL, NULL, NULL, NULL); // hidden
    REQUIRE(window);
    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    REQUIRE(d3d);
    TRY(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, window,
                                D3DCREATE_SOFTWARE_VERTEXPROCESSING | D3DCREATE_FPU_PRESERVE, &parameters, &device));

    TRY(compile(vertexSource, "vs_3_0", &vertexCode, NULL));
    TRY(compile(pixelSource, "ps_3_0", &pixelCode, &table));
    TRY(IDirect3DDevice9_CreateVertexShader(device, vertexCode->lpVtbl->GetBufferPointer(vertexCode), &vertexShader));
    TRY(IDirect3DDevice9_CreatePixelShader(device, pixelCode->lpVtbl->GetBufferPointer(pixelCode), &pixelShader));
    TRY(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    TRY(IDirect3DDevice9_CreateRenderTarget(device, Side, Side, D3DFMT_A8R8G8B8, D3DMULTISAMPLE_NONE, 0, FALSE, &target,
                                            NULL));
    TRY(IDirect3DDevice9_CreateOffscreenPlainSurface(device, Side, Side, D3DFMT_A8R8G8B8, D3DPOOL_SYSTEMMEM, &copy,
                                                     NULL));

    TRY(IDirect3DDevice9_SetRenderTarget(device, 0, target));
    TRY(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    TRY(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_NONE));
    TRY(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    TRY(IDirect3DDevice9_SetVertexShader(device, vertexShader));
    TRY(IDirect3DDevice9_SetPixelShader(device, pixelShader));
    handle = table->lpVtbl->GetConstantByName(table, NULL, "Tint");
    REQUIRE(handle);
    TRY(table->lpVtbl->SetVector(table, device, handle, &tint));

    TRY(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, CLEAR, 1.0f, 0));
    TRY(IDirect3DDevice9_BeginScene(device));
    TRY(IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLELIST, 1, triangle, sizeof *triangle));
    TRY(IDirect3DDevice9_EndScene(device));
    TRY(IDirect3DDevice9_GetRenderTargetData(device, target, copy));
    TRY(IDirect3DSurface9_LockRect(copy, &lock, NULL, D3DLOCK_READONLY));
    memcpy(&pixel, (const BYTE *)lock.pBits + Side / 2 * lock.Pitch + Side / 2 * sizeof pixel, sizeof pixel);
    TRY(IDirect3DSurface9_UnlockRect(copy));

    status = 0;
    for (int shift = 0; shift < 32; shift += 8)
        if (abs((int)(pixel >> shift & 255) - (int)(EXPECTED >> shift & 255)) > 1) status = 1;
    printf("compiled shaders: center pixel %08lx, expected %08x +/-1 per channel%s\n", (unsigned long)pixel, EXPECTED,
           pixel == CLEAR ? ", nothing was drawn" : "");

done:
    RELEASE(table);
    RELEASE(pixelCode);
    RELEASE(vertexCode);
    RELEASE(copy);
    RELEASE(target);
    RELEASE(declaration);
    RELEASE(pixelShader);
    RELEASE(vertexShader);
    RELEASE(device);
    RELEASE(d3d);
    if (window) DestroyWindow(window);
    return status;
}
