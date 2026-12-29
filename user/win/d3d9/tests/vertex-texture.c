// Vertex texture consumer, written against the SDK's Direct3D 9 headers: vs_3_0 shaders that
// fetch with texldl from D3DVERTEXTEXTURESAMPLER0 to 3, next to a pixel shader with its own s0.
//
// "blit.sh vertex-texture" runs this program with Wine's builtin d3d9.dll and then with ours.
// Standard output belongs to the protocol of blit-submit.c, so all messages go to standard error.
//
// With PIPELINE_NATIVE, for scripts/d3d_diff/capture.sh, it needs no C runtime and leaves out only
// main, the messages and the readback. PipelineTest returns 0, or the line of the first check that
// failed. It draws one scene, and presents it once.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>
#ifndef PIPELINE_NATIVE
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#endif

int PipelineTest(HWND window);

enum { Width = 320, Height = 200, PanelWidth = 64, PanelHeight = 48 };
#define COUNT(a) (sizeof(a) / sizeof *(a))
#define VERTEX(n) ((DWORD)D3DVERTEXTEXTURESAMPLER0 + (n))

static IDirect3D9 *d3d;
static IDirect3DDevice9 *device;
#ifdef PIPELINE_NATIVE
static const BOOL builtin = FALSE;
#else
static BOOL builtin;
#endif

// Every function that can fail returns 0 or the line of the check. The program ends then, so
// nothing is cleaned up.
static int failure(int line, const char *what, HRESULT got, HRESULT wanted)
{
#ifdef PIPELINE_NATIVE
    (void)what, (void)got, (void)wanted;
#else
    fprintf(stderr, "vertex-texture.c:%d: %s: %s: got %08lx, want %08lx\n", line, builtin ? "builtin" : "ours", what,
            (DWORD)got, (DWORD)wanted);
#endif
    return line;
}
#define EXPECT(what, call, wanted) \
    do { \
        const HRESULT result_ = (call); \
        if (result_ != (wanted)) return failure(__LINE__, what, result_, wanted); \
    } while (0)
#define OK(call) EXPECT(#call, call, D3D_OK)
#define CHECK(condition) EXPECT(#condition, (condition) ? D3D_OK : E_FAIL, D3D_OK)
#define RUN(test) do { const int line_ = (test); if (line_) return line_; } while (0)

// --- shaders --------------------------------------------------------------------------------

// The variants below refer to the tokens by index.
static const DWORD vertexCode[] = {
    0xfffe0300,                                     //  0: vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,             //  1: dcl_position v0
    0x0200001f, 0x80000005, 0x900f0001,             //  4: dcl_texcoord v1
    0x0200001f, 0x80010005, 0x900f0002,             //  7: dcl_texcoord1 v2
    0x0200001f, 0x80020005, 0x900f0003,             // 10: dcl_texcoord2 v3
    0x0200001f, 0x90000000, 0xa00f0800,             // 13: dcl_2d s0
    0x0200001f, 0x90000000, 0xa00f0803,             // 16: dcl_2d s3
    0x0200001f, 0x80000000, 0xe00f0000,             // 19: dcl_position o0
    0x0200001f, 0x80000005, 0xe00f0001,             // 22: dcl_texcoord o1
    0x0200001f, 0x80010005, 0xe00f0002,             // 25: dcl_texcoord1 o2
    0x0200001f, 0x80020005, 0xe00f0003,             // 28: dcl_texcoord2 o3
    0x0300005f, 0x800f0000, 0x90e40002, 0xa0e40800, // 31: texldl r0, v2, s0
    0x0300005f, 0x800f0001, 0x90e40003, 0xa0e40803, // 35: texldl r1, v3, s3
    0x02000001, 0xe00f0000, 0x90e40000,             // 39: mov o0, v0
    0x02000001, 0xe00f0001, 0x90e40001,             // 42: mov o1, v1
    0x02000001, 0xe00f0002, 0x80e40000,             // 45: mov o2, r0
    0x02000001, 0xe00f0003, 0x80e40001,             // 48: mov o3, r1
    0x0000ffff                                      // 51: end
};

// A red texel of the pixel shader's texture shows the first vertex texel, a green one the second,
// a yellow one their sum, and a blue one blue.
static const DWORD pixelCode[] = {
    0xffff0300,                                                 // ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,                         // dcl_texcoord v0
    0x0200001f, 0x80010005, 0x900f0001,                         // dcl_texcoord1 v1
    0x0200001f, 0x80020005, 0x900f0002,                         // dcl_texcoord2 v2
    0x0200001f, 0x90000000, 0xa00f0800,                         // dcl_2d s0
    0x03000042, 0x800f0000, 0x90e40000, 0xa0e40800,             // texld r0, v0, s0
    0x03000005, 0x800f0001, 0x80000000, 0x90e40001,             // mul r1, r0.x, v1
    0x04000004, 0x800f0001, 0x80550000, 0x90e40002, 0x80e40001, // mad r1, r0.y, v2, r1
    0x04000004, 0x800f0800, 0x80aa0000, 0x80e40000, 0x80e40001, // mad oC0, r0.z, r0, r1
    0x0000ffff
};

// vertexCode with some tokens replaced, or a declaration removed.
struct Variant {
    const char *name;
    HRESULT wanted;
    struct { size_t at; DWORD was, now; } edits[4]; // now == 0: no edit
};
// Instead of a new token: remove the three tokens of the declaration that starts here.
#define REMOVE 0xffffffff

static const struct Variant middleSamplers = {
    "s1 and s2", D3D_OK,
    {{15, 0xa00f0800, 0xa00f0801}, {18, 0xa00f0803, 0xa00f0802},
     {34, 0xa0e40800, 0xa0e40801}, {38, 0xa0e40803, 0xa0e40802}}
};

static const struct Variant refused[] = {
    // Valid, but ours has only 2D textures.
    {"dcl_cube s0", D3DERR_NOTAVAILABLE, {{14, 0x90000000, 0x98000000}}},
    {"dcl_volume s3", D3DERR_NOTAVAILABLE, {{17, 0x90000000, 0xa0000000}}},
    // Malformed declarations
    {"dcl_2d s4 and its use", D3DERR_INVALIDCALL, {{18, 0xa00f0803, 0xa00f0804}, {38, 0xa0e40803, 0xa0e40804}}},
    {"dcl_2d s0 twice", D3DERR_INVALIDCALL, {{18, 0xa00f0803, 0xa00f0800}, {38, 0xa0e40803, 0xa0e40800}}},
    {"no dcl_2d s3", D3DERR_INVALIDCALL, {{16, 0x0200001f, REMOVE}}},
    {"no texture type", D3DERR_INVALIDCALL, {{14, 0x90000000, 0x80000000}}},
    {"reserved declaration bit", D3DERR_INVALIDCALL, {{14, 0x90000000, 0x90000001}}},
    {"partial sampler mask", D3DERR_INVALIDCALL, {{15, 0xa00f0800, 0xa0070800}}},
    // Malformed fetches
    {"texldl from undeclared s1", D3DERR_INVALIDCALL, {{38, 0xa0e40803, 0xa0e40801}}},
    {"texldl from s4", D3DERR_INVALIDCALL, {{38, 0xa0e40803, 0xa0e40804}}},
    {"texldl from c0", D3DERR_INVALIDCALL, {{34, 0xa0e40800, 0xa0e40000}}},
    {"texldl of length 2", D3DERR_INVALIDCALL, {{31, 0x0300005f, 0x0200005f}}},
    {"texldl without a write mask", D3DERR_INVALIDCALL, {{32, 0x800f0000, 0x80000000}}},
    {"texld", D3DERR_INVALIDCALL, {{31, 0x0300005f, 0x03000042}}}
};

static int createVariant(const struct Variant *variant, IDirect3DVertexShader9 **shader)
{
    DWORD code[COUNT(vertexCode)];
    for (size_t i = 0; i < COUNT(code); ++i) code[i] = vertexCode[i];
    for (size_t i = 0; i < COUNT(variant->edits); ++i) {
        const size_t at = variant->edits[i].at;
        if (!variant->edits[i].now) continue;
        CHECK(code[at] == variant->edits[i].was);
        if (variant->edits[i].now == REMOVE)
            for (size_t j = at; j + 3 < COUNT(code); ++j) code[j] = code[j + 3];
        else
            code[at] = variant->edits[i].now;
    }
    *shader = (void *)1;
    EXPECT(variant->name, IDirect3DDevice9_CreateVertexShader(device, code, shader), variant->wanted);
    CHECK(SUCCEEDED(variant->wanted) ? *shader && *shader != (void *)1 : !*shader);
    return 0;
}

// Wine need not validate, so this is for ours only.
static int testRefusedShaders(void)
{
    // Shader model 2 has neither vertex samplers nor texldl.
    static const DWORD declares2[] = {
        0xfffe0200,                         // vs_2_0
        0x0200001f, 0x80000000, 0x900f0000, // dcl_position v0
        0x0200001f, 0x90000000, 0xa00f0800, // dcl_2d s0
        0x02000001, 0xc00f0000, 0x90e40000, // mov oPos, v0
        0x0000ffff
    };
    static const DWORD fetches2[] = {
        0xfffe0200,                                     // vs_2_0
        0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
        0x0300005f, 0x800f0000, 0x90e40000, 0xa0e40800, // texldl r0, v0, s0
        0x02000001, 0xc00f0000, 0x90e40000,             // mov oPos, v0
        0x0000ffff
    };
    IDirect3DVertexShader9 *shader;
    for (size_t i = 0; i < COUNT(refused); ++i) RUN(createVariant(&refused[i], &shader));
    shader = (void *)1;
    EXPECT("vs_2_0 with dcl_2d", IDirect3DDevice9_CreateVertexShader(device, declares2, &shader), D3DERR_INVALIDCALL);
    CHECK(!shader);
    shader = (void *)1;
    EXPECT("vs_2_0 with texldl", IDirect3DDevice9_CreateVertexShader(device, fetches2, &shader), D3DERR_INVALIDCALL);
    CHECK(!shader);
    return 0;
}

// --- textures and sampler states ------------------------------------------------------------

#define RED 0xffff0000
#define GREEN 0xff00ff00
#define BLUE 0xff0000ff
#define YELLOW 0xffffff00
#define MAGENTA 0xffff00ff
#define CYAN 0xff00ffff

// Top left, top right, bottom left, bottom right. No two textures have the same color in the same
// place, so that a draw with the wrong one shows.
static const D3DCOLOR texelsA[4] = {MAGENTA, CYAN, GREEN, RED};
static const D3DCOLOR texelsB[4] = {CYAN, YELLOW, RED, MAGENTA};
static const D3DCOLOR changedA[4] = {BLUE, MAGENTA, CYAN, GREEN};
static const D3DCOLOR texelsP[4] = {RED, GREEN, BLUE, YELLOW}; // P and Q are for the pixel shader.
static const D3DCOLOR texelsQ[4] = {GREEN, RED, YELLOW, BLUE};

static int fill(IDirect3DTexture9 *texture, const D3DCOLOR *texels)
{
    D3DLOCKED_RECT locked = {0};
    OK(IDirect3DTexture9_LockRect(texture, 0, &locked, NULL, 0));
    CHECK(locked.pBits && locked.Pitch >= 8);
    for (int i = 0; i < 4; ++i) ((D3DCOLOR *)((BYTE *)locked.pBits + (i >> 1) * locked.Pitch))[i & 1] = texels[i];
    OK(IDirect3DTexture9_UnlockRect(texture, 0));
    return 0;
}

static int createTexture(const D3DCOLOR *texels, IDirect3DTexture9 **texture)
{
    OK(IDirect3DDevice9_CreateTexture(device, 2, 2, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, texture, NULL));
    CHECK(*texture);
    return fill(*texture, texels);
}

static int setTexture(DWORD stage, IDirect3DTexture9 *texture)
{
    OK(IDirect3DDevice9_SetTexture(device, stage, (IDirect3DBaseTexture9 *)texture));
    return 0;
}

// The application holds this many references to the texture. The device's do not count.
static int checkBound(DWORD stage, IDirect3DTexture9 *wanted, ULONG references)
{
    IDirect3DBaseTexture9 *bound = (void *)1;
    OK(IDirect3DDevice9_GetTexture(device, stage, &bound));
    CHECK(bound == (IDirect3DBaseTexture9 *)wanted);
    if (bound) CHECK(IDirect3DBaseTexture9_Release(bound) == references);
    return 0;
}

static int setSampler(DWORD stage, D3DSAMPLERSTATETYPE type, DWORD value)
{
    OK(IDirect3DDevice9_SetSamplerState(device, stage, type, value));
    return 0;
}

static int checkSampler(DWORD stage, D3DSAMPLERSTATETYPE type, DWORD wanted)
{
    DWORD value = ~wanted;
    OK(IDirect3DDevice9_GetSamplerState(device, stage, type, &value));
    CHECK(value == wanted);
    return 0;
}

// The state of a new device, and of one after Reset.
static int checkDefaults(void)
{
    for (DWORD i = 0; i < 8; ++i) {
        const DWORD stage = i < 4 ? i : VERTEX(i - 4);
        RUN(checkBound(stage, NULL, 0));
        RUN(checkSampler(stage, D3DSAMP_ADDRESSU, D3DTADDRESS_WRAP));
        RUN(checkSampler(stage, D3DSAMP_ADDRESSV, D3DTADDRESS_WRAP));
        RUN(checkSampler(stage, D3DSAMP_MINFILTER, D3DTEXF_POINT));
        RUN(checkSampler(stage, D3DSAMP_MAGFILTER, D3DTEXF_POINT));
        RUN(checkSampler(stage, D3DSAMP_MIPFILTER, D3DTEXF_NONE));
    }
    return 0;
}

// Pixel stage n and vertex stage n share nothing.
static int testIndependence(IDirect3DTexture9 *const textures[4])
{
    static const DWORD vertex[4] = {D3DTADDRESS_CLAMP, D3DTADDRESS_MIRROR, D3DTADDRESS_WRAP, D3DTADDRESS_CLAMP};
    static const DWORD pixel[4] = {D3DTADDRESS_MIRROR, D3DTADDRESS_CLAMP, D3DTADDRESS_CLAMP, D3DTADDRESS_WRAP};
    for (DWORD i = 0; i < 4; ++i) {
        RUN(setTexture(i, textures[3 - i]));
        RUN(setTexture(VERTEX(i), textures[i]));
        RUN(setSampler(i, D3DSAMP_ADDRESSU, pixel[i]));
        RUN(setSampler(VERTEX(i), D3DSAMP_ADDRESSU, vertex[i]));
    }
    for (DWORD i = 0; i < 4; ++i) {
        RUN(checkBound(i, textures[3 - i], 1));
        RUN(checkBound(VERTEX(i), textures[i], 1));
        RUN(checkSampler(i, D3DSAMP_ADDRESSU, pixel[i]));
        RUN(checkSampler(VERTEX(i), D3DSAMP_ADDRESSU, vertex[i]));
        RUN(checkSampler(VERTEX(i), D3DSAMP_ADDRESSV, D3DTADDRESS_WRAP));
    }
    for (DWORD i = 0; i < 4; ++i) {
        RUN(setTexture(VERTEX(i), NULL));
        RUN(checkBound(VERTEX(i), NULL, 0));
        RUN(checkBound(i, textures[3 - i], 1));
    }
    for (DWORD i = 0; i < 4; ++i) RUN(setTexture(i, NULL));
    return 0;
}

static int setAddresses(DWORD first, DWORD last)
{
    RUN(setSampler(VERTEX(0), D3DSAMP_ADDRESSU, first));
    return setSampler(VERTEX(3), D3DSAMP_ADDRESSU, last);
}

static int checkAddresses(DWORD first, DWORD last)
{
    RUN(checkSampler(VERTEX(0), D3DSAMP_ADDRESSU, first));
    RUN(checkSampler(VERTEX(3), D3DSAMP_ADDRESSU, last));
    // Never in the block
    RUN(checkSampler(VERTEX(0), D3DSAMP_ADDRESSV, D3DTADDRESS_CLAMP));
    RUN(checkSampler(VERTEX(1), D3DSAMP_ADDRESSU, D3DTADDRESS_CLAMP));
    RUN(checkSampler(0, D3DSAMP_ADDRESSU, D3DTADDRESS_CLAMP));
    return checkSampler(3, D3DSAMP_ADDRESSU, D3DTADDRESS_CLAMP);
}

// Expects D3DTADDRESS_CLAMP everywhere, and leaves it so but for s3, which wraps. The block is left
// with the opposite: s0 wraps and s3 clamps.
static int testStateBlock(IDirect3DStateBlock9 **block)
{
    OK(IDirect3DDevice9_BeginStateBlock(device));
    RUN(setAddresses(D3DTADDRESS_MIRROR, D3DTADDRESS_WRAP));
    OK(IDirect3DDevice9_EndStateBlock(device, block));
    CHECK(*block);
    RUN(checkAddresses(D3DTADDRESS_CLAMP, D3DTADDRESS_CLAMP)); // Recording changes only the block.
    OK(IDirect3DStateBlock9_Apply(*block));
    RUN(checkAddresses(D3DTADDRESS_MIRROR, D3DTADDRESS_WRAP));

    RUN(setAddresses(D3DTADDRESS_WRAP, D3DTADDRESS_CLAMP));
    OK(IDirect3DStateBlock9_Capture(*block));
    RUN(setAddresses(D3DTADDRESS_CLAMP, D3DTADDRESS_WRAP));
    return checkAddresses(D3DTADDRESS_CLAMP, D3DTADDRESS_WRAP);
}

// --- drawing --------------------------------------------------------------------------------

typedef struct { float position[4], pixel[4], first[4], second[4]; } Vertex;

static int panelLeft(int panel) { return 16 + panel % 4 * 76; }
static int panelTop(int panel) { return 12 + panel / 4 * 64; }

// All vertices of a panel fetch at the same two places, with an explicit LOD of 0 in w. Pixel centers
// are at integers, and the edges at an integer plus a quarter, so that no center is on an edge or
// between two texels of the pixel shader's texture.
static int drawAt(int panel, float firstU, float firstV, float secondU, float secondV)
{
    static const int corners[6] = {0, 1, 2, 2, 1, 3};
    Vertex vertices[6];
    for (int i = 0; i < 6; ++i) {
        const int right = corners[i] & 1, bottom = corners[i] >> 1;
        const float x = (float)(panelLeft(panel) + right * PanelWidth) - .75f;
        const float y = (float)(panelTop(panel) + bottom * PanelHeight) - .75f;
        vertices[i] = (Vertex){
            {2.f * x / Width - 1.f, 1.f - 2.f * y / Height, .5f, 1.f}, {(float)right, (float)bottom, 0.f, 1.f},
            {firstU, firstV, 0.f, 0.f}, {secondU, secondV, 0.f, 0.f}
        };
    }
    OK(IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLELIST, 2, vertices, sizeof *vertices));
    return 0;
}

// Fetch at the centers of these two texels.
static int drawTexels(int panel, int first, int second)
{
    return drawAt(panel, .25f + .5f * (float)(first & 1), .25f + .5f * (float)(first >> 1),
                  .25f + .5f * (float)(second & 1), .25f + .5f * (float)(second >> 1));
}

struct Scene {
    IDirect3DVertexShader9 *outer, *middle; // They fetch from s0 and s3, and from s1 and s2.
    IDirect3DTexture9 *a, *b, *p, *q;
    IDirect3DStateBlock9 *block;
};

// One scene without a flush or readback until its end: no change may reach an earlier draw. The
// panels are numbered as in the expected frame below.
static int drawScene(struct Scene *s)
{
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, 0xff204060, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));
    RUN(setTexture(3, s->q)); // Neither stage's shader may read this.
    RUN(setTexture(0, s->p));
    RUN(setTexture(VERTEX(0), s->a));
    RUN(setTexture(VERTEX(3), s->b));
    RUN(drawTexels(0, 0, 1));
    RUN(drawTexels(1, 3, 0));

    // Swap the vertex textures, then change only the pixel shader's.
    RUN(setTexture(VERTEX(0), s->b));
    RUN(setTexture(VERTEX(3), s->a));
    RUN(drawTexels(2, 1, 3));
    RUN(setTexture(0, s->q));
    RUN(drawTexels(3, 2, 0));

    // One texture in both stages
    RUN(setTexture(VERTEX(0), s->q));
    RUN(setTexture(VERTEX(3), s->b));
    RUN(drawTexels(4, 3, 2));

    // Change a texture that earlier draws used, while it is bound, and then bind it elsewhere.
    RUN(setTexture(0, s->p));
    RUN(setTexture(VERTEX(0), s->a));
    RUN(fill(s->a, changedA));
    RUN(drawTexels(5, 1, 2));
    RUN(setTexture(VERTEX(0), s->b));
    RUN(setTexture(VERTEX(3), s->a));
    RUN(drawTexels(6, 3, 0));

    // Clamped, 1.25 is in the right texel, and wrapped, at the center of the left one. The block
    // exchanges the two samplers.
    RUN(checkAddresses(D3DTADDRESS_CLAMP, D3DTADDRESS_WRAP));
    RUN(drawAt(7, 1.25f, .25f, 1.25f, .25f));
    OK(IDirect3DStateBlock9_Apply(s->block));
    RUN(checkAddresses(D3DTADDRESS_WRAP, D3DTADDRESS_CLAMP));
    RUN(drawAt(8, 1.25f, .25f, 1.25f, .25f));

    // Without a texture, a fetch returns black.
    RUN(setTexture(VERTEX(3), NULL));
    RUN(drawTexels(9, 2, 0));

    // The other two samplers
    RUN(setTexture(VERTEX(1), s->q));
    RUN(setTexture(VERTEX(2), s->p));
    OK(IDirect3DDevice9_SetVertexShader(device, s->middle));
    RUN(drawTexels(10, 0, 3));
    OK(IDirect3DDevice9_SetVertexShader(device, s->outer));

    // The binding alone keeps a texture alive.
    IDirect3DTexture9 *const released = s->b;
    s->b = NULL;
    CHECK(IDirect3DTexture9_Release(released) == 0);
    RUN(checkBound(VERTEX(0), released, 0));
    RUN(setTexture(VERTEX(3), s->a));
    RUN(drawTexels(11, 3, 2));
    RUN(setTexture(VERTEX(0), NULL)); // This may destroy it, but not before the draw.
    OK(IDirect3DDevice9_EndScene(device));
    return 0;
}

#ifndef PIPELINE_NATIVE
// The panels' quarters: top left, top right, bottom left, bottom right. They are written out here,
// not computed, for the test to be independent of its input.
static const DWORD expected[][4] = {
    {0xff00ff, 0xffff00, 0x0000ff, 0xffffff}, //  0: A0, B1
    {0xff0000, 0x00ffff, 0x0000ff, 0xffffff}, //  1: A3, B0
    {0xffff00, 0xff0000, 0x0000ff, 0xffff00}, //  2: B1, A3
    {0xff00ff, 0xff0000, 0xff00ff, 0x0000ff}, //  3: B2, A0, through Q
    {0xff0000, 0x0000ff, 0xff00ff, 0x0000ff}, //  4: Q3, B2, through Q
    {0xff00ff, 0xff0000, 0x0000ff, 0xff00ff}, //  5: changed A1, B2
    {0xff00ff, 0x0000ff, 0x0000ff, 0xff00ff}, //  6: B3, changed A0
    {0xffff00, 0x0000ff, 0x0000ff, 0xffffff}, //  7: B1 clamped, changed A0 wrapped
    {0x00ffff, 0xff00ff, 0x0000ff, 0xffffff}, //  8: B0 wrapped, changed A1 clamped
    {0xff0000, 0x000000, 0x0000ff, 0xff0000}, //  9: B2, nothing
    {0x00ff00, 0xffff00, 0x0000ff, 0xffff00}, // 10: Q0, P3
    {0xff00ff, 0x00ffff, 0x0000ff, 0xffffff}  // 11: B3, changed A2
};

// Read the target back over different contents, and compare every pixel. The X byte is undefined.
static int verify(void)
{
    static DWORD want[Height][Width];
    IDirect3DSurface9 *back = NULL, *memory = NULL;
    D3DLOCKED_RECT locked = {0};
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) want[y][x] = 0x204060;
    for (int i = 0; i < (int)COUNT(expected); ++i)
        for (int y = 0; y < PanelHeight; ++y)
            for (int x = 0; x < PanelWidth; ++x)
                want[panelTop(i) + y][panelLeft(i) + x] =
                    expected[i][(y >= PanelHeight / 2) * 2 + (x >= PanelWidth / 2)];

    OK(IDirect3DDevice9_GetBackBuffer(device, 0, 0, D3DBACKBUFFER_TYPE_MONO, &back));
    OK(IDirect3DDevice9_CreateOffscreenPlainSurface(device, Width, Height, D3DFMT_X8R8G8B8, D3DPOOL_SYSTEMMEM, &memory,
                                                    NULL));
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, 0));
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) ((DWORD *)((BYTE *)locked.pBits + y * locked.Pitch))[x] = ~want[y][x];
    OK(IDirect3DSurface9_UnlockRect(memory));
    OK(IDirect3DDevice9_GetRenderTargetData(device, back, memory));
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, D3DLOCK_READONLY));
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) {
            const DWORD got = ((const DWORD *)((const BYTE *)locked.pBits + y * locked.Pitch))[x] & 0xffffff;
            if (got == want[y][x]) continue;
            fprintf(stderr, "vertex-texture.c: %s: pixel %d,%d: got %06lx, want %06lx\n", builtin ? "builtin" : "ours",
                    x, y, got, want[y][x]);
            return __LINE__;
        }
    OK(IDirect3DSurface9_UnlockRect(memory));
    IDirect3DSurface9_Release(memory);
    IDirect3DSurface9_Release(back); // The swap chain owns it.
    return 0;
}
#endif

// --- device ---------------------------------------------------------------------------------

static D3DPRESENT_PARAMETERS parameters(HWND window)
{
    return (D3DPRESENT_PARAMETERS){
        .BackBufferWidth = Width, .BackBufferHeight = Height, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = window, .Windowed = TRUE
    };
}

static int setStates(void)
{
    for (DWORD i = 0; i < 8; ++i) {
        const DWORD stage = i < 4 ? i : VERTEX(i - 4);
        RUN(setSampler(stage, D3DSAMP_ADDRESSU, D3DTADDRESS_CLAMP));
        RUN(setSampler(stage, D3DSAMP_ADDRESSV, D3DTADDRESS_CLAMP));
        RUN(setSampler(stage, D3DSAMP_MINFILTER, D3DTEXF_POINT));
        RUN(setSampler(stage, D3DSAMP_MAGFILTER, D3DTEXF_POINT));
        RUN(setSampler(stage, D3DSAMP_MIPFILTER, D3DTEXF_NONE));
    }
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_NONE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, FALSE));
    return 0;
}

// Reset unbinds the textures and restores the sampler states of both stages, but managed textures
// survive it.
static int testReset(HWND window, IDirect3DTexture9 *a, IDirect3DTexture9 *p)
{
    RUN(setTexture(0, p));
    RUN(setTexture(VERTEX(0), a));
    RUN(setTexture(VERTEX(3), p));
    RUN(setAddresses(D3DTADDRESS_MIRROR, D3DTADDRESS_CLAMP));
    RUN(setSampler(VERTEX(3), D3DSAMP_MINFILTER, D3DTEXF_LINEAR));
    D3DPRESENT_PARAMETERS pp = parameters(window);
    OK(IDirect3DDevice9_Reset(device, &pp));
    RUN(checkDefaults());
    RUN(setTexture(VERTEX(3), a));
    RUN(checkBound(VERTEX(3), a, 1));
    return setTexture(VERTEX(3), NULL);
}

int PipelineTest(HWND window)
{
    static const D3DVERTEXELEMENT9 elements[] = {
        {0, 0, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
        {0, 16, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_TEXCOORD, 0},
        {0, 32, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_TEXCOORD, 1},
        {0, 48, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_TEXCOORD, 2},
        D3DDECL_END()
    };
    IDirect3DVertexDeclaration9 *declaration = NULL;
    IDirect3DPixelShader9 *pixel = NULL;
    struct Scene scene = {0};

    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    D3DPRESENT_PARAMETERS pp = parameters(window);
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, window, D3DCREATE_HARDWARE_VERTEXPROCESSING,
                               &pp, &device));
    CHECK(device);
    RUN(checkDefaults());
    if (!builtin) RUN(testRefusedShaders());

    RUN(createTexture(texelsA, &scene.a));
    RUN(createTexture(texelsB, &scene.b));
    RUN(createTexture(texelsP, &scene.p));
    RUN(createTexture(texelsQ, &scene.q));
    IDirect3DTexture9 *const textures[4] = {scene.a, scene.b, scene.p, scene.q};
    RUN(testIndependence(textures));
    RUN(setStates());
    RUN(testStateBlock(&scene.block));

    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &scene.outer));
    RUN(createVariant(&middleSamplers, &scene.middle));
    OK(IDirect3DDevice9_CreatePixelShader(device, pixelCode, &pixel));
    OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    OK(IDirect3DDevice9_SetVertexShader(device, scene.outer));
    OK(IDirect3DDevice9_SetPixelShader(device, pixel));
    RUN(drawScene(&scene));
#ifndef PIPELINE_NATIVE
    RUN(verify()); // Present discards the contents.
#endif
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    CHECK(IDirect3DPixelShader9_Release(pixel) == 0);
    CHECK(IDirect3DVertexShader9_Release(scene.middle) == 0);
    CHECK(IDirect3DVertexShader9_Release(scene.outer) == 0);
    IDirect3DVertexDeclaration9_Release(declaration); // still bound
    CHECK(IDirect3DStateBlock9_Release(scene.block) == 0);
    RUN(testReset(window, scene.a, scene.p));
    CHECK(IDirect3DTexture9_Release(scene.a) == 0);
    CHECK(IDirect3DTexture9_Release(scene.p) == 0);
    CHECK(IDirect3DTexture9_Release(scene.q) == 0);
    CHECK(IDirect3DDevice9_Release(device) == 0);
    CHECK(IDirect3D9_Release(d3d) == 0);
    return 0;
}

#ifndef PIPELINE_NATIVE
int main(void)
{
    const char *overrides = getenv("WINEDLLOVERRIDES");
    builtin = overrides && strstr(overrides, "d3d9=b");
    if (!builtin && !(overrides && strstr(overrides, "d3d9=n"))) {
        fprintf(stderr, "vertex-texture.c: WINEDLLOVERRIDES must select a d3d9.dll\n");
        return 1;
    }
    const HWND window = CreateWindowW(L"STATIC", L"vertex-texture", WS_POPUP, 0, 0, Width, Height, NULL, NULL,
                                      GetModuleHandleW(NULL), NULL);
    if (!window) {
        fprintf(stderr, "vertex-texture.c: no window\n");
        return 1;
    }
    if (PipelineTest(window)) return 1; // It has said why.
    return DestroyWindow(window) ? 0 : 1;
}
#endif
