/* Parameter capture for the win32k services that split_gui.inc admits.
 *
 * It runs directly after desktop_policy, as one step with it. It points each
 * argument that win32k follows at an executive copy, so that a callback or
 * a sibling thread cannot change it while the service blocks. Policy has judged
 * the values; this file only decides what is followed, and for how many bytes.
 * Each admitted service is listed, and one that is not listed is refused.
 *
 * Two rules differ from the NT services:
 *
 *  - A result of zero need not mean that nothing was written: it may be an empty
 *    text, an LRESULT, WM_QUIT or a success status. Outputs are therefore always
 *    published. They start as the client's own bytes, so what win32k leaves alone
 *    keeps its value. PeekMessage is the exception: see there.
 *  - win32k hands a message's lParam to the client's window procedure and hooks
 *    as a number, even when it also copies the data. A copy's address must not
 *    get there, and the original must not be followed. Such calls are refused. */

#define TAKE_OUT (CAP_IN | CAP_OUT | CAP_ALWAYS)

/* Win32k's counted strings are at most MAXUSHORT bytes, so no text result needs
 * more characters than this, its terminator included. */
#define TAKE_TEXT 32768u

typedef struct {
    CAPTURE *Cap;
    NTSTATUS Status; /* The first failure. Later steps do nothing. */
} TAKE;

static VOID take_refuse(TAKE *t)
{
    if (NT_SUCCESS(t->Status)) t->Status = STATUS_NOT_SUPPORTED;
}

/* Win32k never touches an empty array, and its address may be anything. */
static VOID take(TAKE *t, ULONG64 *slot, ULONG64 bytes, ULONG flags)
{
    if (!NT_SUCCESS(t->Status) || !bytes) return;
    if (!*slot) {
        if (!(flags & CAP_OPTIONAL)) t->Status = STATUS_ACCESS_VIOLATION;
        return;
    }
    t->Status = split_buffer(t->Cap, slot, (SIZE_T)bytes, flags);
}

static VOID take_in(TAKE *t, ULONG64 *slot, ULONG64 bytes)
{
    take(t, slot, bytes, CAP_IN);
}

static VOID take_in_z(TAKE *t, ULONG64 *slot, ULONG64 bytes)
{
    take(t, slot, bytes, CAP_IN | CAP_ZTERM);
}

static VOID take_in_opt(TAKE *t, ULONG64 *slot, ULONG64 bytes)
{
    take(t, slot, bytes, CAP_IN | CAP_OPTIONAL);
}

static VOID take_out(TAKE *t, ULONG64 *slot, ULONG64 bytes)
{
    take(t, slot, bytes, TAKE_OUT);
}

static VOID take_out_opt(TAKE *t, ULONG64 *slot, ULONG64 bytes)
{
    take(t, slot, bytes, TAKE_OUT | CAP_OPTIONAL);
}

/* ---- Strings ---- */

/* An input UNICODE_STRING. split_unicode will not do: with no length, Buffer may
 * be an atom or a resource number, which has to survive. */
static VOID take_name(TAKE *t, ULONG64 *slot)
{
    take_in(t, slot, sizeof(UNICODE_STRING));
    if (!NT_SUCCESS(t->Status)) return;
    UNICODE_STRING *name = (UNICODE_STRING *)*slot;
    if (!name->Length) return;
    take_in_z(t, (ULONG64 *)&name->Buffer, name->Length);
    name->MaximumLength = name->Length; /* What the copy holds. */
}

/* The same, for a service that copies MaximumLength bytes. */
static VOID take_capacity(TAKE *t, ULONG64 *slot)
{
    take_in(t, slot, sizeof(UNICODE_STRING));
    if (!NT_SUCCESS(t->Status)) return;
    UNICODE_STRING *name = (UNICODE_STRING *)*slot;
    take_in(t, (ULONG64 *)&name->Buffer, name->MaximumLength);
}

/* A UNICODE_STRING that the service fills. */
static VOID take_fill(TAKE *t, ULONG64 *slot)
{
    take_out(t, slot, sizeof(UNICODE_STRING));
    if (!NT_SUCCESS(t->Status)) return;
    UNICODE_STRING *name = (UNICODE_STRING *)*slot;
    take_out(t, (ULONG64 *)&name->Buffer, name->MaximumLength);
}

/* An input LARGE_STRING. Its length is in bytes, for ANSI and Unicode alike.
 * win32k's NtUserDefSetText -> RtlLargeStringToUnicodeString calls strlen/wcslen
 * on Buffer, so always NUL-terminate the executive copy without reading past
 * text->Length in guest memory. */
static VOID take_large(TAKE *t, ULONG64 *slot)
{
    take_in(t, slot, sizeof(GUI_LARGE));
    if (!NT_SUCCESS(t->Status)) return;
    GUI_LARGE *text = (GUI_LARGE *)*slot;
    if (!text->Length) {
        text->Buffer = 0;
        return;
    }
    take_in_z(t, &text->Buffer, text->Length);
}

/* A structure that begins with its own size. */
static VOID take_sized(TAKE *t, ULONG64 *slot, ULONG least, ULONG most, ULONG flags)
{
    ULONG size;
    if (!NT_SUCCESS(t->Status)) return;
    if (!capture(t->Cap->Guest, &size, *slot, sizeof(size))) {
        t->Status = STATUS_ACCESS_VIOLATION;
        return;
    }
    if (size != least && size != most) {
        t->Status = STATUS_INVALID_PARAMETER;
        return;
    }
    take(t, slot, size, flags);
    /* The service goes by the size in the copy. */
    if (NT_SUCCESS(t->Status) && *(const ULONG *)*slot != size) t->Status = STATUS_INVALID_PARAMETER;
}

/* ---- Classes and menus ---- */

static VOID take_register(TAKE *t, ULONG64 *a)
{
    /* The names in WNDCLASSEXW are not followed; a[1] and a[3] replace them. */
    take_in(t, &a[0], sizeof(GUI_WNDCLASS));
    take_name(t, &a[1]);
    take_name(t, &a[2]);
    take_in(t, &a[3], 3 * sizeof(ULONG64)); /* CLSMENUNAME; only the last is followed. */
    if (NT_SUCCESS(t->Status)) take_name(t, &((ULONG64 *)a[3])[2]);
}

static VOID take_class_long(TAKE *t, ULONG64 *a, BOOLEAN wide)
{
    if ((LONG)a[1] != -8 /* GCLP_MENUNAME */) return;
    if ((wide ? a[2] : (ULONG)a[2]) <= MAXUSHORT) return;
    /* The narrow service would cut a copy's address to 32 bits. */
    if (wide) take_name(t, &a[2]);
    else take_refuse(t);
}

static VOID take_menu_item(TAKE *t, ULONG64 *a)
{
    /* Insertion reads the full structure whatever size it claims. */
    if ((LONG)a[3]) take_in(t, &a[4], sizeof(GUI_MENUITEM));
    else take_sized(t, &a[4], FIELD_OFFSET(GUI_MENUITEM, Bitmap), sizeof(GUI_MENUITEM), CAP_IN);
    if (!NT_SUCCESS(t->Status) || !a[5]) return;

    take_in(t, &a[5], sizeof(UNICODE_STRING));
    if (!NT_SUCCESS(t->Status)) return;
    UNICODE_STRING *caption = (UNICODE_STRING *)a[5];
    if (!caption->Buffer) return;
    take_in_z(t, (ULONG64 *)&caption->Buffer, caption->Length);

    /* TypeData is text only for a string item. For a bitmap item its low word is
     * a handle, and otherwise win32k just compares it with NULL. */
    GUI_MENUITEM *item = (GUI_MENUITEM *)a[4];
    BOOLEAN type = !!(item->Mask & 0x10);                   /* MIIM_TYPE */
    if (type && (item->Type & 0x004)) return;               /* MFT_BITMAP */
    if ((item->Mask & 0x40) || (type && !(item->Type & 0x900))) /* MIIM_STRING; not OWNERDRAW or SEPARATOR */
        take(t, &item->TypeData, (ULONG64)item->Characters * sizeof(WCHAR), CAP_IN | CAP_OPTIONAL | CAP_ZTERM);
}
C_ASSERT(FIELD_OFFSET(GUI_MENUITEM, Bitmap) == 72);

/* ---- Messages ---- */

/* Would win32k follow lParam to pack this message for the client? This is its
 * g_MsgMemory table, without the cases it takes to have no data. */
static BOOLEAN take_packed(ULONG message, ULONG64 wparam, ULONG64 lparam)
{
    switch (message) {
    case 0x001: case 0x081: /* WM_CREATE, WM_NCCREATE */
    case 0x024: case 0x02b: /* WM_GETMINMAXINFO, WM_DRAWITEM */
    case 0x02c: case 0x046: /* WM_MEASUREITEM, WM_WINDOWPOSCHANGING */
    case 0x047: case 0x04a: /* WM_WINDOWPOSCHANGED, WM_COPYDATA */
    case 0x053: case 0x07c: /* WM_HELP, WM_STYLECHANGING */
    case 0x07d: case 0x083: /* WM_STYLECHANGED, WM_NCCALCSIZE */
    case 0x213: case 0x214: /* WM_NEXTMENU, WM_SIZING */
    case 0x216:             /* WM_MOVING */
        return TRUE;
    case 0x00c: case 0x01a: /* WM_SETTEXT, WM_SETTINGCHANGE */
        return !!lparam;
    case 0x00d: case 0x049: /* WM_GETTEXT, WM_COPYGLOBALDATA */
        return !!wparam;
    case 0x219:             /* WM_DEVICECHANGE */
        return lparam && (wparam & 0x8000);
    default:
        return FALSE;
    }
}

/* What IntDefWindowProc itself follows. It hands none of these on, except as
 * noted. For every other message lParam is a number to it. */
static VOID take_default_proc(TAKE *t, ULONG64 *a)
{
    switch ((ULONG)a[1]) {
    case 0x00c: /* WM_SETTEXT. Win32k frees lParam as pool afterwards. user32 uses DefSetText. */
    case 0x053: /* WM_HELP goes on to the parent's window procedure. user32 does that itself. */
        if (a[3]) take_refuse(t);
        return;
    case 0x00d: /* WM_GETTEXT */
        a[2] = min(a[2], (ULONG64)TAKE_TEXT);
        take_out(t, &a[3], a[2] * sizeof(WCHAR));
        return;
    case 0x046: /* WM_WINDOWPOSCHANGING asks the client for its limits, then uses this again. */
    case 0x047: /* WM_WINDOWPOSCHANGED */
        take_out(t, &a[3], 40);
        return;
    case 0x083: /* WM_NCCALCSIZE measures the menu bar midway. It follows only the first rectangle. */
        take_out(t, &a[3], a[2] ? 56 : 16);
        return;
    case 0x3ff: /* WM_CBT: only HCBT_MOVESIZE has a rectangle. */
        if (!a[2]) take_in_opt(t, &a[3], 16);
        return;
    }
}

static VOID take_message_call(TAKE *t, ULONG64 *a)
{
    ULONG call = (ULONG)a[5];
    switch (call) {
    case GUI_FNID_MENU: /* WM_NCCREATE alone, which does not look at lParam. */
        take_out_opt(t, &a[4], 8);
        return;
    case GUI_FNID_DEFWINDOWPROC:
        take_default_proc(t, a);
        take_out_opt(t, &a[4], 8);
        return;
    case GUI_FNID_CALLWNDPROC:
    case GUI_FNID_CALLWNDPROCRET:
    case GUI_FNID_SENDMESSAGE:
    case GUI_FNID_SENDMESSAGEFF:
    case GUI_FNID_SENDMESSAGEWTOOPTION:
    case GUI_FNID_SENDMESSAGECALLBACK:
    case GUI_FNID_SENDNOTIFYMESSAGE:
        /* Owner-draw controls (SysTabControl32, ListBoxX) send flat POD
         * DRAWITEMSTRUCT (64B) and MEASUREITEMSTRUCT (32B) via SendMessage.
         * win32k marshals them by value into the user-mode callback buffer. */
        if ((ULONG)a[1] == 0x02b) {
            take_out(t, &a[3], 64); /* WM_DRAWITEM */
        } else if ((ULONG)a[1] == 0x02c) {
            take_out(t, &a[3], 32); /* WM_MEASUREITEM */
        } else if (take_packed((ULONG)a[1], a[2], a[3])) {
            take_refuse(t);
            return;
        }
        if (call == GUI_FNID_SENDMESSAGECALLBACK) take_in(t, &a[4], 16); /* CALL_BACK_INFO */
        else if (call == GUI_FNID_SENDMESSAGEFF || call == GUI_FNID_SENDMESSAGEWTOOPTION)
            take_out_opt(t, &a[4], 16); /* DOSENDMESSAGE */
        else if (call != GUI_FNID_SENDNOTIFYMESSAGE) take_out_opt(t, &a[4], 8);
        return;
    default:
        take_refuse(t);
    }
}

/* ---- Small typed requests ---- */

/* The routines of gui_simple_call. */
static VOID take_simple_call(TAKE *t, ULONG service, ULONG64 *a)
{
    switch (service) {
    case GUI_UserCallNoParam:
        switch ((ULONG)a[0]) {
        case 0: case 1: case 3: case 5: case 9: case 13: case 27: case 28:
            return;
        }
        break;
    case GUI_UserCallOneParam:
        switch ((ULONG)a[1]) {
        case 38: take_out(t, &a[0], 8); return; /* GETCURSORPOS */
        case 42: take_out(t, &a[0], 4); return; /* GETPROCDEFLAYOUT */
        case 31: case 33: case 39: case 40: case 41: case 43: case 49: case 51:
        case 57: case 58: case 62: case 63: case 64:
            return;
        }
        break;
    case GUI_UserCallHwnd:
        if ((ULONG)a[1] == 71 || (ULONG)a[1] == 73) return;
        break;
    case GUI_UserCallHwndLock:
        switch ((ULONG)a[1]) {
        case 85: case 88: case 89: case 91: case 94:
            return;
        }
        break;
    case GUI_UserCallHwndParam:
        switch ((ULONG)a[2]) {
        case 0x1005: take_in(t, &a[1], 16); return; /* ROS_NOTIFYWINEVENT */
        case 79: case 81: /* A dialog pointer is stored, never followed. */
            return;
        }
        break;
    case GUI_UserCallHwndParamLock:
        if ((ULONG)a[2] == 101) return;
        break;
    case GUI_UserCallTwoParam:
        switch ((ULONG)a[2]) {
        case 96: case 97: case 98: case 110: case 112: case 0x1004:
            return;
        }
        break;
    }
    take_refuse(t);
}

/* What win32k writes for each query in gui_parameter, or 0. */
static ULONG take_parameter(ULONG action)
{
    switch (action) {
    case 0x03: return 12;
    case 0x1f: return 92;
    case 0x29: return 504;
    case 0x30: return 16;
    case 0x48: return 8;
    case 0x01: case 0x05: case 0x0a: case 0x0e: case 0x10: case 0x12: case 0x16: case 0x19: case 0x1b:
    case 0x23: case 0x26: case 0x38: case 0x44: case 0x46: case 0x4a: case 0x5e: case 0x5f: case 0x62:
    case 0x64: case 0x66: case 0x68: case 0x6a: case 0x6c: case 0x6e: case 0x70: case 0x72:
    case 0x103e:
        return 4;
    }
    return !(action & 1) && ((action >= 0x1000 && action <= 0x1026) ||
                             (action >= 0x2000 && action <= 0x2012)) ? 4 : 0;
}

/* ---- Child lists ---- */

/* The arguments of gui_child_list. This service returns an NTSTATUS, so unlike
 * TAKE_OUT its outputs are published only on success, with unused entries zero. */
static VOID take_child_list(TAKE *t, ULONG64 *a)
{
    CAPTURE *cap = t->Cap;
    const BOOLEAN given = !!a[5];
    a[2] = a[3] = 0; /* Policy looked at the low bits, which are all that count. */
    a[4] = (ULONG)a[4];
    if (!a[4]) a[5] = 0;
    take(t, &a[5], a[4] * sizeof(ULONG64), CAP_OUT);
    take(t, &a[6], sizeof(ULONG), CAP_OUT);
    if (!NT_SUCCESS(t->Status)) return;
    cap->ListParent = a[1];
    cap->List = (const ULONG64 *)a[5];
    cap->ListCount = (const ULONG *)a[6];
    cap->ListCapacity = (ULONG)a[4];
    cap->ListGiven = given;
}

/* The genuine service has returned. The status to finish the call with: any error
 * keeps both outputs from the client. Nothing here yields. */
static ULONG64 split_child_list(const CAPTURE *cap, ULONG64 result)
{
    if (!NT_SUCCESS((NTSTATUS)result)) return result;
    /* For a parent that is gone win32k reports success and no children. */
    if ((NTSTATUS)result != STATUS_SUCCESS || !gui_exact_window(cap->ListParent)) return (ULONG)STATUS_ACCESS_DENIED;
    const ULONG count = *cap->ListCount;
    if (count > GUI_MAX_CHILDREN) return (ULONG)STATUS_ACCESS_DENIED;
    if (!cap->ListGiven) return result; /* Only the count was asked for. */
    /* Win32k succeeds with the full count even if the list was too short, and
     * user32 then writes its terminator at that index. */
    if (count > cap->ListCapacity) return (ULONG)STATUS_BUFFER_TOO_SMALL;
    for (ULONG i = 0; i < count; ++i)
        if (!gui_exact_window(cap->List[i])) return (ULONG)STATUS_ACCESS_DENIED;
    return result;
}

/* ---- Accelerators ---- */

/* While win32k translates a key it calls the client back, and then goes on to
 * read the table's entry through a plain pointer. Its reference keeps the object
 * but not the entries, which NtUserDestroyAcceleratorTable frees at once; a second
 * destruction would even drop that reference. So neither of the two services may
 * begin on a table while the other is in progress on it, in this thread or in a
 * sibling. A call that is not sealed yet will look here again if this thread runs
 * first. Only these two services set Accelerator. */
static VOID take_accelerator(TAKE *t, ULONG64 handle, ULONG against)
{
    CAPTURE *cap = t->Cap;
    for (const CAPTURE *other = captures; other; other = other->Next)
        if (other != cap && other->Sealed && other->Process == cap->Process && other->Service == against &&
            other->Accelerator == handle) take_refuse(t);
    if (NT_SUCCESS(t->Status)) cap->Accelerator = handle;
}

/* Only the entries that win32k will write are captured, so the rest of the
 * client's array is not touched. */
static VOID take_copy_accelerators(TAKE *t, ULONG64 *a)
{
    if (!a[1]) return; /* Only the size was asked for. */
    const UCHAR *table = gui_accelerator(a[0]);
    if (!table) {
        take_refuse(t);
        return;
    }
    a[2] = gui_accelerator_room(table, a[2]);
    take_out(t, &a[1], a[2] * sizeof(GUI_ACCEL));
}

/* ---- Icons and cursors ---- */

/* What win32k will use is judged again in the private copies. Win32k frees the
 * names of a shared icon only. For any other it would leak the resource's name and
 * a reference to the module's atom, so such an icon goes without names. */
static VOID take_icon(TAKE *t, ULONG64 *a)
{
    take_in(t, &a[3], sizeof(GUI_ICON));
    if (!NT_SUCCESS(t->Status)) return;
    const GUI_ICON *icon = (const GUI_ICON *)a[3];
    if (!gui_icon_data(icon)) {
        take_refuse(t);
        return;
    }
    if (!(icon->Flags & GUI_ICON_SHARED)) {
        a[1] = a[2] = 0;
        return;
    }
    take_name(t, &a[1]);
    take_name(t, &a[2]);
    if (NT_SUCCESS(t->Status) &&
        !gui_icon_names((const UNICODE_STRING *)a[1], (const UNICODE_STRING *)a[2])) take_refuse(t);
}

/* ---- USER services ---- */

/* FALSE if the service is not one of these. */
static BOOLEAN take_user(TAKE *t, ULONG service, ULONG64 *a)
{
    ULONG size;
    switch (service) {
    /* Handles, numbers, and values that win32k stores or returns but never
     * follows: timer and hook procedures, properties, posted lParams. */
    case GUI_UserGetThreadState:
    case GUI_UserSetThreadState:
    case GUI_UserGetProcessWindowStation:
    case GUI_UserGetForegroundWindow:
    case GUI_UserGetDoubleClickTime:
    case GUI_UserGetCaretBlinkTime:
    case GUI_UserSetWindowFNID:
    case GUI_UserSetWindowLong:
    case GUI_UserSetWindowPos:
    case GUI_UserSetParent:
    case GUI_UserDestroyWindow:
    case GUI_UserShowWindow:
    case GUI_UserShowWindowAsync:
    case GUI_UserMoveWindow:
    case GUI_UserSetWindowRgn:
    case GUI_UserAlterWindowStyle:
    case GUI_UserGetAncestor:
    case GUI_UserQueryWindow:
    case GUI_UserGetCPD:
    case GUI_UserSetProp:
    case GUI_UserRemoveProp:
    case GUI_UserShowScrollBar:
    case GUI_UserEnableScrollBar:
    case GUI_UserGetSystemMenu:
    case GUI_UserGetDC:
    case GUI_UserGetDCEx:
    case GUI_UserGetWindowDC:
    case GUI_UserGetUpdateRgn:
    case GUI_UserInvalidateRgn:
    case GUI_UserExcludeUpdateRgn:
    case GUI_UserFillWindow:
    case GUI_UserGetControlBrush:
    case GUI_UserGetControlColor:
    case GUI_UserPostMessage: /* Win32k refuses to post a pointer message. */
    case GUI_UserPostThreadMessage:
    case GUI_UserWaitMessage:
    case GUI_UserValidateTimerCallback:
    case GUI_UserSetTimer:
    case GUI_UserKillTimer:
    case GUI_UserUnhookWindowsHookEx:
    case GUI_UserSetWinEventHook: /* The module name is only compared with NULL. */
    case GUI_UserUnhookWinEvent:
    case GUI_UserNotifyWinEvent:
    case GUI_UserSetFocus:
    case GUI_UserSetActiveWindow:
    case GUI_UserSetCapture:
    case GUI_UserShowCaret:
    case GUI_UserHideCaret:
    case GUI_UserCreateCaret:
    case GUI_UserGetKeyState:
    case GUI_UserMapVirtualKeyEx:
    case GUI_UserVkKeyScanEx:
    case GUI_UserSetCursor:
    case GUI_UserDestroyCursor:
    case GUI_UserDestroyMenu:
    case GUI_UserDeleteMenu:
    case GUI_UserRemoveMenu:
    case GUI_UserEnableMenuItem:
    case GUI_UserCheckMenuItem:
    case GUI_UserSetMenuDefaultItem:
    case GUI_UserSetMenu:
    case GUI_UserSetSystemMenu:
    case GUI_UserMonitorFromPoint:
    case GUI_UserMonitorFromWindow:
        return TRUE;

    /* An IME window's first extra bytes hold the address of the client's IMEUI.
     * Win32k keeps it for the window's life and shares the structure with
     * user32, so it has to stay the client's. Win32k probes it and uses it under
     * SEH each time, and follows nothing in it but window handles. */
    case GUI_UserSetWindowLongPtr:
        return TRUE;

    case GUI_UserCallNoParam:
    case GUI_UserCallOneParam:
    case GUI_UserCallTwoParam:
    case GUI_UserCallHwnd:
    case GUI_UserCallHwndLock:
    case GUI_UserCallHwndParam:
    case GUI_UserCallHwndParamLock:
        take_simple_call(t, service, a);
        return TRUE;

    /* Process and thread */
    case GUI_UserProcessConnect:
        take_out(t, &a[1], sizeof(GUI_CONNECT));
        return TRUE;
    case GUI_UserInitializeClientPfnArrays:
        take_in(t, &a[0], 184);
        take_in(t, &a[1], 184);
        take_in(t, &a[2], 88);
        return TRUE;
    case GUI_UserGetObjectInformation:
        /* Win32k probes the whole length. Every result is one counted string or less. */
        a[3] = min((ULONG)a[3], 0x10000u);
        take_out(t, &a[2], a[3]);
        take_out_opt(t, &a[4], 4);
        return TRUE;
    case GUI_UserSystemParametersInfo:
        size = take_parameter((ULONG)a[0]);
        if (size) take_out(t, &a[2], size);
        else take_refuse(t);
        return TRUE;

    /* Classes */
    case GUI_UserRegisterClassExWOW:
        take_register(t, a);
        return TRUE;
    case GUI_UserUnregisterClass: /* Win32k ignores the menu name result. */
        take_name(t, &a[0]);
        return TRUE;
    case GUI_UserGetClassInfo:
        take_name(t, &a[1]);
        take_out(t, &a[2], sizeof(GUI_WNDCLASS));
        take_out_opt(t, &a[3], 8);
        return TRUE;
    case GUI_UserGetClassName:
        take_fill(t, &a[2]);
        return TRUE;
    case GUI_UserBuildHwndList:
        take_child_list(t, a);
        return TRUE;
    case GUI_UserGetAtomName:
        take_fill(t, &a[1]);
        return TRUE;
    case GUI_UserRegisterWindowMessage:
        take_name(t, &a[0]);
        return TRUE;
    case GUI_UserSetClassLong:
        take_class_long(t, a, FALSE);
        return TRUE;
    case GUI_UserSetClassLongPtr:
        take_class_long(t, a, TRUE);
        return TRUE;

    /* Windows */
    case GUI_UserCreateWindowEx: /* A class and a version may be atoms. a[12] and a[14] are opaque. */
        if (a[1] > MAXUSHORT) take_large(t, &a[1]);
        if (a[2] > MAXUSHORT) take_large(t, &a[2]);
        take_large(t, &a[3]);
        return TRUE;
    case GUI_UserSetWindowPlacement:
        take_in(t, &a[1], 44);
        return TRUE;
    case GUI_UserGetWindowPlacement:
        take_out(t, &a[1], 44);
        return TRUE;
    case GUI_UserDefSetText:
        if (a[1]) take_large(t, &a[1]);
        return TRUE;
    case GUI_UserInternalGetWindowText:
        if (!a[1]) return TRUE;
        a[2] = min((ULONG)a[2], TAKE_TEXT);
        take_out(t, &a[1], a[2] * sizeof(WCHAR));
        return TRUE;
    case GUI_UserSBGetParms:
        take_in(t, &a[2], 16);
        take_out(t, &a[3], 28);
        return TRUE;
    case GUI_UserSetScrollInfo:
        take_in(t, &a[2], 28);
        return TRUE;
    case GUI_UserGetScrollBarInfo:
        take_out(t, &a[2], 60);
        return TRUE;
    case GUI_UserScrollWindowEx:
        take_in_opt(t, &a[3], 16);
        take_in_opt(t, &a[4], 16);
        take_out_opt(t, &a[6], 16);
        return TRUE;

    /* Painting */
    case GUI_UserBeginPaint:
        take_out(t, &a[1], 72);
        return TRUE;
    case GUI_UserEndPaint:
        take_in(t, &a[1], 72);
        return TRUE;
    case GUI_UserInvalidateRect:
    case GUI_UserValidateRect:
    case GUI_UserRedrawWindow:
        take_in_opt(t, &a[1], 16);
        return TRUE;
    case GUI_UserGetUpdateRect:
        take_out_opt(t, &a[1], 16);
        return TRUE;
    case GUI_UserDrawCaption:
        take_in(t, &a[2], 16);
        return TRUE;

    /* Messages and hooks. The lParam inside a MSG is a number: win32k gives it to
     * the client as it is, and follows it for none of these. */
    case GUI_UserMessageCall:
        take_message_call(t, a);
        return TRUE;
    case GUI_UserPeekMessage:
        /* Zero means no message and nothing written. A window procedure that ran
         * meanwhile may have a newer message in the same buffer: leave it. */
        take(t, &a[0], 48, CAP_IN | CAP_OUT);
        return TRUE;
    case GUI_UserGetMessage:
    case GUI_UserCallMsgFilter:
        take_out(t, &a[0], 48);
        return TRUE;
    case GUI_UserDispatchMessage:
    case GUI_UserTranslateMessage:
        take_in(t, &a[0], 48);
        return TRUE;
    case GUI_UserSetWindowsHookEx: /* Without a module its name is not read. */
        if (a[0]) take_capacity(t, &a[1]);
        return TRUE;
    case GUI_UserCallNextHookEx:
        /* Only WH_GETMESSAGE gets here with a next hook: policy admits no other
         * type but WH_CALLWNDPROC. Win32k passes on a copy of its own. */
        take_out(t, &a[2], 48);
        return TRUE;

    /* Keyboard and pointer */
    case GUI_UserGetGUIThreadInfo:
        take_sized(t, &a[1], 72, 72, TAKE_OUT);
        return TRUE;
    case GUI_UserGetKeyboardState:
        take_out(t, &a[0], 256);
        return TRUE;
    case GUI_UserSetKeyboardState:
        take_in(t, &a[0], 256);
        return TRUE;
    case GUI_UserToUnicodeEx:
        take_in(t, &a[2], 256);
        take_out(t, &a[3], (ULONG64)(ULONG)a[4] * sizeof(WCHAR));
        return TRUE;
    case GUI_UserGetKeyNameText:
        take_out(t, &a[1], (ULONG64)(ULONG)a[2] * sizeof(WCHAR));
        return TRUE;
    case GUI_UserGetKeyboardLayoutList: /* Win32k probes the whole length. */
        if (!a[1]) return TRUE;
        a[0] = min((ULONG)a[0], 4096u);
        take_out(t, &a[1], a[0] * 8);
        return TRUE;
    case GUI_UserTrackMouseEvent:
        take_out(t, &a[0], 24);
        return TRUE;
    case GUI_UserFindExistingCursorIcon:
        take_name(t, &a[0]);
        take_name(t, &a[1]);
        take_in(t, &a[2], 12);
        return TRUE;

    case GUI_UserSetCursorIconData:
        take_icon(t, a);
        return TRUE;
    case GUI_UserDrawIconEx: /* Win32k ignores the last two arguments. */
        a[9] = a[10] = 0;
        return TRUE;

    /* Accelerators */
    case GUI_UserCreateAcceleratorTable:
        take_in(t, &a[0], (ULONG64)(ULONG)a[1] * sizeof(GUI_ACCEL));
        return TRUE;
    case GUI_UserDestroyAcceleratorTable:
        take_accelerator(t, a[0], GUI_UserTranslateAccelerator);
        return TRUE;
    case GUI_UserCopyAcceleratorTable:
        take_copy_accelerators(t, a);
        return TRUE;
    case GUI_UserTranslateAccelerator: /* The lParam inside the MSG is a number here too. */
        take_in(t, &a[2], 48);
        take_accelerator(t, a[1], GUI_UserDestroyAcceleratorTable);
        return TRUE;

    /* Menus */
    case GUI_UserThunkedMenuItemInfo:
        take_menu_item(t, a);
        return TRUE;
    case GUI_UserThunkedMenuInfo:
        take_sized(t, &a[1], 40, 40, CAP_IN);
        return TRUE;
    case GUI_UserTrackPopupMenuEx:
        take_in_opt(t, &a[5], 20);
        return TRUE;

    /* Monitors */
    case GUI_UserEnumDisplayMonitors:
        take_in_opt(t, &a[1], 16);
        take_out_opt(t, &a[2], (ULONG64)(ULONG)a[4] * 8);
        take_out_opt(t, &a[3], (ULONG64)(ULONG)a[4] * 16);
        return TRUE;
    case GUI_UserGetMonitorInfo:
        take_sized(t, &a[1], 40, 104, TAKE_OUT);
        return TRUE;
    case GUI_UserMonitorFromRect:
        take_in(t, &a[0], 16);
        return TRUE;
    }
    return FALSE;
}

/* ---- GDI services ---- */

static VOID take_poly(TAKE *t, ULONG64 *a)
{
    ULONG64 points = 0;
    ULONG count = (ULONG)a[3];
    take_in(t, &a[2], (ULONG64)count * sizeof(ULONG));
    if (!NT_SUCCESS(t->Status)) return;
    /* Win32k adds up the copy, so size the points by the copy. */
    for (ULONG i = 0; i < count; ++i) points += ((const ULONG *)a[2])[i];
    if (points < count || points > GUI_MAX_BYTES / 8) t->Status = STATUS_INVALID_PARAMETER;
    take_in(t, &a[1], points * 8);
}

/* NtGdiGetFontData returns how many bytes it wrote, or GDI_ERROR. This output is
 * not CAP_ALWAYS: split_font_data decides what the client gets of it. */
static VOID take_font_data(TAKE *t, ULONG64 *a)
{
    a[4] = (ULONG)a[4];
    if (!a[3] || !a[4]) { /* Either one missing asks for the length alone. */
        a[3] = a[4] = 0;
        return;
    }
    take(t, &a[3], a[4], CAP_OUT);
    if (NT_SUCCESS(t->Status)) t->Cap->FontData = split_owner(t->Cap, a[3], (SIZE_T)a[4]);
}

/* The genuine service has returned. Publish just the bytes that it counted, so
 * that the rest of the client's buffer is not touched. After an error, whose top
 * bits split_finish takes for a failed status, nothing is published. */
static ULONG64 split_font_data(CAPTURE *cap, ULONG64 result)
{
    CAPTURE_BUFFER *data = cap->FontData;
    const ULONG written = (ULONG)result;
    if (written > data->Bytes) return ~0u; /* GDI_ERROR, and any impossible count. */
    if (written) data->Bytes = written;
    else data->Flags &= ~CAP_OUT; /* An empty table. */
    return written;
}

static BOOLEAN take_gdi(TAKE *t, ULONG service, ULONG64 *a)
{
    switch (service) {
    /* Handles and numbers only. */
    case GUI_GdiInit:
    case GUI_GdiFlush:
    case GUI_GdiCreateCompatibleDC:
    case GUI_GdiCreateCompatibleBitmap:
    case GUI_GdiDeleteObjectApp:
    case GUI_GdiSelectBitmap:
    case GUI_GdiSelectFont:
    case GUI_GdiSelectBrush:
    case GUI_GdiSelectPen:
    case GUI_GdiSaveDC:
    case GUI_GdiRestoreDC:
    case GUI_GdiGetDeviceCaps:
    case GUI_GdiGetDCObject:
    case GUI_GdiGetStockObject:
    case GUI_GdiGetCharSet:
    case GUI_GdiSetTextJustification:
    case GUI_GdiSetLayout:
    case GUI_GdiCreateSolidBrush:
    case GUI_GdiCreateHatchBrushInternal:
    case GUI_GdiCreatePatternBrushInternal:
    case GUI_GdiCreatePen:
    case GUI_GdiLineTo:
    case GUI_GdiRectangle:
    case GUI_GdiEllipse:
    case GUI_GdiRoundRect:
    case GUI_GdiSetPixel:
    case GUI_GdiGetPixel:
    case GUI_GdiPatBlt:
    case GUI_GdiBitBlt:
    case GUI_GdiStretchBlt:
    case GUI_GdiMaskBlt:
    case GUI_GdiAlphaBlend:
    case GUI_GdiTransparentBlt:
    case GUI_GdiFillRgn:
    case GUI_GdiFrameRgn:
    case GUI_GdiInvertRgn:
    case GUI_GdiCreateRectRgn:
    case GUI_GdiCreateEllipticRgn:
    case GUI_GdiCreateRoundRectRgn:
    case GUI_GdiSetRectRgn:
    case GUI_GdiCombineRgn:
    case GUI_GdiEqualRgn:
    case GUI_GdiOffsetRgn:
    case GUI_GdiPtInRegion:
    case GUI_GdiGetRandomRgn:
    case GUI_GdiExtSelectClipRgn:
    case GUI_GdiExcludeClipRect:
    case GUI_GdiIntersectClipRect:
    case GUI_GdiOffsetClipRgn:
        return TRUE;

    /* DC state */
    case GUI_GdiOpenDCW: /* Without a device name win32k follows no other argument. */
        if (!a[0]) return TRUE;
        take_name(t, &a[0]);
        take_out_opt(t, &a[6], 8);
        return TRUE;
    case GUI_GdiMoveTo:
    case GUI_GdiSetBrushOrg:
        take_out_opt(t, &a[3], 8);
        return TRUE;
    case GUI_GdiGetDCDword:
        take_out(t, &a[2], 4);
        return TRUE;
    case GUI_GdiGetAndSetDCDword:
        take_out(t, &a[3], 4);
        return TRUE;
    case GUI_GdiGetDCPoint:
        take_out(t, &a[2], 8);
        return TRUE;
    case GUI_GdiGetTransform:
        take_out(t, &a[2], 24);
        return TRUE;
    case GUI_GdiTransformPoints: /* In and out may be the same array. */
        take_in(t, &a[1], (ULONG64)(ULONG)a[3] * 8);
        take_out(t, &a[2], (ULONG64)(ULONG)a[3] * 8);
        return TRUE;

    /* Regions and shapes */
    case GUI_GdiGetAppClipBox:
    case GUI_GdiGetRgnBox:
        take_out(t, &a[1], 16);
        return TRUE;
    case GUI_GdiRectVisible:
    case GUI_GdiRectInRegion: /* Win32k does not write the rectangle back. */
        take_in(t, &a[1], 16);
        return TRUE;
    case GUI_GdiGetRegionData:
        take_out_opt(t, &a[2], (ULONG)a[1]);
        return TRUE;
    case GUI_GdiExtCreateRegion:
        take_in_opt(t, &a[0], 24);
        take_in(t, &a[2], (ULONG)a[1]);
        return TRUE;
    case GUI_GdiPolyPatBlt:
        take_in(t, &a[2], (ULONG64)(ULONG)a[3] * 24);
        return TRUE;
    case GUI_GdiPolyPolyDraw:
        take_poly(t, a);
        return TRUE;

    /* Bitmaps. The policy matches every size to the picture. One larger than
     * CAPTURE_LIMIT is refused for lack of resources. */
    case GUI_GdiCreateBitmap:
        if (a[4]) take_in(t, &a[4], ((ULONG64)(ULONG)a[0] * (ULONG)a[2] * (ULONG)a[3] + 15) / 16 * 2 * (ULONG)a[1]);
        return TRUE;
    case GUI_GdiSetDIBitsToDeviceInternal:
        take_in(t, &a[9], (ULONG)a[12]);
        take_in(t, &a[10], (ULONG)a[13]);
        return TRUE;
    case GUI_GdiStretchDIBitsInternal:
        take_in(t, &a[9], (ULONG)a[14]);
        take_in(t, &a[10], (ULONG)a[13]);
        return TRUE;
    case GUI_GdiCreateDIBitmapInternal:
        if ((ULONG)a[3] & 4) take_in(t, &a[4], (ULONG)a[8]); /* CBM_INIT */
        take_in_opt(t, &a[5], (ULONG)a[7]);
        return TRUE;

    /* Objects, text and metrics */
    case GUI_GdiHfontCreate:
        take_in(t, &a[0], 420);
        return TRUE;
    case GUI_GdiExtGetObjectW: /* No object is larger. */
        take_out_opt(t, &a[2], min((ULONG)a[1], 420u));
        return TRUE;
    case GUI_GdiExtTextOutW: {
        ULONG64 count = (ULONG)a[6];
        take_in_opt(t, &a[4], 16);
        take_in(t, &a[5], count * sizeof(WCHAR));
        take_in_opt(t, &a[7], count * (((ULONG)a[3] & 0x2000) ? 8 : 4)); /* ETO_PDY */
        return TRUE;
    }
    case GUI_GdiGetTextExtent:
        take_in(t, &a[1], (ULONG64)(ULONG)a[2] * sizeof(WCHAR));
        take_out(t, &a[3], 8);
        return TRUE;
    case GUI_GdiGetTextExtentExW:
        take_in(t, &a[1], (ULONG64)(ULONG)a[2] * sizeof(WCHAR));
        take_out_opt(t, &a[4], 4);
        take_out_opt(t, &a[5], (ULONG64)(ULONG)a[2] * 4);
        take_out(t, &a[6], 8);
        return TRUE;
    case GUI_GdiGetTextMetricsW:
        take_out(t, &a[1], (ULONG)a[2]);
        return TRUE;
    case GUI_GdiGetOutlineTextMetricsInternalW: /* Win32k ignores the TMDIFF. */
        a[1] = min((ULONG)a[1], 0x10000u); /* Far more than any font's. */
        take_out_opt(t, &a[2], a[1]);
        return TRUE;
    case GUI_GdiGetTextFaceW: /* Win32k writes the name's length at most. */
        take_out_opt(t, &a[2], (ULONG64)min((ULONG)a[1], TAKE_TEXT) * sizeof(WCHAR));
        return TRUE;
    case GUI_GdiGetTextCharsetInfo:
        take_out_opt(t, &a[1], 24);
        return TRUE;
    case GUI_GdiGetFontData:
        take_font_data(t, a);
        return TRUE;
    case GUI_GdiGetCharWidthW:
    case GUI_GdiGetCharABCWidthsW:
        take_in_opt(t, &a[3], (ULONG64)(ULONG)a[2] * sizeof(WCHAR));
        take_out(t, &a[5], (ULONG64)(ULONG)a[2] * (service == GUI_GdiGetCharWidthW ? 4 : 12));
        return TRUE;
    case GUI_GdiGetGlyphIndicesW:
        take_in(t, &a[1], (ULONG64)(ULONG)a[2] * sizeof(WCHAR));
        take_out(t, &a[3], (ULONG64)(ULONG)a[2] * sizeof(USHORT));
        return TRUE;
    }
    return FALSE;
}

/* Call only after desktop_policy has returned STATUS_SUCCESS for these same
 * arguments. If the thread was switched out since then, the caller has to start
 * again with both. On failure the service must not run, and the caller discards
 * the whole call. This may lower a length in a. */
static NTSTATUS split_gui_capture(CAPTURE *cap, ULONG service, ULONG64 *a, ULONG count)
{
    TAKE t = { cap, STATUS_SUCCESS };
    if (service < 0x1000 || service >= GUI_LIMIT_SERVICE) return STATUS_INVALID_SYSTEM_SERVICE;
    if (count < gui_arguments[service - 0x1000]) return STATUS_INVALID_PARAMETER;
    if (!take_user(&t, service, a) && !take_gdi(&t, service, a)) return STATUS_NOT_SUPPORTED;
    return t.Status;
}
