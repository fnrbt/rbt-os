#!/usr/bin/env bash
# Surgical DWM-style rootless window surface redirection hooks for win32k.
set -euo pipefail
ntuser=$1/win32ss/user/ntuser
(cd "$ntuser" && sha256sum -c --quiet - <<'EOF'
612a7689d0006259bae917f78cdbc05515c9c82e7fdbb9e9ca08e7284c2cf1cb  vis.c
172fe274c048b797470184191f57198ef1107f5ba1963e004c259f842bdadd14  windc.c
894311ee6b2348ca1e513072810e66e0eb591019ae77b13cbcb561f732269504  winpos.c
7ba1600c1e537b7ec76302535f8cbb82b517810a9d6395b931d091403bcc0c13  window.c
EOF
)

sed -f - "$ntuser/vis.c" > vis.c.new <<'SED'
9a\
#include "rootless.h"
20a\
   PWND RootlessTop = NULL;\
   PSURFACE RootlessSurface = NULL;\
   BOOLEAN IsRootless;
26a\
   IsRootless = RbtRootlessLookupSurface(Wnd, &RootlessTop, &RootlessSurface);
47a\
      if (IsRootless && PreviousWindow == RootlessTop)\
      {\
         break;\
      }\

SED

sed -f - "$ntuser/windc.c" > windc.c.new <<'SED'
9a\
#include "rootless.h"
150a\
  PWND TopLevel = NULL;
161a\
      if (RbtRootlessRedirectDC(hDC, Window, &TopLevel) && TopLevel)\
      {\
         rect.left   -= TopLevel->rcWindow.left;\
         rect.top    -= TopLevel->rcWindow.top;\
         rect.right  -= TopLevel->rcWindow.left;\
         rect.bottom -= TopLevel->rcWindow.top;\
      }
162a\
  else\
  {\
      RbtRootlessRestoreDC(hDC, NULL, FALSE);\
  }
196a\
   PWND RootlessTop = NULL;\
   PSURFACE RootlessSurface = NULL;\
   BOOLEAN IsRootless = (Window && RbtRootlessLookupSurface(Window, &RootlessTop, &RootlessSurface) && RootlessTop);
267i\
   if (IsRootless && RgnVisible)\
   {\
      REGION_bOffsetRgn(RgnVisible, -RootlessTop->rcWindow.left, -RootlessTop->rcWindow.top);\
   }
297a\
   if (RbtRootlessIsEnabled())\
   {\
      if (dce->DCXFlags & DCX_CACHE)\
         RbtRootlessRestoreDC(dce->hDC, dce->pwndOrg, TRUE);\
      else\
         RbtRootlessMarkDirty(dce->pwndOrg, NULL);\
   }\

663a\
  RbtRootlessRestoreDC(pdce->hDC, NULL, FALSE);
860,873c\
            PWND RootlessTop = NULL;\
            PSURFACE RootlessSurface = NULL;\
            LONG OrigX, OrigY;\
            if (pDCE->DCXFlags & DCX_WINDOW)\
            {\
               OrigX = CurrentWindow->rcWindow.left;\
               OrigY = CurrentWindow->rcWindow.top;\
            }\
            else\
            {\
               OrigX = CurrentWindow->rcClient.left;\
               OrigY = CurrentWindow->rcClient.top;\
            }\
            if (RbtRootlessLookupSurface(CurrentWindow, &RootlessTop, &RootlessSurface) && RootlessTop)\
            {\
               OrigX -= RootlessTop->rcWindow.left;\
               OrigY -= RootlessTop->rcWindow.top;\
            }\
            DeltaX = OrigX - dc->ptlDCOrig.x;\
            DeltaY = OrigY - dc->ptlDCOrig.y;\
            dc->ptlDCOrig.x = OrigX;\
            dc->ptlDCOrig.y = OrigY;
905,914c\
      if (Dce->hDC == hDc)\
      {\
         if (Dce->DCXFlags & DCX_INDESTROY)\
            Ret = NULL;\
         else\
            Ret = Dce->hwndCurrent ? Dce->hwndCurrent : IntGetDesktopWindow();\
         return Ret;\
      }\
  }\
  if (hDc && GreIsHandleValid(hDc))\
  {\
      PDC pdc = DC_LockDc(hDc);\
      if (pdc)\
      {\
          if (pdc->dctype != DCTYPE_MEMORY)\
              Ret = IntGetDesktopWindow();\
          DC_UnlockDc(pdc);\
      }\
      else\
      {\
          Ret = IntGetDesktopWindow();\
      }\
  }\
  return Ret;
SED

sed -f - "$ntuser/winpos.c" > winpos.c.new <<'SED'
9a\
#include "rootless.h"
2015a\
   if (RbtRootlessIsEnabled()) RbtRootlessSyncWindow(Window);
SED

sed -f - "$ntuser/window.c" > window.c.new <<'SED'
10a\
#include "rootless.h"
2982a\
   if (RbtRootlessIsEnabled()) RbtRootlessDestroyWindow(Window);
SED

ntgdi=$1/win32ss/gdi/ntgdi
(cd "$ntgdi" && sha256sum -c --quiet - <<'EOF'
e1b1db9f45dd3304b41865607d05311eb1a3a6baa0682ffb2f105ccb2d465b34  dclife.c
EOF
)
sed -f - "$ntgdi/dclife.c" > dclife.c.new <<'SED'
11a\
#include "rootless.h"
558c\
        if (pdcFirst->ppdev->pSurface != pdcFirst->dclevel.pSurface &&\
            !RbtRootlessIsRedirectedSurface(pdcFirst->BaseObject.hHmgr, pdcFirst->dclevel.pSurface))
589c\
        if (pdcSecond->ppdev->pSurface != pdcSecond->dclevel.pSurface &&\
            !RbtRootlessIsRedirectedSurface(pdcSecond->BaseObject.hHmgr, pdcSecond->dclevel.pSurface))
SED
