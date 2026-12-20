#!/usr/bin/env bash
# No out-of-process shell on the hosted desktop. Use Comdlg32's directory
# list for single files, retaining its Explorer child template and hook ABI.
set -euo pipefail
dialogs=$1/dll/win32/comdlg32
(cd "$dialogs" && sha256sum -c --quiet - <<'EOF'
1f19c7c55329d1b8f5d65b190b9004755f857fa52cfc2673f182491389a9e3ec  filedlg.c
5f1df0e79a036176d34e6530c8bea3bd34f789e09d2e13a237f7368160b4e4d0  filedlg31.c
EOF
)
# A custom Explorer template is an extra child, not a replacement for
# OPEN_FILE or SAVE_FILE. The native template loader and layout code don't
# require COM. The multi-select result encoding still needs the shell view.
sed '4709,4710c\    return !(flags \& OFN_EXPLORER) || !(flags \& OFN_ALLOWMULTISELECT);' \
    "$dialogs/filedlg.c" > filedlg.c.new
cat >> filedlg.c.new <<'EOF'

BOOL RbtAttachTemplate(HWND hwnd, FileOpenDlgInfos *info)
{
    RECT client;
    HWND child;
    if (!SetPropW(hwnd, L"FileOpenDlgInfos", info)) return FALSE;
    child = CreateTemplateDialog(info, hwnd);
    if (!child) return FALSE;
    info->DlgInfos.hwndCustomDlg = child;
    /* The classic resource puts Help beside the list. Do not subtract
     * the Explorer resource's bottom button row from its height. */
    ArrangeCtrlPositions(child, hwnd, FALSE);
    GetClientRect(hwnd, &client);
    SetWindowPos(child, HWND_BOTTOM, 0, 0, client.right, client.bottom,
                 SWP_NOACTIVATE | SWP_SHOWWINDOW);
    SendCustomDlgNotificationMessage(hwnd, CDN_INITDONE);
    SendCustomDlgNotificationMessage(hwnd, CDN_FOLDERCHANGE);
    return TRUE;
}

BOOL RbtAcceptTemplate(HWND hwnd)
{
    return FILEDLG95_SendFileOK(hwnd, get_filedlg_infoptr(hwnd));
}
EOF

sed -f - "$dialogs/filedlg31.c" > filedlg31.c.new <<'SED'
41a\
#include "filedlgbrowser.h"\
extern BOOL RbtAttachTemplate(HWND, FileOpenDlgInfos *);\
extern BOOL RbtAcceptTemplate(HWND);\
static LRESULT CALLBACK RbtFileList(HWND, UINT, WPARAM, LPARAM, UINT_PTR, DWORD_PTR);
60a\
    FileOpenDlgInfos custom;
185,186c\
    GetDlgItemTextW(hWnd, edt1, buffer, ARRAY_SIZE(buffer));\
    if (!wcschr(buffer, L'*') && !wcschr(buffer, L'?'))\
        lstrcpynW(buffer, FD31_GetFileType(ofn->lpstrCustomFilter,\
                  ofn->lpstrFilter, ofn->nFilterIndex - 1), BUFFILE);
328s/static void/static BOOL/
344,346c\
    if (lenstr2 + lstrlenW(tmpstr) >= BUFFILE) return FALSE;\
    lstrcpyW(tmpstr2 + lenstr2, tmpstr);\
    if (!ofnW->lpstrFile) return TRUE;\
    if (lstrlenW(tmpstr2) >= ofnW->nMaxFile || (ofnA &&\
        WideCharToMultiByte(CP_ACP, 0, tmpstr2, -1, NULL, 0, NULL, NULL) > ofnA->nMaxFile))\
        return FALSE;
379i\
    return TRUE;
385,403c\
static void FD31_UpdateFileTitle(const FD31_DATA *lfs, LPCWSTR filename)\
{\
    LPOPENFILENAMEW ofn = lfs->ofnW;\
    if (!ofn->lpstrFileTitle || !ofn->nMaxFileTitle) return;\
    lstrcpynW(ofn->lpstrFileTitle, filename, ofn->nMaxFileTitle);\
    if (lfs->ofnA && !WideCharToMultiByte(CP_ACP, 0, ofn->lpstrFileTitle, -1,\
            lfs->ofnA->lpstrFileTitle, lfs->ofnA->nMaxFileTitle, NULL, NULL))\
        lfs->ofnA->lpstrFileTitle[0] = 0;\
}
514i\
    if (pstr2 - path >= BUFFILE - 1) return FALSE;
573c\
    if (!internalUse && !(ofnW->Flags & OFN_NOVALIDATE)) {\
        LPCWSTR ext = ofnW->lpstrDefExt;\
        int len = lstrlenW(filename);\
        WCHAR message[256];\
        if (!len) return FALSE;\
        if (ext && *ext && !*PathFindExtensionW(filename)) {\
            if (len + 1 + lstrlenW(ext) >= BUFFILE) return FALSE;\
            filename[len] = L'.';\
            lstrcpyW(filename + len + 1, ext);\
            if (lfs->open && !PathFileExistsW(filename)) filename[len] = 0;\
        }\
        if ((ofnW->Flags & OFN_FILEMUSTEXIST) && !PathFileExistsW(filename)) {\
            LoadStringW(COMDLG32_hInstance, IDS_FILENOTEXISTING, message, ARRAY_SIZE(message));\
            MessageBoxW(hWnd, message, ofnW->lpstrTitle, MB_OK | MB_ICONEXCLAMATION);\
            return FALSE;\
        }\
        if (!lfs->open && (ofnW->Flags & OFN_OVERWRITEPROMPT) && PathFileExistsW(filename)) {\
            LoadStringW(COMDLG32_hInstance, IDS_OVERWRITEFILE, message, ARRAY_SIZE(message));\
            if (MessageBoxW(hWnd, message, ofnW->lpstrTitle, MB_YESNO | MB_ICONEXCLAMATION) != IDYES)\
                return FALSE;\
        }\
    }\
    if (!FD31_UpdateResult(lfs, filename)) {\
        COMDLG32_SetCommDlgExtendedError(FNERR_BUFFERTOOSMALL);\
        EndDialog(hWnd, FALSE);\
        return FALSE;\
    }
585c\
    FD31_UpdateFileTitle(lfs, filename);
586i\
    if (lfs->custom.ofnInfos && !RbtAcceptTemplate(hWnd)) return FALSE;
792c\
    ofnW->lpstrDefExt = ofnA->lpstrDefExt ? FD31_DupToW(ofnA->lpstrDefExt, lstrlenA(ofnA->lpstrDefExt) + 1) : NULL;
823a\
    heap_free((void *)ofnW->lpstrDefExt);
862s/if (/if (!(ofnW->Flags \& OFN_EXPLORER) \&\& /
870s/if (/if (!(ofnW->Flags \& OFN_EXPLORER) \&\& /
944i\
    if ((lfs->ofnW->Flags & OFN_EXPLORER) && (lfs->hook ||\
        (lfs->ofnW->Flags & (OFN_ENABLETEMPLATE | OFN_ENABLETEMPLATEHANDLE)))) {\
        lfs->hook = FALSE;\
        lfs->custom.ofnInfos = (LPOPENFILENAMEW)lParam;\
        lfs->custom.unicode = IsUnicode;\
        lfs->custom.HookMsg.fileokstring = RegisterWindowMessageA(FILEOKSTRINGA);\
    }
973s/SetWindowTextW/if (ofn->lpstrTitle) SetWindowTextW/
974i\
  SetWindowSubclass(GetDlgItem(hWnd, lst1), RbtFileList, 0, (DWORD_PTR)lfs);
1070i\
  if (lfs->custom.ofnInfos && !RbtAttachTemplate(hWnd, &lfs->custom)) {\
      EndDialog(hWnd, FALSE);\
      return FALSE;\
  }
1114i\
    case WM_NCDESTROY:\
        RemovePropW(hWnd, L"FileOpenDlgInfos");\
        break;
SED

# The classic list is not a shell view. Keep its selection/activation
# semantics; route file operations to the same Win32 APIs as the clients.
cat >> filedlg31.c.new <<'EOF'

static LRESULT CALLBACK RbtFileList(HWND list, UINT msg, WPARAM wp, LPARAM lp,
                                    UINT_PTR id, DWORD_PTR data)
{
    const FD31_DATA *lfs = (const FD31_DATA *)data;
    HWND dialog = lfs->hwnd;
    if (msg == WM_NCDESTROY)
        RemoveWindowSubclass(list, RbtFileList, id);
    if (msg == WM_KEYDOWN && (wp == VK_DELETE || (wp == 'C' && GetKeyState(VK_CONTROL) < 0))) {
        WCHAR name[BUFFILE], path[BUFFILE], question[BUFFILE + 64];
        LRESULT index = SendMessageW(list, LB_GETCURSEL, 0, 0);
        DWORD len;
        if (index == LB_ERR || SendMessageW(list, LB_GETTEXTLEN, index, 0) >= BUFFILE ||
            SendMessageW(list, LB_GETTEXT, index, (LPARAM)name) <= 0) return 0;
        if (wp == 'C') {
            HWND edit = GetDlgItem(dialog, edt1);
            SetWindowTextW(edit, name);
            SendMessageW(edit, EM_SETSEL, 0, -1);
            SendMessageW(edit, WM_COPY, 0, 0);
            return 0;
        }
        /* Resolve before the modal loop, and never delete text typed in edt1. */
        len = GetFullPathNameW(name, ARRAY_SIZE(path), path, NULL);
        if (!len || len >= ARRAY_SIZE(path)) return 0;
        wsprintfW(question, L"Permanently delete %s?", path);
        if (MessageBoxW(dialog, question, L"Delete File",
                        MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2) == IDYES) {
            if (DeleteFileW(path)) {
                SetDlgItemTextW(dialog, edt1, L"");
                FD31_ScanDir(lfs->ofnW, dialog, L"");
            } else {
                wsprintfW(question, L"Cannot delete %s (error %lu).", path, GetLastError());
                MessageBoxW(dialog, question, L"Delete File", MB_OK | MB_ICONERROR);
            }
        }
        return 0;
    }
    return DefSubclassProc(list, msg, wp, lp);
}
EOF
