#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>
#define MODULE_INVOLVED_IN_ARM3
#include <mm/ARM3/miarm.h>
#include "projection.h"
#include "volume.h"

extern PVOID PspSystemDllSection;
extern BOOLEAN NTAPI RbtInitNls(VOID);

/* The private PEB and TEB retain their normal secured VADs. Keep section
 * backing separate from the VAD's ControlArea (which would imply sharing). */
static struct { PMMVAD vad; PSECTION section; PEPROCESS process; } privateViews[191];

PMMPTE RbtLeaf(PMMVAD vad, ULONG_PTR va)
{
    ULONG_PTR vpn = va >> PAGE_SHIFT;
    if (vpn < vad->StartingVpn || vpn > vad->EndingVpn) return NULL;
    for (ULONG i = 0; i < RTL_NUMBER_OF(privateViews); i++) {
        if (privateViews[i].vad == vad && privateViews[i].process == PsGetCurrentProcess())
            return privateViews[i].section->Segment->PrototypePte + (vpn - vad->StartingVpn);
    }
    return NULL;
}

extern NTSTATUS NTAPI RbtResolvePrivate(PVOID, PMMPTE, BOOLEAN);
extern BOOLEAN RbtExternalProcess(PEPROCESS process);

/* The largest private VAD that a section can back. */
#define PRIVATE_PAGES 4096

/* A reservation this small may become a thread stack: BaseCreateStack asks for
 * one exactly as VirtualAlloc does. It uses the image's default reserve, or
 * rounds a larger commit up to a multiple of 1 MiB. */
static SIZE_T stack_reserve(PEPROCESS process)
{
    SIZE_T reserve = 0;
    PSECTION section = process->SectionObject;
    if (section && section->u.Flags.Image)
        reserve = ((PMM_IMAGE_SECTION_OBJECT)section->Segment)->ImageInformation.MaximumStackSize;
    if (reserve < 1 << 20) reserve = 1 << 20;
    if (reserve > PRIVATE_PAGES * PAGE_SIZE) reserve = PRIVATE_PAGES * PAGE_SIZE;
    return ALIGN_UP_BY(reserve, MM_VIRTMEM_GRANULARITY);
}

/* The PEB and TEBs are NoChange VADs and always stay in the aperture. Likely
 * stacks prefer it, because the executive itself writes to user stacks and
 * only the aperture lets it grow one. Other external data prefers the sparse
 * range, which consumes no section grant. */
ULONG RbtPlacePrivate(PMMVAD vad, ULONG_PTR base, SIZE_T size, ULONG_PTR highest, ULONG_PTR alignment)
{
    if (!vad->u.VadFlags.PrivateMemory || vad->u.VadFlags.VadType != VadNone || vad->u.VadFlags.NoChange ||
        !size || !RbtSparseProtection(vad->u.VadFlags.Protection)) return 0;
    PEPROCESS process = PsGetCurrentProcess();
    if (!RbtExternalProcess(process)) return 0;
    if (base) {
        base = ALIGN_DOWN_BY(base, alignment);
        if (RbtLowSparseAddress(base) && size <= RBT_LOW_SPARSE_END - base)
            return RBT_PLACE_LOW;
        if (RbtHighSparseAddress(base) && size <= RBT_SPARSE_END - base)
            return RBT_PLACE_SPARSE;
        return 0;
    }
    BOOLEAN canLow = size <= RBT_LOW_SPARSE_SIZE && highest >= RBT_LOW_SPARSE_BASE &&
                     size - 1 <= highest - RBT_LOW_SPARSE_BASE;
    BOOLEAN canHigh = size <= RBT_SPARSE_SIZE && highest >= RBT_SPARSE_BASE &&
                      size - 1 <= highest - RBT_SPARSE_BASE;
    if (!canLow && !canHigh) return 0;
    ULONG sparse = (canLow ? RBT_PLACE_LOW : 0) | (canHigh ? RBT_PLACE_SPARSE : 0);
    if (vad->u.VadFlags.Protection != MM_READWRITE || size > PRIVATE_PAGES * PAGE_SIZE)
        return sparse;
    if (!vad->u.VadFlags.MemCommit && size <= stack_reserve(process))
        return RBT_PLACE_APERTURE_FIRST | sparse;
    return sparse | RBT_PLACE_FALLBACK;
}

NTSTATUS NTAPI RbtFault(PVOID address, BOOLEAN write)
{
    if (RbtSparseAddress((ULONG_PTR)address)) return RbtSparseFault((ULONG_PTR)address, write);
    ULONG_PTR vpn = (ULONG_PTR)address >> PAGE_SHIFT;
    for (ULONG i = 0; i < RTL_NUMBER_OF(privateViews); i++) {
        PMMVAD vad = privateViews[i].vad;
        if (!vad || vpn < vad->StartingVpn || vpn > vad->EndingVpn ||
            privateViews[i].process != PsGetCurrentProcess()) continue;
        PMMPTE pte = RbtLeaf(vad, (ULONG_PTR)address);
        if (!pte || !pte->u.Long || pte->u.Hard.Valid) break;
        NTSTATUS status = RbtResolvePrivate(address, pte, write);
        if (status != STATUS_PAGE_FAULT_DEMAND_ZERO) return status;
        RbtCommit(privateViews[i].section->Segment->ControlArea, pte, 1);
        return STATUS_SUCCESS;
    }
    return write ? RbtCowFault((ULONG_PTR)address) : STATUS_ACCESS_VIOLATION;
}

NTSTATUS RbtPrivate(PMMVAD vad)
{
    ULONG i;
    for (i = 0; i < RTL_NUMBER_OF(privateViews); i++) if (!privateViews[i].vad) break;
    if (i == RTL_NUMBER_OF(privateViews)) return STATUS_NO_MEMORY;
    SIZE_T count = vad->EndingVpn - vad->StartingVpn + 1;
    if (vad->u.VadFlags.Protection != MM_READWRITE || count > PRIVATE_PAGES)
        return STATUS_INVALID_PAGE_PROTECTION;
    LARGE_INTEGER size;
    size.QuadPart = count * PAGE_SIZE;
    PSECTION section;
    NTSTATUS status = MmCreateSection((PVOID *)&section, SECTION_MAP_READ | SECTION_MAP_WRITE,
                                       NULL, &size, PAGE_READWRITE, SEC_RESERVE, NULL, NULL);
    if (!NT_SUCCESS(status)) return status;
    status = RbtProject(section->Segment->ControlArea, (PVOID)(vad->StartingVpn << PAGE_SHIFT),
                        0, count, vad->u.VadFlags.Protection);
    if (!NT_SUCCESS(status)) { ObDereferenceObject(section); return status; }
    privateViews[i].vad = vad;
    privateViews[i].section = section;
    privateViews[i].process = PsGetCurrentProcess();
    if (vad->u.VadFlags.MemCommit) {
        MMPTE pte = {0};
        pte.u.Soft.Protection = vad->u.VadFlags.Protection;
        for (SIZE_T j = 0; j < count; j++) section->Segment->PrototypePte[j] = pte;
    }
    return STATUS_SUCCESS;
}

static VOID drop_image(PMMVAD vad);

VOID RbtDropPrivate(PMMVAD vad)
{
    if (RbtSparse(vad)) {
        /* Process teardown. The VAD has left the tree, so a refusal means the
         * host and executive disagree about who owns these pages. */
        if (!NT_SUCCESS(RbtSparseRelease(vad))) __builtin_trap();
        return;
    }
    PEPROCESS process = PsGetCurrentProcess();
    for (ULONG i = 0; i < RTL_NUMBER_OF(privateViews); i++) {
        if (privateViews[i].vad != vad || privateViews[i].process != process) continue;
        PSECTION section = privateViews[i].section;
        RbtUnproject(section->Segment->ControlArea, (PVOID)(vad->StartingVpn << PAGE_SHIFT));
        privateViews[i].vad = NULL;
        privateViews[i].section = NULL;
        privateViews[i].process = NULL;
        ObDereferenceObject(section);
        return;
    }
    if (vad->u.VadFlags.VadType == VadImageMap) drop_image(vad);
    /* KUSER_SHARED_DATA and the initial image loans belong to the root. */
    if (vad->u.VadFlags.MemCommit) __builtin_trap();
}

#define RBT_CLIENT_BASE 0x8000000000ULL
/* Image windows, matching volume.c. Nothing may be admitted between them. */
#define RBT_IMAGE_END       0x4000000u
#define RBT_EXTERNAL_START 0x10200000u
#define RBT_EXTERNAL_END   0x3fc00000u
#define RBT_FIXED_EXE_RVA  0x3fc00000u
#define RBT_FIXED_EXE_END  0x3fe00000u
#define RBT_FIXED_EXE_BASE 0x140000000ULL
#define RBT_FIXED_EXE_SIZE (RBT_FIXED_EXE_END - RBT_FIXED_EXE_RVA)
/* The host takes an image's page count, less one, in 18 bits. */
C_ASSERT(((RBT_FIXED_EXE_END - RBT_EXTERNAL_START) >> PAGE_SHIFT) <= (1u << 18));

static inline ULONG_PTR rbt_image_va(ULONG rva)
{
    return rva >= RBT_FIXED_EXE_RVA ? RBT_FIXED_EXE_BASE + (rva - RBT_FIXED_EXE_RVA)
                                    : RBT_CLIENT_BASE + rva;
}

static inline ULONG rbt_image_rva(ULONG_PTR va)
{
    return (va >= RBT_FIXED_EXE_BASE && va < RBT_FIXED_EXE_BASE + RBT_FIXED_EXE_SIZE)
        ? RBT_FIXED_EXE_RVA + (ULONG)(va - RBT_FIXED_EXE_BASE)
        : (ULONG)(va - RBT_CLIENT_BASE);
}

/* Boot images already have fixed W^X views. File-backed images instead
 * activate their fixed views from referenced sections, not pathname input. */
typedef struct {
    UNICODE_STRING path;
    PUCHAR base;
    PVOID section;
} IMAGE_GRANT;
static IMAGE_GRANT dll = {RTL_CONSTANT_STRING(L"\\SystemRoot\\System32\\ntdll.dll"), (PUCHAR)0x8001400000ULL};
static IMAGE_GRANT app = {RTL_CONSTANT_STRING(L"\\SystemRoot\\System32\\autochk.exe"), (PUCHAR)0x8001800000ULL};

typedef struct {
    PMMVAD vad;
    PSECTION section; /* Referenced for file-backed views only. */
    BOOLEAN writable;
} IMAGE_VIEW;

typedef struct {
    IMAGE_VIEW view;
    BOOLEAN loaded;
} MODULE_VIEW;

/* A view of a DLL or an EXE from W:, which has no place in the catalog. The host chose its
 * address, and built its pages for this view alone. */
typedef struct {
    LIST_ENTRY link;
    IMAGE_VIEW view;
} FILE_VIEW;

/* The immutable file catalog is shared; section references, live VADs
 * and temporary IAT protection belong to the process that mapped them. */
typedef struct {
    LIST_ENTRY link;
    PEPROCESS process;
    ULONG views;
    BOOLEAN droppedWritable;
    LIST_ENTRY files; /* Of FILE_VIEW, under clientsLock. */
    IMAGE_VIEW executable;
    MODULE_VIEW modules[];
} CLIENT_IMAGES;

static LIST_ENTRY clients;
static KSPIN_LOCK clientsLock;
static struct {
    HANDLE id;
    BOOLEAN linked, baseLoaded, retired;
} csrAudit;

static CLIENT_IMAGES *client_images(PEPROCESS process, BOOLEAN reserveView)
{
    KIRQL irql;
    KeAcquireSpinLock(&clientsLock, &irql);
    CLIENT_IMAGES *images = NULL;
    for (PLIST_ENTRY link = clients.Flink; link != &clients; link = link->Flink) {
        CLIENT_IMAGES *candidate = CONTAINING_RECORD(link, CLIENT_IMAGES, link);
        if (candidate->process == process) {
            if (reserveView) ++candidate->views;
            images = candidate;
            break;
        }
    }
    KeReleaseSpinLock(&clientsLock, irql);
    return images;
}

/* NT sets the kernel-only SectionBaseAddress once, after RbtMapImage succeeds,
 * and unmapping never clears it. The answer therefore outlives every image
 * view. Compare the address only: the image may already be gone. */
BOOLEAN RbtExternalProcess(PEPROCESS process)
{
    ULONG_PTR base = (ULONG_PTR)process->SectionBaseAddress;
    return (base >= RBT_CLIENT_BASE + RBT_EXTERNAL_START &&
            base < RBT_CLIENT_BASE + RBT_EXTERNAL_END) ||
           (base >= RBT_FIXED_EXE_BASE &&
            base < RBT_FIXED_EXE_BASE + RBT_FIXED_EXE_SIZE);
}

/* The address creation lock of the process keeps a view that was found. */
static FILE_VIEW *file_view(CLIENT_IMAGES *images, PMMVAD vad)
{
    FILE_VIEW *found = NULL;
    KIRQL irql;
    if (!images) return NULL;
    KeAcquireSpinLock(&clientsLock, &irql);
    for (PLIST_ENTRY link = images->files.Flink; !found && link != &images->files; link = link->Flink) {
        FILE_VIEW *candidate = CONTAINING_RECORD(link, FILE_VIEW, link);
        if (candidate->view.vad == vad) found = candidate;
    }
    KeReleaseSpinLock(&clientsLock, irql);
    return found;
}

static VOID unlink_file_view(FILE_VIEW *file)
{
    KIRQL irql;
    KeAcquireSpinLock(&clientsLock, &irql);
    RemoveEntryList(&file->link);
    KeReleaseSpinLock(&clientsLock, irql);
    ExFreePoolWithTag(file, 'fIbR');
}

static IMAGE_VIEW *mapped_image(CLIENT_IMAGES *images, PMMVAD vad)
{
    if (!images) return NULL;
    if (images->executable.vad == vad) return &images->executable;
    for (ULONG i = 0; i < RBT_BOOT_MEDIA->Count; ++i) {
        if (images->modules[i].view.vad == vad) return &images->modules[i].view;
    }
    FILE_VIEW *file = file_view(images, vad);
    return file ? &file->view : NULL;
}

extern LONG64 RbtCall(ULONG);

static VOID close_file_image(ULONG rva)
{
    /* The unmap and process cleanup callers are still in the owning root. */
    if (RbtCall(0x3f000000u | (rva >> 16))) __builtin_trap();
}

static VOID release_file_image(PSECTION section, ULONG rva)
{
    close_file_image(rva);
    InterlockedDecrement(&((PMM_IMAGE_SECTION_OBJECT)section->Segment)->MapCount);
    ObDereferenceObject(section);
}

static VOID release_client_view(CLIENT_IMAGES *images)
{
    KIRQL irql;
    KeAcquireSpinLock(&clientsLock, &irql);
    BOOLEAN last = !--images->views;
    if (last) RemoveEntryList(&images->link);
    KeReleaseSpinLock(&clientsLock, irql);
    if (last) {
        if (csrAudit.id && csrAudit.id == images->process->UniqueProcessId)
            csrAudit.retired = !images->droppedWritable;
        ExFreePool(images);
    }
}

static VOID drop_image(PMMVAD vad)
{
    CLIENT_IMAGES *images = client_images(PsGetCurrentProcess(), FALSE);
    IMAGE_VIEW *view = mapped_image(images, vad);
    if (!view) return; /* NTDLL's boot grant has no mutable IAT view. */

    PSECTION section = view->section;
    FILE_VIEW *file = file_view(images, vad);
    images->droppedWritable |= view->writable;
    if (file) {
        unlink_file_view(file);
    } else {
        view->vad = NULL;
        view->writable = FALSE;
        view->section = NULL;
    }
    if (section)
        release_file_image(section, rbt_image_rva(vad->StartingVpn << PAGE_SHIFT));
    release_client_view(images);
}

ULONG RbtImageProtection(PMMVAD vad, ULONG_PTR address);

/* The caller holds the address creation lock, and has checked that the pages from
 * start to end, inclusive, are in the view. */
NTSTATUS RbtProtectImage(PMMVAD vad, ULONG_PTR start, ULONG_PTR end, ULONG access, PULONG old)
{
    CLIENT_IMAGES *images = client_images(PsGetCurrentProcess(), FALSE);
    IMAGE_VIEW *image = mapped_image(images, vad);
    if (!image) return STATUS_INVALID_PAGE_PROTECTION;
    if (RbtExternalProcess(PsGetCurrentProcess())) {
        ULONG mode;
        switch (access & 0xFFu) {
        case PAGE_READONLY: mode = 0; break;
        case PAGE_READWRITE:
        case PAGE_WRITECOPY: mode = 1; break;
        case PAGE_EXECUTE:
        case PAGE_EXECUTE_READ: mode = 2; break;
        case PAGE_EXECUTE_READWRITE:
        case PAGE_EXECUTE_WRITECOPY: mode = 3; break;
        default: return STATUS_INVALID_PAGE_PROTECTION;
        }
        if (end < start || (end >> PAGE_SHIFT) > vad->EndingVpn) return STATUS_INVALID_PAGE_PROTECTION;
        ULONG prev = RbtImageProtection(vad, start);
        if (!prev) prev = PAGE_READONLY;
        for (ULONG_PTR at = start; at <= end; at += PAGE_SIZE) {
            (VOID)*(const volatile UCHAR *)at;
            ULONG pg = rbt_image_rva(at) >> PAGE_SHIFT;
            if (RbtCall(0x31000000u | (mode << 20) | pg))
                return STATUS_ACCESS_DENIED;
        }
        *old = prev;
        return STATUS_SUCCESS;
    }
    if (access != PAGE_READWRITE && access != PAGE_READONLY) return STATUS_INVALID_PAGE_PROTECTION;
    {
        /* Some linkers (including binutils 2.42) put .idata in a writable section, or name no IAT,
         * and Ldr then asks for what the pages allow anyway. */
        ULONG_PTR at = start;
        while (at <= end && RbtImageProtection(vad, at) == access) at += PAGE_SIZE;
        if (at > end) {
            *old = access;
            return STATUS_SUCCESS;
        }
    }
    ULONG_PTR base = vad->StartingVpn << PAGE_SHIFT;
    PIMAGE_DATA_DIRECTORY iat = &RtlImageNtHeader((PVOID)base)->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IAT];
    ULONG_PTR first = base + iat->VirtualAddress;
    if (!iat->Size || start != PAGE_ROUND_DOWN(first) || end + 1 != PAGE_ROUND_UP(first + iat->Size) ||
        end < start || (end >> PAGE_SHIFT) > vad->EndingVpn) return STATUS_INVALID_PAGE_PROTECTION;
    BOOLEAN next = access == PAGE_READWRITE;
    if (next != image->writable) {
        /* Resolve every leaf before changing permissions. The host accepts
         * one or two pages per turn; Shell32's IAT spans three. */
        if (next && image->section)
            for (ULONG_PTR at = start; at <= end; at += PAGE_SIZE)
                (VOID)*(const volatile UCHAR *)at;
        ULONG firstPage = rbt_image_rva(start) >> PAGE_SHIFT;
        ULONG lastPage = rbt_image_rva(end) >> PAGE_SHIFT;
        /* Bit 23: writable; bit 22: two pages; bits 0-17: first page. */
        ULONG op = 0x3c000000u | (next ? 0x800000 : 0);
        for (ULONG page = firstPage; page <= lastPage; page += 2) {
            if (RbtCall(op | page | (page < lastPage ? 0x400000 : 0))) {
                while (page > firstPage) {
                    page -= 2;
                    if (RbtCall((op ^ 0x800000) | page | 0x400000)) __builtin_trap();
                }
                return STATUS_ACCESS_DENIED;
            }
        }
    }
    *old = image->writable ? PAGE_READWRITE : PAGE_READONLY;
    image->writable = next;
    return STATUS_SUCCESS;
}

/* The projected image has no Windows hardware PTEs. Derive VirtualQuery's
 * per-page protection from its admitted PE, including Ldr's IAT write window. */
ULONG RbtImageProtection(PMMVAD vad, ULONG_PTR address)
{
    ULONG_PTR base = vad->StartingVpn << PAGE_SHIFT;
    ULONG_PTR offset = address - base;
    PIMAGE_NT_HEADERS nt = RtlImageNtHeader((PVOID)base);
    if (offset < nt->OptionalHeader.SizeOfHeaders) return PAGE_READONLY;
    PIMAGE_DATA_DIRECTORY iat = &nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IAT];
    if (iat->Size && offset >= PAGE_ROUND_DOWN(iat->VirtualAddress) &&
        offset < iat->VirtualAddress + iat->Size) {
        IMAGE_VIEW *image = mapped_image(client_images(PsGetCurrentProcess(), FALSE), vad);
        if (image && image->writable) return PAGE_READWRITE;
    }
    PIMAGE_SECTION_HEADER section = IMAGE_FIRST_SECTION(nt);
    for (ULONG i = 0; i < nt->FileHeader.NumberOfSections; ++i, ++section) {
        if (offset < section->VirtualAddress) break;
        if (offset - section->VirtualAddress >= max(section->Misc.VirtualSize, section->SizeOfRawData))
            continue;
        /* Packaged images leave these out. The host maps those of a DLL from W:. */
        if ((section->Characteristics & IMAGE_SCN_MEM_DISCARDABLE) &&
            !file_view(client_images(PsGetCurrentProcess(), FALSE), vad)) break;
        if (section->Characteristics & IMAGE_SCN_MEM_EXECUTE) return PAGE_EXECUTE_READ;
        return (section->Characteristics & IMAGE_SCN_MEM_WRITE) ? PAGE_READWRITE : PAGE_READONLY;
    }
    return 0;
}

static BOOLEAN bind_image(IMAGE_GRANT *image, PHANDLE handle)
{
    PIMAGE_NT_HEADERS nt = RtlImageNtHeader(image->base);
    if (!nt || nt->OptionalHeader.ImageBase != (ULONG_PTR)image->base) return FALSE;
    LARGE_INTEGER size;
    size.QuadPart = nt->OptionalHeader.SizeOfImage;
    NTSTATUS status = ZwCreateSection(handle, SECTION_MAP_READ | SECTION_MAP_EXECUTE | SECTION_QUERY,
                                      NULL, &size, PAGE_READWRITE, SEC_COMMIT, NULL);
    if (!NT_SUCCESS(status)) return FALSE;
    status = ObReferenceObjectByHandle(*handle, SECTION_MAP_EXECUTE, MmSectionObjectType,
                                       KernelMode, &image->section, NULL);
    if (!NT_SUCCESS(status)) return FALSE;
    PVOID view = NULL;
    SIZE_T length = 0;
    status = MmMapViewInSessionSpace(image->section, &view, &length);
    if (!NT_SUCCESS(status)) return FALSE;
    if (length != (SIZE_T)size.QuadPart) return FALSE;
    RtlCopyMemory(view, image->base, nt->OptionalHeader.SizeOfHeaders);
    PIMAGE_SECTION_HEADER section = IMAGE_FIRST_SECTION(nt);
    for (ULONG i = 0; i < nt->FileHeader.NumberOfSections; i++, section++) {
        if (section->Characteristics & IMAGE_SCN_MEM_DISCARDABLE) continue;
        SIZE_T bytes = max(section->SizeOfRawData, section->Misc.VirtualSize);
        if (bytes) RtlCopyMemory((PUCHAR)view + section->VirtualAddress,
                                 image->base + section->VirtualAddress, bytes);
    }
    return NT_SUCCESS(MmUnmapViewInSessionSpace(view));
}

/* The caller is already in process's address space. */
static NTSTATUS map_image(PEPROCESS process, PUCHAR base, SIZE_T size, PMMVAD *view)
{
    NTSTATUS status = PsChargeProcessNonPagedPoolQuota(process, sizeof(MMVAD_LONG));
    if (!NT_SUCCESS(status)) return status;
    PMMVAD vad = ExAllocatePoolZero(NonPagedPool, sizeof(MMVAD_LONG), 'ldaV');
    if (!vad) {
        PsReturnProcessNonPagedPoolQuota(process, sizeof(MMVAD_LONG));
        return STATUS_NO_MEMORY;
    }
    vad->u.VadFlags.NoChange = TRUE;
    vad->u.VadFlags.Protection = MM_EXECUTE_READ;
    vad->u.VadFlags.VadType = VadImageMap;
    vad->u2.VadFlags2.LongVad = TRUE;
    ULONG_PTR address = (ULONG_PTR)base;
    /* The owner may be called by unmap as soon as insertion publishes the VAD. */
    *view = vad;
    status = MiInsertVadEx(vad, &address, size, MmUserProbeAddress - 1, MM_VIRTMEM_GRANULARITY, 0);
    if (!NT_SUCCESS(status)) {
        *view = NULL;
        ExFreePool(vad);
        PsReturnProcessNonPagedPoolQuota(process, sizeof(MMVAD_LONG));
    }
    return status;
}

/* Already attached to the mapping process. The referenced SEC_IMAGE and
 * its parsed size authorize the first read of the relocated PE headers. An
 * image that the host has loaded from W: is admitted already. This compares it
 * with NT's own parse, and closes it if they differ. */
static NTSTATUS admit_file_image(PSECTION section, ULONG rva, BOOLEAN dllImage, BOOLEAN loaded, PSIZE_T size)
{
    PMM_IMAGE_SECTION_OBJECT image = (PMM_IMAGE_SECTION_OBJECT)section->Segment;
    const SECTION_IMAGE_INFORMATION *info = &image->ImageInformation;
    SIZE_T length = info->ImageFileSize;
    ULONG limit = rva >= RBT_FIXED_EXE_RVA ? RBT_FIXED_EXE_END :
                  rva >= RBT_EXTERNAL_START ? RBT_EXTERNAL_END : RBT_IMAGE_END;
    /* The window bounds the length: the low one is itself 0x4000 pages. */
    if (length < sizeof(IMAGE_NT_HEADERS) ||
        (rva & (MM_VIRTMEM_GRANULARITY - 1)) || rva >= limit ||
        PAGE_ROUND_UP(length) > limit - rva ||
        !!(info->ImageCharacteristics & IMAGE_FILE_DLL) != dllImage) {
        if (loaded) close_file_image(rva);
        return STATUS_INVALID_IMAGE_FORMAT;
    }
    if (*size && *size != length) {
        if (loaded) close_file_image(rva);
        return STATUS_INVALID_VIEW_SIZE;
    }

    ULONG pages = BYTES_TO_PAGES(length);
    /* Select the image, then admit its full extent. */
    if (!loaded && (RbtCall(0x35000000u | (rva >> 16)) || RbtCall(0x36000000u | (pages - 1))))
        return STATUS_ACCESS_DENIED;

    PUCHAR base = (PUCHAR)rbt_image_va(rva);
    /* NT computed the entry point from the file's own base. Only an image from W: is
     * anywhere else. */
    ULONG_PTR entry = (ULONG_PTR)info->TransferAddress;
    if (loaded) entry += (ULONG_PTR)base - (ULONG_PTR)image->BasedAddress;
    PIMAGE_NT_HEADERS nt;
    if (!NT_SUCCESS(RtlImageNtHeaderEx(0, base, length, &nt)) ||
        (SIZE_T)((PUCHAR)nt - base) > length - sizeof(*nt) ||
        nt->OptionalHeader.ImageBase != (ULONG_PTR)base ||
        nt->OptionalHeader.SizeOfImage != length || nt->FileHeader.Machine != info->Machine ||
        !!(nt->FileHeader.Characteristics & IMAGE_FILE_DLL) != dllImage ||
        (!dllImage && (ULONG_PTR)base + nt->OptionalHeader.AddressOfEntryPoint != entry)) {
        close_file_image(rva);
        return STATUS_INVALID_IMAGE_FORMAT;
    }

    /* Even the executable's process-owned reference can go before VAD cleanup. */
    ObReferenceObject(section);
    InterlockedIncrement(&image->MapCount);
    *size = length;
    return STATUS_SUCCESS;
}

NTSTATUS NTAPI RbtMapImage(PEPROCESS process, PVOID section, PVOID *out,
                           PUNICODE_STRING path, POBJECT_NAME_INFORMATION *audit)
{
    IMAGE_GRANT *image = section == dll.section ? &dll : section == app.section ? &app : NULL;
    if (!section) return STATUS_INVALID_IMAGE_FORMAT;
    IMAGE_GRANT executable;
    const RBT_FILE *file = NULL;
    if (!image) {
        PSECTION object = section;
        if (!object->u.Flags.Image || object != process->SectionObject) return STATUS_INVALID_IMAGE_FORMAT;
        PMM_IMAGE_SECTION_OBJECT parsed = (PMM_IMAGE_SECTION_OBJECT)object->Segment;
        file = RbtImageFile(parsed->FileObject);
        if (!file) return STATUS_INVALID_IMAGE_FORMAT;
        executable.base = (PUCHAR)rbt_image_va(file->ImageRva);
        executable.path = parsed->FileObject->FileName;
        executable.section = section;
        image = &executable;
    }

    POBJECT_NAME_INFORMATION name = NULL;
    if (audit) {
        *audit = NULL;
        name = ExAllocatePoolZero(NonPagedPool, sizeof(*name) + image->path.MaximumLength, TAG_SEPA);
        if (!name) return STATUS_NO_MEMORY;
        name->Name.Buffer = (PWCHAR)(name + 1);
        name->Name.MaximumLength = image->path.MaximumLength;
        RtlCopyUnicodeString(&name->Name, &image->path);
    }
    CLIENT_IMAGES *images = NULL;
    NTSTATUS status = STATUS_NO_MEMORY;
    if (image != &dll) {
        images = ExAllocatePoolZero(NonPagedPool,
                                    sizeof(*images) + RBT_BOOT_MEDIA->Count * sizeof(MODULE_VIEW), 'mIbR');
        if (!images) goto fail;
        InitializeListHead(&images->files);
    }

    KAPC_STATE apc;
    PMMVAD vad;
    KeStackAttachProcess(&process->Pcb, &apc);
    SIZE_T length = 0;
    BOOLEAN external = file && file->ImageRva >= RBT_EXTERNAL_START;
    BOOLEAN gpuDenied = FALSE;
    if (file) {
        status = admit_file_image(section, file->ImageRva, FALSE, FALSE, &length);
    } else {
        PIMAGE_NT_HEADERS nt = RtlImageNtHeader(image->base);
        status = nt ? STATUS_SUCCESS : STATUS_INVALID_IMAGE_FORMAT;
        if (nt) length = nt->OptionalHeader.SizeOfImage;
    }
    if (NT_SUCCESS(status)) {
        /* admit_file_image has already authorized the executable. This only
         * asks the host to let the attached root use the GPU and the network.
         * Ask once for each, independently; a denied root runs without that
         * service. A later map failure discards the root. */
        if (external) {
            gpuDenied = RbtCall(0x34000000u) != 0;
            (void)RbtCall(0x34000002u);
        }
        status = map_image(process, image->base, length, &vad);
        if (!NT_SUCCESS(status) && file) release_file_image(section, file->ImageRva);
    }
    if (NT_SUCCESS(status) && images) {
        images->process = process;
        images->views = 1;
        images->executable.vad = vad;
        if (file) images->executable.section = section;
        KIRQL irql;
        KeAcquireSpinLock(&clientsLock, &irql);
        InsertTailList(&clients, &images->link);
        KeReleaseSpinLock(&clientsLock, irql);
    }
    KeUnstackDetachProcess(&apc);
    if (!NT_SUCCESS(status)) goto fail;
    if (external) {
        ULONG root = (ULONG)process->Pcb.DirectoryTableBase[0];
        DbgPrint("Desktop: admitted %S root %lu\n", file->Name, root);
        if (gpuDenied) DbgPrint("Desktop: GPU unavailable for %S root %lu\n", file->Name, root);
    }

    if (audit) *audit = name;
    if (path) *path = image->path;
    *out = image->base;
    return STATUS_SUCCESS;

fail:
    if (images) ExFreePool(images);
    if (name) ExFreePoolWithTag(name, TAG_SEPA);
    return status;
}

/* Map a DLL or an EXE from W:. Only the external program's process may: the host has
 * a grant for that launch alone, and refuses any other root. Each view is loaded
 * anew, already relocated to the address that the host picks. An EXE is a view like
 * any other: it is not the root's executable, and RbtMapImage makes no process of it. */
static NTSTATUS map_loaded_image(PSECTION section, PEPROCESS process, PVOID *out, PSIZE_T size)
{
    PMM_IMAGE_SECTION_OBJECT image = (PMM_IMAGE_SECTION_OBJECT)section->Segment;
    PFILE_OBJECT source = image->FileObject;
    BOOLEAN dllImage = (image->ImageInformation.ImageCharacteristics & IMAGE_FILE_DLL) != 0;
    if (!RbtExternalProcess(process)) return STATUS_ACCESS_DENIED;
    if (*out) return STATUS_CONFLICTING_ADDRESSES;

    CLIENT_IMAGES *images = client_images(process, TRUE);
    if (!images) return STATUS_ACCESS_DENIED;
    FILE_VIEW *file = ExAllocatePoolZero(NonPagedPool, sizeof(*file), 'fIbR');
    ULONG rva = 0;
    SIZE_T length = *size;
    NTSTATUS status = file ? RbtLoadCowImage(source, &rva) : STATUS_NO_MEMORY;
    if (NT_SUCCESS(status)) status = admit_file_image(section, rva, dllImage, TRUE, &length);
    if (NT_SUCCESS(status)) {
        KIRQL irql;
        PUCHAR base = (PUCHAR)(RBT_CLIENT_BASE + rva);
        file->view.section = section;
        KeAcquireSpinLock(&clientsLock, &irql);
        InsertTailList(&images->files, &file->link);
        KeReleaseSpinLock(&clientsLock, irql);
        status = map_image(process, base, length, &file->view.vad);
        if (NT_SUCCESS(status)) {
            /* From here on an unmap may free the record. */
            DbgPrint("Mapped %wZ at %p\n", &source->FileName, base);
            *out = base;
            *size = length;
            return status;
        }
        unlink_file_view(file);
        file = NULL;
        release_file_image(section, rva);
    }
    if (file) ExFreePoolWithTag(file, 'fIbR');
    release_client_view(images);
    return status;
}

/* The file and the pre-relocated layout are two grants for the same PE.
 * Only a real file-backed image section parsed by NT can activate it. */
NTSTATUS NTAPI RbtMapFileImage(PSECTION section, PEPROCESS process, PVOID *out, PSIZE_T size)
{
    if (process != PsGetCurrentProcess() || !section->u.Flags.Image) return STATUS_ACCESS_DENIED;
    PMM_IMAGE_SECTION_OBJECT image = (PMM_IMAGE_SECTION_OBJECT)section->Segment;
    if (RbtCowImage(image->FileObject)) return map_loaded_image(section, process, out, size);
    const RBT_FILE *file = RbtImageFile(image->FileObject);
    if (!file) return STATUS_ACCESS_DENIED;
    PUCHAR base = (PUCHAR)(RBT_CLIENT_BASE + file->ImageRva);
    if (*out && *out != base) return STATUS_CONFLICTING_ADDRESSES;

    CLIENT_IMAGES *images = client_images(process, TRUE);
    if (!images) return STATUS_ACCESS_DENIED;
    MODULE_VIEW *module = &images->modules[file - RBT_BOOT_MEDIA->Files];
    SIZE_T length = *size;
    NTSTATUS status = module->view.section ? STATUS_CONFLICTING_ADDRESSES :
                      admit_file_image(section, file->ImageRva, TRUE, FALSE, &length);
    if (NT_SUCCESS(status)) {
        /* Transfer the reserved view count and the admission before the VAD
         * becomes visible to the native unmap path. */
        BOOLEAN wasLoaded = module->loaded;
        module->loaded = TRUE;
        module->view.section = section;
        status = map_image(process, base, length, &module->view.vad);
        if (NT_SUCCESS(status)) {
            DbgPrint("Mapped %S at %p\n", file->Name, base);
            *out = base;
            *size = length;
            return status;
        }
        module->loaded = wasLoaded;
        module->view.section = NULL;
        release_file_image(section, file->ImageRva);
    }
    release_client_view(images);
    return status;
}

static BOOLEAN has_directory(PCWSTR path)
{
    UNICODE_STRING name;
    OBJECT_ATTRIBUTES attr;
    HANDLE handle;
    RtlInitUnicodeString(&name, path);
    InitializeObjectAttributes(&attr, &name, OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE, NULL, NULL);
    return NT_SUCCESS(ZwOpenDirectoryObject(&handle, DIRECTORY_QUERY, &attr)) && NT_SUCCESS(ZwClose(handle));
}

BOOLEAN NTAPI RbtCheckServer(HANDLE child)
{
    PEPROCESS process;
    if (!NT_SUCCESS(ObReferenceObjectByHandle(child, PROCESS_QUERY_INFORMATION, PsProcessType,
                                              KernelMode, (PVOID *)&process, NULL))) return FALSE;
    BOOLEAN ok = FALSE;
    if (ExAcquireRundownProtection(&process->RundownProtect)) {
        KAPC_STATE apc;
        KeStackAttachProcess(&process->Pcb, &apc);
        CLIENT_IMAGES *images = client_images(process, FALSE);
        ok = ExpDefaultErrorPort && ExpDefaultErrorPortProcess == process &&
             process->ActiveThreads && process->Win32Process && process->Peb &&
             process->Peb->ReadOnlySharedMemoryBase && process->Peb->ReadOnlyStaticServerData &&
             images && images->modules[0].view.vad && images->modules[1].view.vad && images->modules[2].view.vad;
        KeUnstackDetachProcess(&apc);
        ExReleaseRundownProtection(&process->RundownProtect);
    }
    ok = ok && has_directory(L"\\Windows\\WindowStations") && has_directory(L"\\BaseNamedObjects\\Restricted");
    if (!ok) DbgPrint("CSR readiness: exit=%08lx active=%lu win32=%p port=%p\n",
                      process->ExitStatus, process->ActiveThreads, process->Win32Process, ExpDefaultErrorPort);
    ObDereferenceObject(process);
    return ok;
}

static BOOLEAN imports_target(PUCHAR image, PVOID target)
{
    ULONG size;
    PVOID *imports = RtlImageDirectoryEntryToData(image, TRUE, IMAGE_DIRECTORY_ENTRY_IAT, &size);
    if (!imports || !target) return FALSE;
    for (ULONG i = 0; i < size / sizeof(*imports); i++) {
        if (imports[i] == target) return TRUE;
    }
    return FALSE;
}

/* NT notifies the last thread's exit in the real client context, before
 * PspDeleteProcess destroys the VADs and RBT retires the address space. */
static VOID NTAPI capture_csr_exit(HANDLE parent, HANDLE id, BOOLEAN create)
{
    if (create) return;
    PEPROCESS process = PsGetCurrentProcess();
    if (process->UniqueProcessId != id || process->SectionObject != app.section) return;
    CLIENT_IMAGES *images = client_images(process, FALSE);
    if (!images || !images->executable.vad || !images->modules[0].view.vad) return;

    csrAudit.id = id;
    csrAudit.baseLoaded = images->modules[1].loaded;
    PVOID server = (PVOID)(RBT_CLIENT_BASE + RBT_BOOT_MEDIA->Files[0].ImageRva);
    csrAudit.linked = imports_target(app.base, RtlFindExportedRoutineByName(server, "CsrServerInitialization"));
}

BOOLEAN NTAPI RbtServerRan(HANDLE id, BOOLEAN baseServer)
{
    return NT_SUCCESS(PsSetCreateProcessNotifyRoutine(capture_csr_exit, TRUE)) &&
           csrAudit.id == id && csrAudit.linked && csrAudit.retired &&
           csrAudit.baseLoaded == baseServer && has_directory(L"\\Windows") &&
           has_directory(L"\\BaseNamedObjects\\Restricted") == baseServer;
}

extern BOOLEAN NTAPI RbtChildParameters(PEPROCESS, PCWSTR, PCWSTR);

BOOLEAN NTAPI RbtCreateClientThread(HANDLE child, PHANDLE threadHandle, PCWSTR command, PCLIENT_ID cid)
{
    PEPROCESS process;
    NTSTATUS status = ObReferenceObjectByHandle(child, PROCESS_CREATE_THREAD, PsProcessType,
                                                KernelMode, (PVOID *)&process, NULL);
    if (!NT_SUCCESS(status)) return FALSE;
    if (!RbtChildParameters(process, app.path.Buffer, command)) {
        ObDereferenceObject(process);
        return FALSE;
    }

    KAPC_STATE apc;
    KeStackAttachProcess(&process->Pcb, &apc);
    PIMAGE_OPTIONAL_HEADER image = &RtlImageNtHeader(app.base)->OptionalHeader;
    PVOID entry = app.base + image->AddressOfEntryPoint;
    SIZE_T reserve = image->SizeOfStackReserve, commit = image->SizeOfStackCommit;
    KeUnstackDetachProcess(&apc);
    ULONG before = KeGetCurrentPrcb()->MmDemandZeroCount;
    status = RtlCreateUserThread(child, NULL, TRUE, 0, reserve, commit, entry, process->Peb, threadHandle, cid);
    PETHREAD thread;
    BOOLEAN ok = NT_SUCCESS(status) && cid->UniqueProcess == process->UniqueProcessId &&
                 NT_SUCCESS(PsLookupThreadByThreadId(cid->UniqueThread, &thread));
    if (ok) {
        PTEB teb = thread->Tcb.Teb;
        KeStackAttachProcess(&process->Pcb, &apc);
        ok = thread->ThreadsProcess == process && thread->Tcb.SuspendCount == 1 &&
             thread->StartAddress == entry && teb && teb->NtTib.Self == (PNT_TIB)teb &&
             teb->ProcessEnvironmentBlock == process->Peb && teb->ClientId.UniqueThread == cid->UniqueThread &&
             (ULONG_PTR)teb->NtTib.StackBase - (ULONG_PTR)teb->DeallocationStack == reserve &&
             (ULONG_PTR)teb->NtTib.StackBase - (ULONG_PTR)teb->NtTib.StackLimit == commit &&
             KeGetCurrentPrcb()->MmDemandZeroCount - before == BYTES_TO_PAGES(sizeof(TEB));
        if (ok) {
            volatile ULONG *first = teb->NtTib.StackLimit;
            before = KeGetCurrentPrcb()->MmDemandZeroCount;
            ok = *first == 0;
            *first = 0x6e745354;
            ok = ok && *first == 0x6e745354 && KeGetCurrentPrcb()->MmDemandZeroCount == before + 1;
            *first = 0;
        }
        KeUnstackDetachProcess(&apc);
        ObDereferenceObject(thread);
    }
    ObDereferenceObject(process);
    return ok;
}

static volatile ULONG *writable_datum(PIMAGE_NT_HEADERS nt)
{
    PIMAGE_SECTION_HEADER section = IMAGE_FIRST_SECTION(nt);
    for (ULONG i = 0; i < nt->FileHeader.NumberOfSections; ++i, ++section) {
        ULONG flags = section->Characteristics;
        if ((flags & (IMAGE_SCN_MEM_WRITE | IMAGE_SCN_MEM_EXECUTE | IMAGE_SCN_MEM_DISCARDABLE)) ==
            IMAGE_SCN_MEM_WRITE && section->Misc.VirtualSize >= sizeof(ULONG))
            return (volatile ULONG *)(app.base + section->VirtualAddress);
    }
    return NULL;
}

static BOOLEAN autochk_view(PEPROCESS process, PETHREAD thread, PUCHAR entry, UCHAR opcode)
{
    PTEB teb = thread->Tcb.Teb;
    return PsGetCurrentProcess() == process && teb->ClientId.UniqueThread == thread->Cid.UniqueThread &&
           app.base + RtlImageNtHeader(app.base)->OptionalHeader.AddressOfEntryPoint == entry &&
           *entry == opcode &&
           imports_target(app.base, RtlFindExportedRoutineByName(dll.base, "NtTerminateProcess"));
}

static BOOLEAN prove_twins(PETHREAD first, PETHREAD second)
{
    PEPROCESS origin = PsGetCurrentProcess(), a = first->ThreadsProcess, b = second->ThreadsProcess;
    PTEB teb = first->Tcb.Teb;
    if (origin != PsInitialSystemProcess || a == b || a == origin || b == origin ||
        !a->Pcb.DirectoryTableBase[0] || !b->Pcb.DirectoryTableBase[0] ||
        a->Pcb.DirectoryTableBase[0] == b->Pcb.DirectoryTableBase[0] ||
        a->SectionObject != app.section || b->SectionObject != app.section ||
        first->Tcb.SuspendCount != 1 || second->Tcb.SuspendCount != 1 ||
        !teb || teb != second->Tcb.Teb || first->StartAddress != second->StartAddress) return FALSE;

    KAPC_STATE outer, inner;
    BOOLEAN ok = FALSE;
    KeStackAttachProcess(&a->Pcb, &outer);
    PIMAGE_NT_HEADERS nt = RtlImageNtHeader(app.base);
    volatile ULONG *data = writable_datum(nt);
    PUCHAR entry = app.base + nt->OptionalHeader.AddressOfEntryPoint;
    UCHAR opcode = *entry;
    volatile ULONG *error = &teb->LastErrorValue;
    if (!data || entry != first->StartAddress || *error || !autochk_view(a, first, entry, opcode))
        goto detach;

    ULONG saved = *data;
    ULONG valueA = saved ^ 0x13579bdf, valueB = saved ^ 0x2468ace0;
    *data = valueA;
    *error = 1;

    /* Exactly the same VAs now refer to the second child's pristine data. */
    KeStackAttachProcess(&b->Pcb, &inner);
    BOOLEAN distinct = autochk_view(b, second, entry, opcode) && *data == saved && !*error;
    if (distinct) {
        *data = valueB;
        *error = 2;
    }
    KeUnstackDetachProcess(&inner);
    ok = distinct && *data == valueA && *error == 1 && autochk_view(a, first, entry, opcode);

    if (distinct) {
        KeStackAttachProcess(&b->Pcb, &inner);
        ok = (autochk_view(b, second, entry, opcode) && *data == valueB && *error == 2) && ok;
        *data = saved;
        *error = 0;
        KeUnstackDetachProcess(&inner);
    }
    *data = saved;
    *error = 0;

detach:
    KeUnstackDetachProcess(&outer);
    return ok && PsGetCurrentProcess() == origin;
}

BOOLEAN NTAPI RbtProveClientTwins(const CLIENT_ID *ids)
{
    PETHREAD first, second;
    if (!NT_SUCCESS(PsLookupThreadByThreadId(ids[0].UniqueThread, &first))) return FALSE;
    BOOLEAN ok = NT_SUCCESS(PsLookupThreadByThreadId(ids[1].UniqueThread, &second));
    if (ok) {
        ok = prove_twins(first, second);
        ObDereferenceObject(second);
    }
    ObDereferenceObject(first);
    return ok;
}

BOOLEAN NTAPI RbtInitChildImages(PLOADER_PARAMETER_BLOCK loader, PHANDLE executable, BOOLEAN csr)
{
    HANDLE system;
    InitializeListHead(&clients);
    KeInitializeSpinLock(&clientsLock);
    if (RBT_SESSION_BOOT) RtlInitUnicodeString(&app.path, L"\\SystemRoot\\System32\\smss.exe");
    else if (csr) RtlInitUnicodeString(&app.path, L"\\SystemRoot\\System32\\csrss.exe");
    if (!RbtInitNls() || !bind_image(&dll, &system)) return FALSE;
    PspSystemDllBase = dll.base;
    PspSystemDllSection = dll.section;
    if (!NT_SUCCESS(ZwClose(system)) || !bind_image(&app, executable) ||
        !PsInitSystem(loader) || !PspSystemDllEntryPoint) return FALSE;
    return !csr || RBT_BOOT_MEDIA->Count > 2 ||
           NT_SUCCESS(PsSetCreateProcessNotifyRoutine(capture_csr_exit, FALSE));
}

BOOLEAN NTAPI RbtCreateChild(HANDLE executable, PHANDLE child, BOOLEAN csr)
{
    NTSTATUS status = ZwCreateProcess(child, PROCESS_ALL_ACCESS, NULL, NtCurrentProcess(), FALSE,
                                      executable, NULL, NULL);
    if (!NT_SUCCESS(status)) return FALSE;
    PEPROCESS process, lookup;
    if (!NT_SUCCESS(ObReferenceObjectByHandle(*child, PROCESS_QUERY_INFORMATION, PsProcessType,
                                              KernelMode, (PVOID *)&process, NULL))) return FALSE;
    BOOLEAN ok = NT_SUCCESS(PsLookupProcessByProcessId(process->UniqueProcessId, &lookup));
    if (ok) {
        KAPC_STATE apc;
        KeStackAttachProcess(&process->Pcb, &apc);
        ok = process == lookup && process != PsInitialSystemProcess && process->SectionObject == app.section &&
             process->ProcessInSession && process->Session == MmSessionSpace &&
             process->ObjectTable && process->ObjectTable != PsInitialSystemProcess->ObjectTable &&
             process->Token.Object != PsInitialSystemProcess->Token.Object &&
             process->Peb && process->Peb->ImageBaseAddress == app.base &&
             process->Peb->ImageSubsystem == IMAGE_SUBSYSTEM_NATIVE &&
             process->Peb->SessionId == MmSessionSpace->SessionId &&
             process->Peb->CriticalSectionTimeout.QuadPart < 0 &&
             RtlCompareMemory(process->Peb->AnsiCodePageData, (PVOID)0x8000e10000ULL, 66082) == 66082 &&
             strcmp((PCSTR)process->ImageFileName, RBT_SESSION_BOOT ? "smss.exe" : csr ? "csrss.exe" : "autochk.exe") == 0;
        KeUnstackDetachProcess(&apc);
        ObDereferenceObject(lookup);
    }
    ObDereferenceObject(process);
    return ok;
}
