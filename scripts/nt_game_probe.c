/*
 * Standalone Win64 consumer for the isolated NT game media test (kernel32 only, no CRT).
 * Exit code 0 plus "PASS" in P:\Documents\media-proof.txt is success; otherwise the
 * exit code is one of the diagnostics below.
 *
 * Build:
 *   x86_64-w64-mingw32-gcc -std=c11 -O2 -Wall -Wextra -ffreestanding -fno-builtin \
 *     -fno-stack-protector -fno-tree-loop-distribute-patterns -nostdlib \
 *     -Wl,-e,probe -Wl,--subsystem,console \
 *     -o nt_game_probe.exe scripts/nt_game_probe.c -lkernel32
 */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

enum diagnostic {
    DIAG_STALE_PROOF = 10,

    DIAG_LEVEL_OPEN = 20,
    DIAG_LEVEL_SIZE,
    DIAG_LEVEL_READ,
    DIAG_LEVEL_BYTES,
    DIAG_LEVEL_EOF,
    DIAG_LEVEL_CLOSE,

    DIAG_FIND_FIRST = 30,
    DIAG_FIND_ENTRY,
    DIAG_FIND_END,
    DIAG_FIND_MISSING,
    DIAG_FIND_CLOSE,

    DIAG_HUGE_OPEN = 40,
    DIAG_HUGE_SIZE,
    DIAG_HUGE_SEEK,
    DIAG_HUGE_READ,
    DIAG_HUGE_BYTES,
    DIAG_HUGE_EOF,
    DIAG_HUGE_CLOSE,

    DIAG_MAP_WRITABLE_SECTION = 50,
    DIAG_MAP_CREATE,
    DIAG_MAP_VIEW,
    DIAG_MAP_BYTES_OPEN,
    DIAG_MAP_WRITABLE_VIEW,
    DIAG_MAP_PAST_END,
    DIAG_MAP_OVERSIZE,
    DIAG_MAP_UNALIGNED,
    DIAG_MAP_CLOSE,
    DIAG_MAP_BYTES_CLOSED,
    DIAG_MAP_UNMAP,

    DIAG_GAME_WRITE_OPEN = 70,
    DIAG_GAME_CREATE_FILE,
    DIAG_GAME_CREATE_DIRECTORY,
    DIAG_GAME_CREATE_FILE_STREAM,
    DIAG_GAME_CREATE_DIRECTORY_STREAM,

    DIAG_PRIVATE_DIRECTORY = 80,
    DIAG_PRIVATE_NESTED,
    DIAG_PRIVATE_CREATE,
    DIAG_PRIVATE_WRITE,
    DIAG_PRIVATE_FLUSH,
    DIAG_PRIVATE_SEEK,
    DIAG_PRIVATE_READ,
    DIAG_PRIVATE_BYTES,
    DIAG_PRIVATE_CLOSE,
    DIAG_PRIVATE_DELETE,
    DIAG_PRIVATE_STILL_PRESENT,

    DIAG_PROOF_CREATE = 100,
    DIAG_PROOF_WRITE,
    DIAG_PROOF_FLUSH,
    DIAG_PROOF_CLOSE
};

#define LEVEL_SIZE (256u * 12u)
#define TAIL_SIZE 11u
#define VIEW_SIZE 10u
#define HUGE_SIZE ((1LL << 32) + 10)
#define TAIL_OFFSET ((1LL << 32) - 1)

#define PROOF_PATH L"P:\\Documents\\media-proof.txt"
#define PRIVATE_DIR L"P:\\Documents\\media-probe"
#define PRIVATE_NESTED PRIVATE_DIR L"\\nested"
#define PRIVATE_CHILD PRIVATE_NESTED L"\\child.bin"

static const char tail_marker[] = "tail-marker";
static const char private_data[] = "private-child";
static const char proof_data[] = "PASS";

/* Static storage keeps the compiler from needing memset or a stack probe. */
static BYTE buffer[LEVEL_SIZE + 1];
static WIN32_FIND_DATAW found;

static void require(BOOL ok, enum diagnostic code)
{
    if (!ok)
        ExitProcess((UINT)code);
}

static BOOL same_bytes(const void *left, const void *right, DWORD count)
{
    const BYTE *a = left;
    const BYTE *b = right;
    DWORD i;

    for (i = 0; i < count; ++i)
        if (a[i] != b[i])
            return FALSE;
    return TRUE;
}

static BOOL same_name(const WCHAR *a, const WCHAR *b)
{
    while (*a && *a == *b) {
        ++a;
        ++b;
    }
    return *a == *b;
}

static HANDLE open_file(const WCHAR *path, DWORD access, DWORD disposition)
{
    return CreateFileW(path, access, FILE_SHARE_READ, NULL, disposition,
                       FILE_ATTRIBUTE_NORMAL, NULL);
}

/* At end of file a synchronous read succeeds with zero bytes. */
static void require_eof(HANDLE file, enum diagnostic code)
{
    DWORD got = 1;

    require(ReadFile(file, buffer, 1, &got, NULL) && got == 0, code);
}

static BOOL is_denial(DWORD error)
{
    return error == ERROR_ACCESS_DENIED || error == ERROR_WRITE_PROTECT;
}

static void require_open_denied(const WCHAR *path, DWORD disposition,
                                BOOL stream, enum diagnostic code)
{
    HANDLE file;
    DWORD error;

    SetLastError(ERROR_SUCCESS);
    file = open_file(path, GENERIC_WRITE, disposition);
    error = GetLastError();
    require(file == INVALID_HANDLE_VALUE, code);
    /* A filesystem without streams rejects the name itself. */
    require(is_denial(error) || (stream && error == ERROR_INVALID_NAME), code);
}

static void require_view_denied(HANDLE mapping, DWORD access, DWORD high,
                                DWORD low, SIZE_T bytes, DWORD expected,
                                enum diagnostic code)
{
    void *view;

    SetLastError(ERROR_SUCCESS);
    view = MapViewOfFile(mapping, access, high, low, bytes);
    require(view == NULL && GetLastError() == expected, code);
}

static void check_level(void)
{
    LARGE_INTEGER size;
    DWORD got = 0;
    DWORD i;
    /* Deliberately not the on-disk case. */
    HANDLE file = open_file(L"g:\\gAME\\lEVELS\\iSLAND\\lEVEL.PAK",
                            GENERIC_READ, OPEN_EXISTING);

    require(file != INVALID_HANDLE_VALUE, DIAG_LEVEL_OPEN);
    require(GetFileSizeEx(file, &size) && size.QuadPart == LEVEL_SIZE,
            DIAG_LEVEL_SIZE);
    require(ReadFile(file, buffer, sizeof(buffer), &got, NULL) &&
                got == LEVEL_SIZE,
            DIAG_LEVEL_READ);
    for (i = 0; i < LEVEL_SIZE; ++i)
        require(buffer[i] == (BYTE)i, DIAG_LEVEL_BYTES);
    require_eof(file, DIAG_LEVEL_EOF);
    require(CloseHandle(file), DIAG_LEVEL_CLOSE);
}

static void check_find(void)
{
    BOOL seen = FALSE;
    HANDLE find = FindFirstFileW(L"G:\\Game\\Levels\\Island\\*.pak", &found);

    require(find != INVALID_HANDLE_VALUE, DIAG_FIND_FIRST);
    do {
        if (same_name(found.cFileName, L"Level.pak")) {
            require(!seen && found.nFileSizeHigh == 0 &&
                        found.nFileSizeLow == LEVEL_SIZE &&
                        !(found.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY),
                    DIAG_FIND_ENTRY);
            seen = TRUE;
        }
    } while (FindNextFileW(find, &found));
    require(GetLastError() == ERROR_NO_MORE_FILES, DIAG_FIND_END);
    require(seen, DIAG_FIND_MISSING);
    require(FindClose(find), DIAG_FIND_CLOSE);
}

static void check_huge(void)
{
    LARGE_INTEGER size;
    LARGE_INTEGER offset;
    LARGE_INTEGER position;
    SYSTEM_INFO system;
    DWORD got = 0;
    HANDLE mapping;
    const void *view;
    HANDLE file = open_file(L"G:\\Game\\Huge.pak", GENERIC_READ, OPEN_EXISTING);

    require(file != INVALID_HANDLE_VALUE, DIAG_HUGE_OPEN);
    require(GetFileSizeEx(file, &size) && size.QuadPart == HUGE_SIZE,
            DIAG_HUGE_SIZE);

    /* The marker straddles the 4 GiB boundary. */
    offset.QuadPart = TAIL_OFFSET;
    require(SetFilePointerEx(file, offset, &position, FILE_BEGIN) &&
                position.QuadPart == TAIL_OFFSET,
            DIAG_HUGE_SEEK);
    require(ReadFile(file, buffer, TAIL_SIZE + 1, &got, NULL) &&
                got == TAIL_SIZE,
            DIAG_HUGE_READ);
    require(same_bytes(buffer, tail_marker, TAIL_SIZE), DIAG_HUGE_BYTES);
    require_eof(file, DIAG_HUGE_EOF);

    SetLastError(ERROR_SUCCESS);
    mapping = CreateFileMappingW(file, NULL, PAGE_READWRITE, 0, 0, NULL);
    require(mapping == NULL && is_denial(GetLastError()),
            DIAG_MAP_WRITABLE_SECTION);

    mapping = CreateFileMappingW(file, NULL, PAGE_READONLY, 0, 0, NULL);
    require(mapping != NULL, DIAG_MAP_CREATE);
    /* The section must keep the file alive on its own from here. */
    require(CloseHandle(file), DIAG_HUGE_CLOSE);

    view = MapViewOfFile(mapping, FILE_MAP_READ, 1, 0, VIEW_SIZE);
    require(view != NULL, DIAG_MAP_VIEW);
    require(same_bytes(view, tail_marker + 1, VIEW_SIZE), DIAG_MAP_BYTES_OPEN);

    /* Windows reports STATUS_INVALID_VIEW_SIZE as ERROR_ACCESS_DENIED. */
    GetSystemInfo(&system);
    require_view_denied(mapping, FILE_MAP_WRITE, 1, 0, VIEW_SIZE,
                        ERROR_ACCESS_DENIED, DIAG_MAP_WRITABLE_VIEW);
    require_view_denied(mapping, FILE_MAP_READ, 2, 0, VIEW_SIZE,
                        ERROR_ACCESS_DENIED, DIAG_MAP_PAST_END);
    require_view_denied(mapping, FILE_MAP_READ, 1, 0,
                        (SIZE_T)system.dwAllocationGranularity * 2,
                        ERROR_ACCESS_DENIED, DIAG_MAP_OVERSIZE);
    require_view_denied(mapping, FILE_MAP_READ, 1, 1, 1,
                        ERROR_MAPPED_ALIGNMENT, DIAG_MAP_UNALIGNED);

    /* The view must outlive the section handle. */
    require(CloseHandle(mapping), DIAG_MAP_CLOSE);
    require(same_bytes(view, tail_marker + 1, VIEW_SIZE),
            DIAG_MAP_BYTES_CLOSED);
    require(UnmapViewOfFile(view), DIAG_MAP_UNMAP);
}

static void check_game_read_only(void)
{
    BOOL created;

    require_open_denied(L"G:\\Game\\Levels\\Island\\Level.pak", OPEN_EXISTING,
                        FALSE, DIAG_GAME_WRITE_OPEN);
    require_open_denied(L"G:\\Game\\probe-new.txt", CREATE_NEW, FALSE,
                        DIAG_GAME_CREATE_FILE);

    SetLastError(ERROR_SUCCESS);
    created = CreateDirectoryW(L"G:\\Game\\probe-new-dir", NULL);
    require(!created && is_denial(GetLastError()), DIAG_GAME_CREATE_DIRECTORY);

    require_open_denied(L"G:\\Game\\Levels\\Island\\Level.pak:probe",
                        CREATE_NEW, TRUE, DIAG_GAME_CREATE_FILE_STREAM);
    require_open_denied(L"G:\\Game\\Levels:probe", CREATE_NEW, TRUE,
                        DIAG_GAME_CREATE_DIRECTORY_STREAM);
}

/* Directories left by an earlier run are fine. */
static void make_directory(const WCHAR *path, enum diagnostic code)
{
    require(CreateDirectoryW(path, NULL) ||
                GetLastError() == ERROR_ALREADY_EXISTS,
            code);
}

static void check_private(void)
{
    const DWORD length = sizeof(private_data) - 1;
    LARGE_INTEGER start;
    DWORD done = 0;
    HANDLE file;

    make_directory(PRIVATE_DIR, DIAG_PRIVATE_DIRECTORY);
    make_directory(PRIVATE_NESTED, DIAG_PRIVATE_NESTED);

    file = open_file(PRIVATE_CHILD, GENERIC_READ | GENERIC_WRITE,
                     CREATE_ALWAYS);
    require(file != INVALID_HANDLE_VALUE, DIAG_PRIVATE_CREATE);
    require(WriteFile(file, private_data, length, &done, NULL) &&
                done == length,
            DIAG_PRIVATE_WRITE);
    require(FlushFileBuffers(file), DIAG_PRIVATE_FLUSH);

    start.QuadPart = 0;
    require(SetFilePointerEx(file, start, NULL, FILE_BEGIN), DIAG_PRIVATE_SEEK);
    done = 0;
    require(ReadFile(file, buffer, sizeof(buffer), &done, NULL) &&
                done == length,
            DIAG_PRIVATE_READ);
    require(same_bytes(buffer, private_data, length), DIAG_PRIVATE_BYTES);
    require(CloseHandle(file), DIAG_PRIVATE_CLOSE);

    require(DeleteFileW(PRIVATE_CHILD), DIAG_PRIVATE_DELETE);
    SetLastError(ERROR_SUCCESS);
    require(GetFileAttributesW(PRIVATE_CHILD) == INVALID_FILE_ATTRIBUTES &&
                GetLastError() == ERROR_FILE_NOT_FOUND,
            DIAG_PRIVATE_STILL_PRESENT);
}

static void write_proof(void)
{
    const DWORD length = sizeof(proof_data) - 1;
    DWORD done = 0;
    HANDLE file = open_file(PROOF_PATH, GENERIC_WRITE, CREATE_ALWAYS);

    require(file != INVALID_HANDLE_VALUE, DIAG_PROOF_CREATE);
    require(WriteFile(file, proof_data, length, &done, NULL) && done == length,
            DIAG_PROOF_WRITE);
    require(FlushFileBuffers(file), DIAG_PROOF_FLUSH);
    require(CloseHandle(file), DIAG_PROOF_CLOSE);
}

void WINAPI probe(void)
{
    /* A failed run must not leave an earlier PASS behind. */
    require(DeleteFileW(PROOF_PATH) || GetLastError() == ERROR_FILE_NOT_FOUND,
            DIAG_STALE_PROOF);

    check_level();
    check_find();
    check_huge();
    check_game_read_only();
    check_private();
    write_proof();
    ExitProcess(0);
}
