// Partial clears: explicit rectangles, and clears that the viewport or the scissor rectangle
// limits. Written against the SDK's Direct3D 9 headers.
//
// PipelineTest returns 0, or the line of the first check that failed (see FAILED_LINE). It
// presents three 320x200 X8R8G8B8 frames, each of which starts with a clear of the whole target:
//   0  one clear of three rectangles, two of which overlap, in a smaller viewport that cuts
//      all but one of them
//   1  a clear without rectangles, which fills the scissor rectangle, then a clear of one
//      rectangle that another scissor rectangle cuts and that covers part of the first
//   2  a draw that the scissor rectangle cuts on all sides, then, without the scissor test, a
//      clear of one rectangle that covers part of the draw and part of the background
// All rectangles are in pixels of the target, and exclude their right and bottom edges.
//
// Builds: -DPIPELINE_NATIVE has no readback, and imports only Direct3DCreate9. For Wine,
// -DFIXTURE_GUEST -include guest.h -DSCENE_CAPTURE reads each frame back before its Present,
// writes it to a new file in the current directory, 0.bgra to 2.bgra (from the top down, with
// an alpha of 255), and checks it.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>

int PipelineTest(HWND hwnd);

enum { Width = 320, Height = 200, Frames = 3 };

static const D3DCOLOR backgrounds[Frames] = {0xff102030, 0xff304050, 0xff506070};
enum { Orange = 0xe08020, Green = 0x20c060, Violet = 0x8040e0, Yellow = 0xffff00, Blue = 0x2060ff };
#define OPAQUE_COLOR(rgb) (0xff000000u | (DWORD)(rgb))

// Frame 0: the viewport is x 60..259, y 40..159.
static const D3DVIEWPORT9 fullViewport = {0, 0, Width, Height, 0.f, 1.f};
static const D3DVIEWPORT9 smallViewport = {60, 40, 200, 120, 0.f, 1.f};
static const D3DRECT viewportRects[3] = {{20, 20, 140, 100}, {100, 80, 200, 140}, {220, 120, 300, 190}};
// Frame 1
static const RECT firstScissor = {40, 30, 180, 130}, secondScissor = {120, 80, 280, 170};
static const D3DRECT scissoredRect = {90, 60, 240, 150};
// Frame 2
static const RECT drawScissor = {80, 50, 240, 150};
static const D3DRECT crossingRect = {200, 110, 290, 180};

// A strip that runs clockwise on screen. All of its edges are outside the scissor rectangle.
typedef struct { float x, y, z, rhw; D3DCOLOR color; } Vertex;
static const Vertex quad[4] = {
    {40.25f, 30.25f, .5f, 1.f, OPAQUE_COLOR(Yellow)}, {280.25f, 30.25f, .5f, 1.f, OPAQUE_COLOR(Yellow)},
    {40.25f, 170.25f, .5f, 1.f, OPAQUE_COLOR(Yellow)}, {280.25f, 170.25f, .5f, 1.f, OPAQUE_COLOR(Yellow)}
};

static IDirect3D9 *d3d;
static IDirect3DDevice9 *device;
static IDirect3DSurface9 *backBuffer;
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
#define STATE(state, value) OK(IDirect3DDevice9_SetRenderState(device, state, value))
#define STAGE(state, value) OK(IDirect3DDevice9_SetTextureStageState(device, 0, state, value))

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
    OK(IDirect3DDevice9_GetBackBuffer(device, 0, 0, D3DBACKBUFFER_TYPE_MONO, &backBuffer));
#ifdef SCENE_CAPTURE
    OK(IDirect3DDevice9_CreateOffscreenPlainSurface(device, Width, Height, D3DFMT_X8R8G8B8, D3DPOOL_SYSTEMMEM,
                                                    &readback, NULL));
#endif
    STATE(D3DRS_ZENABLE, D3DZB_FALSE);
    STATE(D3DRS_CULLMODE, D3DCULL_CCW);
    STATE(D3DRS_LIGHTING, FALSE);
    STATE(D3DRS_ALPHABLENDENABLE, FALSE);
    STAGE(D3DTSS_COLOROP, D3DTOP_SELECTARG1);
    STAGE(D3DTSS_COLORARG1, D3DTA_DIFFUSE);
    STAGE(D3DTSS_ALPHAOP, D3DTOP_SELECTARG1);
    STAGE(D3DTSS_ALPHAARG1, D3DTA_DIFFUSE);
    OK(IDirect3DDevice9_SetFVF(device, D3DFVF_XYZRHW | D3DFVF_DIFFUSE));
    return 0;
}

// Release everything, in any state of completion. Nothing may be left holding the device.
static int releaseScene(void)
{
#ifdef SCENE_CAPTURE
    FREE(IDirect3DSurface9, readback);
#endif
    FREE(IDirect3DSurface9, backBuffer);
    const ULONG deviceRefs = device ? IDirect3DDevice9_Release(device) : 0;
    const ULONG d3dRefs = d3d ? IDirect3D9_Release(d3d) : 0;
    device = NULL;
    d3d = NULL;
    CHECK(deviceRefs == 0);
    CHECK(d3dRefs == 0);
    return 0;
}

static HRESULT clear(DWORD count, const D3DRECT *rects, D3DCOLOR color)
{
    return IDirect3DDevice9_Clear(device, count, rects, D3DCLEAR_TARGET, color, 1.f, 0);
}

static int drawFrame(int frame)
{
    // Each frame leaves the full viewport, and the scissor test off.
    OK(clear(0, NULL, backgrounds[frame]));
    if (frame == 0) {
        OK(IDirect3DDevice9_SetViewport(device, &smallViewport));
        OK(clear(3, viewportRects, OPAQUE_COLOR(Orange)));
        OK(IDirect3DDevice9_SetViewport(device, &fullViewport));
    } else if (frame == 1) {
        OK(IDirect3DDevice9_SetScissorRect(device, &firstScissor));
        STATE(D3DRS_SCISSORTESTENABLE, TRUE);
        OK(clear(0, NULL, OPAQUE_COLOR(Green)));
        OK(IDirect3DDevice9_SetScissorRect(device, &secondScissor));
        OK(clear(1, &scissoredRect, OPAQUE_COLOR(Violet)));
        STATE(D3DRS_SCISSORTESTENABLE, FALSE);
    } else {
        OK(IDirect3DDevice9_SetScissorRect(device, &drawScissor));
        STATE(D3DRS_SCISSORTESTENABLE, TRUE);
        OK(IDirect3DDevice9_BeginScene(device));
        OK(IDirect3DDevice9_DrawPrimitiveUP(device, D3DPT_TRIANGLESTRIP, 2, quad, sizeof quad[0]));
        STATE(D3DRS_SCISSORTESTENABLE, FALSE);
        OK(clear(1, &crossingRect, OPAQUE_COLOR(Blue)));
        OK(IDirect3DDevice9_EndScene(device));
    }
    return 0;
}

#ifdef SCENE_CAPTURE
// Pixels away from every edge. Background stands for the frame's own.
enum { Background = -1, Probes = 14 };
static const struct { int x, y, color; } probes[Frames][Probes] = {
    {
        {4, 4, Background}, {316, 196, Background},
        {40, 70, Background}, {100, 30, Background},   // The first rectangle, outside the viewport
        {280, 140, Background}, {240, 175, Background}, // The third, outside the viewport
        {210, 60, Background}, {70, 130, Background},  // The viewport, outside the rectangles
        {64, 44, Orange}, {80, 90, Orange},            // The first
        {120, 90, Orange},                             // The first and second
        {120, 120, Orange}, {180, 130, Orange},        // The second
        {240, 140, Orange}                             // The third
    }, {
        {4, 4, Background}, {316, 196, Background},
        {210, 70, Background}, {100, 140, Background}, // The rectangle, outside both scissors
        {260, 100, Background}, {260, 160, Background}, // The second scissor, outside the rectangle
        {60, 50, Green}, {60, 110, Green},             // The first scissor alone
        {100, 70, Green}, {150, 70, Green}, {110, 100, Green}, // With the part of the rectangle that is cut
        {150, 100, Violet},                            // Over the first clear
        {220, 100, Violet}, {220, 140, Violet}         // Over the background
    }, {
        {4, 4, Background}, {316, 196, Background},
        {60, 100, Background}, {160, 40, Background},  // The quad, outside the scissor
        {260, 80, Background}, {160, 160, Background},
        {100, 70, Yellow}, {100, 140, Yellow}, {220, 70, Yellow}, {180, 130, Yellow},
        {220, 130, Blue},                              // Over the draw
        {260, 130, Blue}, {220, 160, Blue},            // Over the part of the quad that was cut
        {286, 176, Blue}                               // Outside the quad
    }
};

static DWORD *rowOf(const D3DLOCKED_RECT *image, int y)
{
    return (DWORD *)((BYTE *)image->pBits + y * image->Pitch);
}

static int checkImage(const D3DLOCKED_RECT *image, int frame)
{
    for (int i = 0; i < Probes; ++i) {
        const int color = probes[frame][i].color;
        const DWORD expected = color == Background ? backgrounds[frame] : OPAQUE_COLOR(color);
        // The X byte is undefined.
        CHECK(((rowOf(image, probes[frame][i].y)[probes[frame][i].x] ^ expected) & 0xffffff) == 0);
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
    }
    return 0;
}

int PipelineTest(HWND hwnd)
{
    const int result = runScene(hwnd);
    const int released = releaseScene();
    return result ? result : released;
}
