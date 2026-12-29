// Integer and boolean shader constants in REP, LOOP and IF: a Shader Model 3 consumer
// written against the SDK's Direct3D 9 headers.
//
// PipelineTest returns 0, or the line of the first check that failed. It presents two
// 320x200 X8R8G8B8 frames and does not read pixels back: replay.fsx has their colors.
//
// Cell n is 64x49 pixels at x = 8 + 80 * (n % 4), y = 8 + 64 * (n / 4). Its levels are
//   red    the sum of 1 << aL over the vertex shader's LOOP i3
//   green  64 or 32 for the vertex shader's b5, + 16 for the pixel shader's b5,
//          + 1 for each iteration of the pixel shader's LOOP i4
//   blue   31 from registers that the shaders define themselves,
//          + 32 for each iteration of the pixel shader's REP i3
// so each register has its own bits. Nothing may appear in cell 11.
//
// By default this also checks that RBT rejects malformed shader tokens, and draws whose loop
// constants are invalid. Other implementations may accept those, so reference.sh defines
// SHADER_CONSTANTS_VALID_ONLY to leave out just these checks. Everything else, including
// every valid state and draw, is the same in both builds.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>

int PipelineTest(HWND hwnd);

// A constant, not #if around the checks, so that both builds compile them.
#ifdef SHADER_CONSTANTS_VALID_ONLY
enum { CheckRejections = 0 };
#else
enum { CheckRejections = 1 };
#endif

enum { Width = 320, Height = 200, CellWidth = 64, CellHeight = 49, RejectedCell = 11 };

static const DWORD vertexCode[] = {
    0xfffe0300,                                                 // vs_3_0
    0x05000030, 0xf00f0001, 2, 0, 0, 0,                         // defi i1, 2, 0, 0, 0
    0x0200002f, 0xe00f0801, 1,                                  // defb b1, true
    0x0200001f, 0x80000000, 0x900f0000,                         // dcl_position v0
    0x0200001f, 0x80000000, 0xe00f0000,                         // dcl_position o0
    0x0200001f, 0x80000005, 0xe00f0001,                         // dcl_texcoord o1
    0x04000004, 0xe00f0000, 0x90e40000, 0xa0e40000, 0xa0e40001, // mad o0, v0, c0, c1
    0x02000001, 0x800f0000, 0xa0e40002,                         // mov r0, c2
    0x0200001b, 0xf0e40800, 0xf0e40003,                         // loop aL, i3
    0x04000002, 0x800f0000, 0x80e40000, 0xa0e42008, 0xf0e40800, // add r0, r0, c[aL + 8]
    0x0000001d,                                                 // endloop
    0x01000026, 0xf0e40001,                                     // rep i1
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40003,             // add r0, r0, c3
    0x00000027,                                                 // endrep
    0x01000028, 0xede40805,                                     // if !b5
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40005,             // add r0, r0, c5
    0x0000002a,                                                 // else
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40004,             // add r0, r0, c4
    0x0000002b,                                                 // endif
    0x01000028, 0xe0e40801,                                     // if b1
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40006,             // add r0, r0, c6
    0x0000002b,                                                 // endif
    0x02000001, 0xe00f0001, 0x80e40000,                         // mov o1, r0
    0x0000ffff
};
static const DWORD pixelCode[] = {
    0xffff0300,                                     // ps_3_0
    0x0002fffe, 0x74736574, 0x05000030,             // A comment
    0x05000030, 0xf00f0002, 3, 0, 0, 0,             // defi i2, 3, 0, 0, 0
    0x0200002f, 0xe00f0802, 1,                      // defb b2, true
    0x0200001f, 0x80000005, 0x900f0000,             // dcl_texcoord v0
    0x02000001, 0x800f0000, 0x90e40000,             // mov r0, v0
    0x01000026, 0xf0e40003,                         // rep i3
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40000, // add r0, r0, c0
    0x00000027,                                     // endrep
    0x0200001b, 0xf0e40800, 0xf0e40004,             // loop aL, i4
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40001, // add r0, r0, c1
    0x0000001d,                                     // endloop
    0x01000026, 0xf0e40002,                         // rep i2
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40002, // add r0, r0, c2
    0x00000027,                                     // endrep
    0x01000028, 0xe0e40805,                         // if b5
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40003, // add r0, r0, c3
    0x0000002b,                                     // endif
    0x01000028, 0xe0e40802,                         // if b2
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40004, // add r0, r0, c4
    0x0000002b,                                     // endif
    0x02000001, 0x800f0800, 0x80e40000,             // mov oC0, r0
    0x0000ffff
};
// Defines the i3 that the other pixel shader takes from the application. Blue is 20 + 32.
static const DWORD localCode[] = {
    0xffff0300,                                     // ps_3_0
    0x05000030, 0xf00f0003, 1, 0, 0, 0,             // defi i3, 1, 0, 0, 0
    0x0200001f, 0x80000005, 0x900f0000,             // dcl_texcoord v0
    0x02000001, 0x800f0000, 0x90e40000,             // mov r0, v0
    0x01000026, 0xf0e40003,                         // rep i3
    0x03000002, 0x800f0000, 0x80e40000, 0xa0e40000, // add r0, r0, c0
    0x00000027,                                     // endrep
    0x02000001, 0x800f0800, 0x80e40000,             // mov oC0, r0
    0x0000ffff
};

// Not shaders. The zero that ends a REP or IF row is a NOP.
static const DWORD badTokens[][4] = {
    {0x01000026, 0xf0000003, 0x00000027},             // A swizzle on the count
    {0x01000026, 0xf0e40010, 0x00000027},             // Registers that do not exist
    {0x01000028, 0xe0e40810, 0x0000002b},
    {0x01000028, 0xe1e40805, 0x0000002b},             // Modifiers: only NOT, and only on a boolean
    {0x01000028, 0xece40805, 0x0000002b},
    {0x01000028, 0xeee40805, 0x0000002b},
    {0x0200001b, 0xf1e40800, 0xf0e40003, 0x0000001d},
    {0x0200001b, 0xfde40800, 0xf0e40003, 0x0000001d},
    {0x01000026, 0xf0e44003, 0x00000027},             // Reserved bits 14 and 15
    {0x01000026, 0xf0e48003, 0x00000027},
    {0x01000028, 0xe0e44805, 0x0000002b},
    {0x01000028, 0xe0e48805, 0x0000002b},
    {0x0200001b, 0xf0e44800, 0xf0e40003, 0x0000001d},
    {0x0200001b, 0xf0e48800, 0xf0e40003, 0x0000001d}
};

static const D3DVERTEXELEMENT9 elements[] = {
    {0, 0, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
    D3DDECL_END()
};
// A strip that is clockwise on screen
static const float corners[4][4] = {
    {-1.f, 1.f, .5f, 1.f}, {1.f, 1.f, .5f, 1.f}, {-1.f, -1.f, .5f, 1.f}, {1.f, -1.f, .5f, 1.f}
};

#define LEVEL(n) ((n) / 255.f)
// From c2
static const float vertexFloats[14][4] = {
    {0.f, 0.f, 0.f, 1.f}, {0.f, 0.f, LEVEL(8), 0.f}, {0.f, LEVEL(64), 0.f, 0.f}, {0.f, LEVEL(32), 0.f, 0.f},
    {0.f, 0.f, LEVEL(4), 0.f}, {0.f, 0.f, 0.f, 0.f},
    {LEVEL(1), 0.f, 0.f, 0.f}, {LEVEL(2), 0.f, 0.f, 0.f}, {LEVEL(4), 0.f, 0.f, 0.f}, {LEVEL(8), 0.f, 0.f, 0.f},
    {LEVEL(16), 0.f, 0.f, 0.f}, {LEVEL(32), 0.f, 0.f, 0.f}, {LEVEL(64), 0.f, 0.f, 0.f}, {LEVEL(128), 0.f, 0.f, 0.f}
};
static const float pixelFloats[5][4] = {
    {0.f, 0.f, LEVEL(32), 0.f}, {0.f, LEVEL(1), 0.f, 0.f}, {0.f, 0.f, LEVEL(1), 0.f}, {0.f, LEVEL(16), 0.f, 0.f},
    {0.f, 0.f, LEVEL(8), 0.f}
};

// A LOOP reads three of these, a REP only the first.
static const int badLoops[][4] = {
    {256, 0, 0, 0}, {-1, 0, 0, 0}, {1, 256, 0, 0}, {1, -1, 0, 0}, {1, 0, 128, 0}, {1, 0, -129, 0}
};
static const int badCounts[][4] = {{256, 0, 0, 0}, {-1, 0, 0, 0}};

#define COUNT(array) (sizeof(array) / sizeof *(array))
#define TRY(call) do { const HRESULT status = (call); if (FAILED(status)) return status; } while (0)
#define CHECK(condition) do { if (!(condition)) { result = __LINE__; goto done; } } while (0)
#define OK(call) CHECK(SUCCEEDED(call))
// Release an object that nothing else holds.
#define DROP(type, object) \
    do { type *held = (object); (object) = NULL; CHECK(type##_Release(held) == 0); } while (0)
#define FREE(type, object) do { if (object) type##_Release(object); } while (0)
#define VERTEX_I(n, ...) OK(IDirect3DDevice9_SetVertexShaderConstantI(device, n, ((const int[4]){__VA_ARGS__}), 1))
#define PIXEL_I(n, ...) OK(IDirect3DDevice9_SetPixelShaderConstantI(device, n, ((const int[4]){__VA_ARGS__}), 1))
#define VERTEX_B(n, value) OK(IDirect3DDevice9_SetVertexShaderConstantB(device, n, &(const BOOL){value}, 1))
#define PIXEL_B(n, value) OK(IDirect3DDevice9_SetPixelShaderConstantB(device, n, &(const BOOL){value}, 1))

static D3DPRESENT_PARAMETERS parameters(HWND hwnd)
{
    return (D3DPRESENT_PARAMETERS){
        .BackBufferWidth = Width, .BackBufferHeight = Height, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = hwnd, .Windowed = TRUE
    };
}

static HRESULT bindPipeline(IDirect3DDevice9 *device, IDirect3DVertexDeclaration9 *declaration,
                            IDirect3DVertexShader9 *vertexShader, IDirect3DPixelShader9 *pixelShader)
{
    TRY(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    TRY(IDirect3DDevice9_SetVertexShader(device, vertexShader));
    TRY(IDirect3DDevice9_SetPixelShader(device, pixelShader));
    TRY(IDirect3DDevice9_SetVertexShaderConstantF(device, 2, vertexFloats[0], COUNT(vertexFloats)));
    return IDirect3DDevice9_SetPixelShaderConstantF(device, 0, pixelFloats[0], COUNT(pixelFloats));
}

// Direct3D 9 pixel centers are at integers, so a cell's edges are at n - .5. As its height is
// odd, no center lies on the diagonal that its triangles share.
static HRESULT draw(IDirect3DDevice9 *device, int cell)
{
    const float left = (float)(8 + 80 * (cell % 4)) - .5f, top = (float)(8 + 64 * (cell / 4)) - .5f;
    const float constants[2][4] = {
        {(float)CellWidth / Width, (float)CellHeight / Height, 1.f, 1.f},
        {(2.f * left + CellWidth) / Width - 1.f, 1.f - (2.f * top + CellHeight) / Height, 0.f, 0.f}
    };
    TRY(IDirect3DDevice9_SetVertexShaderConstantF(device, 0, constants[0], 2));
    return IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2, corners, sizeof corners[0]);
}

static BOOL sameCode(const DWORD *actual, UINT size, const DWORD *expected, UINT expectedSize)
{
    if (size != expectedSize) return FALSE;
    for (UINT i = 0; i < size / sizeof *actual; ++i)
        if (actual[i] != expected[i]) return FALSE;
    return actual[size / sizeof *actual] == 0xa5a5a5a5; // Nothing is written after the code.
}

// GetFunction returns `code` exactly, whatever has been drawn.
static BOOL vertexCodeIs(IDirect3DVertexShader9 *shader, const DWORD *code, UINT expected)
{
    DWORD copy[128];
    UINT size = 0;
    for (UINT i = 0; i < COUNT(copy); ++i) copy[i] = 0xa5a5a5a5;
    if (FAILED(IDirect3DVertexShader9_GetFunction(shader, NULL, &size)) || size != expected) return FALSE;
    size = expected - 4;
    if (SUCCEEDED(IDirect3DVertexShader9_GetFunction(shader, copy, &size)) || copy[0] != 0xa5a5a5a5) return FALSE;
    size = expected;
    return SUCCEEDED(IDirect3DVertexShader9_GetFunction(shader, copy, &size)) && sameCode(copy, size, code, expected);
}

static BOOL pixelCodeIs(IDirect3DPixelShader9 *shader, const DWORD *code, UINT expected)
{
    DWORD copy[128];
    UINT size = 0;
    for (UINT i = 0; i < COUNT(copy); ++i) copy[i] = 0xa5a5a5a5;
    if (FAILED(IDirect3DPixelShader9_GetFunction(shader, NULL, &size)) || size != expected) return FALSE;
    size = expected - 4;
    if (SUCCEEDED(IDirect3DPixelShader9_GetFunction(shader, copy, &size)) || copy[0] != 0xa5a5a5a5) return FALSE;
    size = expected;
    return SUCCEEDED(IDirect3DPixelShader9_GetFunction(shader, copy, &size)) && sameCode(copy, size, code, expected);
}
_Static_assert(COUNT(vertexCode) < 128 && COUNT(pixelCode) < 128 && COUNT(localCode) < 128, "copy");

int PipelineTest(HWND hwnd)
{
    int result = 0;
    int integers[4] = {0};
    BOOL boolean = TRUE;
    D3DPRESENT_PARAMETERS pp;
    IDirect3D9 *d3d = NULL;
    IDirect3DDevice9 *device = NULL;
    IDirect3DVertexDeclaration9 *declaration = NULL;
    IDirect3DVertexShader9 *vertexShader = NULL, *vertexCopy = NULL;
    IDirect3DPixelShader9 *pixelShader = NULL, *localShader = NULL, *badShader = NULL;

    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    pp = parameters(hwnd);
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, hwnd,
                               D3DCREATE_HARDWARE_VERTEXPROCESSING, &pp, &device));
    CHECK(device);
    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    // Neighbors in the engine's memory, so that a draw with one would show if it damaged another.
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &vertexShader));
    OK(IDirect3DDevice9_CreatePixelShader(device, pixelCode, &pixelShader));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &vertexCopy));
    OK(IDirect3DDevice9_CreatePixelShader(device, localCode, &localShader));
    CHECK(vertexCodeIs(vertexShader, vertexCode, sizeof vertexCode));
    CHECK(pixelCodeIs(pixelShader, pixelCode, sizeof pixelCode));
    if (CheckRejections) for (UINT i = 0; i < COUNT(badTokens); ++i) {
        const DWORD code[] = {
            0xffff0300, badTokens[i][0], badTokens[i][1], badTokens[i][2], badTokens[i][3], 0x0000ffff
        };
        CHECK(IDirect3DDevice9_CreatePixelShader(device, code, &badShader) == D3DERR_INVALIDCALL && !badShader);
    }

    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, 0xff102030, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));
    OK(bindPipeline(device, declaration, vertexShader, pixelShader));

    // Constants start as zero: no iterations, and false.
    OK(draw(device, 0));

    // From here on, values that must lose to the shaders' own i1, b1, i2 and b2. They would
    // not even be valid for a loop.
    VERTEX_I(1, -5, 0, 0, 0);
    PIXEL_I(2, 1000, 0, 0, 0);
    // Each stage has registers of its own, so these belong to neither shader.
    PIXEL_I(1, 7, 0, 0, 0);
    VERTEX_I(2, 7, 0, 0, 0);

    // Change one register before each draw. What is not set keeps its value.
    VERTEX_I(3, 3, 1, 2, 77); // aL = 1, 3, 5
    OK(draw(device, 1));
    VERTEX_I(3, 3, 6, -2, 0); // aL = 6, 4, 2
    OK(draw(device, 2));
    VERTEX_B(5, 2); // Any value but zero is true.
    OK(draw(device, 3));
    PIXEL_B(5, (BOOL)0x80000000);
    OK(draw(device, 4));
    PIXEL_I(3, 2, -1000, 0x7fffffff, 99); // A REP ignores the rest.
    OK(draw(device, 5));
    PIXEL_I(4, 5, 255, -128, 1000); // The limits of a LOOP
    OK(draw(device, 6));
    VERTEX_I(3, 0, 0, 0, 0);
    VERTEX_B(5, FALSE);
    OK(draw(device, 7));

    // What a loop cannot run is stored, but fails the draw. The valid values set in between
    // are also what cell 8 draws with, so both builds set them.
    if (CheckRejections) for (UINT i = 0; i < COUNT(badLoops); ++i) {
        OK(IDirect3DDevice9_SetVertexShaderConstantI(device, 3, badLoops[i], 1));
        OK(IDirect3DDevice9_GetVertexShaderConstantI(device, 3, integers, 1));
        for (UINT j = 0; j < 4; ++j) CHECK(integers[j] == badLoops[i][j]);
        CHECK(draw(device, RejectedCell) == D3DERR_INVALIDCALL);
    }
    VERTEX_I(3, 8, 7, -1, 0); // aL = 7 .. 0
    if (CheckRejections) for (UINT i = 0; i < COUNT(badLoops); ++i) {
        OK(IDirect3DDevice9_SetPixelShaderConstantI(device, 4, badLoops[i], 1));
        CHECK(draw(device, RejectedCell) == D3DERR_INVALIDCALL);
    }
    PIXEL_I(4, 5, 0, 0, 0);
    if (CheckRejections) for (UINT i = 0; i < COUNT(badCounts); ++i) {
        OK(IDirect3DDevice9_SetPixelShaderConstantI(device, 3, badCounts[i], 1));
        CHECK(draw(device, RejectedCell) == D3DERR_INVALIDCALL);
    }

    // Valid values work again.
    PIXEL_I(3, 7, 0, 0, 0);
    VERTEX_B(5, TRUE);
    OK(draw(device, 8));
    // Other shaders see the same registers, except those they define.
    OK(IDirect3DDevice9_SetVertexShader(device, vertexCopy));
    OK(IDirect3DDevice9_SetPixelShader(device, localShader));
    OK(draw(device, 9));
    OK(IDirect3DDevice9_EndScene(device));
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    CHECK(vertexCodeIs(vertexShader, vertexCode, sizeof vertexCode));
    CHECK(vertexCodeIs(vertexCopy, vertexCode, sizeof vertexCode));
    CHECK(pixelCodeIs(pixelShader, pixelCode, sizeof pixelCode));
    CHECK(pixelCodeIs(localShader, localCode, sizeof localCode));

    // Reset sets every constant to zero. The shaders survive it.
    pp = parameters(hwnd);
    OK(IDirect3DDevice9_Reset(device, &pp));
    OK(IDirect3DDevice9_GetVertexShaderConstantI(device, 3, integers, 1));
    for (UINT i = 0; i < 4; ++i) CHECK(integers[i] == 0);
    OK(IDirect3DDevice9_GetVertexShaderConstantB(device, 5, &boolean, 1));
    CHECK(!boolean);
    boolean = TRUE;
    OK(IDirect3DDevice9_GetPixelShaderConstantB(device, 5, &boolean, 1));
    CHECK(!boolean);
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, 0xff302010, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));
    OK(bindPipeline(device, declaration, vertexShader, pixelShader));
    OK(draw(device, 0));
    OK(IDirect3DDevice9_SetPixelShader(device, localShader));
    OK(draw(device, 1));
    OK(IDirect3DDevice9_EndScene(device));
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    DROP(IDirect3DPixelShader9, localShader);
    DROP(IDirect3DPixelShader9, pixelShader);
    DROP(IDirect3DVertexShader9, vertexCopy);
    DROP(IDirect3DVertexShader9, vertexShader);
    // Still bound to the device, so its count is not checked.
    IDirect3DVertexDeclaration9_Release(declaration);
    declaration = NULL;
    DROP(IDirect3DDevice9, device);
    DROP(IDirect3D9, d3d);

done:
    FREE(IDirect3DPixelShader9, badShader);
    FREE(IDirect3DPixelShader9, localShader);
    FREE(IDirect3DPixelShader9, pixelShader);
    FREE(IDirect3DVertexShader9, vertexCopy);
    FREE(IDirect3DVertexShader9, vertexShader);
    FREE(IDirect3DVertexDeclaration9, declaration);
    FREE(IDirect3DDevice9, device);
    FREE(IDirect3D9, d3d);
    return result;
}
