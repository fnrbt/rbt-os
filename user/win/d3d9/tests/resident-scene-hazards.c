// Stale geometry and deferred clears: buffers that stay the same, change between draws, are
// read in another way or are replaced by equal ones, and clears that no draw follows. Written
// against the SDK's Direct3D 9 headers.
//
// PipelineTest returns 0, or the line of the first check that failed (see FAILED_LINE). It
// presents three 320x200 X8R8G8B8 frames. Frames 0 and 1 have, from left to right:
//   y 10..69    Mesh: 300 quads of one immutable vertex and index buffer, drawn with the first
//               colors, with the second colors (another declaration), and from a stream offset
//               of one row, which leaves the top row of cells empty
//   y 84..115   Edited, four strips each: as the previous frame left the buffers, after an edit
//               of the vertices of strip 2, after an edit of the indices of strip 1, and the
//               second colors of the same buffers
//   y 134..165  Recreated: the first and second colors of buffers that frame 1 replaces with
//               new ones of the same sizes
//   elsewhere   frame 0: 0x102030, from a clear right before the draws
//               frame 1: 0x304050, copied from a target that frame 0 cleared and never drew to
// Frame 2 is 0x506070 everywhere: a clear, and no draw.
//
// Every quad has one color, with channels of 0 or 1, so all pixels are exact. No draw covers
// another.
//
// Builds: -DPIPELINE_NATIVE has no readback, and imports only Direct3DCreate9. For Wine,
// -DFIXTURE_GUEST -include guest.h -DSCENE_CAPTURE reads each frame back before its Present,
// writes it to a new file in the current directory, 0.bgra to 2.bgra (from the top down, with
// an alpha of 255), and checks it.
//
// -DSCENE_RESET, with either build, is another scene: retained geometry across a Reset. Each frame
// has its own background, from a clear, and only the first two mesh panels. After frame 0, the
// mesh's unbound vertex and index buffers alone make Reset fail; once they are released, it
// succeeds. Frame 1 draws new buffers of the same sizes and other contents, and frame 2 draws
// those again, unchanged.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>

int PipelineTest(HWND hwnd);

// A constant, not #ifdefs, so that both scenes always compile.
#ifdef SCENE_RESET
enum { SceneReset = 1 };
#else
enum { SceneReset = 0 };
#endif

enum {
    Width = 320, Height = 200, Frames = 3,
    MeshColumns = 20, MeshRows = 15, MeshQuads = MeshColumns * MeshRows, Cell = 4,
    MeshWidth = MeshColumns * Cell, MeshHeight = MeshRows * Cell, MeshTop = 10,
    MeshPanels = SceneReset ? 2 : 3,
    // For Reset, the vertices have a second set of quads, in the same places but with other colors.
    // The indices name the first set before the Reset and the second after it.
    MeshCopies = SceneReset ? 2 : 1,
    // Strip buffers have a second row of quads, in the same places but with other colors.
    Strips = 4, StripQuads = 2 * Strips, StripWidth = 16, PanelWidth = Strips * StripWidth, PanelHeight = 32,
    EditedTop = 84, EditedPanels = 4, RecreatedTop = 134, RecreatedPanels = 2,
    EditedIndexStrip = 1, EditedVertexStrip = 2
};

typedef struct { float position[4], colors[2][4]; } Vertex;
_Static_assert(sizeof(Vertex) == 48, "Vertex");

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
    0xffff0300,                         // ps_3_0
    0x0200001f, 0x80000005, 0x900f0000, // dcl_texcoord v0
    0x02000001, 0x800f0800, 0x90e40000, // mov oC0, v0
    0x0000ffff
};

// The same vertices, with their first or second color.
static const D3DVERTEXELEMENT9 elements[2][3] = {
    {
        {0, 0, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
        {0, 16, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_TEXCOORD, 0},
        D3DDECL_END()
    }, {
        {0, 0, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0},
        {0, 32, D3DDECLTYPE_FLOAT4, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_TEXCOORD, 0},
        D3DDECL_END()
    }
};

static const DWORD backgrounds[Frames] = {0xff102030, 0xff304050, 0xff506070};
static const DWORD replacedColor = 0xffff00ff; // Never visible

typedef struct {
    IDirect3DVertexBuffer9 *vertices;
    IDirect3DIndexBuffer9 *indices;
} Geometry;

static IDirect3D9 *d3d;
static IDirect3DDevice9 *device;
static Geometry mesh, edited, recreated;
static IDirect3DVertexDeclaration9 *declarations[2];
static IDirect3DVertexShader9 *vertexShader;
static IDirect3DPixelShader9 *pixelShader;
static IDirect3DSurface9 *backBuffer, *sideTarget;
#ifdef SCENE_CAPTURE
static IDirect3DSurface9 *readback;
#endif

// Functions that use these return 0, or the line that failed. Wine keeps only the low 8 bits
// of an exit code, so a line that is a multiple of 256 would pass for success: it returns 255.
#define FAILED_LINE (__LINE__ % 256 ? __LINE__ : 255)
#define CHECK(condition) do { if (!(condition)) return FAILED_LINE; } while (0)
#define OK(call) CHECK(SUCCEEDED(call))
#define RUN(call) do { const int line = (call); if (line) return line; } while (0)
#define FREE(type, object) do { if (object) type##_Release(object); (object) = NULL; } while (0)

// --- geometry -------------------------------------------------------------------------------

// Colors are 1 to 7: bits 0 to 2 are red, green and blue. `set` is 0 or 1, for the first or
// second color of a vertex.
static int quadColor(int quad, int columns, int set, int salt)
{
    return 1 + (quad + 2 * (quad / columns) + 3 * set + salt) % 7;
}

// The color of the edited vertices after this frame's edit. Successive ones differ, also from
// the original.
static int editColor(int frame, int set) { return set ? 1 + 2 * frame : 5 + frame; }

static void putQuad(Vertex *out, float left, float top, float width, float height, int first, int second)
{
    for (int i = 0; i < 4; ++i) {
        out[i].position[0] = left + (float)(i & 1) * width;
        out[i].position[1] = top + (float)(i >> 1) * height;
        out[i].position[2] = 0.f;
        out[i].position[3] = 1.f;
        for (int set = 0; set < 2; ++set) {
            const int color = set ? second : first;
            for (int j = 0; j < 3; ++j) out[i].colors[set][j] = (float)(color >> j & 1);
            out[i].colors[set][3] = 1.f;
        }
    }
}

// Clockwise on screen, which D3DCULL_CCW keeps.
static void putIndices(WORD *out, int quad)
{
    static const BYTE corners[6] = {0, 1, 2, 2, 1, 3};
    for (int i = 0; i < 6; ++i) out[i] = (WORD)(quad * 4 + corners[i]);
}

// Create `quads` quads in rows of `columns`. Rows from `shown` on are in the places of the
// first ones. The indices name `indexed` quads, from `firstQuad`.
static int createGeometry(Geometry *g, int quads, int columns, int shown, int salt, int firstQuad, int indexed)
{
    void *data = NULL;
    OK(IDirect3DDevice9_CreateVertexBuffer(device, (UINT)quads * 4 * sizeof(Vertex), D3DUSAGE_WRITEONLY, 0,
                                           D3DPOOL_DEFAULT, &g->vertices, NULL));
    OK(IDirect3DVertexBuffer9_Lock(g->vertices, 0, 0, &data, 0));
    CHECK(data);
    for (int quad = 0; quad < quads; ++quad)
        putQuad((Vertex *)data + quad * 4, (float)(quad % columns) / (float)columns,
                (float)(quad / columns % shown) / (float)shown, 1.f / (float)columns, 1.f / (float)shown,
                quadColor(quad, columns, 0, salt), quadColor(quad, columns, 1, salt));
    OK(IDirect3DVertexBuffer9_Unlock(g->vertices));

    data = NULL;
    OK(IDirect3DDevice9_CreateIndexBuffer(device, (UINT)indexed * 6 * sizeof(WORD), D3DUSAGE_WRITEONLY,
                                          D3DFMT_INDEX16, D3DPOOL_DEFAULT, &g->indices, NULL));
    OK(IDirect3DIndexBuffer9_Lock(g->indices, 0, 0, &data, 0));
    CHECK(data);
    for (int i = 0; i < indexed; ++i) putIndices((WORD *)data + i * 6, firstQuad + i);
    OK(IDirect3DIndexBuffer9_Unlock(g->indices));
    return 0;
}

static void freeGeometry(Geometry *g)
{
    FREE(IDirect3DIndexBuffer9, g->indices);
    FREE(IDirect3DVertexBuffer9, g->vertices);
}

// Release buffers that are not bound, and check that this was the last reference to each.
static int destroyGeometry(Geometry *g)
{
    IDirect3DIndexBuffer9 *const indices = g->indices;
    IDirect3DVertexBuffer9 *const vertices = g->vertices;
    g->indices = NULL;
    g->vertices = NULL;
    const ULONG indexRefs = IDirect3DIndexBuffer9_Release(indices);
    const ULONG vertexRefs = IDirect3DVertexBuffer9_Release(vertices);
    CHECK(indexRefs == 0 && vertexRefs == 0);
    return 0;
}

// Generation 1 is for after a Reset. As in recreate, using either buffer of generation 0, or
// both, gives other colors in every quad.
static int createMesh(int generation)
{
    return createGeometry(&mesh, MeshCopies * MeshQuads, MeshColumns, MeshRows, generation, generation * MeshQuads,
                          MeshQuads);
}

// Destroy the previous frame's buffers, which are not bound, and create new ones of the same
// sizes. Both the vertices and the quads that the indices name differ. Using either old buffer,
// or both, gives other colors in every strip.
static int recreate(int frame)
{
    if (frame) RUN(destroyGeometry(&recreated));
    return createGeometry(&recreated, StripQuads, Strips, 1, 2 * frame, frame * Strips, Strips);
}

static int editVertices(int frame)
{
    void *data = NULL;
    OK(IDirect3DVertexBuffer9_Lock(edited.vertices, EditedVertexStrip * 4 * sizeof(Vertex), 4 * sizeof(Vertex),
                                   &data, 0));
    CHECK(data);
    putQuad(data, (float)EditedVertexStrip / Strips, 0.f, 1.f / Strips, 1.f, editColor(frame, 0),
            editColor(frame, 1));
    OK(IDirect3DVertexBuffer9_Unlock(edited.vertices));
    return 0;
}

// Name the quad of the second row in frame 0, and that of the first row again in frame 1.
static int editIndices(int frame)
{
    void *data = NULL;
    OK(IDirect3DIndexBuffer9_Lock(edited.indices, EditedIndexStrip * 6 * sizeof(WORD), 6 * sizeof(WORD), &data, 0));
    CHECK(data);
    putIndices(data, EditedIndexStrip + (frame ? 0 : Strips));
    OK(IDirect3DIndexBuffer9_Unlock(edited.indices));
    return 0;
}

// --- device ---------------------------------------------------------------------------------

// CreateDevice and Reset may write to their parameters, so each call has its own, all the same.
enum { Creation, RefusedReset, AcceptedReset, ParameterUses };

static D3DPRESENT_PARAMETERS *parameters(HWND hwnd, int use)
{
#define PARAMETERS { \
        .BackBufferWidth = Width, .BackBufferHeight = Height, .BackBufferFormat = D3DFMT_X8R8G8B8, \
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .Windowed = TRUE \
    }
    // Static, as initializing a local one could compile to a call to memset or memcpy.
    static D3DPRESENT_PARAMETERS pp[ParameterUses] = {PARAMETERS, PARAMETERS, PARAMETERS};
#undef PARAMETERS
    pp[use].hDeviceWindow = hwnd;
    return &pp[use];
}

// The state that all draws share. Reset clears it.
static int setState(void)
{
    OK(IDirect3DDevice9_SetVertexShader(device, vertexShader));
    OK(IDirect3DDevice9_SetPixelShader(device, pixelShader));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ZENABLE, D3DZB_FALSE));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_CULLMODE, D3DCULL_CCW));
    OK(IDirect3DDevice9_SetRenderState(device, D3DRS_ALPHABLENDENABLE, FALSE));
    return 0;
}

static int createScene(HWND hwnd)
{
    d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, hwnd, D3DCREATE_SOFTWARE_VERTEXPROCESSING,
                               parameters(hwnd, Creation), &device));
    CHECK(device);

    RUN(createMesh(0));
    if (!SceneReset) RUN(createGeometry(&edited, StripQuads, Strips, 1, 0, 0, Strips));
    for (int set = 0; set < 2; ++set)
        OK(IDirect3DDevice9_CreateVertexDeclaration(device, elements[set], &declarations[set]));
    OK(IDirect3DDevice9_CreateVertexShader(device, vertexCode, &vertexShader));
    OK(IDirect3DDevice9_CreatePixelShader(device, pixelCode, &pixelShader));
    OK(IDirect3DDevice9_GetBackBuffer(device, 0, 0, D3DBACKBUFFER_TYPE_MONO, &backBuffer));
    // The size and format of the back buffer, so that StretchRect is a plain copy.
    if (!SceneReset)
        OK(IDirect3DDevice9_CreateRenderTarget(device, Width, Height, D3DFMT_X8R8G8B8, D3DMULTISAMPLE_NONE, 0, FALSE,
                                               &sideTarget, NULL));
#ifdef SCENE_CAPTURE
    OK(IDirect3DDevice9_CreateOffscreenPlainSurface(device, Width, Height, D3DFMT_X8R8G8B8, D3DPOOL_SYSTEMMEM,
                                                    &readback, NULL));
#endif
    return setState();
}

// Only the mesh's buffers are in the way of the first Reset: the back buffer is released here, and
// the shaders, the declarations and the readback surface, in system memory, may outlive a Reset.
static int resetScene(HWND hwnd)
{
    FREE(IDirect3DSurface9, backBuffer);
    CHECK(IDirect3DDevice9_TestCooperativeLevel(device) == D3D_OK);
    CHECK(IDirect3DDevice9_Reset(device, parameters(hwnd, RefusedReset)) == D3DERR_INVALIDCALL);
    CHECK(IDirect3DDevice9_TestCooperativeLevel(device) == D3DERR_DEVICENOTRESET);

    // Releasing them does not restore the device. Only a Reset does.
    RUN(destroyGeometry(&mesh));
    CHECK(IDirect3DDevice9_TestCooperativeLevel(device) == D3DERR_DEVICENOTRESET);
    CHECK(IDirect3DDevice9_Reset(device, parameters(hwnd, AcceptedReset)) == D3D_OK);
    CHECK(IDirect3DDevice9_TestCooperativeLevel(device) == D3D_OK);

    OK(IDirect3DDevice9_GetBackBuffer(device, 0, 0, D3DBACKBUFFER_TYPE_MONO, &backBuffer));
    RUN(createMesh(1));
    return setState();
}

// Release everything, in any state of completion. Nothing may be left holding the device.
static int releaseScene(void)
{
#ifdef SCENE_CAPTURE
    FREE(IDirect3DSurface9, readback);
#endif
    FREE(IDirect3DSurface9, sideTarget);
    FREE(IDirect3DSurface9, backBuffer);
    FREE(IDirect3DPixelShader9, pixelShader);
    FREE(IDirect3DVertexShader9, vertexShader);
    FREE(IDirect3DVertexDeclaration9, declarations[1]);
    FREE(IDirect3DVertexDeclaration9, declarations[0]);
    freeGeometry(&recreated);
    freeGeometry(&edited);
    freeGeometry(&mesh);
    const ULONG deviceRefs = device ? IDirect3DDevice9_Release(device) : 0;
    const ULONG d3dRefs = d3d ? IDirect3D9_Release(d3d) : 0;
    device = NULL;
    d3d = NULL;
    CHECK(deviceRefs == 0);
    CHECK(d3dRefs == 0);
    return 0;
}

// --- drawing --------------------------------------------------------------------------------

static int meshLeft(int panel) { return 10 + panel * 100; }
static int stripLeft(int panel) { return 8 + panel * 76; }

static int bind_geometry(const Geometry *g, int set, UINT offset)
{
    OK(IDirect3DDevice9_SetVertexDeclaration(device, declarations[set]));
    OK(IDirect3DDevice9_SetStreamSource(device, 0, g->vertices, offset, sizeof(Vertex)));
    OK(IDirect3DDevice9_SetIndices(device, g->indices));
    return 0;
}

// Direct3D 9 pixel centers are at integers. Every edge is at an integer less .75, so no center
// is on one: pixels left to left + width - 1 lie between left - .75 and left + width - .75.
static int draw(int left, int top, int width, int height, int vertices, int quads)
{
    const float placement[2][4] = {
        {2.f * (float)width / Width, -2.f * (float)height / Height, 0.f, 1.f},
        {2.f * ((float)left - .75f) / Width - 1.f, 1.f - 2.f * ((float)top - .75f) / Height, .5f, 0.f}
    };
    OK(IDirect3DDevice9_SetVertexShaderConstantF(device, 0, placement[0], 2));
    OK(IDirect3DDevice9_DrawIndexedPrimitive(device, D3DPT_TRIANGLELIST, 0, 0, (UINT)vertices, 0, (UINT)quads * 2));
    return 0;
}

static int drawMesh(int panel, int set, int skippedRows)
{
    const int skipped = skippedRows * MeshColumns, quads = MeshQuads - skipped;
    RUN(bind_geometry(&mesh, set, (UINT)skipped * 4 * sizeof(Vertex)));
    return draw(meshLeft(panel), MeshTop, MeshWidth, MeshHeight, (MeshCopies * MeshQuads - skipped) * 4, quads);
}

static int drawStrips(int panel, int top)
{
    return draw(stripLeft(panel), top, PanelWidth, PanelHeight, StripQuads * 4, Strips);
}

static int clear(DWORD color)
{
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, color, 1.f, 0));
    return 0;
}

// What is behind the draws of frames 0 and 1
static int drawBackground(int frame)
{
    if (!frame) {
        // Nothing draws to the side target. Its clear has to survive the clear and draws of the
        // back buffer, and the Present, until frame 1 copies it.
        OK(IDirect3DDevice9_SetRenderTarget(device, 0, sideTarget));
        RUN(clear(backgrounds[1]));
        OK(IDirect3DDevice9_SetRenderTarget(device, 0, backBuffer));
        return clear(backgrounds[0]);
    }
    // The copy replaces this clear, which must not come after it.
    RUN(clear(replacedColor));
    OK(IDirect3DDevice9_StretchRect(device, sideTarget, NULL, backBuffer, NULL, D3DTEXF_NONE));
    return 0;
}

static int drawStripPanels(int frame)
{
    // Each panel must keep the buffer contents it was drawn with. The buffers are not bound
    // again after the edits.
    RUN(bind_geometry(&edited, 0, 0));
    RUN(drawStrips(0, EditedTop));
    RUN(editVertices(frame));
    RUN(drawStrips(1, EditedTop));
    RUN(editIndices(frame));
    RUN(drawStrips(2, EditedTop));
    OK(IDirect3DDevice9_SetVertexDeclaration(device, declarations[1]));
    RUN(drawStrips(3, EditedTop));

    for (int set = 0; set < RecreatedPanels; ++set) {
        RUN(bind_geometry(&recreated, set, 0));
        RUN(drawStrips(set, RecreatedTop));
    }
    return 0;
}

static int drawFrame(int frame)
{
    if (SceneReset) {
        RUN(clear(backgrounds[frame]));
    } else {
        if (frame == Frames - 1) return clear(backgrounds[frame]);
        RUN(recreate(frame));
        RUN(drawBackground(frame));
    }
    OK(IDirect3DDevice9_BeginScene(device));
    RUN(drawMesh(0, 0, 0));
    RUN(drawMesh(1, 1, 0));
    if (!SceneReset) {
        RUN(drawMesh(2, 0, 1));
        RUN(drawStripPanels(frame));
    }
    OK(IDirect3DDevice9_EndScene(device));
    // So that releasing these buffers destroys them.
    OK(IDirect3DDevice9_SetStreamSource(device, 0, NULL, 0, 0));
    OK(IDirect3DDevice9_SetIndices(device, NULL));
    return 0;
}

// --- capture and checks ---------------------------------------------------------------------

#ifdef SCENE_CAPTURE
static DWORD *rowOf(const D3DLOCKED_RECT *locked, int y)
{
    return (DWORD *)((BYTE *)locked->pBits + y * locked->Pitch);
}

// The X byte is undefined.
#define PIXEL(x, y, color) CHECK(((rowOf(image, y)[x] ^ (color)) & 0xffffff) == 0)

static DWORD rgb(int color)
{
    return (color & 1 ? 0xff0000u : 0) | (color & 2 ? 0xff00u : 0) | (color & 4 ? 0xffu : 0);
}

static int editedColor(int frame, int panel, int strip)
{
    const int set = panel == 3;
    if (strip == EditedVertexStrip) {
        const int edits = frame + (panel >= 1);
        if (edits) return editColor(edits - 1, set);
    }
    // Each frame starts with the indices that the previous one ended with.
    const BOOL second = strip == EditedIndexStrip && (panel >= 2) != (frame == 1);
    return quadColor(strip + (second ? Strips : 0), Strips, set, 0);
}

// The pixels just outside the middles of the four sides
static int checkOutside(const D3DLOCKED_RECT *image, int left, int top, int width, int height, DWORD background)
{
    PIXEL(left - 1, top + height / 2, background);
    PIXEL(left + width, top + height / 2, background);
    PIXEL(left + width / 2, top - 1, background);
    PIXEL(left + width / 2, top + height, background);
    return 0;
}

static int checkMesh(const D3DLOCKED_RECT *image, int panel, int generation, DWORD background)
{
    const int left = meshLeft(panel), firstQuad = generation * MeshQuads;
    for (int quad = 0; quad < MeshQuads; ++quad) {
        const int column = quad % MeshColumns, row = quad / MeshColumns;
        const DWORD color = panel == 2 && row == 0 ? background :
                            rgb(quadColor(firstQuad + quad, MeshColumns, panel == 1, generation));
        PIXEL(left + column * Cell + Cell / 2, MeshTop + row * Cell + Cell / 2, color);
    }
    return checkOutside(image, left, MeshTop, MeshWidth, MeshHeight, background);
}

static int checkStrip(const D3DLOCKED_RECT *image, int panel, int top, int strip, int color)
{
    const int left = stripLeft(panel) + strip * StripWidth;
    PIXEL(left + 1, top + 1, rgb(color));
    PIXEL(left + StripWidth / 2, top + PanelHeight / 2, rgb(color));
    PIXEL(left + StripWidth - 2, top + PanelHeight - 2, rgb(color));
    return 0;
}

static int checkImage(const D3DLOCKED_RECT *image, int frame)
{
    const DWORD background = backgrounds[frame];
    if (!SceneReset && frame == Frames - 1) {
        for (int y = 0; y < Height; ++y)
            for (int x = 0; x < Width; ++x) PIXEL(x, y, background);
        return 0;
    }
    PIXEL(0, 0, background);
    PIXEL(Width - 1, 0, background);
    PIXEL(0, Height - 1, background);
    PIXEL(Width - 1, Height - 1, background);
    for (int panel = 0; panel < MeshPanels; ++panel)
        RUN(checkMesh(image, panel, SceneReset && frame > 0, background));
    if (SceneReset) return 0;
    for (int panel = 0; panel < EditedPanels; ++panel) {
        for (int strip = 0; strip < Strips; ++strip)
            RUN(checkStrip(image, panel, EditedTop, strip, editedColor(frame, panel, strip)));
        RUN(checkOutside(image, stripLeft(panel), EditedTop, PanelWidth, PanelHeight, background));
    }
    for (int set = 0; set < RecreatedPanels; ++set) {
        for (int strip = 0; strip < Strips; ++strip)
            RUN(checkStrip(image, set, RecreatedTop, strip, quadColor(frame * Strips + strip, Strips, set, 2 * frame)));
        RUN(checkOutside(image, stripLeft(set), RecreatedTop, PanelWidth, PanelHeight, background));
    }
    return 0;
}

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

static int captureFrame(int frame)
{
    D3DLOCKED_RECT image;
    OK(IDirect3DDevice9_GetRenderTargetData(device, backBuffer, readback));
    OK(IDirect3DSurface9_LockRect(readback, &image, NULL, 0));
    // Written before the checks, so that a wrong frame can be looked at.
    int result = image.pBits && image.Pitch >= Width * 4 ? writeImage(&image, frame) : FAILED_LINE;
    if (!result) result = checkImage(&image, frame);
    const HRESULT unlocked = IDirect3DSurface9_UnlockRect(readback);
    RUN(result);
    OK(unlocked);
    return 0;
}
#endif

static int runScene(HWND hwnd)
{
    RUN(createScene(hwnd));
    for (int frame = 0; frame < Frames; ++frame) {
        RUN(drawFrame(frame));
#ifdef SCENE_CAPTURE
        RUN(captureFrame(frame));
#endif
        OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));
        if (SceneReset && frame == 0) RUN(resetScene(hwnd));
    }
    return 0;
}

int PipelineTest(HWND hwnd)
{
    const int result = runScene(hwnd);
    const int released = releaseScene();
    return result ? result : released;
}
