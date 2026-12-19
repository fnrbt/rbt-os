/* Stock: observe the USER section request. Hosted: back the real section
 * objects with explicit session grants and inspect the initialized tables. */
#include <win32k.h>

struct image {
    PVOID base;
    ULONG size;
    PVOID entry;
};
#include "images.h"
#include "addresses.h"

int PrepareExecutive(void);

static LDR_DATA_TABLE_ENTRY modules[sizeof(images) / sizeof(images[0])];
static DRIVER_OBJECT driver;
static const UCHAR arguments[] = {
#define SVC_(name, count) (count) * sizeof(void *),
#include <w32ksvc64.h>
#undef SVC_
};

static BOOLEAN registered(void)
{
    const KSERVICE_TABLE_DESCRIPTOR *table = (PKSERVICE_TABLE_DESCRIPTOR)VA_KeServiceDescriptorTableShadow + 1;
    if (table->Base != VA_Win32kSSDT || table->Number != VA_Win32kSSPT || table->Count ||
        table->Limit != ARRAYSIZE(arguments) || table->Limit != *(ULONG *)VA_Win32kNumberOfSysCalls)
        return FALSE;
    for (ULONG i = 0; i < table->Limit; ++i)
        if (table->Base[i] - (ULONG_PTR)driver.DriverStart >= driver.DriverSize ||
            table->Number[i] != arguments[i])
            return FALSE;
    return *(PVOID *)VA_hModuleWin == driver.DriverStart && (PVOID)driver.DriverUnload == VA_DriverUnload &&
           *(PVOID *)VA_PspW32ProcessCallout == VA_Win32kProcessCallback &&
           *(PVOID *)VA_PspW32ThreadCallout == VA_Win32kThreadCallback &&
           *(PVOID *)VA_ExpWindowStationObjectParse == VA_IntWinStaObjectParse &&
           *(PVOID *)VA_ExpDesktopObjectDelete == VA_IntDesktopObjectDelete &&
           *(PVOID *)VA_KeGdiFlushUserBatch == VA_NtGdiFlushUserBatch &&
           *(PVOID *)VA_PopEventCallout == VA_IntHandlePowerEvent;
}

#ifdef RBT_HOSTED
#include "client.h"
C_ASSERT(sizeof(PFNCLIENT) == 23 * sizeof(PVOID));
C_ASSERT(sizeof(PFNCLIENTWORKER) == 11 * sizeof(PVOID));
C_ASSERT(sizeof(USERCONNECT) == 0x240);
#include "grants.h"
#include "../framebuf/host.h"

#define IMAGE_GRANT(Name) { VA_##Name##File, SIZE_##Name##File, VA_##Name##View, SIZE_##Name##View }
static const RBT_IMAGE_GRANT clientImages[] = {
    [RbtImageCsrss] = IMAGE_GRANT(Csr),
    [RbtImageNtdll] = IMAGE_GRANT(Dll),
    [RbtImageCsrsrv] = IMAGE_GRANT(Server),
    [RbtImageBasesrv] = IMAGE_GRANT(Base),
    [RbtImageWinsrv] = IMAGE_GRANT(Win),
    [RbtImageAdvapi32] = IMAGE_GRANT(Dep0),
    [RbtImageAdvapi32Vista] = IMAGE_GRANT(Dep1),
    [RbtImageGdi32] = IMAGE_GRANT(Dep2),
    [RbtImageKernel32] = IMAGE_GRANT(Dep3),
    [RbtImageKernel32Vista] = IMAGE_GRANT(Dep4),
    [RbtImageMsvcrt] = IMAGE_GRANT(Dep5),
    [RbtImageNtdllVista] = IMAGE_GRANT(Dep6),
    [RbtImageRpcrt4] = IMAGE_GRANT(Dep7),
    [RbtImageUser32] = IMAGE_GRANT(Dep8),
    [RbtImageWs2_32] = IMAGE_GRANT(Dep9),
    [RbtImageWs2help] = IMAGE_GRANT(Dep10),
};
C_ASSERT(sizeof(clientImages) / sizeof(clientImages[0]) == RbtImageCount);
#undef IMAGE_GRANT

PVOID DisplayOpen(void);
int DisplayPresent(void);

static ULONG clientIdentity;
/* Prelinked images have no filesystem loader behind them. Publish the
 * instance's pinned DXG image before starting any USER client, so EngLoadImage
 * and EngFindImageProcAddress use the ordinary Win32k loader list. */
static int BindDxg(void)
{
    static SYSTEM_GDI_DRIVER_INFORMATION info = {
        .DriverName = RTL_CONSTANT_STRING(L"\\SystemRoot\\System32\\drivers\\dxg.sys"),
        .ImageAddress = VA_DxgImage,
        .ImageLength = SIZE_DxgImage
    };
    static LDEVOBJ image = { .pGdiDriverInfo = &info, .ldevtype = LDEV_IMAGE, .cRefs = 1 };
    PLIST_ENTRY list = VA_gleLdevListHead;
    PIMAGE_DOS_HEADER dos = info.ImageAddress;
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || (ULONG)dos->e_lfanew > SIZE_DxgImage - sizeof(IMAGE_NT_HEADERS))
        return 217;
    PIMAGE_NT_HEADERS nt = (PVOID)((PUCHAR)dos + dos->e_lfanew);
    IMAGE_DATA_DIRECTORY exports = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_EXPORT];
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->OptionalHeader.SizeOfImage != SIZE_DxgImage ||
        !exports.VirtualAddress || exports.Size < sizeof(IMAGE_EXPORT_DIRECTORY) ||
        exports.Size > SIZE_DxgImage || exports.VirtualAddress > SIZE_DxgImage - exports.Size ||
        nt->OptionalHeader.AddressOfEntryPoint >= SIZE_DxgImage || image.leLink.Flink)
        return 218;
    info.EntryPoint = (PUCHAR)dos + nt->OptionalHeader.AddressOfEntryPoint;
    info.ExportSectionPointer = (PVOID)((PUCHAR)dos + exports.VirtualAddress);
    InsertHeadList(list, &image.leLink);
    return 0;
}
static int display(void)
{
    PVOID borrowed = DisplayOpen();
    PVOID base = borrowed ? borrowed : VA_Headless;
    PDEVICE_OBJECT (NTAPI *create)(PVOID, SIZE_T) = VA_RbtVideoDevice;
    BOOLEAN (NTAPI *enable)(PDEVICE_OBJECT, PFN_DrvEnableDriver, PVOID, SIZE_T, ULONG) = VA_RbtEnableSurface;
    PDEVICE_OBJECT device = create(base, SIZE_Headless);
    if (!device) return 141;
    if (!enable(device, VA_DrvEnableDriver, base, SIZE_Headless, clientIdentity)) return 142;
    struct fb_frame frame;
    if (!((__typeof__(&fb_device_frame))VA_fb_device_frame)(device, &frame) ||
        frame.base != base || frame.width != 640 || frame.height != 480 ||
        frame.stride != 2560 || frame.length != SIZE_Headless || frame.bits_per_pixel != 32 ||
        frame.red_mask != 0xff0000 || frame.green_mask != 0xff00 || frame.blue_mask != 0xff)
        return 143;
    return borrowed ? DisplayPresent() : 0;
}
static struct binding {
    PVOID base;
    SIZE_T capacity, requested;
    PVOID section;
} bindings[] = {
    { VA_UserHeap, SIZE_UserHeap, SIZE_UserHeap },
    { VA_Gdi, SIZE_Gdi, sizeof(GDI_HANDLE_TABLE) },
    { VA_Refs, SIZE_Refs, GDI_HANDLE_COUNT * sizeof(ULONG) },
};

/* Only kernel-owned, page-file-backed mappings for this launch. No name
 * lookup, replacement section objects, or implicit access to another root. */
NTSTATUS NTAPI SectionBoundary(PVOID object, PVOID *base, PSIZE_T size)
{
    PSECTION section = object;
    if (!section || !section->Segment || !section->u.Flags.Commit ||
        section->InitialPageProtection != PAGE_READWRITE)
        return STATUS_NOT_MAPPED_VIEW;
    for (ULONG i = 0; i < ARRAYSIZE(bindings); ++i)
    {
        struct binding *b = &bindings[i];
        SIZE_T extent = ROUND_TO_PAGES(b->requested);
        if (!b->section && extent <= b->capacity && section->SizeOfSection.QuadPart == extent &&
            (!*size || *size == b->requested))
        {
            b->section = section;
            *base = b->base;
            *size = extent;
            return STATUS_SUCCESS;
        }
    }
    return STATUS_NOT_MAPPED_VIEW;
}

BOOLEAN SessionGrant(PVOID section, PVOID *alias, PSIZE_T extent)
{
    for (ULONG i = 0; i < 2; ++i)
    {
        const struct binding *b = &bindings[i];
        if (section && b->section == section)
        {
            *alias = (PUCHAR)b->base + b->capacity;
            *extent = ROUND_TO_PAGES(b->requested);
            return TRUE;
        }
    }
    return FALSE;
}

static int CheckGui(PVOID process, PVOID thread)
{
    PPROCESSINFO owner = process;
    PTHREADINFO current = thread;
    PTEB teb = NtCurrentTeb();
    if (!owner || !current || current->ppi != owner || current != teb->Win32ThreadInfo ||
        !current->MessageQueue || !(current->TIF_flags & TIF_GUITHREADINITIALIZED) ||
        !current->pEventQueueServer || !current->hEventQueueClient) return 206;
    if (!(owner->W32PF_flags & W32PF_PROCESSCONNECTED) || !owner->pPoolDcAttr ||
        owner->HeapMappings.KernelMapping != VA_UserHeap ||
        owner->HeapMappings.UserMapping != (PUCHAR)VA_UserHeap + SIZE_UserHeap ||
        teb->ProcessEnvironmentBlock->GdiSharedHandleTable != (PUCHAR)VA_Gdi + SIZE_Gdi)
        return 207;
    return 0;
}

static BOOLEAN stockHandle(HGDIOBJ handle)
{
    ULONG index = GDI_HANDLE_GET_INDEX(handle);
    if (!GDI_HANDLE_IS_STOCKOBJ(handle) || index < RESERVE_ENTRIES_COUNT ||
        index >= *(ULONG *)VA_gulFirstUnused || index >= GDI_HANDLE_COUNT)
        return FALSE;
    PENTRY entry = (PENTRY)VA_Gdi + index;
    return entry->ObjectOwner.ulObj == 0 && entry->einfo.pobj &&
           entry->einfo.pobj->hHmgr == handle && entry->FullUnique == (ULONG_PTR)handle >> 16;
}

int CheckUser(void);
static int checkEngine(void)
{
    PVOID info = *(PVOID *)VA_gpsi;
    ULONG_PTR offset = (ULONG_PTR)info - (ULONG_PTR)VA_UserHeap;
    unsigned status = 0;
    if (!registered() || !bindings[0].section || !bindings[1].section || !bindings[2].section ||
        *(PVOID *)VA_GlobalUserHeapSection != bindings[0].section ||
        *(PVOID *)VA_gpvGdiHdlTblSection != bindings[1].section ||
        *(PVOID *)VA_GlobalUserHeap != VA_UserHeap || offset > SIZE_UserHeap - sizeof(*gpsi) ||
        *(PVOID *)VA_gpentHmgr != VA_Gdi || *(PVOID *)VA_GdiHandleTable != VA_Gdi ||
        *(PVOID *)VA_gpaulRefCount != VA_Refs || !*(PVOID *)VA_gpaLookasideList ||
        !*(PVOID *)VA_gppalDefault || !*(PVOID *)VA_ghsemPDEV || !*(PVOID *)VA_ghsemLDEVList ||
        !*(PVOID *)VA_ghsemGraphicsDeviceList || !*(PVOID *)VA_gpldevWin32k ||
        !*(PVOID *)VA_psurfDefaultBitmap || !*(PVOID *)VA_pbrDefaultBrush)
        status = 131;
    HGDIOBJ (APIENTRY *getStock)(INT) = VA_NtGdiGetStockObject;
    static const INT indices[] = { WHITE_BRUSH, BLACK_BRUSH, BLACK_PEN, DEFAULT_BITMAP,
                                   SYSTEM_FONT, DEFAULT_GUI_FONT, DEFAULT_PALETTE };
    for (ULONG i = 0; !status && i < ARRAYSIZE(indices); ++i)
        if (!stockHandle(getStock(indices[i]))) status = 133 + i;
    for (ULONG i = 0; !status && i < NUM_SYSCOLORS; ++i)
        if (!stockHandle(((PSERVERINFO)info)->ahbrSystem[i])) status = 140;
    for (ULONG i = 0; !status && i < ARRAYSIZE(bindings); ++i)
    {
        const struct binding *b = &bindings[i];
        const volatile UCHAR *owner = b->base;
        const volatile UCHAR *alias = owner + b->capacity;
        for (SIZE_T n = 0; n < b->requested; ++n)
            if (owner[n] != alias[n]) { status = 132; break; }
    }
    return status;
}
#else
__attribute__((noreturn)) NTSTATUS NTAPI SectionBoundary(
    PVOID *section, ACCESS_MASK access, POBJECT_ATTRIBUTES attributes, PLARGE_INTEGER bytes,
    ULONG protect, ULONG flags, HANDLE file, PFILE_OBJECT object)
{
    unsigned status = 0;
    if (section != VA_GlobalUserHeapSection || *section || access != SECTION_ALL_ACCESS ||
        attributes || !bytes || bytes->QuadPart != 1024 * 1024 || protect != PAGE_READWRITE ||
        flags != (SEC_RESERVE | 1) || file || object)
        status = 101;
    else if (!registered())
        status = 102;
    __asm__ volatile("syscall" : : "a"(0x10062), "D"((ULONG_PTR)status) : "rcx", "r11", "memory");
    __builtin_unreachable();
}

#endif
int Observe(unsigned identity)
{
    PLIST_ENTRY head = VA_PsLoadedModuleList;
#ifdef RBT_HOSTED
    const unsigned last = 3;
#else
    const unsigned last = 2;
#endif
    if (!identity || identity > last || head->Flink || head->Blink ||
        ((PKSERVICE_TABLE_DESCRIPTOR)VA_KeServiceDescriptorTableShadow)[1].Base ||
        *(PVOID *)VA_PspW32ProcessCallout)
        return 103;
    InitializeListHead(head);
    for (ULONG i = 0; i < ARRAYSIZE(images); ++i)
    {
        PLDR_DATA_TABLE_ENTRY entry = &modules[i];
        entry->DllBase = images[i].base;
        entry->SizeOfImage = images[i].size;
        entry->EntryPoint = images[i].entry;
        entry->LoadCount = 1;
        InsertTailList(head, &entry->InLoadOrderLinks);
        if (entry->EntryPoint == VA_DriverEntry)
        {
            driver.DriverStart = entry->DllBase;
            driver.DriverSize = entry->SizeOfImage;
            driver.DriverSection = entry;
            driver.DriverInit = entry->EntryPoint;
        }
    }
    if (!driver.DriverInit)
        return 104;
    driver.Type = IO_TYPE_DRIVER;
    driver.Size = sizeof(driver);
#ifdef RBT_HOSTED
    clientIdentity = identity;
    return PrepareExecutive();
}

int MountRegistry(void);
int RunDriver(void)
{
    int status = MountRegistry();
    if (status) return status;
    if (driver.DriverInit(&driver, NULL) != STATUS_SUCCESS)
        return 105;
    status = checkEngine();
    if (!status) status = CheckUser();
    if (!status && clientIdentity == 3) status = BindDxg();
    if (!status)
        status = ((__typeof__(&RbtClient))VA_RbtClient)(clientImages,
                    (PUCHAR)VA_ClientStack + SIZE_ClientStack,
                    (PUCHAR)VA_InitialStack + SIZE_InitialStack, CheckGui, clientIdentity == 3);
    return status ? status : display();
#else
    int status = PrepareExecutive();
    if (status) return status;
    driver.DriverInit(&driver, NULL);
    return 105; /* Stock profile must reach the first section request. */
#endif
}
