// Render a scene in half floats, below 0 and above 1, then expose and tone-map it: a
// Shader Model 3 consumer written against the SDK's Direct3D 9 headers.
//
// PipelineTest returns 0, or the line of the first check that failed. It presents two
// 320x200 X8R8G8B8 frames and does not read pixels back.
//
// The scene is a 64x64 A16B16G16R16F texture. Frame 1 draws it, with alpha and additive
// blending. Frame 2 only blends more into it, so it must have survived the first Present.
// Each frame shows it on the back buffer in panels, filtered linearly, through
//   e = max(exposure * scene + base, 0),  color = min(e, slope * e + lift)
//
// Frame 1, cleared to 101820:
//   x  16..143, y 36..162   exposed: 0 is gray 64, and 32 levels are one unit
//   x 176..303, y 36..162   the same, but compressed above level 96 (scene value 1)
// Frame 2, cleared to 201018:
//   x   8..135, y  8..134   shadows: only what is below 0, negated
//   x 184..311, y  8..134   highlights: only what is above 2
//   x 128..191, y 136..198  half the exposure, compressed, at one pixel per texel
//
// A target that clamped to 0..1 would lose the shadows and highlights panels entirely.
// In frame 1's left panel it would turn the sky from (32,96,160) to (64,96,96).
//
// No pixel depends on how a renderer rounds:
//   - Scene values are multiples of 1/2 in frame 1 and of 1/4 in frame 2, blending
//     included, and less than 16 in magnitude.
//   - The large panels are two pixels per texel, so the filter's weights are 1/4 and 3/4.
//     Filtered values are multiples of 1/32, then 1/64: exact even in half floats, and
//     with weights of only 8 bits.
//   - Exposure makes these multiples of 1/2 level, or of 1 level, and base adds 1/4. A
//     slope of 1/4 leaves multiples of 1/8 plus 1/16. So every level is at least 1/16
//     from a rounding tie, far more than the error of interpolating coordinates.
//   - The filter is continuous, so it does not matter which side of a texel center a
//     coordinate falls on. Addresses clamp, so there is no border.
//   - Edges are half way between pixel centers, and no center is on a quad's diagonal.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>

int PipelineTest(HWND hwnd);

enum { Width = 320, Height = 200, SceneSide = 64 };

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
static const DWORD lightCode[] = {
    0xffff0300,                         // ps_3_0
    0x02000001, 0x800f0800, 0xa0e40000, // mov oC0, c0
    0x0000ffff
};
// c0 is the exposure, c1 the base, and c2 {slope, lift, 0, 1}.
static const DWORD toneCode[] = {
    0xffff0300,                                                 // ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,                         // dcl_texcoord v0
    0x0200001f, 0x90000000, 0xa00f0800,                         // dcl_2d s0
    0x03000042, 0x800f0000, 0x90e40000, 0xa0e40800,             // texld r0, v0, s0
    0x04000004, 0x800f0000, 0x80e40000, 0xa0e40000, 0xa0e40001, // mad r0, r0, c0, c1
    0x0300000b, 0x800f0000, 0x80e40000, 0xa0aa0002,             // max r0, r0, c2.z
    0x04000004, 0x800f0001, 0x80e40000, 0xa0000002, 0xa0550002, // mad r1, r0, c2.x, c2.y
    0x0300000a, 0x800f0000, 0x80e40000, 0x80e40001,             // min r0, r0, r1
    0x02000001, 0x80080000, 0xa0ff0002,                         // mov r0.w, c2.w
    0x02000001, 0x800f0800, 0x80e40000,                         // mov oC0, r0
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

typedef enum { Opaque, Mix, Add } Blending;
typedef struct { Rect rect; Blending blending; float color[4]; } Light;

// Over a clear to 0, 0, 0, 1. The last seven rows stay clear.
static const Light firstLights[] = {
    {{0, 0, 64, 21}, Opaque, {-1.f, 1.f, 3.f, 1.f}},    // sky
    {{40, 4, 15, 14}, Opaque, {7.f, 5.f, 2.f, 1.f}},    // sun
    {{0, 42, 64, 15}, Opaque, {1.f, 3.f, -2.f, 1.f}},   // ground
    {{8, 10, 12, 39}, Opaque, {4.f, -2.f, 6.f, 1.f}},   // column
    {{27, 29, 2, 3}, Opaque, {9.f, 8.f, 7.f, 1.f}},     // spark, seen through the glass
    {{16, 16, 32, 31}, Mix, {-3.f, 5.f, 1.f, .5f}},     // glass
    {{35, 34, 24, 21}, Add, {1.5f, -2.5f, 3.f, 0.f}}    // lamp, which also removes green
};
static const Light secondLights[] = {
    {{4, 25, 56, 5}, Add, {2.f, -1.5f, -2.f, 0.f}},     // flare
    {{21, 3, 17, 56}, Mix, {-2.f, 3.5f, 5.f, .5f}}      // veil
};

// Exposure and base are in levels of 1/255, except that every base is 1/4 too high.
typedef struct { Rect rect; float exposure, base; BOOL compress; } Panel;

static const Panel firstPanels[] = {
    {{16, 36, 128, 127}, 32.f, 64.25f, FALSE},
    {{176, 36, 128, 127}, 32.f, 64.25f, TRUE}
};
static const Panel secondPanels[] = {
    {{8, 8, 128, 127}, -64.f, .25f, FALSE},
    {{184, 8, 128, 127}, 32.f, -63.75f, FALSE},
    {{128, 136, 64, 63}, 16.f, 64.25f, TRUE}
};

#define COUNT(array) (sizeof(array) / sizeof *(array))
#define TRY(call) do { const HRESULT status = (call); if (FAILED(status)) return status; } while (0)
#define CHECK(condition) do { if (!(condition)) { result = __LINE__; goto done; } } while (0)
#define OK(call) CHECK(SUCCEEDED(call))
// Release an object that nothing else holds.
#define DROP(type, object) \
    do { type *held = (object); (object) = NULL; CHECK(type##_Release(held) == 0); } while (0)
#define FREE(type, object) do { if (object) type##_Release(object); } while (0)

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
static HRESULT draw(IDirect3DDevice9 *device, const Rect *rect, int targetWidth, int targetHeight)
{
    const float width = (float)targetWidth, height = (float)targetHeight;
    const float columns = (float)rect->width, rows = (float)rect->height;
    const float left = (float)rect->left - .5f, top = (float)rect->top - .5f;
    const float constants[3][4] = {
        {columns / width, rows / height, 0.f, 1.f},
        {(2.f * left + columns) / width - 1.f, 1.f - (2.f * top + rows) / height, .5f, 0.f},
        {1.f, rows / columns, 1.f, 1.f}
    };
    TRY(IDirect3DDevice9_SetVertexShaderConstantF(device, 0, constants[0], 3));
    return IDirect3DDevice9_DrawIndexedPrimitive(device, D3DPT_TRIANGLELIST, 0, 0, 4, 0, 2);
}

// Blend lights into the scene. Its texture must be unbound before it becomes the target.
static HRESULT drawLights(IDirect3DDevice9 *device, IDirect3DSurface9 *scene, IDirect3DPixelShader9 *shader,
                          BOOL clear, const Light *lights, UINT count)
{
    TRY(IDirect3DDevice9_SetTexture(device, 0, NULL));
    TRY(IDirect3DDevice9_SetRenderTarget(device, 0, scene)); // And the viewport, to all of it
    if (clear) TRY(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, 0xff000000, 1.f, 0));
    TRY(IDirect3DDevice9_SetPixelShader(device, shader));
    for (UINT i = 0; i < count; ++i) {
        const BOOL mix = lights[i].blending == Mix;
        TRY(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, lights[i].blending != Opaque));
        TRY(IDirect3DDevice9_SetRenderState(device, D3DRS_SRCBLEND, mix ? D3DBLEND_SRCALPHA : D3DBLEND_ONE));
        TRY(IDirect3DDevice9_SetRenderState(device, D3DRS_DESTBLEND, mix ? D3DBLEND_INVSRCALPHA : D3DBLEND_ONE));
        TRY(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, lights[i].color, 1));
        TRY(draw(device, &lights[i].rect, SceneSide, SceneSide));
    }
    return IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, FALSE);
}

// Show the scene. The target must be replaced before its texture is bound.
static HRESULT drawPanels(IDirect3DDevice9 *device, IDirect3DSurface9 *back, IDirect3DTexture9 *scene,
                          IDirect3DPixelShader9 *shader, D3DCOLOR clear, const Panel *panels, UINT count)
{
    TRY(IDirect3DDevice9_SetRenderTarget(device, 0, back));
    TRY(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, clear, 1.f, 0));
    TRY(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)scene));
    TRY(IDirect3DDevice9_SetPixelShader(device, shader));
    for (UINT i = 0; i < count; ++i) {
        const float exposure = panels[i].exposure / 255.f, base = panels[i].base / 255.f;
        // The compressed line meets the other one at level 96.
        const float slope = panels[i].compress ? .25f : 1.f, lift = panels[i].compress ? 72.f / 255.f : 0.f;
        const float constants[3][4] = {
            {exposure, exposure, exposure, 0.f}, {base, base, base, 1.f}, {slope, lift, 0.f, 1.f}
        };
        TRY(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, constants[0], 3));
        TRY(draw(device, &panels[i].rect, Width, Height));
    }
    return D3D_OK;
}

int PipelineTest(HWND hwnd)
{
    static const DWORD usages[] = {
        D3DUSAGE_RENDERTARGET, D3DUSAGE_QUERY_FILTER, D3DUSAGE_RENDERTARGET | D3DUSAGE_QUERY_FILTER,
        D3DUSAGE_RENDERTARGET | D3DUSAGE_QUERY_POSTPIXELSHADER_BLENDING
    };
    static const DWORD filters = D3DPTFILTERCAPS_MINFLINEAR | D3DPTFILTERCAPS_MAGFLINEAR;
    static const DWORD sources = D3DPBLENDCAPS_ONE | D3DPBLENDCAPS_SRCALPHA;
    static const DWORD destinations = D3DPBLENDCAPS_ONE | D3DPBLENDCAPS_INVSRCALPHA;
    int result = 0;
    IDirect3D9 *d3d = NULL;
    IDirect3DDevice9 *device = NULL;
    IDirect3DTexture9 *scene = NULL;
    IDirect3DSurface9 *sceneColor = NULL, *backColor = NULL;
    IDirect3DVertexDeclaration9 *declaration = NULL;
    IDirect3DVertexBuffer9 *vertices = NULL;
    IDirect3DIndexBuffer9 *indices = NULL;
    IDirect3DVertexShader9 *vertexShader = NULL;
    IDirect3DPixelShader9 *lightShader = NULL, *toneShader = NULL;

    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    D3DCAPS9 caps = {0};
    OK(IDirect3D9_GetDeviceCaps(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, &caps));
    // Not the shader versions: our engine runs these shaders but claims no version, as it
    // lacks other parts of the model.
    CHECK((caps.TextureFilterCaps & filters) == filters);
    CHECK((caps.SrcBlendCaps & sources) == sources);
    CHECK((caps.DestBlendCaps & destinations) == destinations);
    // As a texture: a target, filtered, and blended into.
    for (UINT i = 0; i < COUNT(usages); ++i)
        OK(IDirect3D9_CheckDeviceFormat(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8, usages[i],
                                        D3DRTYPE_TEXTURE, D3DFMT_A16B16G16R16F));

    D3DPRESENT_PARAMETERS pp = {
        .BackBufferWidth = Width, .BackBufferHeight = Height, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = hwnd, .Windowed = TRUE
    };
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, hwnd,
                               D3DCREATE_HARDWARE_VERTEXPROCESSING, &pp, &device));
    CHECK(device);

    OK(IDirect3DDevice9_CreateTexture(device, SceneSide, SceneSide, 1, D3DUSAGE_RENDERTARGET,
                                      D3DFMT_A16B16G16R16F, D3DPOOL_DEFAULT, &scene, NULL));
    D3DSURFACE_DESC desc = {0};
    OK(IDirect3DTexture9_GetLevelDesc(scene, 0, &desc));
    CHECK(desc.Format == D3DFMT_A16B16G16R16F && desc.Usage == D3DUSAGE_RENDERTARGET &&
          desc.Pool == D3DPOOL_DEFAULT && desc.Width == SceneSide && desc.Height == SceneSide);
    OK(IDirect3DTexture9_GetSurfaceLevel(scene, 0, &sceneColor));
    OK(IDirect3DDevice9_GetRenderTarget(device, 0, &backColor));
    OK(createGeometry(device, &vertices, &indices));
    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &vertexShader));
    OK(IDirect3DDevice9_CreatePixelShader(device, lightCode, &lightShader));
    OK(IDirect3DDevice9_CreatePixelShader(device, toneCode, &toneShader));

    OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    OK(IDirect3DDevice9_SetStreamSource(device, 0, vertices, 0, sizeof(Vertex)));
    OK(IDirect3DDevice9_SetIndices(device, indices));
    OK(IDirect3DDevice9_SetVertexShader(device, vertexShader));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MINFILTER, D3DTEXF_LINEAR));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAGFILTER, D3DTEXF_LINEAR));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MIPFILTER, D3DTEXF_NONE));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_ADDRESSU, D3DTADDRESS_CLAMP));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_ADDRESSV, D3DTADDRESS_CLAMP));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_CCW));

    OK(IDirect3DDevice9_BeginScene(device));
    OK(drawLights(device, sceneColor, lightShader, TRUE, firstLights, COUNT(firstLights)));
    OK(drawPanels(device, backColor, scene, toneShader, 0xff101820, firstPanels, COUNT(firstPanels)));
    OK(IDirect3DDevice9_EndScene(device));
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    OK(IDirect3DDevice9_BeginScene(device));
    OK(drawLights(device, sceneColor, lightShader, FALSE, secondLights, COUNT(secondLights)));
    OK(drawPanels(device, backColor, scene, toneShader, 0xff201018, secondPanels, COUNT(secondPanels)));
    OK(IDirect3DDevice9_EndScene(device));
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    // Unbind what was created, so that these releases are the last ones.
    OK(IDirect3DDevice9_SetTexture(device, 0, NULL));
    OK(IDirect3DDevice9_SetStreamSource(device, 0, NULL, 0, 0));
    OK(IDirect3DDevice9_SetIndices(device, NULL));
    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    IDirect3DSurface9_Release(backColor); // The device still holds this one.
    backColor = NULL;
    IDirect3DSurface9_Release(sceneColor); // Shares its count with the texture.
    sceneColor = NULL;
    DROP(IDirect3DTexture9, scene);
    DROP(IDirect3DPixelShader9, toneShader);
    DROP(IDirect3DPixelShader9, lightShader);
    DROP(IDirect3DVertexShader9, vertexShader);
    DROP(IDirect3DIndexBuffer9, indices);
    DROP(IDirect3DVertexBuffer9, vertices);
    // Still bound to the device, so its count is not checked.
    IDirect3DVertexDeclaration9_Release(declaration);
    declaration = NULL;
    DROP(IDirect3DDevice9, device);
    DROP(IDirect3D9, d3d);

done:
    FREE(IDirect3DSurface9, backColor);
    FREE(IDirect3DSurface9, sceneColor);
    FREE(IDirect3DTexture9, scene);
    FREE(IDirect3DPixelShader9, toneShader);
    FREE(IDirect3DPixelShader9, lightShader);
    FREE(IDirect3DVertexShader9, vertexShader);
    FREE(IDirect3DVertexDeclaration9, declaration);
    FREE(IDirect3DIndexBuffer9, indices);
    FREE(IDirect3DVertexBuffer9, vertices);
    FREE(IDirect3DDevice9, device);
    FREE(IDirect3D9, d3d);
    return result;
}
