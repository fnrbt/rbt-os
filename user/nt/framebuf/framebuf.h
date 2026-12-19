#ifndef FSC_FRAMEBUF_DDI_H
#define FSC_FRAMEBUF_DDI_H

#include <stddef.h>
#include <stdint.h>
#include <string.h>

/* Source-level shim: the units and the engine are built together in one process. */
#define IN
#define APIENTRY
#define FALSE 0
#define TRUE 1

typedef void VOID, *PVOID, *HANDLE, *DHPDEV, *HPALETTE;
typedef int32_t LONG, BOOL;
typedef uint32_t ULONG, DWORD, FLONG, *PULONG, *PDWORD;
typedef uint16_t USHORT;
typedef uint8_t BYTE, BOOLEAN, *PBYTE;
typedef uintptr_t ULONG_PTR;
typedef struct fb_host *HDEV;
typedef struct fb_bitmap *HSURF, *HBITMAP;
typedef struct { LONG cx, cy; } SIZEL;
typedef struct { BYTE peRed, peGreen, peBlue, peFlags; } PALETTEENTRY, *PPALETTEENTRY;

typedef struct {
    HANDLE hDriver;
    HDEV hDevEng;
    HSURF hSurfEng;
    ULONG ModeIndex, ScreenWidth, ScreenHeight, ScreenDelta;
    BYTE BitsPerPixel;
    ULONG RedMask, GreenMask, BlueMask;
    BYTE PaletteShift;
    PVOID ScreenPtr;
    HPALETTE DefaultPalette;
    PPALETTEENTRY PaletteEntries;
    DWORD iDitherFormat;
} PDEV, *PPDEV;

typedef struct { PVOID RequestedVirtualAddress; } VIDEO_MEMORY;
typedef struct {
    PVOID VideoRamBase;
    ULONG VideoRamLength;
    PVOID FrameBufferBase;
    ULONG FrameBufferLength;
} VIDEO_MEMORY_INFORMATION;
typedef struct { BYTE Red, Green, Blue, Unused; } VIDEO_CLUTDATA;
typedef struct {
    USHORT NumEntries, FirstEntry;
    union { VIDEO_CLUTDATA RgbArray; ULONG RgbLong; } LookupTable[1];
} VIDEO_CLUT, *PVIDEO_CLUT;

#define FILE_DEVICE_VIDEO 35u
#define VIDEO_BUFFERED_IOCTL(function) ((FILE_DEVICE_VIDEO << 16) | ((function) << 2))
#define IOCTL_VIDEO_SET_CURRENT_MODE    VIDEO_BUFFERED_IOCTL(0x103u)
#define IOCTL_VIDEO_RESET_DEVICE        VIDEO_BUFFERED_IOCTL(0x104u)
#define IOCTL_VIDEO_SET_COLOR_REGISTERS VIDEO_BUFFERED_IOCTL(0x107u)
#define IOCTL_VIDEO_MAP_VIDEO_MEMORY    VIDEO_BUFFERED_IOCTL(0x116u)
#define IOCTL_VIDEO_UNMAP_VIDEO_MEMORY  VIDEO_BUFFERED_IOCTL(0x117u)

#define BMF_8BPP    3u
#define BMF_16BPP   4u
#define BMF_24BPP   5u
#define BMF_32BPP   6u
#define BMF_TOPDOWN 0x0001u

DWORD APIENTRY EngDeviceIoControl(HANDLE, DWORD, PVOID, DWORD, PVOID, DWORD, PDWORD);
HBITMAP APIENTRY EngCreateBitmap(SIZEL, LONG, ULONG, ULONG, PVOID);
BOOL APIENTRY EngAssociateSurface(HSURF, HDEV, FLONG);
BOOL APIENTRY EngDeleteSurface(HSURF);
PVOID APIENTRY EngAllocMem(ULONG, ULONG, ULONG);
VOID APIENTRY EngFreeMem(PVOID);

/* Types and declarations for the other palette.c sections, not linked here. */
#define PAL_INDEXED 1u
#define PAL_BITFIELDS 2u
#define ALLOC_TAG 'FUBF'
typedef struct { HPALETTE hpalDefault; } DEVINFO, *PDEVINFO;
typedef struct _PALOBJ PALOBJ;
HPALETTE APIENTRY EngCreatePalette(ULONG, ULONG, PULONG, ULONG, ULONG, ULONG);
ULONG APIENTRY PALOBJ_cGetColors(PALOBJ *, ULONG, ULONG, PULONG);
BOOL APIENTRY IntSetPalette(DHPDEV, PPALETTEENTRY, ULONG, ULONG);

HSURF APIENTRY DrvEnableSurface(DHPDEV);
VOID APIENTRY DrvDisableSurface(DHPDEV);
BOOL APIENTRY DrvAssertMode(DHPDEV, BOOL);

#endif
