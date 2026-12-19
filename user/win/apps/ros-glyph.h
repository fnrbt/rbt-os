#ifndef FSC_ROS_GLYPH_H
#define FSC_ROS_GLYPH_H

#include <ft2build.h>
#include FT_GLYPH_H

/* Single-threaded. Uses the face's current charmap, sets its pixel size and
 * resets its transform. Requests synthetic bold/italic only if absent from
 * the face. Returns a cache-owned glyph, or NULL on failure. Do not modify
 * or free it; consume it before further cache operations can evict it. */
FT_BitmapGlyph AppRealGlyph(FT_Face face, unsigned codepoint, unsigned pixelHeight,
                            int bold, int italic);

/* Call before freeing a face (including via FT_Done_Library) or changing
 * its variation coordinates. Invalidates its borrowed glyphs. */
void AppForgetGlyphFace(FT_Face face);

#endif
