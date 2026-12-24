#ifndef RBT_ROOTLESS_H
#define RBT_ROOTLESS_H

#define RBT_ROOTLESS_MAX_WINDOWS      64
#define RBT_ROOTLESS_MAX_EVENTS       128
#define RBT_ROOTLESS_MAX_INPUT        64
#define RBT_ROOTLESS_MAX_DIM          4096
#define RBT_ROOTLESS_MAX_DC_REDIRECTS 128

#define RBT_ROOTLESS_ROLE_TOPLEVEL    1
#define RBT_ROOTLESS_ROLE_POPUP       2
#define RBT_ROOTLESS_ROLE_DIALOG      3

#define RBT_ROOTLESS_EVENT_CREATE     1
#define RBT_ROOTLESS_EVENT_RESIZE     2
#define RBT_ROOTLESS_EVENT_SHOW       3
#define RBT_ROOTLESS_EVENT_HIDE       4
#define RBT_ROOTLESS_EVENT_POPUP_POS  5
#define RBT_ROOTLESS_EVENT_PRESENT    6
#define RBT_ROOTLESS_EVENT_DESTROY    7

#define RBT_ROOTLESS_INPUT_MOUSE_MOVE  1
#define RBT_ROOTLESS_INPUT_MOUSE_DOWN  2
#define RBT_ROOTLESS_INPUT_MOUSE_UP    3
#define RBT_ROOTLESS_INPUT_MOUSE_WHEEL 4
#define RBT_ROOTLESS_INPUT_KEY_DOWN    5
#define RBT_ROOTLESS_INPUT_KEY_UP      6

#define RBT_ROOTLESS_COMMIT_NONE    0U
#define RBT_ROOTLESS_COMMIT_SYSVIEW 1U
#define RBT_ROOTLESS_COMMIT_SESSION 2U
#define RBT_ROOTLESS_COMMIT_POOL    3U

typedef struct _RBT_ROOTLESS_WINDOW
{
    ULONG SurfaceId;
    HWND Hwnd;
    PWND Wnd;
    PEPROCESS OwnerProcess;
    ULONG Role;
    HWND OwnerHwnd;
    ULONG OwnerSurfaceId;
    RECT ScreenRect;
    LONG RelX;
    LONG RelY;
    ULONG Width;
    ULONG Height;
    ULONG Stride;
    HBITMAP Bitmap;
    PSURFACE Surface;
    PVOID Bits;
    ULONG BitsBytes;
    ULONG CommitKind;
    PVOID CommitSection;
    PVOID CommittedBits;
    ULONG CommittedBytes;
    ULONG CommitSeq;
    LONG CropLeft;
    LONG CropTop;
    LONG CropRight;
    LONG CropBottom;
    BOOLEAN HasSsd;
    CHAR Title[32];
    BOOLEAN Visible;
    BOOLEAN Dirty;
    RECTL DirtyRect;
    ULONG ZOrder;
    BOOLEAN Active;
} RBT_ROOTLESS_WINDOW, *PRBT_ROOTLESS_WINDOW;

typedef struct _RBT_ROOTLESS_EVENT
{
    ULONG Type;
    ULONG SurfaceId;
    ULONG OwnerSurfaceId;
    ULONG Role;
    HWND Hwnd;
    HWND OwnerHwnd;
    RECT ScreenRect;
    LONG RelX;
    LONG RelY;
    ULONG Width;
    ULONG Height;
    ULONG Stride;
    RECTL DirtyRect;
    BOOLEAN Visible;
} RBT_ROOTLESS_EVENT, *PRBT_ROOTLESS_EVENT;

typedef struct _RBT_ROOTLESS_INPUT
{
    ULONG Type;
    ULONG SurfaceId;
    LONG X;
    LONG Y;
    LONG ScreenX;
    LONG ScreenY;
    ULONG Button;
    ULONG KeyCode;
    ULONG Flags;
    LONG WheelDelta;
} RBT_ROOTLESS_INPUT, *PRBT_ROOTLESS_INPUT;

VOID NTAPI RbtRootlessSetEnabled(BOOLEAN Enabled);
BOOLEAN NTAPI RbtRootlessIsEnabled(VOID);

PWND NTAPI RbtRootlessTopLevel(PWND Wnd);
BOOLEAN NTAPI RbtRootlessLookupSurface(PWND Wnd,
                                       PWND *OutTopLevel,
                                       PSURFACE *OutSurface);

BOOLEAN NTAPI RbtRootlessSyncWindow(PWND Wnd);
VOID NTAPI RbtRootlessDestroyWindow(PWND Wnd);
VOID NTAPI RbtRootlessMarkDirty(PWND Wnd, const RECTL *Rect);

BOOLEAN NTAPI RbtRootlessDequeueEvent(RBT_ROOTLESS_EVENT *OutEvent);
BOOLEAN NTAPI RbtRootlessInjectInput(ULONG SurfaceId,
                                     PEPROCESS ExpectedOwner,
                                     const RBT_ROOTLESS_INPUT *Ev);
BOOLEAN NTAPI RbtRootlessDequeueInput(RBT_ROOTLESS_INPUT *OutInput);

BOOLEAN NTAPI RbtRootlessRedirectDC(HDC hDC, PWND Wnd, PWND *OutTopLevel);
VOID NTAPI RbtRootlessRestoreDC(HDC hDC, PWND Wnd, BOOLEAN MarkDirty);
BOOLEAN NTAPI RbtRootlessIsRedirectedSurface(HDC hDC, PSURFACE Surface);

BOOLEAN NTAPI RbtRootlessSelfTest(VOID);

ULONG NTAPI RbtRootlessCompositeTo(PVOID DstBase,
                                   ULONG DstWidth,
                                   ULONG DstHeight,
                                   ULONG DstStride,
                                   ULONG BgColor);

#define RBT_ROOTLESS_FRAME_MAGIC 0x524C4632U /* "RLF2" */
#define RBT_ROOTLESS_MAX_PACKED  16

typedef struct _RBT_ROOTLESS_PACKED_WIN
{
    ULONG SurfaceId;
    ULONG OwnerSurfaceId;
    ULONG Role;
    ULONG ZOrder;
    LONG  X;
    LONG  Y;
    ULONG Width;
    ULONG Height;
    ULONG PixelOffset;
    ULONG Flags;
    ULONG CommitSeq;
    ULONG CropX;
    ULONG CropY;
    LONG  Win32X;
    LONG  Win32Y;
    ULONG Pad;
    CHAR  Title[32];
} RBT_ROOTLESS_PACKED_WIN;

typedef struct _RBT_ROOTLESS_FRAME_HEADER
{
    ULONG Magic;
    ULONG Count;
    ULONG VirtualWidth;
    ULONG VirtualHeight;
    ULONG Reserved[12];
    RBT_ROOTLESS_PACKED_WIN Windows[RBT_ROOTLESS_MAX_PACKED];
} RBT_ROOTLESS_FRAME_HEADER;

ULONG NTAPI RbtRootlessPackFrame(PVOID DstBase,
                                 ULONG DstBytes,
                                 ULONG VirtualWidth,
                                 ULONG VirtualHeight);

#endif /* RBT_ROOTLESS_H */
