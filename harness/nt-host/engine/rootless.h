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

#define RBT_ROOTLESS_MAX_ROOT       4095U
#define RBT_ROOTLESS_GPU_MAX_WIDTH  1600
#define RBT_ROOTLESS_GPU_MAX_HEIGHT 900
#define RBT_ROOTLESS_MAX_GENERATION 0x00FFFFFFU

/* GPU grant policy. Pure decisions on primitive types, so that a native host
 * test can define RBT_ROOTLESS_POLICY_ONLY and check the code win32k runs.
 * Handles and owners are opaque: they are compared, never dereferenced. */
typedef struct _RBT_ROOTLESS_GPU_VIEW
{
    const void *EntryHwnd;  /* Recorded at the last sync. */
    const void *EntryOwner;
    int EntryVisible;
    int EntryWidth;
    int EntryHeight;
    const void *LiveHwnd;   /* The window as it is now. */
    const void *LiveOwner;
    int LiveVisible;
    int WindowWidth;
    int WindowHeight;
    int ClientWidth;
    int ClientHeight;
    int Intact;             /* Live top-level window; the crop is its client area. */
    int Settled;            /* No unsynced move. */
    unsigned int GrantId;   /* The current grant; zero if none. */
    unsigned int GrantRoot;
} RBT_ROOTLESS_GPU_VIEW;

typedef enum _RBT_ROOTLESS_GPU_ACTION
{
    RbtRootlessGpuDeny,     /* Refuse, but leave any grant alone. */
    RbtRootlessGpuRevoke,   /* Refuse, and drop the stale grant. */
    RbtRootlessGpuKeep,     /* Allow under the current identity. */
    RbtRootlessGpuRefresh   /* Allow under a new identity. */
} RBT_ROOTLESS_GPU_ACTION;

static inline int RbtRootlessRootValid(unsigned int Root)
{
    return Root != 0 && Root <= RBT_ROOTLESS_MAX_ROOT;
}

/* Both the recorded and the live owner must be the caller. */
static inline int RbtRootlessGpuOwnedBy(const RBT_ROOTLESS_GPU_VIEW *View, const void *Caller)
{
    return Caller && View->EntryOwner == Caller && View->LiveOwner == Caller;
}

/* Can this window hold a GPU grant at all, whoever asks? */
static inline int RbtRootlessGpuEligible(const RBT_ROOTLESS_GPU_VIEW *View)
{
    return View->Intact &&
           View->EntryHwnd == View->LiveHwnd &&
           RbtRootlessGpuOwnedBy(View, View->LiveOwner) &&
           View->EntryVisible && View->LiveVisible &&
           View->WindowWidth == View->EntryWidth &&
           View->WindowHeight == View->EntryHeight &&
           View->ClientWidth > 0 && View->ClientWidth <= RBT_ROOTLESS_GPU_MAX_WIDTH &&
           View->ClientHeight > 0 && View->ClientHeight <= RBT_ROOTLESS_GPU_MAX_HEIGHT;
}

/* A stale window loses its grant, but a mere stranger's request or a malformed
 * one cannot take it away from the owner. */
static inline RBT_ROOTLESS_GPU_ACTION RbtRootlessGpuDecide(const RBT_ROOTLESS_GPU_VIEW *View,
                                                           const void *Hwnd,
                                                           const void *Caller,
                                                           unsigned int Root)
{
    /* USER also accepts a handle without its uniqueness bits. We do not. */
    if (!Caller || !RbtRootlessRootValid(Root) || !Hwnd || View->LiveHwnd != Hwnd)
        return RbtRootlessGpuDeny;
    if (!RbtRootlessGpuEligible(View))
        return RbtRootlessGpuRevoke;
    /* A move in progress keeps its grant, but cannot present until synced. */
    if (!RbtRootlessGpuOwnedBy(View, Caller) || !View->Settled)
        return RbtRootlessGpuDeny;
    if (View->GrantId == 0)
        return RbtRootlessGpuRefresh;
    /* Owner pointers can be reused, so an equal one does not prove the same
     * process. Another root must wait until the live grant is gone. */
    return View->GrantRoot == Root ? RbtRootlessGpuKeep : RbtRootlessGpuDeny;
}

/* The identity that follows Generation, or zero once generations run out. */
static inline unsigned int RbtRootlessNextIdentity(unsigned int Generation, unsigned int SlotIndex)
{
    if (Generation >= RBT_ROOTLESS_MAX_GENERATION)
        return 0;
    return ((Generation + 1) << 8) | (SlotIndex & 0xFFU);
}

#ifndef RBT_ROOTLESS_POLICY_ONLY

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
    ULONG GpuSurfaceId; /* Zero unless GpuRoot may render this window. */
    ULONG GpuRoot;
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

/* Bind a process root to one of that process's own top-level windows. Takes
 * the USER lock, then the rootless lock. A window granted to another root is
 * denied until that grant is revoked. Refresh is TRUE only for a new binding,
 * which the host cannot know until the next packed frame.
 *
 * A live top-level window that the caller owns but that is hidden returns TRUE
 * with Surface, Width and Height all zero and Refresh FALSE. That authorizes
 * private render work only: there is no surface to show it on, and the host
 * must refuse any Present on such a snapshot. */
BOOLEAN NTAPI RbtRootlessResolveGpu(ULONG_PTR hwnd,
                                    PEPROCESS owner,
                                    ULONG root,
                                    PULONG surface,
                                    PULONG width,
                                    PULONG height,
                                    PBOOLEAN refresh);

/* May this process read relative motion for hwnd now? Requires the grant that
 * root already holds on it, and that the window is the foreground queue's
 * active and focused window. Never creates or revokes a grant. Takes the same
 * locks in the same order. Surface is the grant's identity, or zero. */
BOOLEAN NTAPI RbtRootlessResolveInput(ULONG_PTR hwnd,
                                      PEPROCESS owner,
                                      ULONG root,
                                      PULONG surface);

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
    ULONG Pad; /* The granted root token; zero for a normal surface. */
    CHAR  Title[32];
} RBT_ROOTLESS_PACKED_WIN;
C_ASSERT(FIELD_OFFSET(RBT_ROOTLESS_PACKED_WIN, Pad) == 60);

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

#endif /* RBT_ROOTLESS_POLICY_ONLY */
#endif /* RBT_ROOTLESS_H */
