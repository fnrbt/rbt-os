#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>
#define MODULE_INVOLVED_IN_ARM3
#include <mm/ARM3/miarm.h>

/* Derive indexes from the same source as the Win32k service descriptors. */
enum {
#define SVC_(name, args) index_##name,
#include "w32ksvc64.h"
#undef SVC_
    serviceCount
};

BOOLEAN NTAPI RbtLoadGraphics(VOID)
{
    UNICODE_STRING path = RTL_CONSTANT_STRING(L"\\SystemRoot\\System32\\win32k.sys");
    const KSERVICE_TABLE_DESCRIPTOR *gui = &KeServiceDescriptorTableShadow[1];
    if (gui->Base || !MmSessionSpace || MmSessionSpace->Session.SystemSpaceHashEntries) return FALSE;
    NTSTATUS status = ZwSetSystemInformation(SystemExtendServiceTableInformation, &path, sizeof(path));
    if (!NT_SUCCESS(status) || !gui->Base || !gui->Number || gui->Limit != serviceCount ||
        !PspW32ProcessCallout || !PspW32ThreadCallout ||
        MmSessionSpace->Session.SystemSpaceHashEntries < 3) return FALSE;
    PULONG_PTR table = gui->Base;
    if (ZwSetSystemInformation(SystemExtendServiceTableInformation, &path, sizeof(path)) !=
        STATUS_IMAGE_ALREADY_LOADED || table != gui->Base) return FALSE;

    /* Real stock handles prove palette, brush, pen and font initialization,
     * rather than just a published dispatch vector or a successful PE load. */
    typedef HANDLE (NTAPI *STOCK)(INT);
    STOCK stock = (STOCK)table[index_GdiGetStockObject];
    static const INT indices[] = {0, 4, 7, 13, 15, 17};
    HANDLE handles[RTL_NUMBER_OF(indices)];
    if (!stock || stock(-1)) return FALSE;
    for (ULONG i = 0; i < RTL_NUMBER_OF(indices); ++i) {
        handles[i] = stock(indices[i]);
        if (!handles[i]) return FALSE;
        for (ULONG j = 0; j < i; ++j) if (handles[j] == handles[i]) return FALSE;
    }
    return TRUE;
}
