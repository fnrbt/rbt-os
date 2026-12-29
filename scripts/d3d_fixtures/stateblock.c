// State block, scissor and D24S8 consumer, written against the SDK's Direct3D 9 headers.
//
// PipelineTest returns 0, or the line of the first check that failed. It presents
// once and does not read pixels back; stateblock.json describes the frame:
//   x 37..140, y 29..117    0xd04020  first quad, depth .25
//   x 181..289, y 83..170   0x20a0e0  second quad, depth .5
//   x 43..117, y 139..181   0x40c060  scissored color clear, depth .6
//   elsewhere               0x102030  clear, depth .6
// White means that a stencil-only or rejected strip clear wrote color, cyan that the
// rejected scissored clear did, brown that a target and stencil clear did not. Yellow
// or magenta means that the depth test failed or a clear changed depth.
//
// Stencil testing, and stencil clears of only part of the target's area, are required
// to fail. That is this implementation's contract: a full Direct3D 9 runtime accepts
// them. Clearing stencil without depth or color, over the full area, has to work.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>

int PipelineTest(HWND hwnd);

enum { Width = 320, Height = 200, StencilClear = 0x5a };

typedef struct { float x, y, z, w; DWORD color; } Vertex;
typedef struct { Vertex base; float u, v; } TexturedVertex;

// What the state block records.
typedef struct { DWORD addressU, colorOp, colorArg1, fvf, scissorTest; RECT scissor; } Recorded;
// What it must leave alone.
typedef struct { DWORD addressV, colorArg2, zFunc; } Unrelated;

static const Recorded baseline = {
    D3DTADDRESS_WRAP, D3DTOP_MODULATE, D3DTA_TEXTURE, D3DFVF_XYZ | D3DFVF_DIFFUSE, FALSE, {0, 0, Width, Height}
};
static const Recorded first = {
    D3DTADDRESS_CLAMP, D3DTOP_SELECTARG1, D3DTA_DIFFUSE, D3DFVF_XYZRHW | D3DFVF_DIFFUSE, TRUE, {37, 29, 141, 118}
};
// Differs from both others, except that the scissor test has to stay on. Its color
// comes from COLORARG2, which the block does not hold.
static const Recorded second = {
    D3DTADDRESS_MIRROR, D3DTOP_SELECTARG2, D3DTA_CURRENT, D3DFVF_XYZRHW | D3DFVF_DIFFUSE | D3DFVF_TEX1, TRUE,
    {181, 83, 290, 171}
};

static const Unrelated whileRecording = {D3DTADDRESS_WRAP, D3DTA_TEXTURE, D3DCMP_LESSEQUAL};
static const Unrelated beforeCapture = {D3DTADDRESS_CLAMP, D3DTA_CURRENT, D3DCMP_LESS};
static const Unrelated afterCapture = {D3DTADDRESS_MIRROR, D3DTA_DIFFUSE, D3DCMP_LESSEQUAL};

static BOOL setRecorded(IDirect3DDevice9 *device, const Recorded *s)
{
    return SUCCEEDED(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_ADDRESSU, s->addressU)) &&
           SUCCEEDED(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_COLOROP, s->colorOp)) &&
           SUCCEEDED(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_COLORARG1, s->colorArg1)) &&
           SUCCEEDED(IDirect3DDevice9_SetFVF(device, s->fvf)) &&
           SUCCEEDED(IDirect3DDevice9_SetScissorRect(device, &s->scissor)) &&
           SUCCEEDED(IDirect3DDevice9_SetRenderState(device, D3DRS_SCISSORTESTENABLE, s->scissorTest));
}

static BOOL setUnrelated(IDirect3DDevice9 *device, const Unrelated *s)
{
    return SUCCEEDED(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_ADDRESSV, s->addressV)) &&
           SUCCEEDED(IDirect3DDevice9_SetTextureStageState(device, 0, D3DTSS_COLORARG2, s->colorArg2)) &&
           SUCCEEDED(IDirect3DDevice9_SetRenderState(device, D3DRS_ZFUNC, s->zFunc));
}

static BOOL hasRecorded(IDirect3DDevice9 *device, const Recorded *s)
{
    DWORD value;
    RECT rect;
    return SUCCEEDED(IDirect3DDevice9_GetSamplerState(device, 0, D3DSAMP_ADDRESSU, &value)) &&
           value == s->addressU &&
           SUCCEEDED(IDirect3DDevice9_GetTextureStageState(device, 0, D3DTSS_COLOROP, &value)) &&
           value == s->colorOp &&
           SUCCEEDED(IDirect3DDevice9_GetTextureStageState(device, 0, D3DTSS_COLORARG1, &value)) &&
           value == s->colorArg1 &&
           SUCCEEDED(IDirect3DDevice9_GetFVF(device, &value)) && value == s->fvf &&
           SUCCEEDED(IDirect3DDevice9_GetRenderState(device, D3DRS_SCISSORTESTENABLE, &value)) &&
           value == s->scissorTest &&
           SUCCEEDED(IDirect3DDevice9_GetScissorRect(device, &rect)) &&
           rect.left == s->scissor.left && rect.top == s->scissor.top &&
           rect.right == s->scissor.right && rect.bottom == s->scissor.bottom;
}

static BOOL hasUnrelated(IDirect3DDevice9 *device, const Unrelated *s)
{
    DWORD value;
    return SUCCEEDED(IDirect3DDevice9_GetSamplerState(device, 0, D3DSAMP_ADDRESSV, &value)) &&
           value == s->addressV &&
           SUCCEEDED(IDirect3DDevice9_GetTextureStageState(device, 0, D3DTSS_COLORARG2, &value)) &&
           value == s->colorArg2 &&
           SUCCEEDED(IDirect3DDevice9_GetRenderState(device, D3DRS_ZFUNC, &value)) && value == s->zFunc;
}

// Cover the whole target. Pixel centers are at integers, so the edges are at halves.
static HRESULT drawQuad(IDirect3DDevice9 *device, BOOL textured, float z, DWORD color)
{
    Vertex plain[4];
    TexturedVertex withUv[4];
    for (int i = 0; i < 4; ++i) {
        plain[i].x = (i & 1) ? Width - .5f : -.5f;
        plain[i].y = (i & 2) ? Height - .5f : -.5f;
        plain[i].z = z;
        plain[i].w = 1.f;
        plain[i].color = color;
        withUv[i].base = plain[i];
        withUv[i].u = (i & 1) ? 1.f : 0.f;
        withUv[i].v = (i & 2) ? 1.f : 0.f;
    }
    return textured ? IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2, withUv, sizeof withUv[0])
                    : IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2, plain, sizeof plain[0]);
}

// How a stencil clear of part of the area has to fail.
static BOOL clearRejected(HRESULT hr)
{
    return hr == D3DERR_INVALIDCALL || hr == D3DERR_NOTAVAILABLE;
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
    IDirect3DStateBlock9 *block = NULL;

    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    OK(IDirect3D9_CheckDeviceFormat(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8,
                                    D3DUSAGE_DEPTHSTENCIL, D3DRTYPE_SURFACE, D3DFMT_D24S8));
    OK(IDirect3D9_CheckDepthStencilMatch(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8,
                                         D3DFMT_X8R8G8B8, D3DFMT_D24S8));
    D3DPRESENT_PARAMETERS pp = {
        .BackBufferWidth = Width, .BackBufferHeight = Height, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = hwnd, .Windowed = TRUE,
        .EnableAutoDepthStencil = TRUE, .AutoDepthStencilFormat = D3DFMT_D24S8,
        .Flags = D3DPRESENTFLAG_DISCARD_DEPTHSTENCIL
    };
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, hwnd,
                               D3DCREATE_HARDWARE_VERTEXPROCESSING, &pp, &device));
    CHECK(device);

    OK(IDirect3DDevice9_SetTexture(device, 0, NULL));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_LIGHTING, FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_NONE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_TRUE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZWRITEENABLE, TRUE));
    CHECK(setRecorded(device, &baseline));
    CHECK(setUnrelated(device, &whileRecording));

    // The scissor test also clips Clear, so these have to happen while it is off. The
    // second replaces the first's color but not its depth; the third changes neither.
    const DWORD everything = D3DCLEAR_TARGET | D3DCLEAR_ZBUFFER | D3DCLEAR_STENCIL;
    OK(IDirect3DDevice9_Clear(device, 0, NULL, everything, 0xff604020, .6f, StencilClear));
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET | D3DCLEAR_STENCIL, 0xff102030, 1.f, 0));
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_STENCIL, 0xffffffff, 1.f, StencilClear));

    DWORD stencil = TRUE;
    CHECK(IDirect3DDevice9_SetRenderState(device, D3DRS_STENCILENABLE, TRUE) == D3DERR_INVALIDCALL);
    OK(IDirect3DDevice9_GetRenderState(device, D3DRS_STENCILENABLE, &stencil));
    CHECK(stencil == FALSE);

    // Partial by explicit rectangle. The strip lies between the two quads, where both
    // its color and its depth of 1 would show.
    const D3DRECT strip = {150, 20, 170, 180};
    CHECK(clearRejected(IDirect3DDevice9_Clear(device, 1, &strip, everything, 0xffffffff, 1.f, 0)));
    CHECK(hasRecorded(device, &baseline));
    CHECK(hasUnrelated(device, &whileRecording));

    // Partial by scissor alone, below the first quad: color is clipped, stencil rejected.
    const RECT clipped = {43, 139, 118, 182};
    OK(IDirect3DDevice9_SetScissorRect(device, &clipped));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_SCISSORTESTENABLE, TRUE));
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, 0xff40c060, 1.f, 0));
    CHECK(clearRejected(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET | D3DCLEAR_STENCIL,
                                               0xff00ffff, 1.f, 0)));
    CHECK(setRecorded(device, &baseline));

    // Recording does not touch the device's own state.
    OK(IDirect3DDevice9_BeginStateBlock(device));
    CHECK(setRecorded(device, &first));
    OK(IDirect3DDevice9_EndStateBlock(device, &block));
    CHECK(block);
    CHECK(hasRecorded(device, &baseline));
    CHECK(hasUnrelated(device, &whileRecording));

    OK(IDirect3DDevice9_BeginScene(device));
    CHECK(setUnrelated(device, &beforeCapture));
    OK(IDirect3DStateBlock9_Apply(block));
    CHECK(hasRecorded(device, &first));
    CHECK(hasUnrelated(device, &beforeCapture));
    OK(drawQuad(device, FALSE, .25f, 0xffd04020));
    OK(drawQuad(device, FALSE, .5f, 0xffffff00)); // behind the first

    // Capture refreshes only the states that the block recorded.
    CHECK(setRecorded(device, &second));
    OK(IDirect3DStateBlock9_Capture(block));
    CHECK(setRecorded(device, &baseline));
    CHECK(setUnrelated(device, &afterCapture));
    CHECK(hasRecorded(device, &baseline));
    OK(IDirect3DStateBlock9_Apply(block));
    CHECK(hasRecorded(device, &second));
    CHECK(hasUnrelated(device, &afterCapture));
    OK(drawQuad(device, TRUE, .5f, 0xff20a0e0));

    // Unclipped, but behind the cleared depth as well as both quads.
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_SCISSORTESTENABLE, FALSE));
    OK(drawQuad(device, TRUE, .8f, 0xffff00ff));
    OK(IDirect3DDevice9_EndScene(device));
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    DROP(IDirect3DStateBlock9, block);
    DROP(IDirect3DDevice9, device);
    DROP(IDirect3D9, d3d);

done:
    if (block) IDirect3DStateBlock9_Release(block);
    if (device) IDirect3DDevice9_Release(device);
    if (d3d) IDirect3D9_Release(d3d);
    return result;
}
