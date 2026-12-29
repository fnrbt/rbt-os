// Mip selection. Expected pixels are in mip.json.
//
// A 32x32 texture with four explicit levels, each one solid color. Every quad is
// 64x64 pixels and repeats the texture 2 * rate times, so on both axes
// du/dx * 32 = 2 * rate / 64 * 32 = rate texels per pixel and LOD = log2(rate).
// Whole-number LODs are .5 away from where POINT changes level.
//   y 20:  x 32 rate 1, level 0   x 128 rate 2, level 1    x 224 rate 4, level 2
//   y 116: x 32 rate 8, level 3   x 128 rate 16, LOD 4 clamps to level 3
//          x 224 rate 8 again, but MIPFILTER NONE keeps level 0
#include "fixture.h"

int PipelineTest(HWND hwnd)
{
    static const DWORD color[4] = {
        0xffc85028, 0xff28b464, 0xff3c64dc, 0xffdcc83c // (200,80,40) (40,180,100) (60,100,220) (220,200,60)
    };
    static const float rates[6] = {1.f, 2.f, 4.f, 8.f, 16.f, 8.f};
    int result = 0;
    Fixture f = {0};
    IDirect3DTexture9 *texture = NULL;
    Vertex vertices[6 * 4];
    for (int i = 0; i < 6; ++i)
        Rect(vertices + i * 4, 32 + i % 3 * 96, 20 + i / 3 * 96, 64, 64, 0.f, 0.f, 2.f * rates[i], 2.f * rates[i]);
    if ((result = Open(&f, hwnd, vertices, 6))) goto done;

    OK(IDirect3DDevice9_CreateTexture(f.device, 32, 32, 4, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, &texture, NULL));
    CHECK(IDirect3DTexture9_GetLevelCount(texture) == 4);
    for (int level = 0; level < 4; ++level) {
        const int size = 32 >> level;
        D3DLOCKED_RECT locked;
        OK(IDirect3DTexture9_LockRect(texture, (UINT)level, &locked, NULL, 0));
        CHECK(locked.pBits && locked.Pitch >= size * 4);
        for (int y = 0; y < size; ++y)
            for (int x = 0; x < size; ++x)
                ((DWORD *)((BYTE *)locked.pBits + y * locked.Pitch))[x] = color[level];
        OK(IDirect3DTexture9_UnlockRect(texture, (UINT)level));
    }
    OK(IDirect3DDevice9_SetTexture(f.device, 0, (IDirect3DBaseTexture9 *)texture));
    OK(IDirect3DDevice9_SetSamplerState(f.device, 0, D3DSAMP_ADDRESSU, D3DTADDRESS_WRAP));
    OK(IDirect3DDevice9_SetSamplerState(f.device, 0, D3DSAMP_ADDRESSV, D3DTADDRESS_WRAP));

    DWORD saved = 0, state = 0;
    OK(IDirect3DDevice9_GetSamplerState(f.device, 0, D3DSAMP_MIPFILTER, &saved));
    CHECK(saved == D3DTEXF_NONE);
    OK(IDirect3DDevice9_SetSamplerState(f.device, 0, D3DSAMP_MIPFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_GetSamplerState(f.device, 0, D3DSAMP_MIPFILTER, &state));
    CHECK(state == D3DTEXF_POINT);
    OK(Begin(&f));
    for (UINT i = 0; i < 5; ++i) OK(Draw(&f, i, unitScale, white));
    OK(IDirect3DDevice9_SetSamplerState(f.device, 0, D3DSAMP_MIPFILTER, saved));
    OK(IDirect3DDevice9_GetSamplerState(f.device, 0, D3DSAMP_MIPFILTER, &state));
    CHECK(state == saved);
    OK(Draw(&f, 5, unitScale, white));
    OK(End(&f));
    OK(IDirect3DDevice9_SetTexture(f.device, 0, NULL));

done:
    if (texture) IDirect3DTexture9_Release(texture);
    Close(&f);
    return result;
}
