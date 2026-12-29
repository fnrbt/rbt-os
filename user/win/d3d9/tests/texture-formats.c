// Known-answer checks of the Textures.fs exports. Freestanding: no CRT and no main.
// TextureFormats returns 0, or the source line of the first case that fails.
//
// Expected texels are RGBA8 read as little-endian words, that is 0xAABBGGRR. Every
// interpolated DXT value here is an exact integer, so none depends on rounding.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d9.h>
#include <stdint.h>

// Textures.fs exports.
int64_t TexUnit(int64_t);
int64_t TexLayout(int64_t, int64_t, int64_t, int64_t);
int64_t TexRegion(int64_t, int64_t, int64_t, int64_t, int64_t);
void TexConvert(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
void TexCopyRows(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);

int TextureFormats(void);

#define P(pointer) ((int64_t)(uintptr_t)(pointer))
#define F(format) ((int64_t)(uint32_t)(format))
#define COUNT(a) (sizeof(a) / sizeof *(a))
#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)
#define SENTINEL 0xA5C35A3Cu

// --- one row of each uncompressed format ----------------------------------------

static const struct Row {
    int line;
    D3DFORMAT format;
    uint32_t unit, width;
    _Alignas(8) BYTE src[16];
    uint32_t expect[4];
} rows[] = {
    {__LINE__, D3DFMT_A8R8G8B8, 4, 2, {0x33, 0x22, 0x11, 0x44, 0x80, 0x00, 0xFF, 0x00},
     {0x44332211, 0x008000FF}},
    {__LINE__, D3DFMT_X8R8G8B8, 4, 2, {0x33, 0x22, 0x11, 0x00, 0x80, 0x00, 0xFF, 0x7F},
     {0xFF332211, 0xFF8000FF}},
    {__LINE__, D3DFMT_A8B8G8R8, 4, 1, {0x11, 0x22, 0x33, 0x44}, {0x44332211}},
    {__LINE__, D3DFMT_X8B8G8R8, 4, 1, {0x11, 0x22, 0x33, 0x00}, {0xFF332211}},

    // Red, green, blue, and the middle codes 16, 32, 16.
    {__LINE__, D3DFMT_R5G6B5, 2, 4, {0x00, 0xF8, 0xE0, 0x07, 0x1F, 0x00, 0x10, 0x84},
     {0xFF0000FF, 0xFF00FF00, 0xFFFF0000, 0xFF848284}},
    {__LINE__, D3DFMT_X1R5G5B5, 2, 4, {0x00, 0x7C, 0xE0, 0x03, 0x1F, 0x00, 0x00, 0x00},
     {0xFF0000FF, 0xFF00FF00, 0xFFFF0000, 0xFF000000}},
    {__LINE__, D3DFMT_A1R5G5B5, 2, 4, {0x00, 0xFC, 0xE0, 0x03, 0x1F, 0x80, 0x10, 0x42},
     {0xFF0000FF, 0x0000FF00, 0xFFFF0000, 0x00848484}},
    {__LINE__, D3DFMT_A4R4G4B4, 2, 2, {0x34, 0x12, 0xF0, 0xF0}, {0x11443322, 0xFF00FF00}},
    {__LINE__, D3DFMT_X4R4G4B4, 2, 1, {0x34, 0x02}, {0xFF443322}},

    // The color of A8 is black.
    {__LINE__, D3DFMT_A8, 1, 3, {0x00, 0x80, 0xFF}, {0x00000000, 0x80000000, 0xFF000000}},
    {__LINE__, D3DFMT_L8, 1, 3, {0x00, 0x80, 0xFF}, {0xFF000000, 0xFF808080, 0xFFFFFFFF}},
    {__LINE__, D3DFMT_A8L8, 2, 2, {0x40, 0x80, 0xFF, 0x00}, {0x80404040, 0x00FFFFFF}},
    {__LINE__, D3DFMT_A4L4, 1, 2, {0x5A, 0xF0}, {0x55AAAAAA, 0xFF000000}},
    {__LINE__, D3DFMT_L16, 2, 3, {0x00, 0x00, 0x80, 0x80, 0xFF, 0xFF},
     {0xFF000000, 0xFF808080, 0xFFFFFFFF}},
    {__LINE__, D3DFMT_G16R16, 4, 2, {0x80, 0x80, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x00},
     {0xFFFFFF80, 0xFFFF00FF}},

    // 0x000003FF, 0x400FFC00, 0xBFF00000, and 341 / 1023 = 1/3 in all three colors.
    {__LINE__, D3DFMT_A2B10G10R10, 4, 4,
     {0xFF, 0x03, 0x00, 0x00, 0x00, 0xFC, 0x0F, 0x40, 0x00, 0x00, 0xF0, 0xBF, 0x55, 0x55, 0x55, 0xD5},
     {0x000000FF, 0x5500FF00, 0xAAFF0000, 0xFF555555}},
    {__LINE__, D3DFMT_A2R10G10B10, 4, 4,
     {0xFF, 0x03, 0x00, 0x00, 0x00, 0xFC, 0x0F, 0x40, 0x00, 0x00, 0xF0, 0xBF, 0x55, 0x55, 0x55, 0xD5},
     {0x00FF0000, 0x5500FF00, 0xAA0000FF, 0xFF555555}},

    // SNORM: both lowest codes are -1 (0), zero is 128, the highest is +1 (255).
    {__LINE__, D3DFMT_V8U8, 2, 4, {0x80, 0x7F, 0x81, 0x00, 0x7F, 0x80, 0x00, 0x81},
     {0xFFFFFF00, 0xFFFF8000, 0xFFFF00FF, 0xFFFF0080}},
    {__LINE__, D3DFMT_V16U16, 4, 4,
     {0x00, 0x80, 0xFF, 0x7F, 0x01, 0x80, 0x00, 0x00, 0xFF, 0x7F, 0x00, 0x80, 0x00, 0x00, 0x01, 0x80},
     {0xFFFFFF00, 0xFFFF8000, 0xFFFF00FF, 0xFFFF0080}},
    {__LINE__, D3DFMT_Q8W8V8U8, 4, 3,
     {0x80, 0x81, 0x00, 0x7F, 0x7F, 0x00, 0x80, 0x81, 0x00, 0x7F, 0x7F, 0x00},
     {0xFF800000, 0x000080FF, 0x80FFFF80}},
};

// --- layouts ---------------------------------------------------------------------

static const struct Layout {
    int line;
    D3DFORMAT format;
    int64_t width, height, pitch, rows, total;
} layouts[] = {
    {__LINE__, D3DFMT_R8G8B8, 5, 3, 16, 3, 48},
    {__LINE__, D3DFMT_R8G8B8, 3, 2, 12, 2, 24},
    {__LINE__, D3DFMT_R5G6B5, 3, 2, 8, 2, 16},
    {__LINE__, D3DFMT_A8, 5, 1, 8, 1, 8},
    {__LINE__, D3DFMT_A8R8G8B8, 3, 5, 12, 5, 60},
    {__LINE__, D3DFMT_DXT1, 1, 1, 8, 1, 8},
    {__LINE__, D3DFMT_DXT1, 5, 7, 16, 2, 32},
    {__LINE__, D3DFMT_DXT3, 5, 7, 32, 2, 64},
    {__LINE__, D3DFMT_DXT5, 5, 7, 32, 2, 64},
    {__LINE__, D3DFMT_DXT5, 3, 9, 16, 3, 48},
    // Refused: the total is 0 and the description is not written.
    {__LINE__, D3DFMT_UNKNOWN, 4, 4, 0, 0, 0},
    {__LINE__, D3DFMT_A8R8G8B8, 0, 4, 0, 0, 0},
    {__LINE__, D3DFMT_DXT1, 4, 0, 0, 0, 0},
    {__LINE__, D3DFMT_A8, 65537, 1, 0, 0, 0},
};

// --- lock rectangles ---------------------------------------------------------------

static const struct Region {
    int line;
    D3DFORMAT format;
    int64_t width, height, pitch;
    RECT rect;
    int64_t offset;
} regions[] = {
    {__LINE__, D3DFMT_A8R8G8B8, 8, 8, 32, {0, 0, 8, 8}, 0},
    {__LINE__, D3DFMT_A8R8G8B8, 8, 8, 32, {2, 3, 5, 7}, 104},
    {__LINE__, D3DFMT_R8G8B8, 5, 3, 16, {1, 2, 5, 3}, 35},
    {__LINE__, D3DFMT_A8R8G8B8, 8, 8, 32, {2, 3, 2, 7}, -1},
    {__LINE__, D3DFMT_A8R8G8B8, 8, 8, 32, {2, 3, 5, 3}, -1},
    {__LINE__, D3DFMT_A8R8G8B8, 8, 8, 32, {5, 3, 2, 7}, -1},
    {__LINE__, D3DFMT_A8R8G8B8, 8, 8, 32, {2, 7, 5, 3}, -1},
    {__LINE__, D3DFMT_A8R8G8B8, 8, 8, 32, {-1, 0, 4, 4}, -1},
    {__LINE__, D3DFMT_A8R8G8B8, 8, 8, 32, {0, -1, 4, 4}, -1},
    {__LINE__, D3DFMT_A8R8G8B8, 8, 8, 32, {0, 0, 9, 8}, -1},
    {__LINE__, D3DFMT_A8R8G8B8, 8, 8, 32, {0, 0, 8, 9}, -1},

    // A partial block is valid only at the right or bottom edge of the level.
    {__LINE__, D3DFMT_DXT1, 10, 7, 24, {4, 0, 8, 4}, 8},
    {__LINE__, D3DFMT_DXT1, 10, 7, 24, {4, 4, 10, 7}, 32},
    {__LINE__, D3DFMT_DXT3, 10, 7, 48, {4, 4, 10, 7}, 64},
    {__LINE__, D3DFMT_DXT5, 10, 7, 48, {8, 4, 10, 7}, 80},
    {__LINE__, D3DFMT_DXT1, 10, 7, 24, {2, 0, 8, 4}, -1},
    {__LINE__, D3DFMT_DXT1, 10, 7, 24, {0, 2, 4, 7}, -1},
    {__LINE__, D3DFMT_DXT1, 10, 7, 24, {0, 0, 6, 4}, -1},
    {__LINE__, D3DFMT_DXT1, 10, 7, 24, {0, 0, 4, 6}, -1},
    {__LINE__, D3DFMT_DXT1, 10, 7, 24, {8, 4, 12, 8}, -1},
    {__LINE__, D3DFMT_UNKNOWN, 8, 8, 32, {0, 0, 4, 4}, -1},
};

// --- images ------------------------------------------------------------------------

// 3x2, with 3 bytes of padding after each 9-byte row.
static const _Alignas(8) BYTE rgb24[] = {
    0x33, 0x22, 0x11, 0x00, 0x00, 0xFF, 0xFF, 0x00, 0x00, 0xEE, 0xEE, 0xEE,
    0x00, 0xFF, 0x00, 0x66, 0x55, 0x44, 0xFF, 0xFF, 0xFF, 0xEE, 0xEE, 0xEE,
};
static const uint32_t rgb24Texels[] = {
    0xFF332211, 0xFF0000FF, 0xFFFF0000,
    0xFF00FF00, 0xFF665544, 0xFFFFFFFF,
};

// 5x6. The lower left block has color0 <= color1, so its code 3 is transparent black.
static const _Alignas(8) BYTE dxt1[] = {
    0x00, 0xF8, 0x1F, 0x00, 0x00, 0x00, 0x00, 0xE4,
    0xE0, 0x07, 0x00, 0x00, 0x55, 0x55, 0x55, 0x54,
    0x1F, 0x00, 0x00, 0xF8, 0x34, 0x1F, 0x00, 0x00,
    0xFF, 0xFF, 0x00, 0x00, 0x54, 0x55, 0x00, 0x00,
};
static const uint32_t dxt1Rows3To5[] = {
    0xFF0000FF, 0xFFFF0000, 0xFF5500AA, 0xFFAA0055, 0xFF00FF00,
    0xFFFF0000, 0xFF0000FF, 0x00000000, 0xFFFF0000, 0xFFFFFFFF,
    0x00000000, 0x00000000, 0xFF0000FF, 0xFFFF0000, 0xFF000000,
};

// 3x6. The second block has color0 <= color1, which still selects four colors in DXT3.
static const _Alignas(8) BYTE dxt3[] = {
    0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x81, 0x0F, 0x00, 0xF8, 0x1F, 0x00, 0x00, 0x00, 0x00, 0xE4,
    0x42, 0x86, 0x0F, 0x5A, 0x00, 0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0xF8, 0xE4, 0x1B, 0x00, 0x00,
};
static const uint32_t dxt3Rows3To5[] = {
    0x110000FF, 0x88FF0000, 0xFF5500AA,
    0x22FF0000, 0x440000FF, 0x66AA0055,
    0xFF5500AA, 0x00AA0055, 0xAA0000FF,
};

// 4x5. Alpha 210 .. 0 in eight steps, codes by row 0000 2345 6701 1634; then 50 .. 200 in
// six steps with 0 and 255, codes 2675. The 3-bit codes straddle bytes in every row.
static const _Alignas(8) BYTE dxt5[] = {
    0xD2, 0x00, 0x00, 0xA0, 0xB1, 0x3E, 0x12, 0x8F, 0x00, 0xF8, 0x1F, 0x00, 0x00, 0xE4, 0x1B, 0x4E,
    0x32, 0xC8, 0xF2, 0x0B, 0x00, 0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0xF8, 0xE4, 0x00, 0x00, 0x00,
};
static const uint32_t dxt5Rows1To4[] = {
    0xB40000FF, 0x96FF0000, 0x785500AA, 0x5AAA0055,
    0x3CAA0055, 0x1E5500AA, 0xD2FF0000, 0x000000FF,
    0x005500AA, 0x3CAA0055, 0x960000FF, 0x78FF0000,
    0x50FF0000, 0x000000FF, 0xFFAA0055, 0xAA5500AA,
};

static const uint32_t untouched[] = {SENTINEL, SENTINEL, SENTINEL};

static const struct Image {
    int line;
    D3DFORMAT format;
    const BYTE *src;
    int64_t pitch, width, firstRow, rowCount;
    const uint32_t *expect;
} images[] = {
    {__LINE__, D3DFMT_R8G8B8, rgb24, 12, 3, 0, 2, rgb24Texels},
    {__LINE__, D3DFMT_R8G8B8, rgb24, 12, 3, 1, 1, rgb24Texels + 3},
    {__LINE__, D3DFMT_DXT1, dxt1, 16, 5, 3, 3, dxt1Rows3To5},
    {__LINE__, D3DFMT_DXT1, dxt1, 16, 5, 5, 1, dxt1Rows3To5 + 10},
    {__LINE__, D3DFMT_DXT3, dxt3, 16, 3, 3, 3, dxt3Rows3To5},
    {__LINE__, D3DFMT_DXT3, dxt3, 16, 3, 5, 1, dxt3Rows3To5 + 6},
    {__LINE__, D3DFMT_DXT5, dxt5, 16, 4, 1, 4, dxt5Rows1To4},
    {__LINE__, D3DFMT_DXT5, dxt5, 16, 4, 2, 1, dxt5Rows1To4 + 4},
    // No rows, and an unsupported format: neither writes anything.
    {__LINE__, D3DFMT_R8G8B8, rgb24, 12, 3, 0, 0, untouched},
    {__LINE__, D3DFMT_UNKNOWN, rgb24, 12, 3, 0, 1, untouched},
};

// --- checks ------------------------------------------------------------------------

enum { Guard = 4, MaxTexels = 16 };

// Volatile, so that the compiler does not turn the loops into memset or memcmp calls.
static volatile uint32_t texels[Guard + MaxTexels + Guard];
static volatile int64_t desc[4];
static volatile BYTE copied[24];

// Convert, then check the texels and that all storage around them is untouched.
static BOOL converts(D3DFORMAT format, const BYTE *src, int64_t pitch, int64_t width,
                     int64_t firstRow, int64_t rowCount, const uint32_t *expect)
{
    const size_t count = (size_t)(width * rowCount);
    if (count > MaxTexels) return FALSE;
    for (size_t i = 0; i < COUNT(texels); i++) texels[i] = SENTINEL;
    TexConvert(F(format), P(src), pitch, width, firstRow, rowCount, P(texels + Guard));
    for (size_t i = 0; i < COUNT(texels); i++) {
        const BOOL inside = i >= Guard && i < Guard + count;
        if (texels[i] != (inside ? expect[i - Guard] : SENTINEL)) return FALSE;
    }
    return TRUE;
}

static BOOL laysOut(const struct Layout *c)
{
    for (size_t i = 0; i < COUNT(desc); i++) desc[i] = -7;
    if (TexLayout(F(c->format), c->width, c->height, P(desc)) != c->total) return FALSE;
    if (desc[3] != -7) return FALSE;
    if (c->total == 0) return desc[0] == -7 && desc[1] == -7 && desc[2] == -7;
    return desc[0] == c->pitch && desc[1] == c->rows && desc[2] == c->total;
}

int TextureFormats(void)
{
    for (size_t i = 0; i < COUNT(rows); i++) {
        const struct Row *c = &rows[i];
        if (TexUnit(F(c->format)) != c->unit) return c->line;
        if (!converts(c->format, c->src, sizeof c->src, c->width, 0, 1, c->expect)) return c->line;
    }
    CHECK(TexUnit(F(D3DFMT_R8G8B8)) == 3);
    CHECK(TexUnit(F(D3DFMT_DXT1)) == 8);
    CHECK(TexUnit(F(D3DFMT_DXT3)) == 16);
    CHECK(TexUnit(F(D3DFMT_DXT5)) == 16);
    CHECK(TexUnit(F(D3DFMT_UNKNOWN)) == 0);

    for (size_t i = 0; i < COUNT(layouts); i++)
        if (!laysOut(&layouts[i])) return layouts[i].line;

    for (size_t i = 0; i < COUNT(regions); i++) {
        const struct Region *c = &regions[i];
        if (TexRegion(F(c->format), c->width, c->height, c->pitch, P(&c->rect)) != c->offset) return c->line;
    }
    // No rectangle means the whole level.
    CHECK(TexRegion(F(D3DFMT_DXT1), 10, 7, 24, 0) == 0);

    for (size_t i = 0; i < COUNT(images); i++) {
        const struct Image *c = &images[i];
        if (!converts(c->format, c->src, c->pitch, c->width, c->firstRow, c->rowCount, c->expect)) return c->line;
    }

    // Two rows of 9 bytes: one whole word and a tail. The bytes between and after stay.
    for (size_t i = 0; i < COUNT(copied); i++) copied[i] = 0xA5;
    TexCopyRows(P(copied), 11, P(rgb24), 12, 9, 2);
    for (size_t i = 0; i < COUNT(copied); i++) {
        const size_t row = i / 11, column = i % 11;
        const BYTE expect = row < 2 && column < 9 ? rgb24[row * 12 + column] : 0xA5;
        CHECK(copied[i] == expect);
    }
    return 0;
}
