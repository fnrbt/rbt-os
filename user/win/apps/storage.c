#define WINUSERAPI
#define WINGDIAPI
#define WINBASEAPI
#define WINADVAPI
#define WINMMAPI
#define _GDI32_
#include <windows.h>
#include <stdint.h>
#include <string.h>
#include "app-hive.h"

NTSYSAPI BOOLEAN NTAPI RtlIsTextUnicode(const VOID *buffer, INT bytes, INT *tests);

// File and hive grants are disjoint. Each starts with a little-endian rights
// word, and the owner lends the pages exclusively until the next binding.
enum {
    StorageBytes = 4096, FileOffset = 3280,
    FileRead = 1, FileWrite = 2, KeyQuery = 4, KeySet = 8,
    FileRights = FileRead | FileWrite, KeyRights = KeyQuery | KeySet,
    HandleCount = 16,
};

static const WCHAR file_name[] = L"session.dat";
static const WCHAR key_name[] = L"Software\\Microsoft\\WinMine";

typedef struct {
    DWORD rights, file_exists, file_bytes;
    BYTE reserved[FileOffset - 3 * sizeof(DWORD)];
    BYTE file[StorageBytes - FileOffset];
} StoragePage;

_Static_assert(sizeof(DWORD) == 4 && sizeof(WCHAR) == 2, "storage page encoding");
_Static_assert(sizeof(StoragePage) == StorageBytes && offsetof(StoragePage, file) == FileOffset,
               "file grant ABI");
_Static_assert(FileRead == FILE_SHARE_READ && FileWrite == FILE_SHARE_WRITE, "file sharing bits");

// The binding and its objects are local to the single-thread app instance.
// A new binding invalidates every handle without reusing its token.
typedef enum { FileHandle, KeyHandle, MappingHandle } HandleKind;
typedef struct {
    UINT_PTR token;
    HandleKind kind;
    DWORD rights, sharing;
    union { DWORD cursor, extent; Hive *hive; };
} StorageHandle;

static StoragePage *page;
static DWORD granted;
static StorageHandle handles[HandleCount];
static UINT_PTR serial = 0x1000;

// Read views are private snapshots, not writable aliases of the grant.
typedef struct {
    SIZE_T bytes;
    _Alignas(WCHAR) BYTE data[sizeof(page->file)];
} StorageView;

static StorageView views[HandleCount];

static void discard_view(StorageView *view)
{
    memset(view->data, 0, view->bytes);
    view->bytes = 0;
}

void AppStorageInit(void *base, unsigned size)
{
    page = NULL;
    granted = 0;
    memset(handles, 0, sizeof(handles));
    for (unsigned i = 0; i < HandleCount; ++i)
        if (views[i].bytes) discard_view(&views[i]);

    DWORD rights = 0;
    if (base && size >= StorageBytes && (uintptr_t)base % _Alignof(StoragePage) == 0)
        rights = *(const DWORD *)base;
    void *hive_base = (rights & KeyRights) && !(rights & ~KeyRights) ? base : NULL;
    if (AppHiveBind(hive_base, size, (rights & KeySet) != 0)) {
        granted = rights;
    } else if ((rights & FileRights) && !(rights & ~FileRights)) {
        StoragePage *candidate = base;
        if (candidate->file_exists <= 1 && candidate->file_bytes <= sizeof(candidate->file) &&
            (candidate->file_exists || !candidate->file_bytes)) {
            page = candidate;
            granted = rights;
        }
    }
}

BOOL AppFileCanSave(void)
{
    return page && (granted & FileWrite);
}

static StorageHandle *allocate_handle(HandleKind kind, DWORD rights)
{
    if (serial == (UINTPTR_MAX - HandleCount) / HandleCount) return NULL;
    for (unsigned i = 0; i < HandleCount; ++i) {
        StorageHandle *handle = &handles[i];
        if (!handle->token) {
            *handle = (StorageHandle){.token = (++serial * HandleCount) + i,
                                      .kind = kind, .rights = rights};
            return handle;
        }
    }
    return NULL;
}

static StorageHandle *get_handle(HANDLE id, HandleKind kind)
{
    UINT_PTR token = (UINT_PTR)id;
    StorageHandle *handle = &handles[token % HandleCount];
    return token && handle->token == token && handle->kind == kind ? handle : NULL;
}

static unsigned fold_ascii(unsigned ch)
{
    return ch >= 'A' && ch <= 'Z' ? ch + ('a' - 'A') : ch;
}

static BOOL matches_wide(LPCWSTR actual, LPCWSTR expected)
{
    while (fold_ascii(*actual) == fold_ascii(*expected)) {
        if (!*expected) return TRUE;
        ++actual;
        ++expected;
    }
    return FALSE;
}

static BOOL matches_file_ansi(LPCSTR actual)
{
    const WCHAR *expected = file_name;
    while (fold_ascii((unsigned char)*actual) == *expected) {
        if (!*expected) return TRUE;
        ++actual;
        ++expected;
    }
    return FALSE;
}

static BOOL file_error(DWORD error)
{
    SetLastError(error);
    return FALSE;
}

static LPVOID mapping_error(DWORD error)
{
    SetLastError(error);
    return NULL;
}

static BOOL file_is_mapped(void)
{
    for (unsigned i = 0; i < HandleCount; ++i)
        if (views[i].bytes || (handles[i].token && handles[i].kind == MappingHandle)) return TRUE;
    return FALSE;
}

DWORD WINAPI GetFullPathNameW(LPCWSTR name, DWORD capacity, LPWSTR buffer, LPWSTR *part)
{
    if (part) *part = NULL;
    DWORD error;
    if (!name) {
        error = ERROR_INVALID_PARAMETER;
    } else if (!page || !(granted & FileRights)) {
        error = ERROR_ACCESS_DENIED;
    } else if (!matches_wide(name, file_name)) {
        error = ERROR_FILE_NOT_FOUND;
    } else {
        // The projection is a flat namespace with one canonical name.
        DWORD needed = sizeof(file_name) / sizeof(*file_name);
        if (capacity < needed) return needed;
        if (buffer) {
            memcpy(buffer, file_name, sizeof(file_name));
            if (part) *part = buffer;
            return needed - 1;
        }
        error = ERROR_INVALID_PARAMETER;
    }
    if (buffer && capacity) *buffer = 0;
    SetLastError(error);
    return 0;
}

DWORD WINAPI GetFileAttributesW(LPCWSTR name)
{
    if (!name)
        SetLastError(ERROR_INVALID_PARAMETER);
    else if (!page || !(granted & FileRights))
        SetLastError(ERROR_ACCESS_DENIED);
    else if (!matches_wide(name, file_name) || !page->file_exists)
        SetLastError(ERROR_FILE_NOT_FOUND);
    else
        return FILE_ATTRIBUTE_NORMAL;
    return INVALID_FILE_ATTRIBUTES;
}

static HANDLE open_file(BOOL matches, DWORD access, DWORD sharing, LPSECURITY_ATTRIBUTES security,
                        DWORD disposition, DWORD attributes, HANDLE template_file)
{
    DWORD error;
    if (!page || !(granted & FileRights)) {
        error = ERROR_ACCESS_DENIED;
    } else if (!matches) {
        error = ERROR_FILE_NOT_FOUND;
    } else if ((access & ~(GENERIC_READ | GENERIC_WRITE)) ||
               (sharing & ~(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)) ||
               security || (attributes & ~FILE_ATTRIBUTE_NORMAL) || template_file ||
               disposition < CREATE_NEW || disposition > TRUNCATE_EXISTING) {
        error = ERROR_INVALID_PARAMETER;
    } else {
        DWORD rights = (access & GENERIC_READ ? FileRead : 0) | (access & GENERIC_WRITE ? FileWrite : 0);
        BOOL existed = page->file_exists != 0;
        BOOL truncate = disposition == CREATE_ALWAYS || disposition == TRUNCATE_EXISTING;
        BOOL create = !existed && disposition != OPEN_EXISTING && disposition != TRUNCATE_EXISTING;
        if ((rights & ~granted) || (truncate && !(rights & FileWrite)) ||
            (create && !(granted & FileWrite))) {
            error = ERROR_ACCESS_DENIED;
        } else if (!existed && !create) {
            error = ERROR_FILE_NOT_FOUND;
        } else if (existed && disposition == CREATE_NEW) {
            error = ERROR_FILE_EXISTS;
        } else if (truncate && page->file_bytes && file_is_mapped()) {
            error = ERROR_USER_MAPPED_FILE;
        } else {
            for (unsigned i = 0; i < HandleCount; ++i) {
                const StorageHandle *open = &handles[i];
                if (open->token && open->kind == FileHandle && ((rights & ~open->sharing) ||
                    (open->rights & ~sharing))) {
                    SetLastError(ERROR_SHARING_VIOLATION);
                    return INVALID_HANDLE_VALUE;
                }
            }
            StorageHandle *handle = allocate_handle(FileHandle, rights);
            if (handle) {
                handle->sharing = sharing;
                if (create) page->file_exists = 1;
                if (truncate) page->file_bytes = 0;
                if (disposition == CREATE_ALWAYS || disposition == OPEN_ALWAYS)
                    SetLastError(existed ? ERROR_ALREADY_EXISTS : ERROR_SUCCESS);
                return (HANDLE)handle->token;
            }
            error = ERROR_TOO_MANY_OPEN_FILES;
        }
    }
    SetLastError(error);
    return INVALID_HANDLE_VALUE;
}

HANDLE WINAPI CreateFileW(LPCWSTR name, DWORD access, DWORD sharing, LPSECURITY_ATTRIBUTES security,
                          DWORD disposition, DWORD attributes, HANDLE template_file)
{
    if (!name) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return INVALID_HANDLE_VALUE;
    }
    return open_file(matches_wide(name, file_name), access, sharing, security,
                     disposition, attributes, template_file);
}

HANDLE WINAPI CreateFileA(LPCSTR name, DWORD access, DWORD sharing, LPSECURITY_ATTRIBUTES security,
                          DWORD disposition, DWORD attributes, HANDLE template_file)
{
    if (!name) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return INVALID_HANDLE_VALUE;
    }
    return open_file(matches_file_ansi(name), access, sharing, security,
                     disposition, attributes, template_file);
}

BOOL WINAPI ReadFile(HANDLE file, LPVOID buffer, DWORD bytes, LPDWORD transferred, LPOVERLAPPED overlapped)
{
    if (transferred) *transferred = 0;
    StorageHandle *handle = get_handle(file, FileHandle);
    if (!handle) return file_error(ERROR_INVALID_HANDLE);
    if (!(handle->rights & FileRead)) return file_error(ERROR_ACCESS_DENIED);
    if (!transferred || overlapped || (bytes && !buffer)) return file_error(ERROR_INVALID_PARAMETER);

    DWORD position = handle->cursor;
    DWORD available = position < page->file_bytes ? page->file_bytes - position : 0;
    if (bytes > available) bytes = available;
    if (bytes) {
        memmove(buffer, page->file + position, bytes);
        handle->cursor = position + bytes;
    }
    *transferred = bytes;
    return TRUE;
}

BOOL WINAPI WriteFile(HANDLE file, LPCVOID buffer, DWORD bytes, LPDWORD transferred, LPOVERLAPPED overlapped)
{
    if (transferred) *transferred = 0;
    StorageHandle *handle = get_handle(file, FileHandle);
    if (!handle) return file_error(ERROR_INVALID_HANDLE);
    if (!(handle->rights & FileWrite)) return file_error(ERROR_ACCESS_DENIED);
    if (!transferred || overlapped || (bytes && !buffer)) return file_error(ERROR_INVALID_PARAMETER);

    DWORD position = handle->cursor;
    if (bytes > sizeof(page->file) - position) return file_error(ERROR_DISK_FULL);
    if (bytes) {
        memmove(page->file + position, buffer, bytes);
        if (position > page->file_bytes)
            memset(page->file + page->file_bytes, 0, position - page->file_bytes);
        handle->cursor = position + bytes;
        if (handle->cursor > page->file_bytes) page->file_bytes = handle->cursor;
    }
    *transferred = bytes;
    return TRUE;
}

BOOL WINAPI SetFilePointerEx(HANDLE file, LARGE_INTEGER distance, PLARGE_INTEGER position, DWORD method)
{
    StorageHandle *handle = get_handle(file, FileHandle);
    if (!handle) return file_error(ERROR_INVALID_HANDLE);
    if (!handle->rights) return file_error(ERROR_ACCESS_DENIED);

    LONGLONG origin;
    switch (method) {
    case FILE_BEGIN: origin = 0; break;
    case FILE_CURRENT: origin = handle->cursor; break;
    case FILE_END: origin = page->file_bytes; break;
    default: return file_error(ERROR_INVALID_PARAMETER);
    }
    if (distance.QuadPart < -origin) return file_error(ERROR_NEGATIVE_SEEK);
    if (distance.QuadPart > (LONGLONG)sizeof(page->file) - origin) return file_error(ERROR_INVALID_PARAMETER);
    handle->cursor = (DWORD)(origin + distance.QuadPart);
    if (position) position->QuadPart = handle->cursor;
    return TRUE;
}

DWORD WINAPI SetFilePointer(HANDLE file, LONG distance, PLONG high, DWORD method)
{
    LARGE_INTEGER offset, position;
    offset.QuadPart = high ? (LONGLONG)*high * 0x100000000LL + (DWORD)distance : distance;
    if (!SetFilePointerEx(file, offset, &position, method)) return INVALID_SET_FILE_POINTER;
    if (high) *high = 0;
    return (DWORD)position.QuadPart;
}

DWORD WINAPI GetFileSize(HANDLE file, LPDWORD high)
{
    const StorageHandle *handle = get_handle(file, FileHandle);
    if (!handle) {
        SetLastError(ERROR_INVALID_HANDLE);
        return INVALID_FILE_SIZE;
    }
    if (!handle->rights) {
        SetLastError(ERROR_ACCESS_DENIED);
        return INVALID_FILE_SIZE;
    }
    if (high) *high = 0;
    return page->file_bytes;
}

BOOL WINAPI SetEndOfFile(HANDLE file)
{
    const StorageHandle *handle = get_handle(file, FileHandle);
    if (!handle) return file_error(ERROR_INVALID_HANDLE);
    if (!(handle->rights & FileWrite)) return file_error(ERROR_ACCESS_DENIED);

    DWORD before = page->file_bytes;
    DWORD after = handle->cursor;
    if (after < before && file_is_mapped()) return file_error(ERROR_USER_MAPPED_FILE);
    if (after > before) memset(page->file + before, 0, after - before);
    page->file_bytes = after;
    return TRUE;
}

HANDLE WINAPI CreateFileMappingW(HANDLE file, LPSECURITY_ATTRIBUTES security, DWORD protect,
                                 DWORD high, DWORD low, LPCWSTR name)
{
    if (file == INVALID_HANDLE_VALUE) return mapping_error(ERROR_ACCESS_DENIED);
    const StorageHandle *handle = get_handle(file, FileHandle);
    if (!handle) return mapping_error(ERROR_INVALID_HANDLE);
    if (!(handle->rights & FileRead) || protect != PAGE_READONLY)
        return mapping_error(ERROR_ACCESS_DENIED);
    if (security || name) return mapping_error(ERROR_NOT_SUPPORTED);
    if (high || low > page->file_bytes) return mapping_error(ERROR_NOT_ENOUGH_MEMORY);
    if (!page->file_bytes) return mapping_error(ERROR_FILE_INVALID);

    StorageHandle *mapping = allocate_handle(MappingHandle, FileRead);
    if (!mapping) return mapping_error(ERROR_TOO_MANY_OPEN_FILES);
    mapping->extent = low ? low : page->file_bytes;
    SetLastError(ERROR_SUCCESS);
    return (HANDLE)mapping->token;
}

LPVOID WINAPI MapViewOfFile(HANDLE id, DWORD access, DWORD high, DWORD low, SIZE_T bytes)
{
    const StorageHandle *mapping = get_handle(id, MappingHandle);
    if (!mapping) return mapping_error(ERROR_INVALID_HANDLE);
    if (access != FILE_MAP_READ) return mapping_error(ERROR_ACCESS_DENIED);
    // A 64 KiB-aligned offset inside this projection can only be zero.
    if (low & 0xffff) return mapping_error(ERROR_MAPPED_ALIGNMENT);
    if (high || low || bytes > mapping->extent) return mapping_error(ERROR_INVALID_PARAMETER);
    if (!bytes) bytes = mapping->extent;

    for (unsigned i = 0; i < HandleCount; ++i) {
        StorageView *view = &views[i];
        if (view->bytes) continue;
        memcpy(view->data, page->file, bytes);
        view->bytes = bytes;
        return view->data;
    }
    return mapping_error(ERROR_NOT_ENOUGH_MEMORY);
}

BOOL WINAPI UnmapViewOfFile(LPCVOID address)
{
    for (unsigned i = 0; i < HandleCount; ++i) {
        StorageView *view = &views[i];
        if (address == view->data && view->bytes) {
            discard_view(view);
            return TRUE;
        }
    }
    return file_error(ERROR_INVALID_ADDRESS);
}

BOOL WINAPI CloseHandle(HANDLE id)
{
    StorageHandle *handle = get_handle(id, FileHandle);
    if (!handle) handle = get_handle(id, MappingHandle);
    if (!handle) return file_error(ERROR_INVALID_HANDLE);
    handle->token = 0;
    return TRUE;
}

BOOL WINAPI IsTextUnicode(const VOID *buffer, INT bytes, INT *tests)
{
    if (!buffer || bytes < (INT)sizeof(WCHAR)) {
        if (tests) *tests = 0;
        return FALSE;
    }
    return RtlIsTextUnicode(buffer, bytes, tests) != FALSE;
}

static LSTATUS hive_error(uint32_t status)
{
    switch (status) {
    case HIVE_SUCCESS: return ERROR_SUCCESS;
    case HIVE_INVALID_PARAMETER: return ERROR_INVALID_PARAMETER;
    case HIVE_NO_MEMORY:
    case HIVE_INSUFFICIENT_RESOURCES: return ERROR_NOT_ENOUGH_MEMORY;
    case HIVE_ACCESS_DENIED: return ERROR_ACCESS_DENIED;
    case HIVE_BUFFER_TOO_SMALL: return ERROR_MORE_DATA;
    case HIVE_OBJECT_NAME_NOT_FOUND: return ERROR_FILE_NOT_FOUND;
    case HIVE_REGISTRY_CORRUPT:
    case HIVE_NOT_REGISTRY_FILE: return ERROR_BADDB;
    case HIVE_REGISTRY_IO_FAILED: return ERROR_REGISTRY_IO_FAILED;
    default: return ERROR_GEN_FAILURE;
    }
}

static LSTATUS open_key(HKEY root, LPCWSTR name, REGSAM access, PHKEY result, BOOL create, LPDWORD disposition)
{
    if (root != HKEY_CURRENT_USER) return ERROR_INVALID_HANDLE;
    if (!(granted & KeyRights)) return ERROR_ACCESS_DENIED;
    if (!name || !matches_wide(name, key_name)) return ERROR_FILE_NOT_FOUND;

    DWORD rights = (access & KEY_QUERY_VALUE ? KeyQuery : 0) | (access & KEY_SET_VALUE ? KeySet : 0);
    if ((access & ~(KEY_READ | KEY_WRITE)) || (rights & ~granted)) return ERROR_ACCESS_DENIED;

    StorageHandle *handle = allocate_handle(KeyHandle, rights);
    if (!handle) return ERROR_TOO_MANY_OPEN_FILES;
    int created;
    uint32_t status = AppHiveOpen(key_name, create, &created, &handle->hive);
    if (status != HIVE_SUCCESS) {
        handle->token = 0;
        return hive_error(status);
    }
    if (disposition) *disposition = created ? REG_CREATED_NEW_KEY : REG_OPENED_EXISTING_KEY;
    *result = (HKEY)handle->token;
    return ERROR_SUCCESS;
}

LSTATUS WINAPI RegOpenKeyExW(HKEY root, LPCWSTR name, DWORD options, REGSAM access, PHKEY result)
{
    if (!result) return ERROR_INVALID_PARAMETER;
    *result = NULL;
    if (options) return ERROR_INVALID_PARAMETER;
    return open_key(root, name, access, result, FALSE, NULL);
}

LSTATUS WINAPI RegOpenKeyW(HKEY root, LPCWSTR name, PHKEY result)
{
    REGSAM access = (granted & KeyQuery ? KEY_QUERY_VALUE : 0) |
                    (granted & KeySet ? KEY_SET_VALUE : 0);
    return RegOpenKeyExW(root, name, 0, access, result);
}

LSTATUS WINAPI RegCreateKeyExW(HKEY root, LPCWSTR name, DWORD reserved, LPWSTR class_name,
                              DWORD options, REGSAM access, LPSECURITY_ATTRIBUTES security,
                              PHKEY result, LPDWORD disposition)
{
    if (!result) return ERROR_INVALID_PARAMETER;
    *result = NULL;
    if (reserved || class_name || options != REG_OPTION_NON_VOLATILE || security) return ERROR_INVALID_PARAMETER;
    return open_key(root, name, access, result, TRUE, disposition);
}

static size_t value_units(LPCWSTR name)
{
    size_t units = 0;
    if (name)
        while (units <= HIVE_MAX_NAME_UNITS && name[units]) ++units;
    return units;
}

LSTATUS WINAPI RegQueryValueExW(HKEY key, LPCWSTR name, LPDWORD reserved, LPDWORD type, LPBYTE data, LPDWORD size)
{
    const StorageHandle *handle = get_handle(key, KeyHandle);
    if (!handle) return ERROR_INVALID_HANDLE;
    if (!(handle->rights & KeyQuery)) return ERROR_ACCESS_DENIED;
    if (reserved || (data && !size)) return ERROR_INVALID_PARAMETER;

    uint32_t value_type;
    size_t bytes = data ? *size : 0;
    uint32_t status = HiveQueryValue(handle->hive, name, value_units(name), &value_type, data, &bytes);
    if (status == HIVE_SUCCESS || status == HIVE_BUFFER_TOO_SMALL) {
        if (type) *type = value_type;
        if (size) *size = (DWORD)bytes;
    }
    return hive_error(status);
}

LSTATUS WINAPI RegSetValueExW(HKEY key, LPCWSTR name, DWORD reserved, DWORD type, const BYTE *data, DWORD size)
{
    const StorageHandle *handle = get_handle(key, KeyHandle);
    if (!handle) return ERROR_INVALID_HANDLE;
    if (!(handle->rights & KeySet)) return ERROR_ACCESS_DENIED;
    if (reserved || (size && !data)) return ERROR_INVALID_PARAMETER;
    size_t units = value_units(name);
    if (units > HIVE_MAX_NAME_UNITS) return ERROR_INVALID_PARAMETER;
    if (size > HIVE_MAX_DATA_BYTES) return ERROR_NOT_ENOUGH_MEMORY;
    return hive_error(HiveSetValue(handle->hive, name, units, type, data, size));
}

LSTATUS WINAPI RegCloseKey(HKEY key)
{
    StorageHandle *handle = get_handle(key, KeyHandle);
    if (!handle) return ERROR_INVALID_HANDLE;
    handle->token = 0;
    return ERROR_SUCCESS;
}
