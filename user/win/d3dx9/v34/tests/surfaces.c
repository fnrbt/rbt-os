// D3DXLoadSurfaceFromMemory, D3DXLoadSurfaceFromSurface and D3DXFilterTexture on synthetic images, as
// part of the consumer in consumer.c, which owns the process heap and checks it for leaks. testSurfaces
// returns 0 or the failing line. When a table of cases is involved, the line alone does not name the
// case. The expected pixels were worked out by hand.
//
// The surfaces are fakes with real storage: padded rows between guard bytes. They record locks and
// references. Slots of methods that D3DX has no reason to call are null.
#define CONST_VTABLE
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3dx9.h>

#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)
#define RUN(call) do { const int line = (call); if (line) return line; } while (0)
#define COUNT(array) (sizeof(array) / sizeof *(array))
#define FAILURE D3DERR_DRIVERINTERNALERROR // what a failing method returns

int testSurfaces(void);

// --- fake surfaces --------------------------------------------------------------------

enum { Margin = 32, Padding = 12, SurfaceBytes = 512 };
enum Step { GetDesc, Lock, Unlock, Steps, Never = Steps };

struct Surface {
    IDirect3DSurface9 iface; // first, so that a pointer to it is one to the Surface
    D3DFORMAT format;
    LONG width, height, unit, pitch; // unit: bytes per pixel, or per block if it is compressed
    LONG block;                      // the side of a block in pixels, or 1
    enum Step failing;
    // Recorded
    UINT calls[Steps];
    UINT reads, writes; // successful locks with D3DLOCK_READONLY, and with no flags
    LONG references;
    BOOL locked, misused;
    BYTE bytes[SurfaceBytes], before[SurfaceBytes]; // the first pixel is at Margin
};

static struct Surface source, target;

static HRESULT step(struct Surface *s, enum Step which)
{
    ++s->calls[which];
    return s->failing == which ? FAILURE : D3D_OK;
}

static ULONG WINAPI surfaceAddRef(IDirect3DSurface9 *iface)
{
    return (ULONG)++((struct Surface *)iface)->references;
}

static ULONG WINAPI surfaceRelease(IDirect3DSurface9 *iface)
{
    struct Surface *const s = (struct Surface *)iface;
    // The owner's reference is not D3DX's to release, and a locked surface must not be let go.
    if (s->references <= 1 || s->locked) s->misused = TRUE;
    return (ULONG)--s->references;
}

static void describe(const struct Surface *s, D3DSURFACE_DESC *out)
{
    out->Format = s->format;
    out->Type = D3DRTYPE_SURFACE;
    out->Usage = 0;
    out->Pool = D3DPOOL_MANAGED;
    out->MultiSampleType = D3DMULTISAMPLE_NONE;
    out->MultiSampleQuality = 0;
    out->Width = (UINT)s->width;
    out->Height = (UINT)s->height;
}

static HRESULT WINAPI surfaceDesc(IDirect3DSurface9 *iface, D3DSURFACE_DESC *out)
{
    struct Surface *const s = (struct Surface *)iface;
    const HRESULT hr = step(s, GetDesc);
    if (SUCCEEDED(hr)) describe(s, out);
    return hr;
}

static HRESULT WINAPI surfaceLock(IDirect3DSurface9 *iface, D3DLOCKED_RECT *out, const RECT *rect, DWORD flags)
{
    struct Surface *const s = (struct Surface *)iface;
    const HRESULT hr = step(s, Lock);
    out->pBits = NULL;
    out->Pitch = 0;
    if (FAILED(hr)) return hr;
    if (s->locked || (flags && flags != D3DLOCK_READONLY) ||
        (rect && (rect->left < 0 || rect->top < 0 || rect->left >= rect->right || rect->top >= rect->bottom ||
                  rect->right > s->width || rect->bottom > s->height || rect->left % s->block ||
                  rect->top % s->block || (rect->right % s->block && rect->right != s->width) ||
                  (rect->bottom % s->block && rect->bottom != s->height)))) {
        s->misused = TRUE;
        return D3DERR_INVALIDCALL;
    }
    s->locked = TRUE;
    if (flags) ++s->reads;
    else ++s->writes;
    out->Pitch = s->pitch;
    out->pBits = s->bytes + Margin + (rect ? rect->top / s->block * s->pitch + rect->left / s->block * s->unit : 0);
    return hr;
}

// It ends the lock even if it fails.
static HRESULT WINAPI surfaceUnlock(IDirect3DSurface9 *iface)
{
    struct Surface *const s = (struct Surface *)iface;
    if (!s->locked) s->misused = TRUE;
    s->locked = FALSE;
    return step(s, Unlock);
}

static const IDirect3DSurface9Vtbl surfaceMethods = {
    .AddRef = surfaceAddRef, .Release = surfaceRelease, .GetDesc = surfaceDesc, .LockRect = surfaceLock,
    .UnlockRect = surfaceUnlock
};

// Undo all changes since the setup and forget what was recorded.
static void restore(struct Surface *s)
{
    s->failing = Never;
    for (UINT i = 0; i < Steps; ++i) s->calls[i] = 0;
    s->reads = s->writes = 0;
    s->references = 1;
    s->locked = s->misused = FALSE;
    for (UINT i = 0; i < SurfaceBytes; ++i) s->bytes[i] = s->before[i];
}

// Pixels are little-endian. Without any, the image is as arbitrary as the bytes around it.
static void setup(struct Surface *s, DWORD format, LONG unit, LONG width, LONG height, const DWORD *pixels)
{
    s->iface.lpVtbl = &surfaceMethods;
    s->format = (D3DFORMAT)format;
    s->unit = unit;
    s->block = 1;
    s->width = width;
    s->height = height;
    s->pitch = width * unit + Padding;
    for (UINT i = 0; i < SurfaceBytes; ++i) s->before[i] = (BYTE)(i * 37 + 11);
    for (LONG i = 0; pixels && i < width * height; ++i)
        for (LONG j = 0; j < unit; ++j)
            s->before[Margin + i / width * s->pitch + i % width * unit + j] = (BYTE)(pixels[i] >> 8 * j);
    restore(s);
}

static DWORD pixelOf(const struct Surface *s, const BYTE *bytes, LONG x, LONG y)
{
    DWORD pixel = 0;
    for (LONG j = 0; j < s->unit; ++j) pixel |= (DWORD)bytes[Margin + y * s->pitch + x * s->unit + j] << 8 * j;
    return pixel;
}

// Within `area`, or everywhere if it is null, the pixels are as expected in the bits of `mask`. All other
// bytes, including padding and guards, are as they were.
static BOOL holds(const struct Surface *s, const RECT *area, const DWORD *pixels, DWORD mask)
{
    const RECT all = {0, 0, s->width, s->height}, *const r = area ? area : &all;
    for (LONG i = 0; i < SurfaceBytes; ++i) {
        const LONG at = i - Margin;
        BYTE expected = s->before[i], bits = 0xff;
        if (at >= 0) {
            const LONG x = at % s->pitch / s->unit, y = at / s->pitch, shift = at % s->pitch % s->unit * 8;
            if (x >= r->left && x < r->right && y >= r->top && y < r->bottom) {
                expected = (BYTE)(pixels[(y - r->top) * (r->right - r->left) + x - r->left] >> shift);
                bits = (BYTE)(mask >> shift);
            }
        }
        if ((s->bytes[i] ^ expected) & bits) return FALSE;
    }
    return TRUE;
}

static BOOL unchanged(const struct Surface *s)
{
    static const RECT none = {0, 0, 0, 0};
    return holds(s, &none, NULL, 0);
}

// Nothing is left locked or referenced, and nothing was locked twice or unlocked without a lock.
static BOOL settled(const struct Surface *s) { return !s->locked && !s->misused && s->references == 1; }

// --- loading ----------------------------------------------------------------------------

static HRESULT fromSurface(const RECT *to, const RECT *from, DWORD filter, D3DCOLOR key)
{
    return D3DXLoadSurfaceFromSurface(&target.iface, NULL, to, &source.iface, NULL, from, filter, key);
}

// The source's storage as plain memory
static HRESULT fromMemory(const RECT *to, const RECT *from, DWORD filter, D3DCOLOR key)
{
    return D3DXLoadSurfaceFromMemory(&target.iface, NULL, to, source.bytes + Margin, source.format,
                                     (UINT)source.pitch, NULL, from, filter, key);
}

// Both functions succeed with the same pixels, lock no more than they need and leave the source alone.
static BOOL loads(const RECT *to, const RECT *from, DWORD filter, D3DCOLOR key, const DWORD *expected, DWORD mask)
{
    const RECT all = {0, 0, source.width, source.height};
    for (UINT memory = 0; memory < 2; ++memory) {
        restore(&source);
        restore(&target);
        const HRESULT hr = memory ? fromMemory(to, from ? from : &all, filter, key) : fromSurface(to, from, filter, key);
        if (hr != D3D_OK || !settled(&source) || !settled(&target)) return FALSE;
        if (source.reads != !memory || source.writes || target.reads || target.writes != 1) return FALSE;
        if (!unchanged(&source) || !holds(&target, to, expected, mask)) return FALSE;
    }
    return TRUE;
}

static int testFormats(void)
{
    static const struct { DWORD from; LONG fromUnit; DWORD to; LONG toUnit; DWORD mask, in[2], out[2]; } cases[] = {
        // The same format keeps all bits, even unused ones.
        {D3DFMT_A8R8G8B8, 4, D3DFMT_A8R8G8B8, 4, 0xffffffff, {0x12345678, 0x00abcdef}, {0x12345678, 0x00abcdef}},
        {D3DFMT_X8R8G8B8, 4, D3DFMT_X8R8G8B8, 4, 0xffffffff, {0x12345678, 0x00abcdef}, {0x12345678, 0x00abcdef}},
        {D3DFMT_X1R5G5B5, 2, D3DFMT_X1R5G5B5, 2, 0xffffffff, {0x8421, 0x1234}, {0x8421, 0x1234}},
        {D3DFMT_X4R4G4B4, 2, D3DFMT_X4R4G4B4, 2, 0xffffffff, {0xa123, 0x0456}, {0xa123, 0x0456}},
        {D3DFMT_R8G8B8, 3, D3DFMT_R8G8B8, 3, 0xffffffff, {0x345678, 0xabcdef}, {0x345678, 0xabcdef}},
        // Order
        {D3DFMT_A8R8G8B8, 4, D3DFMT_A8B8G8R8, 4, 0xffffffff, {0x12345678, 0xfedcba98}, {0x12785634, 0xfe98badc}},
        {D3DFMT_A8B8G8R8, 4, D3DFMT_A8R8G8B8, 4, 0xffffffff, {0x12785634, 0xfe98badc}, {0x12345678, 0xfedcba98}},
        {D3DFMT_A8R8G8B8, 4, D3DFMT_R8G8B8, 3, 0xffffffff, {0x12345678, 0x00abcdef}, {0x345678, 0xabcdef}},
        // Without alpha, the source is opaque.
        {D3DFMT_X8R8G8B8, 4, D3DFMT_A8R8G8B8, 4, 0xffffffff, {0x12345678, 0x00000000}, {0xff345678, 0xff000000}},
        {D3DFMT_X8B8G8R8, 4, D3DFMT_A8R8G8B8, 4, 0xffffffff, {0x12345678, 0x00000000}, {0xff785634, 0xff000000}},
        {D3DFMT_R8G8B8, 3, D3DFMT_A8R8G8B8, 4, 0xffffffff, {0x345678, 0xabcdef}, {0xff345678, 0xffabcdef}},
        // A8 is black with the given alpha, and stores nothing but alpha.
        {D3DFMT_A8, 1, D3DFMT_A8, 1, 0xffffffff, {0x12, 0xfe}, {0x12, 0xfe}},
        {D3DFMT_A8, 1, D3DFMT_A8R8G8B8, 4, 0xffffffff, {0x12, 0xfe}, {0x12000000, 0xfe000000}},
        {D3DFMT_A8R8G8B8, 4, D3DFMT_A8, 1, 0xffffffff, {0x12345678, 0xfedcba98}, {0x12, 0xfe}},
        {D3DFMT_X8R8G8B8, 4, D3DFMT_A8, 1, 0xffffffff, {0x12345678, 0x00000000}, {0xff, 0xff}},
        // Expansion repeats the high bits.
        {D3DFMT_R5G6B5, 2, D3DFMT_A8R8G8B8, 4, 0xffffffff, {0x8410, 0x0861}, {0xff848284, 0xff080c08}},
        {D3DFMT_A1R5G5B5, 2, D3DFMT_A8R8G8B8, 4, 0xffffffff, {0xc210, 0x0421}, {0xff848484, 0x00080808}},
        {D3DFMT_X1R5G5B5, 2, D3DFMT_A8R8G8B8, 4, 0xffffffff, {0x4210, 0x7fff}, {0xff848484, 0xffffffff}},
        {D3DFMT_A4R4G4B4, 2, D3DFMT_A8R8G8B8, 4, 0xffffffff, {0x1234, 0xf08a}, {0x11223344, 0xff0088aa}},
        {D3DFMT_X4R4G4B4, 2, D3DFMT_A8R8G8B8, 4, 0xffffffff, {0x1234, 0xf08a}, {0xff223344, 0xff0088aa}},
        // Reduction drops the low bits.
        {D3DFMT_A8R8G8B8, 4, D3DFMT_R5G6B5, 2, 0xffffffff, {0xff87fb07, 0x00f80307}, {0x87c0, 0xf800}},
        {D3DFMT_A8R8G8B8, 4, D3DFMT_A1R5G5B5, 2, 0xffffffff, {0x7fffffff, 0x80070f08}, {0x7fff, 0x8021}},
        {D3DFMT_A8R8G8B8, 4, D3DFMT_A4R4G4B4, 2, 0xffffffff, {0x1f2e3d4c, 0xffefdf0f}, {0x1234, 0xfed0}},
        {D3DFMT_R5G6B5, 2, D3DFMT_A4R4G4B4, 2, 0xffffffff, {0x8410, 0x0861}, {0xf888, 0xf000}},
        // What a conversion writes to unused bits is not specified.
        {D3DFMT_A8R8G8B8, 4, D3DFMT_X8R8G8B8, 4, 0x00ffffff, {0x12345678, 0x00abcdef}, {0x00345678, 0x00abcdef}},
        {D3DFMT_A8R8G8B8, 4, D3DFMT_X1R5G5B5, 2, 0x7fff, {0x00ff0807, 0xffffffff}, {0x7c20, 0x7fff}}
    };
    for (UINT i = 0; i < COUNT(cases); ++i) {
        setup(&source, cases[i].from, cases[i].fromUnit, 2, 1, cases[i].in);
        setup(&target, cases[i].to, cases[i].toUnit, 2, 1, NULL);
        CHECK(loads(NULL, NULL, D3DX_FILTER_NONE, 0, cases[i].out, cases[i].mask));
    }
    return 0;
}

static int testDither(void)
{
    // Red is 4, halfway between the codes 0 and 1, which are 0 and 8. An ordered 4x4 pattern has its lower
    // thresholds on every other pixel. Green and blue are exactly the codes 32 and 16, and must stay so.
    static const DWORD out[] = {0x0c10, 0x0410, 0x0c10, 0x0410, 0x0410, 0x0c10, 0x0410, 0x0c10,
                                0x0c10, 0x0410, 0x0c10, 0x0410, 0x0410, 0x0c10, 0x0410, 0x0c10};
    DWORD in[COUNT(out)];
    for (UINT i = 0; i < COUNT(in); ++i) in[i] = 0xff048284;
    setup(&source, D3DFMT_A8R8G8B8, 4, 4, 4, in);
    setup(&target, D3DFMT_R5G6B5, 2, 4, 4, NULL);
    CHECK(loads(NULL, NULL, D3DX_FILTER_NONE | D3DX_FILTER_DITHER, 0, out, 0xffffffff));
    return 0;
}

static int testRects(void)
{
    static const RECT from = {1, 1, 3, 4}, to = {2, 0, 4, 3};
    DWORD expected[2 * 3];
    setup(&source, D3DFMT_A8R8G8B8, 4, 5, 4, NULL);
    setup(&target, D3DFMT_A8R8G8B8, 4, 4, 5, NULL);
    for (LONG i = 0; i < 6; ++i) expected[i] = pixelOf(&source, source.before, 1 + i % 2, 1 + i / 2);
    CHECK(loads(&to, &from, D3DX_FILTER_NONE, 0, expected, 0xffffffff));
    CHECK(loads(&to, &from, D3DX_FILTER_POINT, 0, expected, 0xffffffff));
    return 0;
}

static int testColorKey(void)
{
    static const DWORD colors[] = {0xff00ff00, 0x8000ff00, 0xff00ff01, 0x00000000};
    static const DWORD keyed[] = {0x00000000, 0x8000ff00, 0xff00ff01, 0x00000000};
    setup(&source, D3DFMT_A8R8G8B8, 4, 4, 1, colors);
    setup(&target, D3DFMT_A8R8G8B8, 4, 4, 1, NULL);
    CHECK(loads(NULL, NULL, D3DX_FILTER_NONE, 0xff00ff00, keyed, 0xffffffff));
    CHECK(loads(NULL, NULL, D3DX_FILTER_NONE, 0x0000ff00, colors, 0xffffffff)); // alpha matters
    CHECK(loads(NULL, NULL, D3DX_FILTER_NONE, 0, colors, 0xffffffff));

    // The key is compared with the opaque color, not with unused or packed bits.
    static const DWORD unused[] = {0x1200ff00, 0x0000ff00, 0x0000ff01};
    static const DWORD unusedKeyed[] = {0, 0, 0xff00ff01}, unusedKept[] = {0xff00ff00, 0xff00ff00, 0xff00ff01};
    setup(&source, D3DFMT_X8R8G8B8, 4, 3, 1, unused);
    setup(&target, D3DFMT_A8R8G8B8, 4, 3, 1, NULL);
    CHECK(loads(NULL, NULL, D3DX_FILTER_NONE, 0xff00ff00, unusedKeyed, 0xffffffff));
    CHECK(loads(NULL, NULL, D3DX_FILTER_NONE, 0x1200ff00, unusedKept, 0xffffffff));
    static const DWORD packed[] = {0x07e0, 0xf800}, packedKeyed[] = {0, 0xffff0000};
    setup(&source, D3DFMT_R5G6B5, 2, 2, 1, packed);
    setup(&target, D3DFMT_A8R8G8B8, 4, 2, 1, NULL);
    CHECK(loads(NULL, NULL, D3DX_FILTER_NONE, 0xff00ff00, packedKeyed, 0xffffffff));
    return 0;
}

// Source and destination are one surface, which cannot be locked twice at a time.
static int testOverlap(void)
{
    static const struct { RECT from, to; } cases[] = {
        {{0, 0, 4, 3}, {1, 1, 5, 4}}, {{1, 1, 5, 4}, {0, 0, 4, 3}}, // down and up
        {{0, 1, 4, 2}, {1, 1, 5, 2}}, {{1, 1, 5, 2}, {0, 1, 4, 2}}  // within a row
    };
    setup(&target, D3DFMT_A8R8G8B8, 4, 5, 4, NULL);
    for (UINT i = 0; i < COUNT(cases); ++i) {
        const RECT *const from = &cases[i].from, *const to = &cases[i].to;
        DWORD expected[4 * 3];
        for (LONG j = 0; j < 4 * (from->bottom - from->top); ++j)
            expected[j] = pixelOf(&target, target.before, from->left + j % 4, from->top + j / 4);
        restore(&target);
        CHECK(D3DXLoadSurfaceFromSurface(&target.iface, NULL, to, &target.iface, NULL, from, D3DX_FILTER_NONE, 0) ==
              D3D_OK);
        CHECK(settled(&target) && target.writes == 1 && holds(&target, to, expected, 0xffffffff));
    }
    return 0;
}

// --- filters ------------------------------------------------------------------------------

static int testUnscaled(void)
{
    static const DWORD in[] = {0x11111111, 0x22222222, 0x33333333, 0x44444444, 0x55555555, 0x66666666};
    // Clipped at the right and bottom
    setup(&source, D3DFMT_A8R8G8B8, 4, 3, 2, in);
    setup(&target, D3DFMT_A8R8G8B8, 4, 2, 1, NULL);
    CHECK(loads(NULL, NULL, D3DX_FILTER_NONE, 0, in, 0xffffffff));
    // Transparent black there, but only in the rectangle
    static const RECT to = {1, 1, 5, 4};
    static const DWORD larger[] = {0x11111111, 0x22222222, 0x33333333, 0, 0x44444444, 0x55555555, 0x66666666, 0,
                                   0, 0, 0, 0};
    setup(&target, D3DFMT_A8R8G8B8, 4, 6, 5, NULL);
    CHECK(loads(&to, NULL, D3DX_FILTER_NONE, 0, larger, 0xffffffff));
    // The default is a plain copy if the size is the same.
    static const DWORD filters[] = {D3DX_DEFAULT, D3DX_FILTER_TRIANGLE | D3DX_FILTER_DITHER};
    setup(&source, D3DFMT_X8R8G8B8, 4, 3, 2, in);
    setup(&target, D3DFMT_X8R8G8B8, 4, 3, 2, NULL);
    for (UINT i = 0; i < COUNT(filters); ++i) CHECK(loads(NULL, NULL, filters[i], 0, in, 0xffffffff));
    return 0;
}

static int testPoint(void)
{
    static const DWORD in[] = {0x11111111, 0x22222222, 0x33333333, 0x44444444, 0x55555555, 0x66666666};
    // Centers at 0.2, 0.6, 1, 1.4 and 1.8
    static const DWORD wide[] = {0x11111111, 0x11111111, 0x22222222, 0x22222222, 0x22222222};
    setup(&source, D3DFMT_A8R8G8B8, 4, 2, 1, in);
    setup(&target, D3DFMT_A8R8G8B8, 4, 5, 1, NULL);
    CHECK(loads(NULL, NULL, D3DX_FILTER_POINT, 0, wide, 0xffffffff));
    // Centers at 0.75 and 2.25 of the second row
    static const DWORD small[] = {0x44444444, 0x66666666};
    setup(&source, D3DFMT_A8R8G8B8, 4, 3, 2, in);
    setup(&target, D3DFMT_A8R8G8B8, 4, 2, 1, NULL);
    CHECK(loads(NULL, NULL, D3DX_FILTER_POINT, 0, small, 0xffffffff));
    return 0;
}

static int testLinear(void)
{
    // Blue is 0 and 200 from left to right, and green is 0 and 100 from top to bottom.
    static const DWORD in[] = {0x80280000, 0x802800c8, 0x80286400, 0x802864c8};
    static const DWORD blue[] = {0, 50, 150, 200}, green[] = {0, 25, 75, 100};
    DWORD expected[16];
    for (UINT i = 0; i < 16; ++i) expected[i] = 0x80280000 | green[i / 4] << 8 | blue[i % 4];
    setup(&source, D3DFMT_A8R8G8B8, 4, 2, 2, in);
    setup(&target, D3DFMT_A8R8G8B8, 4, 4, 4, NULL);
    CHECK(loads(NULL, NULL, D3DX_FILTER_LINEAR | D3DX_FILTER_MIRROR, 0, expected, 0xffffffff));
    // The mirror flags matter only at the edges.
    restore(&source);
    restore(&target);
    CHECK(fromSurface(NULL, NULL, D3DX_FILTER_LINEAR, 0) == D3D_OK && settled(&source) && settled(&target));
    for (LONG y = 1; y < 3; ++y)
        for (LONG x = 1; x < 3; ++x) CHECK(pixelOf(&target, target.bytes, x, y) == expected[y * 4 + x]);
    // Without them, a quarter of each edge comes from the opposite one.
    static const DWORD wrappedBlue[] = {50, 50, 150, 150}, wrappedGreen[] = {25, 25, 75, 75};
    for (UINT i = 0; i < 16; ++i) expected[i] = 0x80280000 | wrappedGreen[i / 4] << 8 | wrappedBlue[i % 4];
    CHECK(loads(NULL, NULL, D3DX_FILTER_LINEAR, 0, expected, 0xffffffff));

    static const DWORD row[] = {0xff000000, 0xff000064, 0xff000014, 0xff00003c}, half[] = {0xff000032, 0xff000028};
    setup(&source, D3DFMT_A8R8G8B8, 4, 4, 1, row);
    setup(&target, D3DFMT_A8R8G8B8, 4, 2, 1, NULL);
    CHECK(loads(NULL, NULL, D3DX_FILTER_LINEAR, 0, half, 0xffffffff));
    return 0;
}

static int testTriangle(void)
{
    // The tent is two source pixels wide on each side, so the weights are 1:3:3:1, and it wraps:
    // (240 + 3 * 0 + 3 * 16 + 64) / 8 = 44 and (16 + 3 * 64 + 3 * 240 + 0) / 8 = 116.
    // A box gives 8 and 152, points 16 and 240, and mirrored edges 14 and 146.
    static const DWORD in[] = {0xff000000, 0xff000010, 0xff000040, 0xff0000f0}, out[] = {0xff00002c, 0xff000074};
    static const DWORD filters[] = {D3DX_FILTER_TRIANGLE, D3DX_DEFAULT};
    for (UINT i = 0; i < COUNT(filters); ++i) {
        setup(&source, D3DFMT_A8R8G8B8, 4, 4, 1, in);
        setup(&target, D3DFMT_A8R8G8B8, 4, 2, 1, NULL);
        CHECK(loads(NULL, NULL, filters[i], 0, out, 0xffffffff));
        setup(&source, D3DFMT_A8R8G8B8, 4, 1, 4, in);
        setup(&target, D3DFMT_A8R8G8B8, 4, 1, 2, NULL);
        CHECK(loads(NULL, NULL, filters[i], 0, out, 0xffffffff));
    }
    return 0;
}

static int testBox(void)
{
    // Sums of the left block: alpha 2, red 1, green 1019, blue 101. Blue is 262 in the right one.
    static const DWORD in[] = {0x0101ff0a, 0x0100ff14, 0xff800040, 0xff800041,
                               0x0000ff1e, 0x0000fe29, 0xff800042, 0xff800043};
    static const DWORD out[] = {0x0100ff19, 0xff800042};
    setup(&source, D3DFMT_A8R8G8B8, 4, 4, 2, in);
    setup(&target, D3DFMT_A8R8G8B8, 4, 2, 1, NULL);
    CHECK(loads(NULL, NULL, D3DX_FILTER_BOX, 0, out, 0xffffffff));
    // A single row or column: 1.5 and 6.5
    static const DWORD line[] = {0xff000001, 0xff000002, 0xff000005, 0xff000008}, half[] = {0xff000002, 0xff000007};
    setup(&source, D3DFMT_A8R8G8B8, 4, 4, 1, line);
    CHECK(loads(NULL, NULL, D3DX_FILTER_BOX, 0, half, 0xffffffff));
    setup(&source, D3DFMT_A8R8G8B8, 4, 1, 4, line);
    setup(&target, D3DFMT_A8R8G8B8, 4, 1, 2, NULL);
    CHECK(loads(NULL, NULL, D3DX_FILTER_BOX, 0, half, 0xffffffff));
    // Each half covers 2.5 pixels: (2 * 10 + 2 * 20 + 50) / 5 = 22 and (50 + 2 * 100 + 2 * 200) / 5 = 130
    static const DWORD odd[] = {0xff00000a, 0xff000014, 0xff000032, 0xff000064, 0xff0000c8};
    static const DWORD areas[] = {0xff000016, 0xff000082};
    setup(&source, D3DFMT_A8R8G8B8, 4, 5, 1, odd);
    setup(&target, D3DFMT_A8R8G8B8, 4, 2, 1, NULL);
    CHECK(loads(NULL, NULL, D3DX_FILTER_BOX, 0, areas, 0xffffffff));
    return 0;
}

// --- loads that fail --------------------------------------------------------------------------

static const PALETTEENTRY palette[256] = {};

static BOOL untouched(void)
{
    return settled(&source) && settled(&target) && unchanged(&source) && unchanged(&target);
}

static BOOL invalid(HRESULT hr) { return hr == D3DERR_INVALIDCALL && untouched(); }
static BOOL rejected(HRESULT hr) { return FAILED(hr) && untouched(); }

static int testInvalid(void)
{
    static const RECT all = {0, 0, 5, 4};
    static const RECT bad[] = {
        {-1, 0, 2, 2}, {0, -1, 2, 2}, {1, 1, 1, 3}, {1, 1, 3, 1}, {3, 0, 1, 2}, {0, 3, 2, 1},
        {0, 0, 6, 4}, {0, 0, 5, 5} // outside, which memory cannot tell
    };
    enum { BadForMemory = 6 };
    static const DWORD filters[] = {0, 6};
    setup(&source, D3DFMT_A8R8G8B8, 4, 5, 4, NULL);
    setup(&target, D3DFMT_A8R8G8B8, 4, 5, 4, NULL);
    for (UINT i = 0; i < COUNT(bad); ++i) {
        CHECK(invalid(fromSurface(&bad[i], NULL, D3DX_FILTER_NONE, 0)));
        CHECK(invalid(fromSurface(NULL, &bad[i], D3DX_FILTER_NONE, 0)));
        CHECK(invalid(fromMemory(&bad[i], &all, D3DX_FILTER_NONE, 0)));
        if (i < BadForMemory) CHECK(invalid(fromMemory(NULL, &bad[i], D3DX_FILTER_NONE, 0)));
    }
    for (UINT i = 0; i < COUNT(filters); ++i) {
        CHECK(invalid(fromSurface(NULL, NULL, filters[i], 0)));
        CHECK(invalid(fromMemory(NULL, &all, filters[i], 0)));
    }

    const BYTE *const memory = source.bytes + Margin;
    CHECK(invalid(fromMemory(NULL, NULL, D3DX_FILTER_NONE, 0)));
    CHECK(invalid(D3DXLoadSurfaceFromMemory(&target.iface, NULL, NULL, NULL, D3DFMT_A8R8G8B8, 32, NULL, &all,
                                            D3DX_FILTER_NONE, 0)));
    CHECK(invalid(D3DXLoadSurfaceFromMemory(NULL, NULL, NULL, memory, D3DFMT_A8R8G8B8, 32, NULL, &all,
                                            D3DX_FILTER_NONE, 0)));
    CHECK(invalid(D3DXLoadSurfaceFromMemory(&target.iface, NULL, NULL, memory, D3DFMT_A8R8G8B8, 19, NULL, &all,
                                            D3DX_FILTER_NONE, 0)));
    CHECK(invalid(D3DXLoadSurfaceFromMemory(&target.iface, NULL, NULL, memory, D3DFMT_A8R8G8B8, 0, NULL, &all,
                                            D3DX_FILTER_NONE, 0)));
    CHECK(invalid(D3DXLoadSurfaceFromSurface(NULL, NULL, NULL, &source.iface, NULL, NULL, D3DX_FILTER_NONE, 0)));
    CHECK(invalid(D3DXLoadSurfaceFromSurface(&target.iface, NULL, NULL, NULL, NULL, NULL, D3DX_FILTER_NONE, 0)));
    return 0;
}

// Features that are missing must not look like success.
static int testUnsupported(void)
{
    static const RECT all = {0, 0, 4, 4};
    static const DWORD srgb[] = {D3DX_FILTER_SRGB_IN, D3DX_FILTER_SRGB_OUT, D3DX_FILTER_SRGB};
    static const struct { DWORD from, to; } formats[] = {
        {D3DFMT_A8R8G8B8, D3DFMT_DXT1}, {D3DFMT_DXT1, D3DFMT_A8R8G8B8}, {D3DFMT_DXT5, D3DFMT_DXT1},
        {D3DFMT_P8, D3DFMT_A8R8G8B8}, {D3DFMT_UNKNOWN, D3DFMT_A8R8G8B8}
    };
    setup(&source, D3DFMT_A8R8G8B8, 4, 4, 4, NULL);
    setup(&target, D3DFMT_A8R8G8B8, 4, 4, 4, NULL);
    for (UINT i = 0; i < COUNT(srgb); ++i) {
        CHECK(rejected(fromSurface(NULL, NULL, D3DX_FILTER_NONE | srgb[i], 0)));
        CHECK(rejected(fromMemory(NULL, &all, D3DX_FILTER_NONE | srgb[i], 0)));
    }
    for (UINT i = 0; i < 2; ++i) {
        const PALETTEENTRY *const to = i ? NULL : palette, *const from = i ? palette : NULL;
        CHECK(rejected(D3DXLoadSurfaceFromSurface(&target.iface, to, NULL, &source.iface, from, NULL,
                                                  D3DX_FILTER_NONE, 0)));
        CHECK(rejected(D3DXLoadSurfaceFromMemory(&target.iface, to, NULL, source.bytes + Margin, D3DFMT_A8R8G8B8,
                                                 (UINT)source.pitch, from, &all, D3DX_FILTER_NONE, 0)));
    }
    for (UINT i = 0; i < COUNT(formats); ++i) {
        setup(&source, formats[i].from, 4, 4, 4, NULL);
        setup(&target, formats[i].to, 4, 4, 4, NULL);
        CHECK(rejected(fromSurface(NULL, NULL, D3DX_FILTER_NONE, 0)));
        CHECK(rejected(fromMemory(NULL, &all, D3DX_FILTER_NONE, 0)));
    }
    return 0;
}

// --- compressed copies ------------------------------------------------------------------------

// Arbitrary 4x4 blocks in padded rows. `flip` makes the bytes of two surfaces differ.
static void setupBlocks(struct Surface *s, DWORD format, LONG unit, LONG width, LONG height, BYTE flip)
{
    setup(s, format, unit, (width + 3) / 4, (height + 3) / 4, NULL);
    s->block = 4;
    s->width = width;
    s->height = height;
    for (UINT i = 0; i < SurfaceBytes; ++i) s->before[i] ^= flip;
    restore(s);
}

// The target has the source's blocks in `to`. All other bytes, including padding and guards, are as they were.
static BOOL holdsBlocks(const RECT *to, const RECT *from)
{
    const LONG left = to->left / 4 * target.unit, right = (to->right + 3) / 4 * target.unit;
    const LONG top = to->top / 4, bottom = (to->bottom + 3) / 4;
    for (LONG i = 0; i < SurfaceBytes; ++i) {
        const LONG at = i - Margin, x = at % target.pitch, y = at / target.pitch;
        BYTE expected = target.before[i];
        if (at >= 0 && x >= left && x < right && y >= top && y < bottom)
            expected = source.before[Margin + (from->top / 4 + y - top) * source.pitch +
                                     from->left / 4 * source.unit + x - left];
        if (target.bytes[i] != expected) return FALSE;
    }
    return TRUE;
}

static int testBlocks(void)
{
    static const struct { DWORD format; LONG unit; } formats[] = {
        {D3DFMT_DXT1, 8}, {D3DFMT_DXT3, 16}, {D3DFMT_DXT5, 16}
    };
    // The source is 10x10: 3x3 blocks, of which the last column and row are incomplete.
    static const struct { LONG width; RECT to, from; } cases[] = {
        {10, {0, 0, 10, 10}, {0, 0, 10, 10}}, // everything
        {14, {4, 0, 12, 8}, {0, 0, 8, 8}},    // whole blocks
        {6, {0, 4, 6, 10}, {4, 4, 10, 10}}    // up to the incomplete edges of both
    };
    static const RECT aligned = {0, 0, 4, 4}, misaligned = {2, 0, 6, 4};
    for (UINT i = 0; i < COUNT(formats); ++i) {
        const DWORD format = formats[i].format;
        const LONG unit = formats[i].unit;
        setupBlocks(&source, format, unit, 10, 10, 0);
        for (UINT j = 0; j < COUNT(cases); ++j) {
            const RECT *const to = &cases[j].to, *const from = &cases[j].from;
            setupBlocks(&target, format, unit, cases[j].width, 10, 0xff);
            for (UINT memory = 0; memory < 2; ++memory) {
                restore(&source);
                restore(&target);
                CHECK((memory ? fromMemory(to, from, D3DX_FILTER_NONE, 0)
                              : fromSurface(to, from, D3DX_FILTER_NONE, 0)) == D3D_OK);
                CHECK(settled(&source) && settled(&target) && unchanged(&source) && holdsBlocks(to, from));
                CHECK(source.reads == !memory && !source.writes && !target.reads && target.writes == 1);
            }
        }
        // A rectangle that starts within a block
        setupBlocks(&target, format, unit, 10, 10, 0xff);
        CHECK(rejected(fromSurface(&misaligned, &aligned, D3DX_FILTER_NONE, 0)));
        CHECK(rejected(fromMemory(&misaligned, &aligned, D3DX_FILTER_NONE, 0)));
    }
    return 0;
}

static int testFailures(void)
{
    static const RECT all = {0, 0, 3, 2};
    setup(&source, D3DFMT_A8R8G8B8, 4, 3, 2, NULL);
    setup(&target, D3DFMT_A8B8G8R8, 4, 3, 2, NULL);
    // Either surface of one function, then the destination of the other
    for (UINT i = 0; i < 3; ++i)
        for (UINT s = GetDesc; s < Steps; ++s) {
            struct Surface *const failing = i == 0 ? &source : &target;
            restore(&source);
            restore(&target);
            failing->failing = (enum Step)s;
            CHECK((i == 2 ? fromMemory(NULL, &all, D3DX_FILTER_NONE, 0)
                          : fromSurface(NULL, NULL, D3DX_FILTER_NONE, 0)) == FAILURE);
            CHECK(failing->calls[s] == 1 && settled(&source) && settled(&target) && unchanged(&source));
            // Only unlocking can fail after pixels were written.
            if (s != Unlock) CHECK(unchanged(&target));
        }
    return 0;
}

// --- fake textures ----------------------------------------------------------------------------

enum { Faces = 6, MaxLevels = 4, MaxPixels = 16 };

// The images of a texture: those at `start` are given and the later ones expected. Those before it are
// arbitrary. Each face adds its number to the upper half of red.
struct Chain {
    BOOL cube;
    LONG width, height;
    UINT levels, start;
    const DWORD *pixels[MaxLevels];
};

static struct Texture {
    union {
        IDirect3DBaseTexture9 base;
        IDirect3DTexture9 flat;
        IDirect3DCubeTexture9 cube;
    } iface; // first, so that a pointer to it is one to the Texture
    const struct Chain *chain;
    UINT failingFace, failingLevel; // where no surface can be had
    BOOL misused;
    struct Surface images[Faces][MaxLevels];
} texture;

static UINT faces(const struct Chain *chain) { return chain->cube ? Faces : 1; }

static HRESULT getSurface(struct Texture *t, UINT face, UINT level, IDirect3DSurface9 **out)
{
    *out = NULL;
    if (face >= faces(t->chain) || level >= t->chain->levels) {
        t->misused = TRUE;
        return D3DERR_INVALIDCALL;
    }
    if (face == t->failingFace && level == t->failingLevel) return FAILURE;
    ++t->images[face][level].references;
    *out = &t->images[face][level].iface;
    return D3D_OK;
}

static HRESULT getDesc(struct Texture *t, UINT level, D3DSURFACE_DESC *out)
{
    if (level >= t->chain->levels) {
        t->misused = TRUE;
        return D3DERR_INVALIDCALL;
    }
    describe(&t->images[0][level], out);
    return D3D_OK;
}

static D3DRESOURCETYPE WINAPI flatType(IDirect3DTexture9 *) { return D3DRTYPE_TEXTURE; }
static D3DRESOURCETYPE WINAPI cubeType(IDirect3DCubeTexture9 *) { return D3DRTYPE_CUBETEXTURE; }
static DWORD WINAPI flatLevels(IDirect3DTexture9 *iface) { return ((struct Texture *)iface)->chain->levels; }
static DWORD WINAPI cubeLevels(IDirect3DCubeTexture9 *iface) { return ((struct Texture *)iface)->chain->levels; }

static HRESULT WINAPI flatDesc(IDirect3DTexture9 *iface, UINT level, D3DSURFACE_DESC *out)
{
    return getDesc((struct Texture *)iface, level, out);
}

static HRESULT WINAPI cubeDesc(IDirect3DCubeTexture9 *iface, UINT level, D3DSURFACE_DESC *out)
{
    return getDesc((struct Texture *)iface, level, out);
}

static HRESULT WINAPI flatSurface(IDirect3DTexture9 *iface, UINT level, IDirect3DSurface9 **out)
{
    return getSurface((struct Texture *)iface, 0, level, out);
}

static HRESULT WINAPI cubeSurface(IDirect3DCubeTexture9 *iface, D3DCUBEMAP_FACES face, UINT level,
                                  IDirect3DSurface9 **out)
{
    return getSurface((struct Texture *)iface, (UINT)face, level, out);
}

static const IDirect3DTexture9Vtbl flatMethods = {
    .GetType = flatType, .GetLevelCount = flatLevels, .GetLevelDesc = flatDesc, .GetSurfaceLevel = flatSurface
};
static const IDirect3DCubeTexture9Vtbl cubeMethods = {
    .GetType = cubeType, .GetLevelCount = cubeLevels, .GetLevelDesc = cubeDesc, .GetCubeMapSurface = cubeSurface
};

static LONG mip(LONG size, UINT level) { return size >> level ? size >> level : 1; }

// The pixels of one image of the chain
static const DWORD *tinted(const struct Chain *chain, UINT face, UINT level)
{
    static DWORD pixels[MaxPixels];
    for (LONG i = 0; i < mip(chain->width, level) * mip(chain->height, level); ++i)
        pixels[i] = chain->pixels[level][i] + face * 0x00100000;
    return pixels;
}

static void prepare(const struct Chain *chain)
{
    if (chain->cube) texture.iface.cube.lpVtbl = &cubeMethods;
    else texture.iface.flat.lpVtbl = &flatMethods;
    texture.chain = chain;
    texture.failingFace = texture.failingLevel = MAXDWORD;
    texture.misused = FALSE;
    for (UINT face = 0; face < faces(chain); ++face)
        for (UINT level = 0; level < chain->levels; ++level)
            setup(&texture.images[face][level], D3DFMT_A8R8G8B8, 4, mip(chain->width, level),
                  mip(chain->height, level), level == chain->start ? tinted(chain, face, level) : NULL);
}

static BOOL textureSettled(void)
{
    for (UINT face = 0; face < faces(texture.chain); ++face)
        for (UINT level = 0; level < texture.chain->levels; ++level)
            if (!settled(&texture.images[face][level])) return FALSE;
    return !texture.misused;
}

static BOOL textureUntouched(void)
{
    for (UINT face = 0; face < faces(texture.chain); ++face)
        for (UINT level = 0; level < texture.chain->levels; ++level)
            if (!unchanged(&texture.images[face][level])) return FALSE;
    return textureSettled();
}

// Every level after the first is as expected, and was written once.
static BOOL textureFiltered(void)
{
    const struct Chain *const chain = texture.chain;
    for (UINT face = 0; face < faces(chain); ++face)
        for (UINT level = 0; level < chain->levels; ++level) {
            const struct Surface *const s = &texture.images[face][level];
            if (s->writes != (level > chain->start)) return FALSE;
            if (level < chain->start && s->calls[Lock]) return FALSE;
            if (level <= chain->start ? !unchanged(s) : !holds(s, NULL, tinted(chain, face, level), 0xffffffff))
                return FALSE;
        }
    return textureSettled();
}

static HRESULT filterTexture(UINT level, DWORD filter)
{
    return D3DXFilterTexture(&texture.iface.base, NULL, level, filter);
}

// --- mipmaps ------------------------------------------------------------------------------------

// Blue has blocks that sum to 2, 2, 0 and 0. Rounded at each level they end as 1, but the average of all
// 16 pixels is 0.25, which gives 0. Green is 10, 20, 30 and 40 or, in the cube, 41.
static const DWORD flat0[] = {
    0x40050a01, 0x40050a00, 0x40051401, 0x40051400, 0x40051e00, 0x40051e00, 0x40052800, 0x40052800,
    0x40050a00, 0x40050a01, 0x40051400, 0x40051401, 0x40051e00, 0x40051e00, 0x40052800, 0x40052800
};
static const DWORD flat1[] = {0x40050a01, 0x40051401, 0x40051e00, 0x40052800};
static const DWORD flat2[] = {0x40050f01, 0x40052300};
static const DWORD flat3[] = {0x40051901};
static const DWORD cube0[] = {
    0x40050a01, 0x40050a00, 0x40051401, 0x40051400,
    0x40050a00, 0x40050a01, 0x40051400, 0x40051401,
    0x40051e00, 0x40051e00, 0x40052900, 0x40052900,
    0x40051e00, 0x40051e00, 0x40052900, 0x40052900
};
static const DWORD cube1[] = {0x40050a01, 0x40051401, 0x40051e00, 0x40052900};
static const DWORD cube2[] = {0x40051901};
// From level 1 on: averages of 4.5 and 9.5, then 7.5, or of 7 for a face
static const DWORD later1[] = {0x80050003, 0x80050006, 0x80050009, 0x8005000a};
static const DWORD later2[] = {0x80050005, 0x8005000a};
static const DWORD later3[] = {0x80050008};
static const DWORD laterCube2[] = {0x80050007};

static const struct Chain flatChain = {FALSE, 8, 2, 4, 0, {flat0, flat1, flat2, flat3}};
static const struct Chain cubeChain = {TRUE, 4, 4, 3, 0, {cube0, cube1, cube2, NULL}};
static const struct Chain laterFlat = {FALSE, 8, 2, 4, 1, {NULL, later1, later2, later3}};
static const struct Chain laterCube = {TRUE, 4, 4, 3, 1, {NULL, later1, laterCube2, NULL}};

static int testMipmaps(void)
{
    static const struct { const struct Chain *chain; UINT level; } cases[] = {
        {&flatChain, 0}, {&flatChain, D3DX_DEFAULT}, {&laterFlat, 1},
        {&cubeChain, 0}, {&cubeChain, D3DX_DEFAULT}, {&laterCube, 1}
    };
    static const DWORD filters[] = {D3DX_DEFAULT, D3DX_FILTER_BOX};
    for (UINT i = 0; i < COUNT(cases); ++i)
        for (UINT j = 0; j < COUNT(filters); ++j) {
            prepare(cases[i].chain);
            CHECK(filterTexture(cases[i].level, filters[j]) == D3D_OK);
            CHECK(textureFiltered());
        }
    return 0;
}

// The default filter needs no surface but those it filters.
static int testMipmapDefault(void)
{
    static const struct Chain *const chains[] = {&laterFlat, &laterCube};
    for (UINT i = 0; i < COUNT(chains); ++i) {
        const UINT last = chains[i]->levels - 1;
        // The level above the source cannot be had.
        prepare(chains[i]);
        texture.failingFace = texture.failingLevel = 0;
        CHECK(filterTexture(1, D3DX_DEFAULT) == D3D_OK && textureFiltered());
        // Nothing follows the last level, so that not even it is needed.
        prepare(chains[i]);
        texture.failingFace = 0;
        texture.failingLevel = last;
        CHECK(filterTexture(last, D3DX_DEFAULT) == D3D_OK && textureUntouched());
    }
    return 0;
}

static int testMipmapArguments(void)
{
    static const struct Chain *const chains[] = {&flatChain, &cubeChain};
    CHECK(D3DXFilterTexture(NULL, NULL, 0, D3DX_FILTER_BOX) == D3DERR_INVALIDCALL);
    for (UINT i = 0; i < COUNT(chains); ++i) {
        const UINT levels = chains[i]->levels;
        prepare(chains[i]);
        CHECK(filterTexture(levels, D3DX_FILTER_BOX) == D3DERR_INVALIDCALL && textureUntouched());
        CHECK(filterTexture(D3DX_DEFAULT - 1, D3DX_FILTER_BOX) == D3DERR_INVALIDCALL && textureUntouched());
        CHECK(filterTexture(0, 6) == D3DERR_INVALIDCALL && textureUntouched());
        CHECK(FAILED(filterTexture(0, D3DX_FILTER_BOX | D3DX_FILTER_SRGB)) && textureUntouched());
        CHECK(FAILED(D3DXFilterTexture(&texture.iface.base, palette, 0, D3DX_FILTER_BOX)) && textureUntouched());
        // Nothing follows the last level.
        CHECK(filterTexture(levels - 1, D3DX_FILTER_BOX) == D3D_OK && textureUntouched());
    }
    return 0;
}

static int testMipmapFailures(void)
{
    static const struct { const struct Chain *chain; UINT face, level; } cases[] = {
        {&flatChain, 0, 0}, {&flatChain, 0, 1}, {&flatChain, 0, 3},
        {&cubeChain, 0, 0}, {&cubeChain, 0, 1}, {&cubeChain, 5, 2}
    };
    for (UINT i = 0; i < COUNT(cases); ++i) {
        const UINT face = cases[i].face, level = cases[i].level;
        // No surface: those that were acquired before are released.
        prepare(cases[i].chain);
        texture.failingFace = face;
        texture.failingLevel = level;
        CHECK(filterTexture(0, D3DX_FILTER_BOX) == FAILURE && textureSettled());
        CHECK(unchanged(&texture.images[face][0]) && unchanged(&texture.images[face][level]));
        // A surface that fails
        for (UINT s = GetDesc; s < Steps; ++s) {
            struct Surface *const failing = &texture.images[face][level];
            prepare(cases[i].chain);
            failing->failing = (enum Step)s;
            CHECK(filterTexture(0, D3DX_FILTER_BOX) == FAILURE && failing->calls[s] && textureSettled());
            CHECK(unchanged(&texture.images[face][0]));
            if (s != Unlock) CHECK(unchanged(failing));
        }
    }
    return 0;
}

int testSurfaces(void)
{
    RUN(testFormats());
    RUN(testDither());
    RUN(testRects());
    RUN(testColorKey());
    RUN(testOverlap());
    RUN(testUnscaled());
    RUN(testPoint());
    RUN(testLinear());
    RUN(testTriangle());
    RUN(testBox());
    RUN(testInvalid());
    RUN(testUnsupported());
    RUN(testBlocks());
    RUN(testFailures());
    RUN(testMipmaps());
    RUN(testMipmapDefault());
    RUN(testMipmapArguments());
    RUN(testMipmapFailures());
    return 0;
}
