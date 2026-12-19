// A single GUI instance owns its FreeType library, heap and Win32k glyph
// cache. The only font source is the immutable face bound into this image.
#include "ros-glyph.h"
#include <freetype/ftmodapi.h>
#include <stddef.h>
#include <stdint.h>

extern const unsigned char ConsoleFace[], ConsoleFaceEnd[];
extern void *malloc(size_t);
extern void free(void *);
extern void *memcpy(void *, const void *, size_t);

static void *allocate(FT_Memory memory, long size)
{
    (void)memory;
    return size > 0 ? malloc((size_t)size) : NULL;
}

static void release(FT_Memory memory, void *data)
{
    (void)memory;
    free(data);
}

static void *resize(FT_Memory memory, long old, long size, void *data)
{
    void *next = allocate(memory, size);
    if (next && data) memcpy(next, data, (size_t)(old < size ? old : size));
    if (next || !size) free(data);
    return next;
}

static FT_Face console(void)
{
    static struct FT_MemoryRec_ heap = {NULL, allocate, release, resize};
    static FT_Face face;
    if (face) return face;
    FT_Library library;
    if (FT_New_Library(&heap, &library)) return NULL;
    FT_Add_Default_Modules(library);
    FT_Long bytes = (FT_Long)((uintptr_t)ConsoleFaceEnd - (uintptr_t)ConsoleFace);
    if (FT_New_Memory_Face(library, ConsoleFace, bytes, 0, &face)) {
        FT_Done_Library(library);
        return NULL;
    }
    return face;
}

unsigned AppGlyphIndex(unsigned code)
{
    FT_Face face = console();
    return face ? FT_Get_Char_Index(face, code) : 0;
}

const unsigned char *AppGlyph(unsigned code, unsigned pixels, int bold, int italic,
                              int *left, int *top, int *width, int *rows, int *pitch)
{
    FT_Face face = console();
    if (!face) return NULL;
    FT_BitmapGlyph glyph = AppRealGlyph(face, code, pixels, bold, italic);
    if (!glyph || glyph->bitmap.pixel_mode != FT_PIXEL_MODE_GRAY) return NULL;
    *left = glyph->left;
    *top = glyph->top;
    *width = glyph->bitmap.width;
    *rows = glyph->bitmap.rows;
    *pitch = glyph->bitmap.pitch;
    return glyph->bitmap.buffer;
}
