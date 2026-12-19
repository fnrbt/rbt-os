#define _GDI32_
#define WINUSERAPI
#define WINGDIAPI
#define WINBASEAPI
#define WINADVAPI
#define WINMMAPI
#include <windows.h>
#include <limits.h>
#include <stdint.h>
#include <string.h>

#include "dib.h"

extern HINSTANCE AppModuleBase(void);
#define AppImageBase ((const unsigned char *)AppModuleBase())
#include "../win_protocol.h"
enum { HeaderPage = 4096, MemoryPixelCapacity = 320 * 200 };
#define DisplayDC ((HDC)(uintptr_t)1)
#define DefaultBitmap ((HGDIOBJ)(uintptr_t)2)

void AppFill(int x, int y, int w, int h, unsigned xrgb);
int AppOriginX(void);
int AppOriginY(void);

static unsigned u16(const unsigned char *p)
{
    return p[0] | ((unsigned)p[1] << 8);
}

static uint32_t u32(const unsigned char *p)
{
    return u16(p) | ((uint32_t)u16(p + 2) << 16);
}

static BOOL within(unsigned capacity, unsigned offset, unsigned size)
{
    return offset <= capacity && size <= capacity - offset;
}

/* The loader maps the first EXE page and the initialized PE sections, not
 * the holes between sections. SizeOfImage alone does not bound a read. */
static BOOL in_image_section(const unsigned char *sections, unsigned count,
                             unsigned image_size, unsigned rva, unsigned size)
{
    if (!within(image_size, rva, size)) return FALSE;
    for (; count; --count, sections += IMAGE_SIZEOF_SECTION_HEADER) {
        unsigned extent = u32(sections + 8);
        unsigned start = u32(sections + 12);
        unsigned raw_size = u32(sections + 16);
        if (raw_size < extent) extent = raw_size;
        if (rva >= start && within(extent, rva - start, size)) return TRUE;
    }
    return FALSE;
}

static const unsigned char *resource_entries(const unsigned char *root, unsigned size,
                                             unsigned offset, unsigned *count)
{
    if (!within(size, offset, 16)) return NULL;
    const unsigned char *dir = root + offset;
    unsigned named = u16(dir + 12), ids = u16(dir + 14);
    if (!within(size, offset + 16, (named + ids) * 8)) return NULL;
    *count = ids;
    return dir + 16 + named * 8;
}

static BOOL resource_subdir(const unsigned char *root, unsigned size,
                            unsigned *offset, unsigned id)
{
    unsigned count;
    const unsigned char *entry = resource_entries(root, size, *offset, &count);
    if (!entry) return FALSE;
    for (; count; --count, entry += 8) {
        uint32_t child = u32(entry + 4);
        if (u32(entry) == id && (child & 0x80000000u)) {
            *offset = child & 0x7fffffffu;
            return TRUE;
        }
    }
    return FALSE;
}

const unsigned char *AppResource(unsigned type, unsigned id, unsigned *length)
{
    if (length) *length = 0;
    const unsigned char *image = AppImageBase;
    if (type > UINT16_MAX || id > UINT16_MAX || u16(image) != IMAGE_DOS_SIGNATURE)
        return NULL;
    unsigned nt = u32(image + 0x3c);
    if (nt < sizeof(IMAGE_DOS_HEADER) || !within(HeaderPage, nt, 24) ||
        u32(image + nt) != IMAGE_NT_SIGNATURE) return NULL;
    unsigned count = u16(image + nt + 6), opt_size = u16(image + nt + 20);
    unsigned opt = nt + 24;
    const unsigned dir_offset = 112 + IMAGE_DIRECTORY_ENTRY_RESOURCE * 8;
    if (opt_size < dir_offset + 8 || !within(HeaderPage, opt, opt_size) ||
        !within(HeaderPage, opt + opt_size, count * IMAGE_SIZEOF_SECTION_HEADER) ||
        u16(image + opt) != IMAGE_NT_OPTIONAL_HDR64_MAGIC ||
        u32(image + opt + 108) <= IMAGE_DIRECTORY_ENTRY_RESOURCE) return NULL;

    unsigned image_size = u32(image + opt + 56);
    unsigned rva = u32(image + opt + dir_offset);
    unsigned size = u32(image + opt + dir_offset + 4);
    const unsigned char *sections = image + opt + opt_size;
    if (!rva || !size || !in_image_section(sections, count, image_size, rva, size))
        return NULL;
    const unsigned char *root = image + rva;
    unsigned offset = 0;
    if (!resource_subdir(root, size, &offset, type) || !resource_subdir(root, size, &offset, id))
        return NULL;

    /* This projection runs with an English (US) locale. Prefer that leaf,
     * then neutral, then the first numeric language of the installed image. */
    unsigned languages;
    const unsigned char *entry = resource_entries(root, size, offset, &languages);
    if (!entry) return NULL;
    const unsigned char *data = NULL;
    unsigned preference = 0;
    for (; languages; --languages, entry += 8) {
        unsigned lang = u32(entry), leaf = u32(entry + 4);
        if (lang > UINT16_MAX || (leaf & 0x80000000u) || !within(size, leaf, 16)) continue;
        unsigned rank = lang == MAKELANGID(LANG_ENGLISH, SUBLANG_ENGLISH_US) ? 3 : lang == 0 ? 2 : 1;
        if (rank > preference) {
            data = root + leaf;
            preference = rank;
            if (rank == 3) break;
        }
    }
    if (!data) return NULL;
    rva = u32(data);
    size = u32(data + 4);
    if (!rva || !in_image_section(sections, count, image_size, rva, size)) return NULL;
    if (length) *length = size;
    return image + rva;
}

static BOOL app_module(HINSTANCE module)
{
    return !module || (const void *)module == AppImageBase;
}

int WINAPI LoadStringW(HINSTANCE module, UINT id, LPWSTR buffer, int capacity)
{
    if (!buffer || capacity < 0) return 0;
    if (capacity) buffer[0] = 0;
    else {
        const WCHAR *string = NULL;
        memcpy(buffer, &string, sizeof(string));
    }
    if (!app_module(module)) return 0;

    unsigned bytes;
    const unsigned char *p = AppResource(6, ((id & 0xffffu) >> 4) + 1, &bytes); /* RT_STRING */
    if (!p) return 0;
    for (unsigned skip = id & 15; bytes >= 2; --skip) {
        unsigned length = u16(p);
        p += 2;
        bytes -= 2;
        if (length * 2 > bytes) return 0;
        if (skip) {
            p += length * 2;
            bytes -= length * 2;
            continue;
        }
        if (!capacity) {
            if ((uintptr_t)p & (sizeof(WCHAR) - 1)) return 0;
            const WCHAR *string = (const WCHAR *)(const void *)p;
            memcpy(buffer, &string, sizeof(string));
            return (int)length;
        }
        if (length >= (unsigned)capacity) length = (unsigned)capacity - 1;
        for (unsigned i = 0; i < length; ++i) buffer[i] = (WCHAR)u16(p + i * 2);
        buffer[length] = 0;
        return (int)length;
    }
    return 0;
}

struct Bitmap {
    const unsigned char *bits, *palette;
    uint32_t *pixels;
    unsigned width, height, stride, depth;
    unsigned draw_width, draw_height;
    UINT_PTR handle;
    struct Dc *selected_in;
    unsigned shared_id;
    BOOL top_down, mono;
};

enum { SysBrush = 0x20, BitmapKind = 0x40, DcKind = 0x80,
       DrawKind = 0xa0, StockKind = 0xc0, DefaultBitmapIndex = 21 };
#define StockHandle(index) ((HGDIOBJ)(UINT_PTR)(StockKind + (index)))

enum DcSurface { MemorySurface, DisplaySurface, OverlaySurface, ChildSurface };
enum { MemoryDcCount = 8, OverlayDcSlot = MemoryDcCount,
       FirstChildDcSlot = OverlayDcSlot + 1, ChildDcCount = 8 };

struct Dc {
    UINT_PTR handle;
    HGDIOBJ bitmap, brush, pen, font;
    struct AppGdiText text;
    RECT clip;
    BOOL clipped;
    uint32_t default_pixel;
    enum DcSurface surface;
    POINT origin;
    RECT viewport;
};

struct DrawObject {
    UINT_PTR handle;
    UINT type, selected;
    union {
        LOGBRUSH brush;
        LOGPEN pen;
        LOGFONTW font;
        RECT region;
    } value;
};

#define DC_DEFAULTS \
    .bitmap = DefaultBitmap, .brush = StockHandle(WHITE_BRUSH), \
    .pen = StockHandle(BLACK_PEN), .font = StockHandle(SYSTEM_FONT), \
    .text = {.background = RGB(255, 255, 255), .backgroundMode = OPAQUE}

/* Single-threaded, process-private DLL state. Share the offscreen pixel
 * budget across live compatible bitmaps, rather than one buffer per handle. */
static uint32_t memory_pixels[MemoryPixelCapacity];
static struct Bitmap bitmaps[32];
static struct DrawObject draw_objects[32];
static struct Dc dcs[FirstChildDcSlot + ChildDcCount];
static struct Dc display = {.surface = DisplaySurface, DC_DEFAULTS};
static UINT_PTR serial;

static UINT_PTR new_handle(unsigned kind, unsigned index)
{
    return (++serial << 8) | kind | index;
}

static struct Bitmap *bitmap_object(HGDIOBJ object)
{
    UINT_PTR handle = (UINT_PTR)object;
    unsigned slot = (unsigned)(handle & 0xff) - BitmapKind;
    if (slot >= ARRAYSIZE(bitmaps) || bitmaps[slot].handle != handle) return NULL;
    return &bitmaps[slot];
}

static struct DrawObject *draw_object(HGDIOBJ object)
{
    UINT_PTR handle = (UINT_PTR)object;
    unsigned slot = (unsigned)(handle & 0xff) - DrawKind;
    if (slot >= ARRAYSIZE(draw_objects) || draw_objects[slot].handle != handle) return NULL;
    return &draw_objects[slot];
}

static struct DrawObject *new_draw_object(UINT type)
{
    for (unsigned i = 0; i < ARRAYSIZE(draw_objects); ++i) {
        struct DrawObject *object = &draw_objects[i];
        if (object->handle) continue;
        object->type = type;
        object->selected = 0;
        object->handle = new_handle(DrawKind, i);
        return object;
    }
    return NULL;
}

static struct Dc *dc_object(HDC dc)
{
    if (dc == DisplayDC) return &display;
    UINT_PTR handle = (UINT_PTR)dc;
    unsigned slot = (unsigned)(handle & 0xff) - DcKind;
    if (slot >= ARRAYSIZE(dcs) || dcs[slot].handle != handle) return NULL;
    return &dcs[slot];
}

static BOOL screen_dc(const struct Dc *dc)
{
    return dc->surface != MemorySurface;
}

static POINT screen_origin(const struct Dc *dc)
{
    if (dc->surface == ChildSurface) return dc->origin;
    return (POINT){AppOriginX(), AppOriginY()};
}

static uint32_t *reserve_pixels(unsigned width, unsigned height)
{
    if (width > ARRAYSIZE(memory_pixels) / height) return NULL;
    unsigned count = width * height, offset = 0;
    while (offset <= ARRAYSIZE(memory_pixels) - count) {
        unsigned next = offset;
        for (unsigned i = 0; i < ARRAYSIZE(bitmaps); ++i) {
            const struct Bitmap *bitmap = &bitmaps[i];
            if (!bitmap->handle || !bitmap->pixels) continue;
            unsigned start = (unsigned)(bitmap->pixels - memory_pixels);
            unsigned end = start + bitmap->draw_width * bitmap->draw_height;
            if (start < offset + count && end > offset && end > next) next = end;
        }
        if (next == offset) return memory_pixels + offset;
        offset = next;
    }
    return NULL;
}

static unsigned palette_index(const unsigned char *row, unsigned x, unsigned depth)
{
    if (depth == 8) return row[x];
    /* Nibble extraction from ReactOS DIB_4BPP_GetPixel (win32ss/gdi/dib/dib4bpp.c). */
    if (depth == 4) return (row[x >> 1] >> ((1 - (x & 1)) << 2)) & 0x0f;
    return (row[x >> 3] >> (7 - (x & 7))) & 1;
}

static BOOL parse_dib(struct Bitmap *bitmap, const unsigned char *dib, unsigned size)
{
    if (size < sizeof(BITMAPINFOHEADER) || u32(dib) != sizeof(BITMAPINFOHEADER) ||
        u16(dib + 12) != 1 || u32(dib + 16) != BI_RGB) return FALSE;
    int32_t width = (int32_t)u32(dib + 4), height = (int32_t)u32(dib + 8);
    unsigned depth = u16(dib + 14);
    if (width <= 0 || !height || height == INT32_MIN ||
        (depth != 1 && depth != 4 && depth != 8 && depth != 16 && depth != 24 && depth != 32))
        return FALSE;
    unsigned colors = u32(dib + 32);
    unsigned max_colors = depth <= 8 ? 1u << depth : 0;
    if (!colors) colors = max_colors;
    if ((max_colors && colors > max_colors) || colors > (size - sizeof(BITMAPINFOHEADER)) / 4)
        return FALSE;
    unsigned bits_offset = sizeof(BITMAPINFOHEADER) + colors * 4;
    unsigned rows = (unsigned)(height < 0 ? -height : height);
    uint64_t stride = (((uint64_t)width * depth + 31) / 32) * 4;
    if (stride > (size - bits_offset) / rows) return FALSE;

    bitmap->bits = dib + bits_offset;
    bitmap->palette = dib + sizeof(BITMAPINFOHEADER);
    bitmap->stride = (unsigned)stride;
    bitmap->width = (unsigned)width;
    bitmap->height = rows;
    bitmap->depth = depth;
    bitmap->top_down = height < 0;
    if (colors < max_colors) {
        const unsigned char *row = bitmap->bits;
        for (unsigned y = 0; y < rows; ++y, row += stride)
            for (unsigned x = 0; x < (unsigned)width; ++x)
                if (palette_index(row, x, depth) >= colors) return FALSE;
    }
    return TRUE;
}

HANDLE WINAPI LoadImageW(HINSTANCE module, LPCWSTR name, UINT type, int width, int height, UINT flags)
{
    UINT_PTR id = (UINT_PTR)name;
    /* A null module requests OEM bitmaps. Only numeric resources in the
     * process image, without color conversion or a writable DIB, are mapped. */
    if (type != IMAGE_BITMAP || (const void *)module != AppImageBase || !id || id > UINT16_MAX ||
        width < 0 || height < 0 || (flags & ~(LR_SHARED | LR_DEFAULTSIZE))) return NULL;
    if (flags & LR_SHARED) {
        for (unsigned i = 0; i < ARRAYSIZE(bitmaps); ++i)
            if (bitmaps[i].handle && bitmaps[i].shared_id == id) return (HANDLE)bitmaps[i].handle;
    }
    unsigned length;
    const unsigned char *resource = AppResource(2, (unsigned)id, &length); /* RT_BITMAP */
    if (!resource) return NULL;
    for (unsigned i = 0; i < ARRAYSIZE(bitmaps); ++i) {
        struct Bitmap *bitmap = &bitmaps[i];
        if (bitmap->handle) continue;
        if (!parse_dib(bitmap, resource, length)) return NULL;
        bitmap->pixels = NULL;
        bitmap->mono = FALSE;
        bitmap->draw_width = width ? (unsigned)width : bitmap->width;
        bitmap->draw_height = height ? (unsigned)height : bitmap->height;
        bitmap->selected_in = NULL;
        bitmap->shared_id = flags & LR_SHARED ? (unsigned)id : 0;
        bitmap->handle = new_handle(BitmapKind, i);
        return (HANDLE)bitmap->handle;
    }
    return NULL;
}

HBITMAP WINAPI LoadBitmapW(HINSTANCE module, LPCWSTR name)
{
    return (HBITMAP)LoadImageW(module, name, IMAGE_BITMAP, 0, 0, 0);
}

HDC WINAPI CreateCompatibleDC(HDC dc)
{
    if (dc && !dc_object(dc)) return NULL;
    for (unsigned i = 0; i < MemoryDcCount; ++i) {
        if (dcs[i].handle) continue;
        dcs[i] = (struct Dc){.handle = new_handle(DcKind, i), DC_DEFAULTS};
        return (HDC)dcs[i].handle;
    }
    return NULL;
}

HBITMAP WINAPI CreateCompatibleBitmap(HDC dc, int width, int height)
{
    struct Dc *target = dc_object(dc);
    if (!target || width < 0 || height < 0) return NULL;
    if (!width || !height) return (HBITMAP)DefaultBitmap;
    for (unsigned i = 0; i < ARRAYSIZE(bitmaps); ++i) {
        struct Bitmap *bitmap = &bitmaps[i];
        if (bitmap->handle) continue;
        uint32_t *pixels = reserve_pixels((unsigned)width, (unsigned)height);
        if (!pixels) return NULL;
        const struct Bitmap *reference = bitmap_object(target->bitmap);
        BOOL mono = !screen_dc(target) && (!reference || reference->mono);
        memset(pixels, 0, (size_t)width * height * sizeof(*pixels));
        *bitmap = (struct Bitmap){
            .pixels = pixels, .draw_width = (unsigned)width, .draw_height = (unsigned)height,
            .handle = new_handle(BitmapKind, i), .mono = mono,
        };
        return (HBITMAP)bitmap->handle;
    }
    return NULL;
}

static void release_selection(HGDIOBJ handle)
{
    struct DrawObject *object = draw_object(handle);
    if (object) --object->selected;
}

static void release_dc(struct Dc *dc)
{
    struct Bitmap *bitmap = bitmap_object(dc->bitmap);
    if (bitmap) bitmap->selected_in = NULL;
    release_selection(dc->brush);
    release_selection(dc->pen);
    release_selection(dc->font);
    dc->handle = 0;
}

void AppGdiResetDisplay(void)
{
    release_dc(&display);
    display = (struct Dc){.surface = DisplaySurface, DC_DEFAULTS};
    for (unsigned i = OverlayDcSlot; i < ARRAYSIZE(dcs); ++i)
        if (dcs[i].handle) release_dc(&dcs[i]);
}

HDC AppGdiOverlayDC(HDC root)
{
    if (root != DisplayDC) return NULL;
    struct Dc *overlay = &dcs[OverlayDcSlot];
    if (!overlay->handle) {
        *overlay = (struct Dc){
            .handle = new_handle(DcKind, OverlayDcSlot), .surface = OverlaySurface, DC_DEFAULTS,
        };
    }
    return (HDC)overlay->handle;
}

BOOL AppGdiReleaseChildDC(HDC dc)
{
    struct Dc *target = dc_object(dc);
    if (!target || target->surface != ChildSurface) return FALSE;
    release_dc(target);
    return TRUE;
}

BOOL WINAPI DeleteDC(HDC dc)
{
    struct Dc *target = dc_object(dc);
    if (!target || screen_dc(target)) return FALSE;
    release_dc(target);
    return TRUE;
}

/* Classic system colors as COLORREF (00BBGGRR). System and stock brushes
 * have permanent handles; a COLOR_* + 1 background token is not a brush. */
static const COLORREF system_colors[COLOR_MENUBAR + 1] = {
    0xc8c8c8, 0x000000, 0x6a240a, 0x808080, 0xf0f0f0, 0xffffff, 0x646464,
    0x000000, 0x000000, 0xffffff, 0xb4b4b4, 0xf4f7fc, 0xababab, 0x6a240a,
    0xffffff, 0xc0c0c0, 0x808080, 0x808080, 0x000000, 0xd8e4f0, 0xffffff,
    0x404040, 0xe3e3e3, 0x000000, 0xe1ffff, 0, 0xcc6600, 0xf0caa6,
    0xd8e4f0, 0x6a240a, 0xf0f0f0,
};
static const COLORREF stock_colors[] = { 0xffffff, 0xc0c0c0, 0x808080, 0x404040, 0 };

COLORREF WINAPI GetSysColor(int index)
{
    return (unsigned)index < ARRAYSIZE(system_colors) ? system_colors[index] : 0;
}

HBRUSH WINAPI GetSysColorBrush(int index)
{
    return (unsigned)index < ARRAYSIZE(system_colors) ? (HBRUSH)(uintptr_t)(SysBrush + index) : NULL;
}

static UINT stock_type(UINT_PTR index)
{
    if (index <= NULL_BRUSH) return OBJ_BRUSH;
    if (index >= WHITE_PEN && index <= NULL_PEN) return OBJ_PEN;
    if ((index >= OEM_FIXED_FONT && index <= DEVICE_DEFAULT_FONT) ||
        index == SYSTEM_FIXED_FONT || index == DEFAULT_GUI_FONT) return OBJ_FONT;
    return 0;
}

HGDIOBJ WINAPI GetStockObject(int index)
{
    if (index == DefaultBitmapIndex) return DefaultBitmap;
    return stock_type((unsigned)index) ? StockHandle(index) : NULL;
}

static UINT permanent_type(HGDIOBJ object)
{
    UINT_PTR id = (UINT_PTR)object;
    if (object == DefaultBitmap) return OBJ_BITMAP;
    if (id - SysBrush < ARRAYSIZE(system_colors)) return OBJ_BRUSH;
    return stock_type(id - StockKind);
}

HPEN WINAPI CreatePen(int style, int width, COLORREF color)
{
    if ((unsigned)style > PS_INSIDEFRAME || width == INT_MIN) return NULL;
    if (width < 0) width = -width;
    if (width > 1 && style >= PS_DASH && style <= PS_DASHDOTDOT) style = PS_SOLID;
    if (style == PS_NULL) return (HPEN)StockHandle(NULL_PEN);
    struct DrawObject *object = new_draw_object(OBJ_PEN);
    if (!object) return NULL;
    object->value.pen = (LOGPEN){(UINT)style, {width, 0}, color};
    return (HPEN)object->handle;
}

HBRUSH WINAPI CreateSolidBrush(COLORREF color)
{
    struct DrawObject *object = new_draw_object(OBJ_BRUSH);
    if (!object) return NULL;
    object->value.brush = (LOGBRUSH){BS_SOLID, color, 0};
    return (HBRUSH)object->handle;
}

HFONT WINAPI CreateFontIndirectW(const LOGFONTW *font)
{
    if (!font) return NULL;
    struct DrawObject *object = new_draw_object(OBJ_FONT);
    if (!object) return NULL;
    object->value.font = *font;
    object->value.font.lfFaceName[LF_FACESIZE - 1] = 0;
    return (HFONT)object->handle;
}

static HGDIOBJ *selection(struct Dc *dc, UINT type)
{
    switch (type) {
    case OBJ_BITMAP: return screen_dc(dc) ? NULL : &dc->bitmap;
    case OBJ_BRUSH: return &dc->brush;
    case OBJ_PEN: return &dc->pen;
    case OBJ_FONT: return &dc->font;
    default: return NULL;
    }
}

HGDIOBJ WINAPI GetCurrentObject(HDC dc, UINT type)
{
    struct Dc *target = dc_object(dc);
    HGDIOBJ *selected = target ? selection(target, type) : NULL;
    return selected ? *selected : NULL;
}

HGDIOBJ WINAPI SelectObject(HDC dc, HGDIOBJ object)
{
    struct Dc *target = dc_object(dc);
    if (!target) return NULL;
    struct DrawObject *drawing = draw_object(object);
    struct Bitmap *bitmap = bitmap_object(object);
    UINT type = bitmap ? OBJ_BITMAP : drawing ? drawing->type : permanent_type(object);
    HGDIOBJ *selected = selection(target, type);
    if (!selected) return NULL;
    HGDIOBJ previous = *selected;
    if (previous == object) return previous;
    if (bitmap && bitmap->selected_in) return NULL;

    if (type == OBJ_BITMAP) {
        struct Bitmap *old = bitmap_object(previous);
        if (old) old->selected_in = NULL;
        if (bitmap) bitmap->selected_in = target;
    } else {
        release_selection(previous);
        if (drawing) ++drawing->selected;
    }
    *selected = object;
    return previous;
}

BOOL WINAPI DeleteObject(HGDIOBJ object)
{
    struct Bitmap *bitmap = bitmap_object(object);
    if (bitmap) {
        if (bitmap->selected_in) return FALSE;
        if (!bitmap->shared_id) bitmap->handle = 0;
        return TRUE;
    }
    struct DrawObject *drawing = draw_object(object);
    if (!drawing) return permanent_type(object) != 0;
    if (drawing->selected) return FALSE;
    drawing->handle = 0;
    return TRUE;
}

BOOL AppGdiPen(HDC dc, LOGPEN *pen)
{
    HGDIOBJ handle = GetCurrentObject(dc, OBJ_PEN);
    if (!handle) return FALSE;
    const struct DrawObject *object = draw_object(handle);
    if (object) *pen = object->value.pen;
    else *pen = (LOGPEN){
        handle == StockHandle(NULL_PEN) ? PS_NULL : PS_SOLID,
        {1, 0}, handle == StockHandle(WHITE_PEN) ? RGB(255, 255, 255) : 0,
    };
    return TRUE;
}

BOOL AppGdiBrush(HDC dc, HBRUSH brush, LOGBRUSH *brush_info)
{
    struct Dc *target = dc_object(dc);
    if (!target) return FALSE;
    HGDIOBJ handle = brush ? (HGDIOBJ)brush : target->brush;
    const struct DrawObject *object = draw_object(handle);
    if (object) {
        if (object->type != OBJ_BRUSH) return FALSE;
        *brush_info = object->value.brush;
        return TRUE;
    }
    UINT_PTR id = (UINT_PTR)handle;
    if (id - SysBrush < ARRAYSIZE(system_colors)) {
        *brush_info = (LOGBRUSH){BS_SOLID, system_colors[id - SysBrush], 0};
    } else if (id - StockKind < ARRAYSIZE(stock_colors)) {
        *brush_info = (LOGBRUSH){BS_SOLID, stock_colors[id - StockKind], 0};
    } else if (handle == StockHandle(NULL_BRUSH)) {
        *brush_info = (LOGBRUSH){BS_NULL, 0, 0};
    } else return FALSE;
    return TRUE;
}

BOOL AppGdiObjectFont(HGDIOBJ handle, LOGFONTW *font)
{
    if (!font) return FALSE;
    const struct DrawObject *object = draw_object(handle);
    if (object) {
        if (object->type != OBJ_FONT) return FALSE;
        *font = object->value.font;
        return TRUE;
    }
    if (permanent_type(handle) != OBJ_FONT) return FALSE;
    *font = (LOGFONTW){.lfHeight = 16, .lfWidth = 8, .lfWeight = FW_NORMAL};
    return TRUE;
}

BOOL AppGdiFont(HDC dc, LOGFONTW *font)
{
    return AppGdiObjectFont(GetCurrentObject(dc, OBJ_FONT), font);
}

struct AppGdiText *AppGdiText(HDC dc)
{
    struct Dc *target = dc_object(dc);
    return target ? &target->text : NULL;
}

static RECT clip_rect(RECT clip, int64_t left, int64_t top, int64_t right, int64_t bottom)
{
    if (left < clip.left) left = clip.left;
    if (top < clip.top) top = clip.top;
    if (right > clip.right) right = clip.right;
    if (bottom > clip.bottom) bottom = clip.bottom;
    if (left >= right || top >= bottom) return (RECT){0};
    return (RECT){(LONG)left, (LONG)top, (LONG)right, (LONG)bottom};
}

static RECT intersect(RECT a, RECT b)
{
    return clip_rect(a, b.left, b.top, b.right, b.bottom);
}

static RECT ordered_rect(int left, int top, int right, int bottom)
{
    return (RECT){
        left < right ? left : right, top < bottom ? top : bottom,
        left < right ? right : left, top < bottom ? bottom : top,
    };
}

static RECT target_bounds(const struct Dc *dc)
{
    if (dc->surface == ChildSurface) return dc->viewport;
    if (screen_dc(dc)) {
        POINT origin = screen_origin(dc);
        const RECT grant = {-origin.x, -origin.y, WinWidth - origin.x, WinHeight - origin.y};
        if (dc->surface == OverlaySurface) return grant;
        RECT bounds;
        AppClientBounds(&bounds);
        return intersect(grant, bounds);
    }
    const struct Bitmap *bitmap = bitmap_object(dc->bitmap);
    return (RECT){0, 0, bitmap ? (LONG)bitmap->draw_width : 1,
                       bitmap ? (LONG)bitmap->draw_height : 1};
}

static RECT dc_bounds(const struct Dc *dc)
{
    RECT bounds = target_bounds(dc);
    return dc->clipped ? intersect(bounds, dc->clip) : bounds;
}

HDC AppGdiChildDC(HDC root, const RECT *child_bounds, const RECT *root_clip)
{
    if (root != DisplayDC || !child_bounds) return NULL;
    RECT child = *child_bounds;
    int64_t width = (int64_t)child.right - child.left, height = (int64_t)child.bottom - child.top;
    if (width < 0 || width > INT_MAX || height < 0 || height > INT_MAX) return NULL;
    for (unsigned i = FirstChildDcSlot; i < ARRAYSIZE(dcs); ++i) {
        struct Dc *dc = &dcs[i];
        if (dc->handle) continue;
        RECT visible = intersect(dc_bounds(&display), child);
        if (root_clip) visible = intersect(visible, *root_clip);
        POINT origin = {0};
        if (visible.left != visible.right) {
            origin = (POINT){AppOriginX() + child.left, AppOriginY() + child.top};
            visible.left -= child.left;
            visible.right -= child.left;
            visible.top -= child.top;
            visible.bottom -= child.top;
        }
        *dc = (struct Dc){
            .handle = new_handle(DcKind, i), .surface = ChildSurface,
            .origin = origin, .viewport = visible, DC_DEFAULTS,
        };
        return (HDC)dc->handle;
    }
    return NULL;
}

BOOL AppGdiBounds(HDC dc, RECT *bounds)
{
    struct Dc *target = dc_object(dc);
    if (!target) return FALSE;
    *bounds = dc_bounds(target);
    return TRUE;
}

int WINAPI GetClipBox(HDC dc, LPRECT bounds)
{
    if (!bounds || !AppGdiBounds(dc, bounds)) return ERROR;
    return bounds->right > bounds->left && bounds->bottom > bounds->top ? SIMPLEREGION : NULLREGION;
}

int WINAPI IntersectClipRect(HDC dc, int left, int top, int right, int bottom)
{
    struct Dc *target = dc_object(dc);
    if (!target) return ERROR;
    RECT rect = ordered_rect(left, top, right, bottom);
    target->clip = target->clipped ? intersect(target->clip, rect) : rect;
    target->clipped = TRUE;
    return GetClipBox(dc, &rect);
}

HRGN WINAPI CreateRectRgn(int left, int top, int right, int bottom)
{
    struct DrawObject *region = new_draw_object(OBJ_REGION);
    if (!region) return NULL;
    region->value.region = ordered_rect(left, top, right, bottom);
    return (HRGN)region->handle;
}

int WINAPI SelectClipRgn(HDC dc, HRGN region)
{
    struct Dc *target = dc_object(dc);
    if (!target) return ERROR;
    if (region) {
        const struct DrawObject *object = draw_object((HGDIOBJ)region);
        if (!object || object->type != OBJ_REGION) return ERROR;
        target->clip = object->value.region;
    }
    target->clipped = region != NULL;
    RECT bounds;
    return GetClipBox(dc, &bounds);
}

static uint32_t xrgb(COLORREF color)
{
    return ((color & 0xff) << 16) | (color & 0xff00) | ((color >> 16) & 0xff);
}

static uint32_t mono_pixel(uint32_t pixel)
{
    unsigned red = (pixel >> 16) & 0xff, green = (pixel >> 8) & 0xff, blue = pixel & 0xff;
    return 299 * red + 587 * green + 114 * blue >= 128000 ? 0xffffff : 0;
}

static void paint_rect(struct Dc *dc, RECT r, uint32_t pixel)
{
    if (r.left == r.right) return;
    if (screen_dc(dc)) {
        POINT origin = screen_origin(dc);
        AppFill(r.left + origin.x, r.top + origin.y,
                r.right - r.left, r.bottom - r.top, pixel);
        return;
    }
    struct Bitmap *bitmap = bitmap_object(dc->bitmap);
    if (!bitmap) {
        dc->default_pixel = mono_pixel(pixel);
        return;
    }
    uint32_t *row = bitmap->pixels + r.top * bitmap->draw_width;
    if (bitmap->mono) pixel = mono_pixel(pixel);
    for (LONG y = r.top; y < r.bottom; ++y, row += bitmap->draw_width)
        for (LONG x = r.left; x < r.right; ++x) row[x] = pixel;
}

void AppGdiFill(HDC dc, int x, int y, int width, int height, COLORREF color)
{
    struct Dc *target = dc_object(dc);
    RECT r = clip_rect(dc_bounds(target), x, y, (int64_t)x + width, (int64_t)y + height);
    paint_rect(target, r, xrgb(color));
}

int WINAPI FillRect(HDC dc, const RECT *rect, HBRUSH brush)
{
    LOGBRUSH info;
    UINT_PTR id = (UINT_PTR)brush;
    if (id && id <= ARRAYSIZE(system_colors)) brush = GetSysColorBrush((int)id - 1);
    if (!rect || !brush || !AppGdiBrush(dc, brush, &info)) return 0;
    struct Dc *target = dc_object(dc);
    RECT r = intersect(dc_bounds(target), *rect);
    if (info.lbStyle == BS_NULL || r.left == r.right) return 1;
    if (!AppGdiPrepare(dc)) return 0;
    paint_rect(target, r, xrgb(info.lbColor));
    return 1;
}

int WINAPI FrameRect(HDC dc, const RECT *rect, HBRUSH brush)
{
    LOGBRUSH info;
    if (!rect || !brush || !AppGdiBrush(dc, brush, &info)) return 0;
    if (info.lbStyle == BS_NULL || rect->left >= rect->right || rect->top >= rect->bottom) return 1;
    struct Dc *target = dc_object(dc);
    RECT bounds = dc_bounds(target);
    RECT visible = intersect(bounds, *rect);
    if (visible.left == visible.right) return 1;
    if (!AppGdiPrepare(dc)) return 0;
    int64_t left = rect->left, top = rect->top, right = rect->right, bottom = rect->bottom;
    uint32_t pixel = xrgb(info.lbColor);
    paint_rect(target, clip_rect(bounds, left, top, right, top + 1), pixel);
    if (bottom > top + 1)
        paint_rect(target, clip_rect(bounds, left, bottom - 1, right, bottom), pixel);
    if (bottom > top + 2) {
        paint_rect(target, clip_rect(bounds, left, top + 1, left + 1, bottom - 1), pixel);
        if (right > left + 1)
            paint_rect(target, clip_rect(bounds, right - 1, top + 1, right, bottom - 1), pixel);
    }
    return 1;
}

BOOL WINAPI PatBlt(HDC dc, int x, int y, int width, int height, DWORD rop)
{
    struct Dc *target = dc_object(dc);
    if (!target || width < 0 || height < 0) return FALSE;
    COLORREF color = 0;
    if (rop == PATCOPY) {
        LOGBRUSH brush;
        if (!AppGdiBrush(dc, NULL, &brush)) return FALSE;
        if (brush.lbStyle == BS_NULL) return TRUE;
        color = brush.lbColor;
    } else if (rop == WHITENESS) color = RGB(255, 255, 255);
    else if (rop != BLACKNESS) return FALSE;
    RECT r = clip_rect(dc_bounds(target), x, y, (int64_t)x + width, (int64_t)y + height);
    if (r.left == r.right) return TRUE;
    if (!AppGdiPrepare(dc)) return FALSE;
    paint_rect(target, r, xrgb(color));
    return TRUE;
}

static uint32_t dib_pixel(const struct Bitmap *bitmap, const unsigned char *row, unsigned x)
{
    unsigned depth = bitmap->depth;
    if (depth <= 8) {
        row = bitmap->palette + 4 * palette_index(row, x, depth);
    } else if (depth == 16) {
        unsigned rgb = u16(row + x * 2);
        unsigned r = (rgb >> 10) & 31, g = (rgb >> 5) & 31, b = rgb & 31;
        return ((r << 3 | r >> 2) << 16) | ((g << 3 | g >> 2) << 8) | (b << 3 | b >> 2);
    } else {
        row += x * (depth / 8);
    }
    return ((uint32_t)row[2] << 16) | ((uint32_t)row[1] << 8) | row[0];
}

static const unsigned char *dib_row(const struct Bitmap *bitmap, unsigned y)
{
    if (bitmap->draw_height != bitmap->height)
        y = (unsigned)((uint64_t)y * bitmap->height / bitmap->draw_height);
    if (!bitmap->top_down) y = bitmap->height - y - 1;
    return bitmap->bits + (size_t)y * bitmap->stride;
}

static void read_dib_row(const struct Bitmap *bitmap, unsigned x, unsigned y,
                         unsigned count, uint32_t *dest)
{
    const unsigned char *row = dib_row(bitmap, y);
    BOOL scale_x = bitmap->draw_width != bitmap->width;
    for (unsigned i = 0; i < count; ++i) {
        unsigned bx = x + i;
        if (scale_x) bx = (unsigned)((uint64_t)bx * bitmap->width / bitmap->draw_width);
        dest[i] = dib_pixel(bitmap, row, bx);
    }
}

BOOL AppGdiPrepare(HDC dc)
{
    struct Dc *target = dc_object(dc);
    if (!target) return FALSE;
    struct Bitmap *bitmap = bitmap_object(target->bitmap);
    if (!bitmap || bitmap->pixels) return TRUE;
    RECT bounds = dc_bounds(target);
    if (bounds.left == bounds.right) return TRUE;
    uint32_t *pixels = reserve_pixels(bitmap->draw_width, bitmap->draw_height);
    if (!pixels) return FALSE;
    for (unsigned y = 0; y < bitmap->draw_height; ++y)
        read_dib_row(bitmap, 0, y, bitmap->draw_width, pixels + y * bitmap->draw_width);
    bitmap->pixels = pixels;
    return TRUE;
}

struct Raster {
    uint32_t *pixels;
    unsigned stride;
    int x, y;
    BOOL mono;
};

static struct Raster raster(struct Dc *dc, const struct Bitmap *bitmap, int x, int y)
{
    if (screen_dc(dc)) {
        POINT origin = screen_origin(dc);
        return (struct Raster){(uint32_t *)(uintptr_t)WIN_PIXEL_BASE, WinStride / sizeof(uint32_t),
                               x + origin.x, y + origin.y, FALSE};
    }
    if (!bitmap) return (struct Raster){&dc->default_pixel, 1, x, y, TRUE};
    return (struct Raster){bitmap->pixels, bitmap->draw_width, x, y, bitmap->mono};
}

BOOL AppGdiXorPixel(HDC dc, int x, int y)
{
    struct Dc *target = dc_object(dc);
    if (!target) return FALSE;
    RECT bounds = dc_bounds(target);
    if (x < bounds.left || x >= bounds.right || y < bounds.top || y >= bounds.bottom) return TRUE;
    if (!AppGdiPrepare(dc)) return FALSE;
    struct Raster dst = raster(target, bitmap_object(target->bitmap), x, y);
    dst.pixels[dst.y * dst.stride + dst.x] ^= 0xffffff;
    return TRUE;
}

void AppGdiBlend(HDC dc, int x, int y, COLORREF color, BYTE alpha)
{
    struct Dc *target = dc_object(dc);
    if (!target) return;
    RECT bounds = dc_bounds(target);
    if (x < bounds.left || x >= bounds.right || y < bounds.top || y >= bounds.bottom) return;
    struct Raster dst = raster(target, bitmap_object(target->bitmap), x, y);
    uint32_t *pixel = dst.pixels + dst.y * dst.stride + dst.x;
    uint32_t ink = xrgb(color), prior = *pixel, result = 0;
    for (unsigned shift = 0; shift < 24; shift += 8) {
        unsigned a = (ink >> shift) & 255, b = (prior >> shift) & 255;
        result |= ((a * alpha + b * (255 - alpha) + 127) / 255) << shift;
    }
    *pixel = dst.mono ? mono_pixel(result) : result;
}

BOOL WINAPI BitBlt(HDC dc, int x, int y, int width, int height,
                   HDC source, int source_x, int source_y, DWORD rop)
{
    struct Dc *dst_dc = dc_object(dc), *src_dc = dc_object(source);
    if (!dst_dc || !src_dc || rop != SRCCOPY || width < 0 || height < 0) return FALSE;
    RECT r = clip_rect(dc_bounds(dst_dc), x, y, (int64_t)x + width, (int64_t)y + height);
    if (r.left == r.right) return TRUE;

    int64_t sx = source_x + ((int64_t)r.left - x), sy = source_y + ((int64_t)r.top - y);
    unsigned w = (unsigned)(r.right - r.left), h = (unsigned)(r.bottom - r.top);
    RECT src_bounds = target_bounds(src_dc);
    if (sx < src_bounds.left || sy < src_bounds.top || sx + w > src_bounds.right ||
        sy + h > src_bounds.bottom || !AppGdiPrepare(dc)) return FALSE;

    const struct Bitmap *dst_bitmap = bitmap_object(dst_dc->bitmap);
    const struct Bitmap *src_bitmap = bitmap_object(src_dc->bitmap);
    struct Raster dst = raster(dst_dc, dst_bitmap, r.left, r.top);
    struct Raster src = raster(src_dc, src_bitmap, (int)sx, (int)sy);
    if (!src.pixels) {
        uint32_t background = dst.mono ? xrgb(src_dc->text.background) : 0;
        for (unsigned i = 0; i < h; ++i) {
            uint32_t *out = dst.pixels + (dst.y + i) * dst.stride + dst.x;
            read_dib_row(src_bitmap, (unsigned)sx, (unsigned)sy + i, w, out);
            if (dst.mono)
                for (unsigned j = 0; j < w; ++j) out[j] = out[j] == background ? 0xffffff : 0;
        }
        return TRUE;
    }
    BOOL backwards = dst.pixels == src.pixels && dst.y > src.y;
    uint32_t foreground = xrgb(dst_dc->text.color);
    uint32_t background = xrgb((src.mono ? dst_dc : src_dc)->text.background);
    for (unsigned i = 0; i < h; ++i) {
        unsigned row = backwards ? h - 1 - i : i;
        uint32_t *out = dst.pixels + (dst.y + row) * dst.stride + dst.x;
        const uint32_t *in = src.pixels + (src.y + row) * src.stride + src.x;
        if (dst.mono == src.mono) {
            if (dst.pixels == src.pixels) memmove(out, in, w * sizeof(*out));
            else memcpy(out, in, w * sizeof(*out));
        } else if (src.mono) {
            for (unsigned j = 0; j < w; ++j) out[j] = in[j] ? background : foreground;
        } else {
            for (unsigned j = 0; j < w; ++j) out[j] = in[j] == background ? 0xffffff : 0;
        }
    }
    return TRUE;
}
