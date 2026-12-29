// ColorFill, StretchRect and GetRenderTargetData, written against the SDK's Direct3D 9 headers.
//
// blit.sh runs this program with Wine's builtin d3d9.dll and then with ours. Standard output
// belongs to the protocol of blit-submit.c, so all messages go to standard error. The first
// failure ends the program with status 1.
#define COBJMACROS
#include <windows.h>
#include <d3d9.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

enum { BackWidth = 320, BackHeight = 200, Width = 13, Height = 9, WideWidth = 349, WideHeight = 195 };

static IDirect3DDevice9 *device;
static BOOL builtin;
static DWORD want[BackHeight][WideWidth]; // expected pixels of the surface under test

static void expect(int line, const char *what, HRESULT got, HRESULT wanted)
{
    if (got == wanted) return;
    fprintf(stderr, "blit.c:%d: %s: got %08lx, want %08lx\n", line, what, (DWORD)got, (DWORD)wanted);
    exit(1);
}
#define OK(call) expect(__LINE__, #call, (call), D3D_OK)
#define INVALID(call) expect(__LINE__, #call, (call), D3DERR_INVALIDCALL)
#define UNSUPPORTED(call) expect(__LINE__, #call, (call), D3DERR_NOTAVAILABLE)
#define CHECK(condition) expect(__LINE__, #condition, (condition) ? D3D_OK : E_FAIL, D3D_OK)

// Direct3D forbids these calls. Wine 9.0 allows some of them and other versions may not, so
// accept either result from Wine, and require ours to fail.
static void forbidden(int line, const char *what, HRESULT got)
{
    fprintf(stderr, "blit.c:%d: %s: %s: %08lx\n", line, builtin ? "builtin" : "ours", what, (DWORD)got);
    if (!builtin || got != D3D_OK) expect(line, what, got, D3DERR_INVALIDCALL);
}
#define FORBIDDEN(call) forbidden(__LINE__, #call, (call))

static HRESULT fill(IDirect3DSurface9 *surface, const RECT *rect, D3DCOLOR color)
{
    return IDirect3DDevice9_ColorFill(device, surface, rect, color);
}

static HRESULT stretch(IDirect3DSurface9 *src, const RECT *from, IDirect3DSurface9 *dst, const RECT *to,
                       D3DTEXTUREFILTERTYPE filter)
{
    return IDirect3DDevice9_StretchRect(device, src, from, dst, to, filter);
}

static HRESULT readback(IDirect3DSurface9 *src, IDirect3DSurface9 *dst)
{
    return IDirect3DDevice9_GetRenderTargetData(device, src, dst);
}

static IDirect3DSurface9 *plain(int width, int height, D3DFORMAT format, D3DPOOL pool)
{
    IDirect3DSurface9 *surface = NULL;
    OK(IDirect3DDevice9_CreateOffscreenPlainSurface(device, width, height, format, pool, &surface, NULL));
    return surface;
}

static IDirect3DSurface9 *target(int width, int height)
{
    IDirect3DSurface9 *surface = NULL;
    OK(IDirect3DDevice9_CreateRenderTarget(device, width, height, D3DFMT_A8R8G8B8, D3DMULTISAMPLE_NONE, 0, FALSE,
                                           &surface, NULL));
    return surface;
}

// Different in every pixel of a Width x Height surface, alpha included.
static DWORD pattern(int x, int y)
{
    return (DWORD)(0x10 + x * 0x11) << 24 | (DWORD)(0x20 + y * 0x13) << 16 | (DWORD)(x * 0x13) << 8 | (DWORD)(y * 0x17);
}

static void expectColor(RECT r, DWORD color)
{
    for (int y = r.top; y < r.bottom; ++y)
        for (int x = r.left; x < r.right; ++x) want[y][x] = color;
}

// Expect the pattern from (fromX, fromY), with every pixel scaleX x scaleY large.
static void expectPattern(RECT r, int fromX, int fromY, int scaleX, int scaleY)
{
    for (int y = r.top; y < r.bottom; ++y)
        for (int x = r.left; x < r.right; ++x)
            want[y][x] = pattern(fromX + (x - r.left) / scaleX, fromY + (y - r.top) / scaleY);
}

static D3DLOCKED_RECT lock(IDirect3DSurface9 *surface, int width, DWORD flags)
{
    D3DLOCKED_RECT locked = {0};
    OK(IDirect3DSurface9_LockRect(surface, &locked, NULL, flags));
    CHECK(locked.pBits && locked.Pitch >= width * 4);
    return locked;
}

static DWORD *rowOf(D3DLOCKED_RECT locked, int y) { return (DWORD *)((BYTE *)locked.pBits + y * locked.Pitch); }

static BOOL near1(DWORD a, DWORD b)
{
    for (int shift = 0; shift < 32; shift += 8)
        if (abs((int)(a >> shift & 255) - (int)(b >> shift & 255)) > 1) return FALSE;
    return TRUE;
}

// Compare a lockable surface with want[]. Pixels in loose, if any, may be off by 1 per channel.
static void compare(int line, IDirect3DSurface9 *surface, const RECT *loose)
{
    D3DSURFACE_DESC desc;
    OK(IDirect3DSurface9_GetDesc(surface, &desc));
    // The X byte is undefined in Direct3D. Ours promises to read it as opaque.
    const DWORD opaque = desc.Format == D3DFMT_X8R8G8B8 ? 0xff000000 : 0;
    const DWORD ignored = builtin ? opaque : 0;
    const D3DLOCKED_RECT locked = lock(surface, (int)desc.Width, D3DLOCK_READONLY);
    for (int y = 0; y < (int)desc.Height; ++y)
        for (int x = 0; x < (int)desc.Width; ++x) {
            const DWORD got = rowOf(locked, y)[x] | ignored, wanted = want[y][x] | opaque;
            if (got == wanted || (loose && PtInRect(loose, (POINT){x, y}) && near1(got, wanted))) continue;
            fprintf(stderr, "blit.c:%d: pixel %d,%d: got %08lx, want %08lx\n", line, x, y, got, wanted);
            exit(1);
        }
    OK(IDirect3DSurface9_UnlockRect(surface));
}

// Read a target back over different contents, and compare.
static void verify(int line, IDirect3DSurface9 *surface, IDirect3DSurface9 *memory, const RECT *loose)
{
    D3DSURFACE_DESC desc;
    OK(IDirect3DSurface9_GetDesc(memory, &desc));
    const D3DLOCKED_RECT locked = lock(memory, (int)desc.Width, 0);
    for (int y = 0; y < (int)desc.Height; ++y)
        for (int x = 0; x < (int)desc.Width; ++x) rowOf(locked, y)[x] = ~want[y][x];
    OK(IDirect3DSurface9_UnlockRect(memory));
    expect(line, "GetRenderTargetData", readback(surface, memory), D3D_OK);
    compare(line, memory, loose);
}
#define VERIFY(surface, memory, loose) verify(__LINE__, surface, memory, loose)

// Different in every pixel of a wide surface: the multiplier is odd.
static DWORD widePattern(int x, int y) { return ((DWORD)y << 16 | (DWORD)x) * 0x9e3779b1u; }

// Our DLL moves at most 256 KiB at a time, so these surfaces and rectangles take several transfers.
static void testWide(void)
{
    const RECT all = {0, 0, WideWidth, WideHeight};
    const RECT from = {2, 3, WideWidth, WideHeight}, to = {1, 2, WideWidth - 1, WideHeight - 1};
    _Static_assert((WideWidth - 2) * (WideHeight - 3) * 4 > 262144, "the rectangles exceed one transfer");
    IDirect3DSurface9 *source = plain(WideWidth, WideHeight, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT);
    IDirect3DSurface9 *memory = plain(WideWidth, WideHeight, D3DFMT_A8R8G8B8, D3DPOOL_SYSTEMMEM);
    IDirect3DSurface9 *first = target(WideWidth, WideHeight), *second = target(WideWidth, WideHeight);
    const D3DLOCKED_RECT locked = lock(source, WideWidth, 0);
    for (int y = 0; y < WideHeight; ++y)
        for (int x = 0; x < WideWidth; ++x) rowOf(locked, y)[x] = widePattern(x, y);
    OK(IDirect3DSurface9_UnlockRect(source));

    // Write at an offset. The edges keep the fill.
    OK(fill(first, NULL, 0x5a112233));
    OK(stretch(source, &from, first, &to, D3DTEXF_NONE));
    expectColor(all, 0x5a112233);
    for (int y = to.top; y < to.bottom; ++y)
        for (int x = to.left; x < to.right; ++x)
            want[y][x] = widePattern(from.left + x - to.left, from.top + y - to.top);
    VERIFY(first, memory, NULL);

    // Read at that offset, and write at another.
    OK(fill(second, NULL, 0xa5445566));
    OK(stretch(first, &to, second, &from, D3DTEXF_NONE));
    expectColor(all, 0xa5445566);
    for (int y = from.top; y < from.bottom; ++y)
        for (int x = from.left; x < from.right; ++x) want[y][x] = widePattern(x, y);
    VERIFY(second, memory, NULL);

    IDirect3DSurface9_Release(second);
    IDirect3DSurface9_Release(first);
    IDirect3DSurface9_Release(memory);
    IDirect3DSurface9_Release(source);
}

int main(void)
{
    const char *overrides = getenv("WINEDLLOVERRIDES");
    builtin = overrides && strstr(overrides, "d3d9=b");
    CHECK(builtin || (overrides && strstr(overrides, "d3d9=n")));

    const HWND window = CreateWindowW(L"STATIC", L"blit", WS_POPUP, 0, 0, BackWidth, BackHeight, NULL, NULL,
                                      GetModuleHandleW(NULL), NULL);
    CHECK(window);
    IDirect3D9 *d3d = Direct3DCreate9(D3D_SDK_VERSION);
    CHECK(d3d);
    D3DPRESENT_PARAMETERS pp = {
        .BackBufferWidth = BackWidth, .BackBufferHeight = BackHeight, .BackBufferFormat = D3DFMT_X8R8G8B8,
        .BackBufferCount = 1, .SwapEffect = D3DSWAPEFFECT_DISCARD, .hDeviceWindow = window, .Windowed = TRUE
    };
    OK(IDirect3D9_CreateDevice(d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, window, D3DCREATE_SOFTWARE_VERTEXPROCESSING,
                               &pp, &device));

    const RECT all = {0, 0, Width, Height}, backAll = {0, 0, BackWidth, BackHeight};
    IDirect3DSurface9 *back = NULL, *level = NULL;
    IDirect3DTexture9 *texture = NULL;
    OK(IDirect3DDevice9_GetBackBuffer(device, 0, 0, D3DBACKBUFFER_TYPE_MONO, &back));
    OK(IDirect3DDevice9_CreateTexture(device, Width, Height, 1, D3DUSAGE_RENDERTARGET, D3DFMT_A8R8G8B8,
                                      D3DPOOL_DEFAULT, &texture, NULL));
    OK(IDirect3DTexture9_GetSurfaceLevel(texture, 0, &level));
    IDirect3DSurface9 *color = target(Width, Height), *copy = target(Width, Height);
    IDirect3DSurface9 *source = plain(Width, Height, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT);
    IDirect3DSurface9 *tiny = plain(2, 2, D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT);
    IDirect3DSurface9 *memory = plain(Width, Height, D3DFMT_A8R8G8B8, D3DPOOL_SYSTEMMEM);
    IDirect3DSurface9 *memoryX = plain(Width, Height, D3DFMT_X8R8G8B8, D3DPOOL_SYSTEMMEM);
    IDirect3DSurface9 *memoryTiny = plain(2, 2, D3DFMT_A8R8G8B8, D3DPOOL_SYSTEMMEM);
    IDirect3DSurface9 *memoryBack = plain(BackWidth, BackHeight, D3DFMT_X8R8G8B8, D3DPOOL_SYSTEMMEM);

    D3DLOCKED_RECT locked = lock(source, Width, 0);
    for (int y = 0; y < Height; ++y)
        for (int x = 0; x < Width; ++x) rowOf(locked, y)[x] = pattern(x, y);
    OK(IDirect3DSurface9_UnlockRect(source));

    // A fill of the bound target comes after the clear before it.
    OK(IDirect3DDevice9_SetRenderTarget(device, 0, color));
    OK(IDirect3DDevice9_Clear(device, 0, NULL, D3DCLEAR_TARGET, 0x40203050, 1.f, 0));
    const RECT filled = {2, 3, 9, 7};
    OK(fill(color, &filled, 0x80c01122));
    expectColor(all, 0x40203050);
    expectColor(filled, 0x80c01122);
    VERIFY(color, memory, NULL);

    // An unscaled rectangle.
    const RECT moved = {7, 5, 12, 8};
    OK(stretch(source, &(RECT){1, 2, 6, 5}, color, &moved, D3DTEXF_NONE));
    expectPattern(moved, 1, 2, 1, 1);
    VERIFY(color, memory, NULL);

    // 4x2 to 8x6 pixels.
    const RECT scaled = {2, 1, 10, 7};
    OK(stretch(source, &(RECT){3, 1, 7, 3}, color, &scaled, D3DTEXF_POINT));
    expectPattern(scaled, 3, 1, 2, 3);
    VERIFY(color, memory, NULL);

    // 2x2 to 4x4 pixels. The weights are quarters and the channels multiples of 16, so every
    // result is an integer before rounding.
    static const DWORD corners[2][2] = {{0x2080f010, 0xe0104090}, {0x60f00050, 0xa04080d0}};
    static const DWORD weights[4] = {0, 1, 3, 4};
    locked = lock(tiny, 2, 0);
    for (int y = 0; y < 2; ++y)
        for (int x = 0; x < 2; ++x) rowOf(locked, y)[x] = corners[y][x];
    OK(IDirect3DSurface9_UnlockRect(tiny));
    const RECT smooth = {5, 3, 9, 7};
    OK(stretch(tiny, NULL, color, &smooth, D3DTEXF_LINEAR));
    for (int y = 0; y < 4; ++y)
        for (int x = 0; x < 4; ++x) {
            DWORD value = 0;
            for (int shift = 0; shift < 32; shift += 8) {
                DWORD sum = 0;
                for (int i = 0; i < 4; ++i)
                    sum += (corners[i / 2][i % 2] >> shift & 255) * (i % 2 ? weights[x] : 4 - weights[x]) *
                           (i / 2 ? weights[y] : 4 - weights[y]);
                value |= sum / 16 << shift;
            }
            want[smooth.top + y][smooth.left + x] = value;
        }
    VERIFY(color, memory, &smooth);

    // Calls that both DLLs reject, without changing the target.
    const RECT outside = {Width - 2, 0, Width + 2, 4}, inside = {0, 0, 4, 4};
    INVALID(fill(memory, NULL, 0xffffffff));
    INVALID(stretch(source, &outside, color, &inside, D3DTEXF_NONE));
    INVALID(stretch(source, &inside, color, &outside, D3DTEXF_NONE));
    INVALID(readback(NULL, memory));
    INVALID(readback(color, NULL));
    // Direct3D allows these. Ours only handles 32-bit BGRA, and must say so.
    if (!builtin) {
        IDirect3DSurface9 *packed = plain(Width, Height, D3DFMT_R5G6B5, D3DPOOL_DEFAULT);
        UNSUPPORTED(fill(packed, NULL, 0xffffffff));
        UNSUPPORTED(stretch(packed, NULL, color, NULL, D3DTEXF_NONE));
        UNSUPPORTED(stretch(source, NULL, packed, NULL, D3DTEXF_NONE));
        IDirect3DSurface9_Release(packed);
    }
    VERIFY(color, memory, &smooth);

    // Into a texture, then a direct copy between whole targets.
    OK(stretch(source, NULL, level, NULL, D3DTEXF_NONE));
    OK(stretch(level, NULL, copy, NULL, D3DTEXF_NONE));
    expectPattern(all, 0, 0, 1, 1);
    VERIFY(level, memory, NULL);
    VERIFY(copy, memory, NULL);

    // Offscreen plain surfaces can be filled too.
    OK(fill(source, &filled, 0x12345678));
    expectColor(filled, 0x12345678);
    compare(__LINE__, source, NULL);

    testWide();

    // The implicit back buffer, with a scaled rectangle from a target.
    OK(IDirect3DDevice9_SetRenderTarget(device, 0, back));
    const RECT panel = {101, 51, 201, 151}, enlarged = {20, 30, 20 + 3 * Width, 30 + 3 * Height};
    OK(fill(back, NULL, 0x00102030));
    OK(fill(back, &panel, 0x7fe08040));
    OK(stretch(level, NULL, back, &enlarged, D3DTEXF_POINT));
    expectColor(backAll, 0x00102030);
    expectColor(panel, 0x7fe08040);
    expectPattern(enlarged, 0, 0, 3, 3);
    VERIFY(back, memoryBack, NULL);

    // Last, because Wine may write to the destinations.
    FORBIDDEN(readback(color, memoryTiny)); // size
    FORBIDDEN(readback(color, memoryX));    // format
    FORBIDDEN(readback(color, source));     // destination pool
    FORBIDDEN(readback(source, memory));    // not a target
    FORBIDDEN(stretch(color, NULL, source, NULL, D3DTEXF_NONE)); // target to offscreen plain
    FORBIDDEN(stretch(memory, NULL, color, NULL, D3DTEXF_NONE)); // source pool
    FORBIDDEN(stretch(color, NULL, memory, NULL, D3DTEXF_NONE)); // destination pool

    VERIFY(back, memoryBack, NULL);
    OK(IDirect3DDevice9_Present(device, NULL, NULL, NULL, NULL));

    IDirect3DSurface9 *const surfaces[] = {
        back, level, color, copy, source, tiny, memory, memoryX, memoryTiny, memoryBack
    };
    for (size_t i = 0; i < sizeof surfaces / sizeof *surfaces; ++i) IDirect3DSurface9_Release(surfaces[i]);
    CHECK(IDirect3DTexture9_Release(texture) == 0);
    CHECK(IDirect3DDevice9_Release(device) == 0);
    CHECK(IDirect3D9_Release(d3d) == 0);
    CHECK(DestroyWindow(window));
    return 0;
}
