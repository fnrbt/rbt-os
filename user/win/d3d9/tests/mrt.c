// Deferred shading: render normals and albedo at once through oC0 and oC1, then light them in
// a second pass. A Shader Model 3 consumer written against the SDK's Direct3D 9 headers.
//
// PipelineTest returns 0, or the line of the first check that failed. It presents two
// 320x200 X8R8G8B8 frames and does not read pixels back.
//
// The attachments are two 96x96 A8R8G8B8 textures with one D24S8 surface. Frame 1 clears
// and draws them, nearest rectangle first, so only the depth test gives the right picture.
// Frame 2 clears just a part of all three and draws two more rectangles: the rest must have
// survived the first Present. Each frame shows three panels of 96x95, one pixel per texel:
//
//   x   8..103  lit: albedo * (max(dot(normal, light), 0) + ambient), from both textures
//   x 112..207  the normals alone, where level 128 is 0 and 128 levels are one unit
//   x 216..311  the albedo alone
//
// Frame 1, y 52..146, cleared to 182028. Frame 2, y 16..110, cleared to 281018.
// Expected levels, at texels of the attachments that show each surface:
//
//   surface  texel    normal        albedo        lit, frame 1  lit, frame 2
//   plate    (20,20)  64,192,192    240,64,32     240,64,32     120,32,16
//   wall     (4,4)    128,128,192   96,128,192    48,64,96      72,96,144
//   block    (60,30)  192,64,192    32,192,96     8,48,24       40,240,120
//   floor    (4,70)   128,192,192   160,144,112   120,108,84    80,72,56
//   clear    (4,90)   128,128,128   128,128,128   32,32,32      64,64,64
//   beam     (80,38)  192,192,192   224,176,16    -             168,132,12
//   patch    (64,10)  64,192,128    64,192,128    -             32,96,64
//   window   (76,10)  128,64,192    176,80,240    -             176,80,240
//
// If oC1 were lost, or both targets got oC0, the panels would differ from this table.
//
// No pixel depends on how a renderer rounds:
//   - Attachment levels are integers. A normal component n is stored as level 128 + 128 n,
//     which the lighting pass decodes exactly but for float error, as -1/2, 0 or 1/2.
//   - Light and ambient are multiples of 1/4 or 1/2, so intensities are multiples of 1/4.
//     Albedo levels are multiples of 16, so lit levels are integers. A bias of 1/4 level
//     keeps them 1/4 from a rounding tie. None exceeds 240.
//   - Textures are sampled at texel centers without filtering.
//   - Edges are half way between pixel centers, and no center is on a quad's diagonal.
//   - Depths are at least 1/16 apart.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>

int PipelineTest(HWND hwnd);

enum { Width = 320, Height = 200, Side = 96 };

typedef struct { float x, y, z, w, u, v; } Vertex;

static const DWORD vertexCode[] = {
    0xfffe0300,                                                 // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,                         // dcl_position v0
    0x0200001f, 0x80000005, 0x900f0001,                         // dcl_texcoord v1
    0x0200001f, 0x80000000, 0xe00f0000,                         // dcl_position o0
    0x0200001f, 0x80000005, 0xe00f0001,                         // dcl_texcoord o1
    0x04000004, 0xe00f0000, 0x90e40000, 0xa0e40000, 0xa0e40001, // mad o0, v0, c0, c1
    0x03000005, 0xe00f0001, 0x90e40001, 0xa0e40002,             // mul o1, v1, c2
    0x0000ffff
};
// c0 is the normal, c1 the albedo, and c2 the scale and offset that encode a normal.
static const DWORD geometryCode[] = {
    0xffff0300,                                                 // ps_3_0
    0x04000004, 0x800f0800, 0xa0e40000, 0xa0000002, 0xa0550002, // mad oC0, c0, c2.x, c2.y
    0x02000001, 0x800f0801, 0xa0e40001,                         // mov oC1, c1
    0x0000ffff
};
// c0 is {normal scale, normal offset, 0, ambient}, c1 {light, 1}, and c2 the rounding bias.
static const DWORD lightCode[] = {
    0xffff0300,                                                 // ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,                         // dcl_texcoord v0
    0x0200001f, 0x90000000, 0xa00f0800,                         // dcl_2d s0
    0x0200001f, 0x90000000, 0xa00f0801,                         // dcl_2d s1
    0x03000042, 0x800f0000, 0x90e40000, 0xa0e40800,             // texld r0, v0, s0
    0x03000042, 0x800f0001, 0x90e40000, 0xa0e40801,             // texld r1, v0, s1
    0x04000004, 0x80070000, 0x80e40000, 0xa0000000, 0xa0550000, // mad r0.xyz, r0, c0.x, c0.y
    0x03000008, 0x80010000, 0x80e40000, 0xa0e40001,             // dp3 r0.x, r0, c1
    0x0300000b, 0x80010000, 0x80000000, 0xa0aa0000,             // max r0.x, r0.x, c0.z
    0x03000002, 0x80010000, 0x80000000, 0xa0ff0000,             // add r0.x, r0.x, c0.w
    0x03000005, 0x80070001, 0x80e40001, 0x80000000,             // mul r1.xyz, r1, r0.x
    0x03000002, 0x80070001, 0x80e40001, 0xa0e40002,             // add r1.xyz, r1, c2
    0x02000001, 0x80080001, 0xa0ff0001,                         // mov r1.w, c1.w
    0x02000001, 0x800f0800, 0x80e40001,                         // mov oC0, r1
    0x0000ffff
};
// Shows s0 as it is, but opaque: c1.w is 1.
static const DWORD showCode[] = {
    0xffff0300,                                     // ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,             // dcl_texcoord v0
    0x0200001f, 0x90000000, 0xa00f0800,             // dcl_2d s0
    0x03000042, 0x800f0000, 0x90e40000, 0xa0e40800, // texld r0, v0, s0
    0x02000001, 0x80080000, 0xa0ff0001,             // mov r0.w, c1.w
    0x02000001, 0x800f0800, 0x80e40000,             // mov oC0, r0
    0x0000ffff
};

static const D3DVERTEXELEMENT9 elements[] = {
    {0, 0, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
    {0, 16, D3DDECLTYPE_FLOAT2, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_TEXCOORD, 0},
    D3DDECL_END()
};
static const Vertex corners[4] = {
    {-1.f, 1.f, 0.f, 1.f, 0.f, 0.f}, {1.f, 1.f, 0.f, 1.f, 1.f, 0.f},
    {-1.f, -1.f, 0.f, 1.f, 0.f, 1.f}, {1.f, -1.f, 0.f, 1.f, 1.f, 1.f}
};
// Clockwise on screen, which D3DCULL_CCW keeps.
static const WORD quadIndices[6] = {0, 1, 2, 2, 1, 3};

// One of width and height is odd and the other even: then no pixel center can lie on the
// diagonal that the two triangles share.
typedef struct { int left, top, width, height; } Rect;

// The normal has half length. Albedo is in levels.
typedef struct { Rect rect; float depth, normal[3], albedo[3]; } Surface;

static const Surface firstSurfaces[] = {
    {{12, 10, 40, 31}, .25f, {-.5f, .5f, .5f}, {240.f, 64.f, 32.f}},  // plate
    {{0, 0, 96, 61}, .75f, {0.f, 0.f, .5f}, {96.f, 128.f, 192.f}},    // wall
    {{36, 24, 42, 45}, .5f, {.5f, -.5f, .5f}, {32.f, 192.f, 96.f}},   // block
    {{0, 50, 96, 31}, .625f, {0.f, .5f, .5f}, {160.f, 144.f, 112.f}}  // floor
};
// The beam is behind the plate. The window is behind the wall, so it only shows in the patch.
static const Surface secondSurfaces[] = {
    {{4, 34, 88, 9}, .4375f, {.5f, .5f, .5f}, {224.f, 176.f, 16.f}},  // beam
    {{72, 2, 22, 27}, .875f, {0.f, -.5f, .5f}, {176.f, 80.f, 240.f}}  // window
};
static const D3DRECT patch = {60, 6, 84, 25};

typedef struct { int top; D3DCOLOR clear; float light[3], ambient; } Lighting;

static const Lighting firstLighting = {52, 0xff182028, {-.5f, .5f, .5f}, .25f};
static const Lighting secondLighting = {16, 0xff281018, {.5f, -.5f, .5f}, .5f};

#define COUNT(array) (sizeof(array) / sizeof *(array))
#define TRY(call) do { const HRESULT status = (call); if (FAILED(status)) return status; } while (0)
#define CHECK(condition) do { if (!(condition)) { result = __LINE__; goto done; } } while (0)
#define OK(call) CHECK(SUCCEEDED(call))
// Release an object that nothing else holds.
#define DROP(type, object) \
    do { type *held = (object); (object) = NULL; CHECK(type##_Release(held) == 0); } while (0)
#define FREE(type, object) do { if (object) type##_Release(object); } while (0)

// The normals and the albedo, by render target and later by sampler.
typedef struct {
    IDirect3DTexture9 *textures[2];
    IDirect3DSurface9 *colors[2], *depth;
} Attachments;

static HRESULT createAttachments(IDirect3DDevice9 *device, Attachments *attachments)
{
    for (UINT i = 0; i < 2; ++i) {
        TRY(IDirect3DDevice9_CreateTexture(device, Side, Side, 1, D3DUSAGE_RENDERTARGET, D3DFMT_A8R8G8B8,
                                           D3DPOOL_DEFAULT, &attachments->textures[i], NULL));
        TRY(IDirect3DTexture9_GetSurfaceLevel(attachments->textures[i], 0, &attachments->colors[i]));
    }
    return IDirect3DDevice9_CreateDepthStencilSurface(device, Side, Side, D3DFMT_D24S8, D3DMULTISAMPLE_NONE, 0,
                                                      FALSE, &attachments->depth, NULL);
}

static HRESULT createGeometry(IDirect3DDevice9 *device, IDirect3DVertexBuffer9 **vertices,
                              IDirect3DIndexBuffer9 **indices)
{
    void *data = NULL;
    TRY(IDirect3DDevice9_CreateVertexBuffer(device, sizeof corners, D3DUSAGE_WRITEONLY, 0, D3DPOOL_DEFAULT,
                                            vertices, NULL));
    TRY(IDirect3DVertexBuffer9_Lock(*vertices, 0, 0, &data, 0));
    if (!data) return E_POINTER;
    for (UINT i = 0; i < COUNT(corners); ++i) ((Vertex *)data)[i] = corners[i];
    TRY(IDirect3DVertexBuffer9_Unlock(*vertices));

    data = NULL;
    TRY(IDirect3DDevice9_CreateIndexBuffer(device, sizeof quadIndices, D3DUSAGE_WRITEONLY, D3DFMT_INDEX16,
                                           D3DPOOL_DEFAULT, indices, NULL));
    TRY(IDirect3DIndexBuffer9_Lock(*indices, 0, 0, &data, 0));
    if (!data) return E_POINTER;
    for (UINT i = 0; i < COUNT(quadIndices); ++i) ((WORD *)data)[i] = quadIndices[i];
    return IDirect3DIndexBuffer9_Unlock(*indices);
}

// Draw a rectangle of pixels on a target of this size. Direct3D 9 pixel centers are at
// integers, so its edges are at n - .5. The texture is as wide as the rectangle, and square.
static HRESULT draw(IDirect3DDevice9 *device, const Rect *rect, float depth, int targetWidth, int targetHeight)
{
    const float width = (float)targetWidth, height = (float)targetHeight;
    const float columns = (float)rect->width, rows = (float)rect->height;
    const float left = (float)rect->left - .5f, top = (float)rect->top - .5f;
    const float constants[3][4] = {
        {columns / width, rows / height, 0.f, 1.f},
        {(2.f * left + columns) / width - 1.f, 1.f - (2.f * top + rows) / height, depth, 0.f},
        {1.f, rows / columns, 1.f, 1.f}
    };
    TRY(IDirect3DDevice9_SetVertexShaderConstantF(device, 0, constants[0], 3));
    return IDirect3DDevice9_DrawIndexedPrimitive(device, D3DPT_TRIANGLELIST, 0, 0, 4, 0, 2);
}

// Render into both attachments, whose textures must be unbound first. Between the calls that
// bind them, the targets differ in size, which matters only to a clear or draw. `part` is
// what to clear, or NULL for everything.
static HRESULT drawSurfaces(IDirect3DDevice9 *device, const Attachments *attachments, IDirect3DPixelShader9 *shader,
                            const D3DRECT *part, D3DCOLOR clear, const Surface *surfaces, UINT count)
{
    for (UINT i = 0; i < 2; ++i) TRY(IDirect3DDevice9_SetTexture(device, i, NULL));
    for (UINT i = 0; i < 2; ++i) TRY(IDirect3DDevice9_SetRenderTarget(device, i, attachments->colors[i]));
    TRY(IDirect3DDevice9_SetDepthStencilSurface(device, attachments->depth));
    // A clear writes its color to both targets.
    TRY(IDirect3DDevice9_Clear(device, part ? 1 : 0, part,
                               D3DCLEAR_TARGET | D3DCLEAR_ZBUFFER | (part ? 0 : D3DCLEAR_STENCIL), clear, 1.f, 0));
    TRY(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_TRUE));
    TRY(IDirect3DDevice9_SetPixelShader(device, shader));
    for (UINT i = 0; i < count; ++i) {
        const float *normal = surfaces[i].normal, *albedo = surfaces[i].albedo;
        const float constants[3][4] = {
            {normal[0], normal[1], normal[2], 127.f / 128.f}, // Encoded, w is 1.
            {albedo[0] / 255.f, albedo[1] / 255.f, albedo[2] / 255.f, 1.f},
            {128.f / 255.f, 128.f / 255.f, 0.f, 0.f}
        };
        TRY(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, constants[0], 3));
        TRY(draw(device, &surfaces[i].rect, surfaces[i].depth, Side, Side));
    }
    return IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE);
}

// Light the attachments, and show each alone. They must stop being targets before their
// textures are bound.
static HRESULT drawPanels(IDirect3DDevice9 *device, const Attachments *attachments, IDirect3DSurface9 *back,
                          IDirect3DPixelShader9 *lightShader, IDirect3DPixelShader9 *showShader,
                          const Lighting *lighting)
{
    const float bias = .25f / 255.f;
    const float constants[3][4] = {
        {255.f / 128.f, -1.f, 0.f, lighting->ambient},
        {lighting->light[0], lighting->light[1], lighting->light[2], 1.f},
        {bias, bias, bias, 0.f}
    };
    TRY(IDirect3DDevice9_SetRenderTarget(device, 1, NULL));
    TRY(IDirect3DDevice9_SetDepthStencilSurface(device, NULL));
    TRY(IDirect3DDevice9_SetRenderTarget(device, 0, back)); // And the viewport, to all of it
    TRY(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, lighting->clear, 1.f, 0));
    TRY(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, constants[0], 3));

    for (UINT i = 0; i < 2; ++i)
        TRY(IDirect3DDevice9_SetTexture(device, i, (IDirect3DBaseTexture9 *)attachments->textures[i]));
    TRY(IDirect3DDevice9_SetPixelShader(device, lightShader));
    const Rect lit = {8, lighting->top, Side, Side - 1};
    TRY(draw(device, &lit, .5f, Width, Height));

    TRY(IDirect3DDevice9_SetPixelShader(device, showShader));
    for (UINT i = 0; i < 2; ++i) {
        const Rect alone = {i ? 216 : 112, lighting->top, Side, Side - 1};
        TRY(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)attachments->textures[i]));
        TRY(draw(device, &alone, .5f, Width, Height));
    }
    return D3D_OK;
}

int PipelineTest(HWND hwnd)
{
    int result = 0;
    IDirect3D9 *d3d = NULL;
    IDirect3DDevice9 *device = NULL;
    Attachments attachments = {0};
    IDirect3DSurface9 *backColor = NULL, *current = NULL;
    IDirect3DVertexDeclaration9 *declaration = NULL;
    IDirect3DVertexBuffer9 *vertices = NULL;
    IDirect3DIndexBuffer9 *indices = NULL;
    IDirect3DVertexShader9 *vertexShader = NULL;
    IDirect3DPixelShader9 *geometryShader = NULL, *lightShader = NULL, *showShader = NULL;

    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    D3DCAPS9 caps = {0};
    OK(IDirect3D9_GetDeviceCaps(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, &caps));
    // Not the shader versions: our engine runs these shaders but claims no version, as it
    // lacks other parts of the model.
    CHECK(caps.NumSimultaneousRTs >= 2);
    CHECK((caps.ZCmpCaps & D3DPCMPCAPS_LESSEQUAL) && (caps.RasterCaps & D3DPRASTERCAPS_ZTEST));
    OK(IDirect3D9_CheckDeviceFormat(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8,
                                    D3DUSAGE_RENDERTARGET, D3DRTYPE_TEXTURE, D3DFMT_A8R8G8B8));
    OK(IDirect3D9_CheckDeviceFormat(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8,
                                    D3DUSAGE_DEPTHSTENCIL, D3DRTYPE_SURFACE, D3DFMT_D24S8));

    D3DPRESENT_PARAMETERS pp = {
        .BackBufferWidth = Width, .BackBufferHeight = Height, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = hwnd, .Windowed = TRUE
    };
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, hwnd,
                               D3DCREATE_HARDWARE_VERTEXPROCESSING, &pp, &device));
    CHECK(device);

    OK(createAttachments(device, &attachments));
    OK(IDirect3DDevice9_GetRenderTarget(device, 0, &backColor));
    OK(createGeometry(device, &vertices, &indices));
    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &vertexShader));
    OK(IDirect3DDevice9_CreatePixelShader(device, geometryCode, &geometryShader));
    OK(IDirect3DDevice9_CreatePixelShader(device, lightCode, &lightShader));
    OK(IDirect3DDevice9_CreatePixelShader(device, showCode, &showShader));

    OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    OK(IDirect3DDevice9_SetStreamSource(device, 0, vertices, 0, sizeof(Vertex)));
    OK(IDirect3DDevice9_SetIndices(device, indices));
    OK(IDirect3DDevice9_SetVertexShader(device, vertexShader));
    for (UINT i = 0; i < 2; ++i) {
        OK(IDirect3DDevice9_SetSamplerState(device, i, D3DSAMP_MINFILTER, D3DTEXF_POINT));
        OK(IDirect3DDevice9_SetSamplerState(device, i, D3DSAMP_MAGFILTER, D3DTEXF_POINT));
        OK(IDirect3DDevice9_SetSamplerState(device, i, D3DSAMP_MIPFILTER, D3DTEXF_NONE));
        OK(IDirect3DDevice9_SetSamplerState(device, i, D3DSAMP_ADDRESSU, D3DTADDRESS_CLAMP));
        OK(IDirect3DDevice9_SetSamplerState(device, i, D3DSAMP_ADDRESSV, D3DTADDRESS_CLAMP));
    }
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZWRITEENABLE, TRUE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZFUNC, D3DCMP_LESSEQUAL));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_CCW));

    // Target 1 starts out empty, unlike target 0, which can never be.
    CHECK(IDirect3DDevice9_GetRenderTarget(device, 1, &current) == D3DERR_NOTFOUND && !current);
    CHECK(FAILED(IDirect3DDevice9_SetRenderTarget(device, 0, NULL)));

    OK(IDirect3DDevice9_BeginScene(device));
    OK(drawSurfaces(device, &attachments, geometryShader, NULL, 0xff808080, firstSurfaces, COUNT(firstSurfaces)));
    OK(IDirect3DDevice9_GetRenderTarget(device, 1, &current));
    CHECK(current == attachments.colors[1]);
    IDirect3DSurface9_Release(current);
    current = NULL;
    OK(drawPanels(device, &attachments, backColor, lightShader, showShader, &firstLighting));
    OK(IDirect3DDevice9_EndScene(device));
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    OK(IDirect3DDevice9_BeginScene(device));
    OK(drawSurfaces(device, &attachments, geometryShader, &patch, 0xff40c080, secondSurfaces, COUNT(secondSurfaces)));
    OK(drawPanels(device, &attachments, backColor, lightShader, showShader, &secondLighting));
    OK(IDirect3DDevice9_EndScene(device));
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    // Unbind what was created, so that these releases are the last ones.
    for (UINT i = 0; i < 2; ++i) OK(IDirect3DDevice9_SetTexture(device, i, NULL));
    OK(IDirect3DDevice9_SetStreamSource(device, 0, NULL, 0, 0));
    OK(IDirect3DDevice9_SetIndices(device, NULL));
    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    IDirect3DSurface9_Release(backColor); // The device still holds this one.
    backColor = NULL;
    for (UINT i = 0; i < 2; ++i) {
        IDirect3DSurface9_Release(attachments.colors[i]); // Shares its count with the texture.
        attachments.colors[i] = NULL;
        DROP(IDirect3DTexture9, attachments.textures[i]);
    }
    DROP(IDirect3DSurface9, attachments.depth);
    DROP(IDirect3DPixelShader9, showShader);
    DROP(IDirect3DPixelShader9, lightShader);
    DROP(IDirect3DPixelShader9, geometryShader);
    DROP(IDirect3DVertexShader9, vertexShader);
    DROP(IDirect3DIndexBuffer9, indices);
    DROP(IDirect3DVertexBuffer9, vertices);
    // Still bound to the device, so its count is not checked.
    IDirect3DVertexDeclaration9_Release(declaration);
    declaration = NULL;
    DROP(IDirect3DDevice9, device);
    DROP(IDirect3D9, d3d);

done:
    FREE(IDirect3DSurface9, current);
    FREE(IDirect3DSurface9, backColor);
    for (UINT i = 0; i < 2; ++i) {
        FREE(IDirect3DSurface9, attachments.colors[i]);
        FREE(IDirect3DTexture9, attachments.textures[i]);
    }
    FREE(IDirect3DSurface9, attachments.depth);
    FREE(IDirect3DPixelShader9, showShader);
    FREE(IDirect3DPixelShader9, lightShader);
    FREE(IDirect3DPixelShader9, geometryShader);
    FREE(IDirect3DVertexShader9, vertexShader);
    FREE(IDirect3DVertexDeclaration9, declaration);
    FREE(IDirect3DIndexBuffer9, indices);
    FREE(IDirect3DVertexBuffer9, vertices);
    FREE(IDirect3DDevice9, device);
    FREE(IDirect3D9, d3d);
    return result;
}
