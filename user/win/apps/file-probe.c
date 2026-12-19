#include <windows.h>

unsigned FileProbe(void)
{
    HANDLE file = CreateFileW(L"session.dat", GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ, NULL,
                              CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (file == INVALID_HANDLE_VALUE) return 1;
    const BYTE head[] = {0x65, 0x00, 0xfe};
    const BYTE tail[] = {0x28, 0xa4};
    const BYTE expected[] = {0x65, 0x00, 0xfe, 0, 0, 0, 0x28, 0xa4};
    DWORD count;
    if (!WriteFile(file, head, sizeof(head), &count, NULL) || count != sizeof(head)) return 2;
    LARGE_INTEGER offset, position;
    offset.QuadPart = 3;
    if (!SetFilePointerEx(file, offset, &position, FILE_CURRENT) || position.QuadPart != 6) return 3;
    if (!WriteFile(file, tail, sizeof(tail), &count, NULL) || count != sizeof(tail)) return 4;
    if (SetFilePointer(file, -1, NULL, FILE_BEGIN) != INVALID_SET_FILE_POINTER ||
        GetLastError() != ERROR_NEGATIVE_SEEK) return 5;
    if (!CloseHandle(file)) return 6;
    file = CreateFileA("SESSION.DAT", GENERIC_READ, FILE_SHARE_READ, NULL,
                       OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (file == INVALID_HANDLE_VALUE) return 7;
    BYTE actual[sizeof(expected) + 1];
    if (!ReadFile(file, actual, sizeof(actual), &count, NULL) || count != sizeof(expected)) return 8;
    for (unsigned i = 0; i < sizeof(expected); ++i) if (actual[i] != expected[i]) return 9;
    if (!ReadFile(file, actual, sizeof(actual), &count, NULL) || count) return 10;
    if (SetFilePointer(file, -(LONG)sizeof(tail), NULL, FILE_END) != sizeof(expected) - sizeof(tail)) return 11;
    if (!ReadFile(file, actual, sizeof(actual), &count, NULL) || count != sizeof(tail) ||
        actual[0] != tail[0] || actual[1] != tail[1]) return 12;
    return CloseHandle(file) ? 0 : 13;
}

#ifdef _WIN32
__declspec(noreturn) void WINAPI AppStart(void)
{
    ExitProcess(FileProbe());
}
#endif
