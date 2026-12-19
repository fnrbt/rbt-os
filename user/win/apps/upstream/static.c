/* SPDX-License-Identifier: LGPL-2.1-or-later */
/* Static control
 * Copyright David W. Metcalfe, 1993
 *
 * From ReactOS 57f246028d7c0d0c4d31742f81d1becc991ff727,
 * win32ss/user/user32/controls/static.c. STATIC_PaintTextfn takes borrowed
 * text and a preconfigured DC. It uses upstream's direct DrawTextW path,
 * because the projection does not provide DST_COMPLEX or ExtTextOutW.
 */
#define WINUSERAPI
#define WINGDIAPI
#define _GDI32_
#include "controls.h"

static void STATIC_PaintTextfn(HDC hdc, RECT rc, HBRUSH hbrush, DWORD style,
                               DWORD ex_style, LPCWSTR text)
{
    UINT format;

    switch (style & SS_TYPEMASK)
    {
    case SS_LEFT:
        format = DT_LEFT | DT_EXPANDTABS | DT_WORDBREAK;
        break;

    case SS_CENTER:
        format = DT_CENTER | DT_EXPANDTABS | DT_WORDBREAK;
        break;

    case SS_RIGHT:
        format = DT_RIGHT | DT_EXPANDTABS | DT_WORDBREAK;
        break;

    case SS_SIMPLE:
        format = DT_LEFT | DT_SINGLELINE;
        break;

    case SS_LEFTNOWORDWRAP:
        format = DT_LEFT | DT_EXPANDTABS;
        break;

    default:
        return;
    }

    if (ex_style & WS_EX_RIGHT)
        format = DT_RIGHT | (format & ~(DT_LEFT | DT_CENTER));

    if (style & SS_NOPREFIX)
        format |= DT_NOPREFIX;

    COLORREF previous_color = 0;
    BOOL gray = (style & SS_TYPEMASK) != SS_SIMPLE && (style & WS_DISABLED);
    if ((style & SS_TYPEMASK) != SS_SIMPLE)
    {
        if (style & SS_CENTERIMAGE)
            format |= DT_SINGLELINE | DT_VCENTER;
        if (style & SS_EDITCONTROL)
            format |= DT_EDITCONTROL;
        if (style & SS_ENDELLIPSIS)
            format |= DT_SINGLELINE | DT_END_ELLIPSIS;
        if (style & SS_PATHELLIPSIS)
            format |= DT_SINGLELINE | DT_PATH_ELLIPSIS;
        if (style & SS_WORDELLIPSIS)
            format |= DT_SINGLELINE | DT_WORD_ELLIPSIS;

        FillRect(hdc, &rc, hbrush);
        if (gray) previous_color = SetTextColor(hdc, GetSysColor(COLOR_GRAYTEXT));
    }

    if (text[0]) DrawTextW(hdc, text, -1, &rc, format);
    if (gray) SetTextColor(hdc, previous_color);
}

static void STATIC_PaintRectfn(HDC hdc, const RECT *rc, DWORD style)
{
    /* Stock system brushes replace STATIC_InitColours + CreateSolidBrush. */
    switch (style & SS_TYPEMASK)
    {
    case SS_BLACKRECT:
        FillRect(hdc, rc, GetSysColorBrush(COLOR_3DDKSHADOW));
        break;
    case SS_GRAYRECT:
        FillRect(hdc, rc, GetSysColorBrush(COLOR_3DSHADOW));
        break;
    case SS_WHITERECT:
        FillRect(hdc, rc, GetSysColorBrush(COLOR_3DHIGHLIGHT));
        break;
    case SS_BLACKFRAME:
        FrameRect(hdc, rc, GetSysColorBrush(COLOR_3DDKSHADOW));
        break;
    case SS_GRAYFRAME:
        FrameRect(hdc, rc, GetSysColorBrush(COLOR_3DSHADOW));
        break;
    case SS_WHITEFRAME:
        FrameRect(hdc, rc, GetSysColorBrush(COLOR_3DHIGHLIGHT));
        break;
    }
}

void RosStaticPaint(HDC dc, RECT client, HBRUSH brush, DWORD style, DWORD ex_style, LPCWSTR text)
{
    switch (style & SS_TYPEMASK)
    {
    case SS_BLACKRECT:
    case SS_GRAYRECT:
    case SS_WHITERECT:
    case SS_BLACKFRAME:
    case SS_GRAYFRAME:
    case SS_WHITEFRAME:
        STATIC_PaintRectfn(dc, &client, style);
        break;
    default:
        STATIC_PaintTextfn(dc, client, brush, style, ex_style, text);
        break;
    }
}
