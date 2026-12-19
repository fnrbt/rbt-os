#ifndef APP_DIB_H
#define APP_DIB_H

#include <windows.h>

struct AppGdiText {
    POINT position;
    COLORREF color, background;
    int backgroundMode;
};

void AppClientBounds(RECT *bounds);
void AppGdiResetDisplay(void);
/* The grant-wide overlay uses root-client coordinates until display reset. */
HDC AppGdiOverlayDC(HDC root);
/* Inputs are root-client rectangles; the leased DC uses child-client coordinates. */
HDC AppGdiChildDC(HDC root, const RECT *child_bounds, const RECT *root_clip);
BOOL AppGdiReleaseChildDC(HDC dc);
BOOL AppGdiBounds(HDC dc, RECT *bounds);
/* Prepare once before emitting a batch of fills. */
BOOL AppGdiPrepare(HDC dc);
void AppGdiFill(HDC dc, int x, int y, int width, int height, COLORREF color);
unsigned AppGlyphIndex(unsigned code);
const unsigned char *AppGlyph(unsigned code, unsigned pixels, int bold, int italic,
                              int *left, int *top, int *width, int *rows, int *pitch);
void AppGdiBlend(HDC dc, int x, int y, COLORREF color, BYTE alpha);
BOOL AppGdiXorPixel(HDC dc, int x, int y);
BOOL AppGdiPen(HDC dc, LOGPEN *pen);
BOOL AppGdiBrush(HDC dc, HBRUSH brush, LOGBRUSH *brush_info);
BOOL AppGdiFont(HDC dc, LOGFONTW *font);
BOOL AppGdiObjectFont(HGDIOBJ object, LOGFONTW *font);
struct AppGdiText *AppGdiText(HDC dc);

#endif
