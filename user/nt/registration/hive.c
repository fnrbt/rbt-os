#include <ntoskrnl.h>
#include "addresses.h"

#define UPSTREAM(name) ((__typeof__(&name))VA_##name)

/* Flat CMLIB trusts cell indices. Only open the trusted mkhive artifact,
 * in a contiguous, writable mapping granted exclusively to this instance. */
static NTSTATUS OpenHive(PHHIVE hive, PVOID image, SIZE_T bytes)
{
    PHBASE_BLOCK header = image;
    if (bytes < 2 * HBLOCK_SIZE || header->Length != bytes - HBLOCK_SIZE ||
        header->Length % HBLOCK_SIZE || header->RootCell >= header->Length ||
        HvGetCellType(header->RootCell) != Stable)
        return STATUS_REGISTRY_CORRUPT;

    /* CMLIB validates the base block and writes BootType in place. It owns
     * neither the image nor any allocations in this read-only mode. */
    return UPSTREAM(HvInitialize)(hive, HINIT_FLAT, 0, HFILE_TYPE_PRIMARY, image,
                                  NULL, NULL, NULL, NULL, NULL, NULL, 1, NULL);
}

static HCELL_INDEX FindSubkey(PHHIVE hive, HCELL_INDEX key, PCUNICODE_STRING name)
{
    return UPSTREAM(CmpFindSubKeyByName)(hive, (PCM_KEY_NODE)HvGetCell(hive, key), name);
}

static NTSTATUS CheckValue(PHHIVE hive, HCELL_INDEX key, PCUNICODE_STRING name,
                           ULONG type, const VOID *expected, ULONG bytes)
{
    HCELL_INDEX cell = UPSTREAM(CmpFindValueByName)(hive, (PCM_KEY_NODE)HvGetCell(hive, key), name);
    if (cell == HCELL_NIL)
        return STATUS_OBJECT_NAME_NOT_FOUND;

    PCM_KEY_VALUE value = (PCM_KEY_VALUE)HvGetCell(hive, cell);
    ULONG length;
    PVOID data;
    BOOLEAN allocated;
    HCELL_INDEX dataCell;
    /* The linked CMLIB returns pointers into the flat image for both inline
     * and separate data cells; flat hives have no cell release routine. */
    if (!UPSTREAM(CmpGetValueData)(hive, value, &length, &data, &allocated, &dataCell))
        return STATUS_REGISTRY_CORRUPT;
    if (value->Type != type || length != bytes)
        return STATUS_DATA_ERROR;
    for (ULONG i = 0; i < bytes; ++i)
        if (((const UCHAR *)data)[i] != ((const UCHAR *)expected)[i])
            return STATUS_DATA_ERROR;
    return STATUS_SUCCESS;
}

/* The kernel must already have initialized its real NLS tables. Look up
 * names relative to the .DEFAULT root, with no CM mounts or NT handles. */
NTSTATUS NTAPI RegistrationHiveProbe(PVOID image, SIZE_T bytes)
{
    HHIVE hive;
    NTSTATUS status = OpenHive(&hive, image, bytes);
    if (!NT_SUCCESS(status))
        return status;

    const UNICODE_STRING controlPanel = RTL_CONSTANT_STRING(L"Control Panel");
    const UNICODE_STRING desktop = RTL_CONSTANT_STRING(L"Desktop");
    const UNICODE_STRING windowMetrics = RTL_CONSTANT_STRING(L"WindowMetrics");
    HCELL_INDEX controlKey = FindSubkey(&hive, hive.BaseBlock->RootCell, &controlPanel);
    if (controlKey == HCELL_NIL)
        return STATUS_OBJECT_PATH_NOT_FOUND;
    HCELL_INDEX desktopKey = FindSubkey(&hive, controlKey, &desktop);
    if (desktopKey == HCELL_NIL)
        return STATUS_OBJECT_PATH_NOT_FOUND;
    HCELL_INDEX metricsKey = FindSubkey(&hive, desktopKey, &windowMetrics);
    if (metricsKey == HCELL_NIL)
        return STATUS_OBJECT_PATH_NOT_FOUND;

    const UNICODE_STRING dragFullWindows = RTL_CONSTANT_STRING(L"DragFullWindows");
    const UNICODE_STRING menuShowDelay = RTL_CONSTANT_STRING(L"MenuShowDelay");
    const UNICODE_STRING preferencesMask = RTL_CONSTANT_STRING(L"UserPreferencesMask");
    const UNICODE_STRING appliedDpi = RTL_CONSTANT_STRING(L"AppliedDPI");
    const UCHAR preferences[] = {0x10, 0, 0, 0x80};
    const ULONG dpi = 96;

    status = CheckValue(&hive, desktopKey, &dragFullWindows, REG_SZ, L"1", sizeof(L"1"));
    if (!NT_SUCCESS(status))
        return status;
    status = CheckValue(&hive, desktopKey, &menuShowDelay, REG_SZ, L"400", sizeof(L"400"));
    if (!NT_SUCCESS(status))
        return status;
    status = CheckValue(&hive, desktopKey, &preferencesMask, REG_BINARY,
                        preferences, sizeof(preferences));
    if (!NT_SUCCESS(status))
        return status;
    return CheckValue(&hive, metricsKey, &appliedDpi, REG_DWORD, &dpi, sizeof(dpi));
}
