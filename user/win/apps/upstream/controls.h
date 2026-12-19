#ifndef FSC_USER32_UPSTREAM_CONTROLS_H
#define FSC_USER32_UPSTREAM_CONTROLS_H

#include <windows.h>

LRESULT RosButtonDialogCode(UINT type);
/* type is BS_TYPEMASK-masked. Updates the radio tab stop even when the check is unchanged. */
UINT RosButtonSetCheck(DWORD *style, UINT type, WPARAM check);

/* Painting takes an already clipped DC with the control font selected and
 * a client rectangle in that DC's coordinates. The caller owns WM_CTLCOLOR
 * dispatch and the DC. Captions are borrowed, terminated UTF-16 strings.
 * RosButtonPaintPush takes a BS_PUSHBUTTON or BS_DEFPUSHBUTTON style. */
void RosButtonPaintPush(HDC dc, RECT client, DWORD style, DWORD ex_style,
                        UINT state, LPCWSTR caption);
void RosStaticPaint(HDC dc, RECT client, HBRUSH brush, DWORD style, DWORD ex_style,
                    LPCWSTR text);

/* Offsets and lengths are UTF-16 code units. Selection direction is preserved. */
BOOL RosEditSetSel(UINT len, UINT *selection_start, UINT *selection_end, UINT start, UINT end);
/* The caller resolves the visual line; dst[0] supplies its capacity on input. */
INT RosEditGetLine(LPCWSTR src, INT line_len, LPWSTR dst);

#endif
