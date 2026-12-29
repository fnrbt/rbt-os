// A small game-like scene whose resources live across frames, written against the SDK's
// Direct3D 9 headers. It draws many objects from the same clean resources, then changes
// resources and state between draws that depend on them.
//
// PipelineTest returns 0, or the line of the first check that failed (see FAILED_LINE). Each
// of the three 320x200 X8R8G8B8 frames is read back and checked before its Present:
//   y 12..57     the run: 36 overlapping quads, each leaving its left half visible
//   y 72..127    five panels, which move one place to the right each frame:
//                  Dynamic   both halves drawn from buffers discarded in between
//                  Before    the detail texture, as the previous frame left it
//                  Switched  the base texture again
//                  After     the detail texture, after an edit of part of it
//                  Clipped   the base texture, scissored to the panel's middle
//   y 152..191   the grid: 400 quads in one draw, showing the edited detail texture
//   elsewhere    0x102030, the clear color. Nothing is ever drawn in x 0..6, y 0..6.
//
// All colors are exact: textures are point sampled, and tints are 0 or 1 in each channel.
//
// There are two guest programs, which import only d3d9, user32 and kernel32. Build either with
// -DFIXTURE_GUEST -include guest.h, and one of:
//   -DPIPELINE_KEY_ADVANCE  3 frames, all checked, each shown until Space is pressed
//   -DSCENE_TIMING          9 frames without keys or pauses, on the same device and resources.
//                           Only the first is read back and checked. The others have the same
//                           draws and event, and go straight to Present. Edit colors repeat
//                           every three frames.
//
// SCENE_CAPTURE, for Wine, also writes each of the 3 frames to a new file in the current
// directory, 0.bgra to 2.bgra: 320 * 200 BGRA pixels from the top down with an alpha of 255.
// It fails if the file exists. No other build does any file I/O.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>

int PipelineTest(HWND hwnd);

#ifdef SCENE_TIMING
#if defined(PIPELINE_KEY_ADVANCE) || defined(SCENE_CAPTURE)
#error "SCENE_TIMING excludes PIPELINE_KEY_ADVANCE and SCENE_CAPTURE"
#endif
enum { Frames = 9, CheckedFrames = 1 };
#else
enum { Frames = 3, CheckedFrames = Frames };
#endif

enum {
    Width = 320, Height = 200, EditColors = 3, QueryAttempts = 5000,
    TextureSide = 128, EditStart = 80, EditEnd = 112, // Inside the bottom right quadrant
    RunDraws = 36, RunLeft = 8, RunTop = 12, RunStep = 8, RunWidth = 2 * RunStep, RunHeight = 40,
    PanelLeft = 8, PanelTop = 72, PanelStep = 60, PanelSide = 56,
    GridColumns = 40, GridRows = 10, GridQuads = GridColumns * GridRows,
    GridLeft = 8, GridTop = 152, CellWidth = 7, CellHeight = 4,
    WholeTexture = -1, White = 7
};
enum { Dynamic, Before, Switched, After, Clipped, PanelCount };

// Without indices and with float4 inputs, the grid does not fit in 64 KiB.
_Static_assert(GridQuads * 6 * 2 * 16 > 65536, "the grid must exceed one 64 KiB chunk");

typedef struct { float x, y, z, w, u, v; } Vertex;

static const DWORD vertexCode[] = {
    0xfffe0300,                                                 // vs_3_0
    0x0200001f, 0x80000000, 0x900f0000,                         // dcl_position v0
    0x0200001f, 0x80000005, 0x900f0001,                         // dcl_texcoord v1
    0x0200001f, 0x80000000, 0xe00f0000,                         // dcl_position o0
    0x0200001f, 0x80000005, 0xe00f0001,                         // dcl_texcoord o1
    0x04000004, 0xe00f0000, 0x90e40000, 0xa0e40000, 0xa0e40001, // mad o0, v0, c0, c1
    0x02000001, 0xe00f0001, 0x90e40001,                         // mov o1, v1
    0x0000ffff
};
static const DWORD pixelCode[] = {
    0xffff0300,                                     // ps_3_0
    0x0200001f, 0x80000005, 0x900f0000,             // dcl_texcoord v0
    0x0200001f, 0x90000000, 0xa00f0800,             // dcl_2d s0
    0x03000042, 0x800f0000, 0x90e40000, 0xa0e40800, // texld r0, v0, s0
    0x03000005, 0x800f0800, 0x80e40000, 0xa0e40000, // mul oC0, r0, c0
    0x0000ffff
};

static const D3DVERTEXELEMENT9 elements[] = {
    {0, 0, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
    {0, 16, D3DDECLTYPE_FLOAT2, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_TEXCOORD, 0},
    D3DDECL_END()
};

// By quadrant: top left, top right, bottom left, bottom right.
static const DWORD baseColors[4] = {0xffffffff, 0xffff0000, 0xffffff00, 0xff0000ff};
static const DWORD detailColors[4] = {0xff00ff00, 0xffff00ff, 0xff00ffff, 0xffff8000};
// What each frame writes into the detail texture. It stays there until the next frame's edit.
static const DWORD editColors[EditColors] = {0xffff0080, 0xff80ff00, 0xff0080ff};
static DWORD editColor(int frame) { return editColors[frame % EditColors]; }
static const DWORD clearColor = 0xff102030;

static IDirect3D9 *d3d;
static IDirect3DDevice9 *device;
static IDirect3DTexture9 *baseTexture, *detailTexture;
static IDirect3DVertexBuffer9 *sceneVertices, *dynamicVertices;
static IDirect3DIndexBuffer9 *sceneIndices, *dynamicIndices;
static IDirect3DVertexDeclaration9 *declaration;
static IDirect3DVertexShader9 *vertexShader;
static IDirect3DPixelShader9 *pixelShader;
static IDirect3DQuery9 *query;
static IDirect3DSurface9 *backBuffer, *readback;

// Functions that use these return 0, or the line that failed. Wine keeps only the low 8 bits
// of an exit code, so a line that is a multiple of 256 would pass for success: it returns 255.
#define FAILED_LINE (__LINE__ % 256 ? __LINE__ : 255)
#define CHECK(condition) do { if (!(condition)) return FAILED_LINE; } while (0)
#define OK(call) CHECK(SUCCEEDED(call))
#define RUN(call) do { const int line = (call); if (line) return line; } while (0)
#define FREE(type, object) do { if (object) type##_Release(object); (object) = NULL; } while (0)

// --- resources ------------------------------------------------------------------------------

static DWORD *rowOf(const D3DLOCKED_RECT *locked, int y)
{
    return (DWORD *)((BYTE *)locked->pBits + y * locked->Pitch);
}

// Write a quad that shows the whole texture, or only the color of one quadrant. Positions are
// fractions of the area that draw() maps them to, with y downwards.
static void putQuad(Vertex *out, float left, float top, float width, float height, int quadrant)
{
    for (int i = 0; i < 4; ++i) {
        const float x = (float)(i & 1), y = (float)(i >> 1);
        const BOOL whole = quadrant == WholeTexture;
        out[i] = (Vertex){
            left + x * width, top + y * height, 0.f, 1.f,
            whole ? x : .25f + .5f * (float)(quadrant & 1), whole ? y : .25f + .5f * (float)(quadrant >> 1)
        };
    }
}

// Clockwise on screen, which D3DCULL_CCW keeps.
static void putIndices(WORD *out, int quad)
{
    static const BYTE corners[6] = {0, 1, 2, 2, 1, 3};
    for (int i = 0; i < 6; ++i) out[i] = (WORD)(quad * 4 + corners[i]);
}

// The last cell has the edited quadrant, so the end of the draw changes in every frame.
static int gridQuadrant(int column, int row) { return (column + row + 3) & 3; }

static int createTexture(IDirect3DTexture9 **texture, const DWORD *colors)
{
    D3DLOCKED_RECT locked;
    OK(IDirect3DDevice9_CreateTexture(device, TextureSide, TextureSide, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED,
                                      texture, NULL));
    OK(IDirect3DTexture9_LockRect(*texture, 0, &locked, NULL, 0));
    CHECK(locked.pBits && locked.Pitch >= TextureSide * 4);
    for (int y = 0; y < TextureSide; ++y)
        for (int x = 0; x < TextureSide; ++x)
            rowOf(&locked, y)[x] = colors[(y >= TextureSide / 2) * 2 + (x >= TextureSide / 2)];
    OK(IDirect3DTexture9_UnlockRect(*texture, 0));
    return 0;
}

// One quad for every object, then the grid. They share the indices.
static int createGeometry(void)
{
    void *data = NULL;
    OK(IDirect3DDevice9_CreateVertexBuffer(device, (1 + GridQuads) * 4 * sizeof(Vertex), D3DUSAGE_WRITEONLY, 0,
                                           D3DPOOL_DEFAULT, &sceneVertices, NULL));
    OK(IDirect3DVertexBuffer9_Lock(sceneVertices, 0, 0, &data, 0));
    CHECK(data);
    Vertex *vertex = data;
    putQuad(vertex, 0.f, 0.f, 1.f, 1.f, WholeTexture);
    for (int row = 0; row < GridRows; ++row)
        for (int column = 0; column < GridColumns; ++column)
            putQuad(vertex += 4, (float)column / GridColumns, (float)row / GridRows, 1.f / GridColumns,
                    1.f / GridRows, gridQuadrant(column, row));
    OK(IDirect3DVertexBuffer9_Unlock(sceneVertices));

    data = NULL;
    OK(IDirect3DDevice9_CreateIndexBuffer(device, GridQuads * 6 * sizeof(WORD), D3DUSAGE_WRITEONLY, D3DFMT_INDEX16,
                                          D3DPOOL_DEFAULT, &sceneIndices, NULL));
    OK(IDirect3DIndexBuffer9_Lock(sceneIndices, 0, 0, &data, 0));
    CHECK(data);
    for (int quad = 0; quad < GridQuads; ++quad) putIndices((WORD *)data + quad * 6, quad);
    OK(IDirect3DIndexBuffer9_Unlock(sceneIndices));

    OK(IDirect3DDevice9_CreateVertexBuffer(device, 8 * sizeof(Vertex), D3DUSAGE_DYNAMIC | D3DUSAGE_WRITEONLY, 0,
                                           D3DPOOL_DEFAULT, &dynamicVertices, NULL));
    OK(IDirect3DDevice9_CreateIndexBuffer(device, 6 * sizeof(WORD), D3DUSAGE_DYNAMIC | D3DUSAGE_WRITEONLY,
                                          D3DFMT_INDEX16, D3DPOOL_DEFAULT, &dynamicIndices, NULL));
    return 0;
}

static int createScene(HWND hwnd)
{
    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    // Static, as initializing a local one could compile to a call to memset or memcpy.
    static D3DPRESENT_PARAMETERS pp = {
        .BackBufferWidth = Width, .BackBufferHeight = Height, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .Windowed = TRUE
    };
    pp.hDeviceWindow = hwnd;
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, hwnd, D3DCREATE_SOFTWARE_VERTEXPROCESSING,
                               &pp, &device));
    CHECK(device);

    RUN(createTexture(&baseTexture, baseColors));
    RUN(createTexture(&detailTexture, detailColors));
    RUN(createGeometry());
    OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements, &declaration));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &vertexShader));
    OK(IDirect3DDevice9_CreatePixelShader(device, pixelCode, &pixelShader));
    OK(IDirect3DDevice9_CreateQuery(device, D3DQUERYTYPE_EVENT, &query));
    OK(IDirect3DDevice9_GetBackBuffer(device, 0, 0, D3DBACKBUFFER_TYPE_MONO, &backBuffer));
    OK(IDirect3DDevice9_CreateOffscreenPlainSurface(device, Width, Height, D3DFMT_X8R8G8B8, D3DPOOL_SYSTEMMEM,
                                                    &readback, NULL));

    OK(IDirect3DDevice9_SetVertexDeclaration(device, declaration));
    OK(IDirect3DDevice9_SetVertexShader(device, vertexShader));
    OK(IDirect3DDevice9_SetPixelShader(device, pixelShader));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MINFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MAGFILTER, D3DTEXF_POINT));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_MIPFILTER, D3DTEXF_NONE));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_ADDRESSU, D3DTADDRESS_CLAMP));
    OK(IDirect3DDevice9_SetSamplerState(device, 0, D3DSAMP_ADDRESSV, D3DTADDRESS_CLAMP));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_CCW));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, FALSE));
    return 0;
}

// Release everything, in any state of completion. Nothing may be left holding the device.
static int releaseScene(void)
{
    FREE(IDirect3DSurface9, readback);
    FREE(IDirect3DSurface9, backBuffer);
    FREE(IDirect3DQuery9, query);
    FREE(IDirect3DPixelShader9, pixelShader);
    FREE(IDirect3DVertexShader9, vertexShader);
    FREE(IDirect3DVertexDeclaration9, declaration);
    FREE(IDirect3DIndexBuffer9, dynamicIndices);
    FREE(IDirect3DVertexBuffer9, dynamicVertices);
    FREE(IDirect3DIndexBuffer9, sceneIndices);
    FREE(IDirect3DVertexBuffer9, sceneVertices);
    FREE(IDirect3DTexture9, detailTexture);
    FREE(IDirect3DTexture9, baseTexture);
    const ULONG deviceRefs = device ? IDirect3DDevice9_Release(device) : 0;
    const ULONG d3dRefs = d3d ? IDirect3D9_Release(d3d) : 0;
    device = NULL;
    d3d = NULL;
    CHECK(deviceRefs == 0);
    CHECK(d3dRefs == 0);
    return 0;
}

// --- drawing --------------------------------------------------------------------------------

static int runTop(int i) { return RunTop + (i & 3) * 2; }
static int runTint(int i, int frame) { return 1 + (i + frame) % 7; }
static int panelLeft(int panel, int frame) { return PanelLeft + PanelStep * ((panel + frame) % PanelCount); }

// Draw quads of the bound buffers into an area of whole pixels. Bits 0 to 2 of `tint` keep red,
// green and blue. Direct3D 9 pixel centers are at integers. Every edge is at an integer plus a
// quarter, so no center is on one: pixels left to left + width - 1 lie between
// left - .75 and left + width - .75.
static int draw(int left, int top, int width, int height, int tint, int baseVertex, int quads)
{
    const float placement[2][4] = {
        {2.f * (float)width / Width, -2.f * (float)height / Height, 0.f, 1.f},
        {2.f * ((float)left - .75f) / Width - 1.f, 1.f - 2.f * ((float)top - .75f) / Height, .5f, 0.f}
    };
    const float color[4] = {(float)(tint & 1), (float)(tint >> 1 & 1), (float)(tint >> 2 & 1), 1.f};
    OK(IDirect3DDevice9_SetVertexShaderConstantF(device, 0, placement[0], 2));
    OK(IDirect3DDevice9_SetPixelShaderConstantF(device, 0, color, 1));
    OK(IDirect3DDevice9_DrawIndexedPrimitive(device, D3DPT_TRIANGLELIST, baseVertex, 0, (UINT)quads * 4, 0,
                                             (UINT)quads * 2));
    return 0;
}

static int drawPanel(int panel, int frame)
{
    return draw(panelLeft(panel, frame), PanelTop, PanelSide, PanelSide, White, 0, 1);
}

static int bindGeometry(IDirect3DVertexBuffer9 *vertices, IDirect3DIndexBuffer9 *indices)
{
    OK(IDirect3DDevice9_SetStreamSource(device, 0, vertices, 0, sizeof(Vertex)));
    OK(IDirect3DDevice9_SetIndices(device, indices));
    return 0;
}

static int bindTexture(IDirect3DTexture9 *texture)
{
    OK(IDirect3DDevice9_SetTexture(device, 0, (IDirect3DBaseTexture9 *)texture));
    return 0;
}

// Replace the dynamic buffers: the vertices of a left and a right half, with the colors of two
// successive quadrants, and the indices of one half.
static int discardGeometry(int firstQuadrant, int half)
{
    void *data = NULL;
    OK(IDirect3DVertexBuffer9_Lock(dynamicVertices, 0, 0, &data, D3DLOCK_DISCARD));
    CHECK(data);
    putQuad(data, 0.f, 0.f, .5f, 1.f, firstQuadrant);
    putQuad((Vertex *)data + 4, .5f, 0.f, .5f, 1.f, firstQuadrant + 1);
    OK(IDirect3DVertexBuffer9_Unlock(dynamicVertices));

    data = NULL;
    OK(IDirect3DIndexBuffer9_Lock(dynamicIndices, 0, 0, &data, D3DLOCK_DISCARD));
    CHECK(data);
    putIndices(data, half);
    OK(IDirect3DIndexBuffer9_Unlock(dynamicIndices));
    return 0;
}

// Each half must keep the buffer contents it was drawn with.
static int drawDynamic(int frame)
{
    const int left = panelLeft(Dynamic, frame);
    RUN(bindGeometry(dynamicVertices, dynamicIndices));
    RUN(discardGeometry(0, 0));
    RUN(draw(left, PanelTop, PanelSide, PanelSide, White, 0, 1));
    RUN(discardGeometry(2, 1));
    // The indices name vertices 4 to 7, so the range has to cover both halves.
    OK(IDirect3DDevice9_DrawIndexedPrimitive(device, D3DPT_TRIANGLELIST, 0, 0, 8, 0, 2));
    return bindGeometry(sceneVertices, sceneIndices);
}

static int editDetail(DWORD color)
{
    static const RECT part = {EditStart, EditStart, EditEnd, EditEnd};
    D3DLOCKED_RECT locked;
    OK(IDirect3DTexture9_LockRect(detailTexture, 0, &locked, &part, 0));
    CHECK(locked.pBits);
    for (int y = 0; y < EditEnd - EditStart; ++y)
        for (int x = 0; x < EditEnd - EditStart; ++x) rowOf(&locked, y)[x] = color;
    OK(IDirect3DTexture9_UnlockRect(detailTexture, 0));
    return 0;
}

static int awaitEvent(void)
{
    BOOL finished = FALSE;
    HRESULT hr = S_FALSE;
    OK(IDirect3DQuery9_Issue(query, D3DISSUE_END));
    for (int i = 0; i < QueryAttempts; ++i) {
        hr = IDirect3DQuery9_GetData(query, &finished, sizeof finished, D3DGETDATA_FLUSH);
        if (hr != S_FALSE) break;
        Sleep(1); // Only while the event is pending. Our DLL reports it at once.
    }
    CHECK(hr == S_OK && finished);
    return 0;
}

static int drawFrame(int frame)
{
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, clearColor, 1.f, 0));
    OK(IDirect3DDevice9_BeginScene(device));
    RUN(bindGeometry(sceneVertices, sceneIndices));
    RUN(bindTexture(baseTexture));

    // The run: only constants change between these draws.
    for (int i = 0; i < RunDraws; ++i)
        RUN(draw(RunLeft + i * RunStep, runTop(i), RunWidth, RunHeight, runTint(i, frame), 0, 1));

    RUN(drawDynamic(frame));

    RUN(bindTexture(detailTexture));
    RUN(drawPanel(Before, frame));
    RUN(bindTexture(baseTexture));
    RUN(drawPanel(Switched, frame));
    RUN(editDetail(editColor(frame)));
    RUN(bindTexture(detailTexture));
    RUN(drawPanel(After, frame));

    // Wait in the middle of the scene: the draws on either side must both survive.
    RUN(awaitEvent());

    const int left = panelLeft(Clipped, frame), margin = PanelSide / 4;
    const RECT middle = {left + margin, PanelTop + margin, left + PanelSide - margin, PanelTop + PanelSide - margin};
    RUN(bindTexture(baseTexture));
    OK(IDirect3DDevice9_SetScissorRect(device, &middle));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_SCISSORTESTENABLE, TRUE));
    RUN(drawPanel(Clipped, frame));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_SCISSORTESTENABLE, FALSE));

    // The grid is outside the scissor rectangle, which is still set.
    RUN(bindTexture(detailTexture));
    RUN(draw(GridLeft, GridTop, GridColumns * CellWidth, GridRows * CellHeight, White, 4, GridQuads));
    OK(IDirect3DDevice9_EndScene(device));
    return 0;
}

// --- checks ---------------------------------------------------------------------------------

static DWORD tinted(DWORD color, int tint)
{
    return color & ((tint & 1 ? 0xff0000u : 0) | (tint & 2 ? 0xff00u : 0) | (tint & 4 ? 0xffu : 0));
}

// The X byte is undefined.
static BOOL pixelIs(const D3DLOCKED_RECT *image, int x, int y, DWORD color)
{
    return ((rowOf(image, y)[x] ^ color) & 0xffffff) == 0;
}
#define PIXEL(x, y, color) CHECK(pixelIs(image, x, y, color))

static int checkRun(const D3DLOCKED_RECT *image, int frame)
{
    const int upper = RunHeight / 4, lower = RunHeight * 3 / 4;
    for (int i = 0; i < RunDraws; ++i) {
        const int x = RunLeft + i * RunStep + RunStep / 2, top = runTop(i), tint = runTint(i, frame);
        PIXEL(x, top + upper, tinted(baseColors[0], tint));
        PIXEL(x, top + lower, tinted(baseColors[2], tint));
    }
    // Nothing covers the right half of the last one.
    const int last = RunDraws - 1, x = RunLeft + last * RunStep + RunStep * 3 / 2;
    PIXEL(x, runTop(last) + upper, tinted(baseColors[1], runTint(last, frame)));
    PIXEL(x, runTop(last) + lower, tinted(baseColors[3], runTint(last, frame)));
    return 0;
}

// The centers of a panel's quadrants. That of the last one is inside the edited part.
static int checkPanel(const D3DLOCKED_RECT *image, int left, const DWORD *colors, DWORD lastColor)
{
    const int low = PanelSide / 4, high = PanelSide * 3 / 4;
    PIXEL(left + low, PanelTop + low, colors[0]);
    PIXEL(left + high, PanelTop + low, colors[1]);
    PIXEL(left + low, PanelTop + high, colors[2]);
    PIXEL(left + high, PanelTop + high, lastColor);
    // The last quadrant, outside the edited part
    PIXEL(left + PanelSide / 2 + 3, PanelTop + PanelSide / 2 + 3, colors[3]);
    return 0;
}

static int checkPanels(const D3DLOCKED_RECT *image, int frame)
{
    const int middle = PanelTop + PanelSide / 2;
    int left = panelLeft(Dynamic, frame);
    PIXEL(left + PanelSide / 4, middle, baseColors[0]);
    PIXEL(left + PanelSide * 3 / 4, middle, baseColors[3]);

    RUN(checkPanel(image, panelLeft(Before, frame), detailColors, frame ? editColor(frame - 1) : detailColors[3]));
    RUN(checkPanel(image, panelLeft(Switched, frame), baseColors, baseColors[3]));
    RUN(checkPanel(image, panelLeft(After, frame), detailColors, editColor(frame)));

    left = panelLeft(Clipped, frame);
    const int outside = PanelSide / 8, inside = PanelSide * 3 / 8;
    PIXEL(left + outside, middle, clearColor);
    PIXEL(left + PanelSide - outside, middle, clearColor);
    PIXEL(left + PanelSide / 2, PanelTop + outside, clearColor);
    PIXEL(left + PanelSide / 2, PanelTop + PanelSide - outside, clearColor);
    PIXEL(left + inside, PanelTop + inside, baseColors[0]);
    PIXEL(left + PanelSide - inside, PanelTop + PanelSide - inside, baseColors[3]);
    return 0;
}

static int checkGrid(const D3DLOCKED_RECT *image, int frame)
{
    for (int row = 0; row < GridRows; ++row)
        for (int column = 0; column < GridColumns; ++column) {
            const int quadrant = gridQuadrant(column, row);
            PIXEL(GridLeft + column * CellWidth + CellWidth / 2, GridTop + row * CellHeight + CellHeight / 2,
                  quadrant == 3 ? editColor(frame) : detailColors[quadrant]);
        }
    return 0;
}

static int checkImage(const D3DLOCKED_RECT *image, int frame)
{
    for (int y = 0; y <= 6; ++y)
        for (int x = 0; x <= 6; ++x) PIXEL(x, y, clearColor);
    RUN(checkRun(image, frame));
    RUN(checkPanels(image, frame));
    return checkGrid(image, frame);
}

#ifdef SCENE_CAPTURE
static int writeRows(HANDLE file, const D3DLOCKED_RECT *image)
{
    for (int y = 0; y < Height; ++y) {
        DWORD *row = rowOf(image, y), written = 0;
        for (int x = 0; x < Width; ++x) row[x] |= 0xff000000;
        CHECK(WriteFile(file, row, Width * 4, &written, NULL) && written == Width * 4);
    }
    return 0;
}

static int writeImage(const D3DLOCKED_RECT *image, int frame)
{
    static const WCHAR *const names[Frames] = {L"0.bgra", L"1.bgra", L"2.bgra"};
    const HANDLE file = CreateFileW(names[frame], GENERIC_WRITE, 0, NULL, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, NULL);
    CHECK(file != INVALID_HANDLE_VALUE);
    const int result = writeRows(file, image);
    const BOOL closed = CloseHandle(file);
    RUN(result);
    CHECK(closed);
    return 0;
}
#endif

static int checkFrame(int frame)
{
    D3DLOCKED_RECT image;
    OK(IDirect3DDevice9_GetRenderTargetData(device, backBuffer, readback));
    OK(IDirect3DSurface9_LockRect(readback, &image, NULL, 0));
    CHECK(image.pBits && image.Pitch >= Width * 4);
#ifdef SCENE_CAPTURE
    // Before the checks, so that a wrong frame can be looked at.
    RUN(writeImage(&image, frame));
#endif
    RUN(checkImage(&image, frame));
    OK(IDirect3DSurface9_UnlockRect(readback));
    return 0;
}

static int runScene(HWND hwnd)
{
    RUN(createScene(hwnd));
    for (int frame = 0; frame < Frames; ++frame) {
        RUN(drawFrame(frame));
        // Without the readback, Present is what submits the queued draws.
        if (frame < CheckedFrames) RUN(checkFrame(frame));
        OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));
    }
    return 0;
}

int PipelineTest(HWND hwnd)
{
    const int result = runScene(hwnd);
    const int released = releaseScene();
    return result ? result : released;
}
