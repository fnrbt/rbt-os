// Constants, sampler addressing and DXT1. Expected pixels are in shading.json.
//
// Present 1: one quad drawn four times, moved and recolored only by constants.
//   scale  1, tint (1,1,1)       pixels 120..149, 70..89
//   scale -1, tint (.5,.25,.75)  pixels 171..200, 111..130, rotated 180 degrees
//   scale  3, tint (.25,.75,.5)  pixels 39..128, 9..68
//   scale -3, tint (.75,.5,.25)  pixels 192..281, 132..191, rotated 180 degrees
// Present 2: u and v run from -.5 to 1.5 over 96 pixels, so each half texture is 24.
//   U,V = wrap,wrap at x 12; clamp,clamp at x 112; wrap,clamp at x 212; y 52..147
// Present 3: an 8x8 DXT1 texture at 20 pixels per texel, pixels 80..239, 20..179.
#include "fixture.h"

static HRESULT Quadrants(IDirect3DDevice9 *device, IDirect3DTexture9 **texture)
{
    static const DWORD color[2][2] = {
        {0xffc86428, 0xff28a0dc}, // (200,100,40) (40,160,220)
        {0xff783cb4, 0xfff0c850}  // (120,60,180) (240,200,80)
    };
    D3DLOCKED_RECT locked;
    HRESULT hr = IDirect3DDevice9_CreateTexture(device, 4, 4, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED,
                                                texture, NULL);
    if (FAILED(hr) || FAILED(hr = IDirect3DTexture9_LockRect(*texture, 0, &locked, NULL, 0))) return hr;
    for (int y = 0; y < 4; ++y)
        for (int x = 0; x < 4; ++x)
            ((DWORD *)((BYTE *)locked.pBits + y * locked.Pitch))[x] = color[y / 2][x / 2];
    return IDirect3DTexture9_UnlockRect(*texture, 0);
}

static HRESULT Compressed(IDirect3DDevice9 *device, IDirect3DTexture9 **texture)
{
    // Two endpoints, then one byte of indices per row, leftmost texel in the low bits.
    typedef struct { WORD color[2]; BYTE rows[4]; } Block;
    static const Block blocks[2][2] = {
        {{{0xf800, 0x001f}, {0xe4, 0xe4, 0xe4, 0xe4}},  // Red to blue, columns 0 1 2 3.
         {{0xffe0, 0x07e0}, {0x00, 0x55, 0xaa, 0xff}}}, // Yellow to green, rows 0 1 2 3.
        {{{0x8298, 0x0000}, {0x00, 0xaa, 0xff, 0x00}},  // (132,81,198) to black, rows 0 2 3 0.
         {{0x001f, 0xffe0}, {0x24, 0x24, 0x24, 0x24}}}  // Three-color mode, columns 0 1 2 0.
    };
    D3DLOCKED_RECT locked;
    HRESULT hr = IDirect3DDevice9_CreateTexture(device, 8, 8, 1, 0, D3DFMT_DXT1, D3DPOOL_MANAGED,
                                                texture, NULL);
    if (FAILED(hr) || FAILED(hr = IDirect3DTexture9_LockRect(*texture, 0, &locked, NULL, 0))) return hr;
    for (int y = 0; y < 2; ++y)
        for (int x = 0; x < 2; ++x)
            ((Block *)((BYTE *)locked.pBits + y * locked.Pitch))[x] = blocks[y][x];
    return IDirect3DTexture9_UnlockRect(*texture, 0);
}

int PipelineTest(HWND hwnd)
{
    static const float scales[4][4] = {
        {1.f / 160.f, 1.f / 100.f, 1.f, 1.f}, {-1.f / 160.f, -1.f / 100.f, 1.f, 1.f},
        {3.f / 160.f, 3.f / 100.f, 1.f, 1.f}, {-3.f / 160.f, -3.f / 100.f, 1.f, 1.f}
    };
    static const float tints[4][4] = {
        {1.f, 1.f, 1.f, 1.f}, {.5f, .25f, .75f, 1.f}, {.25f, .75f, .5f, 1.f}, {.75f, .5f, .25f, 1.f}
    };
    int result = 0;
    Fixture f = {0};
    IDirect3DTexture9 *quadrants = NULL, *compressed = NULL;
    Vertex vertices[5 * 4];
    Rect(vertices, 120, 70, 30, 20, 0.f, 0.f, 1.f, 1.f);
    for (int i = 0; i < 3; ++i) Rect(vertices + 4 + i * 4, 12 + i * 100, 52, 96, 96, -.5f, -.5f, 1.5f, 1.5f);
    Rect(vertices + 16, 80, 20, 160, 160, 0.f, 0.f, 1.f, 1.f);
    if ((result = Open(&f, hwnd, vertices, 5))) goto done;
    OK(Quadrants(f.device, &quadrants));
    OK(Compressed(f.device, &compressed));

    OK(IDirect3DDevice9_SetTexture(f.device, 0, (IDirect3DBaseTexture9 *)quadrants));
    OK(Begin(&f));
    for (int i = 0; i < 4; ++i) OK(Draw(&f, 0, scales[i], tints[i]));
    OK(End(&f));

    DWORD savedU = 0, savedV = 0, state = 0;
    OK(IDirect3DDevice9_GetSamplerState(f.device, 0, D3DSAMP_ADDRESSU, &savedU));
    OK(IDirect3DDevice9_GetSamplerState(f.device, 0, D3DSAMP_ADDRESSV, &savedV));
    CHECK(savedU == D3DTADDRESS_WRAP && savedV == D3DTADDRESS_WRAP); // The defaults.
    OK(Begin(&f));
    OK(Draw(&f, 1, unitScale, white));
    OK(IDirect3DDevice9_SetSamplerState(f.device, 0, D3DSAMP_ADDRESSU, D3DTADDRESS_CLAMP));
    OK(IDirect3DDevice9_SetSamplerState(f.device, 0, D3DSAMP_ADDRESSV, D3DTADDRESS_CLAMP));
    OK(IDirect3DDevice9_GetSamplerState(f.device, 0, D3DSAMP_ADDRESSU, &state));
    CHECK(state == D3DTADDRESS_CLAMP);
    OK(Draw(&f, 2, unitScale, white));
    // Restoring U alone must leave V clamped.
    OK(IDirect3DDevice9_SetSamplerState(f.device, 0, D3DSAMP_ADDRESSU, savedU));
    OK(IDirect3DDevice9_GetSamplerState(f.device, 0, D3DSAMP_ADDRESSU, &state));
    CHECK(state == savedU);
    OK(IDirect3DDevice9_GetSamplerState(f.device, 0, D3DSAMP_ADDRESSV, &state));
    CHECK(state == D3DTADDRESS_CLAMP);
    OK(Draw(&f, 3, unitScale, white));
    OK(IDirect3DDevice9_SetSamplerState(f.device, 0, D3DSAMP_ADDRESSV, savedV));
    OK(IDirect3DDevice9_GetSamplerState(f.device, 0, D3DSAMP_ADDRESSV, &state));
    CHECK(state == savedV);
    OK(End(&f));

    OK(IDirect3DDevice9_SetTexture(f.device, 0, (IDirect3DBaseTexture9 *)compressed));
    OK(Begin(&f));
    OK(Draw(&f, 4, unitScale, white));
    OK(End(&f));
    OK(IDirect3DDevice9_SetTexture(f.device, 0, NULL));

done:
    if (compressed) IDirect3DTexture9_Release(compressed);
    if (quadrants) IDirect3DTexture9_Release(quadrants);
    Close(&f);
    return result;
}
