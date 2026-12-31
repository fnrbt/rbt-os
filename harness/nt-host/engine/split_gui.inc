/* Admission policy for win32k services requested by an isolated desktop app.
 *
 * It answers one question: may the true upstream service run on exactly these
 * arguments? It performs no service itself and never supplies a result. Win32k
 * probes against MmUserProbeAddress, which lies above the executive, so its own
 * probes do not keep a client pointer out of executive memory. Every pointer an
 * admitted service follows, nested ones included, is therefore judged here
 * against the client's own memory. What is not listed is refused.
 *
 * GDI handles need no check: win32k itself refuses an object that is neither
 * public nor owned by the current process. USER handles have no such rule. */

/* The table's order is the service number, as in win32k's own SSDT. */
#undef SVC_
#define SVC_(name, argcount) GUI_##name,
enum {
    GUI_BEFORE_FIRST = 0xfff,
#include "w32ksvc64.h"
    GUI_LIMIT_SERVICE
};
#undef SVC_
#define SVC_(name, argcount) argcount,
static const UCHAR gui_arguments[] = {
#include "w32ksvc64.h"
};
#undef SVC_
C_ASSERT(GUI_UserGetThreadState == 0x1000);
C_ASSERT(GUI_UserProcessConnect == 0x10fa);
C_ASSERT(RTL_NUMBER_OF(gui_arguments) == GUI_LIMIT_SERVICE - 0x1000);

/* Private copies of pinned win32ss/include/ntuser.h and ntgdityp.h layouts.
 * Those headers cannot be included here. */
typedef struct {
    PVOID Object, Owner; /* Owner is a thread or a process, by type. */
    UCHAR Type, Flags;
    USHORT Generation;
} GUI_ENTRY;
C_ASSERT(sizeof(GUI_ENTRY) == 24);

typedef struct {
    GUI_ENTRY *Entries, *Free;
    LONG Count, Used;
} GUI_TABLE;

typedef struct { /* The start of SERVERINFO. */
    ULONG Flags;
    ULONG64 HandleEntries;
    PVOID Procs[31], StockProcs[7];
    USHORT CallbackProcs[31];
    PVOID ClientA[23], ClientW[23], Worker[11];
    ULONG TableSize;
    USHORT ClassAtoms[23];
} GUI_SERVER;
C_ASSERT(FIELD_OFFSET(GUI_SERVER, ClientA) == 384);
C_ASSERT(FIELD_OFFSET(GUI_SERVER, ClassAtoms) == 844);

typedef struct { /* USERCONNECT */
    ULONG Version, CurrentVersion, DispatchCount;
    ULONG64 Server, Handles, Display, Delta;
    ULONG64 Messages[33][2];
} GUI_CONNECT;
C_ASSERT(sizeof(GUI_CONNECT) == 576);

typedef struct { /* The start of CLS. */
    PVOID Next;
    USHORT Atom, VersionAtom;
    ULONG Fnid;
} GUI_CLASS;
C_ASSERT(FIELD_OFFSET(GUI_CLASS, Fnid) == 12);
#define GUI_WND_HANDLE 0  /* FIELD_OFFSET(WND, head.h) */
#define GUI_WND_STYLE  52 /* FIELD_OFFSET(WND, style) */
#define GUI_WND_PARENT 88 /* FIELD_OFFSET(WND, spwndParent) */
#define GUI_WND_CLASS 152 /* FIELD_OFFSET(WND, pcls) */
#define GUI_ACCELERATOR_HANDLE 0 /* FIELD_OFFSET(ACCELERATOR_TABLE, head.h) */
#define GUI_ACCELERATOR_COUNT 32 /* FIELD_OFFSET(ACCELERATOR_TABLE, Count) */

typedef struct { /* ACCEL */
    UCHAR Virtual;
    USHORT Key, Command;
} GUI_ACCEL;
C_ASSERT(sizeof(GUI_ACCEL) == 6);

typedef struct { /* WNDCLASSEXW */
    ULONG Size, Style;
    ULONG64 Proc;
    LONG ClassExtra, WindowExtra;
    ULONG64 Instance, Icon, Cursor, Brush, MenuName, Name, SmallIcon;
} GUI_WNDCLASS;
C_ASSERT(sizeof(GUI_WNDCLASS) == 80);

typedef struct { /* LARGE_STRING */
    ULONG Length;
    ULONG MaximumLength : 31, Ansi : 1;
    ULONG64 Buffer;
} GUI_LARGE;
C_ASSERT(sizeof(GUI_LARGE) == 16);

typedef struct { /* MENUITEMINFOW */
    ULONG Size, Mask, Type, State, Id;
    ULONG64 Submenu, Checked, Unchecked, Data, TypeData;
    ULONG Characters;
    ULONG64 Bitmap;
} GUI_MENUITEM;
C_ASSERT(sizeof(GUI_MENUITEM) == 80);

#define GUI_ICON_HANDLE 0  /* FIELD_OFFSET(CURICON_OBJECT, head.h) */
#define GUI_ICON_OWNER 24  /* FIELD_OFFSET(CURICON_OBJECT, head.ppi) */
#define GUI_ICON_FLAGS 60  /* FIELD_OFFSET(CURICON_OBJECT, CURSORF_flags) */
#define GUI_ICON_MASK  72  /* FIELD_OFFSET(CURICON_OBJECT, hbmMask) */
#define GUI_MAX_ICON  256  /* Pixels a side: the most an icon file can state. */
enum { GUI_ICON_RESOURCE = 1, GUI_ICON_SHARED = 4, GUI_ICON_ANIMATED = 8 }; /* CURSORF_ */

typedef struct { /* CURSORDATA */
    ULONG64 Name, ModuleName;
    USHORT Kind, Unused;
    ULONG Flags;
    SHORT HotX, HotY;
    ULONG64 Mask, Color, Alpha;
    LONG Bounds[4];
    ULONG64 UserAlpha;
    ULONG Depth, Width, Height, Frames, Steps;
    ULONG64 FrameData, StepData, RateData;
    ULONG Rate;
} GUI_ICON;
C_ASSERT(FIELD_OFFSET(GUI_ICON, Mask) == 32);
C_ASSERT(FIELD_OFFSET(GUI_ICON, UserAlpha) == 72);
C_ASSERT(FIELD_OFFSET(GUI_ICON, FrameData) == 104);
C_ASSERT(sizeof(GUI_ICON) == 136);

typedef struct { /* BITMAP */
    LONG Type, Width, Height, Stride;
    USHORT Planes, Depth;
    ULONG64 Bits;
} GUI_BITMAP;
C_ASSERT(sizeof(GUI_BITMAP) == 32);

enum { GUI_WINDOW = 1, GUI_MENU = 2, GUI_CURSOR = 3, GUI_HOOK = 5, GUI_ACCELERATOR = 8, GUI_EVENTHOOK = 15 };
enum { GUI_ATOM = 1, GUI_CAPACITY = 2, GUI_FILL = 4 }; /* gui_string modes */
enum {
    GUI_FNID_MENU = 0x29c, GUI_FNID_DEFWINDOWPROC = 0x29e,
    GUI_FNID_BUTTON = 0x2a1, GUI_FNID_IME = 0x2a9, GUI_FNID_GHOST = 0x2aa,
    GUI_FNID_CALLWNDPROC = 0x2ab, GUI_FNID_CALLWNDPROCRET = 0x2ac,
    GUI_FNID_SENDMESSAGE = 0x2b1, GUI_FNID_SENDMESSAGEFF = 0x2b2, GUI_FNID_SENDMESSAGEWTOOPTION = 0x2b3,
    GUI_FNID_SENDNOTIFYMESSAGE = 0x2b7, GUI_FNID_SENDMESSAGECALLBACK = 0x2b8,
    GUI_FNID_DESTROY = 0x4000
};
#define GUI_CLASS_IME  15          /* ICLS_IME */
#define GUI_ATOM_MENU  0x8000      /* WC_MENU, "#32768" */
#define GUI_ATOM_DIALOG 0x8002     /* WC_DIALOG, "#32770" */
#define GUI_MAX_BYTES  0x10000000u /* Far above need; keeps 32-bit sums in win32k exact. */

static GUI_TABLE *gui_table;
static GUI_SERVER *gui_server;

/* ---- Client memory ---- */

static BOOLEAN gui_read(GUEST *guest, ULONG64 va, SIZE_T size)
{
    return admit(guest, va, size, FALSE);
}

static BOOLEAN gui_write(GUEST *guest, ULONG64 va, SIZE_T size)
{
    return admit(guest, va, size, TRUE); /* A writable page is readable too. */
}

static BOOLEAN gui_read_opt(GUEST *guest, ULONG64 va, SIZE_T size)
{
    return !va || gui_read(guest, va, size);
}

static BOOLEAN gui_write_opt(GUEST *guest, ULONG64 va, SIZE_T size)
{
    return !va || gui_write(guest, va, size);
}

/* An empty array is never touched, so its address does not matter. */
static BOOLEAN gui_array(GUEST *guest, ULONG64 va, ULONG64 count, ULONG each, BOOLEAN write)
{
    if (!count) return TRUE;
    if (count > GUI_MAX_BYTES / each) return FALSE;
    return write ? gui_write(guest, va, count * each) : gui_read(guest, va, count * each);
}

/* A UNICODE_STRING and the part of its buffer the service will touch. */
static BOOLEAN gui_string(GUEST *guest, ULONG64 va, ULONG mode)
{
    UNICODE_STRING text;
    if ((mode & GUI_FILL) && !gui_write(guest, va, sizeof(text))) return FALSE;
    if (!capture(guest, &text, va, sizeof(text))) return FALSE;
    if (mode & GUI_FILL) return gui_array(guest, (ULONG64)text.Buffer, text.MaximumLength, 1, TRUE);
    if ((text.Length & 1) || text.Length > text.MaximumLength) return FALSE;
    if (!text.Length && (mode & GUI_ATOM)) return (ULONG64)text.Buffer <= MAXUSHORT;
    return gui_array(guest, (ULONG64)text.Buffer,
                     (mode & GUI_CAPACITY) ? text.MaximumLength : text.Length, 1, FALSE);
}

static BOOLEAN gui_large(GUEST *guest, ULONG64 va, GUI_LARGE *text)
{
    /* Win32k truncates some of these lengths to 16 bits. */
    return capture(guest, text, va, sizeof(*text)) && text->Length < MAXUSHORT &&
           gui_array(guest, text->Buffer, text->Length, 1, FALSE);
}

/* A NUL-terminated wide string, admitted a page at a time up to its end. */
static BOOLEAN gui_text(GUEST *guest, ULONG64 va)
{
    if (va & 1) return FALSE;
    for (ULONG total = 0; total <= MAXUSHORT;) {
        ULONG size = PAGE_SIZE - (ULONG)(va & (PAGE_SIZE - 1));
        if (!gui_read(guest, va, size)) return FALSE;
        for (ULONG i = 0; i < size / sizeof(WCHAR); ++i) {
            if (!((const WCHAR *)va)[i]) return TRUE;
        }
        va += size;
        total += size;
    }
    return FALSE;
}

/* ---- USER handles ---- */

static PVOID gui_service(ULONG service)
{
    const KSERVICE_TABLE_DESCRIPTOR *table = &KeServiceDescriptorTableShadow[WIN32K_SERVICE_INDEX];
    ULONG index = service - 0x1000;
    return table->Base && index < table->Limit ? (PVOID)table->Base[index] : NULL;
}

/* Learn where win32k keeps its handle table from win32k itself. For the current
 * process this service only fills its buffer, which here is an executive local. */
static BOOLEAN gui_connected(VOID)
{
    typedef NTSTATUS (NTAPI *CONNECT)(HANDLE, PVOID, ULONG);
    GUI_CONNECT connect;
    if (!PsGetCurrentThreadWin32Thread() || !PsGetCurrentProcessWin32Process()) return FALSE;
    if (gui_table) return TRUE;
    CONNECT service = (CONNECT)gui_service(GUI_UserProcessConnect);
    RtlZeroMemory(&connect, sizeof(connect));
    if (!service || !NT_SUCCESS(service(NtCurrentProcess(), &connect, sizeof(connect))) ||
        !connect.Server || !connect.Handles) return FALSE;
    gui_server = (GUI_SERVER *)(connect.Server + connect.Delta);
    gui_table = (GUI_TABLE *)(connect.Handles + connect.Delta);
    return TRUE;
}

/* The same lookup as win32k's handle_to_entry, plus the type. */
static const GUI_ENTRY *gui_entry(ULONG64 handle, UCHAR type)
{
    LONG index = ((LONG)(USHORT)handle - 0x20) >> 1;
    USHORT generation = (USHORT)(handle >> 16);
    if (!gui_connected() || index < 0 || index >= gui_table->Count) return NULL;
    const GUI_ENTRY *entry = &gui_table->Entries[index];
    if (entry->Type != type || !entry->Object) return NULL;
    return !generation || generation == MAXUSHORT || generation == entry->Generation ? entry : NULL;
}

/* Windows and hooks belong to a thread; menus, cursors and accelerator tables to a process. */
static const GUI_ENTRY *gui_owned(ULONG64 handle, UCHAR type)
{
    const GUI_ENTRY *entry = gui_entry(handle, type);
    if (!entry) return NULL;
    PVOID owner = type == GUI_MENU || type == GUI_CURSOR || type == GUI_ACCELERATOR
                      ? PsGetCurrentProcessWin32Process() : PsGetCurrentThreadWin32Thread();
    return entry->Owner == owner ? entry : NULL;
}

static const GUI_CLASS *gui_class(const GUI_ENTRY *window)
{
    return *(const GUI_CLASS **)((PUCHAR)window->Object + GUI_WND_CLASS);
}

/* Win32k keeps a kernel pointer in a popup menu window's extra bytes. Only
 * win32k may drive those windows, although this thread owns them. */
static BOOLEAN gui_window(ULONG64 handle)
{
    const GUI_ENTRY *entry = gui_owned(handle, GUI_WINDOW);
    return entry && gui_class(entry) && gui_class(entry)->Fnid != GUI_FNID_MENU;
}

/* The same, but only for the window's own full handle, and returning its object.
 * Win32k also takes a handle without its generation. */
static PUCHAR gui_exact_window(ULONG64 handle)
{
    const GUI_ENTRY *entry = gui_owned(handle, GUI_WINDOW);
    if (!entry || !gui_class(entry) || gui_class(entry)->Fnid == GUI_FNID_MENU) return NULL;
    PUCHAR window = entry->Object;
    return *(const ULONG64 *)(window + GUI_WND_HANDLE) == handle ? window : NULL;
}

/* NtUserBuildHwndList for the direct children of one of this thread's windows, as
 * user32's WIN_ListChildren asks: first for the count, with no list, and then for
 * the handles. No desktop, no thread and no descendants. split_child_list judges
 * what comes back. */
#define GUI_MAX_CHILDREN 4096u
static BOOLEAN gui_child_list(GUEST *guest, const ULONG64 *a)
{
    ULONG count = (ULONG)a[4];
    if (a[0] || (UCHAR)a[2] || (ULONG)a[3] || count > GUI_MAX_CHILDREN || !gui_exact_window(a[1])) return FALSE;
    return (!count || a[5]) && gui_array(guest, a[5], count, sizeof(ULONG64), TRUE) &&
           gui_write(guest, a[6], sizeof(ULONG));
}

static BOOLEAN gui_window_opt(ULONG64 handle)
{
    return !handle || gui_window(handle);
}

static BOOLEAN gui_menu_opt(ULONG64 handle)
{
    return !handle || gui_owned(handle, GUI_MENU);
}

/* NULL and HWND_MESSAGE have no owner. */
static BOOLEAN gui_parent(ULONG64 handle)
{
    return handle == (ULONG64)-3 || gui_window_opt(handle);
}

/* A window DC, by asking win32k which window it is for. Win32k releases a DC
 * without checking whose it is. */
static BOOLEAN gui_window_dc(ULONG64 dc)
{
    typedef ULONG64 (NTAPI *CALL)(ULONG64, ULONG);
    CALL service = (CALL)gui_service(GUI_UserCallOneParam);
    return gui_connected() && service && gui_window(service(dc, 31 /* WINDOWFROMDC */));
}

/* NtGdiOpenDCW as gdi32's CreateDCW(L"DISPLAY", NULL, NULL, NULL) calls it: the
 * device is null or DISPLAY in any case, with no mode, port or spooler. The last
 * argument is gdi32's local for a user-mode driver's device. It must be writable
 * if given, but a display DC has nothing to put there, so it is left untouched.
 * The name is compared in a private copy. */
static BOOLEAN gui_display_dc(GUEST *guest, const ULONG64 *a)
{
    static const CHAR display[] = "display";
    UNICODE_STRING text;
    WCHAR name[sizeof(display) - 1];
    if (a[1] || a[2] || (ULONG)a[3] || (ULONG)a[4] != TRUE || a[5]) return FALSE;
    if (a[0]) {
        if (!capture(guest, &text, a[0], sizeof(text)) || text.Length != sizeof(name) ||
            text.MaximumLength < text.Length ||
            !capture(guest, name, (ULONG64)text.Buffer, sizeof(name))) return FALSE;
        for (ULONG i = 0; i < RTL_NUMBER_OF(name); ++i)
            if ((name[i] | 0x20) != display[i]) return FALSE;
    }
    return gui_write_opt(guest, a[6], 8);
}

/* User32 measures text on the screen's DC: GetDC(NULL), or GetDCEx(NULL, NULL,
 * DCX_WINDOW | DCX_CACHE). An isolated client gets a memory DC instead, which has
 * the display's metrics and none of its pixels. ReleaseDC of one that this thread
 * got from GetDC deletes it. Gdi32's CreateDC opens the same screen by name. That
 * stays NtGdiOpenDCW, but for an information DC: it has no surface either, and
 * bitmaps compatible with it have the display's color depth, where a memory DC's
 * take after its monochrome stock bitmap. It is the client's own, for DeleteDC.
 * Returns the service to run, with its arguments in a; policy then judges those.
 * Anything else is left alone, so every other request for the screen is still
 * refused. */
static ULONG gui_private_dc(GUEST *guest, ULONG service, ULONG64 *a)
{
    if (service == GUI_GdiOpenDCW && gui_display_dc(guest, a)) {
        a[0] = a[1] = a[2] = a[5] = a[6] = 0; /* No client pointer goes on. */
        a[3] = 2; /* DCTYPE_INFO */
        a[4] = TRUE; /* The display */
        return service;
    }
    ULONG instead = 0;
    if ((service == GUI_UserGetDC && !a[0]) ||
        (service == GUI_UserGetDCEx && !a[0] && !a[1] && (ULONG)a[2] == 3)) {
        a[0] = a[1] = a[2] = a[5] = a[6] = 0;
        a[3] = 2; /* DCTYPE_INFO: display metrics & 32-bit color depth, no surface */
        a[4] = TRUE; /* The display */
        return GUI_GdiOpenDCW;
    } else if (service == GUI_UserCallOneParam && a[0] && (ULONG)a[1] == 57 /* RELEASEDC */) {
        for (ULONG i = 0; i < RTL_NUMBER_OF(guest->PrivateDcs); ++i)
            if (guest->PrivateDcs[i] == a[0]) instead = GUI_GdiDeleteObjectApp;
    }
    if (!instead) return service;
    a[1] = a[2] = a[3] = 0; /* Each takes one argument: null, or the DC. */
    return instead;
}

/* Win32k writes through the pointer in an IME window's first extra bytes. */
static BOOLEAN gui_window_long(GUEST *guest, ULONG64 handle, LONG index, ULONG64 value, BOOLEAN wide)
{
    if (!gui_window(handle)) return FALSE;
    if (index == -8 /* GWLP_HWNDPARENT */) return wide && gui_parent(value);
    if (index < 0 || index >= 8) return TRUE;
    const GUI_CLASS *class = gui_class(gui_owned(handle, GUI_WINDOW));
    if (class->Fnid != GUI_FNID_IME && class->Atom != gui_server->ClassAtoms[GUI_CLASS_IME]) return TRUE;
    return wide && !index && gui_write_opt(guest, value, 56 /* IMEUI */);
}

static BOOLEAN gui_class_long(GUEST *guest, ULONG64 handle, LONG index, ULONG64 value)
{
    if (!gui_window(handle)) return FALSE;
    switch (index) {
    case -32: /* GCW_ATOM */
    case -18: /* GCL_CBWNDEXTRA; win32k relies on what the class registered. */
        return FALSE;
    case -8: /* GCLP_MENUNAME */
        return value <= MAXUSHORT || gui_string(guest, value, GUI_ATOM);
    default:
        return TRUE;
    }
}

/* ---- Classes and windows ---- */

/* Win32k finds its own menu and IME classes by name, then trusts their extra
 * bytes. An app must not be able to put a different class in their place. */
static BOOLEAN gui_register(GUEST *guest, const ULONG64 *a)
{
    GUI_WNDCLASS class;
    UNICODE_STRING name;
    ULONG64 menu[3]; /* CLSMENUNAME */
    WCHAR text[3] = { 0 };
    ULONG fnid = (ULONG)a[4];
    if (!gui_connected() || !capture(guest, &class, a[0], sizeof(class)) || class.Size != sizeof(class) ||
        class.ClassExtra < 0 || class.ClassExtra > MAXUSHORT ||
        class.WindowExtra < 0 || class.WindowExtra > MAXUSHORT) return FALSE;
    if (!gui_string(guest, a[1], GUI_ATOM) || !gui_string(guest, a[2], GUI_ATOM) ||
        !capture(guest, menu, a[3], sizeof(menu)) || !gui_string(guest, menu[2], GUI_ATOM) ||
        !capture(guest, &name, a[1], sizeof(name))) return FALSE;
    if (fnid && (fnid < GUI_FNID_BUTTON || fnid > GUI_FNID_GHOST)) return FALSE;

    BOOLEAN ime = FALSE;
    if (name.Length) {
        RtlCopyMemory(text, name.Buffer, min(name.Length, sizeof(text)));
        if (text[0] == L'#') return FALSE; /* Another spelling of an integer atom. */
        ime = name.Length == sizeof(text) && (text[0] | 0x20) == L'i' && (text[1] | 0x20) == L'm' &&
              (text[2] | 0x20) == L'e';
    } else {
        USHORT atom = (USHORT)(ULONG64)name.Buffer;
        if (atom < 0xc000 && atom != GUI_ATOM_DIALOG) return FALSE;
        ime = atom == gui_server->ClassAtoms[GUI_CLASS_IME];
    }
    return ime ? class.WindowExtra >= 8 : fnid != GUI_FNID_IME;
}

static BOOLEAN gui_create_window(GUEST *guest, const ULONG64 *a)
{
    GUI_LARGE text;
    ULONG style = (ULONG)a[4];
    if (a[1] <= MAXUSHORT) {
        if (!a[1] || a[1] == GUI_ATOM_MENU) return FALSE;
    } else {
        WCHAR first = 0;
        if (!gui_large(guest, a[1], &text) || !text.Length || (!text.Ansi && (text.Length & 1))) return FALSE;
        RtlCopyMemory(&first, (PVOID)text.Buffer, text.Ansi ? 1 : sizeof(first));
        if (first == L'#') return FALSE;
    }
    if (a[2] > MAXUSHORT && !gui_large(guest, a[2], &text)) return FALSE;
    if (!gui_large(guest, a[3], &text) || !gui_parent(a[9])) return FALSE;
    /* A child's menu argument is only a number. The creation parameter and the
     * activation context are handed back to the client, never followed. */
    return (style & 0xc0000000) == 0x40000000 || gui_menu_opt(a[10]);
}

/* ---- Messages ---- */

/* High messages are win32k's own and carry pool pointers. DDE crosses
 * processes. Neither is a client's to send. */
static BOOLEAN gui_message_id(ULONG message)
{
    return !(message & 0x80000000) && (message < 0x3e0 || message > 0x3e8);
}

/* What win32k packs for the receiver: its own g_MsgMemory table. */
static BOOLEAN gui_message(GUEST *guest, ULONG message, ULONG64 wparam, ULONG64 lparam)
{
    ULONG64 data[10];
    GUI_LARGE text;
    switch (message) {
    case 0x001: /* WM_CREATE */
    case 0x081: /* WM_NCCREATE: a CREATESTRUCTW whose names are counted strings */
        return gui_write(guest, lparam, 80) && capture(guest, data, lparam, 80) &&
               gui_large(guest, data[7], &text) && gui_string(guest, data[8], GUI_ATOM);
    case 0x00c: /* WM_SETTEXT */
    case 0x01a: /* WM_SETTINGCHANGE */
        return !lparam || gui_text(guest, lparam);
    case 0x00d: /* WM_GETTEXT */
        return gui_array(guest, lparam, wparam, sizeof(WCHAR), TRUE);
    case 0x049: /* WM_COPYGLOBALDATA */
        return gui_array(guest, lparam, wparam, 1, FALSE);
    case 0x04a: /* WM_COPYDATA */
        return capture(guest, data, lparam, 24) && gui_array(guest, data[2], (ULONG)data[1], 1, FALSE);
    case 0x083: /* WM_NCCALCSIZE */
        if (!wparam) return gui_write(guest, lparam, 16);
        return gui_write(guest, lparam, 56) && capture(guest, data, lparam, 56) && gui_write(guest, data[6], 40);
    case 0x07d: return gui_read(guest, lparam, 8);   /* WM_STYLECHANGED */
    case 0x07c: return gui_write(guest, lparam, 8);  /* WM_STYLECHANGING */
    case 0x214:                                      /* WM_SIZING */
    case 0x216: return gui_write(guest, lparam, 16); /* WM_MOVING */
    case 0x213: return gui_write(guest, lparam, 24); /* WM_NEXTMENU */
    case 0x02c: return gui_write(guest, lparam, 32); /* WM_MEASUREITEM */
    case 0x024:                                      /* WM_GETMINMAXINFO */
    case 0x046:                                      /* WM_WINDOWPOSCHANGING */
    case 0x047:                                      /* WM_WINDOWPOSCHANGED */
    case 0x053: return gui_write(guest, lparam, 40); /* WM_HELP */
    case 0x02b: return gui_write(guest, lparam, 64); /* WM_DRAWITEM */
    case 0x219: return !lparam || !(wparam & 0x8000); /* WM_DEVICECHANGE */
    default: return TRUE;
    }
}

/* The messages IntDefWindowProc acts on with more than scalars. */
static BOOLEAN gui_default_proc(GUEST *guest, ULONG message, ULONG64 wparam, ULONG64 lparam)
{
    switch (message) {
    case 0x00c: case 0x00d: case 0x046: case 0x047: case 0x053: case 0x083:
        return gui_message(guest, message, wparam, lparam);
    case 0x03b: /* WM_CLIENTSHUTDOWN */
        return FALSE;
    case 0x112: /* WM_SYSCOMMAND: SC_HOTKEY activates any window, SC_SCREENSAVE is global. */
        return (wparam & 0xfff0) != 0xf150 && (wparam & 0xfff0) != 0xf140;
    case 0x3ff: /* WM_CBT */
        return gui_read_opt(guest, lparam, 16);
    default:
        return TRUE;
    }
}

static BOOLEAN gui_message_call(GUEST *guest, const ULONG64 *a)
{
    ULONG message = (ULONG)a[1], call = (ULONG)a[5];
    if (!gui_message_id(message)) return FALSE;
    switch (call) {
    case GUI_FNID_MENU: {
        /* The one step win32k leaves to user32 when it opens a popup menu. */
        const GUI_ENTRY *entry = gui_owned(a[0], GUI_WINDOW);
        return message == 0x081 && entry && gui_class(entry) && gui_class(entry)->Fnid == GUI_FNID_MENU &&
               gui_write_opt(guest, a[4], 8);
    }
    case GUI_FNID_DEFWINDOWPROC:
        return gui_window(a[0]) && gui_write_opt(guest, a[4], 8) && gui_default_proc(guest, message, a[2], a[3]);
    case GUI_FNID_CALLWNDPROC: /* CallNextHookEx, for the same message */
    case GUI_FNID_CALLWNDPROCRET:
    case GUI_FNID_SENDMESSAGE:
        return gui_window(a[0]) && gui_write_opt(guest, a[4], 8) && gui_message(guest, message, a[2], a[3]);
    case GUI_FNID_SENDMESSAGEFF:
    case GUI_FNID_SENDMESSAGEWTOOPTION:
        return gui_window(a[0]) && gui_write_opt(guest, a[4], 16) && gui_message(guest, message, a[2], a[3]);
    case GUI_FNID_SENDMESSAGECALLBACK:
        return gui_window(a[0]) && gui_read(guest, a[4], 16) && gui_message(guest, message, a[2], a[3]);
    case GUI_FNID_SENDNOTIFYMESSAGE:
        return gui_window(a[0]) && gui_message(guest, message, a[2], a[3]);
    default:
        return FALSE;
    }
}

/* A MSG for this thread. Its window also has to be this thread's: that keeps
 * the structure from passing for another hook type's nested pointers. */
static BOOLEAN gui_msg(GUEST *guest, ULONG64 va, BOOLEAN write)
{
    ULONG64 msg[6];
    return capture(guest, msg, va, sizeof(msg)) && (!write || gui_write(guest, va, sizeof(msg))) &&
           gui_window_opt(msg[0]);
}

/* ---- Hooks ---- */

/* WH_GETMESSAGE and WH_CALLWNDPROC on the calling thread, nothing wider. */
static BOOLEAN gui_set_hook(GUEST *guest, const ULONG64 *a)
{
    UNICODE_STRING module;
    LONG hook = (LONG)a[3];
    if ((ULONG)a[2] != HandleToUlong(PsGetCurrentThreadId()) || (hook != 3 && hook != 4) || !a[4]) return FALSE;
    if (!a[0]) return TRUE;
    /* Win32k copies the name into a fixed array of 512 characters. */
    return gui_string(guest, a[1], GUI_CAPACITY) && capture(guest, &module, a[1], sizeof(module)) &&
           module.Length <= 260 * sizeof(WCHAR);
}

static BOOLEAN gui_set_event_hook(GUEST *guest, const ULONG64 *a)
{
    ULONG process = (ULONG)a[5], thread = (ULONG)a[6];
    BOOLEAN own = process == HandleToUlong(PsGetCurrentProcessId());
    if (thread ? thread != HandleToUlong(PsGetCurrentThreadId()) || (process && !own) : !own) return FALSE;
    return !((ULONG)a[7] & ~7u); /* Win32k only compares the module name with NULL. */
}

/* ---- Small typed requests ---- */

/* Routine numbers are enum SimpleCallRoutines, for a WIN32K_VERSION below Vista. */
static BOOLEAN gui_simple_call(GUEST *guest, ULONG service, const ULONG64 *a)
{
    switch (service) {
    case GUI_UserCallNoParam:
        switch ((ULONG)a[0]) {
        case 0: case 1:   /* CREATEMENU, CREATEMENUPOPUP */
        case 3: case 5:   /* MSQCLEARWAKEMASK, DESTROY_CARET */
        case 9: case 13:  /* GETMSESSAGEPOS, RELEASECAPTURE */
        case 27: case 28: /* INIT_MESSAGE_PUMP, UNINIT_MESSAGE_PUMP */
            return TRUE;
        }
        return FALSE;
    case GUI_UserCallOneParam:
        switch ((ULONG)a[1]) {
        case 31:          /* WINDOWFROMDC */
        case 39: case 40: /* GETINPUTEVENT, GETKEYBOARDLAYOUT */
        case 41: case 43: /* GETKEYBOARDTYPE, GETQUEUESTATUS */
        case 49: case 51: /* MESSAGEBEEP, POSTQUITMESSAGE */
        case 58: case 62: /* REPLYMESSAGE, SETMESSAGEEXTRAINFO */
        case 63: case 64: /* SETPROCDEFLAYOUT, SHOWCURSOR */
            return TRUE;
        case 33: return !a[0];                     /* CREATEEMPTYCUROBJECT, not animated */
        case 38: return gui_write(guest, a[0], 8); /* GETCURSORPOS */
        case 42: return gui_write(guest, a[0], 4); /* GETPROCDEFLAYOUT */
        case 57: return gui_window_dc(a[0]);       /* RELEASEDC */
        }
        return FALSE;
    case GUI_UserCallHwnd:
        return ((ULONG)a[1] == 71 || (ULONG)a[1] == 73) && gui_window(a[0]); /* GETWNDCONTEXTHLPID, SETMSGBOX */
    case GUI_UserCallHwndLock:
        switch ((ULONG)a[1]) {
        case 85: case 88: /* DRAWMENUBAR, REDRAWFRAME */
        case 89: case 91: /* REDRAWFRAMEANDHOOK, SETFOREGROUNDWINDOW */
        case 94:          /* UPDATEWINDOW */
            return gui_window(a[0]);
        }
        return FALSE;
    case GUI_UserCallHwndParam:
        switch ((ULONG)a[2]) {
        case 79: case 81: /* SETDIALOGPOINTER (stored only), SETWNDCONTEXTHLPID */
            return gui_window(a[0]);
        case 0x1005:      /* ROS_NOTIFYWINEVENT */
            return gui_window(a[0]) && gui_read(guest, a[1], 16);
        }
        return FALSE;
    case GUI_UserCallHwndParamLock:
        return (ULONG)a[2] == 101 && gui_window(a[0]); /* VALIDATERGN */
    case GUI_UserCallTwoParam:
        switch ((ULONG)a[2]) {
        case 96: case 97:     /* ENABLEWINDOW, REDRAWTITLE */
        case 98: case 0x1004: /* SHOWOWNEDPOPUPS, ROS_UPDATEUISTATE */
            return gui_window(a[0]);
        case 110: case 112:   /* SETCARETPOS; UNHOOKWINDOWSHOOK, this thread's own */
            return TRUE;
        }
        return FALSE;
    }
    return FALSE;
}

/* Queries only, each with the size win32k writes. */
static BOOLEAN gui_parameter(GUEST *guest, const ULONG64 *a)
{
    ULONG action = (ULONG)a[0];
    switch (action) {
    case 0x03: return gui_write(guest, a[2], 12);  /* GETMOUSE */
    case 0x1f: return gui_write(guest, a[2], 92);  /* GETICONTITLELOGFONT */
    case 0x29: return gui_write(guest, a[2], 504); /* GETNONCLIENTMETRICS, the longer form */
    case 0x30: return gui_write(guest, a[2], 16);  /* GETWORKAREA */
    case 0x48: return gui_write(guest, a[2], 8);   /* GETANIMATION */
    case 0x01: case 0x05: case 0x0a: case 0x0e: case 0x10: case 0x12: case 0x16: case 0x19: case 0x1b:
    case 0x23: case 0x26: case 0x38: case 0x44: case 0x46: case 0x4a: case 0x5e: case 0x5f: case 0x62:
    case 0x64: case 0x66: case 0x68: case 0x6a: case 0x6c: case 0x6e: case 0x70: case 0x72:
        return gui_write(guest, a[2], 4);
    }
    /* Here every even action is a query for one integer; the odd ones set it. */
    if (!(action & 1) && ((action >= 0x1000 && action <= 0x1026) || action == 0x103e ||
                          (action >= 0x2000 && action <= 0x2012))) return gui_write(guest, a[2], 4);
    return FALSE;
}

static BOOLEAN gui_menu_item(GUEST *guest, const ULONG64 *a)
{
    GUI_MENUITEM item;
    UNICODE_STRING caption;
    ULONG size;
    RtlZeroMemory(&item, sizeof(item));
    if (!gui_owned(a[0], GUI_MENU) || !capture(guest, &size, a[4], sizeof(size)) ||
        (size != 72 && size != 80)) return FALSE;
    /* Insertion reads the full structure whatever size it claims. */
    if (!capture(guest, &item, a[4], (LONG)a[3] ? sizeof(item) : size)) return FALSE;
    if ((item.Mask & 0x04) && !gui_menu_opt(item.Submenu)) return FALSE; /* MIIM_SUBMENU */
    if (!a[5]) return TRUE;
    if (!capture(guest, &caption, a[5], sizeof(caption))) return FALSE;
    if (!caption.Buffer) return TRUE;
    if (!gui_string(guest, a[5], 0)) return FALSE;
    return !(item.Mask & 0x50) || !item.TypeData || /* MIIM_STRING, MIIM_TYPE */
           gui_array(guest, item.TypeData, item.Characters, sizeof(WCHAR), FALSE);
}

static BOOLEAN gui_monitor_info(GUEST *guest, ULONG64 va)
{
    ULONG size;
    return capture(guest, &size, va, sizeof(size)) && (size == 40 || size == 104) && gui_write(guest, va, size);
}

static BOOLEAN gui_track_mouse(GUEST *guest, ULONG64 va)
{
    ULONG64 track[3]; /* cbSize and dwFlags, hwndTrack, dwHoverTime */
    if (!gui_write(guest, va, sizeof(track)) || !capture(guest, track, va, sizeof(track))) return FALSE;
    return ((track[0] >> 32) & 0x40000000) || gui_window(track[1]); /* TME_QUERY */
}

/* Win32k sends a WM_CTLCOLOR message to the parent, or to the control itself if
 * the parent is NULL. The recipient has to be this thread's window too. */
static BOOLEAN gui_control_color(ULONG64 parent, ULONG64 control, ULONG64 dc, ULONG message)
{
    return message >= 0x132 && message <= 0x138 && /* WM_CTLCOLORMSGBOX to WM_CTLCOLORSTATIC */
           dc && gui_window_dc(dc) && gui_exact_window(control) && (!parent || gui_exact_window(parent));
}

/* Here win32k picks the recipient: a child's parent, but a popup's owner. Only a
 * true child is admitted. Win32k names the parent, so that a foreign one is never
 * followed; the name must be that of the very object the control points to. */
static BOOLEAN gui_control_brush(ULONG64 control, ULONG64 dc, ULONG message)
{
    typedef ULONG64 (NTAPI *CALL)(ULONG64, ULONG);
    CALL service = (CALL)gui_service(GUI_UserGetAncestor);
    if (!service || !gui_control_color(0, control, dc, message)) return FALSE;
    ULONG64 parent = service(control, 1 /* GA_PARENT */);
    PUCHAR window = gui_exact_window(control), recipient = parent ? gui_exact_window(parent) : NULL;
    return window && recipient &&
           (*(const ULONG *)(window + GUI_WND_STYLE) & 0xc0000000) == 0x40000000 && /* WS_POPUP, WS_CHILD */
           *(const PUCHAR *)(window + GUI_WND_PARENT) == recipient;
}

/* ---- Accelerators ---- */

/* This process's accelerator table, by its own full handle only. */
static PUCHAR gui_accelerator(ULONG64 handle)
{
    const GUI_ENTRY *entry = gui_owned(handle, GUI_ACCELERATOR);
    if (!entry) return NULL;
    PUCHAR table = entry->Object;
    return *(const ULONG64 *)(table + GUI_ACCELERATOR_HANDLE) == handle ? table : NULL;
}

/* How many entries NtUserCopyAcceleratorTable will write. A table never changes
 * its size, and a handle that is issued anew has another generation. */
static ULONG gui_accelerator_room(const UCHAR *table, ULONG64 count)
{
    return min((ULONG)count, *(const ULONG *)(table + GUI_ACCELERATOR_COUNT));
}

/* The count is an int to user32's callers. Without a buffer it is not looked at:
 * the call asks for the table's size. */
static BOOLEAN gui_copy_accelerators(GUEST *guest, const ULONG64 *a)
{
    const UCHAR *table = gui_accelerator(a[0]);
    if (!table) return FALSE;
    return !a[1] || ((LONG)a[2] >= 0 &&
                     gui_array(guest, a[1], gui_accelerator_room(table, a[2]), sizeof(GUI_ACCEL), TRUE));
}

/* ---- Icons and cursors ---- */

/* This process's icon or cursor, by its own full handle only. */
static PUCHAR gui_icon(ULONG64 handle)
{
    const GUI_ENTRY *entry = gui_owned(handle, GUI_CURSOR);
    if (!entry) return NULL;
    PUCHAR icon = entry->Object;
    return *(const ULONG64 *)(icon + GUI_ICON_HANDLE) == handle &&
           *(const PVOID *)(icon + GUI_ICON_OWNER) == PsGetCurrentProcessWin32Process() ? icon : NULL;
}

/* A bitmap of exactly this size, going by win32k's own surface. A depth of 0
 * means any. Win32k refuses a foreign object here. It also has to be a plain
 * bitmap: a DIB section's bits are the client's memory. */
static BOOLEAN gui_icon_bitmap(ULONG64 handle, ULONG width, ULONG height, ULONG depth)
{
    typedef LONG (NTAPI *CALL)(ULONG64, LONG, PVOID);
    CALL service = (CALL)gui_service(GUI_GdiExtGetObjectW);
    GUI_BITMAP bitmap;
    if (!service || (handle & 0xff0000) != 0x50000) return FALSE; /* A bitmap, and not a stock one. */
    RtlZeroMemory(&bitmap, sizeof(bitmap));
    return service(handle, sizeof(bitmap), &bitmap) == sizeof(bitmap) && !bitmap.Bits &&
           bitmap.Width == (LONG)width && bitmap.Height == (LONG)height && (!depth || bitmap.Depth == depth);
}

/* A private copy of the CURSORDATA of one still image. When win32k draws it, it
 * reads Width by Height pixels of each bitmap without looking at their real size,
 * so that has to be the same. Without a color bitmap the mask holds both halves.
 *
 * Win32k then makes the bitmaps public, which it does only for bitmaps that its
 * own handle table says are this process's: another icon's are public already. If
 * it refuses one, it gives back those before it. */
static BOOLEAN gui_icon_data(const GUI_ICON *icon)
{
    if ((icon->Kind != 1 && icon->Kind != 3) || /* RT_CURSOR, RT_ICON */
        (icon->Flags & ~(ULONG)(GUI_ICON_RESOURCE | GUI_ICON_SHARED))) return FALSE;
    if (icon->Name || icon->ModuleName || icon->UserAlpha || icon->Frames || icon->Steps ||
        icon->FrameData || icon->StepData || icon->RateData || icon->Rate) return FALSE;
    if (!icon->Width || icon->Width > GUI_MAX_ICON || !icon->Height || icon->Height > GUI_MAX_ICON ||
        !icon->Depth || icon->Depth > 32) return FALSE;
    if (icon->HotX < 0 || (ULONG)icon->HotX > icon->Width || icon->HotY < 0 || (ULONG)icon->HotY > icon->Height)
        return FALSE;
    return gui_icon_bitmap(icon->Mask, icon->Width, icon->Color ? icon->Height : 2 * icon->Height, 1) &&
           (!icon->Color || gui_icon_bitmap(icon->Color, icon->Width, icon->Height, 0)) &&
           (!icon->Alpha || gui_icon_bitmap(icon->Alpha, icon->Width, icon->Height, 32));
}

/* The names of a shared icon, whose text can be read. The module's becomes a
 * global atom: # would spell an integer one. */
static BOOLEAN gui_icon_names(const UNICODE_STRING *module, const UNICODE_STRING *resource)
{
    const ULONG most = RTL_MAXIMUM_ATOM_LENGTH * sizeof(WCHAR);
    return module->Length && module->Length <= most && module->Buffer[0] != L'#' && resource->Buffer &&
           resource->Length <= most;
}

/* A shared icon goes into this process's own cache, never the global one. */
static BOOLEAN gui_set_icon(GUEST *guest, const ULONG64 *a)
{
    GUI_ICON icon;
    UNICODE_STRING module, resource;
    const UCHAR *object = gui_icon(a[0]);
    if (!object || *(const ULONG64 *)(object + GUI_ICON_MASK) || /* It is set only once. */
        (*(const ULONG *)(object + GUI_ICON_FLAGS) & GUI_ICON_ANIMATED) ||
        !capture(guest, &icon, a[3], sizeof(icon)) || !gui_icon_data(&icon)) return FALSE;
    if (!(icon.Flags & GUI_ICON_SHARED)) return TRUE; /* Capture leaves the names out. */
    return gui_string(guest, a[1], 0) && gui_string(guest, a[2], GUI_ATOM) &&
           capture(guest, &module, a[1], sizeof(module)) && capture(guest, &resource, a[2], sizeof(resource)) &&
           gui_icon_names(&module, &resource);
}

/* A memory DC, or one for this thread's own window. */
static BOOLEAN gui_icon_dc(ULONG64 dc)
{
    typedef LONG (NTAPI *CALL)(ULONG64, ULONG, PULONG);
    CALL service = (CALL)gui_service(GUI_GdiGetDCDword);
    ULONG kind = 0;
    if (!dc) return FALSE;
    if (gui_window_dc(dc)) return TRUE;
    return service && service(dc, 7 /* GdiGetIsMemDc */, &kind) && kind == 1; /* DCTYPE_MEMORY */
}

/* The bounds keep win32k's sums exact. Its brush lock refuses a foreign brush. */
static BOOLEAN gui_draw_icon(const ULONG64 *a)
{
    const LONG x = (LONG)a[1], y = (LONG)a[2], width = (LONG)a[4], height = (LONG)a[5];
    const ULONG flags = (ULONG)a[8];
    return x >= -0x100000 && x <= 0x100000 && y >= -0x100000 && y <= 0x100000 &&
           width >= 0 && width <= 4096 && height >= 0 && height <= 4096 &&
           (flags & 3) && !(flags & ~0x1fu) && /* DI_MASK, DI_IMAGE; up to DI_NOMIRROR */
           !(ULONG)a[9] && !a[10] && /* No metafile */
           gui_icon(a[3]) && gui_icon_dc(a[0]);
}

/* ---- USER services ---- */

static BOOLEAN gui_user(GUEST *guest, ULONG service, const ULONG64 *a)
{
    switch (service) {
    /* Process and thread */
    case GUI_UserProcessConnect:
        return (HANDLE)a[0] == NtCurrentProcess() && (ULONG)a[2] == sizeof(GUI_CONNECT) &&
               gui_write(guest, a[1], sizeof(GUI_CONNECT));
    case GUI_UserInitializeClientPfnArrays:
        /* The first caller sets these for every process. That is not an isolated
         * app's place; once they are set, win32k ignores the arguments. */
        return gui_connected() && gui_server->ClientA[0] && gui_read(guest, a[0], 184) &&
               gui_read(guest, a[1], 184) && gui_read(guest, a[2], 88);
    case GUI_UserGetThreadState:
    case GUI_UserGetProcessWindowStation:
    case GUI_UserGetForegroundWindow:
    case GUI_UserGetDoubleClickTime:
    case GUI_UserGetCaretBlinkTime:
        return TRUE;
    case GUI_UserSetThreadState: /* User32's dialogs set or clear QF_DIALOGACTIVE, and no other flag. */
        return (!(ULONG)a[0] || (ULONG)a[0] == 0x4000) && (ULONG)a[1] == 0x4000;
    case GUI_UserGetObjectInformation:
        return gui_array(guest, a[2], (ULONG)a[3], 1, TRUE) && gui_write_opt(guest, a[4], 4);
    case GUI_UserSystemParametersInfo:
        return gui_parameter(guest, a);
    case GUI_UserCallNoParam:
    case GUI_UserCallOneParam:
    case GUI_UserCallTwoParam:
    case GUI_UserCallHwnd:
    case GUI_UserCallHwndLock:
    case GUI_UserCallHwndParam:
    case GUI_UserCallHwndParamLock:
        return gui_simple_call(guest, service, a);

    /* Classes */
    case GUI_UserRegisterClassExWOW:
        return gui_register(guest, a);
    case GUI_UserUnregisterClass:
        return gui_string(guest, a[0], GUI_ATOM);
    case GUI_UserGetClassInfo:
        return gui_string(guest, a[1], GUI_ATOM) && gui_write(guest, a[2], sizeof(GUI_WNDCLASS)) &&
               gui_write_opt(guest, a[3], 8);
    case GUI_UserGetClassName:
        return gui_window(a[0]) && gui_string(guest, a[2], GUI_FILL);
    case GUI_UserBuildHwndList:
        return gui_child_list(guest, a);
    case GUI_UserGetAtomName:
        return gui_string(guest, a[1], GUI_FILL);
    case GUI_UserRegisterWindowMessage:
        return gui_string(guest, a[0], 0);
    case GUI_UserSetClassLong:
        return gui_class_long(guest, a[0], (LONG)a[1], (ULONG)a[2]);
    case GUI_UserSetClassLongPtr:
        return gui_class_long(guest, a[0], (LONG)a[1], a[2]);

    /* Windows */
    case GUI_UserCreateWindowEx:
        return gui_create_window(guest, a);
    case GUI_UserSetWindowFNID: {
        USHORT fnid = (USHORT)a[1];
        return gui_window(a[0]) &&
               (fnid == GUI_FNID_DESTROY || (fnid >= GUI_FNID_BUTTON && fnid <= GUI_FNID_GHOST));
    }
    case GUI_UserSetWindowLong:
        return gui_window_long(guest, a[0], (LONG)a[1], (ULONG)a[2], FALSE);
    case GUI_UserSetWindowLongPtr:
        return gui_window_long(guest, a[0], (LONG)a[1], a[2], TRUE);
    case GUI_UserSetWindowPos: {
        LONG64 after = (LONG64)a[1];
        return gui_window(a[0]) && ((after >= -2 && after <= 1) || gui_window(a[1]));
    }
    case GUI_UserSetParent:
        return gui_window(a[0]) && gui_parent(a[1]);
    case GUI_UserSetWindowPlacement:
        return gui_window(a[0]) && gui_read(guest, a[1], 44);
    case GUI_UserGetWindowPlacement:
        return gui_window(a[0]) && gui_write(guest, a[1], 44);
    case GUI_UserDefSetText: {
        GUI_LARGE text;
        return gui_window(a[0]) && (!a[1] || gui_large(guest, a[1], &text));
    }
    case GUI_UserInternalGetWindowText:
        return gui_window(a[0]) && (LONG)a[2] >= 0 &&
               (!a[1] || gui_array(guest, a[1], (ULONG)a[2], sizeof(WCHAR), TRUE));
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
        return gui_window(a[0]);
    case GUI_UserSBGetParms:
        return gui_window(a[0]) && gui_read(guest, a[2], 16) && gui_write(guest, a[3], 28);
    case GUI_UserSetScrollInfo:
        return gui_window(a[0]) && gui_read(guest, a[2], 28);
    case GUI_UserGetScrollBarInfo:
        return gui_window(a[0]) && gui_write(guest, a[2], 60);
    case GUI_UserScrollWindowEx:
        return gui_window(a[0]) && gui_read_opt(guest, a[3], 16) && gui_read_opt(guest, a[4], 16) &&
               gui_write_opt(guest, a[6], 16);

    /* Painting. A NULL window would mean the whole screen, so it is refused. */
    case GUI_UserGetDC:
    case GUI_UserGetWindowDC:
    case GUI_UserGetUpdateRgn:
    case GUI_UserInvalidateRgn:
        return gui_window(a[0]);
    case GUI_UserGetDCEx: /* Not DCX_LOCKWINDOWUPDATE, nor win32k's internal flags. */
        return gui_window(a[0]) && !((ULONG)a[2] & ~0x103ffu);
    case GUI_UserBeginPaint:
        return gui_window(a[0]) && gui_write(guest, a[1], 72);
    case GUI_UserEndPaint: {
        ULONG64 paint[9]; /* PAINTSTRUCT; the DC comes first. */
        return gui_window(a[0]) && capture(guest, paint, a[1], sizeof(paint)) && gui_window_dc(paint[0]);
    }
    case GUI_UserInvalidateRect:
    case GUI_UserValidateRect:
    case GUI_UserRedrawWindow:
        return gui_window(a[0]) && gui_read_opt(guest, a[1], 16);
    case GUI_UserGetUpdateRect:
        return gui_window(a[0]) && gui_write_opt(guest, a[1], 16);
    case GUI_UserExcludeUpdateRgn:
        return gui_window(a[1]);
    case GUI_UserFillWindow:
        return gui_window_opt(a[0]) && gui_window(a[1]);
    case GUI_UserGetControlBrush:
        return gui_control_brush(a[0], a[1], (ULONG)a[2]);
    case GUI_UserGetControlColor:
        return gui_control_color(a[0], a[1], a[2], (ULONG)a[3]);
    case GUI_UserDrawCaption:
        return gui_window(a[0]) && gui_read(guest, a[2], 16);

    /* Messages and timers */
    case GUI_UserMessageCall:
        return gui_message_call(guest, a);
    case GUI_UserGetMessage:
    case GUI_UserPeekMessage:
        return gui_write(guest, a[0], 48) && (a[1] == (ULONG64)-1 || gui_window_opt(a[1]));
    case GUI_UserDispatchMessage:
    case GUI_UserTranslateMessage:
        return gui_msg(guest, a[0], FALSE);
    case GUI_UserCallMsgFilter:
        return gui_msg(guest, a[0], TRUE);
    case GUI_UserPostMessage: /* Win32k itself refuses to post a pointer message. */
        return gui_window_opt(a[0]) && gui_message_id((ULONG)a[1]);
    case GUI_UserPostThreadMessage:
        return (ULONG)a[0] == HandleToUlong(PsGetCurrentThreadId()) && gui_message_id((ULONG)a[1]);
    case GUI_UserWaitMessage:
    case GUI_UserValidateTimerCallback:
        return TRUE;
    case GUI_UserSetTimer:
    case GUI_UserKillTimer:
        return gui_window_opt(a[0]);

    /* Hooks and events */
    case GUI_UserSetWindowsHookEx:
        return gui_set_hook(guest, a);
    case GUI_UserUnhookWindowsHookEx:
        return !!gui_owned(a[0], GUI_HOOK);
    case GUI_UserCallNextHookEx: /* WH_CALLWNDPROC continues through MessageCall. */
        return gui_msg(guest, a[2], TRUE);
    case GUI_UserSetWinEventHook:
        return gui_set_event_hook(guest, a);
    case GUI_UserUnhookWinEvent:
        return !!gui_owned(a[0], GUI_EVENTHOOK);
    case GUI_UserNotifyWinEvent:
        return gui_window(a[1]);

    /* Keyboard, focus and pointer */
    case GUI_UserSetFocus:
    case GUI_UserSetActiveWindow:
    case GUI_UserSetCapture:
    case GUI_UserShowCaret:
    case GUI_UserHideCaret:
        return gui_window_opt(a[0]);
    case GUI_UserCreateCaret:
        return gui_window(a[0]);
    case GUI_UserGetGUIThreadInfo: {
        ULONG size;
        return (ULONG)a[0] == HandleToUlong(PsGetCurrentThreadId()) &&
               capture(guest, &size, a[1], sizeof(size)) && size == 72 && gui_write(guest, a[1], size);
    }
    case GUI_UserGetKeyState:
    case GUI_UserMapVirtualKeyEx:
    case GUI_UserVkKeyScanEx:
        return TRUE;
    case GUI_UserGetKeyboardState:
        return gui_write(guest, a[0], 256);
    case GUI_UserSetKeyboardState:
        return gui_read(guest, a[0], 256);
    case GUI_UserToUnicodeEx:
        return gui_read(guest, a[2], 256) && (LONG)a[4] > 0 && (LONG)a[4] <= 256 &&
               gui_write(guest, a[3], (ULONG)a[4] * sizeof(WCHAR));
    case GUI_UserGetKeyNameText:
        return (LONG)a[2] > 0 && (LONG)a[2] <= 1024 && gui_write(guest, a[1], (ULONG)a[2] * sizeof(WCHAR));
    case GUI_UserGetKeyboardLayoutList:
        return !a[1] || gui_array(guest, a[1], (ULONG)a[0], 8, TRUE);
    case GUI_UserTrackMouseEvent:
        return gui_track_mouse(guest, a[0]);
    case GUI_UserFindExistingCursorIcon: {
        UNICODE_STRING module;
        return capture(guest, &module, a[0], sizeof(module)) && module.Length && gui_string(guest, a[0], 0) &&
               gui_string(guest, a[1], GUI_ATOM) && gui_read(guest, a[2], 12);
    }
    case GUI_UserSetCursor: { /* The system's shared cursors have no owner. */
        const GUI_ENTRY *entry = a[0] ? gui_entry(a[0], GUI_CURSOR) : NULL;
        return !a[0] || (entry && (!entry->Owner || gui_owned(a[0], GUI_CURSOR)));
    }
    case GUI_UserDestroyCursor:
        return !!gui_owned(a[0], GUI_CURSOR);
    case GUI_UserSetCursorIconData:
        return gui_set_icon(guest, a);
    case GUI_UserDrawIconEx:
        return gui_draw_icon(a);

    /* Accelerators */
    case GUI_UserCreateAcceleratorTable: /* 32767 entries is the documented limit. */
        return (LONG)a[1] > 0 && (LONG)a[1] <= 32767 &&
               gui_array(guest, a[0], (ULONG)a[1], sizeof(GUI_ACCEL), FALSE);
    case GUI_UserDestroyAcceleratorTable:
        return !!gui_accelerator(a[0]);
    case GUI_UserCopyAcceleratorTable:
        return gui_copy_accelerators(guest, a);
    case GUI_UserTranslateAccelerator:
        /* Commands go to a[0]. Win32k never looks at the MSG's own window, which
         * may be a child with the focus, NULL, or gone by now. */
        return gui_exact_window(a[0]) && gui_accelerator(a[1]) && gui_read(guest, a[2], 48);

    /* Menus */
    case GUI_UserDestroyMenu:
    case GUI_UserDeleteMenu:
    case GUI_UserRemoveMenu:
    case GUI_UserEnableMenuItem:
    case GUI_UserCheckMenuItem:
    case GUI_UserSetMenuDefaultItem:
        return !!gui_owned(a[0], GUI_MENU);
    case GUI_UserThunkedMenuItemInfo:
        return gui_menu_item(guest, a);
    case GUI_UserThunkedMenuInfo: {
        ULONG size;
        return gui_owned(a[0], GUI_MENU) && capture(guest, &size, a[1], sizeof(size)) && size == 40 &&
               gui_read(guest, a[1], size);
    }
    case GUI_UserSetMenu:
        return gui_window(a[0]) && gui_menu_opt(a[1]);
    case GUI_UserSetSystemMenu:
        return gui_window(a[0]) && gui_owned(a[1], GUI_MENU);
    case GUI_UserTrackPopupMenuEx:
        return gui_owned(a[0], GUI_MENU) && gui_window(a[4]) && gui_read_opt(guest, a[5], 20);

    /* Monitors */
    case GUI_UserEnumDisplayMonitors: {
        ULONG count = (ULONG)a[4];
        return count <= 1024 && gui_read_opt(guest, a[1], 16) &&
               (!a[2] || gui_array(guest, a[2], count, 8, TRUE)) &&
               (!a[3] || gui_array(guest, a[3], count, 16, TRUE));
    }
    case GUI_UserGetMonitorInfo:
        return gui_monitor_info(guest, a[1]);
    case GUI_UserMonitorFromRect:
        return gui_read(guest, a[0], 16);
    case GUI_UserMonitorFromPoint:
        return TRUE;
    case GUI_UserMonitorFromWindow:
        return gui_window_opt(a[0]);
    }
    return FALSE;
}

/* ---- GDI ---- */

/* Win32k runs the thread's batch before every service and after every callback,
 * trusting each record's size and counts. desktop_callback.sh gives gdibatch.c
 * the same check, so this function must need nothing but its arguments. */
/* desktop_callback.sh copies from here: batch check */
/* Are these count records well formed, and all within limit bytes? The caller
 * passes a private copy, which is what it must then use. */
static BOOLEAN gui_batch_shape(const UCHAR *buffer, ULONG limit, ULONG count)
{
    /* PatBlt, PolyPatBlt, TextOut, ExtTextOut, SetBrushOrg, ExtSelClipRgn, SelObj, DelObj, DelRgn */
    static const UCHAR least[] = { 72, 48, 84, 40, 12, 24, 16, 16, 16 };
    ULONG at = 0;
    if (count > limit / sizeof(ULONG)) return FALSE;
    for (; count; --count) {
        SHORT head[2]; /* size, command */
        ULONG words[2], options, size;
        if (limit - at < sizeof(head)) return FALSE;
        RtlCopyMemory(head, buffer + at, sizeof(head));
        if (head[1] < 0 || head[1] >= (SHORT)RTL_NUMBER_OF(least) || head[0] < least[head[1]] ||
            (ULONG)head[0] > limit - at) return FALSE;
        size = (ULONG)head[0];
        switch (head[1]) {
        case 1: /* Count rectangles follow the header. */
            RtlCopyMemory(words, buffer + at + 12, sizeof(ULONG));
            if (words[0] > (size - 48) / 24) return FALSE;
            break;
        case 2: /* cbCount characters, after Size bytes of spacing if any. */
            RtlCopyMemory(&options, buffer + at + 32, sizeof(options));
            RtlCopyMemory(words, buffer + at + 56, sizeof(words));
            if (words[0] > size || words[1] > size || (words[1] & 1) ||
                /* With ETO_PDY there are two distances for each character. */
                (words[1] && words[1] < words[0] * ((options & 0x2000) ? 8 : 4)) ||
                words[1] + words[0] * sizeof(WCHAR) > size - 84) return FALSE;
            break;
        case 3: /* Only an opaque rectangle: win32k passes no string. */
            RtlCopyMemory(words, buffer + at + 4, sizeof(ULONG));
            if (words[0]) return FALSE;
            break;
        case 7: /* GdiBCDelObj */
        case 8: /* GdiBCDelRgn */
            /* Gdi32 never batches a DC's deletion. Win32k would pass the handle to
             * GreDeleteObject, and our private DC lease would not be retired as it is
             * by NtGdiDeleteObjectApp. The type is in the handle's low ULONG:
             * GDI_HANDLE_TYPE_MASK, GDI_OBJECT_TYPE_DC. */
            RtlCopyMemory(words, buffer + at + 8, sizeof(ULONG));
            if ((words[0] & 0x007f0000) == 0x00010000) return FALSE;
            break;
        }
        at += size;
    }
    return TRUE;
}
/* desktop_callback.sh copies up to here: batch check */

/* Refuse a service whose batch win32k would drop. Win32k takes a copy of its own
 * and checks that again: only what it copied is ever run. */
C_ASSERT(sizeof(((PTEB)0)->GdiTebBatch.Buffer) == 1240);
static BOOLEAN gui_batch(GUEST *guest)
{
    PTEB teb = PsGetCurrentThread()->Tcb.Teb;
    ULONG count;
    UCHAR copy[sizeof(teb->GdiTebBatch.Buffer)];
    if (!teb || !capture(guest, &count, (ULONG64)&teb->GdiBatchCount, sizeof(count))) return FALSE;
    if (!count) return TRUE;
    /* Win32k also resets the batch. */
    if (!gui_write(guest, (ULONG64)&teb->GdiBatchCount, sizeof(count)) ||
        !gui_write(guest, (ULONG64)&teb->GdiTebBatch, sizeof(teb->GdiTebBatch))) return FALSE;
    RtlCopyMemory(copy, teb->GdiTebBatch.Buffer, sizeof(copy));
    return gui_batch_shape(copy, sizeof(copy), count);
}

typedef struct {
    LONG Width, Height;
    ULONG64 Stride;
} GUI_DIB;

/* A packed DIB header with its colours. Win32k trusts the header beyond the
 * caller's stated size, so the two must agree. */
static BOOLEAN gui_dib(GUEST *guest, ULONG64 va, ULONG usage, ULONG stated, GUI_DIB *dib)
{
    ULONG head[10] = { 0 }, need, depth, colours = 0;
    if (usage > 1 || stated > PAGE_SIZE || !capture(guest, head, va, sizeof(ULONG))) return FALSE;
    need = head[0];
    if (need == 12) {
        const USHORT *core = (const USHORT *)head;
        if (!capture(guest, head, va, 12)) return FALSE;
        dib->Width = core[2];
        dib->Height = core[3];
        depth = core[5];
    } else if (need == 40 || need == 52 || need == 56 || need == 108 || need == 124) {
        if (!capture(guest, head, va, sizeof(head))) return FALSE;
        dib->Width = (LONG)head[1];
        dib->Height = (LONG)head[2];
        depth = head[3] >> 16;
        if (head[4] != 0 && head[4] != 3) return FALSE; /* No compressed formats. */
        if (head[4] == 3 && need == 40) need += 3 * sizeof(ULONG);
        colours = head[8];
    } else return FALSE;
    if (depth != 1 && depth != 4 && depth != 8 && depth != 16 && depth != 24 && depth != 32) return FALSE;
    if (depth <= 8 && (!colours || colours > 1u << depth)) colours = 1u << depth;
    if (colours > 256) return FALSE;
    need += colours * (usage ? sizeof(USHORT) : sizeof(ULONG));
    if (need > stated || !gui_read(guest, va, stated)) return FALSE;

    if (dib->Height < 0) dib->Height = dib->Height == MINLONG ? 0 : -dib->Height;
    if (dib->Width <= 0 || dib->Height <= 0) return FALSE;
    dib->Stride = ((ULONG64)dib->Width * depth + 31) / 32 * sizeof(ULONG);
    return TRUE;
}

static BOOLEAN gui_bits(GUEST *guest, ULONG64 bits, const GUI_DIB *dib, ULONG lines, ULONG stated)
{
    return lines && dib->Stride <= GUI_MAX_BYTES / lines && dib->Stride * lines <= stated &&
           stated <= GUI_MAX_BYTES && gui_read(guest, bits, stated);
}

static BOOLEAN gui_within(ULONG64 start, ULONG64 size, ULONG limit)
{
    return (LONG)start >= 0 && (LONG)size >= 0 && (ULONG64)(ULONG)start + (ULONG)size <= limit;
}

static BOOLEAN gui_poly(GUEST *guest, const ULONG64 *a)
{
    ULONG64 points = 0;
    ULONG count = (ULONG)a[3], kind = (ULONG)a[4];
    if (!count || count > 0x10000 || !kind || kind > 6 || !gui_read(guest, a[2], count * sizeof(ULONG))) return FALSE;
    for (ULONG i = 0; i < count; ++i) points += ((const ULONG *)a[2])[i];
    /* Win32k probes one point per polygon before it looks at the counts. */
    return points >= count && gui_array(guest, a[1], points, 8, FALSE);
}

static BOOLEAN gui_region_data(GUEST *guest, const ULONG64 *a)
{
    ULONG head[8], size = (ULONG)a[1]; /* RGNDATAHEADER */
    return gui_read_opt(guest, a[0], 24) && size >= sizeof(head) && size <= GUI_MAX_BYTES &&
           gui_read(guest, a[2], size) && capture(guest, head, a[2], sizeof(head)) &&
           head[0] == sizeof(head) && head[2] <= (size - sizeof(head)) / 16;
}

static BOOLEAN gui_gdi(GUEST *guest, ULONG service, const ULONG64 *a)
{
    GUI_DIB dib;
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
    case GUI_GdiOpenDCW:
        /* gdi32's CreateIC passes 1, which win32k takes as a memory DC: it has the
         * display's metrics but no surface. CreateDC's 0 is the whole screen, and
         * never allowed: gui_private_dc makes a request for the display into 2, an
         * information DC, which has no surface either. Only that exact form of 2
         * will do. A client may ask for it directly, as it has no pointers and
         * gives nothing more. Without a device name win32k follows no other
         * argument. */
        if (a[3] == 2) return !a[0] && !a[1] && !a[2] && a[4] == TRUE && !a[5] && !a[6];
        if ((ULONG)a[3] != 1) return FALSE;
        return !a[0] || (gui_string(guest, a[0], 0) && !a[1] && gui_write_opt(guest, a[6], 8));
    case GUI_GdiMoveTo:
    case GUI_GdiSetBrushOrg:
        return gui_write_opt(guest, a[3], 8);
    case GUI_GdiGetDCDword:
        return gui_write(guest, a[2], 4);
    case GUI_GdiGetAndSetDCDword:
        return gui_write(guest, a[3], 4);
    case GUI_GdiGetDCPoint:
        return gui_write(guest, a[2], 8);
    case GUI_GdiGetTransform:
        return gui_write(guest, a[2], 24);
    case GUI_GdiTransformPoints:
        return (LONG)a[3] >= 0 && gui_array(guest, a[1], (ULONG)a[3], 8, FALSE) &&
               gui_array(guest, a[2], (ULONG)a[3], 8, TRUE);

    /* Regions and shapes */
    case GUI_GdiGetAppClipBox:
    case GUI_GdiGetRgnBox:
        return gui_write(guest, a[1], 16);
    case GUI_GdiRectVisible:
    case GUI_GdiRectInRegion:
        return gui_read(guest, a[1], 16);
    case GUI_GdiGetRegionData:
        return !a[2] || gui_array(guest, a[2], (ULONG)a[1], 1, TRUE);
    case GUI_GdiExtCreateRegion:
        return gui_region_data(guest, a);
    case GUI_GdiPolyPatBlt:
        return gui_array(guest, a[2], (ULONG)a[3], 24, FALSE);
    case GUI_GdiPolyPolyDraw:
        return gui_poly(guest, a);

    /* Bitmaps */
    case GUI_GdiCreateBitmap: {
        LONG width = (LONG)a[0], height = (LONG)a[1];
        ULONG planes = (ULONG)a[2], depth = (ULONG)a[3];
        if (!a[4]) return TRUE;
        if (width <= 0 || width > 0x7ffffff || height <= 0 || !planes || planes > 32 || !depth || depth > 32) return FALSE;
        return gui_array(guest, a[4], ((ULONG64)width * planes * depth + 15) / 16 * 2 * (ULONG64)height, 1, FALSE);
    }
    case GUI_GdiSetDIBitsToDeviceInternal: {
        ULONG lines = (ULONG)a[8];
        return gui_dib(guest, a[10], (ULONG)a[11], (ULONG)a[13], &dib) &&
               gui_within(a[7], lines, (ULONG)dib.Height) && gui_within(a[5], a[3], (ULONG)dib.Width) &&
               gui_within(a[6], a[4], lines) && gui_bits(guest, a[9], &dib, lines, (ULONG)a[12]);
    }
    case GUI_GdiStretchDIBitsInternal:
        return gui_dib(guest, a[10], (ULONG)a[11], (ULONG)a[13], &dib) &&
               gui_within(a[5], a[7], (ULONG)dib.Width) && gui_within(a[6], a[8], (ULONG)dib.Height) &&
               gui_bits(guest, a[9], &dib, (ULONG)dib.Height, (ULONG)a[14]);
    case GUI_GdiCreateDIBitmapInternal:
        if (!((ULONG)a[3] & 4)) /* CBM_INIT */
            return !a[4] && (!a[5] || gui_dib(guest, a[5], (ULONG)a[6], (ULONG)a[7], &dib));
        return gui_dib(guest, a[5], (ULONG)a[6], (ULONG)a[7], &dib) &&
               gui_within(0, a[1], (ULONG)dib.Width) && gui_within(0, a[2], (ULONG)dib.Height) &&
               gui_bits(guest, a[4], &dib, (ULONG)dib.Height, (ULONG)a[8]);

    /* Objects, text and metrics */
    case GUI_GdiHfontCreate:
        return gui_read(guest, a[0], 420) && !a[4];
    case GUI_GdiExtGetObjectW:
        return !a[2] || gui_array(guest, a[2], min((ULONG)a[1], 420u), 1, TRUE);
    case GUI_GdiExtTextOutW: {
        ULONG count = (ULONG)a[6];
        return count <= MAXUSHORT && gui_read_opt(guest, a[4], 16) && gui_array(guest, a[5], count, 2, FALSE) &&
               (!a[7] || gui_array(guest, a[7], count, ((ULONG)a[3] & 0x2000) ? 8 : 4, FALSE)); /* ETO_PDY */
    }
    case GUI_GdiGetTextExtent:
        return (ULONG)a[2] <= MAXUSHORT && gui_array(guest, a[1], (ULONG)a[2], 2, FALSE) && gui_write(guest, a[3], 8);
    case GUI_GdiGetTextExtentExW: {
        ULONG count = (ULONG)a[2];
        return count <= MAXUSHORT && gui_array(guest, a[1], count, 2, FALSE) && gui_write_opt(guest, a[4], 4) &&
               (!a[5] || gui_array(guest, a[5], count, 4, TRUE)) && gui_write(guest, a[6], 8);
    }
    case GUI_GdiGetTextMetricsW:
        return (ULONG)a[2] <= PAGE_SIZE && gui_write(guest, a[1], (ULONG)a[2]);
    case GUI_GdiGetOutlineTextMetricsInternalW:
        return !a[2] || gui_array(guest, a[2], (ULONG)a[1], 1, TRUE);
    case GUI_GdiGetTextFaceW:
        return (LONG)a[1] >= 0 && (!a[2] || gui_array(guest, a[2], (ULONG)a[1], 2, TRUE));
    case GUI_GdiGetTextCharsetInfo:
        return gui_write_opt(guest, a[1], 24);
    case GUI_GdiGetFontData: /* Without a buffer or a size it only returns the length. */
        return !a[3] || gui_array(guest, a[3], (ULONG)a[4], 1, TRUE);
    case GUI_GdiGetCharWidthW:
    case GUI_GdiGetCharABCWidthsW: {
        ULONG count = (ULONG)a[2];
        return count <= 0x10000 && (!a[3] || gui_array(guest, a[3], count, 2, FALSE)) &&
               gui_array(guest, a[5], count, service == GUI_GdiGetCharWidthW ? 4 : 12, TRUE);
    }
    case GUI_GdiGetGlyphIndicesW:
        return (LONG)a[2] >= 0 && gui_array(guest, a[1], (ULONG)a[2], 2, FALSE) &&
               gui_array(guest, a[3], (ULONG)a[2], 2, TRUE);
    }
    return FALSE;
}

/* STATUS_SUCCESS admits exactly these captured arguments to the true service.
 * The calling thread is stopped, but memory behind a pointer is not copied: the
 * answer holds only until win32k calls back or yields to a sibling thread. */
static NTSTATUS desktop_gui_policy(GUEST *guest, ULONG service, const ULONG64 *args, ULONG count)
{
    if (service < 0x1000 || service >= GUI_LIMIT_SERVICE) return STATUS_INVALID_SYSTEM_SERVICE;
    if (count < gui_arguments[service - 0x1000]) return STATUS_INVALID_PARAMETER;
    if (guest->Thread != PsGetCurrentThread() || !gui_batch(guest)) return STATUS_ACCESS_DENIED;
    return gui_user(guest, service, args) || gui_gdi(guest, service, args) ? STATUS_SUCCESS : STATUS_ACCESS_DENIED;
}

#include "split_exit.inc"
