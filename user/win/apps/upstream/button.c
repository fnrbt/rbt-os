/* SPDX-License-Identifier: LGPL-2.1-or-later */
/* File: button.c -- Button type widgets
 * Copyright (C) 1993 Johannes Ruscheinski
 * Copyright (C) 1993 David Metcalfe
 * Copyright (C) 1994 Alexandre Julliard
 *
 * From ReactOS 57f246028d7c0d0c4d31742f81d1becc991ff727,
 * win32ss/user/user32/controls/button.c. The paint path is the text form of
 * BUTTON_CalcLabelRect and the full-repaint form of PB_Paint. The projection
 * supplies window data and clipping instead of USER32's private HWND state.
 */
#define WINUSERAPI
#define WINGDIAPI
#define _GDI32_
#include "controls.h"

#define MAX_BTN_TYPE 16
static const WORD maxCheckState[MAX_BTN_TYPE] =
{
    BST_UNCHECKED,      /* BS_PUSHBUTTON */
    BST_UNCHECKED,      /* BS_DEFPUSHBUTTON */
    BST_CHECKED,        /* BS_CHECKBOX */
    BST_CHECKED,        /* BS_AUTOCHECKBOX */
    BST_CHECKED,        /* BS_RADIOBUTTON */
    BST_INDETERMINATE,  /* BS_3STATE */
    BST_INDETERMINATE,  /* BS_AUTO3STATE */
    BST_UNCHECKED,      /* BS_GROUPBOX */
    BST_UNCHECKED,      /* BS_USERBUTTON */
    BST_CHECKED,        /* BS_AUTORADIOBUTTON */
    BST_UNCHECKED,      /* BS_PUSHBOX */
    BST_UNCHECKED       /* BS_OWNERDRAW */
};

/* ButtonWndProc_common: WM_GETDLGCODE and BM_SETCHECK. */
LRESULT RosButtonDialogCode(UINT btn_type)
{
    switch (btn_type)
    {
    case BS_USERBUTTON:
    case BS_PUSHBUTTON:      return DLGC_BUTTON | DLGC_UNDEFPUSHBUTTON;
    case BS_DEFPUSHBUTTON:   return DLGC_BUTTON | DLGC_DEFPUSHBUTTON;
    case BS_RADIOBUTTON:
    case BS_AUTORADIOBUTTON: return DLGC_BUTTON | DLGC_RADIOBUTTON;
    case BS_GROUPBOX:        return DLGC_STATIC;
    default:                 return DLGC_BUTTON;
    }
}

UINT RosButtonSetCheck(DWORD *style, UINT btn_type, WPARAM wParam)
{
    if (wParam > maxCheckState[btn_type]) wParam = maxCheckState[btn_type];
    if ((btn_type == BS_RADIOBUTTON) || (btn_type == BS_AUTORADIOBUTTON))
    {
        if (wParam) *style |= WS_TABSTOP;
        else *style &= ~WS_TABSTOP;
    }
    return (UINT)wParam;
}

static inline UINT get_button_type(LONG window_style)
{
    return (window_style & BS_TYPEMASK);
}

/* Push-button path of BUTTON_BStoDT. The caller clips the DC. */
static UINT BUTTON_BStoDT(DWORD style, DWORD ex_style)
{
   UINT dtStyle = DT_NOCLIP;

   if (!(style & BS_MULTILINE))
      dtStyle |= DT_SINGLELINE;
   else
      dtStyle |= DT_WORDBREAK;

   switch (style & BS_CENTER)
   {
      case BS_LEFT:   /* DT_LEFT is 0 */    break;
      case BS_RIGHT:  dtStyle |= DT_RIGHT;  break;
      case BS_CENTER: /* fall through */
      default:        dtStyle |= DT_CENTER; break;
   }

   if (ex_style & WS_EX_RIGHT) dtStyle = DT_RIGHT | (dtStyle & ~(DT_LEFT | DT_CENTER));

   /* DrawText ignores vertical alignment for multiline text,
    * but we use these flags to align label manually.
    */
   switch (style & BS_VCENTER)
   {
      case BS_TOP:     /* DT_TOP is 0 */      break;
      case BS_BOTTOM:  dtStyle |= DT_BOTTOM;  break;
      case BS_VCENTER: /* fall through */
      default:         dtStyle |= DT_VCENTER; break;
   }

   return dtStyle;
}

static UINT BUTTON_CalcLabelRect(HDC hdc, RECT *rc, DWORD style, DWORD ex_style, LPCWSTR text)
{
   UINT dtStyle = BUTTON_BStoDT(style, ex_style);
   RECT r = *rc;
   INT n;

   if (!text[0] || (style & (BS_ICON | BS_BITMAP)))
   {
      rc->right = r.left;
      rc->bottom = r.top;
      return (UINT)-1;
   }
   DrawTextW(hdc, text, -1, &r, (dtStyle | DT_CALCRECT) & ~(DT_VCENTER | DT_BOTTOM));

   /* Shift side-aligned labels to leave room for the focus rectangle. */
   switch (dtStyle & (DT_CENTER | DT_RIGHT))
   {
      case DT_LEFT:    r.left++; r.right++; break;
      case DT_CENTER:  n = r.right - r.left;
                       r.left = rc->left + ((rc->right - rc->left) - n) / 2;
                       r.right = r.left + n; break;
      case DT_RIGHT:   n = r.right - r.left;
                       r.right = rc->right - 1;
                       r.left = r.right - n; break;
   }

   switch (dtStyle & (DT_VCENTER | DT_BOTTOM))
   {
      case DT_TOP:     r.top++; r.bottom++; break;
      case DT_VCENTER: n = r.bottom - r.top;
                       r.top = rc->top + ((rc->bottom - 1 - rc->top) - n) / 2;
                       r.bottom = r.top + n; break;
      case DT_BOTTOM:  n = r.bottom - r.top;
                       r.bottom = rc->bottom - 1;
                       r.top = r.bottom - n; break;
   }

   *rc = r;
   return dtStyle;
}

void RosButtonPaintPush(HDC hDC, RECT rc, DWORD style, DWORD ex_style, UINT state, LPCWSTR text)
{
    RECT r;
    UINT dtFlags, uState;
    BOOL pushedState = (state & BST_PUSHED);

    /* The clipped DC does not expose DC_PEN. Draw the same one-pixel frame
     * with the system window-frame brush; DrawFrameControl paints the face. */
    if (get_button_type(style) == BS_DEFPUSHBUTTON)
    {
        FrameRect(hDC, &rc, GetSysColorBrush(COLOR_WINDOWFRAME));
        InflateRect(&rc, -1, -1);
    }

    uState = DFCS_BUTTONPUSH;
    if (style & BS_FLAT)
        uState |= DFCS_MONO;
    else if (pushedState)
    {
        if (get_button_type(style) == BS_DEFPUSHBUTTON)
            uState |= DFCS_FLAT;
        else
            uState |= DFCS_PUSHED;
    }
    DrawFrameControl(hDC, &rc, DFC_BUTTON, uState);

    r = rc;
    dtFlags = BUTTON_CalcLabelRect(hDC, &r, style, ex_style, text);
    if (dtFlags == (UINT)-1)
        return;

    if (pushedState)
    {
        ++r.left; ++r.right;
        ++r.top; ++r.bottom;
    }

    /* The text callback in BUTTON_DrawLabel is a DrawTextW call. Draw it
     * directly: the projected DrawStateW cannot run DST_COMPLEX callbacks. */
    INT oldBkMode = SetBkMode(hDC, TRANSPARENT);
    COLORREF oldTxtColor = SetTextColor(hDC, GetSysColor(style & WS_DISABLED ? COLOR_GRAYTEXT : COLOR_BTNTEXT));
    DrawTextW(hDC, text, -1, &r, dtFlags);
    SetTextColor(hDC, oldTxtColor);
    SetBkMode(hDC, oldBkMode);

    if (state & BST_FOCUS)
    {
        InflateRect(&rc, -2, -2);
        DrawFocusRect(hDC, &rc);
    }
}
