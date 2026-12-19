#include <win32k.h>
#include "addresses.h"
#include "grants.h"

BOOLEAN SessionGrant(PVOID section, PVOID *alias, PSIZE_T size);

/* Only Win32k's import is redirected here. Both process-creation callers
 * pass the current EPROCESS, not a process handle. The grant is already
 * mapped read-only in this launch; this does not attach or create a view. */
NTSTATUS NTAPI ViewBoundary(PVOID section, PEPROCESS process, PVOID *base,
                            ULONG_PTR zeroBits, SIZE_T commitSize, PLARGE_INTEGER offset,
                            PSIZE_T size, SECTION_INHERIT inherit, ULONG allocation, ULONG protect)
{
    if (!process || !base || !offset || !size || zeroBits || commitSize ||
        inherit != ViewUnmap || allocation != SEC_NO_CHANGE ||
        process != ((__typeof__(&PsGetCurrentProcess))VA_IoGetCurrentProcess)() ||
        *base || offset->QuadPart)
        return STATUS_INVALID_PARAMETER;
    if (protect != PAGE_READONLY)
        return STATUS_INVALID_PAGE_PROTECTION;

    /* MapGlobalUserHeap asks for the whole section; GDI_MapHandleTable
     * supplies the table's unrounded size. Neither asks for a subview. */
    const BOOLEAN userHeap = section == *(PVOID *)VA_GlobalUserHeapSection;
    if (!section || (!userHeap && section != *(PVOID *)VA_gpvGdiHdlTblSection))
        return STATUS_NOT_MAPPED_VIEW;
    if (*size != (userHeap ? 0 : sizeof(GDI_HANDLE_TABLE)))
        return STATUS_INVALID_VIEW_SIZE;

    PVOID alias;
    SIZE_T extent;
    if (!SessionGrant(section, &alias, &extent))
        return STATUS_NOT_MAPPED_VIEW;
    if (extent != (userHeap ? SIZE_UserHeap : ROUND_TO_PAGES(sizeof(GDI_HANDLE_TABLE))))
        return STATUS_INVALID_VIEW_SIZE;

    *base = alias;
    *size = extent;
    return STATUS_SUCCESS;
}
