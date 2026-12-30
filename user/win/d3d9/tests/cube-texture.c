// Cube texture consumer, written against the SDK's Direct3D 9 headers: ps_2_0 and ps_3_0 shaders
// that add a texel of a cube texture at s0, on all six faces, to that of a 2D texture at s1. A variant
// of the ps_3_0 shader exchanges red and blue of the cube's texel with a swizzle on s0.
//
// "blit.sh cube-texture" runs this program with Wine's builtin d3d9.dll and then with ours. Both must
// give the same exact A8R8G8B8 pixels. There is no skip for a DLL without cube sampling: it fails.
// Only draws that ours must refuse are for ours alone: those with a texture of the wrong type, which
// Direct3D leaves undefined, and those with bindings or states that ours does not support.
//
// Each of the 3 pixel shaders draws one frame of 7 rows by 30 cells: 5 directions for each face. All
// rows are drawn before the only readback, so no later change may reach an earlier row. Standard output belongs
// to the protocol of blit-submit.c, so all messages go to standard error. All pixels of a frame are
// logged before any of them can fail the program.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

enum { Edge = 8, Faces = 6, Directions = 5, Columns = Faces * Directions };
// Cells of 4x4 pixels, 8 apart. Width and height are powers of two for exact clip coordinates.
enum { Width = 256, Height = 64, Pitch = 8, Margin = 2, CellSize = 4 };
enum Row { Fresh, Warm, Second, Back, Changed, AfterFlat, AfterCube, Rows };
#define COUNT(a) (sizeof(a) / sizeof *(a))

static IDirect3D9 *d3d;
static IDirect3DDevice9 *device;
static BOOL builtin;
static const char *current = "start"; // The pixel shader, for messages
static BOOL swizzled;                 // Whether it samples the cube with .zyxw

static const char *dll(void) { return builtin ? "builtin" : "ours"; }

static void expect(int line, const char *what, HRESULT got, HRESULT wanted)
{
    if (got == wanted) return;
    fprintf(stderr, "cube-texture.c:%d: %s: %s: %s: got %08lx, want %08lx\n", line, dll(), current, what, (DWORD)got,
            (DWORD)wanted);
    exit(1);
}
#define EXPECT(call, wanted) expect(__LINE__, #call, (call), (wanted))
#define OK(call) EXPECT(call, D3D_OK)
#define CHECK(condition) expect(__LINE__, #condition, (condition) ? D3D_OK : E_FAIL, D3D_OK)

// --- shaders --------------------------------------------------------------------------------

static const DWORD vertexCode2[] = {
    0xfffe0200,                                     // vs_2_0
    0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
    0x0200001f, 0x80000005, 0x900f0001,             // dcl_texcoord v1
    0x02000001, 0xc00f0000, 0x90e40000,             // mov oPos, v0
    0x02000001, 0xe00f0000, 0x90e40001,             // mov oT0, v1
    0x0000ffff                                      // end
};
static const DWORD pixelCode2[] = {
    0xffff0200,                                     // ps_2_0
    0x0200001f, 0x80000000, 0xb00f0000,             // dcl t0
    0x0200001f, 0x98000000, 0xa00f0800,             // dcl_cube s0
    0x0200001f, 0x90000000, 0xa00f0801,             // dcl_2d s1
    0x03000042, 0x800f0000, 0xb0e40000, 0xa0e40800, // texld r0, t0, s0
    0x03000042, 0x800f0001, 0xb0e40000, 0xa0e40801, // texld r1, t0, s1
    0x03000002, 0x800f0000, 0x80e40000, 0x80e40001, // add r0, r0, r1
    0x02000001, 0x800f0800, 0x80e40000,             // mov oC0, r0
    0x0000ffff                                      // end
};
static const DWORD vertexCode3[] = {
    0xfffe0300,                                     // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,             // dcl_position v0
    0x0200001f, 0x80000005, 0x900f0001,             // dcl_texcoord v1
    0x0200001f, 0x80000000, 0xe00f0000,             // dcl_position o0
    0x0200001f, 0x80000005, 0xe00f0001,             // dcl_texcoord o1
    0x02000001, 0xe00f0000, 0x90e40000,             // mov o0, v0
    0x02000001, 0xe00f0001, 0x90e40001,             // mov o1, v1
    0x0000ffff                                      // end
};
static const DWORD pixelCode3[] = {
    0xffff0300,                                     // ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,             // dcl_texcoord v0
    0x0200001f, 0x98000000, 0xa00f0800,             // dcl_cube s0
    0x0200001f, 0x90000000, 0xa00f0801,             // dcl_2d s1
    0x03000042, 0x800f0000, 0x90e40000, 0xa0e40800, // texld r0, v0, s0
    0x03000042, 0x800f0001, 0x90e40000, 0xa0e40801, // texld r1, v0, s1
    0x03000002, 0x800f0000, 0x80e40000, 0x80e40001, // add r0, r0, r1
    0x02000001, 0x800f0800, 0x80e40000,             // mov oC0, r0
    0x0000ffff                                      // end
};
enum { CubeSampler3 = 13 }; // Index of the s0 operand of texld in pixelCode3

// --- colors---------------------------------------------------------------------------------

// Channels are in the order of D3DCOLOR's bytes: blue, green, red, alpha. Each has a block of 40
// values for each face, in another order in each channel. In a block, the texels of cube A have the
// first 17 values and those of cube B the same plus 20. A channel cannot tell all 64 texels of a face
// apart, but it does tell the sampled ones, and blue and green together identify every texel.
static DWORD texel(BOOL second, int face, int x, int y)
{
    static const int factors[4][2] = {{1, 8}, {8, 1}, {3, 7}, {7, 3}};
    DWORD color = 0;
    for (int i = 0; i < 4; ++i)
        color |= (DWORD)(40 * ((face + i) % Faces) + (factors[i][0] * x + factors[i][1] * y) % 17 + (second ? 20 : 0))
                 << i * 8;
    return color;
}

static const DWORD tintA = 0x03050709, tintB = 0x0508060c;
static const DWORD background = 0xa5102030;

// One texel of cube A is changed after the first rows. In each channel, the new value is the 18th of
// the block of its face, which no other texel has.
enum { ChangedFace = D3DCUBEMAP_FACE_NEGATIVE_Y, ChangedX = 1, ChangedY = 2 };
static const DWORD changedTexel = 0x11d9b189;

static DWORD texelA(BOOL changed, int face, int x, int y)
{
    return changed && face == ChangedFace && x == ChangedX && y == ChangedY ? changedTexel : texel(FALSE, face, x, y);
}

// What the pixel shaders do. The swizzle is on the cube's color only. No channel may saturate.
static DWORD addTint(DWORD color, DWORD tint)
{
    DWORD sum = 0;
    if (swizzled) color = (color & 0xff00ff00) | (color >> 16 & 255) | (color & 255) << 16;
    for (int i = 0; i < 32; i += 8) {
        const DWORD channel = (color >> i & 255) + (tint >> i & 255);
        CHECK(channel <= 255);
        sum |= channel << i;
    }
    return sum;
}

// --- directions -----------------------------------------------------------------------------

static const char *const faceNames[Faces] = {"+X", "-X", "+Y", "-Y", "+Z", "-Z"}; // As D3DCUBEMAP_FACES

// The first is the axis itself, between the middle texels: point sampling takes the one at 4, 4. The
// others are at the centers of texels, one in each quarter of the face. Length must not matter.
static const struct { int x, y; float scale; } directions[Directions] = {
    {4, 4, 1.f}, {1, 2, 1.f}, {6, 1, 2.f}, {2, 6, .5f}, {5, 5, 1.f}
};

static void getDirection(int face, int i, float out[4])
{
    const float u = i ? 2.f * ((float)directions[i].x + .5f) / Edge - 1.f : 0.f;
    const float v = i ? 2.f * ((float)directions[i].y + .5f) / Edge - 1.f : 0.f;
    const float vectors[Faces][3] = {
        {1.f, -v, -u}, {-1.f, -v, u}, {u, 1.f, v}, {u, -1.f, -v}, {u, -v, 1.f}, {-u, -v, -1.f}
    };
    for (int j = 0; j < 3; ++j) out[j] = vectors[face][j] * directions[i].scale;
    out[3] = 1.f; // Not used by the shaders
}

// No two of the results that the frame can show may agree in any channel.
static void checkColors(void)
{
    BOOL seen[4][256] = {0};
    for (int i = 0; i <= 2 * Columns; ++i) {
        const BOOL second = i >= Columns;
        const int face = i % Columns / Directions, x = directions[i % Directions].x, y = directions[i % Directions].y;
        const DWORD color = i == 2 * Columns ? addTint(changedTexel, tintA)
                                             : addTint(texel(second, face, x, y), second ? tintB : tintA);
        for (int j = 0; j < 4; ++j) {
            CHECK(!seen[j][color >> j * 8 & 255]);
            seen[j][color >> j * 8 & 255] = TRUE;
        }
    }
}

// --- textures -------------------------------------------------------------------------------

static void checkDesc(const D3DSURFACE_DESC *desc, UINT edge)
{
    CHECK(desc->Format == D3DFMT_A8R8G8B8 && desc->Type == D3DRTYPE_SURFACE);
    CHECK(desc->Usage == 0 && desc->Pool == D3DPOOL_MANAGED);
    CHECK(desc->MultiSampleType == D3DMULTISAMPLE_NONE);
    CHECK(desc->Width == edge && desc->Height == edge);
}

static IDirect3DCubeTexture9 *createCube(BOOL second)
{
    IDirect3DCubeTexture9 *cube = NULL;
    D3DSURFACE_DESC desc;
    OK(IDirect3DDevice9_CreateCubeTexture(device, Edge, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, &cube, NULL));
    CHECK(cube);
    CHECK(IDirect3DCubeTexture9_GetType(cube) == D3DRTYPE_CUBETEXTURE);
    CHECK(IDirect3DCubeTexture9_GetLevelCount(cube) == 1);
    OK(IDirect3DCubeTexture9_GetLevelDesc(cube, 0, &desc));
    checkDesc(&desc, Edge);
    for (int face = 0; face < Faces; ++face) {
        D3DLOCKED_RECT locked = {0};
        OK(IDirect3DCubeTexture9_LockRect(cube, (D3DCUBEMAP_FACES)face, 0, &locked, NULL, 0));
        CHECK(locked.pBits && locked.Pitch >= Edge * 4);
        for (int y = 0; y < Edge; ++y)
            for (int x = 0; x < Edge; ++x)
                ((DWORD *)((BYTE *)locked.pBits + y * locked.Pitch))[x] = texel(second, face, x, y);
        OK(IDirect3DCubeTexture9_UnlockRect(cube, (D3DCUBEMAP_FACES)face, 0));
    }
    return cube;
}

// Read all faces of cube A as the application sees them.
static void checkCubeA(IDirect3DCubeTexture9 *cube, BOOL changed)
{
    for (int face = 0; face < Faces; ++face) {
        D3DLOCKED_RECT locked = {0};
        OK(IDirect3DCubeTexture9_LockRect(cube, (D3DCUBEMAP_FACES)face, 0, &locked, NULL, D3DLOCK_READONLY));
        CHECK(locked.pBits && locked.Pitch >= Edge * 4);
        for (int y = 0; y < Edge; ++y)
            for (int x = 0; x < Edge; ++x)
                CHECK(((const DWORD *)((const BYTE *)locked.pBits + y * locked.Pitch))[x] ==
                      texelA(changed, face, x, y));
        OK(IDirect3DCubeTexture9_UnlockRect(cube, (D3DCUBEMAP_FACES)face, 0));
    }
}

static void changeCubeA(IDirect3DCubeTexture9 *cube)
{
    const RECT rect = {ChangedX, ChangedY, ChangedX + 1, ChangedY + 1};
    D3DLOCKED_RECT locked = {0};
    OK(IDirect3DCubeTexture9_LockRect(cube, (D3DCUBEMAP_FACES)ChangedFace, 0, &locked, &rect, 0));
    CHECK(locked.pBits);
    *(DWORD *)locked.pBits = changedTexel; // The pointer is to the corner of the rectangle.
    OK(IDirect3DCubeTexture9_UnlockRect(cube, (D3DCUBEMAP_FACES)ChangedFace, 0));
}

static IDirect3DTexture9 *createTint(DWORD color)
{
    IDirect3DTexture9 *tint = NULL;
    D3DSURFACE_DESC desc;
    D3DLOCKED_RECT locked = {0};
    OK(IDirect3DDevice9_CreateTexture(device, 1, 1, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, &tint, NULL));
    CHECK(tint);
    CHECK(IDirect3DTexture9_GetType(tint) == D3DRTYPE_TEXTURE);
    CHECK(IDirect3DTexture9_GetLevelCount(tint) == 1);
    OK(IDirect3DTexture9_GetLevelDesc(tint, 0, &desc));
    checkDesc(&desc, 1);
    OK(IDirect3DTexture9_LockRect(tint, 0, &locked, NULL, 0));
    CHECK(locked.pBits && locked.Pitch >= 4);
    *(DWORD *)locked.pBits = color;
    OK(IDirect3DTexture9_UnlockRect(tint, 0));
    return tint;
}

// The device must return what was bound. The caller holds the only reference that counts.
static void setTexture(DWORD stage, IDirect3DBaseTexture9 *texture)
{
    IDirect3DBaseTexture9 *bound = (void *)1;
    OK(IDirect3DDevice9_SetTexture(device, stage, texture));
    OK(IDirect3DDevice9_GetTexture(device, stage, &bound));
    CHECK(bound == texture);
    if (!bound) return;
    CHECK(IDirect3DBaseTexture9_GetType(bound) == IDirect3DBaseTexture9_GetType(texture));
    CHECK(IDirect3DBaseTexture9_Release(bound) == 1);
}

// --- drawing --------------------------------------------------------------------------------

typedef struct { float position[4], direction[4]; } Vertex;

static const char *const rowNames[Rows] = {
    [Fresh] = "A, fresh", [Warm] = "A, unchanged", [Second] = "B, second tint", [Back] = "A, again",
    [Changed] = "A, one texel of -Y changed", [AfterFlat] = "A, after a 2D texture at s0",
    [AfterCube] = "A, after a cube texture at s1"
};
static DWORD want[Height][Width];

// All vertices have the same direction. Pixel centers are at integers. Edges are at halves, so that
// no center is on one.
static void setQuad(Vertex vertices[6], int left, int top, int right, int bottom, const float direction[4])
{
    static const int corners[6] = {0, 1, 2, 2, 1, 3};
    for (int i = 0; i < 6; ++i) {
        const float x = (float)(corners[i] & 1 ? right : left) - .5f, y = (float)(corners[i] & 2 ? bottom : top) - .5f;
        vertices[i] = (Vertex){
            {2.f * x / Width - 1.f, 1.f - 2.f * y / Height, .5f, 1.f},
            {direction[0], direction[1], direction[2], direction[3]}
        };
    }
}

// Validate the bindings, draw all cells of a row with them, and note what it must show.
static void drawRow(enum Row row)
{
    static Vertex vertices[Columns][6];
    DWORD passes = 0xdeadbeef;
    for (int i = 0; i < Columns; ++i) {
        const int face = i / Directions, left = i * Pitch + Margin, top = (int)row * Pitch + Margin;
        const int x = directions[i % Directions].x, y = directions[i % Directions].y;
        const DWORD color = row == Second ? addTint(texel(TRUE, face, x, y), tintB)
                                          : addTint(texelA(row >= Changed, face, x, y), tintA);
        float direction[4];
        getDirection(face, i % Directions, direction);
        setQuad(vertices[i], left, top, left + CellSize, top + CellSize, direction);
        for (int v = top; v < top + CellSize; ++v)
            for (int u = left; u < left + CellSize; ++u) want[v][u] = color;
    }
    const HRESULT valid = IDirect3DDevice9_ValidateDevice(device, &passes);
    fprintf(stderr, "cube-texture.c: %s: %s: %s: ValidateDevice %08lx, passes %08lx\n", dll(), current, rowNames[row],
            (DWORD)valid, passes);
    OK(valid);
    CHECK(passes == 1);
    OK(IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLELIST, 2 * Columns, vertices, sizeof **vertices));
}

// Ours must report what is wrong now and refuse to draw: if it does draw, this covers the whole frame.
// Wine does not check, so its result is only logged, and it gets no such draw.
static void testRefusal(const char *what, HRESULT wantValid, HRESULT wantDrawn)
{
    static const float axis[4] = {1.f, 0.f, 0.f, 1.f};
    Vertex vertices[6];
    DWORD passes = 0xdeadbeef;
    const HRESULT valid = IDirect3DDevice9_ValidateDevice(device, &passes);
    fprintf(stderr, "cube-texture.c: %s: %s: %s: ValidateDevice %08lx, passes %08lx\n", dll(), current, what,
            (DWORD)valid, passes);
    if (builtin) return;
    EXPECT(valid, wantValid);
    CHECK(passes == 0xdeadbeef);
    setQuad(vertices, 0, 0, Width, Height, axis);
    const HRESULT drawn = IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLELIST, 2, vertices, sizeof *vertices);
    fprintf(stderr, "cube-texture.c: %s: %s: %s: DrawPrimitiveUP %08lx\n", dll(), current, what, (DWORD)drawn);
    EXPECT(drawn, wantDrawn);
}

// Bind a texture of the wrong type. Then bind the right texture again, and draw a row.
static void testWrongType(DWORD stage, IDirect3DBaseTexture9 *wrong, IDirect3DBaseTexture9 *right, enum Row row)
{
    setTexture(stage, wrong);
    testRefusal(stage ? "wrong type at s1" : "wrong type at s0", D3DERR_WRONGTEXTUREFORMAT, D3DERR_NOTAVAILABLE);
    setTexture(stage, right);
    drawRow(row);
}

// All is restored: the next refusal must have its own reason.
static void checkRestored(void)
{
    DWORD passes = 0xdeadbeef;
    OK(IDirect3DDevice9_ValidateDevice(device, &passes));
    CHECK(passes == 1);
}

// What ours does not support at s0, where cube A is bound. This is not for Wine, which may draw it.
static void testUnsupported(IDirect3DCubeTexture9 *cubeA)
{
    static const struct { const char *what; D3DSAMPLERSTATETYPE state; DWORD wrong, right; } samplers[] = {
        {"linear MAGFILTER at s0", D3DSAMP_MAGFILTER, D3DTEXF_LINEAR, D3DTEXF_POINT},
        {"wrapped ADDRESSW at s0", D3DSAMP_ADDRESSW, D3DTADDRESS_WRAP, D3DTADDRESS_CLAMP}
    };
    IDirect3DBaseTexture9 *const a = (IDirect3DBaseTexture9 *)cubeA;
    IDirect3DCubeTexture9 *mipped = NULL;
    D3DLOCKED_RECT locked = {0};

    setTexture(0, NULL);
    testRefusal("no texture at s0", D3DERR_WRONGTEXTUREFORMAT, D3DERR_NOTAVAILABLE);
    setTexture(0, a);
    checkRestored();

    // Its texels are never set, as nothing may sample them.
    OK(IDirect3DDevice9_CreateCubeTexture(device, Edge, 2, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, &mipped, NULL));
    CHECK(mipped);
    CHECK(IDirect3DCubeTexture9_GetLevelCount(mipped) == 2);
    setTexture(0, (IDirect3DBaseTexture9 *)mipped);
    testRefusal("two levels at s0", D3DERR_WRONGTEXTUREFORMAT, D3DERR_NOTAVAILABLE);
    setTexture(0, a);
    CHECK(IDirect3DCubeTexture9_Release(mipped) == 0);
    checkRestored();

    for (size_t i = 0; i < COUNT(samplers); ++i) {
        OK(IDirect3DDevice9_SetSamplerState(device, 0, samplers[i].state, samplers[i].wrong));
        testRefusal(samplers[i].what, D3DERR_WRONGTEXTUREFORMAT, D3DERR_NOTAVAILABLE);
        OK(IDirect3DDevice9_SetSamplerState(device, 0, samplers[i].state, samplers[i].right));
        checkRestored();
    }

    // This lock is writable, but does not add a second dirty region.
    OK(IDirect3DCubeTexture9_LockRect(cubeA, D3DCUBEMAP_FACE_NEGATIVE_Z, 0, &locked, NULL, D3DLOCK_NO_DIRTY_UPDATE));
    CHECK(locked.pBits);
    testRefusal("locked face at s0", D3DERR_CONFLICTINGRENDERSTATE, D3DERR_INVALIDCALL);
    OK(IDirect3DCubeTexture9_UnlockRect(cubeA, D3DCUBEMAP_FACE_NEGATIVE_Z, 0));
    checkRestored();
}

// Read the target back over different contents, and compare every pixel. Log the results of all
// cells, and return the number of wrong pixels.
static int verify(IDirect3DSurface9 *target)
{
    static DWORD got[Height][Width];
    IDirect3DSurface9 *memory = NULL;
    D3DLOCKED_RECT locked = {0};
    int failures = 0, damaged = 0;
    OK(IDirect3DDevice9_CreateOffscreenPlainSurface(device, Width, Height, D3DFMT_A8R8G8B8, D3DPOOL_SYSTEMMEM, &memory,
                                                    NULL));
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, 0));
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) ((DWORD *)((BYTE *)locked.pBits + y * locked.Pitch))[x] = ~want[y][x];
    OK(IDirect3DSurface9_UnlockRect(memory));
    OK(IDirect3DDevice9_GetRenderTargetData(device, target, memory));
    OK(IDirect3DSurface9_LockRect(memory, &locked, NULL, D3DLOCK_READONLY));
    for (int y = 0; y < Height; ++y)
        memcpy(got[y], (const BYTE *)locked.pBits + y * locked.Pitch, sizeof got[y]);
    OK(IDirect3DSurface9_UnlockRect(memory));
    CHECK(IDirect3DSurface9_Release(memory) == 0);

    for (int row = 0; row < Rows; ++row)
        for (int face = 0; face < Faces; ++face) {
            DWORD colors[Directions]; // The first pixel of each cell
            int wrong = 0;
            for (int i = 0; i < Directions; ++i) {
                const int left = (face * Directions + i) * Pitch + Margin, top = row * Pitch + Margin;
                BOOL logged = FALSE;
                colors[i] = got[top][left];
                for (int y = top; y < top + CellSize; ++y)
                    for (int x = left; x < left + CellSize; ++x) {
                        if (got[y][x] == want[y][x]) continue;
                        ++wrong;
                        if (logged) continue;
                        logged = TRUE;
                        float direction[4];
                        getDirection(face, i, direction);
                        fprintf(stderr, "cube-texture.c: %s: %s: %s: %s texel %d,%d, direction %g,%g,%g: "
                                "pixel %d,%d: got %08lx, want %08lx\n", dll(), current, rowNames[row], faceNames[face],
                                directions[i].x, directions[i].y, direction[0], direction[1], direction[2], x, y,
                                got[y][x], want[y][x]);
                    }
            }
            failures += wrong;
            fprintf(stderr, "cube-texture.c: %s: %s: %s: %s: %08lx %08lx %08lx %08lx %08lx: %s\n", dll(), current,
                    rowNames[row], faceNames[face], colors[0], colors[1], colors[2], colors[3], colors[4],
                    wrong ? "FAIL" : "ok");
        }
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) {
            const int u = x % Pitch, v = y % Pitch;
            const BOOL inside = x / Pitch < Columns && y / Pitch < Rows && u >= Margin && u < Margin + CellSize &&
                                v >= Margin && v < Margin + CellSize;
            if (inside || got[y][x] == background) continue;
            if (!damaged++)
                fprintf(stderr, "cube-texture.c: %s: %s: first damaged pixel %d,%d: %08lx\n", dll(), current, x, y,
                        got[y][x]);
        }
    fprintf(stderr, "cube-texture.c: %s: %s: %d cells: %d wrong pixels; background %08lx: %d damaged pixels\n", dll(),
            current, Rows * Columns, failures, background, damaged);
    return failures + damaged;
}

// --- frames ---------------------------------------------------------------------------------

static void testFrame(const DWORD *vertexCode, const DWORD *pixelCode)
{
    IDirect3DSurface9 *back = NULL;
    IDirect3DVertexShader9 *vertex = NULL;
    IDirect3DPixelShader9 *pixel = NULL;
    D3DSURFACE_DESC desc;
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &vertex));
    OK(IDirect3DDevice9_CreatePixelShader(device, pixelCode, &pixel));
    CHECK(vertex && pixel);
    IDirect3DCubeTexture9 *const cubeA = createCube(FALSE), *const cubeB = createCube(TRUE);
    IDirect3DTexture9 *const flatA = createTint(tintA), *const flatB = createTint(tintB);
    IDirect3DBaseTexture9 *const a = (IDirect3DBaseTexture9 *)cubeA, *const b = (IDirect3DBaseTexture9 *)cubeB;
    IDirect3DBaseTexture9 *const first = (IDirect3DBaseTexture9 *)flatA, *const second = (IDirect3DBaseTexture9 *)flatB;
    checkCubeA(cubeA, FALSE);

    OK(IDirect3DDevice9_GetBackBuffer(device, 0, 0, D3DBACKBUFFER_TYPE_MONO, &back));
    OK(IDirect3DSurface9_GetDesc(back, &desc));
    CHECK(desc.Format == D3DFMT_A8R8G8B8 && desc.Width == Width && desc.Height == Height);
    OK(IDirect3DDevice9_SetVertexShader(device, vertex));
    OK(IDirect3DDevice9_SetPixelShader(device, pixel));
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) want[y][x] = background;

    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, background, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));
    setTexture(0, a);
    setTexture(1, first);
    drawRow(Fresh);
    drawRow(Warm);
    setTexture(0, b);
    setTexture(1, second);
    drawRow(Second);
    setTexture(0, a);
    setTexture(1, first);
    drawRow(Back);
    OK(IDirect3DDevice9_EndScene(device));

    // Nothing has asked for the results of the rows above, which must keep the old texel.
    changeCubeA(cubeA);
    OK(IDirect3DDevice9_BeginScene(device));
    drawRow(Changed);
    if (!builtin) testUnsupported(cubeA);
    testWrongType(0, first, a, AfterFlat);
    testWrongType(1, a, first, AfterCube);
    OK(IDirect3DDevice9_EndScene(device));

    const int failures = verify(back); // Present discards the contents.
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));
    CHECK(failures == 0);
    checkCubeA(cubeA, TRUE);

    setTexture(0, NULL);
    setTexture(1, NULL);
    OK(IDirect3DDevice9_SetVertexShader(device, NULL));
    OK(IDirect3DDevice9_SetPixelShader(device, NULL));
    CHECK(IDirect3DCubeTexture9_Release(cubeA) == 0);
    CHECK(IDirect3DCubeTexture9_Release(cubeB) == 0);
    CHECK(IDirect3DTexture9_Release(flatA) == 0);
    CHECK(IDirect3DTexture9_Release(flatB) == 0);
    CHECK(IDirect3DPixelShader9_Release(pixel) == 0);
    CHECK(IDirect3DVertexShader9_Release(vertex) == 0);
    IDirect3DSurface9_Release(back); // The swap chain owns it.
}

static void setStates(void)
{
    for (DWORD stage = 0; stage < 2; ++stage) {
        OK(IDirect3DDevice9_SetSamplerState(device, stage, D3DSAMP_ADDRESSU, D3DTADDRESS_CLAMP));
        OK(IDirect3DDevice9_SetSamplerState(device, stage, D3DSAMP_ADDRESSV, D3DTADDRESS_CLAMP));
        OK(IDirect3DDevice9_SetSamplerState(device, stage, D3DSAMP_ADDRESSW, D3DTADDRESS_CLAMP));
        OK(IDirect3DDevice9_SetSamplerState(device, stage, D3DSAMP_MINFILTER, D3DTEXF_POINT));
        OK(IDirect3DDevice9_SetSamplerState(device, stage, D3DSAMP_MAGFILTER, D3DTEXF_POINT));
        OK(IDirect3DDevice9_SetSamplerState(device, stage, D3DSAMP_MIPFILTER, D3DTEXF_NONE));
    }
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_NONE));
}

int main(void)
{
    static const D3DVERTEXELEMENT9 elements[] = {
        {0, offsetof(Vertex, position), D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
        {0, offsetof(Vertex, direction), D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_TEXCOORD, 0},
        D3DDECL_END()
    };
    static DWORD swizzledCode3[COUNT(pixelCode3)];
    static const struct { const char *name; const DWORD *vertex, *pixel; BOOL swizzled; } shaders[] = {
        {"ps_2_0", vertexCode2, pixelCode2, FALSE}, {"ps_3_0", vertexCode3, pixelCode3, FALSE},
        {"ps_3_0 .zyxw", vertexCode3, swizzledCode3, TRUE}
    };
    const char *overrides = getenv("WINEDLLOVERRIDES");
    builtin = overrides && strstr(overrides, "d3d9=b");
    CHECK(builtin || (overrides && strstr(overrides, "d3d9=n")));
    memcpy(swizzledCode3, pixelCode3, sizeof pixelCode3);
    CHECK(swizzledCode3[CubeSampler3] == 0xa0e40800); // s0
    swizzledCode3[CubeSampler3] = 0xa0c60800;         // s0.zyxw

    const HWND window = CreateWindowW(L"STATIC", L"cube-texture", WS_POPUP, 0, 0, Width, Height, NULL, NULL,
                                      GetModuleHandleW(NULL), NULL);
    CHECK(window);
    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    // Alpha is compared too, so the back buffer must have it.
    OK(IDirect3D9_CheckDeviceType(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, D3DFMT_X8R8G8B8, D3DFMT_A8R8G8B8, TRUE));
    D3DPRESENT_PARAMETERS pp = {
        .BackBufferWidth = Width, .BackBufferHeight = Height, .BackBufferFormat = D3DFMT_A8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = window, .Windowed = TRUE
    };
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, window, D3DCREATE_HARDWARE_VERTEXPROCESSING,
                               &pp, &device));
    CHECK(device);

    IDirect3DVertexDeclaration9 *declaration = NULL;
    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    setStates();
    for (size_t i = 0; i < COUNT(shaders); ++i) {
        current = shaders[i].name;
        swizzled = shaders[i].swizzled;
        checkColors();
        testFrame(shaders[i].vertex, shaders[i].pixel);
    }

    current = "release";
    IDirect3DVertexDeclaration9_Release(declaration); // still bound
    CHECK(IDirect3DDevice9_Release(device) == 0);
    CHECK(IDirect3D9_Release(d3d) == 0);
    CHECK(DestroyWindow(window));
    fprintf(stderr, "cube-texture.c: %s: all %d cells passed\n", dll(), (int)COUNT(shaders) * Rows * Columns);
    return 0;
}
