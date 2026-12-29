#define _ADVAPI32_ // Define these functions instead of importing them.
#define _OLE32_
#include "system.h"
#include <objbase.h>

struct System windows = {.modulePath = TRUSTED_SERVER};

enum { Keys = 16, Values = 32, FirstHandle = 0x1000 };
static struct Key { WCHAR path[128]; BOOL used, isVolatile; } keys[Keys];
static struct Value { int key; BOOL used; WCHAR name[32]; DWORD type, bytes; BYTE data[1024]; } values[Values];

static WCHAR lower(WCHAR c) { return c >= L'A' && c <= L'Z' ? c + 32 : c; }

BOOL text_is(const WCHAR *a, const WCHAR *b)
{
    for (; lower(*a) == lower(*b); ++a, ++b)
        if (!*a) return TRUE;
    return FALSE;
}

static void copy_text(WCHAR *to, const WCHAR *from) { while ((*to++ = *from++)); }

static int find_key(const WCHAR *path)
{
    for (int i = 0; i < Keys; ++i)
        if (keys[i].used && text_is(keys[i].path, path)) return i;
    return -1;
}

static int parent_of(const WCHAR *path)
{
    WCHAR parent[128];
    copy_text(parent, path);
    int cut = 0;
    for (int i = 0; parent[i]; ++i)
        if (parent[i] == L'\\') cut = i;
    parent[cut] = 0;
    return find_key(parent);
}

static int new_key(const WCHAR *path, BOOL isVolatile)
{
    int i = 0;
    while (keys[i].used) if (++i == Keys) return -1;
    keys[i].used = TRUE;
    keys[i].isVolatile = isVolatile;
    copy_text(keys[i].path, path);
    return i;
}

void registry_reset(BOOL isVolatile)
{
    for (int i = 0; i < Keys; ++i) keys[i].used = FALSE;
    for (int i = 0; i < Values; ++i) values[i].used = FALSE;
    static const WCHAR *const paths[] = {L"", L"SOFTWARE", L"SOFTWARE\\Classes", L"SOFTWARE\\Classes\\CLSID"};
    for (int i = 0; i < 4; ++i) new_key(paths[i], isVolatile);
    windows.failIn = windows.writes = windows.persistentWrites = 0;
}

int registry_keys(void)
{
    int count = 0;
    for (int i = 0; i < Keys; ++i) count += keys[i].used;
    return count;
}

BOOL registry_volatile(const WCHAR *path)
{
    const int key = find_key(path);
    return key >= 0 && keys[key].isVolatile;
}

static HKEY handle_of(int key) { ++windows.openKeys; return (HKEY)(ULONG_PTR)(FirstHandle + key); }
static int key_of(HKEY handle) { return (int)((ULONG_PTR)handle - FirstHandle); }
static BOOL faulty(void) { return windows.failIn > 0 && --windows.failIn == 0; }

LSTATUS WINAPI RegCloseKey(HKEY key) { return (void)key, --windows.openKeys, ERROR_SUCCESS; }

LSTATUS WINAPI RegOpenKeyExW(HKEY root, LPCWSTR path, DWORD options, REGSAM access, PHKEY out)
{
    (void)options, (void)access;
    const int key = root == HKEY_LOCAL_MACHINE ? find_key(path) : -1;
    if (key < 0) return ERROR_FILE_NOT_FOUND;
    *out = handle_of(key);
    return ERROR_SUCCESS;
}

LSTATUS WINAPI RegCreateKeyExW(HKEY root, LPCWSTR path, DWORD reserved, LPWSTR class, DWORD options, REGSAM access,
                               CONST LPSECURITY_ATTRIBUTES security, PHKEY out, LPDWORD disposition)
{
    (void)reserved, (void)class, (void)access, (void)security;
    if (root != HKEY_LOCAL_MACHINE) return ERROR_INVALID_HANDLE;
    ++windows.writes;
    if (!(options & REG_OPTION_VOLATILE)) ++windows.persistentWrites;
    if (faulty()) return ERROR_NO_SYSTEM_RESOURCES;
    int key = find_key(path);
    *disposition = key < 0 ? REG_CREATED_NEW_KEY : REG_OPENED_EXISTING_KEY;
    if (key < 0) {
        const int parent = parent_of(path);
        if (parent < 0) return ERROR_FILE_NOT_FOUND;
        if (keys[parent].isVolatile && !(options & REG_OPTION_VOLATILE)) return ERROR_CHILD_MUST_BE_VOLATILE;
        key = new_key(path, (options & REG_OPTION_VOLATILE) != 0);
    }
    *out = handle_of(key);
    return ERROR_SUCCESS;
}

LSTATUS WINAPI RegDeleteKeyW(HKEY root, LPCWSTR path)
{
    ++windows.writes;
    const int key = root == HKEY_LOCAL_MACHINE ? find_key(path) : -1;
    if (key < 0) return ERROR_FILE_NOT_FOUND;
    for (int i = 1; i < Keys; ++i)
        if (keys[i].used && parent_of(keys[i].path) == key) return ERROR_ACCESS_DENIED; // It has subkeys.
    keys[key].used = FALSE;
    for (int i = 0; i < Values; ++i)
        if (values[i].key == key) values[i].used = FALSE;
    return ERROR_SUCCESS;
}

static struct Value *find_value(int key, const WCHAR *name)
{
    for (int i = 0; i < Values; ++i)
        if (values[i].used && values[i].key == key && text_is(values[i].name, name ? name : L"")) return &values[i];
    return NULL;
}

LSTATUS WINAPI RegQueryValueExW(HKEY key, LPCWSTR name, LPDWORD reserved, LPDWORD type, LPBYTE data, LPDWORD bytes)
{
    (void)reserved;
    const struct Value *value = find_value(key_of(key), name);
    if (!value) return ERROR_FILE_NOT_FOUND;
    const DWORD room = *bytes;
    *bytes = value->bytes;
    if (type) *type = value->type;
    if (room < value->bytes) return ERROR_MORE_DATA;
    for (DWORD i = 0; i < value->bytes; ++i) data[i] = value->data[i];
    return ERROR_SUCCESS;
}

static void put_value(int key, const WCHAR *name, DWORD type, const BYTE *data, DWORD bytes)
{
    struct Value *value = find_value(key, name);
    for (int i = 0; !value; ++i) if (!values[i].used) value = &values[i];
    value->used = TRUE;
    value->key = key;
    copy_text(value->name, name ? name : L"");
    value->type = type;
    value->bytes = bytes;
    for (DWORD i = 0; i < bytes; ++i) value->data[i] = data[i];
}

LSTATUS WINAPI RegSetValueExW(HKEY key, LPCWSTR name, DWORD reserved, DWORD type, CONST BYTE *data, DWORD bytes)
{
    (void)reserved;
    ++windows.writes;
    if (!keys[key_of(key)].isVolatile) ++windows.persistentWrites;
    if (faulty()) return ERROR_NO_SYSTEM_RESOURCES;
    put_value(key_of(key), name, type, data, bytes);
    return ERROR_SUCCESS;
}

static const WCHAR trustedClass[] = L"SOFTWARE\\Classes\\CLSID\\{5A508685-A254-4FBA-9B82-9A24B00306AF}";
static const WCHAR trustedServer[] = L"SOFTWARE\\Classes\\CLSID\\{5A508685-A254-4FBA-9B82-9A24B00306AF}\\InprocServer32";

void registry_publish_trusted(void)
{
    new_key(trustedClass, TRUE);
    const int server = new_key(trustedServer, TRUE);
    put_value(server, NULL, REG_SZ, (const BYTE *)TRUSTED_SERVER, sizeof TRUSTED_SERVER);
    put_value(server, L"ThreadingModel", REG_SZ, (const BYTE *)L"Both", sizeof L"Both");
}

BOOL registry_is_trusted(void)
{
    int count = 0;
    for (int i = 0; i < Values; ++i) count += values[i].used;
    const int server = find_key(trustedServer);
    const struct Value *path = find_value(server, NULL), *model = find_value(server, L"ThreadingModel");
    return registry_keys() == 6 && registry_volatile(trustedClass) && registry_volatile(trustedServer) && count == 2 &&
           path && path->type == REG_SZ && text_is((const WCHAR *)path->data, TRUSTED_SERVER) &&
           model && model->type == REG_SZ && text_is((const WCHAR *)model->data, L"Both");
}

DWORD WINAPI GetModuleFileNameW(HMODULE module, LPWSTR out, DWORD size)
{
    if (module != (HMODULE)0x10000) return 0; // The tests' DllMain argument
    DWORD length = 0;
    while (length < size && windows.modulePath[length]) out[length] = windows.modulePath[length], ++length;
    if (length < size) out[length] = 0;
    return length;
}

// Like the real one, finds the server only through the registry. One server can be loaded: ours.
HRESULT WINAPI CoCreateInstance(REFCLSID clsid, LPUNKNOWN outer, DWORD context, REFIID iid, LPVOID *out)
{
    HRESULT WINAPI DllGetClassObject(REFCLSID, REFIID, void **);
    *out = NULL;
    WCHAR path[128];
    copy_text(path, L"SOFTWARE\\Classes\\CLSID\\{");
    int at = 24;
    const BYTE order[] = {3, 2, 1, 0, 0xff, 5, 4, 0xff, 7, 6, 0xff, 8, 9, 0xff, 10, 11, 12, 13, 14, 15};
    for (unsigned i = 0; i < sizeof order; ++i) {
        if (order[i] == 0xff) { path[at++] = L'-'; continue; }
        const BYTE byte = ((const BYTE *)clsid)[order[i]];
        path[at++] = L"0123456789abcdef"[byte >> 4];
        path[at++] = L"0123456789abcdef"[byte & 15];
    }
    copy_text(path + at, L"}\\InprocServer32");
    const int key = find_key(path);
    const struct Value *server = key < 0 ? NULL : find_value(key, NULL), *model = key < 0 ? NULL : find_value(key, L"ThreadingModel");
    if (!server || !(context & CLSCTX_INPROC_SERVER)) return REGDB_E_CLASSNOTREG;
    if (!text_is((const WCHAR *)server->data, windows.modulePath) || !model || !text_is((const WCHAR *)model->data, L"Both"))
        return CO_E_DLLNOTFOUND;
    IClassFactory *factory;
    HRESULT hr = DllGetClassObject(clsid, &IID_IClassFactory, (void **)&factory);
    if (FAILED(hr)) return hr;
    hr = factory->lpVtbl->CreateInstance(factory, outer, iid, out);
    factory->lpVtbl->Release(factory);
    return hr;
}
