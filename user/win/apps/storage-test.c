// Entry for a focused Win64 link of the real desktop storage and CMLIB units.
#define WINADVAPI
#define WINBASEAPI
#include <windows.h>
#include <string.h>
#include "app-hive.h"

extern void AppStorageInit(void *base, unsigned bytes);

#define CHECK(ok) do { if (!(ok)) return __LINE__; } while (0)

static const WCHAR key_path[] = L"Software\\Microsoft\\WinMine";
static const WCHAR *const dword_names[] = {
    L"Xpos", L"Ypos", L"Difficulty", L"Height", L"Width", L"Mines", L"Mark", L"Sound",
    L"Time1", L"Time2", L"Time3",
};
static const WCHAR *const string_names[] = { L"Name1", L"Name2", L"Name3" };
static const WCHAR names[][32] = { L"J\u00f6rg", L"\u674e", L"ABCDEFGHIJKLMNOPQRSTUVWXYZabcde" };

_Alignas(AppHivePageBytes) static BYTE first[AppHiveBytes + AppHivePageBytes];
_Alignas(AppHivePageBytes) static BYTE second[AppHiveBytes];
_Alignas(AppHivePageBytes) static BYTE reopened[AppHiveBytes];
_Alignas(AppHivePageBytes) static BYTE file_page[AppHivePageBytes];

static LSTATUS create_key(REGSAM access, PHKEY key, DWORD *disposition)
{
    return RegCreateKeyExW(HKEY_CURRENT_USER, key_path, 0, NULL, REG_OPTION_NON_VOLATILE,
                           access, NULL, key, disposition);
}

static DWORD string_bytes(LPCWSTR string)
{
    DWORD units = 0;
    while (string[units]) ++units;
    return (units + 1) * sizeof(WCHAR);
}

static int equal_bytes(const BYTE *left, const BYTE *right, DWORD size)
{
    for (DWORD i = 0; i < size; ++i)
        if (left[i] != right[i]) return 0;
    return 1;
}

static int expect_value(HKEY key, LPCWSTR name, DWORD expected_type, const void *expected, DWORD bytes)
{
    DWORD type, size;
    BYTE data[HIVE_MAX_DATA_BYTES];
    CHECK(RegQueryValueExW(key, name, NULL, &type, NULL, &size) == ERROR_SUCCESS);
    CHECK(type == expected_type && size == bytes);
    if (bytes) {
        memset(data, 0xe1, sizeof(data));
        size = bytes - 1;
        CHECK(RegQueryValueExW(key, name, NULL, &type, data, &size) == ERROR_MORE_DATA);
        CHECK(type == expected_type && size == bytes);
        for (DWORD i = 0; i < sizeof(data); ++i) CHECK(data[i] == 0xe1);
    }
    size = sizeof(data);
    CHECK(RegQueryValueExW(key, name, NULL, &type, data, &size) == ERROR_SUCCESS);
    CHECK(type == expected_type && size == bytes && equal_bytes(data, expected, bytes));
    return 0;
}

static int file_grant(void)
{
    // Seed the preexisting file-only page format, not bytes created by the code under test.
    const DWORD data_start = 3280;
    HiveWriteU32(file_page, 3);
    HiveWriteU32(file_page + 4, 1);
    HiveWriteU32(file_page + 8, 3);
    memcpy(file_page + data_start, "abc", 3);
    AppStorageInit(file_page, sizeof(file_page));
    HKEY key;
    CHECK(RegOpenKeyExW(HKEY_CURRENT_USER, key_path, 0, KEY_QUERY_VALUE, &key) == ERROR_ACCESS_DENIED);
    HANDLE file = CreateFileW(L"session.dat", GENERIC_READ | GENERIC_WRITE, 0, NULL,
                              OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    CHECK(file != INVALID_HANDLE_VALUE);
    DWORD transferred;
    BYTE data[3];
    CHECK(ReadFile(file, data, sizeof(data), &transferred, NULL) && transferred == sizeof(data));
    CHECK(equal_bytes(data, (const BYTE *)"abc", sizeof(data)));
    CHECK(WriteFile(file, "d", 1, &transferred, NULL) && transferred == 1);
    CHECK(CloseHandle(file));
    CHECK(HiveReadU32(file_page + 8) == 4 && equal_bytes(file_page + data_start, (const BYTE *)"abcd", 4));
    return 0;
}

int StorageTest(void)
{
    int result = file_grant();
    if (result) return result;

    HiveWriteU32(first, 12);
    HiveWriteU32(second, 12);
    memset(first + AppHiveBytes, 0x79, AppHivePageBytes);
    HKEY key, stale;
    DWORD disposition;
    AppStorageInit(first, AppHiveBytes - 1);
    CHECK(create_key(KEY_WRITE, &key, NULL) == ERROR_ACCESS_DENIED && !key);
    HiveWriteU32(first + sizeof(DWORD), 12);
    AppStorageInit(first + sizeof(DWORD), AppHiveBytes);
    CHECK(create_key(KEY_WRITE, &key, NULL) == ERROR_ACCESS_DENIED && !key);
    HiveWriteU32(first + sizeof(DWORD), 0);

    AppStorageInit(first, sizeof(first));
    CHECK(RegOpenKeyExW(HKEY_CURRENT_USER, key_path, 0, KEY_QUERY_VALUE, &key) == ERROR_FILE_NOT_FOUND && !key);
    CHECK(create_key(KEY_READ | KEY_WRITE, &key, &disposition) == ERROR_SUCCESS);
    CHECK(disposition == REG_CREATED_NEW_KEY);
    for (DWORD i = 0; i < ARRAYSIZE(dword_names); ++i) {
        DWORD value = 0x11223300 + i;
        CHECK(RegSetValueExW(key, dword_names[i], 0, REG_DWORD, (const BYTE *)&value,
                             sizeof(value)) == ERROR_SUCCESS);
    }
    for (DWORD i = 0; i < ARRAYSIZE(string_names); ++i)
        CHECK(RegSetValueExW(key, string_names[i], 0, REG_SZ, (const BYTE *)names[i],
                             string_bytes(names[i])) == ERROR_SUCCESS);

    BYTE blob[HIVE_MAX_DATA_BYTES + 1];
    for (DWORD i = 0; i < sizeof(blob); ++i) blob[i] = (BYTE)(i ^ 0x36);
    static const WCHAR max_name[] = L"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdef";
    static const WCHAR long_name[] = L"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefg";
    CHECK(RegSetValueExW(key, long_name, 0, REG_BINARY, blob, 1) == ERROR_INVALID_PARAMETER);
    CHECK(RegSetValueExW(key, max_name, 0, REG_BINARY, blob, HIVE_MAX_DATA_BYTES) == ERROR_SUCCESS);
    CHECK(RegSetValueExW(key, max_name, 0, REG_BINARY, blob, sizeof(blob)) == ERROR_NOT_ENOUGH_MEMORY);
    CHECK(RegSetValueExW(key, NULL, 0, REG_BINARY, NULL, 0) == ERROR_SUCCESS);
    CHECK(RegSetValueExW(key, L"overflow", 0, REG_BINARY, blob, 1) == ERROR_NOT_ENOUGH_MEMORY);
    CHECK(RegQueryValueExW(key, L"overflow", NULL, NULL, NULL, NULL) == ERROR_FILE_NOT_FOUND);
    CHECK(RegCloseKey(key) == ERROR_SUCCESS && RegCloseKey(key) == ERROR_INVALID_HANDLE);
    CHECK(RegOpenKeyExW(HKEY_CURRENT_USER, key_path, 0, KEY_QUERY_VALUE, &stale) == ERROR_SUCCESS);
    CHECK(RegQueryValueExW(key, L"Xpos", NULL, NULL, NULL, NULL) == ERROR_INVALID_HANDLE);
    CHECK(RegSetValueExW(stale, L"Xpos", 0, REG_BINARY, blob, 1) == ERROR_ACCESS_DENIED);

    AppStorageInit(second, sizeof(second));
    CHECK(RegQueryValueExW(stale, L"Xpos", NULL, NULL, NULL, NULL) == ERROR_INVALID_HANDLE);
    CHECK(RegOpenKeyExW(HKEY_CURRENT_USER, key_path, 0, KEY_QUERY_VALUE, &key) == ERROR_FILE_NOT_FOUND);
    CHECK(create_key(KEY_WRITE, &key, NULL) == ERROR_SUCCESS);
    CHECK(RegSetValueExW(key, L"Xpos", 0, REG_BINARY, blob, 1) == ERROR_SUCCESS);
    CHECK(RegQueryValueExW(key, L"Xpos", NULL, NULL, NULL, NULL) == ERROR_ACCESS_DENIED);

    CHECK(equal_bytes(first + AppHivePageBytes, (const BYTE *)"regf", 4));
    CHECK(equal_bytes(first + 2 * AppHivePageBytes, (const BYTE *)"hbin", 4));
    for (DWORD i = AppHiveBytes; i < sizeof(first); ++i) CHECK(first[i] == 0x79);
    // Move only the stored image and control page; old working pages are not part of the hive.
    memcpy(reopened, first, AppHivePageBytes + HIVE_IMAGE_BYTES);
    memset(reopened + AppHivePageBytes + HIVE_IMAGE_BYTES, 0xa5,
           AppHiveBytes - AppHivePageBytes - HIVE_IMAGE_BYTES);
    HiveWriteU32(reopened, 4);
    AppStorageInit(reopened, sizeof(reopened));
    CHECK(RegOpenKeyExW(HKEY_CURRENT_USER, key_path, 0, KEY_WRITE, &key) == ERROR_ACCESS_DENIED);
    CHECK(create_key(KEY_QUERY_VALUE, &key, &disposition) == ERROR_SUCCESS);
    CHECK(disposition == REG_OPENED_EXISTING_KEY);
    for (DWORD i = 0; i < ARRAYSIZE(dword_names); ++i) {
        DWORD expected = 0x11223300 + i;
        result = expect_value(key, i ? dword_names[i] : L"xPOS", REG_DWORD, &expected, sizeof(expected));
        if (result) return result;
    }
    for (DWORD i = 0; i < ARRAYSIZE(string_names); ++i) {
        result = expect_value(key, string_names[i], REG_SZ, names[i], string_bytes(names[i]));
        if (result) return result;
    }
    result = expect_value(key, max_name, REG_BINARY, blob, HIVE_MAX_DATA_BYTES);
    if (!result) result = expect_value(key, L"", REG_BINARY, NULL, 0);
    if (result) return result;

    AppStorageInit(second, sizeof(second));
    CHECK(RegOpenKeyExW(HKEY_CURRENT_USER, key_path, 0, KEY_QUERY_VALUE, &key) == ERROR_SUCCESS);
    result = expect_value(key, L"Xpos", REG_BINARY, blob, 1);
    if (result) return result;
    CHECK(RegQueryValueExW(key, L"Name1", NULL, NULL, NULL, NULL) == ERROR_FILE_NOT_FOUND);

    HiveWriteU32(reopened, 12);
    reopened[AppHivePageBytes] ^= 1;
    AppStorageInit(reopened, sizeof(reopened));
    CHECK(create_key(KEY_WRITE, &key, NULL) == ERROR_BADDB && !key);
    return 0;
}
