#ifndef FSC_FRAMEBUF_DIB_H
#define FSC_FRAMEBUF_DIB_H

#include "framebuf.h"

typedef struct { PVOID pvScan0; LONG lDelta; } SURFOBJ;
typedef struct { LONG left, top, right, bottom; } RECTL;

/* The unused DIB ColorFill section is discarded; the host bounds its own rect. */
VOID RECTL_vMakeWellOrdered(RECTL *);
VOID DIB_32BPP_HLine(SURFOBJ *, LONG x1, LONG x2, LONG y, ULONG pixel);

#endif
