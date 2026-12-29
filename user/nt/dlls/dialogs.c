/* Powerbox GetOpenFileName/GetSaveFileName, compiled into the ReactOS comdlg32.
 *
 * RbtChoose has the host show its own chooser. The host makes the grant once the
 * user approves, and the result is P:\alias. No path, name or filter of the
 * caller's is sent, and application hooks and templates are refused: they could
 * neither customize that chooser nor veto a grant already made.
 *
 * A Picker without a chooser gets the dialog below instead. It offers aliases the
 * process already holds and never creates a grant: RbtPick asks the kernel about
 * one bare alias. Neither way touches the ambient file system, and the kernel
 * checks again on every open.
 *
 * This code shares a process with its caller, so it is user interface, not a
 * boundary. The dialog's hooks run only between broker calls. A selection is
 * copied before any hook or message box runs, and is checked again and written
 * again after the last hook has returned. */
#include "precomp.h"

/* client.h includes windows.h. Keep that to the base headers: the full set would
 * add winsock2.h and others that precomp.h deliberately leaves out. */
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include "client.h"

#define PB_ALIAS_MAX    64      /* with NUL; the kernel's limit */
#define PB_MAX_PICKS    16
#define PB_EDIT_MAX     1100    /* PB_MAX_PICKS quoted aliases */
#define PB_RESULT_MAX   1104
#define PB_INITIAL_MAX  32768
#define PB_ROOT         L"P:\\"
#define PB_ROOT_CHARS   3
#define PB_PROP         L"RbtPowerboxDialog"
#define PB_COUNT(a)     (sizeof(a) / sizeof((a)[0]))
#define PB_TEMPLATE     (OFN_ENABLETEMPLATE | OFN_ENABLETEMPLATEHANDLE)

#define PB_NO_MORE      0x8000001Au     /* STATUS_NO_MORE_ENTRIES */
#define PB_NO_CHOOSER   0xC0000010u     /* STATUS_INVALID_DEVICE_REQUEST */
#define PB_CANCELLED    0xC0000120u     /* STATUS_CANCELLED */

typedef struct
{
    OPENFILENAMEW *ofn;         /* the caller's structure; an OPENFILENAMEA if ansi */
    BOOL ansi, save;
    BOOL explorer;              /* Explorer hook ABI and multiselect encoding */
    LPOFNHOOKPROC hook;
    BOOL legacy;                /* the hook sees this dialog's own messages */
    HWND dlg, child;
    BOOL opened, busy, done, accepted;
    DWORD error;
    WCHAR *filters, *custom, *defext;   /* private copies */
    DWORD filter;               /* 0 is the custom filter */
    WCHAR typed[PB_ALIAS_MAX];  /* wildcard entered in edt1 */
    WCHAR names[PB_MAX_PICKS][PB_ALIAS_MAX];
    int count;
    /* Scratch, never live across a message or hook. */
    WCHAR edit[PB_EDIT_MAX];
    WCHAR result[PB_RESULT_MAX];
    WCHAR back[PB_RESULT_MAX];
    union { WCHAR wide[PB_RESULT_MAX]; char narrow[PB_RESULT_MAX * 3]; } encoded;
} PICKER;

/* ---- Caller strings: units are bytes for A and WCHARs for W ---- */

static const void *pb_at(const PICKER *s, const void *base, DWORD units)
{
    return (const char *)base + (SIZE_T)units * (s->ansi ? 1 : sizeof(WCHAR));
}

/* Units before the NUL, or limit if there is none. */
static DWORD pb_span(const PICKER *s, const void *base, DWORD limit)
{
    DWORD n = 0;
    if (s->ansi)
        while (n < limit && ((const char *)base)[n]) n++;
    else
        while (n < limit && ((const WCHAR *)base)[n]) n++;
    return n;
}

/* Copy to Unicode, followed by at least two NULs. */
static WCHAR *pb_widen(const PICKER *s, const void *base, DWORD units)
{
    WCHAR *copy = heap_alloc_zero(((SIZE_T)units + 2) * sizeof(WCHAR));
    if (!copy || !units) return copy;
    if (!s->ansi)
        memcpy(copy, base, units * sizeof(WCHAR));
    else if (!MultiByteToWideChar(CP_ACP, 0, base, units, copy, units))
    {
        heap_free(copy);
        return NULL;
    }
    return copy;
}

/* Encode into s->encoded for the caller. Returns the units, or 0 if the text
 * does not survive a round trip through the ANSI code page. */
static DWORD pb_encode(PICKER *s, const WCHAR *text, DWORD chars)
{
    int bytes;
    if (!chars || chars > PB_RESULT_MAX) return 0;
    if (!s->ansi)
    {
        memcpy(s->encoded.wide, text, chars * sizeof(WCHAR));
        return chars;
    }
    bytes = WideCharToMultiByte(CP_ACP, 0, text, chars, s->encoded.narrow,
                                sizeof(s->encoded.narrow), NULL, NULL);
    if (bytes <= 0 ||
        MultiByteToWideChar(CP_ACP, 0, s->encoded.narrow, bytes, s->back, PB_RESULT_MAX) != (int)chars ||
        memcmp(s->back, text, chars * sizeof(WCHAR)))
        return 0;
    return bytes;
}

/* Copy only if everything fits. Returns the units needed, or 0 if unencodable. */
static DWORD pb_put(PICKER *s, void *target, DWORD limit, const WCHAR *text, DWORD chars)
{
    DWORD units = pb_encode(s, text, chars);
    if (target && units && units <= limit)
        memcpy(target, &s->encoded, (SIZE_T)units * (s->ansi ? 1 : sizeof(WCHAR)));
    return units;
}

static void pb_empty(const PICKER *s, void *target, DWORD limit)
{
    if (!target || !limit) return;
    if (s->ansi) *(char *)target = 0;
    else *(WCHAR *)target = 0;
}

/* ---- Filters ---- */

/* The nth description/pattern pair of a double-NUL terminated list. */
static const WCHAR *pb_pair(const WCHAR *list, DWORD n, const WCHAR **description)
{
    while (list && *list)
    {
        const WCHAR *pattern = list + lstrlenW(list) + 1;
        if (!n--)
        {
            if (description) *description = list;
            return pattern;
        }
        if (!*pattern) break;
        list = pattern + lstrlenW(pattern) + 1;
    }
    return NULL;
}

static const WCHAR *pb_selected_pattern(const PICKER *s)
{
    return s->filter ? pb_pair(s->filters, s->filter - 1, NULL) : pb_pair(s->custom, 0, NULL);
}

static WCHAR pb_fold(WCHAR c)
{
    return (WCHAR)(ULONG_PTR)CharUpperW((LPWSTR)(ULONG_PTR)c);
}

static BOOL pb_glob(const WCHAR *p, const WCHAR *end, const WCHAR *name)
{
    const WCHAR *star = NULL, *retry = NULL;
    while (*name)
    {
        if (p < end && *p == '*') { star = ++p; retry = name; }
        else if (p < end && (*p == '?' || pb_fold(*p) == pb_fold(*name))) { p++; name++; }
        else if (star) { p = star; name = ++retry; }
        else return FALSE;
    }
    while (p < end && *p == '*') p++;
    return p == end;
}

static BOOL pb_matches(const WCHAR *patterns, const WCHAR *name)
{
    if (!patterns || !*patterns) return TRUE;
    for (;;)
    {
        const WCHAR *next = wcschr(patterns, ';');
        const WCHAR *end = next ? next : patterns + lstrlenW(patterns);
        while (patterns < end && *patterns == ' ') patterns++;
        while (end > patterns && end[-1] == ' ') end--;
        if (end > patterns &&
            ((end - patterns == 3 && !memcmp(patterns, L"*.*", 3 * sizeof(WCHAR))) ||
             pb_glob(patterns, end, name)))
            return TRUE;
        if (!next) return FALSE;
        patterns = next + 1;
    }
}

/* The extension for a name without one: the selected filter's if it is literal,
 * else lpstrDefExt. Without lpstrDefExt nothing is appended. */
static BOOL pb_extension(const PICKER *s, WCHAR *ext)
{
    const WCHAR *pattern = pb_selected_pattern(s), *from = s->defext, *end, *p;
    if (!from) return FALSE;
    while (*from == '.') from++;
    end = from + lstrlenW(from);
    if (pattern)
    {
        const WCHAR *stop = wcschr(pattern, ';');
        if (!stop) stop = pattern + lstrlenW(pattern);
        while (stop > pattern && stop[-1] == ' ') stop--;
        for (p = pattern; p < stop && *p != '.'; p++) ;
        if (p < stop)
        {
            const WCHAR *literal = ++p;
            if (literal == stop) return FALSE;      /* "*." asks for no extension */
            while (p < stop && *p != '*' && *p != '?') p++;
            if (p == stop) { from = literal; end = stop; }
        }
    }
    if (end == from || end - from >= PB_ALIAS_MAX) return FALSE;
    memcpy(ext, from, (end - from) * sizeof(WCHAR));
    ext[end - from] = 0;
    return TRUE;
}

/* ---- Selection ---- */

/* The kernel's flat-name rule. */
static BOOL pb_valid(const WCHAR *name, int len)
{
    int i;
    if (len < 1 || len >= PB_ALIAS_MAX || name[len - 1] == '.' || name[len - 1] == ' ') return FALSE;
    for (i = 0; i < len; i++)
        if (name[i] < ' ' || wcschr(L"\\/:*?\"<>|", name[i])) return FALSE;
    return TRUE;
}

/* TRUE if the process holds a suitable grant and the caller can receive the name. */
static BOOL pb_pick(PICKER *s, const WCHAR *name)
{
    WCHAR alias[PB_ALIAS_MAX];
    int len = lstrlenW(name);
    if (!pb_valid(name, len) || !pb_encode(s, name, len)) return FALSE;
    memcpy(alias, name, (len + 1) * sizeof(WCHAR));
    return RbtPick(alias, len, s->save ? 1 : 0) == 0;
}

static BOOL pb_recheck(PICKER *s)
{
    int i;
    for (i = 0; i < s->count; i++)
        if (!pb_pick(s, s->names[i])) return FALSE;
    return s->count > 0;
}

static BOOL pb_add(PICKER *s, const WCHAR *token, int len)
{
    WCHAR ext[PB_ALIAS_MAX], *name;
    BOOL found = FALSE;
    int i;

    /* P:\alias is the alias spelled in full. Any other path is refused. */
    if (len > PB_ROOT_CHARS && (token[0] | 0x20) == 'p' && token[1] == ':' && token[2] == '\\')
    {
        token += PB_ROOT_CHARS;
        len -= PB_ROOT_CHARS;
    }
    if (len < 1 || len >= PB_ALIAS_MAX || s->count == PB_MAX_PICKS) return FALSE;
    name = s->names[s->count];
    memcpy(name, token, len * sizeof(WCHAR));
    name[len] = 0;
    if (!wcschr(name, '.') && pb_extension(s, ext))
    {
        if (len + 1 + lstrlenW(ext) < PB_ALIAS_MAX)
        {
            name[len] = '.';
            lstrcpyW(name + len + 1, ext);
            found = pb_pick(s, name);
        }
        if (!found)
        {
            if (s->save) return FALSE;
            name[len] = 0;
        }
    }
    if (!found && !pb_pick(s, name)) return FALSE;
    for (i = 0; i < s->count; i++)
        if (!lstrcmpiW(s->names[i], name)) return TRUE;
    s->count++;
    return TRUE;
}

/* One bare name, or quoted names: "a" "b". */
static BOOL pb_parse(PICKER *s, const WCHAR *text)
{
    s->count = 0;
    if (!wcschr(text, '"')) return pb_add(s, text, lstrlenW(text));
    while (*text)
    {
        const WCHAR *end;
        if (*text == ' ') { text++; continue; }
        if (*text != '"' || !(end = wcschr(++text, '"'))) return FALSE;
        if (!pb_add(s, text, (int)(end - text))) return FALSE;
        text = end + 1;
    }
    return s->count == 1 || (s->count > 1 && (s->ofn->Flags & OFN_ALLOWMULTISELECT));
}

/* Read edt1 into s->edit without outer spaces. NULL if it is too long. */
static WCHAR *pb_read(PICKER *s)
{
    HWND edit = GetDlgItem(s->dlg, edt1);
    WCHAR *text = s->edit;
    int len;
    *text = 0;
    if (!edit) return text;
    if (GetWindowTextLengthW(edit) >= PB_EDIT_MAX) return NULL;
    len = GetWindowTextW(edit, text, PB_EDIT_MAX);
    while (len > 0 && text[len - 1] == ' ') text[--len] = 0;
    while (*text == ' ') text++;
    return text;
}

/* ---- Results ---- */

/* Write the selection through the caller's current pointers, which a hook may
 * have replaced. Returns 0 or the extended error. */
static DWORD pb_publish(PICKER *s)
{
    OPENFILENAMEW *ofn = s->ofn;
    const WCHAR separator = s->explorer ? 0 : ' ';
    const WCHAR *dot;
    DWORD chars = PB_ROOT_CHARS, units;
    int i;

    memcpy(s->result, PB_ROOT, PB_ROOT_CHARS * sizeof(WCHAR));
    for (i = 0; i < s->count; i++)
    {
        int len = lstrlenW(s->names[i]);
        if (s->count > 1)
        {
            /* The old encoding cannot express a name containing a space. */
            if (!s->explorer && wcschr(s->names[i], ' ')) return FNERR_INVALIDFILENAME;
            s->result[chars++] = separator;
        }
        memcpy(s->result + chars, s->names[i], len * sizeof(WCHAR));
        chars += len;
    }
    s->result[chars++] = 0;
    if (ofn->Flags & OFN_ALLOWMULTISELECT) s->result[chars++] = 0;

    units = pb_put(s, ofn->lpstrFile, ofn->nMaxFile, s->result, chars);
    if (!units) return FNERR_INVALIDFILENAME;
    if (ofn->lpstrFile && units > ofn->nMaxFile)
    {
        WORD need = (WORD)units;
        if (ofn->nMaxFile >= (s->ansi ? sizeof(need) : 1)) memcpy(ofn->lpstrFile, &need, sizeof(need));
        else pb_empty(s, ofn->lpstrFile, ofn->nMaxFile);
        return FNERR_BUFFERTOOSMALL;
    }

    ofn->nFileOffset = PB_ROOT_CHARS + (s->count > 1);
    ofn->nFileExtension = 0;
    if (s->count == 1 && (dot = wcsrchr(s->names[0], '.')))
        ofn->nFileExtension = (WORD)pb_encode(s, s->result,
                                              PB_ROOT_CHARS + (DWORD)(dot - s->names[0]) + 1);
    if (ofn->lpstrFileTitle)
    {
        pb_empty(s, ofn->lpstrFileTitle, ofn->nMaxFileTitle);
        if (s->count == 1)
            pb_put(s, ofn->lpstrFileTitle, ofn->nMaxFileTitle, s->names[0], lstrlenW(s->names[0]) + 1);
    }
    return 0;
}

static void pb_result_flags(PICKER *s, BOOL readonly)
{
    OPENFILENAMEW *ofn = s->ofn;
    ofn->Flags &= ~(OFN_READONLY | OFN_NOREADONLYRETURN | OFN_EXTENSIONDIFFERENT);
    if (readonly) ofn->Flags |= OFN_READONLY;
    if (s->defext && s->count == 1)
    {
        const WCHAR *dot = wcsrchr(s->names[0], '.'), *ext = s->defext;
        while (*ext == '.') ext++;
        if (lstrcmpiW(dot ? dot + 1 : L"", ext)) ofn->Flags |= OFN_EXTENSIONDIFFERENT;
    }
}

/* Keep the caller's description and replace the pattern after it. */
static void pb_save_custom(PICKER *s)
{
    OPENFILENAMEW *ofn = s->ofn;
    const WCHAR *pattern = s->typed[0] ? s->typed : pb_selected_pattern(s);
    DWORD first;
    int len;
    if (!ofn->lpstrCustomFilter || !pattern) return;
    first = pb_span(s, ofn->lpstrCustomFilter, ofn->nMaxCustFilter);
    len = lstrlenW(pattern);
    if (first >= ofn->nMaxCustFilter || len + 2 > PB_RESULT_MAX) return;
    memcpy(s->result, pattern, len * sizeof(WCHAR));
    s->result[len] = s->result[len + 1] = 0;
    pb_put(s, (void *)pb_at(s, ofn->lpstrCustomFilter, first + 1),
           ofn->nMaxCustFilter - first - 1, s->result, len + 2);
}

/* ---- Hooks ---- */

static LRESULT pb_notify(PICKER *s, UINT code)
{
    OFNOTIFYW notify;
    if (!s->child) return 0;
    memset(&notify, 0, sizeof(notify));
    notify.hdr.hwndFrom = s->dlg;
    notify.hdr.code = code;
    notify.lpOFN = s->ofn;
    return s->ansi ? SendMessageA(s->child, WM_NOTIFY, 0, (LPARAM)&notify)
                   : SendMessageW(s->child, WM_NOTIFY, 0, (LPARAM)&notify);
}

static void pb_selection_hook(PICKER *s, UINT control, int index)
{
    if (s->legacy)
        s->hook(s->dlg, RegisterWindowMessageW(LBSELCHSTRINGW), control, MAKELONG(index, CD_LBSELCHANGE));
}

/* FALSE if the application vetoes the selection. */
static BOOL pb_file_ok(PICKER *s)
{
    UINT message;
    if (!s->hook) return TRUE;
    message = RegisterWindowMessageW(FILEOKSTRINGW);
    if (s->legacy) return !s->hook(s->dlg, message, 0, (LPARAM)s->ofn);
    if (pb_notify(s, CDN_FILEOK)) return FALSE;
    return !(s->ansi ? SendMessageA(s->child, message, 0, (LPARAM)s->ofn)
                     : SendMessageW(s->child, message, 0, (LPARAM)s->ofn));
}

/* ---- Dialog ---- */

static void pb_finish(PICKER *s, BOOL accepted, DWORD error)
{
    if (s->done) return;
    s->done = TRUE;
    s->accepted = accepted;
    s->error = error;
    EndDialog(s->dlg, accepted);
}

/* Copy out the aliases of the process's grants. Returns their number, or 0 if the
 * enumeration does not end cleanly: a partial list is never shown. */
static int pb_enumerate(WCHAR (*names)[PB_ALIAS_MAX])
{
    WCHAR alias[PB_ALIAS_MAX];
    int count;
    /* The ordinal after the last possible grant must report the end. */
    for (count = 0; count <= PB_MAX_PICKS; count++)
    {
        LONGLONG status = RbtEnumPick(count, alias, PB_ALIAS_MAX);
        if ((ULONG)status == PB_NO_MORE) return count;
        if (status || count == PB_MAX_PICKS) return 0;
        alias[PB_ALIAS_MAX - 1] = 0;
        memcpy(names[count], alias, sizeof(alias));
    }
    return 0;
}

static void pb_fill_list(PICKER *s)
{
    HWND list = GetDlgItem(s->dlg, lst1);
    const WCHAR *pattern;
    WCHAR names[PB_MAX_PICKS][PB_ALIAS_MAX];
    int count, kept = 0, i;
    if (!list) return;
    SendMessageW(list, LB_RESETCONTENT, 0, 0);
    /* Finish every broker call before the messages below can run a hook. */
    pattern = s->typed[0] ? s->typed : pb_selected_pattern(s);
    count = pb_enumerate(names);
    for (i = 0; i < count; i++)
        if (pb_matches(pattern, names[i]) && pb_pick(s, names[i]))
        {
            if (kept != i) memcpy(names[kept], names[i], sizeof(names[i]));
            kept++;
        }
    for (i = 0; i < kept; i++)
        SendMessageW(list, LB_ADDSTRING, 0, (LPARAM)names[i]);
}

static BOOL pb_confirm(PICKER *s)
{
    WCHAR text[PB_ALIAS_MAX + 256], title[128];
    int len = 0;
    if (s->count == 1)
        len = wsprintfW(text, L"%s%s\n", PB_ROOT, s->names[0]);
    LoadStringW(COMDLG32_hInstance, IDS_OVERWRITEFILE, text + len, PB_COUNT(text) - len);
    GetWindowTextW(s->dlg, title, PB_COUNT(title));
    return MessageBoxW(s->dlg, text, title, MB_YESNO | MB_ICONEXCLAMATION | MB_DEFBUTTON2) == IDYES;
}

static void pb_try_accept(PICKER *s)
{
    OPENFILENAMEW *ofn = s->ofn;
    WCHAR *text = pb_read(s);
    DWORD error;

    if (text && !*text) return;
    if (text && !wcschr(text, '"') && wcspbrk(text, L"*?"))
    {
        if (wcspbrk(text, L"\\/:") || lstrlenW(text) >= (int)PB_COUNT(s->typed))
            pb_finish(s, FALSE, FNERR_INVALIDFILENAME);
        else
        {
            lstrcpyW(s->typed, text);
            pb_fill_list(s);
        }
        return;
    }
    if (!text || !pb_parse(s, text))
    {
        pb_finish(s, FALSE, FNERR_INVALIDFILENAME);
        return;
    }

    /* A grant always names an existing file, so every save replaces one. */
    if (s->save && (ofn->Flags & OFN_OVERWRITEPROMPT))
    {
        if (!pb_confirm(s) || s->done) return;
        if (!pb_recheck(s))
        {
            pb_finish(s, FALSE, FNERR_INVALIDFILENAME);
            return;
        }
    }

    pb_result_flags(s, IsDlgButtonChecked(s->dlg, chx1) == BST_CHECKED);
    if ((error = pb_publish(s)))
    {
        pb_finish(s, FALSE, error);
        return;
    }
    /* A veto keeps the dialog open. The hook may also have cancelled it. */
    if (pb_file_ok(s)) pb_finish(s, TRUE, 0);
}

static void pb_accept(PICKER *s)
{
    /* Posted IDOKs still arrive while a message box or hook is running. */
    if (s->busy || s->done) return;
    s->busy = TRUE;
    pb_try_accept(s);
    s->busy = FALSE;
}

static void pb_select(PICKER *s)
{
    HWND list = GetDlgItem(s->dlg, lst1);
    int items[PB_MAX_PICKS], count, i, len = 0;

    count = (int)SendMessageW(list, LB_GETSELITEMS, PB_MAX_PICKS, (LPARAM)items);
    if (count == LB_ERR)        /* single selection */
    {
        items[0] = (int)SendMessageW(list, LB_GETCURSEL, 0, 0);
        count = items[0] != LB_ERR;
    }
    if (count < 1) return;
    for (i = 0; i < count; i++)
    {
        LRESULT chars = SendMessageW(list, LB_GETTEXTLEN, items[i], 0);
        if (chars < 1 || chars >= PB_ALIAS_MAX) return;
        if (i) s->edit[len++] = ' ';
        if (count > 1) s->edit[len++] = '"';
        SendMessageW(list, LB_GETTEXT, items[i], (LPARAM)(s->edit + len));
        len += (int)chars;
        if (count > 1) s->edit[len++] = '"';
    }
    s->edit[len] = 0;
    SetDlgItemTextW(s->dlg, edt1, s->edit);
    pb_notify(s, CDN_SELCHANGE);
    pb_selection_hook(s, lst1, items[0]);
}

static void pb_change_type(PICKER *s)
{
    HWND combo = GetDlgItem(s->dlg, cmb1);
    LRESULT index = SendMessageW(combo, CB_GETCURSEL, 0, 0), ordinal;
    const WCHAR *pattern;
    WCHAR *text;
    DWORD previous = s->filter;

    if (index == CB_ERR) return;
    ordinal = SendMessageW(combo, CB_GETITEMDATA, index, 0);
    if (ordinal == CB_ERR) return;
    s->filter = (DWORD)ordinal;
    if (!(pattern = pb_selected_pattern(s)))    /* not an item of ours */
    {
        s->filter = previous;
        return;
    }
    s->ofn->nFilterIndex = s->filter;
    s->typed[0] = 0;
    text = pb_read(s);
    if (text && wcspbrk(text, L"*?")) SetDlgItemTextW(s->dlg, edt1, pattern);
    pb_fill_list(s);
    pb_notify(s, CDN_TYPECHANGE);
    pb_selection_hook(s, cmb1, (int)index);
}

static void pb_help(PICKER *s)
{
    pb_notify(s, CDN_HELP);
    if (s->ofn->hwndOwner)
        SendMessageW(s->ofn->hwndOwner, RegisterWindowMessageW(HELPMSGSTRINGW),
                     (WPARAM)s->dlg, (LPARAM)s->ofn);
}

/* CDM_* requests, which an Explorer hook sends to its parent. */
static BOOL pb_request(PICKER *s, UINT msg, WPARAM wp, LPARAM lp, LRESULT *result)
{
    UINT control = wp == cmb13 ? edt1 : (UINT)wp;   /* the Explorer file name box */
    DWORD units = 0, limit = wp > 0x7fffffff ? 0 : (DWORD)wp;
    WCHAR *text;
    int len;

    *result = TRUE;
    switch (msg)
    {
    case CDM_GETSPEC:
        if ((text = pb_read(s))) units = pb_put(s, (void *)lp, limit, text, lstrlenW(text) + 1);
        *result = units ? (LRESULT)units : -1;
        return TRUE;
    case CDM_GETFILEPATH:
        if ((text = pb_read(s)) && !wcspbrk(text, L"\\/:"))
        {
            len = lstrlenW(text);
            memcpy(s->result, PB_ROOT, PB_ROOT_CHARS * sizeof(WCHAR));
            memcpy(s->result + PB_ROOT_CHARS, text, (len + 1) * sizeof(WCHAR));
            units = pb_put(s, (void *)lp, limit, s->result, PB_ROOT_CHARS + len + 1);
        }
        *result = units ? (LRESULT)units : -1;
        return TRUE;
    case CDM_GETFOLDERPATH:
        *result = pb_put(s, (void *)lp, limit, PB_ROOT, PB_ROOT_CHARS + 1);
        return TRUE;
    case CDM_GETFOLDERIDLIST:   /* the powerbox is not a shell folder */
        *result = -1;
        return TRUE;
    case CDM_SETCONTROLTEXT:
        if (lp && s->ansi) SetDlgItemTextA(s->dlg, control, (LPCSTR)lp);
        else if (lp) SetDlgItemTextW(s->dlg, control, (LPCWSTR)lp);
        return TRUE;
    case CDM_HIDECONTROL:
        if (GetDlgItem(s->dlg, control)) ShowWindow(GetDlgItem(s->dlg, control), SW_HIDE);
        return TRUE;
    case CDM_SETDEFEXT:
        heap_free(s->defext);
        s->defext = lp ? pb_widen(s, (const void *)lp, pb_span(s, (const void *)lp, PB_ALIAS_MAX)) : NULL;
        return TRUE;
    }
    return FALSE;
}

/* ---- Construction ---- */

static void pb_client_rect(HWND parent, HWND control, RECT *rect)
{
    GetWindowRect(control, rect);
    MapWindowPoints(NULL, parent, (POINT *)rect, 2);
}

static void pb_hide(HWND control)
{
    if (!control) return;
    ShowWindow(control, SW_HIDE);
    EnableWindow(control, FALSE);
}

/* Remove directory and drive navigation from the stock resource and give its
 * space to the remaining controls. */
static void pb_strip_navigation(HWND dlg)
{
    static const int hidden[] = { stc1, stc4, lst2, cmb2 }, widened[] = { edt1, lst1, cmb1 };
    HWND control, directories = GetDlgItem(dlg, lst2);
    RECT rect, dropped;
    LONG right = 0;
    unsigned int i;

    if (directories)
    {
        pb_client_rect(dlg, directories, &rect);
        right = rect.right;
    }
    for (i = 0; i < PB_COUNT(hidden); i++) pb_hide(GetDlgItem(dlg, hidden[i]));
    /* The "Directories" label is the only control with ID -1. */
    for (control = GetWindow(dlg, GW_CHILD); control; control = GetWindow(control, GW_HWNDNEXT))
        if ((WORD)GetWindowLongPtrW(control, GWLP_ID) == 0xffff) pb_hide(control);
    for (i = 0; i < PB_COUNT(widened); i++)
    {
        if (!(control = GetDlgItem(dlg, widened[i]))) continue;
        pb_client_rect(dlg, control, &rect);
        if (right <= rect.right) continue;
        /* A combo box is sized by its dropped height. ReactOS returns 0 here on success. */
        if (widened[i] == cmb1)
        {
            GetWindowRect(control, &dropped);
            SendMessageW(control, CB_GETDROPPEDCONTROLRECT, 0, (LPARAM)&dropped);
            MapWindowPoints(NULL, dlg, (POINT *)&dropped, 2);
            if (dropped.bottom > rect.bottom) rect.bottom = dropped.bottom;
        }
        SetWindowPos(control, NULL, 0, 0, right - rect.left, rect.bottom - rect.top,
                     SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
    }
}

/* The stock list is owner drawn and single selection, and neither style can be
 * changed on a live control. Replace it with a plain list in the same place. */
static BOOL pb_replace_list(PICKER *s)
{
    HWND old = GetDlgItem(s->dlg, lst1), list;
    LONG_PTR style;
    RECT rect;
    if (!old) return TRUE;
    pb_client_rect(s->dlg, old, &rect);
    style = GetWindowLongPtrW(old, GWL_STYLE) & ~(LONG_PTR)(LBS_OWNERDRAWFIXED | LBS_OWNERDRAWVARIABLE);
    if (s->ofn->Flags & OFN_ALLOWMULTISELECT) style |= LBS_EXTENDEDSEL;
    list = CreateWindowExW((DWORD)GetWindowLongPtrW(old, GWL_EXSTYLE), L"ListBox", NULL, (DWORD)style,
                           rect.left, rect.top, rect.right - rect.left, rect.bottom - rect.top,
                           s->dlg, (HMENU)(ULONG_PTR)lst1, COMDLG32_hInstance, NULL);
    if (!list) return FALSE;
    SendMessageW(list, WM_SETFONT, SendMessageW(old, WM_GETFONT, 0, 0), FALSE);
    SetWindowPos(list, old, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    DestroyWindow(old);
    return TRUE;
}

static void pb_init_filters(PICKER *s)
{
    HWND combo = GetDlgItem(s->dlg, cmb1);
    const WCHAR *description;
    DWORD count = 0, ordinal;
    LRESULT index;

    while (pb_pair(s->filters, count, NULL)) count++;
    s->filter = s->ofn->nFilterIndex;
    if (s->filter > count) s->filter = s->custom ? 0 : 1;
    if (!s->filter && !s->custom) s->filter = 1;
    if (!count && !s->custom) s->filter = 0;
    s->ofn->nFilterIndex = s->filter;
    if (!combo) return;
    for (ordinal = s->custom ? 0 : 1; ordinal <= count; ordinal++)
    {
        if (ordinal) pb_pair(s->filters, ordinal - 1, &description);
        else pb_pair(s->custom, 0, &description);
        index = SendMessageW(combo, CB_ADDSTRING, 0, (LPARAM)description);
        if (index < 0) break;
        SendMessageW(combo, CB_SETITEMDATA, index, ordinal);
        if (ordinal == s->filter) SendMessageW(combo, CB_SETCURSEL, index, 0);
    }
    if (!count && !s->custom) EnableWindow(combo, FALSE);
}

static const DLGTEMPLATE *pb_app_template(PICKER *s, HINSTANCE *instance)
{
    const OPENFILENAMEW *ofn = s->ofn;
    const DLGTEMPLATE *template;
    HGLOBAL loaded = ofn->hInstance;

    *instance = COMDLG32_hInstance;
    if (!(ofn->Flags & OFN_ENABLETEMPLATEHANDLE))
    {
        HRSRC found = s->ansi
            ? FindResourceA(ofn->hInstance, (LPCSTR)ofn->lpTemplateName, (LPCSTR)RT_DIALOG)
            : FindResourceW(ofn->hInstance, ofn->lpTemplateName, (LPCWSTR)RT_DIALOG);
        *instance = ofn->hInstance;
        if (!found)
        {
            s->error = CDERR_FINDRESFAILURE;
            return NULL;
        }
        loaded = LoadResource(ofn->hInstance, found);
    }
    template = loaded ? LockResource(loaded) : NULL;
    if (!template) s->error = CDERR_LOADRESFAILURE;
    return template;
}

static const DLGTEMPLATE *pb_stock_template(PICKER *s)
{
    const DLGTEMPLATE *template;
    HGLOBAL loaded;
    HRSRC found = FindResourceW(COMDLG32_hInstance, s->save ? L"SAVE_FILE" : L"OPEN_FILE", (LPCWSTR)RT_DIALOG);
    if (!found)
    {
        s->error = CDERR_FINDRESFAILURE;
        return NULL;
    }
    loaded = LoadResource(COMDLG32_hInstance, found);
    template = loaded ? LockResource(loaded) : NULL;
    if (!template) s->error = CDERR_LOADRESFAILURE;
    return template;
}

/* Lay the child behind the stock controls and grow the dialog around both. By
 * default the child's controls go below the stock ones. A stc32 control instead
 * marks where the stock controls go. */
static void pb_arrange(PICKER *s)
{
    HWND marker = GetDlgItem(s->child, stc32), control;
    RECT base, extra, box, rect;
    LONG dx = 0, dy, width, height;

    GetClientRect(s->dlg, &base);
    GetClientRect(s->child, &extra);
    SetRectEmpty(&box);
    dy = base.bottom;
    if (marker)
    {
        pb_client_rect(s->child, marker, &box);
        dx = max(0, base.right - (box.right - box.left));
        dy = max(0, base.bottom - (box.bottom - box.top));
        SetWindowPos(marker, NULL, 0, 0, box.right - box.left + dx, box.bottom - box.top + dy,
                     SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
        for (control = GetWindow(s->dlg, GW_CHILD); control; control = GetWindow(control, GW_HWNDNEXT))
        {
            if (control == s->child) continue;
            pb_client_rect(s->dlg, control, &rect);
            SetWindowPos(control, NULL, rect.left + box.left, rect.top + box.top, 0, 0,
                         SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
    }
    for (control = GetWindow(s->child, GW_CHILD); control; control = GetWindow(control, GW_HWNDNEXT))
    {
        if (control == marker) continue;
        pb_client_rect(s->child, control, &rect);
        SetWindowPos(control, NULL, rect.left + (marker && rect.left >= box.right ? dx : 0),
                     rect.top + (rect.top >= box.bottom ? dy : 0), 0, 0,
                     SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }
    width = max(base.right, extra.right + dx);
    height = extra.bottom + dy;

    GetWindowRect(s->dlg, &rect);
    SetWindowPos(s->dlg, NULL, 0, 0, rect.right - rect.left + width - base.right,
                 rect.bottom - rect.top + height - base.bottom,
                 SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
    SetWindowLongPtrW(s->child, GWL_STYLE, GetWindowLongPtrW(s->child, GWL_STYLE) | WS_CLIPSIBLINGS);
    SetWindowPos(s->child, HWND_BOTTOM, 0, 0, width, height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
    SendMessageW(s->dlg, DM_REPOSITION, 0, 0);
}

static INT_PTR CALLBACK pb_child_proc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
{
    return FALSE;
}

/* The Explorer ABI: the hook is the dialog procedure of a child dialog made from
 * the application's template, or of an empty child if it has none. */
static BOOL pb_attach_child(PICKER *s)
{
    static const DECLSPEC_ALIGN(4) struct { DLGTEMPLATE dialog; WORD menu, class, title; } empty =
        { { WS_CHILD | WS_CLIPSIBLINGS | WS_VISIBLE | DS_CONTROL | DS_3DLOOK } };
    DLGPROC proc = s->hook ? (DLGPROC)s->hook : pb_child_proc;
    const DLGTEMPLATE *template = &empty.dialog;
    HINSTANCE instance = COMDLG32_hInstance;

    if ((s->ofn->Flags & PB_TEMPLATE) && !(template = pb_app_template(s, &instance))) return FALSE;
    s->child = s->ansi
        ? CreateDialogIndirectParamA(instance, template, s->dlg, proc, (LPARAM)s->ofn)
        : CreateDialogIndirectParamW(instance, template, s->dlg, proc, (LPARAM)s->ofn);
    if (!s->child)
    {
        s->error = CDERR_DIALOGFAILURE;
        return FALSE;
    }
    pb_arrange(s);
    pb_notify(s, CDN_INITDONE);
    pb_notify(s, CDN_FOLDERCHANGE);
    return TRUE;
}

static INT_PTR pb_init(PICKER *s, HWND dlg, WPARAM focus)
{
    const OPENFILENAMEW *ofn = s->ofn;
    const BOOL stock = s->explorer || !(ofn->Flags & PB_TEMPLATE);

    s->dlg = dlg;
    s->opened = TRUE;
    if (!SetPropW(dlg, PB_PROP, s))
    {
        pb_finish(s, FALSE, CDERR_INITIALIZATION);
        return FALSE;
    }
    if (ofn->lpstrTitle && s->ansi) SetWindowTextA(dlg, (LPCSTR)ofn->lpstrTitle);
    else if (ofn->lpstrTitle) SetWindowTextW(dlg, ofn->lpstrTitle);
    if (stock) pb_strip_navigation(dlg);
    if (!pb_replace_list(s))
    {
        pb_finish(s, FALSE, CDERR_INITIALIZATION);
        return FALSE;
    }
    SendDlgItemMessageW(dlg, edt1, EM_LIMITTEXT, PB_EDIT_MAX - 1, 0);
    SetDlgItemTextW(dlg, edt1, s->edit);        /* set by pb_initial_name */
    if (!wcschr(s->edit, '"') && wcspbrk(s->edit, L"*?") && lstrlenW(s->edit) < (int)PB_COUNT(s->typed))
        lstrcpyW(s->typed, s->edit);
    CheckDlgButton(dlg, chx1, (ofn->Flags & OFN_READONLY) ? BST_CHECKED : BST_UNCHECKED);
    if (ofn->Flags & OFN_HIDEREADONLY) pb_hide(GetDlgItem(dlg, chx1));
    if (!(ofn->Flags & OFN_SHOWHELP)) pb_hide(GetDlgItem(dlg, pshHelp));
    pb_init_filters(s);
    pb_fill_list(s);

    if (s->legacy) return s->hook(dlg, WM_INITDIALOG, focus, (LPARAM)ofn);
    if (s->explorer && (s->hook || (ofn->Flags & PB_TEMPLATE)) && !pb_attach_child(s))
    {
        pb_finish(s, FALSE, s->error);
        return FALSE;
    }
    return TRUE;
}

static INT_PTR CALLBACK pb_dialog(HWND dlg, UINT msg, WPARAM wp, LPARAM lp)
{
    PICKER *s;
    INT_PTR handled = FALSE;
    LRESULT result;

    if (msg == WM_INITDIALOG) return pb_init((PICKER *)lp, dlg, wp);
    if (!(s = GetPropW(dlg, PB_PROP))) return FALSE;
    if (s->legacy) handled = s->hook(dlg, msg, wp, lp);
    if (msg == WM_NCDESTROY)
    {
        RemovePropW(dlg, PB_PROP);
        s->dlg = s->child = NULL;
        s->done = TRUE;
        return handled;
    }
    if (handled) return handled;

    if (msg >= CDM_FIRST && msg <= CDM_LAST && s->explorer && pb_request(s, msg, wp, lp, &result))
    {
        SetWindowLongPtrW(dlg, DWLP_MSGRESULT, result);
        return TRUE;
    }
    if (msg != WM_COMMAND) return FALSE;
    switch (LOWORD(wp))
    {
    case IDOK:
        pb_accept(s);
        return TRUE;
    case IDCANCEL:
    case IDABORT:
        pb_finish(s, FALSE, 0);
        return TRUE;
    case pshHelp:
        pb_help(s);
        return TRUE;
    case lst1:
        if (HIWORD(wp) == LBN_SELCHANGE) pb_select(s);
        else if (HIWORD(wp) == LBN_DBLCLK) pb_accept(s);
        return TRUE;
    case cmb1:
        if (HIWORD(wp) == CBN_SELCHANGE) pb_change_type(s);
        return TRUE;
    }
    return FALSE;
}

/* ---- Entry ---- */

/* Put the last component of the caller's initial name in s->edit. It is only a
 * suggestion for pb_show, checked like typed text, and is never sent to a chooser. */
static DWORD pb_initial_name(PICKER *s)
{
    const OPENFILENAMEW *ofn = s->ofn;
    DWORD limit = min(ofn->nMaxFile, PB_INITIAL_MAX), units;
    WCHAR *copy, *name, *p;

    if (!ofn->lpstrFile) return 0;
    if (!limit) return FNERR_BUFFERTOOSMALL;
    units = pb_span(s, ofn->lpstrFile, limit);
    if (units == limit) return FNERR_INVALIDFILENAME;   /* unterminated */
    if (!(copy = pb_widen(s, ofn->lpstrFile, units))) return CDERR_MEMALLOCFAILURE;
    for (name = p = copy; *p; p++)
        if (*p == '\\' || *p == '/' || *p == ':') name = p + 1;
    if (lstrlenW(name) < PB_EDIT_MAX) lstrcpyW(s->edit, name);
    heap_free(copy);
    return 0;
}

static DWORD pb_copy_inputs(PICKER *s)
{
    const OPENFILENAMEW *ofn = s->ofn;
    DWORD first, second, limit;

    if (ofn->lpstrFilter)
    {
        DWORD units = 0, span;
        while ((span = pb_span(s, pb_at(s, ofn->lpstrFilter, units), 0x7fffffff))) units += span + 1;
        if (!(s->filters = pb_widen(s, ofn->lpstrFilter, units))) return CDERR_MEMALLOCFAILURE;
    }
    /* One pair, in a buffer that may instead be empty and waiting for output. */
    if (ofn->lpstrCustomFilter && (limit = ofn->nMaxCustFilter))
    {
        first = pb_span(s, ofn->lpstrCustomFilter, limit);
        if (first && first + 1 < limit)
        {
            limit -= first + 1;
            second = pb_span(s, pb_at(s, ofn->lpstrCustomFilter, first + 1), limit);
            if (second && second < limit &&
                !(s->custom = pb_widen(s, ofn->lpstrCustomFilter, first + 1 + second)))
                return CDERR_MEMALLOCFAILURE;
        }
    }
    if (ofn->lpstrDefExt &&
        !(s->defext = pb_widen(s, ofn->lpstrDefExt, pb_span(s, ofn->lpstrDefExt, PB_ALIAS_MAX))))
        return CDERR_MEMALLOCFAILURE;
    return pb_initial_name(s);
}

/* The dialog over existing grants, for a Picker without a chooser. */
static BOOL pb_show(PICKER *s)
{
    OPENFILENAMEW *ofn = s->ofn;
    const DLGTEMPLATE *template;
    HINSTANCE instance = COMDLG32_hInstance;
    INT_PTR ended;

    template = !s->explorer && (ofn->Flags & PB_TEMPLATE) ? pb_app_template(s, &instance)
                                                          : pb_stock_template(s);
    if (!template) return FALSE;
    ended = s->ansi
        ? DialogBoxIndirectParamA(instance, template, ofn->hwndOwner, pb_dialog, (LPARAM)s)
        : DialogBoxIndirectParamW(instance, template, ofn->hwndOwner, pb_dialog, (LPARAM)s);
    if (!s->opened || ended == -1)
    {
        if (!s->error) s->error = CDERR_DIALOGFAILURE;
        return FALSE;
    }
    /* A hook that ends the dialog itself has not accepted a selection. */
    if (!s->accepted) return FALSE;

    /* The windows and their hooks are gone. Decide on the private copy. */
    s->error = pb_recheck(s) ? pb_publish(s) : FNERR_INVALIDFILENAME;
    if (s->error)
    {
        if (s->error != FNERR_BUFFERTOOSMALL) pb_empty(s, ofn->lpstrFile, ofn->nMaxFile);
        return FALSE;
    }
    pb_save_custom(s);
    return TRUE;
}

/* One request, never repeated. A caller with a hook or template only queries for
 * a chooser, so that refusing it cannot follow an approval. */
static BOOL pb_choose(PICKER *s)
{
    OPENFILENAMEW *ofn = s->ofn;
    const BOOL custom = s->hook || (ofn->Flags & PB_TEMPLATE);
    const ULONG status = (ULONG)(custom ? RbtChoose(s->save ? 1 : 0, NULL, 0)
                                        : RbtChoose(s->save ? 1 : 0, s->names[0], PB_ALIAS_MAX));

    if (status == PB_NO_CHOOSER) return pb_show(s);
    if (!custom && status == PB_CANCELLED) return FALSE;
    if (custom || status)
    {
        s->error = CDERR_DIALOGFAILURE;
        return FALSE;
    }
    s->count = 1;
    pb_result_flags(s, FALSE);
    s->error = pb_publish(s);
    if (s->error && s->error != FNERR_BUFFERTOOSMALL) pb_empty(s, ofn->lpstrFile, ofn->nMaxFile);
    return !s->error;
}

static BOOL pb_run(OPENFILENAMEW *ofn, BOOL ansi, BOOL save)
{
    PICKER *s;
    DWORD error;
    BOOL ok = FALSE;

    COMDLG32_SetCommDlgExtendedError(0);
    if (!ofn)
    {
        COMDLG32_SetCommDlgExtendedError(CDERR_INITIALIZATION);
        return FALSE;
    }
    /* The NT4 structure ends before pvReserved; nothing here reads past it. The
     * A and W structures differ only in what their pointers address. */
    if (ofn->lStructSize != sizeof(OPENFILENAMEW) && ofn->lStructSize != OPENFILENAME_SIZE_VERSION_400W)
    {
        COMDLG32_SetCommDlgExtendedError(CDERR_STRUCTSIZE);
        return FALSE;
    }
    if ((ofn->Flags & OFN_ENABLEHOOK) && !ofn->lpfnHook)
    {
        COMDLG32_SetCommDlgExtendedError(CDERR_NOHOOK);
        return FALSE;
    }
    if (!(s = heap_alloc_zero(sizeof(*s))))
    {
        COMDLG32_SetCommDlgExtendedError(CDERR_MEMALLOCFAILURE);
        return FALSE;
    }
    s->ofn = ofn;
    s->ansi = ansi;
    s->save = save;
    s->explorer = (ofn->Flags & OFN_EXPLORER) != 0;
    s->hook = (ofn->Flags & OFN_ENABLEHOOK) ? ofn->lpfnHook : NULL;
    s->legacy = s->hook && !s->explorer;
    if (!save && (ofn->Flags & OFN_FILEMUSTEXIST)) ofn->Flags |= OFN_PATHMUSTEXIST;

    s->error = pb_copy_inputs(s);
    if (!s->error) ok = pb_choose(s);
    error = ok ? 0 : s->error;
    heap_free(s->filters);
    heap_free(s->custom);
    heap_free(s->defext);
    heap_free(s);
    /* Last, because a hook may have run another common dialog on this thread. */
    COMDLG32_SetCommDlgExtendedError(error);
    return ok;
}

BOOL WINAPI GetOpenFileNameA(LPOPENFILENAMEA ofn)
{
    return pb_run((OPENFILENAMEW *)ofn, TRUE, FALSE);
}

BOOL WINAPI GetOpenFileNameW(LPOPENFILENAMEW ofn)
{
    return pb_run(ofn, FALSE, FALSE);
}

BOOL WINAPI GetSaveFileNameA(LPOPENFILENAMEA ofn)
{
    return pb_run((OPENFILENAMEW *)ofn, TRUE, TRUE);
}

BOOL WINAPI GetSaveFileNameW(LPOPENFILENAMEW ofn)
{
    return pb_run(ofn, FALSE, TRUE);
}
