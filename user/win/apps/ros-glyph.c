#define WIN32_LEAN_AND_MEAN
#define _CRTIMP
#include <windows.h>
#include <stdlib.h>
#include "ros-glyph.h"

#include FT_BITMAP_H
#include FT_SYNTHESIS_H

/* The projection owns this list and calls it on its sole thread. There is no
 * Win32k mutex to acquire or assert, and no kernel debug channel. */
#define ASSERT_FREETYPE_LOCK_HELD() ((void)0)
#define DPRINT1(...) ((void)0)
#define ASSERT(expr) do { if (!(expr)) __builtin_trap(); } while (0)
#define RTL_STATIC_LIST_HEAD(name) LIST_ENTRY name = { &(name), &(name) }
#define ExAllocatePoolWithTag(pool, size, tag) malloc(size)
#define ExFreePoolWithTag(ptr, tag) free(ptr)

static void RemoveEntryList(PLIST_ENTRY entry)
{
    entry->Blink->Flink = entry->Flink;
    entry->Flink->Blink = entry->Blink;
}

static void InsertHeadList(PLIST_ENTRY head, PLIST_ENTRY entry)
{
    entry->Flink = head->Flink;
    entry->Blink = head;
    head->Flink->Blink = entry;
    head->Flink = entry;
}

/* The projection has no CRT memcmp import. */
static int GlyphCompare(const void *left, const void *right, size_t n)
{
    const unsigned char *a = left, *b = right;
    for (; n; --n, ++a, ++b) {
        if (*a != *b)
            return *a - *b;
    }
    return 0;
}

#define memcmp GlyphCompare
#include "ros-glyph-win32k.inc"
#undef memcmp

FT_BitmapGlyph AppRealGlyph(FT_Face face, unsigned codepoint, unsigned pixelHeight,
                            int bold, int italic)
{
    FONT_CACHE_ENTRY key = {0};

    if (FT_Set_Pixel_Sizes(face, 0, pixelHeight))
        return NULL;
    FT_Set_Transform(face, NULL, NULL);

    key.Hashed.GlyphIndex = FT_Get_Char_Index(face, codepoint);
    key.Hashed.Face = face;
    key.Hashed.lfHeight = (LONG)pixelHeight;
    key.Hashed.Aspect.Emu.Bold = bold && !(face->style_flags & FT_STYLE_FLAG_BOLD);
    key.Hashed.Aspect.Emu.Italic = italic && !(face->style_flags & FT_STYLE_FLAG_ITALIC);
    key.Hashed.Aspect.RenderMode = FT_RENDER_MODE_NORMAL;
    key.Hashed.matTransform = identityMat;
    return IntGetRealGlyph(&key);
}

void AppForgetGlyphFace(FT_Face face)
{
    RemoveCacheEntries(face);
}
