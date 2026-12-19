#include "hive.h"
#include "cmlib.h"

_Static_assert(sizeof(ULONG) == 4 && sizeof(WCHAR) == 2, "Windows hive types required");
_Static_assert(HIVE_IMAGE_BYTES == 2 * HBLOCK_SIZE, "one base block and one bin");

enum { CELL_ALIGNMENT = 16 };
_Static_assert(sizeof(HBIN) % CELL_ALIGNMENT == 0, "CMLIB cell starts are aligned");

struct Hive {
    HHIVE hive; // CMLIB's file callbacks receive a pointer to this first member.
    HiveStorage storage;
    BOOLEAN io_failed;
};

VOID NTAPI KeQuerySystemTime(PLARGE_INTEGER time)
{
    // Sequence numbers, not an ambient clock, identify writes to private hives.
    time->QuadPart = 116444736000000000LL; // 1970-01-01 UTC.
}

static BOOLEAN NTAPI write_file(PHHIVE hive, ULONG type, PULONG offset, PVOID data, SIZE_T bytes)
{
    const HiveStorage *storage = &((Hive *)hive)->storage;
    return type == HFILE_TYPE_PRIMARY && *offset <= HIVE_IMAGE_BYTES &&
           bytes <= HIVE_IMAGE_BYTES - *offset &&
           storage->write_at(storage->descriptor, *offset, data, bytes);
}

static BOOLEAN NTAPI flush_file(PHHIVE hive, ULONG type, PLARGE_INTEGER offset, ULONG bytes)
{
    (void)offset;
    (void)bytes;
    const HiveStorage *storage = &((Hive *)hive)->storage;
    return type == HFILE_TYPE_PRIMARY && storage->flush(storage->descriptor);
}

static const void *claim_cell(const HBIN *bin, uint16_t *sizes, HCELL_INDEX cell, size_t *bytes)
{
    if (cell >= HBLOCK_SIZE || cell % CELL_ALIGNMENT || !sizes[cell / CELL_ALIGNMENT])
        return NULL;
    *bytes = sizes[cell / CELL_ALIGNMENT];
    sizes[cell / CELL_ALIGNMENT] = 0;
    return (const uint8_t *)bin + cell + sizeof(HCELL);
}

// CMLIB's memory loader has no byte count and trusts internal cell indices.
// Admit only our flat, single-bin layout and distinct, allocated cell starts.
static BOOLEAN valid_image(const HBASE_BLOCK *image)
{
    const HBIN *bin = (const void *)(image + 1);
    if (image->Length != HBLOCK_SIZE || image->Minor != HSYS_MINOR ||
        bin->Signature != HV_HBIN_SIGNATURE || bin->FileOffset || bin->Size != HBLOCK_SIZE)
        return FALSE;

    uint16_t sizes[HBLOCK_SIZE / CELL_ALIGNMENT] = {0};
    for (size_t offset = sizeof(*bin); offset < HBLOCK_SIZE;) {
        int64_t size = ((const HCELL *)((const uint8_t *)bin + offset))->Size;
        size_t extent = (size_t)(size < 0 ? -size : size);
        if (extent < CELL_ALIGNMENT || extent % CELL_ALIGNMENT || extent > HBLOCK_SIZE - offset)
            return FALSE;
        if (size < 0) sizes[offset / CELL_ALIGNMENT] = (uint16_t)(extent - sizeof(HCELL));
        offset += extent;
    }

    size_t bytes;
    const CM_KEY_NODE *root = claim_cell(bin, sizes, image->RootCell, &bytes);
    if (!root || bytes < FIELD_OFFSET(CM_KEY_NODE, Name) || root->Signature != CM_KEY_NODE_SIGNATURE ||
        root->NameLength > bytes - FIELD_OFFSET(CM_KEY_NODE, Name) ||
        (root->Flags & ~(KEY_HIVE_ENTRY | KEY_NO_DELETE | KEY_COMP_NAME)) ||
        root->Parent != HCELL_NIL || root->Security != HCELL_NIL || root->Class != HCELL_NIL ||
        root->ClassLength || root->SubKeyCounts[Stable] || root->SubKeyCounts[Volatile] ||
        root->SubKeyLists[Stable] != HCELL_NIL || root->SubKeyLists[Volatile] != HCELL_NIL ||
        root->ValueList.Count > HIVE_MAX_VALUES)
        return FALSE;

    if (root->ValueList.Count) {
        const HCELL_INDEX *list = claim_cell(bin, sizes, root->ValueList.List, &bytes);
        if (!list || root->ValueList.Count > bytes / sizeof(*list)) return FALSE;
        for (ULONG i = 0; i < root->ValueList.Count; ++i) {
            const CM_KEY_VALUE *value = claim_cell(bin, sizes, list[i], &bytes);
            if (!value || bytes < FIELD_OFFSET(CM_KEY_VALUE, Name) || value->Signature != CM_KEY_VALUE_SIGNATURE ||
                value->NameLength > bytes - FIELD_OFFSET(CM_KEY_VALUE, Name) || (value->Flags & ~VALUE_COMP_NAME) ||
                (value->Flags & VALUE_COMP_NAME ? value->NameLength > HIVE_MAX_NAME_UNITS :
                    value->NameLength % sizeof(WCHAR) || value->NameLength > HIVE_MAX_NAME_UNITS * sizeof(WCHAR)))
                return FALSE;
            ULONG length;
            if (CmpIsKeyValueSmall(&length, value->DataLength)) {
                if (length > CM_KEY_VALUE_SMALL) return FALSE;
            } else if (length <= CM_KEY_VALUE_SMALL || length > HIVE_MAX_DATA_BYTES ||
                       !claim_cell(bin, sizes, value->Data, &bytes) || length > bytes) {
                return FALSE;
            }
        }
    } else if (root->ValueList.List != HCELL_NIL) {
        return FALSE;
    }
    for (size_t i = 0; i < sizeof(sizes) / sizeof(*sizes); ++i)
        if (sizes[i]) return FALSE;
    return TRUE;
}

uint32_t HiveOpen(const HiveStorage *storage, const uint16_t *label, int create, Hive **out)
{
    *out = NULL;
    if (!storage->read_at || !!storage->write_at != !!storage->flush)
        return HIVE_INVALID_PARAMETER;
    if (create && !storage->write_at) return HIVE_ACCESS_DENIED;
    if (create ? storage->size_bytes != 0 : storage->size_bytes != HIVE_IMAGE_BYTES)
        return create ? HIVE_INVALID_PARAMETER : HIVE_NOT_REGISTRY_FILE;

    WCHAR name[HIVE_FILENAME_MAXLEN + 1];
    size_t units = 0;
    if (label) {
        while (label[units]) {
            if (units == HIVE_FILENAME_MAXLEN) return HIVE_INVALID_PARAMETER;
            name[units] = label[units];
            ++units;
        }
    }
    name[units] = 0;
    UNICODE_STRING filename = { (USHORT)(units * sizeof(WCHAR)), (USHORT)sizeof(name), name };

    PHBASE_BLOCK image = NULL;
    uint32_t status;
    if (!create) {
        image = CmpAllocate(HIVE_IMAGE_BYTES, FALSE, 0);
        if (!image) return HIVE_NO_MEMORY;
        if (!storage->read_at(storage->descriptor, 0, image, HIVE_IMAGE_BYTES)) {
            status = HIVE_REGISTRY_IO_FAILED;
            goto release_image;
        }
        for (size_t i = 0; i <= units; ++i) {
            if (image->FileName[i] != name[i]) {
                status = HIVE_NOT_REGISTRY_FILE;
                goto release_image;
            }
        }
        if (!valid_image(image)) {
            status = HIVE_REGISTRY_CORRUPT;
            goto release_image;
        }
    }

    Hive *service = CmpAllocate(sizeof(*service), FALSE, 0);
    if (!service) {
        status = HIVE_NO_MEMORY;
        goto release_image;
    }
    service->storage = *storage;
    service->io_failed = FALSE;
    HHIVE *hive = &service->hive;
    status = (uint32_t)HvInitialize(hive, create ? HINIT_CREATE : HINIT_MEMORY, 0,
                                   HFILE_TYPE_PRIMARY, image, CmpAllocate, CmpFree, NULL,
                                   storage->write_at ? write_file : NULL, NULL,
                                   storage->flush ? flush_file : NULL, 1, &filename);
    if (status != HIVE_SUCCESS) {
        CmpFree(service, 0);
    } else if (create) {
        // HvpAddBin assumes the bitmap growth allocation succeeds. Provision
        // its first word explicitly; this profile only ever needs one bit.
        PULONG dirty = CmpAllocate(sizeof(*dirty), TRUE, 0);
        if (!dirty) {
            status = HIVE_NO_MEMORY;
        } else {
            RtlInitializeBitMap(&hive->DirtyVector, dirty, sizeof(*dirty) * 8);
            RtlClearAllBits(&hive->DirtyVector);
            if (!CmCreateRootNode(hive, L"Root")) status = HIVE_NO_MEMORY;
            else if (!HvSyncHive(hive)) status = HIVE_REGISTRY_IO_FAILED;
        }
        if (status != HIVE_SUCCESS) HiveClose(service);
    }
    if (status == HIVE_SUCCESS) *out = service;

release_image:
    if (image) CmpFree(image, 0);
    return status;
}

void HiveClose(Hive *service)
{
    HvFree(&service->hive);
    CmpFree(service, 0);
}

// Do not let CMLIB grow a second bin. This scans one bounded bin only when
// allocating, and uses the allocator's actual aligned extent, not free totals.
static BOOLEAN cell_fits(PHHIVE hive, ULONG bytes)
{
    size_t needed = ROUND_UP(bytes + sizeof(HCELL), CELL_ALIGNMENT);
    const HBIN *bin = (const void *)hive->Storage[Stable].BlockList[0].BinAddress;
    for (size_t offset = sizeof(*bin); offset < HBLOCK_SIZE;) {
        LONG size = ((const HCELL *)((const uint8_t *)bin + offset))->Size;
        if (size >= (LONG)needed) return TRUE;
        offset += (size_t)(size < 0 ? -size : size);
    }
    return FALSE;
}

static uint32_t set_value(PHHIVE hive, PCM_KEY_NODE root, const UNICODE_STRING *name,
                          HCELL_INDEX cell, ULONG type, const uint8_t *data, ULONG bytes)
{
    BOOLEAN adding = cell == HCELL_NIL;
    if (adding) {
        if (root->ValueList.Count == HIVE_MAX_VALUES) return HIVE_INSUFFICIENT_RESOURCES;
        ULONG need = FIELD_OFFSET(CM_KEY_VALUE, Name) + CmpNameSize(hive, name);
        if (!cell_fits(hive, need)) return HIVE_INSUFFICIENT_RESOURCES;
        cell = HvAllocateCell(hive, need, Stable, HCELL_NIL);
        if (cell == HCELL_NIL) return HIVE_INSUFFICIENT_RESOURCES;
    }

    PCM_KEY_VALUE value = (PCM_KEY_VALUE)HvGetCell(hive, cell);
    ULONG old_length = 0;
    BOOLEAN external = !adding && !CmpIsKeyValueSmall(&old_length, value->DataLength);
    HCELL_INDEX old_data = external ? value->Data : HCELL_NIL;
    HCELL_INDEX new_data = HCELL_NIL;
    uint32_t status = HIVE_INSUFFICIENT_RESOURCES;
    if (bytes > CM_KEY_VALUE_SMALL) {
        if (external) {
            PVOID buffer = HvGetCell(hive, old_data);
            if ((ULONG)HvGetCellSize(hive, buffer) >= bytes) {
                HvMarkCellDirty(hive, old_data, FALSE);
                memcpy(buffer, data, bytes);
                new_data = old_data;
            }
            HvReleaseCell(hive, old_data);
        }
        if (new_data == HCELL_NIL) {
            if (!cell_fits(hive, bytes)) goto fail;
            status = (uint32_t)CmpSetValueDataNew(hive, (PVOID)data, bytes, Stable, cell, &new_data);
            if (status != HIVE_SUCCESS) goto fail;
        }
    }

    if (adding) {
        ULONG count = root->ValueList.Count;
        ULONG need = (count + 1) * sizeof(HCELL_INDEX);
        BOOLEAN needs_cell = TRUE;
        if (count) {
            PVOID list = HvGetCell(hive, root->ValueList.List);
            needs_cell = (ULONG)HvGetCellSize(hive, list) < need;
            HvReleaseCell(hive, root->ValueList.List);
            HvMarkCellDirty(hive, root->ValueList.List, FALSE);
        }
        status = HIVE_INSUFFICIENT_RESOURCES;
        if (needs_cell && !cell_fits(hive, need)) goto fail;
        status = (uint32_t)CmpAddValueToList(hive, cell, count, Stable, &root->ValueList);
        if (status != HIVE_SUCCESS) goto fail;
        HvMarkCellDirty(hive, hive->BaseBlock->RootCell, FALSE);
        value->Signature = CM_KEY_VALUE_SIGNATURE;
        value->NameLength = CmpCopyName(hive, value->Name, name);
        value->Flags = value->NameLength < name->Length ? VALUE_COMP_NAME : 0;
    }

    if (external && old_data != new_data) HvFreeCell(hive, old_data);
    HvMarkCellDirty(hive, cell, FALSE);
    value->Type = type;
    if (bytes <= CM_KEY_VALUE_SMALL) {
        value->Data = 0;
        if (bytes) memcpy(&value->Data, data, bytes);
        value->DataLength = CM_KEY_VALUE_SPECIAL_SIZE + bytes;
    } else {
        value->Data = new_data;
        value->DataLength = bytes;
    }
    HvReleaseCell(hive, cell);
    return HIVE_SUCCESS;

fail:
    HvReleaseCell(hive, cell);
    if (new_data != HCELL_NIL && new_data != old_data) HvFreeCell(hive, new_data);
    if (adding) HvFreeCell(hive, cell);
    return status;
}

static BOOLEAN value_name(UNICODE_STRING *name, const uint16_t *chars, size_t units)
{
    if (units > HIVE_MAX_NAME_UNITS || (units && !chars)) return FALSE;
    for (size_t i = 0; i < units; ++i)
        if (!chars[i]) return FALSE;
    USHORT bytes = (USHORT)(units * sizeof(*chars));
    *name = (UNICODE_STRING){ bytes, bytes, (WCHAR *)chars };
    return TRUE;
}

uint32_t HiveSetValue(Hive *service, const uint16_t *chars, size_t units,
                      uint32_t type, const void *data, size_t bytes)
{
    UNICODE_STRING name;
    if (!value_name(&name, chars, units) || bytes > HIVE_MAX_DATA_BYTES || (bytes && !data))
        return HIVE_INVALID_PARAMETER;
    if (!service->storage.write_at) return HIVE_ACCESS_DENIED;
    if (service->io_failed) return HIVE_REGISTRY_IO_FAILED;

    HHIVE *hive = &service->hive;
    HCELL_INDEX root_cell = hive->BaseBlock->RootCell;
    PCM_KEY_NODE root = (PCM_KEY_NODE)HvGetCell(hive, root_cell);
    HCELL_INDEX cell = CmpFindValueByName(hive, root, &name);
    uint32_t status = set_value(hive, root, &name, cell, type, data, (ULONG)bytes);
    HvReleaseCell(hive, root_cell);
    if (status == HIVE_SUCCESS && !HvSyncHive(hive)) {
        // Do not serve uncommitted state after a potentially partial write.
        service->io_failed = TRUE;
        return HIVE_REGISTRY_IO_FAILED;
    }
    return status;
}

uint32_t HiveQueryValue(Hive *service, const uint16_t *chars, size_t units,
                        uint32_t *type, void *data, size_t *bytes)
{
    UNICODE_STRING name;
    if (!value_name(&name, chars, units)) return HIVE_INVALID_PARAMETER;
    if (service->io_failed) return HIVE_REGISTRY_IO_FAILED;

    HHIVE *hive = &service->hive;
    HCELL_INDEX root_cell = hive->BaseBlock->RootCell;
    PCM_KEY_NODE root = (PCM_KEY_NODE)HvGetCell(hive, root_cell);
    HCELL_INDEX cell = CmpFindValueByName(hive, root, &name);
    HvReleaseCell(hive, root_cell);
    if (cell == HCELL_NIL) return HIVE_OBJECT_NAME_NOT_FOUND;

    PCM_KEY_VALUE value = (PCM_KEY_VALUE)HvGetCell(hive, cell);
    ULONG length;
    PVOID buffer;
    BOOLEAN allocated;
    HCELL_INDEX release;
    uint32_t status = HIVE_REGISTRY_CORRUPT;
    if (CmpGetValueData(hive, value, &length, &buffer, &allocated, &release)) {
        status = HIVE_SUCCESS;
        if (data) {
            if (*bytes < length) status = HIVE_BUFFER_TOO_SMALL;
            else if (length) memcpy(data, buffer, length);
        }
        if (type) *type = value->Type;
        *bytes = length;
        if (allocated) hive->Free(buffer, 0);
        if (release != HCELL_NIL) HvReleaseCell(hive, release);
    }
    HvReleaseCell(hive, cell);
    return status;
}

size_t HiveMakeRequest(void *out, size_t capacity, unsigned operation,
                       const uint16_t *name, size_t name_units,
                       uint32_t type, const void *data, size_t bytes)
{
    if (name_units > HIVE_MAX_NAME_UNITS || bytes > HIVE_MAX_DATA_BYTES ||
        (name_units && !name) ||
        (operation == HIVE_QUERY_VALUE ? type || data : operation != HIVE_SET_VALUE || (bytes && !data)))
        return 0;
    size_t name_bytes = name_units * 2;
    size_t size = HIVE_REQUEST_HEADER_BYTES + name_bytes + (operation == HIVE_SET_VALUE ? bytes : 0);
    if (capacity < size) return 0;
    uint8_t *p = out;
    HiveWriteU32(p, HIVE_MESSAGE_VERSION);
    HiveWriteU32(p + 4, operation);
    HiveWriteU32(p + 8, (uint32_t)name_bytes);
    HiveWriteU32(p + 12, type);
    HiveWriteU32(p + 16, (uint32_t)bytes);
    for (size_t i = 0; i < name_units; ++i) {
        if (!name[i]) return 0;
        p[HIVE_REQUEST_HEADER_BYTES + 2 * i] = (uint8_t)name[i];
        p[HIVE_REQUEST_HEADER_BYTES + 2 * i + 1] = (uint8_t)(name[i] >> 8);
    }
    if (operation == HIVE_SET_VALUE && bytes) memcpy(p + HIVE_REQUEST_HEADER_BYTES + name_bytes, data, bytes);
    return size;
}

size_t HiveDispatch(Hive *service, unsigned granted, const void *request, size_t request_bytes,
                    void *reply, size_t reply_bytes)
{
    if (reply_bytes < HIVE_REPLY_HEADER_BYTES) return 0;
    const uint8_t *in = request;
    uint8_t *out = reply;
    uint32_t status = HIVE_INVALID_PARAMETER, reply_type = 0, reply_length = 0;
    size_t written = HIVE_REPLY_HEADER_BYTES;
    if (request_bytes < HIVE_REQUEST_HEADER_BYTES || request_bytes > HIVE_MAX_REQUEST_BYTES ||
        HiveReadU32(in) != HIVE_MESSAGE_VERSION)
        goto respond;

    uint32_t op = HiveReadU32(in + 4), name_bytes = HiveReadU32(in + 8);
    uint32_t type = HiveReadU32(in + 12), bytes = HiveReadU32(in + 16);
    if (name_bytes % 2 || name_bytes > HIVE_MAX_NAME_UNITS * 2 || bytes > HIVE_MAX_DATA_BYTES)
        goto respond;
    if (op == HIVE_QUERY_VALUE) {
        if (type || request_bytes != HIVE_REQUEST_HEADER_BYTES + name_bytes) goto respond;
    } else if (op == HIVE_SET_VALUE) {
        if (request_bytes != HIVE_REQUEST_HEADER_BYTES + name_bytes + bytes) goto respond;
    } else {
        goto respond;
    }

    WCHAR chars[HIVE_MAX_NAME_UNITS];
    size_t units = name_bytes / 2;
    const uint8_t *payload = in + HIVE_REQUEST_HEADER_BYTES;
    for (size_t i = 0; i < units; ++i) {
        chars[i] = (WCHAR)(payload[2 * i] | (unsigned)payload[2 * i + 1] << 8);
        if (!chars[i]) goto respond;
    }
    if (op == HIVE_SET_VALUE) {
        status = granted & HIVE_SET_ACCESS ?
            HiveSetValue(service, chars, units, type, payload + name_bytes, bytes) : HIVE_ACCESS_DENIED;
    } else if (granted & HIVE_QUERY_ACCESS) {
        size_t capacity = reply_bytes - HIVE_REPLY_HEADER_BYTES;
        size_t length = bytes < capacity ? bytes : capacity;
        status = HiveQueryValue(service, chars, units, &reply_type, out + HIVE_REPLY_HEADER_BYTES, &length);
        if (status == HIVE_SUCCESS || status == HIVE_BUFFER_TOO_SMALL) reply_length = (uint32_t)length;
        if (status == HIVE_SUCCESS) written += length;
    } else {
        status = HIVE_ACCESS_DENIED;
    }

respond:
    HiveWriteU32(out, HIVE_MESSAGE_VERSION);
    HiveWriteU32(out + 4, status);
    HiveWriteU32(out + 8, reply_type);
    HiveWriteU32(out + 12, reply_length);
    return written;
}
