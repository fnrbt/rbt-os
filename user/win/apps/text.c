#define _GDI32_
#define WINUSERAPI
#define WINGDIAPI
#define WINBASEAPI
#define WINADVAPI
#define WINMMAPI
#include <windows.h>
#include <limits.h>
#include <stdint.h>
#include "dib.h"

enum { FontWidth = 8, FontHeight = 16, FontAscent = 12, FirstGlyph = ' ', LastGlyph = 0xfffd };

struct Font {
    int width, height, weight;
    BYTE italic, underlined, struck;
};

static int64_t min64(int64_t a, int64_t b) { return a < b ? a : b; }
static int64_t max64(int64_t a, int64_t b) { return a > b ? a : b; }
static LONG as_long(int64_t n) { return (LONG)min64(INT32_MAX, max64(INT32_MIN, n)); }
static int64_t magnitude(int64_t n) { return n < 0 ? -n : n; }

static BOOL get_font(HDC dc, struct Font *font)
{
    LOGFONTW log;
    if (!AppGdiFont(dc, &log)) return FALSE;
    int64_t height = log.lfHeight ? magnitude(log.lfHeight) : FontHeight;
    int64_t width = log.lfWidth ? magnitude(log.lfWidth) : max64(1, height * FontWidth / FontHeight);
    *font = (struct Font){as_long(width), as_long(height), log.lfWeight ? log.lfWeight : FW_NORMAL,
                          log.lfItalic, log.lfUnderline, log.lfStrikeOut};
    return TRUE;
}

static void fill(HDC dc, const RECT *clip, int64_t l, int64_t t, int64_t r, int64_t b, COLORREF color)
{
    l = max64(l, clip->left);
    t = max64(t, clip->top);
    r = min64(r, clip->right);
    b = min64(b, clip->bottom);
    if (l < r && t < b) AppGdiFill(dc, (int)l, (int)t, (int)(r - l), (int)(b - t), color);
}

static WCHAR next_glyph(LPCWSTR *p, LPCWSTR end)
{
    WCHAR c = *(*p)++;
    if (c >= 0xd800 && c <= 0xdbff && *p != end && **p >= 0xdc00 && **p <= 0xdfff) ++*p;
    return c;
}

static void glyph(HDC dc, const RECT *clip, const struct Font *font, int64_t x, int64_t y,
                  WCHAR c, COLORREF color, BOOL prefix, BOOL prefix_only)
{
    if (x >= clip->right || x + font->width <= clip->left || y >= clip->bottom ||
        y + font->height <= clip->top) return;
    if (c < FirstGlyph || c > LastGlyph) c = '?';
    if (!prefix_only && c != ' ') {
        // Fit the 0.6-em fixed pitch to the requested cell. Bound the strike
        // before entering FreeType, including for a caller-supplied LOGFONT.
        unsigned pixels = (unsigned)min64(256, ((int64_t)font->width * 5 + 1) / 3);
        int bearing, ascent, width, rows, pitch;
        const BYTE *mask = AppGlyph(c, pixels, font->weight >= FW_BOLD, font->italic,
                                    &bearing, &ascent, &width, &rows, &pitch);
        if (mask) {
            int64_t gx = x + bearing;
            int64_t gy = y + ((int64_t)font->height * 3 + 3) / 4 - ascent;
            int64_t left = max64(gx, max64(x, clip->left));
            int64_t top = max64(gy, max64(y, clip->top));
            int64_t right = min64(gx + width, min64(x + font->width, clip->right));
            int64_t bottom = min64(gy + rows, min64(y + font->height, clip->bottom));
            for (int64_t py = top; py < bottom; ++py) {
                const BYTE *row = mask + (py - gy) * pitch;
                for (int64_t px = left; px < right; ++px)
                    if (row[px - gx]) AppGdiBlend(dc, (int)px, (int)py, color, row[px - gx]);
            }
        }
    }
    int64_t rule = max64(1, font->height / FontHeight);
    if (prefix || (!prefix_only && font->underlined)) {
        int64_t top = y + (int64_t)(FontAscent + 1) * font->height / FontHeight;
        fill(dc, clip, x, top, x + font->width, top + rule, color);
    }
    if (!prefix_only && font->struck) {
        int64_t top = y + (int64_t)(FontAscent / 2) * font->height / FontHeight;
        fill(dc, clip, x, top, x + font->width, top + rule, color);
    }
}

COLORREF WINAPI SetTextColor(HDC dc, COLORREF color)
{
    struct AppGdiText *state = AppGdiText(dc);
    if (!state) return CLR_INVALID;
    COLORREF old = state->color;
    state->color = color;
    return old;
}

COLORREF WINAPI SetBkColor(HDC dc, COLORREF color)
{
    struct AppGdiText *state = AppGdiText(dc);
    if (!state) return CLR_INVALID;
    COLORREF old = state->background;
    state->background = color;
    return old;
}

int WINAPI SetBkMode(HDC dc, int mode)
{
    struct AppGdiText *state = AppGdiText(dc);
    if (!state || (mode != OPAQUE && mode != TRANSPARENT)) return 0;
    int old = state->backgroundMode;
    state->backgroundMode = mode;
    return old;
}

BOOL WINAPI GetTextMetricsW(HDC dc, LPTEXTMETRICW metrics)
{
    struct Font font;
    if (!metrics || !get_font(dc, &font)) return FALSE;
    LONG ascent = (LONG)(((int64_t)font.height * FontAscent + FontHeight - 1) / FontHeight);
    *metrics = (TEXTMETRICW){
        .tmHeight = font.height, .tmAscent = ascent, .tmDescent = font.height - ascent,
        .tmAveCharWidth = font.width, .tmMaxCharWidth = font.width, .tmWeight = font.weight,
        .tmDigitizedAspectX = 96, .tmDigitizedAspectY = 96,
        .tmFirstChar = FirstGlyph, .tmLastChar = LastGlyph, .tmDefaultChar = '?', .tmBreakChar = ' ',
        .tmItalic = font.italic, .tmUnderlined = font.underlined, .tmStruckOut = font.struck,
        .tmCharSet = ANSI_CHARSET,
    };
    return TRUE;
}

static int64_t text_width(LPCWSTR text, LPCWSTR end, int cell)
{
    int64_t cells = 0;
    while (text != end) { next_glyph(&text, end); ++cells; }
    return cells * cell;
}

BOOL WINAPI GetTextExtentPoint32W(HDC dc, LPCWSTR text, int count, LPSIZE extent)
{
    struct Font font;
    if (!extent || count < 0 || (count && !text) || !get_font(dc, &font)) return FALSE;
    *extent = count ? (SIZE){as_long(text_width(text, text + count, font.width)), font.height} : (SIZE){0};
    return TRUE;
}

BOOL WINAPI TextOutW(HDC dc, int x, int y, LPCWSTR text, int count)
{
    const struct AppGdiText *state = AppGdiText(dc);
    struct Font font;
    RECT clip;
    if (!state || count < 0 || (count && !text) || !get_font(dc, &font) || !AppGdiBounds(dc, &clip))
        return FALSE;
    if (!count || clip.left >= clip.right || clip.top >= clip.bottom ||
        y >= clip.bottom || (int64_t)y + font.height <= clip.top) return TRUE;
    LPCWSTR end = text + count;
    BOOL prepared = FALSE;
    for (int64_t pos = x; text != end && pos < clip.right; pos += font.width) {
        WCHAR c = next_glyph(&text, end);
        if (pos + font.width <= clip.left) continue;
        if (!prepared && !(prepared = AppGdiPrepare(dc))) return FALSE;
        if (state->backgroundMode == OPAQUE)
            fill(dc, &clip, pos, y, pos + font.width, (int64_t)y + font.height, state->background);
        glyph(dc, &clip, &font, pos, y, c, state->color, FALSE, FALSE);
    }
    return TRUE;
}

struct Layout {
    UINT flags;
    int cell;
    int64_t tabs, limit;
};

struct Token {
    WCHAR glyph;
    BOOL prefix;
};

/* Keep measurement, line breaking and painting on the same UTF-16 boundaries. */
static struct Token token(LPCWSTR *p, LPCWSTR end, UINT flags)
{
    WCHAR c = next_glyph(p, end);
    BOOL prefix = FALSE;
    if (c == '&' && !(flags & DT_NOPREFIX) && *p != end && **p != '\r' && **p != '\n') {
        c = next_glyph(p, end);
        prefix = c != '&';
    }
    if (c == '\r' || c == '\n' || c == '\t') {
        if (c != '\t' || !(flags & DT_EXPANDTABS)) c = ' ';
    }
    return (struct Token){c, prefix};
}

static int64_t advance(const struct Layout *layout, WCHAR c, int64_t width)
{
    return c == '\t' ? layout->tabs - width % layout->tabs : layout->cell;
}

struct Line {
    LPCWSTR end, next, suffix, suffix_end;
    int64_t width, suffix_width;
    int dots;
};

static BOOL newline(WCHAR c) { return c == '\r' || c == '\n'; }
static BOOL space(WCHAR c) { return c == ' ' || c == '\t'; }

static struct Line layout_line(const struct Layout *layout, LPCWSTR p, LPCWSTR end)
{
    LPCWSTR begin = p, word_end = NULL;
    int64_t width = 0, word_width = 0;
    BOOL in_space = TRUE;
    while (p != end) {
        LPCWSTR at = p;
        if (!(layout->flags & DT_SINGLELINE) && newline(*p)) {
            if (++p != end && newline(*p) && *p != *at) ++p;
            return (struct Line){.end = at, .next = p, .width = width};
        }
        struct Token t = token(&p, end, layout->flags);
        BOOL blank = space(t.glyph) && !t.prefix;
        if (blank && !in_space) { word_end = at; word_width = width; }
        int64_t step = advance(layout, t.glyph, width);
        if ((layout->flags & DT_WORDBREAK) && at != begin && width + step > layout->limit) {
            if (word_end) {
                p = word_end;
                while (p != end && space(*p)) ++p;
                if (p != end && newline(*p)) {
                    WCHAR first = *p++;
                    if (p != end && newline(*p) && *p != first) ++p;
                }
                return (struct Line){.end = word_end, .next = p, .width = word_width};
            }
            if (layout->flags & DT_EDITCONTROL)
                return (struct Line){.end = at, .next = at, .width = width};
        }
        in_space = blank;
        width += step;
    }
    return (struct Line){.end = end, .next = end, .width = width};
}

static void ellipsize(const struct Layout *layout, LPCWSTR text, struct Line *line)
{
    int64_t limit = max64(0, layout->limit);
    line->dots = (int)min64(3, limit / layout->cell);
    limit -= (int64_t)line->dots * layout->cell;
    if (layout->flags & DT_PATH_ELLIPSIS) {
        /* Preserve the last path component when it fits beside the ellipsis. */
        LPCWSTR suffix = NULL;
        int64_t tail = 0;
        for (LPCWSTR p = text; p != line->end; ) {
            LPCWSTR at = p;
            WCHAR c = token(&p, line->end, layout->flags).glyph;
            if (c == '\\' || c == '/') { suffix = at; tail = 0; }
            tail += advance(layout, c, tail);
        }
        if (suffix && tail <= limit) {
            limit -= tail;
            line->suffix = suffix;
            line->suffix_end = line->end;
            line->end = suffix;
            line->suffix_width = tail;
        }
    }
    int64_t used = 0;
    LPCWSTR kept = text;
    while (text != line->end) {
        WCHAR c = token(&text, line->end, layout->flags).glyph;
        int64_t step = advance(layout, c, used);
        if (used + step > limit) break;
        kept = text;
        used += step;
    }
    line->end = kept;
    line->width = used + (int64_t)line->dots * layout->cell + line->suffix_width;
}

static void paint_span(HDC dc, const RECT *clip, const struct Font *font, const struct Layout *layout,
                       const struct AppGdiText *state, LPCWSTR p, LPCWSTR end, int64_t x, int64_t y)
{
    BOOL prefix_only = (layout->flags & DT_PREFIXONLY) != 0;
    for (int64_t offset = 0; p != end && x + offset < clip->right; ) {
        struct Token t = token(&p, end, layout->flags);
        BOOL prefix = t.prefix && !(layout->flags & DT_HIDEPREFIX);
        if (t.glyph != '\t' && (!prefix_only || prefix))
            glyph(dc, clip, font, x + offset, y, t.glyph, state->color, prefix, prefix_only);
        offset += advance(layout, t.glyph, offset);
    }
}

int WINAPI DrawTextW(HDC dc, LPCWSTR text, int count, LPRECT rect, UINT flags)
{
    if (!text || !rect || count < -1) return 0;
    unsigned tabs = 8;
    if (flags & DT_TABSTOP) {
        unsigned tabstop = (flags >> 8) & 0xff;
        if (tabstop) tabs = tabstop;
        flags &= ~0xff00u;
    }
    /* The display font has no bidi shaping. Do not write through a const string. */
    if (flags & (DT_RTLREADING | DT_MODIFYSTRING)) return 0;
    if (flags & DT_SINGLELINE) flags &= ~DT_WORDBREAK;
    if (flags & DT_CALCRECT) flags |= DT_NOCLIP;
    struct Font font;
    const struct AppGdiText *state = AppGdiText(dc);
    if (!state || !get_font(dc, &font)) return 0;
    if (count == 0 && *text) return font.height;
    LPCWSTR end = text;
    if (count < 0) while (*end) ++end;
    else end += count;
    if (text == end) {
        if (flags & DT_CALCRECT) {
            rect->right = rect->left;
            rect->bottom = as_long((int64_t)rect->top + ((flags & DT_SINGLELINE) ? font.height : 0));
        }
        return font.height;
    }
    struct Layout layout = {flags, font.width, (int64_t)font.width * tabs, (int64_t)rect->right - rect->left};
    RECT clip;
    if (!AppGdiBounds(dc, &clip)) return 0;
    if (!(flags & DT_NOCLIP)) {
        clip.left = (LONG)max64(clip.left, rect->left);
        clip.top = (LONG)max64(clip.top, rect->top);
        clip.right = (LONG)min64(clip.right, rect->right);
        clip.bottom = (LONG)min64(clip.bottom, rect->bottom);
    }
    int64_t y = rect->top, widest = 0;
    if ((flags & DT_SINGLELINE) && !(flags & DT_CALCRECT)) {
        int64_t unused = (int64_t)rect->bottom - y - font.height;
        if (flags & DT_VCENTER) y += unused / 2;
        else if (flags & DT_BOTTOM) y += unused;
    }
    BOOL prepared = FALSE;
    do {
        struct Line line = layout_line(&layout, text, end);
        int64_t reserve = (flags & DT_EDITCONTROL) ? (int64_t)font.height * 2 - 1 : font.height;
        BOOL last = !(flags & DT_NOCLIP) && y + reserve >= rect->bottom;
        if (!(flags & DT_CALCRECT) &&
            ((line.width > layout.limit && (flags & (DT_PATH_ELLIPSIS | DT_WORD_ELLIPSIS | DT_END_ELLIPSIS))) ||
             (last && line.next != end && (flags & DT_END_ELLIPSIS))))
            ellipsize(&layout, text, &line);
        widest = max64(widest, line.width);
        if (!(flags & DT_CALCRECT) && y < clip.bottom && y + font.height > clip.top && clip.left < clip.right &&
            ((flags & (DT_EDITCONTROL | DT_NOCLIP)) != DT_EDITCONTROL || y + font.height <= rect->bottom)) {
            int64_t x = rect->left;
            if (flags & DT_CENTER) x += (layout.limit - line.width) / 2;
            else if (flags & DT_RIGHT) x = rect->right - line.width;
            if (!prepared && !(prepared = AppGdiPrepare(dc))) return 0;
            if (!(flags & DT_PREFIXONLY) && state->backgroundMode == OPAQUE)
                fill(dc, &clip, x, y, x + line.width, y + font.height, state->background);
            paint_span(dc, &clip, &font, &layout, state, text, line.end, x, y);
            int64_t suffix_x = x + line.width - line.suffix_width;
            if (!(flags & DT_PREFIXONLY)) {
                int64_t dot_x = suffix_x - (int64_t)line.dots * font.width;
                for (; dot_x < suffix_x; dot_x += font.width)
                    glyph(dc, &clip, &font, dot_x, y, '.', state->color, FALSE, FALSE);
            }
            if (line.suffix)
                paint_span(dc, &clip, &font, &layout, state, line.suffix, line.suffix_end, suffix_x, y);
        }
        y += font.height;
        text = last ? end : line.next;
    } while (text != end);
    if (flags & DT_CALCRECT) {
        rect->right = as_long((int64_t)rect->left + widest);
        rect->bottom = as_long(y);
    }
    return as_long(y - rect->top);
}

BOOL WINAPI MoveToEx(HDC dc, int x, int y, LPPOINT previous)
{
    struct AppGdiText *state = AppGdiText(dc);
    if (!state) return FALSE;
    if (previous) *previous = state->position;
    state->position = (POINT){x, y};
    return TRUE;
}

struct Stroke {
    COLORREF color, background;
    unsigned pattern, period;
    int64_t width;
    BOOL opaque;
};

static struct Stroke get_stroke(const LOGPEN *pen, const struct AppGdiText *state)
{
    struct Stroke stroke = {.color = pen->lopnColor, .background = state->background,
        .width = max64(1, magnitude(pen->lopnWidth.x)), .opaque = state->backgroundMode == OPAQUE};
    if (stroke.width == 1) {
        /* Cosmetic pen segment lengths from ReactOS gdi/ntgdi/pen.c. */
        switch (pen->lopnStyle) {
        case PS_DASH:       stroke.pattern = 0x3f; stroke.period = 8; break;
        case PS_DOT:        stroke.pattern = 0x01; stroke.period = 2; break;
        case PS_DASHDOT:    stroke.pattern = 0x27; stroke.period = 8; break;
        case PS_DASHDOTDOT: stroke.pattern = 0x57; stroke.period = 8; break;
        }
    }
    return stroke;
}

static void stroke_line(HDC dc, const RECT *clip, const struct Stroke *stroke,
                        int64_t x0, int64_t y0, int64_t x, int64_t y, int64_t phase)
{
    int64_t before = (stroke->width - 1) / 2, after = stroke->width - before;
    if (!stroke->period && (x == x0 || y == y0)) {
        /* The start pixel belongs to this line; the endpoint does not. */
        if (x == x0 && y != y0) fill(dc, clip, x0 - before, y > y0 ? y0 : y + 1,
                                    x0 + after, y > y0 ? y : y0 + 1, stroke->color);
        else if (y == y0 && x != x0) fill(dc, clip, x > x0 ? x0 : x + 1, y0 - before,
                                         x > x0 ? x : x0 + 1, y0 + after, stroke->color);
        return;
    }
    int64_t dx = x - x0, dy = y - y0;
    int64_t ax = magnitude(dx), ay = magnitude(dy);
    BOOL steep = ay > ax;
    int64_t a = steep ? ay : ax, b = steep ? ax : ay, first = steep ? y0 : x0;
    int64_t sign = (steep ? dy : dx) < 0 ? -1 : 1;
    int64_t lo = steep ? clip->top : clip->left, hi = steep ? clip->bottom : clip->right;
    int64_t start = max64(0, sign > 0 ? lo - first : first - hi + 1);
    int64_t stop = min64(a, sign > 0 ? hi - first : first - lo + 1);
    for (int64_t i = start; i < stop; ++i) {
        COLORREF color = stroke->color;
        if (stroke->period && !(stroke->pattern & (1u << ((phase + i) % stroke->period)))) {
            if (!stroke->opaque) continue;
            color = stroke->background;
        }
        /* Jump directly to the visible Bresenham steps, preserving phase. */
        int64_t j = (int64_t)(((uint64_t)i * (uint64_t)b + (uint64_t)a / 2) / (uint64_t)a);
        int64_t px = x0 + (dx < 0 ? -1 : 1) * (steep ? j : i);
        int64_t py = y0 + (dy < 0 ? -1 : 1) * (steep ? i : j);
        if (steep) fill(dc, clip, px - before, py, px + after, py + 1, color);
        else fill(dc, clip, px, py - before, px + 1, py + after, color);
    }
}

BOOL WINAPI LineTo(HDC dc, int x, int y)
{
    struct AppGdiText *state = AppGdiText(dc);
    LOGPEN pen;
    RECT clip;
    if (!state || !AppGdiPen(dc, &pen) || !AppGdiBounds(dc, &clip)) return FALSE;
    int64_t x0 = state->position.x, y0 = state->position.y;
    struct Stroke stroke = get_stroke(&pen, state);
    BOOL draw = pen.lopnStyle != PS_NULL && (x0 != x || y0 != y) &&
                clip.left < clip.right && clip.top < clip.bottom &&
                min64(x, x0) - stroke.width < clip.right && max64(x, x0) + stroke.width > clip.left &&
                min64(y, y0) - stroke.width < clip.bottom && max64(y, y0) + stroke.width > clip.top;
    if (draw && !AppGdiPrepare(dc)) return FALSE;
    state->position = (POINT){x, y};
    if (draw) stroke_line(dc, &clip, &stroke, x0, y0, x, y, 0);
    return TRUE;
}

BOOL WINAPI Rectangle(HDC dc, int left, int top, int right, int bottom)
{
    LOGPEN pen;
    LOGBRUSH brush;
    RECT clip;
    const struct AppGdiText *state = AppGdiText(dc);
    if (!state || !AppGdiPen(dc, &pen) || !AppGdiBrush(dc, NULL, &brush) || !AppGdiBounds(dc, &clip))
        return FALSE;
    int64_t l = min64(left, right), r = max64(left, right);
    int64_t t = min64(top, bottom), b = max64(top, bottom);
    if (l >= clip.right || r <= clip.left || t >= clip.bottom || b <= clip.top || l == r || t == b ||
        (pen.lopnStyle == PS_NULL && brush.lbStyle == BS_NULL)) return TRUE;
    if (!AppGdiPrepare(dc)) return FALSE;
    int64_t width = 0;
    if (pen.lopnStyle != PS_NULL) {
        struct Stroke stroke = get_stroke(&pen, state);
        if (stroke.period) {
            if (brush.lbStyle != BS_NULL) fill(dc, &clip, l, t, r, b, brush.lbColor);
            if (r - l == 1) stroke_line(dc, &clip, &stroke, l, t, l, b, 0);
            else if (b - t == 1) stroke_line(dc, &clip, &stroke, l, t, r, t, 0);
            else {
                --r; --b;
                int64_t w = r - l, h = b - t;
                stroke_line(dc, &clip, &stroke, l, t, r, t, 0);
                stroke_line(dc, &clip, &stroke, r, t, r, b, w);
                stroke_line(dc, &clip, &stroke, r, b, l, b, w + h);
                stroke_line(dc, &clip, &stroke, l, b, l, t, w + h + w);
            }
            return TRUE;
        }
        width = stroke.width;
        fill(dc, &clip, l, t, r, min64(b, t + width), pen.lopnColor);
        fill(dc, &clip, l, max64(t + width, b - width), r, b, pen.lopnColor);
        fill(dc, &clip, l, t + width, min64(r, l + width), b - width, pen.lopnColor);
        fill(dc, &clip, max64(l + width, r - width), t + width, r, b - width, pen.lopnColor);
    }
    if (brush.lbStyle != BS_NULL)
        fill(dc, &clip, l + width, t + width, r - width, b - width, brush.lbColor);
    return TRUE;
}

static void bevel(HDC dc, const RECT *clip, int64_t l, int64_t t, int64_t r, int64_t b,
                  COLORREF near_color, COLORREF far_color)
{
    fill(dc, clip, l, t, r, t + 1, near_color);
    fill(dc, clip, l, t + 1, l + 1, b, near_color);
    if (b - t > 1) fill(dc, clip, l + 1, b - 1, r, b, far_color);
    if (r - l > 1) fill(dc, clip, r - 1, t + 1, r, b - 1, far_color);
}

BOOL WINAPI DrawFrameControl(HDC dc, LPRECT rect, UINT type, UINT state)
{
    const UINT modifiers = DFCS_PUSHED | DFCS_INACTIVE | DFCS_FLAT | DFCS_MONO | DFCS_ADJUSTRECT;
    RECT clip;
    if (type != DFC_BUTTON || (state & ~modifiers) != DFCS_BUTTONPUSH || !rect ||
        !AppGdiBounds(dc, &clip)) return FALSE;
    int64_t l = rect->left, t = rect->top, r = rect->right, b = rect->bottom;
    if (l >= r || t >= b) return FALSE;
    if (l < clip.right && r > clip.left && t < clip.bottom && b > clip.top) {
        if (!AppGdiPrepare(dc)) return FALSE;
        COLORREF face = GetSysColor(COLOR_BTNFACE), light = GetSysColor(COLOR_BTNHIGHLIGHT);
        COLORREF shadow = GetSysColor(COLOR_BTNSHADOW), dark = GetSysColor(COLOR_3DDKSHADOW);
        BOOL pressed = (state & DFCS_PUSHED) != 0;
        if (state & (DFCS_FLAT | DFCS_MONO)) {
            COLORREF frame = (state & DFCS_MONO) ? RGB(0, 0, 0) : shadow;
            bevel(dc, &clip, l, t, r, b, frame, frame);
            fill(dc, &clip, l + 1, t + 1, r - 1, b - 1, face);
        } else {
            bevel(dc, &clip, l, t, r, b, pressed ? dark : light, pressed ? light : dark);
            if (r - l > 2 && b - t > 2) {
                COLORREF inner_light = GetSysColor(COLOR_3DLIGHT);
                bevel(dc, &clip, l + 1, t + 1, r - 1, b - 1,
                      pressed ? shadow : inner_light, pressed ? inner_light : shadow);
                fill(dc, &clip, l + 2, t + 2, r - 2, b - 2, face);
            }
        }
    }
    if (state & DFCS_ADJUSTRECT)
        *rect = (RECT){as_long(l + 2), as_long(t + 2), as_long(r - 2), as_long(b - 2)};
    return TRUE;
}

BOOL WINAPI DrawStateW(HDC dc, HBRUSH brush, DRAWSTATEPROC callback, LPARAM data,
                       WPARAM length, int x, int y, int width, int height, UINT flags)
{
    UINT operation = flags & 0xf;
    UINT supported = DSS_DISABLED | DSS_MONO | DSS_RIGHT | DSS_HIDEPREFIX | DSS_PREFIXONLY;
    /* Only text forms are projected; callbacks and image handles are not text. */
    if ((operation != DST_TEXT && operation != DST_PREFIXTEXT) || (flags & ~(0xfu | supported)) ||
        callback || !data || length > INT_MAX || width < 0 || height < 0) return FALSE;
    struct Font font;
    RECT clip;
    const struct AppGdiText *selected = AppGdiText(dc);
    if (!selected || !get_font(dc, &font) || !AppGdiBounds(dc, &clip)) return FALSE;
    LPCWSTR text = (LPCWSTR)data, end = text;
    if (length) end += length;
    else while (*end) ++end;
    if (text == end) return TRUE;

    UINT format = DT_SINGLELINE;
    if (operation == DST_TEXT) format |= DT_NOPREFIX;
    else {
        if (flags & DSS_HIDEPREFIX) format |= DT_HIDEPREFIX;
        if (flags & DSS_PREFIXONLY) format |= DT_PREFIXONLY;
    }
    struct Layout layout = {format, font.width, 0, 0};
    struct Line line = layout_line(&layout, text, end);
    int64_t r = (int64_t)x + (width ? width : line.width);
    int64_t b = (int64_t)y + (height ? height : font.height);
    int64_t origin = (flags & DSS_RIGHT) ? r - line.width : x;
    BOOL disabled = (flags & DSS_DISABLED) != 0;
    int offset = disabled ? 1 : 0;
    clip.left = (LONG)max64(clip.left, x);
    clip.top = (LONG)max64(clip.top, y);
    clip.right = (LONG)min64(clip.right, r + offset);
    clip.bottom = (LONG)min64(clip.bottom, b + offset);
    if (clip.left >= clip.right || clip.top >= clip.bottom) return TRUE;

    struct AppGdiText state = *selected;
    if (flags & DSS_MONO) {
        LOGBRUSH log;
        if (brush) {
            if (!AppGdiBrush(dc, brush, &log) || log.lbStyle != BS_SOLID) return FALSE;
            state.color = log.lbColor;
        } else state.color = RGB(0, 0, 0);
    }
    if (!AppGdiPrepare(dc)) return FALSE;
    if (disabled) {
        state.color = GetSysColor(COLOR_BTNHIGHLIGHT);
        paint_span(dc, &clip, &font, &layout, &state, text, end, origin + 1, (int64_t)y + 1);
        state.color = GetSysColor(COLOR_BTNSHADOW);
    } else if (!(flags & DSS_MONO) && !(format & DT_PREFIXONLY) && state.backgroundMode == OPAQUE) {
        fill(dc, &clip, origin, y, origin + line.width, (int64_t)y + font.height, state.background);
    }
    paint_span(dc, &clip, &font, &layout, &state, text, end, origin, y);
    return TRUE;
}
