#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>
#define MODULE_INVOLVED_IN_ARM3
#include <mm/ARM3/miarm.h>

/* pack.py's inventory order: kernel and HAL first, then their PE closure. */
static const struct {
    UNICODE_STRING Path;
    ULONG Flags;
} imageNames[] = {
    { RTL_CONSTANT_STRING(L"\\SystemRoot\\System32\\ntoskrnl.exe"), LDRP_ENTRY_PROCESSED },
    { RTL_CONSTANT_STRING(L"\\SystemRoot\\System32\\hal.dll"), LDRP_ENTRY_PROCESSED },
    { RTL_CONSTANT_STRING(L"\\SystemRoot\\System32\\bootvid.dll"), LDRP_ENTRY_PROCESSED },
    { RTL_CONSTANT_STRING(L"\\SystemRoot\\System32\\win32k.sys"), 0 },
    { RTL_CONSTANT_STRING(L"\\SystemRoot\\System32\\ftfd.dll"), LDRP_ENTRY_PROCESSED },
    { RTL_CONSTANT_STRING(L"\\SystemRoot\\System32\\framebuf.dll"), 0 },
    { RTL_CONSTANT_STRING(L"\\SystemRoot\\System32\\drivers\\dxg.sys"), 0 },
    { RTL_CONSTANT_STRING(L"\\SystemRoot\\System32\\drivers\\dxgthk.sys"), LDRP_ENTRY_PROCESSED },
};

struct Module { PVOID Base; ULONG Size, Entry; CHAR Name[32]; };
struct Inventory { ULONG Count, Reserved; struct Module Images[RTL_NUMBER_OF(imageNames)]; };
C_ASSERT(sizeof(struct Module) == 48);
C_ASSERT(FIELD_OFFSET(struct Inventory, Images) == 8);
static LDR_DATA_TABLE_ENTRY loaded[RTL_NUMBER_OF(imageNames)];

BOOLEAN NTAPI RbtPublishImages(const VOID *inventory)
{
    const struct Inventory *table = inventory;
    if (table->Count != RTL_NUMBER_OF(loaded) || table->Reserved) return FALSE;

    for (ULONG i = 0; i < RTL_NUMBER_OF(loaded); ++i) {
        const struct Module *image = &table->Images[i];
        PLDR_DATA_TABLE_ENTRY entry = &loaded[i];
        PCWSTR leaf = wcsrchr(imageNames[i].Path.Buffer, OBJ_NAME_PATH_SEPARATOR) + 1;
        if (!image->Base || !image->Size || image->Entry >= image->Size) return FALSE;
        for (ULONG j = 0; ; ++j) {
            if ((UCHAR)image->Name[j] != leaf[j]) return FALSE;
            if (!leaf[j]) break;
        }

        RtlInitUnicodeString(&entry->BaseDllName, leaf);
        entry->FullDllName = imageNames[i].Path;
        entry->DllBase = image->Base;
        entry->SizeOfImage = image->Size;
        entry->EntryPoint = (PUCHAR)image->Base + image->Entry;
        entry->Flags = imageNames[i].Flags;
        /* The component owns the mappings and names for its entire lifetime. */
        entry->LoadedImports = MM_SYSLDR_BOOT_LOADED;
        entry->LoadCount = 1;
        entry->SectionPointer = NULL;
    }

    /* Phase zero has initialized the executive's resource list. No image
     * readers are running yet, so the completed inventory can be linked in. */
    ExInitializeResourceLite(&PsLoadedModuleResource);
    KeInitializeSpinLock(&PsLoadedModuleSpinLock);
    KeInitializeMutant(&MmSystemLoadLock, FALSE);
    InitializeListHead(&MmLoadedUserImageList);
    InitializeListHead(&PsLoadedModuleList);
    PsNtosImageBase = (ULONG_PTR)loaded[0].DllBase;
    for (ULONG i = 0; i < RTL_NUMBER_OF(loaded); ++i)
        InsertTailList(&PsLoadedModuleList, &loaded[i].InLoadOrderLinks);
    return TRUE;
}

BOOLEAN NTAPI RbtTestImages(VOID)
{
    UNICODE_STRING missing = RTL_CONSTANT_STRING(L"\\SystemRoot\\System32\\rbt-missing-image.sys");
    UNICODE_STRING kernel = RTL_CONSTANT_STRING(L"\\systemroot\\SYSTEM32\\NTOSKRNL.EXE");
    PVOID module = NULL, base = NULL;
    if (MmLoadSystemImage(&missing, NULL, NULL, 0, &module, &base) != STATUS_OBJECT_NAME_NOT_FOUND ||
        module || base) return FALSE;

    /* Find the same boot entry before and after unload, without making any
     * requests for a driver whose first load is still pending. */
    for (ULONG i = 0; i < 2; ++i) {
        module = base = NULL;
        if (MmLoadSystemImage(&kernel, NULL, NULL, 0, &module, &base) != STATUS_IMAGE_ALREADY_LOADED ||
            module != &loaded[0] || base != loaded[0].DllBase ||
            (ULONG_PTR)base != PsNtosImageBase || loaded[0].LoadCount != 1) return FALSE;
        if (MmUnloadSystemImage(module) != STATUS_SUCCESS || loaded[0].LoadCount != 1) return FALSE;
    }
    return TRUE;
}
