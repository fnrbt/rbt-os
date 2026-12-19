#ifndef RBT_WIN_DIB_H
#define RBT_WIN_DIB_H

#include <windows.h>

// As in the framebuf host proof, the isolated DIB unit only sees these fields.
typedef struct { PVOID pvScan0; LONG lDelta; } SURFOBJ;

VOID FASTCALL RECTL_vMakeWellOrdered(RECTL *rect);
BOOLEAN DIB_32BPP_ColorFill(SURFOBJ *surface, RECTL *rect, ULONG pixel);

#endif
