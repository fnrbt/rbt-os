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
extern BOOL RbtAcceptTemplate(HWND);
60a\
    FileOpenDlgInfos custom;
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
