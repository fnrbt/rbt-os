#include <ntoskrnl.h>
#include "volume.h"

#define RBT_VOLUME_BASE 0x8000000000ULL
#define RBT_MEDIA_START 0xc000000UL
#define RBT_MEDIA_END   0x10000000UL
#define RBT_IMAGE_START 0x1900000UL
#define RBT_IMAGE_END   0x4000000UL
#define RBT_EXTERNAL_START 0x10200000UL
#define RBT_EXTERNAL_END   0x3fc00000UL
#define RBT_FIXED_EXE_START 0x3fc00000UL
#define RBT_FIXED_EXE_END   0x3fe00000UL
#define RBT_IMAGE_ALIGN 0x10000UL
#define RBT_REACTOS_PATH L"\\ReactOS"
#define RBT_GLOBALIZATION_PATH RBT_REACTOS_PATH L"\\Globalization"
#define RBT_WINSXS_PATH RBT_REACTOS_PATH L"\\WinSxS"
#define RBT_SXS_STEM(version) \
    L"amd64_microsoft.windows.common-controls_6595b64144ccf1df_" version L"_none_deadbeef"
#define RBT_SXS_STEM_5 RBT_SXS_STEM(L"5.82.2600.2982")
#define RBT_SXS_STEM_6 RBT_SXS_STEM(L"6.0.2600.2982")
#define RBT_SXS_VC80_STEM \
    L"amd64_microsoft.vc80.crt_1fc8b3b9a1e18e3b_8.0.50727.762_none_deadbeef"

#define RBT_VOLUME_TAG 'loVR'

/* As documents.c explains, ntoskrnl exports this as FsRtlIsNameInExpression. */
extern BOOLEAN NTAPI RtlIsNameInExpression(PUNICODE_STRING, PUNICODE_STRING, BOOLEAN, PWCH);

C_ASSERT(sizeof(RBT_FILE) == 112);
C_ASSERT(FIELD_OFFSET(RBT_MEDIA, Files) == 8);
C_ASSERT(sizeof(RBT_MEDIA) == 8 + 109 * 112);
/* No file data can overlap the inventory or the directory: both are below it. */
C_ASSERT(RBT_BOOT_INVENTORY_BASE + PAGE_SIZE <= RBT_VOLUME_BASE + RBT_MEDIA_START);
C_ASSERT(RBT_BOOT_MEDIA_BASE + RBT_MEDIA_PAGES * PAGE_SIZE <= RBT_VOLUME_BASE + RBT_MEDIA_START);

/* The nodes are the base directories, the media's files, and then, only if there is
 * an RBT_SXS_MEDIA, its directories, manifests and image links. */
enum {
    VolumeRoot,
    VolumeReactOS,
    VolumeSystem32,
    VolumeGlobalization,
    VolumeSorting,
    VolumeFonts,
    VolumeDirectoryCount,
    VolumeWinSxS = VolumeDirectoryCount,
    VolumeSxsManifests,
    VolumeSxsAssemblies, /* One per version. */
    VolumeSxsVc80 = VolumeSxsAssemblies + RBT_SXS_COUNT,
    VolumeDirectoryEnd,
    VolumeSxsDirectoryCount = VolumeDirectoryEnd - VolumeDirectoryCount,
    VolumeSxsNodeCount = VolumeSxsDirectoryCount + 2 * RBT_SXS_COUNT,
};

/* Each canonical prefix includes the separator before a child name. */
static const struct {
    ULONG Parent;
    UNICODE_STRING Prefix;
} volume_directories[VolumeDirectoryEnd] = {
    [VolumeRoot] = {VolumeRoot, RTL_CONSTANT_STRING(L"\\")},
    [VolumeReactOS] = {VolumeRoot, RTL_CONSTANT_STRING(RBT_REACTOS_PATH L"\\")},
    [VolumeSystem32] = {VolumeReactOS, RTL_CONSTANT_STRING(RBT_REACTOS_PATH L"\\System32\\")},
    [VolumeGlobalization] = {VolumeReactOS, RTL_CONSTANT_STRING(RBT_GLOBALIZATION_PATH L"\\")},
    [VolumeSorting] = {VolumeGlobalization, RTL_CONSTANT_STRING(RBT_GLOBALIZATION_PATH L"\\Sorting\\")},
    [VolumeFonts] = {VolumeReactOS, RTL_CONSTANT_STRING(RBT_REACTOS_PATH L"\\Fonts\\")},
    [VolumeWinSxS] = {VolumeReactOS, RTL_CONSTANT_STRING(RBT_WINSXS_PATH L"\\")},
    [VolumeSxsManifests] = {VolumeWinSxS, RTL_CONSTANT_STRING(RBT_WINSXS_PATH L"\\Manifests\\")},
    [VolumeSxsAssemblies] = {VolumeWinSxS, RTL_CONSTANT_STRING(RBT_WINSXS_PATH L"\\" RBT_SXS_STEM_5 L"\\")},
    [VolumeSxsAssemblies + 1] = {VolumeWinSxS, RTL_CONSTANT_STRING(RBT_WINSXS_PATH L"\\" RBT_SXS_STEM_6 L"\\")},
    [VolumeSxsVc80] = {VolumeWinSxS, RTL_CONSTANT_STRING(RBT_WINSXS_PATH L"\\" RBT_SXS_VC80_STEM L"\\")},
};

/* In the order of RBT_SXS_MEDIA.Manifests and of the assembly directories. */
static const struct {
    ULONG Length;
    UNICODE_STRING Name;
} volume_manifests[RBT_SXS_COUNT] = {
    {2032, RTL_CONSTANT_STRING(RBT_SXS_STEM_5 L".manifest")},
    {1611, RTL_CONSTANT_STRING(RBT_SXS_STEM_6 L".manifest")},
};

typedef struct {
    FSRTL_COMMON_FCB_HEADER Header;
    SECTION_OBJECT_POINTERS Sections;
    ERESOURCE Resource;
    SHARE_ACCESS Shares;
    const RBT_FILE *File;
    UNICODE_STRING Name;
    ULONG Directory; /* The one that holds a file, or a directory's own. */
} RBT_VOLUME_NODE;

typedef struct {
    ULONG Count;      /* Every node after the base directories. */
    ULONG MediaCount; /* Those of RBT_MEDIA, which come first. */
    ULONG DirectoryMask;
    RBT_VOLUME_NODE Nodes[];
} RBT_VOLUME;

/* DEVICE_OBJECT.Size is a USHORT that covers the device and its extension. Leave
 * room to align the extension's end to 16 bytes. */
C_ASSERT(sizeof(DEVICE_OBJECT) + sizeof(RBT_VOLUME) +
         (VolumeDirectoryCount + RBT_FILE_MAX + VolumeSxsNodeCount) * sizeof(RBT_VOLUME_NODE) + 15 <= 0xffff);

/* The search of one directory file object, in nonpaged pool from create to close.
 * Duplicates of a handle share it, and separate opens each have their own. Only
 * opens with FILE_LIST_DIRECTORY get one, so opening a file allocates nothing. */
typedef struct {
    KGUARDED_MUTEX Lock;    /* Covers the other fields. */
    BOOLEAN Searched;       /* The first query fixed the pattern. */
    BOOLEAN IgnoreCase;
    ULONG Next;             /* 0 is ".", 1 is "..", then each node after the root. */
    UNICODE_STRING Pattern; /* Empty if every name matches. */
} RBT_VOLUME_SEARCH;

/* Only lent to the synchronous IoCreateDriver initializer by the boot thread. */
static const RBT_MEDIA *volume_boot_media;
static NTSTATUS NTAPI volume_driver_init(PDRIVER_OBJECT driver, PUNICODE_STRING registryPath);

static BOOLEAN volume_file_name(const RBT_FILE *file, UNICODE_STRING *name)
{
    ULONG length = 0;
    for (; length < RTL_NUMBER_OF(file->Name); ++length) {
        WCHAR ch = file->Name[length];
        if (!ch) break;
        if (ch < L' ') return FALSE;
        switch (ch) {
        case L'\\': case L'/': case L':': case L'*': case L'?':
        case L'"': case L'<': case L'>': case L'|':
            return FALSE;
        }
    }
    if (!length || length == RTL_NUMBER_OF(file->Name) ||
        file->Name[length - 1] == L' ' || file->Name[length - 1] == L'.')
        return FALSE;

    name->Buffer = (PWSTR)file->Name;
    name->Length = length * sizeof(WCHAR);
    name->MaximumLength = name->Length + sizeof(WCHAR);
    return TRUE;
}

static BOOLEAN volume_is_font(const UNICODE_STRING *name)
{
    static const UNICODE_STRING fonts[] = {
        RTL_CONSTANT_STRING(L"tahoma.ttf"),
        RTL_CONSTANT_STRING(L"tahomabd.ttf"),
        RTL_CONSTANT_STRING(L"Marlett.ttf"),
    };
    for (ULONG i = 0; i < RTL_NUMBER_OF(fonts); ++i)
        if (RtlEqualUnicodeString(name, &fonts[i], TRUE)) return TRUE;
    return FALSE;
}

/* Image admission checks the full mapped size against the same windows. */
static BOOLEAN volume_image_rva(ULONG rva)
{
    return !(rva & (RBT_IMAGE_ALIGN - 1)) &&
           ((rva >= RBT_IMAGE_START && rva < RBT_IMAGE_END) ||
            (rva >= RBT_EXTERNAL_START && rva < RBT_EXTERNAL_END) ||
            (rva >= RBT_FIXED_EXE_START && rva < RBT_FIXED_EXE_END));
}

static BOOLEAN volume_extent(const RBT_FILE *file)
{
    return !file->Reserved && file->Offset >= RBT_MEDIA_START && file->Offset < RBT_MEDIA_END &&
           !(file->Offset & (PAGE_SIZE - 1)) && file->Length && file->Length <= RBT_MEDIA_END - file->Offset;
}

/* Both have passed volume_extent, so the sums can't wrap. */
static BOOLEAN volume_overlap(const RBT_FILE *file, const RBT_FILE *other)
{
    return file->Offset < other->Offset + other->Length && other->Offset < file->Offset + file->Length;
}

static VOID volume_set_file(RBT_VOLUME_NODE *node, const RBT_FILE *file)
{
    node->File = file;
    node->Header.AllocationSize.QuadPart = ROUND_TO_PAGES(file->Length);
    node->Header.FileSize.QuadPart = node->Header.ValidDataLength.QuadPart = file->Length;
}

static BOOLEAN volume_init_files(RBT_VOLUME *volume, const RBT_MEDIA *media)
{
    static const UNICODE_STRING sortName = RTL_CONSTANT_STRING(L"sortdefault.nls");
    static const UNICODE_STRING vc80Manifest = RTL_CONSTANT_STRING(L"Microsoft.VC80.CRT.manifest");
    static const UNICODE_STRING vc80SxsManifest = RTL_CONSTANT_STRING(RBT_SXS_VC80_STEM L".manifest");
    static const UNICODE_STRING msvcr80Name = RTL_CONSTANT_STRING(L"msvcr80.dll");
    static const UNICODE_STRING msvcp80Name = RTL_CONSTANT_STRING(L"msvcp80.dll");
    RBT_VOLUME_NODE *nodes = &volume->Nodes[VolumeDirectoryCount];
    for (ULONG i = 0; i < VolumeDirectoryCount; ++i) volume->Nodes[i].Directory = i;
    volume->DirectoryMask = (1u << VolumeReactOS) | (1u << VolumeSystem32);
    for (ULONG i = 0; i < media->Count; ++i) {
        const RBT_FILE *file = &media->Files[i];
        if (!volume_extent(file) || (file->ImageRva && !volume_image_rva(file->ImageRva)) ||
            !volume_file_name(file, &nodes[i].Name))
            return FALSE;

        for (ULONG j = 0; j < i; ++j) {
            const RBT_FILE *other = nodes[j].File;
            if (RtlEqualUnicodeString(&nodes[i].Name, &nodes[j].Name, TRUE) ||
                (file->ImageRva && file->ImageRva == other->ImageRva) || volume_overlap(file, other))
                return FALSE;
        }

        volume_set_file(&nodes[i], file);
        if (volume_is_font(&nodes[i].Name)) {
            if (file->ImageRva) return FALSE;
            nodes[i].Directory = VolumeFonts;
            volume->DirectoryMask |= 1u << VolumeFonts;
        } else if (!file->ImageRva && RtlEqualUnicodeString(&nodes[i].Name, &sortName, TRUE)) {
            nodes[i].Directory = VolumeSorting;
            volume->DirectoryMask |= (1u << VolumeGlobalization) | (1u << VolumeSorting);
        } else if (!file->ImageRva && RtlEqualUnicodeString(&nodes[i].Name, &vc80Manifest, TRUE)) {
            nodes[i].Name = vc80SxsManifest;
            nodes[i].Directory = VolumeSxsManifests;
            volume->DirectoryMask |= (1u << VolumeWinSxS) | (1u << VolumeSxsManifests);
        } else if (file->ImageRva &&
                   (RtlEqualUnicodeString(&nodes[i].Name, &msvcr80Name, TRUE) ||
                    RtlEqualUnicodeString(&nodes[i].Name, &msvcp80Name, TRUE))) {
            nodes[i].Directory = VolumeSxsVc80;
            volume->DirectoryMask |= (1u << VolumeWinSxS) | (1u << VolumeSxsVc80);
        } else {
            nodes[i].Directory = VolumeSystem32;
        }
    }
    return TRUE;
}

/* The index of a directory's node. Those of RBT_SXS_MEDIA come after the media's files. */
static ULONG volume_directory_node(const RBT_VOLUME *volume, ULONG directory)
{
    return directory < VolumeDirectoryCount ? directory : volume->MediaCount + directory;
}

/* NULL if absent. Anything but zeros must pass volume_init_sxs. */
static const RBT_SXS_MEDIA *volume_sxs_media(VOID)
{
    const RBT_SXS_MEDIA *sxs = RBT_BOOT_SXS;
    return RtlCompareMemoryUlong((PVOID)sxs, sizeof(*sxs), 0) == sizeof(*sxs) ? NULL : sxs;
}

/* Runs after volume_init_files, which has checked the image's own record. */
static BOOLEAN volume_init_sxs(RBT_VOLUME *volume, const RBT_SXS_MEDIA *sxs)
{
    static const UNICODE_STRING imageName = RTL_CONSTANT_STRING(L"comctl32.dll");
    const RBT_VOLUME_NODE *files = &volume->Nodes[VolumeDirectoryCount];
    if (!RBT_DESKTOP_BOOT || sxs->Magic != RBT_SXS_MAGIC || sxs->Count != RBT_SXS_COUNT || sxs->Reserved ||
        sxs->ImageIndex >= volume->MediaCount)
        return FALSE;
    const RBT_VOLUME_NODE *image = &files[sxs->ImageIndex];
    if (image->Directory != VolumeSystem32 || image->File->ImageRva != RBT_SXS_IMAGE_RVA ||
        !RtlEqualUnicodeString(&image->Name, &imageName, FALSE))
        return FALSE;

    for (ULONG i = VolumeDirectoryCount; i < VolumeDirectoryEnd; ++i) {
        volume->Nodes[volume_directory_node(volume, i)].Directory = i;
        volume->DirectoryMask |= 1u << i;
    }

    RBT_VOLUME_NODE *manifests = &volume->Nodes[volume_directory_node(volume, VolumeDirectoryEnd)];
    RBT_VOLUME_NODE *links = manifests + RBT_SXS_COUNT;
    for (ULONG i = 0; i < RBT_SXS_COUNT; ++i) {
        const RBT_FILE *file = &sxs->Manifests[i];
        if (!volume_extent(file) || file->Length != volume_manifests[i].Length || file->ImageRva ||
            RtlCompareMemoryUlong((PVOID)file->Name, sizeof(file->Name), 0) != sizeof(file->Name))
            return FALSE;
        for (ULONG j = 0; j < volume->MediaCount; ++j)
            if (volume_overlap(file, files[j].File)) return FALSE;
        for (ULONG j = 0; j < i; ++j)
            if (volume_overlap(file, &sxs->Manifests[j])) return FALSE;

        volume_set_file(&manifests[i], file);
        manifests[i].Name = volume_manifests[i].Name;
        manifests[i].Directory = VolumeSxsManifests;

        /* The same record as in System32: child.c finds an image's view by its address. */
        volume_set_file(&links[i], image->File);
        links[i].Name = image->Name;
        links[i].Directory = VolumeSxsAssemblies + i;
    }
    return TRUE;
}

/* The one rule for what is visible in a directory. Opens and enumeration share it.
 * If the node at this index is a direct child of parent, return its name there. */
static BOOLEAN volume_child(const RBT_VOLUME *volume, ULONG parent, ULONG index, UNICODE_STRING *name)
{
    const RBT_VOLUME_NODE *node = &volume->Nodes[index];
    ULONG directory = node->Directory;
    if (node->File) {
        if (directory != parent) return FALSE;
        *name = node->Name;
        return TRUE;
    }
    if (directory == VolumeRoot || !(volume->DirectoryMask & (1u << directory)) ||
        volume_directories[directory].Parent != parent)
        return FALSE;

    const UNICODE_STRING *prefix = &volume_directories[directory].Prefix;
    USHORT prefixLength = volume_directories[parent].Prefix.Length;
    name->Length = name->MaximumLength = prefix->Length - prefixLength - sizeof(WCHAR);
    name->Buffer = prefix->Buffer + prefixLength / sizeof(WCHAR);
    return TRUE;
}

static NTSTATUS volume_lookup(PDEVICE_OBJECT device, PFILE_OBJECT file,
                              RBT_VOLUME_NODE **result)
{
    RBT_VOLUME *volume = device->DeviceExtension;
    PFILE_OBJECT related = file->RelatedFileObject;
    UNICODE_STRING rest = file->FileName;
    BOOLEAN ignoreCase = !(file->Flags & FO_OPENED_CASE_SENSITIVE);
    RBT_VOLUME_NODE *node = &volume->Nodes[VolumeRoot];

    if (related) {
        if (related->DeviceObject != device || (related->Flags & FO_CLEANUP_COMPLETE) ||
            !related->FsContext)
            return STATUS_INVALID_HANDLE;
        node = related->FsContext;
        if (node->File) return STATUS_NOT_A_DIRECTORY;
    }

    if (rest.Length % sizeof(WCHAR)) return STATUS_OBJECT_NAME_INVALID;
    if (rest.Length && rest.Buffer[0] == L'\\') {
        if (related) return STATUS_OBJECT_PATH_SYNTAX_BAD;
        ++rest.Buffer;
        rest.Length -= sizeof(WCHAR);
    }

    while (rest.Length) {
        USHORT length = 0;
        while (length < rest.Length && rest.Buffer[length / sizeof(WCHAR)] != L'\\')
            length += sizeof(WCHAR);
        if (!length) return STATUS_OBJECT_PATH_NOT_FOUND;

        UNICODE_STRING component = {length, length, rest.Buffer};
        BOOLEAN last = length == rest.Length;
        ULONG parent = node->Directory;
        node = NULL;

        for (ULONG i = VolumeReactOS; i < VolumeDirectoryCount + volume->Count; ++i) {
            UNICODE_STRING name;
            if (volume_child(volume, parent, i, &name) &&
                RtlEqualUnicodeString(&component, &name, ignoreCase)) {
                node = &volume->Nodes[i];
                break;
            }
        }

        if (!node) return last ? STATUS_OBJECT_NAME_NOT_FOUND : STATUS_OBJECT_PATH_NOT_FOUND;
        if (node->File && !last) return STATUS_NOT_A_DIRECTORY;
        if (!last) length += sizeof(WCHAR);
        rest.Buffer += length / sizeof(WCHAR);
        rest.Length -= length;
    }

    *result = node;
    return STATUS_SUCCESS;
}

static VOID volume_lock(RBT_VOLUME_NODE *node)
{
    FsRtlEnterFileSystem();
    ExAcquireResourceExclusiveLite(&node->Resource, TRUE);
}

static VOID volume_unlock(RBT_VOLUME_NODE *node)
{
    ExReleaseResourceLite(&node->Resource);
    FsRtlExitFileSystem();
}

extern BOOLEAN RbtExternalProcess(PEPROCESS process);

static NTSTATUS volume_create(PDEVICE_OBJECT device, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    PIO_SECURITY_CONTEXT security = stack->Parameters.Create.SecurityContext;
    /* FILE_DEVICE_SECURE_OPEN may already have moved the requested rights out
     * of RemainingDesiredAccess. Validate the original (generic-mapped) mask. */
    ACCESS_MASK access = security->AccessState->OriginalDesiredAccess;
    ULONG options = stack->Parameters.Create.Options;
    BOOLEAN isExt = RbtExternalProcess(PsGetCurrentProcess());
    if (isExt && file->FileName.Length > 0) {
        /* Reparse external app's C:\ReactOS\System32\Game[\...] to \??\G:\Game[\...]
         * so unmodified apps that derive their root from GetModuleFileName(NULL) find
         * their read-only game installation on G: transparently via standard IO_REPARSE. */
        static const UNICODE_STRING sys32Pfx = RTL_CONSTANT_STRING(L"\\ReactOS\\System32\\");
        static const UNICODE_STRING gamePfx = RTL_CONSTANT_STRING(L"game");
        static const UNICODE_STRING bin64Pfx = RTL_CONSTANT_STRING(L"bin64");
        UNICODE_STRING rel = file->FileName;
        BOOLEAN matchGame = FALSE;
        if (!file->RelatedFileObject && RtlPrefixUnicodeString(&sys32Pfx, &rel, TRUE)) {
            rel.Buffer += sys32Pfx.Length / sizeof(WCHAR);
            rel.Length -= sys32Pfx.Length;
            rel.MaximumLength -= sys32Pfx.Length;
            if ((rel.Length >= gamePfx.Length && RtlPrefixUnicodeString(&gamePfx, &rel, TRUE) &&
                 (rel.Length == gamePfx.Length || rel.Buffer[gamePfx.Length / sizeof(WCHAR)] == L'\\')) ||
                (rel.Length >= bin64Pfx.Length && RtlPrefixUnicodeString(&bin64Pfx, &rel, TRUE) &&
                 (rel.Length == bin64Pfx.Length || rel.Buffer[bin64Pfx.Length / sizeof(WCHAR)] == L'\\'))) {
                matchGame = TRUE;
            }
        }
        if (matchGame) {
            static const WCHAR gDrive[] = L"\\??\\G:\\";
            const USHORT gPfx = sizeof(gDrive) - sizeof(WCHAR);
            ULONG total = (ULONG)gPfx + (ULONG)rel.Length;
            if (total <= 0xfffe) {
                PUCHAR target = ExAllocatePoolWithTag(PagedPool, total, RBT_VOLUME_TAG);
                if (!target) return STATUS_INSUFFICIENT_RESOURCES;
                RtlCopyMemory(target, gDrive, gPfx);
                RtlCopyMemory(target + gPfx, rel.Buffer, rel.Length);
                ExFreePoolWithTag(file->FileName.Buffer, 0);
                file->FileName.Buffer = (PWSTR)target;
                file->FileName.Length = file->FileName.MaximumLength = (USHORT)total;
                security->AccessState->RemainingDesiredAccess = access;
                security->AccessState->PreviouslyGrantedAccess = 0;
                return STATUS_REPARSE;
            }
        }
        USHORT len = file->FileName.Length / sizeof(WCHAR);
        BOOLEAN isSysImg = (len >= 4 && file->FileName.Buffer[len - 4] == L'.' &&
                            ((file->FileName.Buffer[len - 1] | 0x20) == L'l' ||
                             (file->FileName.Buffer[len - 1] | 0x20) == L'e' ||
                             (file->FileName.Buffer[len - 1] | 0x20) == L's' ||
                             (file->FileName.Buffer[len - 1] | 0x20) == L'v'));
        BOOLEAN skip = (isSysImg && file->FileName.Length >= 34 &&
                        (RtlPrefixUnicodeString(&(UNICODE_STRING)RTL_CONSTANT_STRING(L"\\ReactOS\\System32\\"), &file->FileName, TRUE) ||
                         RtlPrefixUnicodeString(&(UNICODE_STRING)RTL_CONSTANT_STRING(L"\\ReactOS\\winsxs\\"), &file->FileName, TRUE)));
        if (!skip && len >= 12 &&
            (file->FileName.Buffer[len - 1] == L'V' || file->FileName.Buffer[len - 1] == L'v') &&
            (file->FileName.Buffer[len - 4] == L'.'))
            skip = TRUE; /* skip *.DRV */
        if (!skip && len >= 7 &&
            file->FileName.Buffer[len - 1] == L't' && file->FileName.Buffer[len - 4] == L'.' &&
            file->FileName.Buffer[len - 7] == L'L')
            skip = TRUE; /* skip *Log.txt */
        static ULONG ext_c = 0;
        if (!skip && ext_c < 10) {
            ext_c++;
            DbgPrint("[C-EXT] disp=%lu acc=0x%08lx name=%wZ\n",
                     options >> 24, (ULONG)access, &file->FileName);
        }
    }
    if ((options >> 24) != FILE_OPEN || (options & FILE_DELETE_ON_CLOSE))
        return STATUS_MEDIA_WRITE_PROTECTED;
    if (access & ~(FILE_GENERIC_READ | FILE_GENERIC_EXECUTE)) return STATUS_ACCESS_DENIED;
    if ((options & FILE_OPEN_BY_FILE_ID) || (stack->Flags & SL_OPEN_TARGET_DIRECTORY) ||
        stack->Parameters.Create.EaLength)
        return STATUS_INVALID_PARAMETER;

    RBT_VOLUME_NODE *node;
    NTSTATUS status = volume_lookup(device, file, &node);
    if (!NT_SUCCESS(status)) return status;
    if (node->File) {
        if (options & FILE_DIRECTORY_FILE) return STATUS_NOT_A_DIRECTORY;
        if (!node->File->ImageRva && (access & FILE_EXECUTE)) return STATUS_ACCESS_DENIED;
    } else if (options & FILE_NON_DIRECTORY_FILE) {
        return STATUS_FILE_IS_A_DIRECTORY;
    }

    RBT_VOLUME_SEARCH *search = NULL;
    if (!node->File && (access & FILE_LIST_DIRECTORY)) {
        search = ExAllocatePoolZero(NonPagedPool, sizeof(*search), RBT_VOLUME_TAG);
        if (!search) return STATUS_INSUFFICIENT_RESOURCES;
        KeInitializeGuardedMutex(&search->Lock);
        search->IgnoreCase = !(file->Flags & FO_OPENED_CASE_SENSITIVE);
    }

    if (access & (FILE_READ_DATA | FILE_EXECUTE)) {
        volume_lock(node);
        status = IoCheckShareAccess(access, stack->Parameters.Create.ShareAccess,
                                    file, &node->Shares, TRUE);
        volume_unlock(node);
        if (!NT_SUCCESS(status)) {
            if (search) ExFreePoolWithTag(search, RBT_VOLUME_TAG);
            return status;
        }
    }

    /* A file keeps its rights here, and a directory its search or NULL. */
    file->FsContext = &node->Header;
    file->FsContext2 = node->File ? (PVOID)(ULONG_PTR)access : search;
    if (node->File) file->SectionObjectPointer = &node->Sections;
    return STATUS_SUCCESS;
}

static const RBT_VOLUME_NODE *volume_file(PFILE_OBJECT file, ACCESS_MASK required)
{
    if (!file || !file->DeviceObject || file->DeviceObject->DriverObject->DriverInit != volume_driver_init)
        return NULL;

    const RBT_VOLUME_NODE *node = file->FsContext;
    if (!node || !node->File || file->SectionObjectPointer != &node->Sections ||
        ((ULONG_PTR)file->FsContext2 & required) != required)
        return NULL;
    return node;
}

const RBT_FILE *NTAPI RbtImageFile(PFILE_OBJECT file)
{
    const RBT_VOLUME_NODE *node = volume_file(file, FILE_READ_DATA | FILE_EXECUTE);
    return node && node->File->ImageRva ? node->File : NULL;
}

const RBT_FILE *NTAPI RbtDataFile(PFILE_OBJECT file)
{
    const RBT_VOLUME_NODE *node = volume_file(file, FILE_READ_DATA);
    return node && !node->File->ImageRva ? node->File : NULL;
}

NTSTATUS NTAPI RbtImageWindow(PFILE_OBJECT file, LONGLONG offset, ULONG length, const UCHAR **bytes, PULONG count)
{
    const RBT_VOLUME_NODE *node = volume_file(file, FILE_READ_DATA);
    *bytes = NULL;
    *count = 0;
    if (!node) return STATUS_ACCESS_DENIED;
    if (offset < 0) return STATUS_INVALID_PARAMETER;
    if (!length) return STATUS_SUCCESS;
    LONGLONG remaining = node->Header.FileSize.QuadPart - offset;
    if (remaining <= 0) return STATUS_END_OF_FILE;
    *bytes = (const UCHAR *)(ULONG_PTR)(RBT_VOLUME_BASE + node->File->Offset) + offset;
    *count = remaining < length ? (ULONG)remaining : length;
    return STATUS_SUCCESS;
}

NTSTATUS NTAPI RbtReadImage(PFILE_OBJECT file, PLARGE_INTEGER offset, PVOID buffer,
                            ULONG length, PIO_STATUS_BLOCK iosb)
{
    const UCHAR *bytes;
    ULONG count;
    NTSTATUS status = RbtImageWindow(file, offset->QuadPart, length, &bytes, &count);
    if (count) RtlCopyMemory(buffer, bytes, count);
    iosb->Information = count;
    iosb->Status = status;
    return status;
}

static NTSTATUS volume_read(PIRP irp, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    LARGE_INTEGER offset = stack->Parameters.Read.ByteOffset;
    ULONG length = stack->Parameters.Read.Length;
    PVOID buffer = irp->AssociatedIrp.SystemBuffer;

    /* Ordinary reads are buffered by I/O; IoPageRead supplies an MDL. */
    if (length && irp->MdlAddress) {
        buffer = MmGetSystemAddressForMdlSafe(irp->MdlAddress, NormalPagePriority);
        if (!buffer) return STATUS_INSUFFICIENT_RESOURCES;
    }

    NTSTATUS status = RbtReadImage(file, &offset, buffer, length, &irp->IoStatus);
    if (NT_SUCCESS(status) && irp->IoStatus.Information &&
        (file->Flags & FO_SYNCHRONOUS_IO) && !(irp->Flags & IRP_PAGING_IO))
        file->CurrentByteOffset.QuadPart = offset.QuadPart + irp->IoStatus.Information;
    return status;
}

static NTSTATUS volume_query_name(const RBT_VOLUME_NODE *node, PFILE_NAME_INFORMATION info,
                                  ULONG length, PULONG_PTR written)
{
    const ULONG headerSize = FIELD_OFFSET(FILE_NAME_INFORMATION, FileName);
    if (length < headerSize) return STATUS_INFO_LENGTH_MISMATCH;

    ULONG directory = node->Directory;
    const UNICODE_STRING *prefix = &volume_directories[directory].Prefix;
    ULONG prefixLength = prefix->Length;
    ULONG nameLength = 0;
    if (node->File)
        nameLength = node->Name.Length;
    else if (directory != VolumeRoot)
        prefixLength -= sizeof(WCHAR);

    /* FileNameLength is the full byte length even when only a prefix fits. */
    ULONG available = length - headerSize;
    ULONG prefixBytes = min(prefixLength, available);
    ULONG nameBytes = min(nameLength, available - prefixBytes);
    info->FileNameLength = prefixLength + nameLength;
    RtlCopyMemory(info->FileName, prefix->Buffer, prefixBytes);
    if (nameBytes)
        RtlCopyMemory((PUCHAR)info->FileName + prefixBytes, node->Name.Buffer, nameBytes);
    *written = headerSize + prefixBytes + nameBytes;
    return available < info->FileNameLength ? STATUS_BUFFER_OVERFLOW : STATUS_SUCCESS;
}

static NTSTATUS volume_query(PIRP irp, PIO_STACK_LOCATION stack)
{
    const RBT_VOLUME_NODE *node = stack->FileObject->FsContext;
    if (!node) return STATUS_INVALID_DEVICE_REQUEST;

    const FSRTL_COMMON_FCB_HEADER *header = &node->Header;
    BOOLEAN directory = !node->File;
    ULONG attributes = directory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_READONLY;
    ULONG length = stack->Parameters.QueryFile.Length;
    PVOID buffer = irp->AssociatedIrp.SystemBuffer;

    /* IopQueryAttributesFile creates a dummy FILE_OBJECT, then sends this
     * same buffered query IRP. No handle or Fast I/O path is needed. */
    switch (stack->Parameters.QueryFile.FileInformationClass) {
    case FileNameInformation:
        return volume_query_name(node, buffer, length, &irp->IoStatus.Information);
    case FileBasicInformation: {
        PFILE_BASIC_INFORMATION info = buffer;
        if (length < sizeof(*info)) return STATUS_INFO_LENGTH_MISMATCH;
        RtlZeroMemory(info, sizeof(*info));
        info->FileAttributes = attributes;
        irp->IoStatus.Information = sizeof(*info);
        return STATUS_SUCCESS;
    }
    case FileNetworkOpenInformation: {
        PFILE_NETWORK_OPEN_INFORMATION info = buffer;
        if (length < sizeof(*info)) return STATUS_INFO_LENGTH_MISMATCH;
        RtlZeroMemory(info, sizeof(*info));
        info->FileAttributes = attributes;
        info->AllocationSize = header->AllocationSize;
        info->EndOfFile = header->FileSize;
        irp->IoStatus.Information = sizeof(*info);
        return STATUS_SUCCESS;
    }
    case FileStandardInformation: {
        PFILE_STANDARD_INFORMATION info = buffer;
        if (length < sizeof(*info)) return STATUS_INFO_LENGTH_MISMATCH;
        RtlZeroMemory(info, sizeof(*info));
        info->AllocationSize = header->AllocationSize;
        info->EndOfFile = header->FileSize;
        info->NumberOfLinks = 1;
        info->Directory = directory;
        irp->IoStatus.Information = sizeof(*info);
        return STATUS_SUCCESS;
    }
    default:
        return STATUS_INVALID_INFO_CLASS;
    }
}

/* The first query fixes the pattern for the life of the file object. */
static NTSTATUS volume_capture(RBT_VOLUME_SEARCH *search, PCUNICODE_STRING pattern)
{
    if (pattern && pattern->Length && !(pattern->Length == sizeof(WCHAR) && pattern->Buffer[0] == L'*')) {
        if (pattern->Length % sizeof(WCHAR)) return STATUS_OBJECT_NAME_INVALID;
        PWCHAR chars = ExAllocatePoolWithTag(NonPagedPool, pattern->Length, RBT_VOLUME_TAG);
        if (!chars) return STATUS_INSUFFICIENT_RESOURCES;
        /* The matcher is only documented to fold the name. */
        for (ULONG i = 0; i < pattern->Length / sizeof(WCHAR); ++i)
            chars[i] = search->IgnoreCase ? RtlUpcaseUnicodeChar(pattern->Buffer[i]) : pattern->Buffer[i];
        search->Pattern.Buffer = chars;
        search->Pattern.Length = search->Pattern.MaximumLength = pattern->Length;
    }
    search->Searched = TRUE;
    return STATUS_SUCCESS;
}

/* Move the cursor to the next match, but not past it. NULL is the end. */
static const RBT_VOLUME_NODE *volume_next(const RBT_VOLUME *volume, ULONG directory,
                                          RBT_VOLUME_SEARCH *search, UNICODE_STRING *name)
{
    static const UNICODE_STRING dots[] = {RTL_CONSTANT_STRING(L"."), RTL_CONSTANT_STRING(L"..")};
    const ULONG first = RTL_NUMBER_OF(dots);
    const ULONG end = first + VolumeDirectoryCount - VolumeReactOS + volume->Count;
    for (; search->Next < end; ++search->Next) {
        ULONG index;
        if (search->Next < first) {
            if (directory == VolumeRoot) continue; /* As in NT, a root has none. */
            *name = dots[search->Next];
            index = volume_directory_node(volume, search->Next ? volume_directories[directory].Parent : directory);
        } else {
            index = search->Next - first + VolumeReactOS;
            if (!volume_child(volume, directory, index, name)) continue;
        }
        if (!search->Pattern.Length ||
            RtlIsNameInExpression(&search->Pattern, name, search->IgnoreCase, NULL))
            return &volume->Nodes[index];
    }
    return NULL;
}

C_ASSERT(FIELD_OFFSET(FILE_NAMES_INFORMATION, FileIndex) == FIELD_OFFSET(FILE_DIRECTORY_INFORMATION, FileIndex));
C_ASSERT(FIELD_OFFSET(FILE_BOTH_DIR_INFORMATION, FileNameLength) ==
         FIELD_OFFSET(FILE_DIRECTORY_INFORMATION, FileNameLength));
C_ASSERT(FIELD_OFFSET(FILE_ID_BOTH_DIR_INFORMATION, FileNameLength) ==
         FIELD_OFFSET(FILE_DIRECTORY_INFORMATION, FileNameLength));

/* Fill in one entry of any class. The media has no times, short names, extended
 * attributes or file IDs, so those fields stay zero. */
static VOID volume_entry(PUCHAR buffer, FILE_INFORMATION_CLASS kind, ULONG fixed, const RBT_VOLUME_NODE *node,
                         const UNICODE_STRING *name, ULONG copied, ULONG index)
{
    PFILE_DIRECTORY_INFORMATION info = (PVOID)buffer;
    RtlZeroMemory(buffer, fixed);
    info->FileIndex = index;
    if (kind == FileNamesInformation) {
        ((PFILE_NAMES_INFORMATION)buffer)->FileNameLength = name->Length;
    } else {
        /* The other classes all start with these fields. */
        info->EndOfFile = node->Header.FileSize;
        info->AllocationSize = node->Header.AllocationSize;
        info->FileAttributes = node->File ? FILE_ATTRIBUTE_READONLY : FILE_ATTRIBUTE_DIRECTORY;
        info->FileNameLength = name->Length;
    }
    RtlCopyMemory(buffer + fixed, name->Buffer, copied);
}

static NTSTATUS volume_enumerate(PDEVICE_OBJECT device, PIRP irp, PIO_STACK_LOCATION stack)
{
    const RBT_VOLUME *volume = device->DeviceExtension;
    const RBT_VOLUME_NODE *directory = stack->FileObject->FsContext;
    FILE_INFORMATION_CLASS kind = stack->Parameters.QueryDirectory.FileInformationClass;
    ULONG length = stack->Parameters.QueryDirectory.Length, fixed, used = 0;
    PULONG last = NULL; /* Every class starts with NextEntryOffset. */

    if (stack->MinorFunction != IRP_MN_QUERY_DIRECTORY || !directory) return STATUS_INVALID_DEVICE_REQUEST;
    if (directory->File) return STATUS_INVALID_PARAMETER;
    switch (kind) {
    case FileDirectoryInformation: fixed = FIELD_OFFSET(FILE_DIRECTORY_INFORMATION, FileName); break;
    case FileFullDirectoryInformation: fixed = FIELD_OFFSET(FILE_FULL_DIR_INFORMATION, FileName); break;
    case FileBothDirectoryInformation: fixed = FIELD_OFFSET(FILE_BOTH_DIR_INFORMATION, FileName); break;
    case FileIdFullDirectoryInformation: fixed = FIELD_OFFSET(FILE_ID_FULL_DIR_INFORMATION, FileName); break;
    case FileIdBothDirectoryInformation: fixed = FIELD_OFFSET(FILE_ID_BOTH_DIR_INFORMATION, FileName); break;
    case FileNamesInformation: fixed = FIELD_OFFSET(FILE_NAMES_INFORMATION, FileName); break;
    default: return STATUS_INVALID_INFO_CLASS;
    }
    RBT_VOLUME_SEARCH *search = stack->FileObject->FsContext2;
    if (!search) return STATUS_ACCESS_DENIED; /* Opened without FILE_LIST_DIRECTORY. */
    if (length < fixed) return STATUS_INFO_LENGTH_MISMATCH;

    /* The I/O manager's copy of the caller's buffer, or a kernel caller's MDL. */
    PUCHAR buffer = irp->AssociatedIrp.SystemBuffer;
    if (irp->MdlAddress) {
        if (MmGetMdlByteCount(irp->MdlAddress) < length) return STATUS_INVALID_PARAMETER;
        buffer = MmGetSystemAddressForMdlSafe(irp->MdlAddress, NormalPagePriority);
        if (!buffer) return STATUS_INSUFFICIENT_RESOURCES;
    }
    if (!buffer) return STATUS_INVALID_USER_BUFFER;

    KeAcquireGuardedMutex(&search->Lock);
    BOOLEAN first = !search->Searched;
    NTSTATUS status = first ? volume_capture(search, stack->Parameters.QueryDirectory.FileName) : STATUS_SUCCESS;
    if (!NT_SUCCESS(status)) goto done;
    /* An index resumes after the entry that reported it, and outranks a restart. */
    if (stack->Flags & SL_INDEX_SPECIFIED) search->Next = stack->Parameters.QueryDirectory.FileIndex;
    else if (stack->Flags & SL_RESTART_SCAN) search->Next = 0;

    for (;;) {
        UNICODE_STRING name;
        const RBT_VOLUME_NODE *node = volume_next(volume, directory->Directory, search, &name);
        if (!node) {
            /* After some entries, the next query reports the end. */
            if (!used) status = first ? STATUS_NO_SUCH_FILE : STATUS_NO_MORE_FILES;
            break;
        }

        ULONG at = (used + 7) & ~7u, size = fixed + name.Length;
        if (at > length || size > length - at) {
            if (used) break;
            /* Not even one fits. Return its start, and leave the cursor there so
             * that a larger buffer gets all of it. */
            ULONG part = (length - fixed) & ~(ULONG)(sizeof(WCHAR) - 1);
            volume_entry(buffer, kind, fixed, node, &name, part, search->Next + 1);
            irp->IoStatus.Information = fixed + part;
            status = STATUS_BUFFER_OVERFLOW;
            break;
        }
        RtlZeroMemory(buffer + used, at - used);
        ++search->Next;
        volume_entry(buffer + at, kind, fixed, node, &name, name.Length, search->Next);
        if (last) *last = (ULONG)(buffer + at - (PUCHAR)last);
        last = (PULONG)(buffer + at);
        used = at + size;
        irp->IoStatus.Information = used;
        if (stack->Flags & SL_RETURN_SINGLE_ENTRY) break;
    }

done:
    KeReleaseGuardedMutex(&search->Lock);
    return status;
}

static VOID volume_cleanup(PFILE_OBJECT file)
{
    RBT_VOLUME_NODE *node = file->FsContext;

    /* Keep the FCB and open rights until close: MM can still hold the object
     * and page from it after the last handle is gone. */
    if (node && file->ReadAccess) {
        volume_lock(node);
        if (!(file->Flags & FO_CLEANUP_COMPLETE)) {
            IoRemoveShareAccess(file, &node->Shares);
            file->Flags |= FO_CLEANUP_COMPLETE;
        }
        volume_unlock(node);
    } else {
        file->Flags |= FO_CLEANUP_COMPLETE;
    }
}

/* No request can still be using the search: each holds a reference to the file. */
static VOID volume_close(PFILE_OBJECT file)
{
    const RBT_VOLUME_NODE *node = file->FsContext;
    if (node && !node->File && file->FsContext2) {
        RBT_VOLUME_SEARCH *search = file->FsContext2;
        if (search->Pattern.Buffer) ExFreePoolWithTag(search->Pattern.Buffer, RBT_VOLUME_TAG);
        ExFreePoolWithTag(search, RBT_VOLUME_TAG);
    }
    file->FsContext = file->FsContext2 = NULL;
    file->SectionObjectPointer = NULL;
}

static NTSTATUS NTAPI volume_dispatch(PDEVICE_OBJECT device, PIRP irp)
{
    PIO_STACK_LOCATION stack = IoGetCurrentIrpStackLocation(irp);
    NTSTATUS status = STATUS_SUCCESS;
    irp->IoStatus.Information = 0;

    switch (stack->MajorFunction) {
    case IRP_MJ_CREATE:
        status = volume_create(device, stack);
        if (status == STATUS_REPARSE) irp->IoStatus.Information = IO_REPARSE;
        else if (NT_SUCCESS(status)) irp->IoStatus.Information = FILE_OPENED;
        break;
    case IRP_MJ_READ:
        status = volume_read(irp, stack);
        break;
    case IRP_MJ_QUERY_INFORMATION:
        status = volume_query(irp, stack);
        break;
    case IRP_MJ_DIRECTORY_CONTROL:
        status = volume_enumerate(device, irp, stack);
        break;
    case IRP_MJ_CLEANUP:
        volume_cleanup(stack->FileObject);
        break;
    case IRP_MJ_CLOSE:
        volume_close(stack->FileObject);
        break;
    case IRP_MJ_WRITE:
        status = STATUS_MEDIA_WRITE_PROTECTED;
        break;
    default:
        status = STATUS_INVALID_DEVICE_REQUEST;
        break;
    }

    irp->IoStatus.Status = status;
    IoCompleteRequest(irp, IO_NO_INCREMENT);
    return status;
}

static NTSTATUS NTAPI volume_driver_init(PDRIVER_OBJECT driver, PUNICODE_STRING registryPath)
{
    UNICODE_STRING deviceName = RTL_CONSTANT_STRING(L"\\Device\\RbtBootVolume");
    UNICODE_STRING drive = RTL_CONSTANT_STRING(L"\\??\\C:");
    UNICODE_STRING root = RTL_CONSTANT_STRING(L"\\SystemRoot");
    UNICODE_STRING rootTarget = RTL_CONSTANT_STRING(L"\\Device\\RbtBootVolume" RBT_REACTOS_PATH);
    const RBT_MEDIA *media = volume_boot_media;
    const RBT_SXS_MEDIA *sxs = volume_sxs_media();
    ULONG count = VolumeDirectoryCount + media->Count + (sxs ? VolumeSxsNodeCount : 0);
    ULONG initialized = 0;
    PDEVICE_OBJECT device;
    UNREFERENCED_PARAMETER(registryPath);

    driver->Flags |= DRVO_LEGACY_DRIVER;
    driver->MajorFunction[IRP_MJ_CREATE] = volume_dispatch;
    driver->MajorFunction[IRP_MJ_READ] = volume_dispatch;
    driver->MajorFunction[IRP_MJ_QUERY_INFORMATION] = volume_dispatch;
    driver->MajorFunction[IRP_MJ_DIRECTORY_CONTROL] = volume_dispatch;
    driver->MajorFunction[IRP_MJ_CLEANUP] = volume_dispatch;
    driver->MajorFunction[IRP_MJ_CLOSE] = volume_dispatch;
    driver->MajorFunction[IRP_MJ_WRITE] = volume_dispatch;

    NTSTATUS status = IoCreateDevice(driver, sizeof(RBT_VOLUME) + count * sizeof(RBT_VOLUME_NODE),
                                     &deviceName, FILE_DEVICE_DISK_FILE_SYSTEM,
                                     FILE_DEVICE_SECURE_OPEN | FILE_READ_ONLY_DEVICE,
                                     FALSE, &device);
    if (!NT_SUCCESS(status)) return status;

    RBT_VOLUME *volume = device->DeviceExtension;
    volume->Count = count - VolumeDirectoryCount;
    volume->MediaCount = media->Count;
    if (!volume_init_files(volume, media) || (sxs && !volume_init_sxs(volume, sxs))) {
        status = STATUS_INVALID_PARAMETER;
        goto fail;
    }
    for (; initialized < count; ++initialized) {
        RBT_VOLUME_NODE *node = &volume->Nodes[initialized];
        status = ExInitializeResourceLite(&node->Resource);
        if (!NT_SUCCESS(status)) goto fail;
        node->Header.NodeByteSize = sizeof(*node);
        node->Header.Resource = &node->Resource;
        node->Header.IsFastIoPossible = FastIoIsNotPossible;
    }
    device->Flags |= DO_BUFFERED_IO;

    status = IoCreateSymbolicLink(&drive, &deviceName);
    if (!NT_SUCCESS(status)) goto fail;
    status = IoCreateSymbolicLink(&root, &rootTarget);
    if (!NT_SUCCESS(status)) {
        IoDeleteSymbolicLink(&drive);
        goto fail;
    }

    IopReadyDeviceObjects(driver);
    return STATUS_SUCCESS;

fail:
    while (initialized) ExDeleteResourceLite(&volume->Nodes[--initialized].Resource);
    IoDeleteDevice(device);
    return status;
}

BOOLEAN NTAPI RbtStartVolume(const RBT_MEDIA *media)
{
    UNICODE_STRING driverName = RTL_CONSTANT_STRING(L"\\Driver\\RbtBootVolume");
    ASSERT(KeGetCurrentIrql() == PASSIVE_LEVEL);

    /* RBT_BOOT_MEDIA has two immutable pages, or three if Count needs them. */
    if (!media || media->Count > RBT_FILE_MAX || media->Reserved)
        return FALSE;

    volume_boot_media = media;
    NTSTATUS status = IoCreateDriver(&driverName, volume_driver_init);
    volume_boot_media = NULL;
    if (!NT_SUCCESS(status))
        DbgPrint("RBT volume: driver creation failed: 0x%08lx\n", (ULONG)status);
    return NT_SUCCESS(status);
}
