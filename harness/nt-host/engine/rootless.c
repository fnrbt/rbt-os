#include <win32k.h>
#include "rootless.h"

#define RBT_ROOTLESS_POOL_TAG 'ltbR'

#define RbtHasDlgFrameStyle(Style, ExStyle) \
    (((ExStyle) & WS_EX_DLGMODALFRAME) || \
     (((Style) & WS_DLGFRAME) && (!((Style) & WS_THICKFRAME))))

#define RbtHasThickFrameStyle(Style, ExStyle) \
    (((Style) & WS_THICKFRAME) && \
     (!(((Style) & (WS_DLGFRAME | WS_BORDER)) == WS_DLGFRAME)))

#define RbtHasThinFrameStyle(Style, ExStyle) \
    (((Style) & WS_BORDER) || (!((Style) & (WS_CHILD | WS_POPUP))))

typedef struct _RBT_ROOTLESS_DC_REDIRECT
{
    HDC hDC;
    PWND TopLevel;
    PSURFACE Surface;
    PSURFACE PriorSurface;
    SIZE PriorSizl;
    BOOLEAN Active;
} RBT_ROOTLESS_DC_REDIRECT, *PRBT_ROOTLESS_DC_REDIRECT;

static BOOLEAN g_RootlessEnabled = FALSE;
static PWND g_TestDesktopOverride = NULL;
static ULONG g_RootlessGeneration = 0;

static RBT_ROOTLESS_WINDOW g_Windows[RBT_ROOTLESS_MAX_WINDOWS];
static RBT_ROOTLESS_DC_REDIRECT g_DcRedirects[RBT_ROOTLESS_MAX_DC_REDIRECTS];

static RBT_ROOTLESS_EVENT g_Events[RBT_ROOTLESS_MAX_EVENTS];
static ULONG g_EventHead = 0;
static ULONG g_EventTail = 0;
static ULONG g_EventCount = 0;

static RBT_ROOTLESS_INPUT g_Inputs[RBT_ROOTLESS_MAX_INPUT];
static ULONG g_InputHead = 0;
static ULONG g_InputTail = 0;
static ULONG g_InputCount = 0;

static FAST_MUTEX g_RootlessLock;
static LONG g_RootlessLockState = 0;

static VOID RbtRootlessEnsureLock(VOID)
{
    if (InterlockedCompareExchange(&g_RootlessLockState, 1, 0) == 0)
    {
        ExInitializeFastMutex(&g_RootlessLock);
        InterlockedExchange(&g_RootlessLockState, 2);
    }
    else
    {
        while (InterlockedCompareExchange(&g_RootlessLockState, 2, 2) != 2)
        {
            YieldProcessor();
        }
    }
}

static VOID RbtRootlessLock(VOID)
{
    RbtRootlessEnsureLock();
    ExAcquireFastMutex(&g_RootlessLock);
}

static VOID RbtRootlessUnlock(VOID)
{
    ExReleaseFastMutex(&g_RootlessLock);
}

static PWND RbtRootlessDesktop(VOID)
{
    if (g_TestDesktopOverride != NULL)
        return g_TestDesktopOverride;
    return UserGetDesktopWindow();
}

static ULONG RbtRootlessNextSurfaceId(ULONG SlotIndex)
{
    ULONG Gen;
    do
    {
        g_RootlessGeneration = (g_RootlessGeneration + 1) & 0x00FFFFFFU;
        Gen = g_RootlessGeneration;
    } while (Gen == 0);
    return (Gen << 8) | (SlotIndex & 0xFFU);
}

static PRBT_ROOTLESS_WINDOW RbtRootlessFindByHwndLocked(HWND Hwnd)
{
    ULONG i;
    if (!Hwnd)
        return NULL;
    for (i = 0; i < RBT_ROOTLESS_MAX_WINDOWS; i++)
    {
        if (g_Windows[i].Active && g_Windows[i].Hwnd == Hwnd)
            return &g_Windows[i];
    }
    return NULL;
}

static PRBT_ROOTLESS_WINDOW RbtRootlessFindByIdLocked(ULONG SurfaceId)
{
    ULONG Idx;
    if (SurfaceId == 0)
        return NULL;
    Idx = SurfaceId & 0xFFU;
    if (Idx >= RBT_ROOTLESS_MAX_WINDOWS)
        return NULL;
    if (g_Windows[Idx].Active && g_Windows[Idx].SurfaceId == SurfaceId)
        return &g_Windows[Idx];
    return NULL;
}

static PRBT_ROOTLESS_WINDOW RbtRootlessAllocSlotLocked(ULONG *OutIndex)
{
    ULONG i;
    for (i = 0; i < RBT_ROOTLESS_MAX_WINDOWS; i++)
    {
        if (!g_Windows[i].Active)
        {
            RtlZeroMemory(&g_Windows[i], sizeof(g_Windows[i]));
            *OutIndex = i;
            return &g_Windows[i];
        }
    }
    return NULL;
}

static VOID RbtRootlessEmitEventLocked(ULONG Type, const RBT_ROOTLESS_WINDOW *Win)
{
    RBT_ROOTLESS_EVENT *Ev;

    if (g_EventCount >= RBT_ROOTLESS_MAX_EVENTS)
    {
        /* Drop oldest event to keep the ring bounded. */
        g_EventHead = (g_EventHead + 1) % RBT_ROOTLESS_MAX_EVENTS;
        g_EventCount--;
    }

    Ev = &g_Events[g_EventTail];
    RtlZeroMemory(Ev, sizeof(*Ev));
    Ev->Type = Type;
    Ev->SurfaceId = Win->SurfaceId;
    Ev->OwnerSurfaceId = Win->OwnerSurfaceId;
    Ev->Role = Win->Role;
    Ev->Hwnd = Win->Hwnd;
    Ev->OwnerHwnd = Win->OwnerHwnd;
    Ev->ScreenRect = Win->ScreenRect;
    Ev->RelX = Win->RelX;
    Ev->RelY = Win->RelY;
    Ev->Width = Win->Width;
    Ev->Height = Win->Height;
    Ev->Stride = Win->Stride;
    Ev->DirtyRect = Win->DirtyRect;
    Ev->Visible = Win->Visible;

    g_EventTail = (g_EventTail + 1) % RBT_ROOTLESS_MAX_EVENTS;
    g_EventCount++;
}

static PEPROCESS RbtRootlessOwnerProcess(PWND Wnd)
{
    if (Wnd && Wnd->head.pti && Wnd->head.pti->ppi)
        return Wnd->head.pti->ppi->peProcess;
    return PsGetCurrentProcess();
}

static ULONG RbtRootlessClassifyRole(PWND Wnd)
{
    if ((Wnd->style & WS_POPUP) || (Wnd->ExStyle & WS_EX_TOOLWINDOW))
        return RBT_ROOTLESS_ROLE_POPUP;
    if (Wnd->spwndOwner != NULL)
        return RBT_ROOTLESS_ROLE_DIALOG;
    return RBT_ROOTLESS_ROLE_TOPLEVEL;
}

static BOOLEAN RbtRootlessCreateBacking(ULONG Width,
                                        ULONG Height,
                                        HBITMAP *OutBitmap,
                                        PSURFACE *OutSurface,
                                        PVOID *OutBits,
                                        ULONG *OutStride,
                                        ULONG *OutBytes)
{
    ULONG Stride;
    ULONG Bytes;
    HBITMAP Bitmap;
    PSURFACE Surface;

    if (Width == 0 || Height == 0 ||
        Width > RBT_ROOTLESS_MAX_DIM || Height > RBT_ROOTLESS_MAX_DIM)
    {
        return FALSE;
    }

    Stride = WIDTH_BYTES_ALIGN32(Width, 32);
    if (Stride == 0 || Height > (ULONG)(~0U) / Stride)
        return FALSE;
    Bytes = Stride * Height;

    Bitmap = GreCreateBitmapEx(Width,
                               Height,
                               Stride,
                               BMF_32BPP,
                               BMF_TOPDOWN | BMF_KMSECTION,
                               Bytes,
                               NULL,
                               DDB_SURFACE);
    if (!Bitmap)
    {
        Bitmap = GreCreateBitmapEx(Width,
                                   Height,
                                   Stride,
                                   BMF_32BPP,
                                   BMF_TOPDOWN,
                                   Bytes,
                                   NULL,
                                   DDB_SURFACE);
    }
    if (!Bitmap)
    {
        DbgPrint("[ROOTLESS] backing alloc failed %lux%lu\n", Width, Height);
        return FALSE;
    }

    Surface = SURFACE_ShareLockSurface(Bitmap);
    if (!Surface)
    {
        GreDeleteObject(Bitmap);
        return FALSE;
    }

    /* Keep backing surfaces alive across process cleanup until destroyed here. */
    GreSetObjectOwner(Bitmap, GDI_OBJ_HMGR_PUBLIC);

    *OutBitmap = Bitmap;
    *OutSurface = Surface;
    *OutBits = Surface->SurfObj.pvBits;
    *OutStride = (ULONG)(Surface->SurfObj.lDelta < 0
                         ? -Surface->SurfObj.lDelta
                         : Surface->SurfObj.lDelta);
    *OutBytes = Surface->SurfObj.cjBits;
    return TRUE;
}

static VOID RbtRootlessReleaseBacking(HBITMAP Bitmap, PSURFACE Surface)
{
    if (Surface)
        SURFACE_ShareUnlockSurface(Surface);
    if (Bitmap)
    {
        if (GreGetObjectOwner(Bitmap) == GDI_OBJ_HMGR_PUBLIC)
            GreSetObjectOwner(Bitmap, GDI_OBJ_HMGR_POWNED);
        GreDeleteObject(Bitmap);
    }
}

static VOID RbtRootlessDropDcRedirectsForSurfaceLocked(PWND TopLevel,
                                                      PSURFACE Surface)
{
    ULONG i;
    for (i = 0; i < RBT_ROOTLESS_MAX_DC_REDIRECTS; i++)
    {
        RBT_ROOTLESS_DC_REDIRECT *Rec = &g_DcRedirects[i];
        if (!Rec->Active)
            continue;
        if ((TopLevel && Rec->TopLevel == TopLevel) ||
            (Surface && Rec->Surface == Surface))
        {
            PDC pdc = DC_LockDc(Rec->hDC);
            if (pdc)
            {
                if (pdc->dclevel.pSurface == Rec->Surface)
                {
                    DC_vSelectSurface(pdc, Rec->PriorSurface);
                    pdc->dclevel.sizl = Rec->PriorSizl;
                }
                DC_UnlockDc(pdc);
            }
            if (Rec->PriorSurface)
                SURFACE_ShareUnlockSurface(Rec->PriorSurface);
            RtlZeroMemory(Rec, sizeof(*Rec));
        }
    }
}

static BOOLEAN RbtRootlessAllocCommit(ULONG Bytes,
                                      ULONG *OutKind,
                                      PVOID *OutSec,
                                      PVOID *OutBits)
{
    LARGE_INTEGER MaxSize;
    SIZE_T ViewSize = Bytes;
    PVOID Section = NULL;
    PVOID Base = NULL;
    NTSTATUS Status;

    *OutKind = RBT_ROOTLESS_COMMIT_NONE;
    *OutSec = NULL;
    *OutBits = NULL;

    if (Bytes == 0)
        return FALSE;

    MaxSize.QuadPart = Bytes;
    Status = MmCreateSection(&Section,
                             SECTION_MAP_READ | SECTION_MAP_WRITE,
                             NULL,
                             &MaxSize,
                             PAGE_READWRITE,
                             SEC_COMMIT,
                             NULL,
                             NULL);
    if (NT_SUCCESS(Status))
    {
        Status = MmMapViewInSystemSpace(Section, &Base, &ViewSize);
        if (NT_SUCCESS(Status) && Base)
        {
            RtlZeroMemory(Base, Bytes);
            *OutKind = RBT_ROOTLESS_COMMIT_SYSVIEW;
            *OutSec = Section;
            *OutBits = Base;
            return TRUE;
        }
        ObDereferenceObject(Section);
    }

    Section = NULL;
    Base = EngAllocSectionMem(&Section, FL_ZERO_MEMORY, Bytes, RBT_ROOTLESS_POOL_TAG);
    if (Base)
    {
        *OutKind = RBT_ROOTLESS_COMMIT_SESSION;
        *OutSec = Section;
        *OutBits = Base;
        return TRUE;
    }

    Base = ExAllocatePoolWithTag(PagedPool, Bytes, RBT_ROOTLESS_POOL_TAG);
    if (Base)
    {
        RtlZeroMemory(Base, Bytes);
        *OutKind = RBT_ROOTLESS_COMMIT_POOL;
        *OutSec = NULL;
        *OutBits = Base;
        return TRUE;
    }

    DbgPrint("[ROOTLESS] commit alloc fallback single-buf %lu bytes\n", Bytes);
    return FALSE;
}

static VOID RbtRootlessFreeCommit(ULONG Kind, PVOID Sec, PVOID Bits)
{
    if (!Bits && !Sec)
        return;
    if (Kind == RBT_ROOTLESS_COMMIT_SYSVIEW)
    {
        if (Bits)
            MmUnmapViewInSystemSpace(Bits);
        if (Sec)
            ObDereferenceObject(Sec);
    }
    else if (Kind == RBT_ROOTLESS_COMMIT_SESSION)
    {
        EngFreeSectionMem(Sec, Bits);
    }
    else if (Kind == RBT_ROOTLESS_COMMIT_POOL)
    {
        if (Bits)
            ExFreePoolWithTag(Bits, RBT_ROOTLESS_POOL_TAG);
    }
}

static VOID RbtRootlessCopyTitle(PWND Wnd, CHAR OutTitle[32])
{
    ULONG i, Chars = 0;
    RtlZeroMemory(OutTitle, 32);
    if (!Wnd || g_TestDesktopOverride != NULL)
        return;
    if (!Wnd->strName.Buffer || Wnd->strName.Length == 0)
        return;
    Chars = Wnd->strName.Length / sizeof(WCHAR);
    if (Chars > 31)
        Chars = 31;
    for (i = 0; i < Chars; i++)
    {
        WCHAR ch = Wnd->strName.Buffer[i];
        if (ch == 0)
            break;
        OutTitle[i] = (ch >= 32 && ch < 127) ? (CHAR)ch : ' ';
    }
    OutTitle[31] = '\0';
}

static VOID RbtRootlessComputeCrop(PWND Wnd,
                                   ULONG Role,
                                   ULONG Width,
                                   ULONG Height,
                                   LONG *OutL,
                                   LONG *OutT,
                                   LONG *OutR,
                                   LONG *OutB,
                                   BOOLEAN *OutSsd)
{
    LONG bx = 0, by = 0, cap = 0;
    LONG L, T, R, B;

    *OutL = 0;
    *OutT = 0;
    *OutR = 0;
    *OutB = 0;
    *OutSsd = FALSE;

    if (!Wnd || g_TestDesktopOverride != NULL ||
        Role == RBT_ROOTLESS_ROLE_POPUP ||
        (Wnd->style & WS_CAPTION) != WS_CAPTION)
    {
        return;
    }

    if (RbtHasThickFrameStyle(Wnd->style, Wnd->ExStyle))
    {
        bx = UserGetSystemMetrics(SM_CXFRAME);
        by = UserGetSystemMetrics(SM_CYFRAME);
    }
    else if (RbtHasDlgFrameStyle(Wnd->style, Wnd->ExStyle))
    {
        bx = UserGetSystemMetrics(SM_CXDLGFRAME) +
             ((Wnd->ExStyle & WS_EX_DLGMODALFRAME) ? 1 : 0);
        by = UserGetSystemMetrics(SM_CYDLGFRAME);
    }
    else if (RbtHasThinFrameStyle(Wnd->style, Wnd->ExStyle))
    {
        bx = UserGetSystemMetrics(SM_CXBORDER);
        by = UserGetSystemMetrics(SM_CYBORDER);
    }

    cap = UserGetSystemMetrics((Wnd->ExStyle & WS_EX_TOOLWINDOW)
                               ? SM_CYSMCAPTION
                               : SM_CYCAPTION);
    L = bx;
    T = by + cap;
    R = bx;
    B = by;

    if (L >= 0 && T >= 0 && R >= 0 && B >= 0 &&
        (LONG)Width - L - R >= 24 && (LONG)Height - T - B >= 24)
    {
        *OutL = L;
        *OutT = T;
        *OutR = R;
        *OutB = B;
        *OutSsd = TRUE;
    }
}

static VOID RbtRootlessDestroySlotLocked(PRBT_ROOTLESS_WINDOW Entry,
                                         HBITMAP *OutBitmap,
                                         PSURFACE *OutSurface,
                                         ULONG *OutCommitKind,
                                         PVOID *OutCommitSec,
                                         PVOID *OutCommitBits)
{
    DbgPrint("[ROOTLESS] DESTROY sid=%lu hwnd=%p\n", Entry->SurfaceId, Entry->Hwnd);
    *OutBitmap = Entry->Bitmap;
    *OutSurface = Entry->Surface;
    *OutCommitKind = Entry->CommitKind;
    *OutCommitSec = Entry->CommitSection;
    *OutCommitBits = Entry->CommittedBits;
    RbtRootlessEmitEventLocked(RBT_ROOTLESS_EVENT_DESTROY, Entry);
    RtlZeroMemory(Entry, sizeof(*Entry));
}

VOID NTAPI RbtRootlessSetEnabled(BOOLEAN Enabled)
{
    RbtRootlessLock();
    g_RootlessEnabled = Enabled ? TRUE : FALSE;
    RbtRootlessUnlock();
}

BOOLEAN NTAPI RbtRootlessIsEnabled(VOID)
{
    return g_RootlessEnabled;
}

PWND NTAPI RbtRootlessTopLevel(PWND Wnd)
{
    PWND Desktop;
    PWND Current;
    ULONG Depth;

    if (!Wnd)
        return NULL;

    Desktop = RbtRootlessDesktop();
    if (!Desktop)
        return NULL;

    if (Wnd == Desktop || UserIsDesktopWindow(Wnd) || UserIsMessageWindow(Wnd))
        return NULL;

    Current = Wnd;
    for (Depth = 0; Depth < 64; Depth++)
    {
        PWND Parent = Current->spwndParent;
        if (!Parent || UserIsMessageWindow(Parent))
            return NULL;
        if (Parent == Desktop || UserIsDesktopWindow(Parent))
            return Current;
        Current = Parent;
    }

    return NULL;
}

BOOLEAN NTAPI RbtRootlessLookupSurface(PWND Wnd,
                                       PWND *OutTopLevel,
                                       PSURFACE *OutSurface)
{
    PWND Top;
    HWND TopHwnd;
    PRBT_ROOTLESS_WINDOW Entry;
    BOOLEAN Found = FALSE;

    if (!g_RootlessEnabled || !Wnd)
        return FALSE;

    Top = RbtRootlessTopLevel(Wnd);
    if (!Top)
        return FALSE;

    TopHwnd = UserHMGetHandle(Top);
    if (!TopHwnd)
        return FALSE;

    RbtRootlessLock();
    Entry = RbtRootlessFindByHwndLocked(TopHwnd);
    if (Entry && Entry->Surface)
    {
        if (OutTopLevel)
            *OutTopLevel = Top;
        if (OutSurface)
            *OutSurface = Entry->Surface;
        Found = TRUE;
    }
    RbtRootlessUnlock();

    return Found;
}

BOOLEAN NTAPI RbtRootlessSyncWindow(PWND Wnd)
{
    PWND Top;
    HWND Hwnd;
    LONG RawW, RawH;
    ULONG Width, Height;
    BOOLEAN Visible;
    ULONG Role;
    HWND OwnerHwnd = NULL;
    ULONG OwnerSurfaceId = 0;
    LONG RelX = 0, RelY = 0;
    PWND Owner = NULL;
    HBITMAP NewBitmap = NULL;
    PSURFACE NewSurface = NULL;
    PVOID NewBits = NULL;
    ULONG NewStride = 0;
    ULONG NewBytes = 0;
    ULONG NewCommitKind = RBT_ROOTLESS_COMMIT_NONE;
    PVOID NewCommitSec = NULL;
    PVOID NewCommitBits = NULL;
    HBITMAP OldBitmap = NULL;
    PSURFACE OldSurface = NULL;
    ULONG OldCommitKind = RBT_ROOTLESS_COMMIT_NONE;
    PVOID OldCommitSec = NULL;
    PVOID OldCommitBits = NULL;
    LONG CropL = 0, CropT = 0, CropR = 0, CropB = 0;
    BOOLEAN HasSsd = FALSE;
    CHAR Title[32];
    PRBT_ROOTLESS_WINDOW Entry;
    BOOLEAN NeedAlloc = FALSE;
    BOOLEAN Created = FALSE;
    BOOLEAN Resized = FALSE;
    BOOLEAN PrevVisible = FALSE;
    LONG PrevRelX = 0, PrevRelY = 0;
    ULONG PrevOwnerSurfaceId = 0;
    ULONG SlotIndex = 0;
    RECT ScreenRect;

    if (!g_RootlessEnabled || !Wnd)
        return FALSE;

    Top = RbtRootlessTopLevel(Wnd);
    if (!Top || Top != Wnd)
        return FALSE;

    Hwnd = UserHMGetHandle(Wnd);
    if (!Hwnd)
        return FALSE;

    ScreenRect = Wnd->rcWindow;
    RawW = ScreenRect.right - ScreenRect.left;
    RawH = ScreenRect.bottom - ScreenRect.top;
    Visible = (Wnd->style & WS_VISIBLE) != 0;
    Role = RbtRootlessClassifyRole(Wnd);
    Owner = Wnd->spwndOwner;
    if (Owner)
    {
        OwnerHwnd = UserHMGetHandle(Owner);
        RelX = ScreenRect.left - Owner->rcWindow.left;
        RelY = ScreenRect.top - Owner->rcWindow.top;
    }

    RbtRootlessLock();
    Entry = RbtRootlessFindByHwndLocked(Hwnd);
    if (!Entry)
    {
        if (RawW <= 0 || RawH <= 0 ||
            RawW > RBT_ROOTLESS_MAX_DIM || RawH > RBT_ROOTLESS_MAX_DIM)
        {
            RbtRootlessUnlock();
            return FALSE;
        }
        NeedAlloc = TRUE;
        Width = (ULONG)RawW;
        Height = (ULONG)RawH;
    }
    else
    {
        if (RawW > 0 && RawH > 0 &&
            RawW <= RBT_ROOTLESS_MAX_DIM && RawH <= RBT_ROOTLESS_MAX_DIM)
        {
            Width = (ULONG)RawW;
            Height = (ULONG)RawH;
            if (Width != Entry->Width || Height != Entry->Height || !Entry->Surface)
                NeedAlloc = TRUE;
        }
        else
        {
            Width = Entry->Width;
            Height = Entry->Height;
        }
    }
    RbtRootlessUnlock();

    if (NeedAlloc)
    {
        if (!RbtRootlessCreateBacking(Width,
                                      Height,
                                      &NewBitmap,
                                      &NewSurface,
                                      &NewBits,
                                      &NewStride,
                                      &NewBytes))
        {
            return FALSE;
        }
        RbtRootlessAllocCommit(NewBytes, &NewCommitKind, &NewCommitSec, &NewCommitBits);
    }

    RbtRootlessComputeCrop(Wnd, Role, Width, Height, &CropL, &CropT, &CropR, &CropB, &HasSsd);
    RbtRootlessCopyTitle(Wnd, Title);

    RbtRootlessLock();
    if (OwnerHwnd)
    {
        PRBT_ROOTLESS_WINDOW OwnerEntry = RbtRootlessFindByHwndLocked(OwnerHwnd);
        if (OwnerEntry)
            OwnerSurfaceId = OwnerEntry->SurfaceId;
    }

    Entry = RbtRootlessFindByHwndLocked(Hwnd);
    if (!Entry)
    {
        if (!NewSurface)
        {
            RbtRootlessUnlock();
            return FALSE;
        }
        Entry = RbtRootlessAllocSlotLocked(&SlotIndex);
        if (!Entry)
        {
            RbtRootlessUnlock();
            RbtRootlessReleaseBacking(NewBitmap, NewSurface);
            RbtRootlessFreeCommit(NewCommitKind, NewCommitSec, NewCommitBits);
            return FALSE;
        }
        Entry->SurfaceId = RbtRootlessNextSurfaceId(SlotIndex);
        Entry->Hwnd = Hwnd;
        Entry->Wnd = Wnd;
        Entry->OwnerProcess = RbtRootlessOwnerProcess(Wnd);
        Entry->Role = Role;
        Entry->OwnerHwnd = OwnerHwnd;
        Entry->OwnerSurfaceId = OwnerSurfaceId;
        Entry->ScreenRect = ScreenRect;
        Entry->RelX = RelX;
        Entry->RelY = RelY;
        Entry->Width = Width;
        Entry->Height = Height;
        Entry->Stride = NewStride;
        Entry->Bitmap = NewBitmap;
        Entry->Surface = NewSurface;
        Entry->Bits = NewBits;
        Entry->BitsBytes = NewBytes;
        Entry->CommitKind = NewCommitKind;
        Entry->CommitSection = NewCommitSec;
        Entry->CommittedBits = NewCommitBits;
        Entry->CommittedBytes = NewCommitBits ? NewBytes : 0;
        Entry->CommitSeq = 1;
        Entry->CropLeft = CropL;
        Entry->CropTop = CropT;
        Entry->CropRight = CropR;
        Entry->CropBottom = CropB;
        Entry->HasSsd = HasSsd;
        RtlCopyMemory(Entry->Title, Title, 32);
        if (NewBits && NewCommitBits && NewBytes)
            RtlCopyMemory(NewCommitBits, NewBits, NewBytes);
        Entry->Visible = Visible;
        Entry->Dirty = TRUE;
        Entry->DirtyRect.left = 0;
        Entry->DirtyRect.top = 0;
        Entry->DirtyRect.right = (LONG)Width;
        Entry->DirtyRect.bottom = (LONG)Height;
        Entry->Active = TRUE;
        NewBitmap = NULL;
        NewSurface = NULL;
        NewCommitKind = RBT_ROOTLESS_COMMIT_NONE;
        NewCommitSec = NULL;
        NewCommitBits = NULL;
        Created = TRUE;
    }
    else
    {
        PrevVisible = Entry->Visible;
        PrevRelX = Entry->RelX;
        PrevRelY = Entry->RelY;
        PrevOwnerSurfaceId = Entry->OwnerSurfaceId;

        Entry->Wnd = Wnd;
        Entry->OwnerProcess = RbtRootlessOwnerProcess(Wnd);
        Entry->Role = Role;
        Entry->OwnerHwnd = OwnerHwnd;
        Entry->OwnerSurfaceId = OwnerSurfaceId;
        Entry->ScreenRect = ScreenRect;
        Entry->RelX = RelX;
        Entry->RelY = RelY;
        Entry->Visible = Visible;
        Entry->CropLeft = CropL;
        Entry->CropTop = CropT;
        Entry->CropRight = CropR;
        Entry->CropBottom = CropB;
        Entry->HasSsd = HasSsd;
        RtlCopyMemory(Entry->Title, Title, 32);

        if (NewSurface)
        {
            OldBitmap = Entry->Bitmap;
            OldSurface = Entry->Surface;
            OldCommitKind = Entry->CommitKind;
            OldCommitSec = Entry->CommitSection;
            OldCommitBits = Entry->CommittedBits;
            RbtRootlessDropDcRedirectsForSurfaceLocked(Wnd, OldSurface);
            Entry->Width = Width;
            Entry->Height = Height;
            Entry->Stride = NewStride;
            Entry->Bitmap = NewBitmap;
            Entry->Surface = NewSurface;
            Entry->Bits = NewBits;
            Entry->BitsBytes = NewBytes;
            Entry->CommitKind = NewCommitKind;
            Entry->CommitSection = NewCommitSec;
            Entry->CommittedBits = NewCommitBits;
            Entry->CommittedBytes = NewCommitBits ? NewBytes : 0;
            Entry->CommitSeq++;
            if (NewBits && NewCommitBits && NewBytes)
                RtlCopyMemory(NewCommitBits, NewBits, NewBytes);
            Entry->Dirty = TRUE;
            Entry->DirtyRect.left = 0;
            Entry->DirtyRect.top = 0;
            Entry->DirtyRect.right = (LONG)Width;
            Entry->DirtyRect.bottom = (LONG)Height;
            NewBitmap = NULL;
            NewSurface = NULL;
            NewCommitKind = RBT_ROOTLESS_COMMIT_NONE;
            NewCommitSec = NULL;
            NewCommitBits = NULL;
            Resized = TRUE;
        }
    }

    if (Created)
    {
        Entry->ZOrder = 0xFFFFU;
        RbtRootlessEmitEventLocked(RBT_ROOTLESS_EVENT_CREATE, Entry);
        DbgPrint("[ROOTLESS] CREATE sid=%lu hwnd=%p role=%lu %lux%lu @(%ld,%ld) owner=%lu\n",
                 Entry->SurfaceId, Entry->Hwnd, Entry->Role,
                 Entry->Width, Entry->Height,
                 Entry->ScreenRect.left, Entry->ScreenRect.top,
                 Entry->OwnerSurfaceId);
        if (Entry->OwnerHwnd != NULL)
            RbtRootlessEmitEventLocked(RBT_ROOTLESS_EVENT_POPUP_POS, Entry);
        if (Entry->Visible)
            RbtRootlessEmitEventLocked(RBT_ROOTLESS_EVENT_SHOW, Entry);
    }
    else
    {
        if (Resized)
        {
            RbtRootlessEmitEventLocked(RBT_ROOTLESS_EVENT_RESIZE, Entry);
            DbgPrint("[ROOTLESS] RESIZE sid=%lu hwnd=%p %lux%lu\n",
                     Entry->SurfaceId, Entry->Hwnd, Entry->Width, Entry->Height);
        }
        if (Entry->Visible != PrevVisible)
        {
            RbtRootlessEmitEventLocked(Entry->Visible
                                       ? RBT_ROOTLESS_EVENT_SHOW
                                       : RBT_ROOTLESS_EVENT_HIDE,
                                       Entry);
        }
        if (Entry->OwnerHwnd != NULL &&
            (Entry->RelX != PrevRelX ||
             Entry->RelY != PrevRelY ||
             Entry->OwnerSurfaceId != PrevOwnerSurfaceId))
        {
            RbtRootlessEmitEventLocked(RBT_ROOTLESS_EVENT_POPUP_POS, Entry);
        }
    }

    /* Snapshot exact Win32 top-level z-order (0 = frontmost) so the
     * non-Win32 compositor pump never needs to touch ntuser state. */
    {
        ULONG i, Z = 0;
        PWND Desktop = RbtRootlessDesktop();
        PWND Walk = Desktop ? Desktop->spwndChild : NULL;
        for (i = 0; i < RBT_ROOTLESS_MAX_WINDOWS; i++)
        {
            if (g_Windows[i].Active)
                g_Windows[i].ZOrder = 0xFFFFU;
        }
        for (i = 0; Walk && i < 1024; i++, Walk = Walk->spwndNext)
        {
            HWND WalkHwnd = UserHMGetHandle(Walk);
            PRBT_ROOTLESS_WINDOW Slot = RbtRootlessFindByHwndLocked(WalkHwnd);
            if (Slot && Slot->ZOrder == 0xFFFFU)
                Slot->ZOrder = Z++;
        }
    }
    RbtRootlessUnlock();

    if (OldBitmap || OldSurface)
        RbtRootlessReleaseBacking(OldBitmap, OldSurface);
    if (OldCommitSec || OldCommitBits)
        RbtRootlessFreeCommit(OldCommitKind, OldCommitSec, OldCommitBits);
    if (NewBitmap || NewSurface)
        RbtRootlessReleaseBacking(NewBitmap, NewSurface);
    if (NewCommitSec || NewCommitBits)
        RbtRootlessFreeCommit(NewCommitKind, NewCommitSec, NewCommitBits);

    return TRUE;
}

VOID NTAPI RbtRootlessDestroyWindow(PWND Wnd)
{
    HWND Hwnd;
    ULONG i;
    HBITMAP FreeBitmaps[RBT_ROOTLESS_MAX_WINDOWS];
    PSURFACE FreeSurfaces[RBT_ROOTLESS_MAX_WINDOWS];
    ULONG FreeCommitKinds[RBT_ROOTLESS_MAX_WINDOWS];
    PVOID FreeCommitSecs[RBT_ROOTLESS_MAX_WINDOWS];
    PVOID FreeCommitBits[RBT_ROOTLESS_MAX_WINDOWS];
    ULONG FreeCount = 0;

    if (!Wnd)
        return;

    Hwnd = UserHMGetHandle(Wnd);
    if (!Hwnd)
        return;

    RbtRootlessLock();
    for (i = 0; i < RBT_ROOTLESS_MAX_WINDOWS; i++)
    {
        RBT_ROOTLESS_WINDOW *Entry = &g_Windows[i];
        if (!Entry->Active)
            continue;
        if (Entry->Hwnd == Hwnd || Entry->OwnerHwnd == Hwnd)
        {
            HBITMAP Bmp = NULL;
            PSURFACE Surf = NULL;
            ULONG CKind = RBT_ROOTLESS_COMMIT_NONE;
            PVOID CSec = NULL;
            PVOID CBits = NULL;
            RbtRootlessDropDcRedirectsForSurfaceLocked(Entry->Wnd, Entry->Surface);
            RbtRootlessDestroySlotLocked(Entry, &Bmp, &Surf, &CKind, &CSec, &CBits);
            if (Bmp || Surf || CSec || CBits)
            {
                FreeBitmaps[FreeCount] = Bmp;
                FreeSurfaces[FreeCount] = Surf;
                FreeCommitKinds[FreeCount] = CKind;
                FreeCommitSecs[FreeCount] = CSec;
                FreeCommitBits[FreeCount] = CBits;
                FreeCount++;
            }
        }
    }
    RbtRootlessUnlock();

    for (i = 0; i < FreeCount; i++)
    {
        RbtRootlessReleaseBacking(FreeBitmaps[i], FreeSurfaces[i]);
        RbtRootlessFreeCommit(FreeCommitKinds[i], FreeCommitSecs[i], FreeCommitBits[i]);
    }
}

VOID NTAPI RbtRootlessMarkDirty(PWND Wnd, const RECTL *Rect)
{
    PWND Top;
    HWND TopHwnd;
    PRBT_ROOTLESS_WINDOW Entry;
    RECTL Clamped;

    if (!g_RootlessEnabled || !Wnd)
        return;

    Top = RbtRootlessTopLevel(Wnd);
    if (!Top)
        return;

    TopHwnd = UserHMGetHandle(Top);
    if (!TopHwnd)
        return;

    RbtRootlessLock();
    Entry = RbtRootlessFindByHwndLocked(TopHwnd);
    if (!Entry || Entry->Width == 0 || Entry->Height == 0)
    {
        RbtRootlessUnlock();
        return;
    }

    if (Rect)
    {
        Clamped = *Rect;
        if (Clamped.left < 0) Clamped.left = 0;
        if (Clamped.top < 0) Clamped.top = 0;
        if (Clamped.right > (LONG)Entry->Width) Clamped.right = (LONG)Entry->Width;
        if (Clamped.bottom > (LONG)Entry->Height) Clamped.bottom = (LONG)Entry->Height;
        if (Clamped.left >= Clamped.right || Clamped.top >= Clamped.bottom)
        {
            RbtRootlessUnlock();
            return;
        }
    }
    else
    {
        Clamped.left = 0;
        Clamped.top = 0;
        Clamped.right = (LONG)Entry->Width;
        Clamped.bottom = (LONG)Entry->Height;
    }

    if (!Entry->Dirty)
    {
        Entry->Dirty = TRUE;
        Entry->DirtyRect = Clamped;
    }
    else
    {
        if (Clamped.left < Entry->DirtyRect.left) Entry->DirtyRect.left = Clamped.left;
        if (Clamped.top < Entry->DirtyRect.top) Entry->DirtyRect.top = Clamped.top;
        if (Clamped.right > Entry->DirtyRect.right) Entry->DirtyRect.right = Clamped.right;
        if (Clamped.bottom > Entry->DirtyRect.bottom) Entry->DirtyRect.bottom = Clamped.bottom;
    }

    RbtRootlessCopyTitle(Top, Entry->Title);
    if (Entry->Bits && Entry->CommittedBits && Entry->CommittedBytes == Entry->BitsBytes)
    {
        RtlCopyMemory(Entry->CommittedBits, Entry->Bits, Entry->CommittedBytes);
    }
    Entry->CommitSeq++;

    RbtRootlessEmitEventLocked(RBT_ROOTLESS_EVENT_PRESENT, Entry);
    RbtRootlessUnlock();
}

BOOLEAN NTAPI RbtRootlessDequeueEvent(RBT_ROOTLESS_EVENT *OutEvent)
{
    if (!OutEvent)
        return FALSE;

    RbtRootlessLock();
    if (g_EventCount == 0)
    {
        RbtRootlessUnlock();
        return FALSE;
    }
    *OutEvent = g_Events[g_EventHead];
    g_EventHead = (g_EventHead + 1) % RBT_ROOTLESS_MAX_EVENTS;
    g_EventCount--;
    RbtRootlessUnlock();
    return TRUE;
}

BOOLEAN NTAPI RbtRootlessInjectInput(ULONG SurfaceId,
                                     PEPROCESS ExpectedOwner,
                                     const RBT_ROOTLESS_INPUT *Ev)
{
    PRBT_ROOTLESS_WINDOW Entry;
    RBT_ROOTLESS_INPUT Translated;

    if (SurfaceId == 0 || !ExpectedOwner || !Ev)
        return FALSE;

    RbtRootlessLock();
    Entry = RbtRootlessFindByIdLocked(SurfaceId);
    if (!Entry || Entry->OwnerProcess != ExpectedOwner)
    {
        RbtRootlessUnlock();
        return FALSE;
    }

    Translated = *Ev;
    Translated.SurfaceId = Entry->SurfaceId;
    Translated.ScreenX = Entry->ScreenRect.left + Ev->X;
    Translated.ScreenY = Entry->ScreenRect.top + Ev->Y;

    if (g_InputCount >= RBT_ROOTLESS_MAX_INPUT)
    {
        g_InputHead = (g_InputHead + 1) % RBT_ROOTLESS_MAX_INPUT;
        g_InputCount--;
    }

    g_Inputs[g_InputTail] = Translated;
    g_InputTail = (g_InputTail + 1) % RBT_ROOTLESS_MAX_INPUT;
    g_InputCount++;
    RbtRootlessUnlock();
    return TRUE;
}

BOOLEAN NTAPI RbtRootlessDequeueInput(RBT_ROOTLESS_INPUT *OutInput)
{
    if (!OutInput)
        return FALSE;

    RbtRootlessLock();
    if (g_InputCount == 0)
    {
        RbtRootlessUnlock();
        return FALSE;
    }
    *OutInput = g_Inputs[g_InputHead];
    g_InputHead = (g_InputHead + 1) % RBT_ROOTLESS_MAX_INPUT;
    g_InputCount--;
    RbtRootlessUnlock();
    return TRUE;
}

BOOLEAN NTAPI RbtRootlessRedirectDC(HDC hDC, PWND Wnd, PWND *OutTopLevel)
{
    PWND Top;
    HWND TopHwnd;
    PRBT_ROOTLESS_WINDOW Entry;
    PSURFACE Surf;
    ULONG i;
    LONG FreeIdx = -1;
    RBT_ROOTLESS_DC_REDIRECT *Rec = NULL;
    PDC pdc;

    if (!hDC)
        return FALSE;

    if (!g_RootlessEnabled || !Wnd || !(Top = RbtRootlessTopLevel(Wnd)) ||
        !(TopHwnd = UserHMGetHandle(Top)))
    {
        RbtRootlessRestoreDC(hDC, NULL, FALSE);
        return FALSE;
    }

    RbtRootlessLock();
    Entry = RbtRootlessFindByHwndLocked(TopHwnd);
    if (!Entry || !Entry->Surface)
    {
        RbtRootlessUnlock();
        RbtRootlessRestoreDC(hDC, NULL, FALSE);
        return FALSE;
    }
    Surf = Entry->Surface;
    for (i = 0; i < RBT_ROOTLESS_MAX_DC_REDIRECTS; i++)
    {
        if (g_DcRedirects[i].Active && g_DcRedirects[i].hDC == hDC)
        {
            Rec = &g_DcRedirects[i];
            break;
        }
        if (!g_DcRedirects[i].Active && FreeIdx < 0)
            FreeIdx = (LONG)i;
    }

    if (!Rec)
    {
        if (FreeIdx < 0)
        {
            RbtRootlessUnlock();
            return FALSE;
        }
        Rec = &g_DcRedirects[FreeIdx];
        RtlZeroMemory(Rec, sizeof(*Rec));
        Rec->hDC = hDC;
        Rec->Active = TRUE;
        pdc = DC_LockDc(hDC);
        if (!pdc)
        {
            RtlZeroMemory(Rec, sizeof(*Rec));
            RbtRootlessUnlock();
            return FALSE;
        }
        Rec->PriorSurface = pdc->dclevel.pSurface;
        Rec->PriorSizl = pdc->dclevel.sizl;
        if (Rec->PriorSurface)
            SURFACE_ShareLockByPointer(Rec->PriorSurface);
        DC_vSelectSurface(pdc, Surf);
        pdc->dclevel.sizl = Surf->SurfObj.sizlBitmap;
        DC_UnlockDc(pdc);
        Rec->TopLevel = Top;
        Rec->Surface = Surf;
    }
    else if (Rec->TopLevel != Top || Rec->Surface != Surf)
    {
        pdc = DC_LockDc(hDC);
        if (pdc)
        {
            DC_vSelectSurface(pdc, Surf);
            pdc->dclevel.sizl = Surf->SurfObj.sizlBitmap;
            DC_UnlockDc(pdc);
        }
        Rec->TopLevel = Top;
        Rec->Surface = Surf;
    }
    RbtRootlessUnlock();

    if (OutTopLevel)
        *OutTopLevel = Top;
    return TRUE;
}

VOID NTAPI RbtRootlessRestoreDC(HDC hDC, PWND Wnd, BOOLEAN MarkDirty)
{
    ULONG i;
    PSURFACE PriorSurface = NULL;
    BOOLEAN Restored = FALSE;

    if (!hDC)
        return;

    RbtRootlessLock();
    for (i = 0; i < RBT_ROOTLESS_MAX_DC_REDIRECTS; i++)
    {
        RBT_ROOTLESS_DC_REDIRECT *Rec = &g_DcRedirects[i];
        if (Rec->Active && Rec->hDC == hDC)
        {
            PDC pdc = DC_LockDc(hDC);
            if (pdc)
            {
                if (pdc->dclevel.pSurface == Rec->Surface)
                {
                    DC_vSelectSurface(pdc, Rec->PriorSurface);
                    pdc->dclevel.sizl = Rec->PriorSizl;
                }
                DC_UnlockDc(pdc);
            }
            PriorSurface = Rec->PriorSurface;
            RtlZeroMemory(Rec, sizeof(*Rec));
            Restored = TRUE;
            break;
        }
    }
    RbtRootlessUnlock();

    if (PriorSurface)
        SURFACE_ShareUnlockSurface(PriorSurface);

    if (Restored && MarkDirty && Wnd)
        RbtRootlessMarkDirty(Wnd, NULL);
}

BOOLEAN NTAPI RbtRootlessIsRedirectedSurface(HDC hDC, PSURFACE Surface)
{
    ULONG i;
    BOOLEAN Match = FALSE;

    if (!g_RootlessEnabled || !hDC || !Surface)
        return FALSE;

    RbtRootlessLock();
    for (i = 0; i < RBT_ROOTLESS_MAX_DC_REDIRECTS; i++)
    {
        const RBT_ROOTLESS_DC_REDIRECT *Rec = &g_DcRedirects[i];
        if (Rec->Active && Rec->hDC == hDC && Rec->Surface == Surface)
        {
            Match = TRUE;
            break;
        }
    }
    RbtRootlessUnlock();
    return Match;
}

static ULONG RbtRootlessCountActiveLocked(VOID)
{
    ULONG i, Count = 0;
    for (i = 0; i < RBT_ROOTLESS_MAX_WINDOWS; i++)
    {
        if (g_Windows[i].Active)
            Count++;
    }
    return Count;
}

static BOOLEAN RbtRootlessShouldDrawBefore(const RBT_ROOTLESS_WINDOW *A,
                                           const RBT_ROOTLESS_WINDOW *B)
{
    BOOLEAN APopup, BPopup;
    if (A->ZOrder != B->ZOrder)
        return A->ZOrder > B->ZOrder;
    APopup = (A->Role == RBT_ROOTLESS_ROLE_POPUP);
    BPopup = (B->Role == RBT_ROOTLESS_ROLE_POPUP);
    if (APopup != BPopup)
        return !APopup;
    return A->SurfaceId < B->SurfaceId;
}

static VOID RbtRootlessDrawBorderClipped(PVOID DstBase,
                                         ULONG DstWidth,
                                         ULONG DstHeight,
                                         ULONG DstStride,
                                         LONG X,
                                         LONG Y,
                                         ULONG Width,
                                         ULONG Height,
                                         ULONG Color)
{
    LONG OuterLeft = X - 2;
    LONG OuterTop = Y - 2;
    LONG OuterRight = X + (LONG)Width + 2;
    LONG OuterBottom = Y + (LONG)Height + 2;
    LONG InnerLeft = X;
    LONG InnerTop = Y;
    LONG InnerRight = X + (LONG)Width;
    LONG InnerBottom = Y + (LONG)Height;
    LONG ClampLeft = OuterLeft < 0 ? 0 : OuterLeft;
    LONG ClampTop = OuterTop < 0 ? 0 : OuterTop;
    LONG ClampRight = OuterRight > (LONG)DstWidth ? (LONG)DstWidth : OuterRight;
    LONG ClampBottom = OuterBottom > (LONG)DstHeight ? (LONG)DstHeight : OuterBottom;
    LONG Row, Col;

    for (Row = ClampTop; Row < ClampBottom; Row++)
    {
        PULONG DstRow = (PULONG)((PUCHAR)DstBase + (ULONG)Row * DstStride);
        BOOLEAN InInnerY = (Row >= InnerTop && Row < InnerBottom);
        if (!InInnerY)
        {
            for (Col = ClampLeft; Col < ClampRight; Col++)
                DstRow[Col] = Color;
        }
        else
        {
            LONG LeftEnd = InnerLeft < ClampRight ? InnerLeft : ClampRight;
            LONG RightStart = InnerRight > ClampLeft ? InnerRight : ClampLeft;
            for (Col = ClampLeft; Col < LeftEnd; Col++)
                DstRow[Col] = Color;
            for (Col = RightStart; Col < ClampRight; Col++)
                DstRow[Col] = Color;
        }
    }
}

ULONG NTAPI RbtRootlessCompositeTo(PVOID DstBase,
                                   ULONG DstWidth,
                                   ULONG DstHeight,
                                   ULONG DstStride,
                                   ULONG BgColor)
{
    ULONG Order[RBT_ROOTLESS_MAX_WINDOWS];
    ULONG OrderCount = 0;
    ULONG Count = 0;
    ULONG i, j;

    if (!DstBase || DstWidth == 0 || DstHeight == 0 ||
        DstStride < DstWidth * sizeof(ULONG))
    {
        return 0;
    }

    for (i = 0; i < DstHeight; i++)
    {
        PULONG Row = (PULONG)((PUCHAR)DstBase + i * DstStride);
        for (j = 0; j < DstWidth; j++)
            Row[j] = BgColor;
    }

    RbtRootlessLock();
    for (i = 0; i < RBT_ROOTLESS_MAX_WINDOWS; i++)
    {
        const RBT_ROOTLESS_WINDOW *Entry = &g_Windows[i];
        if (Entry->Active && Entry->Visible && Entry->Bits &&
            Entry->Width > 0 && Entry->Height > 0)
        {
            Order[OrderCount++] = i;
        }
    }

    for (i = 1; i < OrderCount; i++)
    {
        ULONG Key = Order[i];
        j = i;
        while (j > 0 &&
               RbtRootlessShouldDrawBefore(&g_Windows[Key], &g_Windows[Order[j - 1]]))
        {
            Order[j] = Order[j - 1];
            j--;
        }
        Order[j] = Key;
    }

    for (i = 0; i < OrderCount; i++)
    {
        RBT_ROOTLESS_WINDOW *Entry = &g_Windows[Order[i]];
        LONG DestX = Entry->ScreenRect.left;
        LONG DestY = Entry->ScreenRect.top;
        LONG SrcX = 0, SrcY = 0;
        LONG CopyLeft, CopyTop, CopyRight, CopyBottom;
        ULONG CopyW, CopyH, Row;
        ULONG BorderColor;

        if (Entry->OwnerSurfaceId != 0)
        {
            PRBT_ROOTLESS_WINDOW Owner = RbtRootlessFindByIdLocked(Entry->OwnerSurfaceId);
            if (Owner)
            {
                DestX = Owner->ScreenRect.left + Entry->RelX;
                DestY = Owner->ScreenRect.top + Entry->RelY;
            }
        }

        if (Entry->Role == RBT_ROOTLESS_ROLE_POPUP)
            BorderColor = 0x0010B981U;
        else if (Entry->Role == RBT_ROOTLESS_ROLE_DIALOG)
            BorderColor = 0x00F59E0BU;
        else
            BorderColor = 0x003B82F6U;

        RbtRootlessDrawBorderClipped(DstBase, DstWidth, DstHeight, DstStride,
                                     DestX, DestY, Entry->Width, Entry->Height,
                                     BorderColor);

        CopyLeft = DestX;
        CopyTop = DestY;
        CopyRight = DestX + (LONG)Entry->Width;
        CopyBottom = DestY + (LONG)Entry->Height;

        if (CopyLeft < 0)
        {
            SrcX = -CopyLeft;
            CopyLeft = 0;
        }
        if (CopyTop < 0)
        {
            SrcY = -CopyTop;
            CopyTop = 0;
        }
        if (CopyRight > (LONG)DstWidth)
            CopyRight = (LONG)DstWidth;
        if (CopyBottom > (LONG)DstHeight)
            CopyBottom = (LONG)DstHeight;

        if (CopyLeft < CopyRight && CopyTop < CopyBottom)
        {
            CopyW = (ULONG)(CopyRight - CopyLeft);
            CopyH = (ULONG)(CopyBottom - CopyTop);
            for (Row = 0; Row < CopyH; Row++)
            {
                const UCHAR *SrcRow = (const UCHAR *)Entry->Bits +
                                      (ULONG)(SrcY + (LONG)Row) * Entry->Stride +
                                      (ULONG)SrcX * sizeof(ULONG);
                PUCHAR DstRow = (PUCHAR)DstBase +
                                (ULONG)(CopyTop + (LONG)Row) * DstStride +
                                (ULONG)CopyLeft * sizeof(ULONG);
                RtlCopyMemory(DstRow, SrcRow, CopyW * sizeof(ULONG));
            }
            Entry->Dirty = FALSE;
            Count++;
        }
    }
    RbtRootlessUnlock();

    return Count;
}

ULONG NTAPI RbtRootlessPackFrame(PVOID DstBase,
                                 ULONG DstBytes,
                                 ULONG VirtualWidth,
                                 ULONG VirtualHeight)
{
    RBT_ROOTLESS_FRAME_HEADER *Hdr;
    ULONG Order[RBT_ROOTLESS_MAX_WINDOWS];
    ULONG OrderCount = 0;
    ULONG Packed = 0;
    ULONG Offset = 4096U;
    ULONG i, j;

    if (!DstBase || DstBytes < 4096U)
        return 0;

    RtlZeroMemory(DstBase, 4096U);
    Hdr = (RBT_ROOTLESS_FRAME_HEADER *)DstBase;
    Hdr->Magic = RBT_ROOTLESS_FRAME_MAGIC;
    Hdr->VirtualWidth = VirtualWidth;
    Hdr->VirtualHeight = VirtualHeight;

    RbtRootlessLock();
    for (i = 0; i < RBT_ROOTLESS_MAX_WINDOWS; i++)
    {
        const RBT_ROOTLESS_WINDOW *Entry = &g_Windows[i];
        if (Entry->Active && Entry->Visible && Entry->Bits &&
            Entry->Width > 0 && Entry->Height > 0)
        {
            Order[OrderCount++] = i;
        }
    }

    for (i = 1; i < OrderCount; i++)
    {
        ULONG Key = Order[i];
        j = i;
        while (j > 0 &&
               RbtRootlessShouldDrawBefore(&g_Windows[Key], &g_Windows[Order[j - 1]]))
        {
            Order[j] = Order[j - 1];
            j--;
        }
        Order[j] = Key;
    }

    for (i = 0; i < OrderCount && Packed < RBT_ROOTLESS_MAX_PACKED; i++)
    {
        RBT_ROOTLESS_WINDOW *Entry = &g_Windows[Order[i]];
        ULONG CropW, CropH, RowBytes;
        ULONGLONG Needed64;
        ULONG Needed, Row;
        LONG X = Entry->ScreenRect.left + Entry->CropLeft;
        LONG Y = Entry->ScreenRect.top + Entry->CropTop;
        const UCHAR *SrcBase = Entry->CommittedBits ? (const UCHAR *)Entry->CommittedBits : (const UCHAR *)Entry->Bits;
        RBT_ROOTLESS_PACKED_WIN *Out;

        if (!SrcBase)
            continue;
        if (Entry->Width <= (ULONG)(Entry->CropLeft + Entry->CropRight) ||
            Entry->Height <= (ULONG)(Entry->CropTop + Entry->CropBottom))
        {
            continue;
        }
        CropW = Entry->Width - (ULONG)Entry->CropLeft - (ULONG)Entry->CropRight;
        CropH = Entry->Height - (ULONG)Entry->CropTop - (ULONG)Entry->CropBottom;
        if (CropW > MAXULONG / sizeof(ULONG))
            continue;
        RowBytes = CropW * sizeof(ULONG);
        Needed64 = (ULONGLONG)RowBytes * CropH;
        if (Needed64 == 0 || Needed64 > (ULONGLONG)(DstBytes - Offset))
            continue;
        Needed = (ULONG)Needed64;

        if (Entry->OwnerSurfaceId != 0)
        {
            PRBT_ROOTLESS_WINDOW Owner = RbtRootlessFindByIdLocked(Entry->OwnerSurfaceId);
            if (Owner)
            {
                X = Entry->RelX - Owner->CropLeft;
                Y = Entry->RelY - Owner->CropTop;
            }
        }

        Out = &Hdr->Windows[Packed];
        Out->SurfaceId = Entry->SurfaceId;
        Out->OwnerSurfaceId = Entry->OwnerSurfaceId;
        Out->Role = Entry->Role;
        Out->ZOrder = Entry->ZOrder;
        Out->X = X;
        Out->Y = Y;
        Out->Width = CropW;
        Out->Height = CropH;
        Out->PixelOffset = Offset;
        Out->Flags = (Entry->Visible ? 1U : 0U) | (Entry->HasSsd ? 2U : 0U);
        Out->CommitSeq = Entry->CommitSeq;
        Out->CropX = (ULONG)Entry->CropLeft;
        Out->CropY = (ULONG)Entry->CropTop;
        Out->Win32X = Entry->ScreenRect.left;
        Out->Win32Y = Entry->ScreenRect.top;
        Out->Pad = 0;
        RtlCopyMemory(Out->Title, Entry->Title, 32);

        for (Row = 0; Row < CropH; Row++)
        {
            const UCHAR *SrcRow = SrcBase +
                                  (ULONG)(Entry->CropTop + (LONG)Row) * Entry->Stride +
                                  (ULONG)Entry->CropLeft * sizeof(ULONG);
            PUCHAR DstRow = (PUCHAR)DstBase + Offset + Row * RowBytes;
            RtlCopyMemory(DstRow, SrcRow, RowBytes);
        }

        Offset = (Offset + Needed + 63U) & ~63U;
        if (Offset > DstBytes)
            Offset = DstBytes;
        Entry->Dirty = FALSE;
        Packed++;
    }
    Hdr->Count = Packed;
    RbtRootlessUnlock();

    return Packed;
}

BOOLEAN NTAPI RbtRootlessSelfTest(VOID)
{
    typedef struct _RBT_TEST_CTX
    {
        WND Desk;
        WND TopA;
        WND TopB;
        WND Popup;
        THREADINFO TiA;
        THREADINFO TiB;
        PROCESSINFO PiA;
        PROCESSINFO PiB;
    } RBT_TEST_CTX;

    RBT_TEST_CTX *Ctx;
    BOOLEAN PrevEnabled;
    PWND PrevDeskOverride;
    ULONG InitialActive;
    BOOLEAN Ok = FALSE;
    RBT_ROOTLESS_WINDOW SnapA, SnapB, SnapP;
    RBT_ROOTLESS_WINDOW *Slot;
    RBT_ROOTLESS_EVENT Ev;
    RBT_ROOTLESS_INPUT In, OutIn;
    ULONG SeenCreate = 0, SeenResize = 0, SeenPopupPos = 0;
    ULONG SeenShow = 0, SeenPresent = 0, SeenDestroy = 0;
    PULONG PixA, PixB;
    ULONG CountA, CountB, i;

    Ctx = ExAllocatePoolWithTag(PagedPool, sizeof(*Ctx), RBT_ROOTLESS_POOL_TAG);
    if (!Ctx)
        return FALSE;
    RtlZeroMemory(Ctx, sizeof(*Ctx));

    PrevEnabled = g_RootlessEnabled;
    PrevDeskOverride = g_TestDesktopOverride;
    RbtRootlessLock();
    InitialActive = RbtRootlessCountActiveLocked();
    RbtRootlessUnlock();

    Ctx->PiA.peProcess = (PEPROCESS)(ULONG_PTR)0x11110000ULL;
    Ctx->PiB.peProcess = (PEPROCESS)(ULONG_PTR)0x22220000ULL;
    Ctx->TiA.ppi = &Ctx->PiA;
    Ctx->TiB.ppi = &Ctx->PiB;

    Ctx->Desk.fnid = FNID_DESKTOP;
    UserHMSetHandle(&Ctx->Desk, (HWND)(ULONG_PTR)0xF0000001ULL);

    UserHMSetHandle(&Ctx->TopA, (HWND)(ULONG_PTR)0xF0010001ULL);
    Ctx->TopA.head.pti = &Ctx->TiA;
    Ctx->TopA.spwndParent = &Ctx->Desk;
    Ctx->TopA.style = WS_VISIBLE | WS_OVERLAPPEDWINDOW;
    Ctx->TopA.rcWindow.left = 100;
    Ctx->TopA.rcWindow.top = 120;
    Ctx->TopA.rcWindow.right = 164;
    Ctx->TopA.rcWindow.bottom = 168;
    Ctx->TopA.rcClient = Ctx->TopA.rcWindow;

    UserHMSetHandle(&Ctx->TopB, (HWND)(ULONG_PTR)0xF0010002ULL);
    Ctx->TopB.head.pti = &Ctx->TiB;
    Ctx->TopB.spwndParent = &Ctx->Desk;
    Ctx->TopB.style = WS_VISIBLE | WS_OVERLAPPEDWINDOW;
    Ctx->TopB.rcWindow.left = 110;
    Ctx->TopB.rcWindow.top = 130;
    Ctx->TopB.rcWindow.right = 174;
    Ctx->TopB.rcWindow.bottom = 178;
    Ctx->TopB.rcClient = Ctx->TopB.rcWindow;

    UserHMSetHandle(&Ctx->Popup, (HWND)(ULONG_PTR)0xF0010003ULL);
    Ctx->Popup.head.pti = &Ctx->TiA;
    Ctx->Popup.spwndParent = &Ctx->Desk;
    Ctx->Popup.spwndOwner = &Ctx->TopA;
    Ctx->Popup.style = WS_VISIBLE | WS_POPUP;
    Ctx->Popup.rcWindow.left = 125;
    Ctx->Popup.rcWindow.top = 155;
    Ctx->Popup.rcWindow.right = 157;
    Ctx->Popup.rcWindow.bottom = 175;
    Ctx->Popup.rcClient = Ctx->Popup.rcWindow;

    g_TestDesktopOverride = &Ctx->Desk;
    g_RootlessEnabled = TRUE;

    /* Drain any prior queued events/inputs so checks are deterministic. */
    while (RbtRootlessDequeueEvent(&Ev)) { }
    while (RbtRootlessDequeueInput(&OutIn)) { }

    if (!RbtRootlessSyncWindow(&Ctx->TopA) ||
        !RbtRootlessSyncWindow(&Ctx->TopB) ||
        !RbtRootlessSyncWindow(&Ctx->Popup))
    {
        goto cleanup;
    }

    RbtRootlessLock();
    Slot = RbtRootlessFindByHwndLocked(UserHMGetHandle(&Ctx->TopA));
    if (!Slot) { RbtRootlessUnlock(); goto cleanup; }
    SnapA = *Slot;
    Slot = RbtRootlessFindByHwndLocked(UserHMGetHandle(&Ctx->TopB));
    if (!Slot) { RbtRootlessUnlock(); goto cleanup; }
    SnapB = *Slot;
    Slot = RbtRootlessFindByHwndLocked(UserHMGetHandle(&Ctx->Popup));
    if (!Slot) { RbtRootlessUnlock(); goto cleanup; }
    SnapP = *Slot;
    RbtRootlessUnlock();

    /* Separate backing SURFOBJs. */
    if (!SnapA.Surface || !SnapB.Surface || !SnapP.Surface ||
        !SnapA.Bits || !SnapB.Bits || !SnapP.Bits ||
        SnapA.Surface == SnapB.Surface ||
        SnapA.Bitmap == SnapB.Bitmap ||
        SnapA.Bits == SnapB.Bits ||
        SnapA.SurfaceId == SnapB.SurfaceId ||
        SnapP.Surface == SnapA.Surface)
    {
        goto cleanup;
    }

    /* Accurate owner-relative popup offset. */
    if (SnapP.Role != RBT_ROOTLESS_ROLE_POPUP ||
        SnapP.OwnerHwnd != UserHMGetHandle(&Ctx->TopA) ||
        SnapP.OwnerSurfaceId != SnapA.SurfaceId ||
        SnapP.RelX != 25 || SnapP.RelY != 35)
    {
        goto cleanup;
    }

    /* Zero pixel bleed between isolated surfaces. */
    PixA = (PULONG)SnapA.Bits;
    PixB = (PULONG)SnapB.Bits;
    CountA = SnapA.BitsBytes / sizeof(ULONG);
    CountB = SnapB.BitsBytes / sizeof(ULONG);
    for (i = 0; i < CountA; i++) PixA[i] = 0xAA112233U;
    for (i = 0; i < CountB; i++) PixB[i] = 0xBB445566U;
    for (i = 0; i < CountA; i++) if (PixA[i] != 0xAA112233U) goto cleanup;
    for (i = 0; i < CountB; i++) if (PixB[i] != 0xBB445566U) goto cleanup;

    /* Resize reallocation on A without disturbing B. */
    Ctx->TopA.rcWindow.right = 196;
    Ctx->TopA.rcWindow.bottom = 184;
    if (!RbtRootlessSyncWindow(&Ctx->TopA))
        goto cleanup;

    RbtRootlessLock();
    Slot = RbtRootlessFindByHwndLocked(UserHMGetHandle(&Ctx->TopA));
    if (!Slot) { RbtRootlessUnlock(); goto cleanup; }
    SnapA = *Slot;
    RbtRootlessUnlock();

    if (SnapA.Width != 96 || SnapA.Height != 64 || SnapA.Stride != 96 * 4)
        goto cleanup;
    for (i = 0; i < CountB; i++) if (PixB[i] != 0xBB445566U) goto cleanup;

    /* Present / dirty tracking. */
    {
        RECTL Dirty = { 4, 5, 20, 25 };
        RbtRootlessMarkDirty(&Ctx->TopA, &Dirty);
    }

    /* Cross-owner input rejection and valid owner-translated delivery. */
    RtlZeroMemory(&In, sizeof(In));
    In.Type = RBT_ROOTLESS_INPUT_MOUSE_DOWN;
    In.X = 7;
    In.Y = 9;
    In.Button = 1;
    if (RbtRootlessInjectInput(SnapA.SurfaceId, Ctx->PiB.peProcess, &In))
        goto cleanup;
    if (!RbtRootlessInjectInput(SnapA.SurfaceId, Ctx->PiA.peProcess, &In))
        goto cleanup;
    if (!RbtRootlessDequeueInput(&OutIn))
        goto cleanup;
    if (OutIn.SurfaceId != SnapA.SurfaceId ||
        OutIn.ScreenX != Ctx->TopA.rcWindow.left + 7 ||
        OutIn.ScreenY != Ctx->TopA.rcWindow.top + 9)
    {
        goto cleanup;
    }

    /* Destroy A (must also clean up owned Popup) and B. */
    RbtRootlessDestroyWindow(&Ctx->TopA);
    RbtRootlessDestroyWindow(&Ctx->TopB);

    while (RbtRootlessDequeueEvent(&Ev))
    {
        switch (Ev.Type)
        {
            case RBT_ROOTLESS_EVENT_CREATE:    SeenCreate++; break;
            case RBT_ROOTLESS_EVENT_RESIZE:    SeenResize++; break;
            case RBT_ROOTLESS_EVENT_POPUP_POS: SeenPopupPos++; break;
            case RBT_ROOTLESS_EVENT_SHOW:      SeenShow++; break;
            case RBT_ROOTLESS_EVENT_PRESENT:   SeenPresent++; break;
            case RBT_ROOTLESS_EVENT_DESTROY:   SeenDestroy++; break;
            default: break;
        }
    }

    if (SeenCreate < 3 || SeenResize < 1 || SeenPopupPos < 1 ||
        SeenShow < 3 || SeenPresent < 1 || SeenDestroy < 3)
    {
        goto cleanup;
    }

    RbtRootlessLock();
    Ok = (RbtRootlessCountActiveLocked() == InitialActive);
    RbtRootlessUnlock();

cleanup:
    RbtRootlessDestroyWindow(&Ctx->Popup);
    RbtRootlessDestroyWindow(&Ctx->TopA);
    RbtRootlessDestroyWindow(&Ctx->TopB);
    while (RbtRootlessDequeueEvent(&Ev)) { }
    while (RbtRootlessDequeueInput(&OutIn)) { }
    g_TestDesktopOverride = PrevDeskOverride;
    g_RootlessEnabled = PrevEnabled;
    ExFreePoolWithTag(Ctx, RBT_ROOTLESS_POOL_TAG);
    if (Ok)
        DbgPrint("RBT Rootless: PASS (2 toplevels + popup + zero bleed + resize + destroy)\n");
    return Ok;
}
