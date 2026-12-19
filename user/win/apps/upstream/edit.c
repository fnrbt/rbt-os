/* SPDX-License-Identifier: LGPL-2.1-or-later */
/* Edit control
 * Copyright David W. Metcalfe, 1994
 * Copyright William Magro, 1995, 1996
 * Copyright Frans van Dorsselaer, 1996, 1997
 *
 * From ReactOS 57f246028d7c0d0c4d31742f81d1becc991ff727,
 * win32ss/user/user32/controls/edit.c: EDIT_EM_SetSel's selection update
 * and EDIT_EM_GetLine's Unicode copy. Layout and invalidation stay with
 * the caller; these leaves don't require EDITSTATE or Uniscribe.
 */
#include <string.h>
#include "controls.h"

BOOL RosEditSetSel(UINT len, UINT *selection_start, UINT *selection_end, UINT start, UINT end)
{
    UINT old_start = *selection_start;
    UINT old_end = *selection_end;

    if (start == (UINT)-1) {
        start = *selection_end;
        end = *selection_end;
    } else {
        start = min(start, len);
        end = min(end, len);
    }
    *selection_start = start;
    *selection_end = end;
    return start != old_start || end != old_end;
}

INT RosEditGetLine(LPCWSTR src, INT line_len, LPWSTR dst)
{
    INT dst_len = *(WORD *)dst;
    if (dst_len <= line_len)
    {
        memcpy(dst, src, dst_len * sizeof(WCHAR));
        return dst_len;
    }
    else /* Append 0 if enough space */
    {
        memcpy(dst, src, line_len * sizeof(WCHAR));
        dst[line_len] = 0;
        return line_len;
    }
}
