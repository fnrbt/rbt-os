// What d3d9.dll says it can do, and whether that is so, written against the SDK's Direct3D 9
// headers. Every capability that ours lacks must be neither reported nor accepted.
//
// "blit.sh caps" runs this program with Wine's builtin d3d9.dll and then with ours. Standard
// output belongs to the protocol of blit-submit.c, so all messages go to standard error. The
// first failure ends the program with status 1.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

enum { Width = 320, Height = 200, PanelWidth = 96, PanelHeight = 64 };
#define COUNT(a) (sizeof(a) / sizeof *(a))

static IDirect3D9 *d3d;
static IDirect3DDevice9 *device;
static BOOL builtin;

static void expect(int line, const char *what, HRESULT got, HRESULT wanted)
{
    if (got == wanted) return;
    fprintf(stderr, "caps.c:%d: %s: %s: got %08lx, want %08lx\n", line, builtin ? "builtin" : "ours", what,
            (DWORD)got, (DWORD)wanted);
    exit(1);
}
#define OK(call) expect(__LINE__, #call, (call), D3D_OK)
#define INVALID(call) expect(__LINE__, #call, (call), D3DERR_INVALIDCALL)
#define UNSUPPORTED(call) expect(__LINE__, #call, (call), D3DERR_NOTAVAILABLE)
#define CHECK(condition) expect(__LINE__, #condition, (condition) ? D3D_OK : E_FAIL, D3D_OK)
// The call must fail in this way and clear its output pointer.
#define REFUSED(out, call, wanted) \
    do { (out) = (void *)1; expect(__LINE__, #call, (call), wanted); CHECK(!(out)); } while (0)

// --- shaders --------------------------------------------------------------------------------

static const DWORD vertexCode[] = {
    0xfffe0300,                                                 // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,                         // dcl_position v0
    0x0200001f, 0x80000000, 0xe00f0000,                         // dcl_position o0
    0x0200001f, 0x80000005, 0xe00f0001,                         // dcl_texcoord o1
    0x04000004, 0xe00f0000, 0x90e40000, 0xa0e40000, 0xa0e40001, // mad o0, v0, c0, c1
    0x02000001, 0xe00f0001, 0x90e40000,                         // mov o1, v0
    0x0000ffff
};
static const DWORD pixelCode[] = {
    0xffff0300,                                                 // ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,                         // dcl_texcoord v0
    0x0200001f, 0x90000000, 0xa00f0800,                         // dcl_2d s0
    0x03000042, 0x800f0000, 0x90e40000, 0xa0e40800,             // texld r0, v0, s0
    0x04000004, 0x800f0800, 0x80e40000, 0xa0e40000, 0xa0e40001, // mad oC0, r0, c0, c1
    0x0000ffff
};
static const DWORD vertexCode2[] = {
    0xfffe0200,                         // vs_2_0
    0x0200001f, 0x80000000, 0x900f0000, // dcl_position v0
    0x02000001, 0xc00f0000, 0x90e40000, // mov oPos, v0
    0x0000ffff
};
static const DWORD pixelCode2[] = {
    0xffff0200,                         // ps_2_0
    0x02000001, 0x800f0800, 0xa0e40000, // mov oC0, c0
    0x0000ffff
};
// Both must accept this, although ours does not report vertex textures.
static const DWORD vertexTextureCode[] = {
    0xfffe0300,                                     // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
    0x0200001f, 0x90000000, 0xa00f0800,             // dcl_2d s0
    0x0200001f, 0x80000000, 0xe00f0000,             // dcl_position o0
    0x0300005f, 0x800f0000, 0x90e40000, 0xa0e40800, // texldl r0, v0, s0
    0x02000001, 0xe00f0000, 0x80e40000,             // mov o0, r0
    0x0000ffff
};

// --- queries --------------------------------------------------------------------------------

static HRESULT format(DWORD usage, D3DRESOURCETYPE type, D3DFORMAT value)
{
    return IDirect3D9_CheckDeviceFormat(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8, usage, type, value);
}

static HRESULT samples(D3DFORMAT value, D3DMULTISAMPLE_TYPE type, DWORD *levels)
{
    return IDirect3D9_CheckDeviceMultiSampleType(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, value, TRUE, type, levels);
}

static HRESULT match(D3DFORMAT target, D3DFORMAT depth)
{
    return IDirect3D9_CheckDepthStencilMatch(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8, target, depth);
}

static void checkCaps(const char *source, const D3DCAPS9 *caps)
{
    fprintf(stderr, "caps.c: %s %s: vs %08lx ps %08lx Caps2 %08lx DevCaps %08lx TextureCaps %08lx targets %lu\n",
            builtin ? "builtin" : "ours", source, caps->VertexShaderVersion, caps->PixelShaderVersion, caps->Caps2,
            caps->DevCaps, caps->TextureCaps, caps->NumSimultaneousRTs);
    CHECK(caps->DeviceType == D3DDEVTYPE_HAL && caps->AdapterOrdinal == D3DADAPTER_DEFAULT);
    CHECK(caps->Caps2 & D3DCAPS2_DYNAMICTEXTURES);
    CHECK(caps->SrcBlendCaps & D3DPBLENDCAPS_ONE);
    CHECK(caps->DestBlendCaps & D3DPBLENDCAPS_ONE);
    CHECK(caps->MaxVertexShaderConst >= 256);
    if (builtin) {
        CHECK(caps->VertexShaderVersion >= D3DVS_VERSION(3, 0));
        CHECK(caps->PixelShaderVersion >= D3DPS_VERSION(3, 0));
        return;
    }
    // Ours accepts subsets of shader models 2 and 3, but claims no full profile. 0.0 keeps the tag
    // of the stage.
    CHECK(caps->VertexShaderVersion == D3DVS_VERSION(0, 0));
    CHECK(caps->PixelShaderVersion == D3DPS_VERSION(0, 0));
    CHECK(caps->Caps2 == D3DCAPS2_DYNAMICTEXTURES);
    CHECK(!(caps->DevCaps & D3DDEVCAPS_HWTRANSFORMANDLIGHT));
    CHECK(!(caps->TextureCaps & (D3DPTEXTURECAPS_MIPMAP | D3DPTEXTURECAPS_CUBEMAP | D3DPTEXTURECAPS_VOLUMEMAP)));
    CHECK(!(caps->TextureCaps & (D3DPTEXTURECAPS_MIPCUBEMAP | D3DPTEXTURECAPS_MIPVOLUMEMAP |
                                 D3DPTEXTURECAPS_CUBEMAP_POW2 | D3DPTEXTURECAPS_VOLUMEMAP_POW2)));
    CHECK(!caps->CubeTextureFilterCaps && !caps->VolumeTextureFilterCaps);
    CHECK(!caps->VolumeTextureAddressCaps && !caps->MaxVolumeExtent);
    CHECK(!(caps->TextureFilterCaps & (D3DPTFILTERCAPS_MIPFPOINT | D3DPTFILTERCAPS_MIPFLINEAR)));
    CHECK(!caps->VertexTextureFilterCaps);
    CHECK(caps->MaxVertexShader30InstructionSlots == 0 && caps->MaxPixelShader30InstructionSlots == 0);
}

static void testQueries(void)
{
    static const D3DFORMAT colors[] = {D3DFMT_X8R8G8B8, D3DFMT_A8R8G8B8};
    static const D3DFORMAT depths[] = {D3DFMT_D16, D3DFMT_D24X8, D3DFMT_D24S8};
    static const DWORD blending = D3DUSAGE_QUERY_POSTPIXELSHADER_BLENDING;
    for (size_t i = 0; i < COUNT(colors); ++i) {
        DWORD levels = 0;
        OK(IDirect3D9_CheckDeviceType(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8, colors[i], TRUE));
        OK(format(D3DUSAGE_RENDERTARGET, D3DRTYPE_SURFACE, colors[i]));
        OK(format(blending, D3DRTYPE_SURFACE, colors[i]));
        OK(format(D3DUSAGE_RENDERTARGET | blending, D3DRTYPE_SURFACE, colors[i]));
        OK(format(D3DUSAGE_RENDERTARGET | blending, D3DRTYPE_TEXTURE, colors[i]));
        OK(format(D3DUSAGE_DYNAMIC, D3DRTYPE_TEXTURE, colors[i]));
        OK(samples(colors[i], D3DMULTISAMPLE_NONE, &levels));
        CHECK(levels == 1);
        for (size_t j = 0; j < COUNT(depths); ++j) OK(match(colors[i], depths[j]));
    }
    for (size_t i = 0; i < COUNT(depths); ++i) OK(format(D3DUSAGE_DEPTHSTENCIL, D3DRTYPE_SURFACE, depths[i]));

    // An adapter that does not exist.
    const UINT beyond = IDirect3D9_GetAdapterCount(d3d);
    D3DCAPS9 caps;
    CHECK(beyond >= 1);
    INVALID(IDirect3D9_GetDeviceCaps(d3d, beyond, D3DDEVTYPE_HAL, &caps));
    INVALID(IDirect3D9_CheckDeviceType(d3d, beyond, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8, D3DFMT_X8R8G8B8, TRUE));
    INVALID(IDirect3D9_CheckDeviceFormat(d3d, beyond, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8, D3DUSAGE_RENDERTARGET,
                                         D3DRTYPE_SURFACE, D3DFMT_X8R8G8B8));
    INVALID(IDirect3D9_CheckDeviceMultiSampleType(d3d, beyond, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8, TRUE,
                                                  D3DMULTISAMPLE_NONE, NULL));
    INVALID(IDirect3D9_CheckDepthStencilMatch(d3d, beyond, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8, D3DFMT_X8R8G8B8,
                                              D3DFMT_D24S8));
}

// What ours must not report. Wine supports most of it.
static void testUnsupportedQueries(void)
{
    static const DWORD blending = D3DUSAGE_QUERY_POSTPIXELSHADER_BLENDING;
    static const D3DFORMAT unblended[] = {D3DFMT_R5G6B5, D3DFMT_A16B16G16R16F, D3DFMT_D24S8, D3DFMT_DXT1};
    static const DWORD combinations[] = {
        D3DUSAGE_DYNAMIC, D3DUSAGE_DEPTHSTENCIL, D3DUSAGE_QUERY_FILTER, D3DUSAGE_QUERY_SRGBWRITE
    };
    D3DCAPS9 caps;
    UNSUPPORTED(IDirect3D9_GetDeviceCaps(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_REF, &caps));
    UNSUPPORTED(IDirect3D9_CheckDeviceType(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_REF, D3DFMT_X8R8G8B8,
                                           D3DFMT_X8R8G8B8, TRUE));
    UNSUPPORTED(IDirect3D9_CheckDeviceType(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8,
                                           D3DFMT_X8R8G8B8, FALSE));
    UNSUPPORTED(IDirect3D9_CheckDeviceType(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8,
                                           D3DFMT_R5G6B5, TRUE));

    for (size_t i = 0; i < COUNT(unblended); ++i) {
        UNSUPPORTED(format(blending, D3DRTYPE_SURFACE, unblended[i]));
        UNSUPPORTED(format(D3DUSAGE_RENDERTARGET | blending, D3DRTYPE_SURFACE, unblended[i]));
    }
    for (size_t i = 0; i < COUNT(combinations); ++i)
        UNSUPPORTED(format(D3DUSAGE_RENDERTARGET | blending | combinations[i], D3DRTYPE_SURFACE, D3DFMT_A8R8G8B8));

    // Multisampling. The number of quality levels is left alone.
    DWORD levels = 1234;
    UNSUPPORTED(samples(D3DFMT_X8R8G8B8, D3DMULTISAMPLE_2_SAMPLES, &levels));
    UNSUPPORTED(samples(D3DFMT_A8R8G8B8, D3DMULTISAMPLE_4_SAMPLES, &levels));
    UNSUPPORTED(samples(D3DFMT_D24S8, D3DMULTISAMPLE_NONMASKABLE, &levels));
    INVALID(samples(D3DFMT_X8R8G8B8, (D3DMULTISAMPLE_TYPE)17, &levels));

    // Lockable depth
    UNSUPPORTED(format(D3DUSAGE_DEPTHSTENCIL, D3DRTYPE_SURFACE, D3DFMT_D32F_LOCKABLE));
    UNSUPPORTED(samples(D3DFMT_D32F_LOCKABLE, D3DMULTISAMPLE_NONE, &levels));
    UNSUPPORTED(match(D3DFMT_X8R8G8B8, D3DFMT_D32F_LOCKABLE));
    UNSUPPORTED(match(D3DFMT_A8R8G8B8, D3DFMT_D32F_LOCKABLE));
    CHECK(levels == 1234);

    // Generated mipmaps, vertex textures and cube maps
    UNSUPPORTED(format(D3DUSAGE_AUTOGENMIPMAP, D3DRTYPE_TEXTURE, D3DFMT_A8R8G8B8));
    UNSUPPORTED(format(D3DUSAGE_QUERY_WRAPANDMIP, D3DRTYPE_TEXTURE, D3DFMT_A8R8G8B8));
    UNSUPPORTED(format(D3DUSAGE_QUERY_VERTEXTEXTURE, D3DRTYPE_TEXTURE, D3DFMT_A8R8G8B8));
    UNSUPPORTED(format(0, D3DRTYPE_CUBETEXTURE, D3DFMT_A8R8G8B8));

    // Neither cube nor volume textures, whatever the usage
    static const DWORD usages[] = {
        0, D3DUSAGE_DYNAMIC, D3DUSAGE_RENDERTARGET, D3DUSAGE_AUTOGENMIPMAP, D3DUSAGE_QUERY_FILTER,
        D3DUSAGE_QUERY_SRGBREAD, D3DUSAGE_QUERY_SRGBWRITE, D3DUSAGE_QUERY_WRAPANDMIP, D3DUSAGE_QUERY_VERTEXTEXTURE,
        D3DUSAGE_QUERY_POSTPIXELSHADER_BLENDING
    };
    for (size_t i = 0; i < COUNT(usages); ++i) {
        UNSUPPORTED(format(usages[i], D3DRTYPE_CUBETEXTURE, D3DFMT_A8R8G8B8));
        UNSUPPORTED(format(usages[i], D3DRTYPE_VOLUMETEXTURE, D3DFMT_A8R8G8B8));
    }
}

// --- creation -------------------------------------------------------------------------------

static D3DPRESENT_PARAMETERS parameters(HWND window)
{
    return (D3DPRESENT_PARAMETERS){
        .BackBufferWidth = Width, .BackBufferHeight = Height, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = window, .Windowed = TRUE
    };
}

// Devices that ours must refuse.
static void testUnsupportedDevices(HWND window)
{
    static const struct { UINT adapter; D3DDEVTYPE type; DWORD flags; HRESULT wanted; } cases[] = {
        {1, D3DDEVTYPE_HAL, D3DCREATE_SOFTWARE_VERTEXPROCESSING, D3DERR_INVALIDCALL},
        {0, D3DDEVTYPE_REF, D3DCREATE_SOFTWARE_VERTEXPROCESSING, D3DERR_NOTAVAILABLE},
        {0, D3DDEVTYPE_HAL, D3DCREATE_SOFTWARE_VERTEXPROCESSING | D3DCREATE_MULTITHREADED, D3DERR_INVALIDCALL},
        {0, D3DDEVTYPE_HAL, D3DCREATE_HARDWARE_VERTEXPROCESSING | D3DCREATE_MULTITHREADED, D3DERR_INVALIDCALL},
        {0, D3DDEVTYPE_HAL, D3DCREATE_MIXED_VERTEXPROCESSING, D3DERR_INVALIDCALL}
    };
    IDirect3DDevice9 *none;
    D3DPRESENT_PARAMETERS pp;
    for (size_t i = 0; i < COUNT(cases); ++i) {
        pp = parameters(window);
        fprintf(stderr, "caps.c: refused device %u\n", (unsigned)i);
        REFUSED(none, IDirect3D9_CreateDevice(d3d, cases[i].adapter, cases[i].type, window, cases[i].flags, &pp, &none),
                cases[i].wanted);
    }
    pp = parameters(window);
    pp.MultiSampleType = D3DMULTISAMPLE_4_SAMPLES;
    REFUSED(none, IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, window,
                                          D3DCREATE_SOFTWARE_VERTEXPROCESSING, &pp, &none), D3DERR_INVALIDCALL);
}

// Resources and states that ours must refuse on a working device.
static void testUnsupportedObjects(void)
{
    IDirect3DSurface9 *surface;
    IDirect3DTexture9 *texture;
    REFUSED(surface, IDirect3DDevice9_CreateRenderTarget(device, 16, 16, D3DFMT_A8R8G8B8, D3DMULTISAMPLE_4_SAMPLES, 0,
                                                         FALSE, &surface, NULL), D3DERR_NOTAVAILABLE);
    REFUSED(surface, IDirect3DDevice9_CreateDepthStencilSurface(device, 16, 16, D3DFMT_D24S8, D3DMULTISAMPLE_4_SAMPLES,
                                                                0, FALSE, &surface, NULL), D3DERR_NOTAVAILABLE);
    REFUSED(texture, IDirect3DDevice9_CreateTexture(device, 16, 16, 0, D3DUSAGE_AUTOGENMIPMAP, D3DFMT_A8R8G8B8,
                                                    D3DPOOL_MANAGED, &texture, NULL), D3DERR_NOTAVAILABLE);
    UNSUPPORTED(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MIPFILTER, D3DTEXF_POINT));
    UNSUPPORTED(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MIPFILTER, D3DTEXF_LINEAR));
    UNSUPPORTED(IDirect3DDevice9_SetSamplerState(device, D3DVERTEXTEXTURESAMPLER0, D3DSAMP_MIPFILTER, D3DTEXF_POINT));
    UNSUPPORTED(IDirect3DDevice9_SetSamplerState(device, D3DDMAPSAMPLER, D3DSAMP_MINFILTER, D3DTEXF_POINT));
    UNSUPPORTED(IDirect3DDevice9_SetTexture(device, D3DDMAPSAMPLER, NULL));

    // The stages just outside the pixel and vertex samplers
    static const DWORD stages[] = {16, D3DDMAPSAMPLER - 1, D3DVERTEXTEXTURESAMPLER3 + 1};
    for (size_t i = 0; i < COUNT(stages); ++i) {
        INVALID(IDirect3DDevice9_SetSamplerState(device, stages[i], D3DSAMP_MINFILTER, D3DTEXF_POINT));
        INVALID(IDirect3DDevice9_SetTexture(device, stages[i], NULL));
    }

    // Why D32F_LOCKABLE is not reported: it can be created, but not locked.
    D3DLOCKED_RECT locked = {.Pitch = 1, .pBits = (void *)1};
    surface = NULL;
    OK(IDirect3DDevice9_CreateDepthStencilSurface(device, 16, 16, D3DFMT_D32F_LOCKABLE, D3DMULTISAMPLE_NONE, 0, FALSE,
                                                  &surface, NULL));
    CHECK(surface);
    INVALID(IDirect3DSurface9_LockRect(surface, &locked, NULL, 0));
    CHECK(!locked.pBits && !locked.Pitch);
    IDirect3DSurface9_Release(surface);
}

// Simple shaders of model 2, which both must accept.
static void testShaderModel2(void)
{
    IDirect3DVertexShader9 *vertex = NULL;
    IDirect3DPixelShader9 *pixel = NULL;
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode2, &vertex));
    CHECK(vertex);
    CHECK(IDirect3DVertexShader9_Release(vertex) == 0);
    OK(IDirect3DDevice9_CreatePixelShader(device, pixelCode2, &pixel));
    CHECK(pixel);
    CHECK(IDirect3DPixelShader9_Release(pixel) == 0);
}

// Vertex samplers for 2D textures, and for the types that ours must refuse. vertex-texture.c draws
// with the former.
static void testVertexTextureShader(void)
{
    enum { Info = 5 }; // the first operand of dcl_2d s0
    static const struct { const char *name; DWORD info; HRESULT wanted; } cases[] = {
        {"dcl_2d", 0x90000000, D3D_OK},
        {"dcl_cube", 0x98000000, D3DERR_NOTAVAILABLE},
        {"dcl_volume", 0xa0000000, D3DERR_NOTAVAILABLE}
    };
    DWORD code[COUNT(vertexTextureCode)];
    memcpy(code, vertexTextureCode, sizeof code);
    CHECK(code[Info] == 0x90000000);
    for (size_t i = 0; i < COUNT(cases); ++i) {
        IDirect3DVertexShader9 *vertex = NULL;
        fprintf(stderr, "caps.c: vertex sampler declaration: %s\n", cases[i].name);
        code[Info] = cases[i].info;
        if (builtin || cases[i].wanted == D3D_OK) {
            OK(IDirect3DDevice9_CreateVertexShader(device, code, &vertex));
            CHECK(vertex);
            CHECK(IDirect3DVertexShader9_Release(vertex) == 0);
        } else {
            REFUSED(vertex, IDirect3DDevice9_CreateVertexShader(device, code, &vertex), cases[i].wanted);
        }
    }
}

// pixelCode with other sampler declarations. Its texld reads all of v0, which suits each type.
// Both must accept dcl_cube, although ours does not report cube textures.
static void testSamplerDeclarations(void)
{
    enum { Info = 5, Sampler = 6 }; // the operands of dcl_2d s0
    static const struct { const char *name; DWORD info, sampler; HRESULT wanted; } cases[] = {
        {"dcl_cube", 0x98000000, 0xa00f0800, D3D_OK},
        {"dcl_volume", 0xa0000000, 0xa00f0800, D3DERR_NOTAVAILABLE},
        // Malformed dcl_2d
        {"lowest reserved bit", 0x90000001, 0xa00f0800, D3DERR_INVALIDCALL},
        {"highest reserved bit", 0x94000000, 0xa00f0800, D3DERR_INVALIDCALL},
        {"partial write mask", 0x90000000, 0xa0070800, D3DERR_INVALIDCALL}
    };
    DWORD code[COUNT(pixelCode)];
    memcpy(code, pixelCode, sizeof code);
    CHECK(code[Info] == 0x90000000 && code[Sampler] == 0xa00f0800);
    for (size_t i = 0; i < COUNT(cases); ++i) {
        IDirect3DPixelShader9 *pixel = NULL;
        // Wine need not validate, so what it makes of malformed code says nothing.
        if (builtin && cases[i].wanted == D3DERR_INVALIDCALL) continue;
        fprintf(stderr, "caps.c: sampler declaration: %s\n", cases[i].name);
        code[Info] = cases[i].info;
        code[Sampler] = cases[i].sampler;
        if (builtin || cases[i].wanted == D3D_OK) {
            OK(IDirect3DDevice9_CreatePixelShader(device, code, &pixel));
            CHECK(pixel);
            CHECK(IDirect3DPixelShader9_Release(pixel) == 0);
        } else {
            REFUSED(pixel, IDirect3DDevice9_CreatePixelShader(device, code, &pixel), cases[i].wanted);
        }
    }
}

// pixelCode with dcl_cube and the other ways to sample, which ours must refuse for cubes. This only
// creates the shaders, so it does not show what Wine makes of them.
static void testCubeInstructions(void)
{
    enum { Info = 5, Load = 7, Rest = 11, Gradients = 2 }; // dcl_2d's type, texld, and what follows it
    static const DWORD gradients[Gradients] = {0xa0e40002, 0xa0e40003}; // c2, c3
    static const struct { const char *name; DWORD instruction; size_t extra; } cases[] = {
        {"texldp", 0x03010042, 0},
        {"texldb", 0x03020042, 0},
        {"texldl", 0x0300005f, 0},
        {"texldd", 0x0500005d, Gradients}
    };
    CHECK(pixelCode[Info] == 0x90000000 && pixelCode[Load] == 0x03000042 && pixelCode[Rest] == 0x04000004);
    for (size_t i = 0; i < COUNT(cases); ++i) {
        const size_t extra = cases[i].extra;
        IDirect3DPixelShader9 *pixel = NULL;
        DWORD code[COUNT(pixelCode) + Gradients] = {0};
        fprintf(stderr, "caps.c: cube instruction: %s\n", cases[i].name);
        // The gradients go between texld's operands and the next instruction.
        memcpy(code, pixelCode, Rest * sizeof *code);
        memcpy(code + Rest, gradients, extra * sizeof *code);
        memcpy(code + Rest + extra, pixelCode + Rest, sizeof pixelCode - Rest * sizeof *code);
        code[Info] = 0x98000000; // dcl_cube
        code[Load] = cases[i].instruction;
        if (builtin) {
            OK(IDirect3DDevice9_CreatePixelShader(device, code, &pixel));
            CHECK(pixel);
            CHECK(IDirect3DPixelShader9_Release(pixel) == 0);
        } else {
            REFUSED(pixel, IDirect3DDevice9_CreatePixelShader(device, code, &pixel), D3DERR_NOTAVAILABLE);
        }
    }
}

// --- drawing --------------------------------------------------------------------------------

// Each panel shows a 2x2 texture: texel * halves / 2 + bias, added to the clear color. The
// channels are in the order of D3DCOLOR's bytes: blue, green, red, alpha. Halved texel channels
// are even and no sum exceeds 255, so all results are exact.
static const struct Panel {
    int left, top;
    DWORD texels[4]; // top left, top right, bottom left, bottom right
    BYTE halves[4], bias[4];
} panels[] = {
    {24, 20, {0x40205060, 0x30a01080, 0x5060c020, 0x20087030}, {2, 1, 2, 2}, {0x11, 0x08, 0x21, 0x13}},
    {180, 90, {0x60c03050, 0x20409010, 0xa0107040, 0x80f02090}, {2, 2, 1, 1}, {0x05, 0x31, 0x0b, 0x2c}}
};
static const D3DCOLOR clearColor = 0x07030a05;
static DWORD want[Height][Width];

static void expectPanel(const struct Panel *panel)
{
    for (int y = 0; y < PanelHeight; ++y)
        for (int x = 0; x < PanelWidth; ++x) {
            const DWORD texel = panel->texels[(y >= PanelHeight / 2) * 2 + (x >= PanelWidth / 2)];
            DWORD color = 0;
            for (int i = 0; i < 4; ++i) {
                const DWORD scaled = (texel >> i * 8 & 255) * panel->halves[i];
                const DWORD sum = scaled / 2 + panel->bias[i] + (clearColor >> i * 8 & 255);
                CHECK(scaled % 2 == 0 && sum <= 255);
                color |= sum << i * 8;
            }
            want[panel->top + y][panel->left + x] = color;
        }
}

static void discard(IDirect3DTexture9 *texture, const DWORD *texels)
{
    D3DLOCKED_RECT locked = {0};
    OK(IDirect3DTexture9_LockRect(texture, 0, &locked, NULL, D3DLOCK_DISCARD));
    CHECK(locked.pBits && locked.Pitch >= 8);
    for (int y = 0; y < 2; ++y) memcpy((BYTE *)locked.pBits + y * locked.Pitch, texels + y * 2, 8);
    OK(IDirect3DTexture9_UnlockRect(texture, 0));
}

static void drawPanel(const struct Panel *panel)
{
    // A unit square, y downwards: c0 and c1 place it, and it doubles as texture coordinates.
    static const float corners[6][4] = {
        {0, 0, 0, 1}, {1, 0, 0, 1}, {0, 1, 0, 1}, {0, 1, 0, 1}, {1, 0, 0, 1}, {1, 1, 0, 1}
    };
    // Pixel centers are at integers. Edges are at an integer plus a quarter, so that no center is
    // on an edge or between two texels.
    const float placement[2][4] = {
        {2.f * PanelWidth / Width, -2.f * PanelHeight / Height, 0.f, 1.f},
        {2.f * ((float)panel->left - .75f) / Width - 1.f, 1.f - 2.f * ((float)panel->top - .75f) / Height, .5f, 0.f}
    };
    float color[2][4];
    for (int i = 0; i < 4; ++i) {
        const int byte = i == 3 ? 3 : 2 - i; // registers are red, green, blue, alpha
        color[0][i] = (float)panel->halves[byte] / 2.f;
        color[1][i] = (float)panel->bias[byte] / 255.f;
    }
    OK(IDirect3DDevice9_SetVertexShaderConstantF(device, 0, placement[0], 2));
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, color[0], 2));
    OK(IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLELIST, 2, corners, sizeof *corners));
}

// Read the target back over different contents, and compare every pixel.
static void verify(IDirect3DSurface9 *target, D3DFORMAT targetFormat)
{
    // The X byte is undefined in Direct3D. Ours promises to read it as opaque.
    const DWORD opaque = targetFormat == D3DFMT_X8R8G8B8 ? 0xff000000 : 0, ignored = builtin ? opaque : 0;
    IDirect3DSurface9 *memory = NULL;
    D3DLOCKED_RECT locked = {0};
    OK(IDirect3DDevice9_CreateOffscreenPlainSurface(device, Width, Height, targetFormat, D3DPOOL_SYSTEMMEM, &memory,
                                                    NULL));
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, 0));
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) ((DWORD *)((BYTE *)locked.pBits + y * locked.Pitch))[x] = ~want[y][x];
    OK(IDirect3DSurface9_UnlockRect(memory));
    OK(IDirect3DDevice9_GetRenderTargetData(device, target, memory));
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, D3DLOCK_READONLY));
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) {
            const DWORD got = ((const DWORD *)((const BYTE *)locked.pBits + y * locked.Pitch))[x] | ignored;
            const DWORD wanted = want[y][x] | opaque;
            if (got == wanted) continue;
            fprintf(stderr, "caps.c: %s: format %u, pixel %d,%d: got %08lx, want %08lx\n",
                    builtin ? "builtin" : "ours", (unsigned)targetFormat, x, y, got, wanted);
            exit(1);
        }
    OK(IDirect3DSurface9_UnlockRect(memory));
    IDirect3DSurface9_Release(memory);
}

// The second panel's texels replace the first's between the draws, without a flush. Both must
// keep their own, on top of the clear color.
static void drawTarget(IDirect3DSurface9 *target, D3DFORMAT targetFormat, IDirect3DTexture9 *texture)
{
    D3DSURFACE_DESC desc;
    OK(IDirect3DSurface9_GetDesc(target, &desc));
    CHECK(desc.Format == targetFormat && desc.Width == Width && desc.Height == Height);
    OK(IDirect3DDevice9_SetRenderTarget(device, 0, target));
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, clearColor, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));
    for (size_t i = 0; i < COUNT(panels); ++i) {
        discard(texture, panels[i].texels);
        drawPanel(&panels[i]);
    }
    OK(IDirect3DDevice9_EndScene(device));
    verify(target, targetFormat);
}

static void testDrawing(void)
{
    static const D3DVERTEXELEMENT9 elements[] = {
        {0, 0, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0}, D3DDECL_END()
    };
    IDirect3DSurface9 *back = NULL, *offscreen = NULL;
    IDirect3DTexture9 *texture = NULL;
    IDirect3DVertexDeclaration9 *declaration = NULL;
    IDirect3DVertexShader9 *vertex = NULL;
    IDirect3DPixelShader9 *pixel = NULL;
    OK(IDirect3DDevice9_GetBackBuffer(device, 0, 0, D3DBACKBUFFER_TYPE_MONO, &back));
    OK(IDirect3DDevice9_CreateRenderTarget(device, Width, Height, D3DFMT_A8R8G8B8, D3DMULTISAMPLE_NONE, 0, FALSE,
                                           &offscreen, NULL));
    OK(IDirect3DDevice9_CreateTexture(device, 2, 2, 1, D3DUSAGE_DYNAMIC, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT, &texture,
                                      NULL));
    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &vertex));
    OK(IDirect3DDevice9_CreatePixelShader(device, pixelCode, &pixel));

    OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    OK(IDirect3DDevice9_SetVertexShader(device, vertex));
    OK(IDirect3DDevice9_SetPixelShader(device, pixel));
    OK(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)texture));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MINFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAGFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_NONE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, TRUE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_SRCBLEND, D3DBLEND_ONE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_DESTBLEND, D3DBLEND_ONE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_BLENDOP, D3DBLENDOP_ADD));

    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) want[y][x] = clearColor;
    for (size_t i = 0; i < COUNT(panels); ++i) expectPanel(&panels[i]);
    drawTarget(offscreen, D3DFMT_A8R8G8B8, texture);
    drawTarget(back, D3DFMT_X8R8G8B8, texture);
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    // These may still be bound. The device must not count that as a reference.
    IDirect3DPixelShader9_Release(pixel);
    IDirect3DVertexShader9_Release(vertex);
    IDirect3DVertexDeclaration9_Release(declaration);
    IDirect3DTexture9_Release(texture);
    IDirect3DSurface9_Release(offscreen);
    IDirect3DSurface9_Release(back);
}

int main(void)
{
    const char *overrides = getenv("WINEDLLOVERRIDES");
    builtin = overrides && strstr(overrides, "d3d9=b");
    CHECK(builtin || (overrides && strstr(overrides, "d3d9=n")));

    const HWND window = CreateWindowW(L"STATIC", L"caps", WS_POPUP, 0, 0, Width, Height, NULL, NULL,
                                      GetModuleHandleW(NULL), NULL);
    CHECK(window);
    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    D3DCAPS9 factoryCaps = {0}, deviceCaps = {0};
    OK(IDirect3D9_GetDeviceCaps(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, &factoryCaps));
    checkCaps("factory", &factoryCaps);
    testQueries();
    if (!builtin) {
        testUnsupportedQueries();
        testUnsupportedDevices(window);
    }

    D3DPRESENT_PARAMETERS pp = parameters(window);
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, window, D3DCREATE_SOFTWARE_VERTEXPROCESSING,
                               &pp, &device));
    CHECK(device);
    OK(IDirect3DDevice9_GetDeviceCaps(device, &deviceCaps));
    checkCaps("device", &deviceCaps);
    CHECK(builtin || !memcmp(&factoryCaps, &deviceCaps, sizeof deviceCaps));
    testShaderModel2();
    testVertexTextureShader();
    testSamplerDeclarations();
    testCubeInstructions();
    if (!builtin) testUnsupportedObjects();
    testDrawing();

    CHECK(IDirect3DDevice9_Release(device) == 0);
    CHECK(IDirect3D9_Release(d3d) == 0);
    CHECK(DestroyWindow(window));
    return 0;
}
