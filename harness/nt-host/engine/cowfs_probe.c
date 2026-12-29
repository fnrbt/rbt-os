/* cowproof.exe: an ordinary external Win64 program that exercises the CowFs
 * volume mounted at W: through stock KERNEL32 and NTDLL. One mode is required:
 *
 *   seed        create the durable files, exercise them, leave the final state
 *   verify      after a cold boot, check that state without changing anything
 *   disposable  the same exercise with other names and bytes, in a disposable
 *               clone. Verify fails if any of these names reaches the volume.
 *
 * Every mode first requires W: to be CowFs and the names it will create to be
 * absent. Files are only made with exclusive creates. A failed run leaves its
 * files behind for inspection, so seed needs a fresh volume afterwards.
 *
 * Seed also exits with a delete-on-close file still open. Every mode requires
 * that file to be absent at the start, so verify catches a launch whose
 * retirement did not clean up its open files.
 *
 * Success prints "[COWFS] <mode> PASS" and exits with 0. Any failure prints one
 * "[COWFS] FAIL" line and exits with 1. */
#define WIN32_NO_STATUS
#include <windows.h>
#undef WIN32_NO_STATUS
#include <winternl.h>
#include <ntstatus.h>

/* IO_STATUS_BLOCK.Information after a create. */
#ifndef FILE_OPENED
#define FILE_OPENED 1
#define FILE_CREATED 2
#endif

__declspec(dllimport) ULONG __cdecl DbgPrint(const char *format, ...);
__declspec(dllimport) SIZE_T NTAPI RtlCompareMemory(const void *left, const void *right, SIZE_T length);
__declspec(dllimport) NTSTATUS NTAPI NtReadFile(HANDLE file, HANDLE event, PIO_APC_ROUTINE apc, PVOID context,
                                                PIO_STATUS_BLOCK io, PVOID buffer, ULONG length,
                                                PLARGE_INTEGER offset, PULONG key);
__declspec(dllimport) NTSTATUS NTAPI NtWriteFile(HANDLE file, HANDLE event, PIO_APC_ROUTINE apc, PVOID context,
                                                 PIO_STATUS_BLOCK io, const void *buffer, ULONG length,
                                                 PLARGE_INTEGER offset, PULONG key);
__declspec(dllimport) NTSTATUS NTAPI NtQueryEaFile(HANDLE file, PIO_STATUS_BLOCK io, PVOID buffer, ULONG length,
                                                   BOOLEAN single, PVOID list, ULONG list_length, PULONG index,
                                                   BOOLEAN restart);
__declspec(dllimport) NTSTATUS NTAPI NtSetEaFile(HANDLE file, PIO_STATUS_BLOCK io, PVOID buffer, ULONG length);

C_ASSERT(sizeof(FILE_BASIC_INFORMATION) == 40);
C_ASSERT(sizeof(FILE_STANDARD_INFORMATION) == 24);
C_ASSERT(sizeof(FILE_INTERNAL_INFORMATION) == 8);
C_ASSERT(sizeof(FILE_DISPOSITION_INFORMATION) == 1);
C_ASSERT(FIELD_OFFSET(FILE_NAME_INFORMATION, FileName) == 4);
C_ASSERT(FIELD_OFFSET(FILE_FS_ATTRIBUTE_INFORMATION, FileSystemName) == 12);
C_ASSERT(FIELD_OFFSET(FILE_RENAME_INFORMATION, FileName) == 20);
C_ASSERT(FIELD_OFFSET(FILE_LINK_INFORMATION, FileName) == 20);

#define VOLUME L"\\??\\W:\\"
#define CROSS_NAME L"\\??\\C:\\CowProof-Cross.bin"
#define TRANSIENT_NAME VOLUME L"CowSeed-Transient.bin"
#define DOS_PATH(path) ((path) + 4)    /* "W:\name" */
#define VOLUME_PATH(path) ((path) + 6) /* "\name" */
#define PROOF_STREAM L":CowProof"
#define IDENTITY_STREAM L":CowIdentity"

#define SHARE_ALL (FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
#define ATTRIBUTES (FILE_ATTRIBUTE_HIDDEN | FILE_ATTRIBUTE_ARCHIVE)
#define BODY_SIZE 9001 /* Several CowFs extents, the last one partial. */
#define STREAM_SIZE 4099
#define GUARD_SIZE 16
#define GUARD 0xa5
#define NAME_MAX 64

/* MAIN and FINAL survive the exercise as two links to one file. */
enum { MAIN, LINK, SPARE, MOVED, FINAL, NAME_COUNT };

typedef struct {
    const WCHAR *Mode;
    const char *Label;
    const WCHAR *Names[NAME_COUNT];
    LONG64 Created;
    UCHAR Salt;
} PROBE;

#define NAMES(prefix) \
    {VOLUME prefix L"-Main.bin", VOLUME prefix L"-Link.bin", VOLUME prefix L"-Spare.bin", \
     VOLUME prefix L"-Moved.bin", VOLUME prefix L"-Final.bin"}

static const PROBE seed = {L"seed", "seed", NAMES(L"CowSeed"), 0x01d4c0de12345678, 0x31};
static const PROBE disposable = {L"disposable", "disposable", NAMES(L"CowTemp"), 0x01d5beef87654321, 0xc6};

typedef struct {
    UCHAR Magic[8];
    LONG64 Id, Inverse;
} IDENTITY;

/* One whole FILE_FULL_EA_INFORMATION list. EA_SIZE is not a multiple of 4, so
 * padding after this last record would show in the returned length. */
#define EA_NAME "COWPROOF"
#define EA_VALUE_SIZE 37
typedef struct {
    ULONG NextEntryOffset;
    UCHAR Flags;
    UCHAR EaNameLength; /* Without the terminator. */
    USHORT EaValueLength;
    CHAR EaName[sizeof(EA_NAME)];
    UCHAR EaValue[EA_VALUE_SIZE];
} EA_RECORD;
#define EA_SIZE (FIELD_OFFSET(EA_RECORD, EaValue) + EA_VALUE_SIZE)

C_ASSERT(FIELD_OFFSET(EA_RECORD, Flags) == FIELD_OFFSET(FILE_FULL_EA_INFORMATION, Flags));
C_ASSERT(FIELD_OFFSET(EA_RECORD, EaNameLength) == FIELD_OFFSET(FILE_FULL_EA_INFORMATION, EaNameLength));
C_ASSERT(FIELD_OFFSET(EA_RECORD, EaValueLength) == FIELD_OFFSET(FILE_FULL_EA_INFORMATION, EaValueLength));
C_ASSERT(FIELD_OFFSET(EA_RECORD, EaName) == FIELD_OFFSET(FILE_FULL_EA_INFORMATION, EaName));
C_ASSERT(EA_SIZE == 8 + sizeof(EA_NAME) + EA_VALUE_SIZE && EA_SIZE % sizeof(ULONG) != 0);

static const char *stage = "arguments";
static WCHAR subject[NAME_MAX] = L"-"; /* The path opened last. */
static UCHAR body[BODY_SIZE], stream[STREAM_SIZE], other[BODY_SIZE];
static UCHAR scratch[BODY_SIZE + GUARD_SIZE];

static __attribute__((noreturn, noinline)) void fail(ULONG line, const char *what, ULONG64 actual, ULONG64 expected)
{
    DbgPrint("[COWFS] FAIL step=%s line=%lu path=%ls actual=0x%I64x expected=0x%I64x %s\n",
             stage, line, subject, actual, expected, what);
    ExitProcess(1);
}

static void check(ULONG line, const char *what, ULONG64 actual, ULONG64 expected)
{
    if (actual != expected) fail(line, what, actual, expected);
}

#define CHECK(actual, expected) check(__LINE__, #actual, (ULONG64)(actual), (ULONG64)(expected))
#define CHECK_STATUS(actual, expected) check(__LINE__, #actual, (ULONG)(actual), (ULONG)(expected))
/* A mismatch reports how many leading bytes were right. */
#define CHECK_BYTES(actual, expected, size) \
    check(__LINE__, "matching bytes of " #actual, RtlCompareMemory(actual, expected, size), size)
/* A mismatch reports the last error, against an expected 0. */
#define CHECK_WIN32(success) \
    do { \
        if (!(success)) fail(__LINE__, #success, GetLastError(), 0); \
    } while (0)
#define CHECK_IO(call, io, information) \
    do { \
        CHECK_STATUS(call, STATUS_SUCCESS); \
        CHECK_STATUS((io).Status, STATUS_SUCCESS); \
        CHECK((io).Information, information); \
    } while (0)
#define FRESH_IO {.Status = (NTSTATUS)0xdeadbeef, .Information = ~(ULONG_PTR)0}

static void enter(const char *name)
{
    stage = name;
    DbgPrint("[COWFS] stage %s\n", name);
}

static ULONG length_of(const WCHAR *text)
{
    ULONG length = 0;
    while (text[length]) ++length;
    return length;
}

static void set_bytes(void *buffer, UCHAR value, ULONG size)
{
    for (ULONG i = 0; i < size; ++i) ((UCHAR *)buffer)[i] = value;
}

/* Binary data with a NUL in every group of seven bytes. */
static void fill(UCHAR *buffer, ULONG size, UCHAR salt)
{
    for (ULONG i = 0; i < size; ++i) buffer[i] = i % 7 == 3 ? 0 : (UCHAR)(i * 197 ^ (i >> 8) * 31 ^ salt);
}

/* Set subject to path followed by suffix. */
static void name_subject(const WCHAR *path, const WCHAR *suffix)
{
    ULONG used = length_of(path), extra = length_of(suffix);
    if (used + extra >= NAME_MAX) fail(__LINE__, "path length", used + extra, NAME_MAX - 1);
    for (ULONG i = 0; i < used; ++i) subject[i] = path[i];
    for (ULONG i = 0; i <= extra; ++i) subject[used + i] = suffix[i];
}

static NTSTATUS create(HANDLE *file, IO_STATUS_BLOCK *io, const WCHAR *path, const WCHAR *suffix,
                       ACCESS_MASK access, ULONG share, ULONG disposition, ULONG type)
{
    UNICODE_STRING name;
    OBJECT_ATTRIBUTES attributes;
    name_subject(path, suffix);
    name.Buffer = subject;
    name.Length = name.MaximumLength = (USHORT)(length_of(subject) * sizeof(WCHAR));
    InitializeObjectAttributes(&attributes, &name, OBJ_CASE_INSENSITIVE, NULL, NULL);
    return NtCreateFile(file, access | SYNCHRONIZE, &attributes, io, NULL, FILE_ATTRIBUTE_NORMAL, share,
                        disposition, FILE_SYNCHRONOUS_IO_NONALERT | type, NULL, 0);
}

static HANDLE open_shared(const WCHAR *path, const WCHAR *suffix, ACCESS_MASK access, ULONG share, ULONG disposition)
{
    IO_STATUS_BLOCK io = FRESH_IO;
    HANDLE file = NULL;
    CHECK_IO(create(&file, &io, path, suffix, access, share, disposition, FILE_NON_DIRECTORY_FILE), io,
             disposition == FILE_CREATE ? FILE_CREATED : FILE_OPENED);
    return file;
}

static HANDLE open(const WCHAR *path, const WCHAR *suffix, ACCESS_MASK access)
{
    return open_shared(path, suffix, access, SHARE_ALL, FILE_OPEN);
}

static void refuse_open(const WCHAR *path, ACCESS_MASK access, ULONG disposition, NTSTATUS expected)
{
    IO_STATUS_BLOCK io = FRESH_IO;
    HANDLE file = NULL;
    CHECK_STATUS(create(&file, &io, path, L"", access, SHARE_ALL, disposition, FILE_NON_DIRECTORY_FILE), expected);
}

static void require_absent(const WCHAR *path)
{
    refuse_open(path, FILE_READ_ATTRIBUTES, FILE_OPEN, STATUS_OBJECT_NAME_NOT_FOUND);
}

static void require_all_absent(const PROBE *probe)
{
    for (ULONG i = 0; i < NAME_COUNT; ++i) require_absent(probe->Names[i]);
}

static void close(HANDLE file) { CHECK_STATUS(NtClose(file), STATUS_SUCCESS); }

/* The file holds exactly these bytes, then ends. */
static void check_read(HANDLE file, const void *expected, ULONG size)
{
    IO_STATUS_BLOCK io = FRESH_IO;
    LARGE_INTEGER offset = {.QuadPart = 0};
    set_bytes(scratch, GUARD, sizeof(scratch));
    CHECK_IO(NtReadFile(file, NULL, NULL, NULL, &io, scratch, size + GUARD_SIZE, &offset, NULL), io, size);
    CHECK_BYTES(scratch, expected, size);
    for (ULONG i = 0; i < GUARD_SIZE; ++i) CHECK(scratch[size + i], GUARD);
    offset.QuadPart = size;
    CHECK_STATUS(NtReadFile(file, NULL, NULL, NULL, &io, scratch, 1, &offset, NULL), STATUS_END_OF_FILE);
}

static void write(HANDLE file, const void *data, ULONG size)
{
    IO_STATUS_BLOCK io = FRESH_IO;
    LARGE_INTEGER offset = {.QuadPart = 0};
    CHECK_IO(NtWriteFile(file, NULL, NULL, NULL, &io, data, size, &offset, NULL), io, size);
}

static LONG64 file_id(HANDLE file)
{
    IO_STATUS_BLOCK io = FRESH_IO;
    FILE_INTERNAL_INFORMATION info = {.IndexNumber.QuadPart = 0};
    CHECK_IO(NtQueryInformationFile(file, &io, &info, sizeof(info), FileInternalInformation), io, sizeof(info));
    if (!info.IndexNumber.QuadPart) fail(__LINE__, "file ID must not be 0", 0, 1);
    return info.IndexNumber.QuadPart;
}

static void check_standard(HANDLE file, ULONG size, ULONG links)
{
    IO_STATUS_BLOCK io = FRESH_IO;
    FILE_STANDARD_INFORMATION info;
    set_bytes(&info, GUARD, sizeof(info));
    CHECK_IO(NtQueryInformationFile(file, &io, &info, sizeof(info), FileStandardInformation), io, sizeof(info));
    CHECK(info.EndOfFile.QuadPart, size);
    CHECK(info.AllocationSize.QuadPart >= size, TRUE);
    CHECK(info.NumberOfLinks, links);
    CHECK(info.DeletePending, FALSE);
    CHECK(info.Directory, FALSE);
}

static void check_basic(HANDLE file, const PROBE *probe)
{
    IO_STATUS_BLOCK io = FRESH_IO;
    FILE_BASIC_INFORMATION info;
    set_bytes(&info, GUARD, sizeof(info));
    CHECK_IO(NtQueryInformationFile(file, &io, &info, sizeof(info), FileBasicInformation), io, sizeof(info));
    CHECK(info.CreationTime.QuadPart, probe->Created);
    CHECK(info.FileAttributes, ATTRIBUTES);
}

/* One link of the probe's file: its ID, sizes, link count and bytes. */
static void check_link(const WCHAR *path, LONG64 id, ULONG links, const UCHAR *data)
{
    HANDLE file = open(path, L"", FILE_READ_DATA | FILE_READ_ATTRIBUTES);
    CHECK(file_id(file), id);
    check_standard(file, BODY_SIZE, links);
    check_read(file, data, BODY_SIZE);
    close(file);
}

static void check_stream(const WCHAR *path, const WCHAR *suffix, LONG64 id, ULONG links, const void *data, ULONG size)
{
    HANDLE file = open(path, suffix, FILE_READ_DATA | FILE_READ_ATTRIBUTES);
    CHECK(file_id(file), id);
    check_standard(file, size, links);
    check_read(file, data, size);
    close(file);
}

static void make_ea(EA_RECORD *ea, const PROBE *probe)
{
    static const CHAR name[] = EA_NAME;
    set_bytes(ea, 0, sizeof(*ea)); /* The only record: no next entry, no flags. */
    ea->EaNameLength = sizeof(name) - 1;
    ea->EaValueLength = EA_VALUE_SIZE;
    for (ULONG i = 0; i < sizeof(name); ++i) ea->EaName[i] = name[i];
    fill(ea->EaValue, EA_VALUE_SIZE, probe->Salt ^ 0x3c);
}

/* The file's full EA list is exactly the probe's one record. */
static void check_ea(const WCHAR *path, const PROBE *probe)
{
    IO_STATUS_BLOCK io = FRESH_IO;
    EA_RECORD expected;
    union {
        EA_RECORD Record;
        UCHAR Bytes[256];
    } buffer;
    make_ea(&expected, probe);
    set_bytes(&buffer, GUARD, sizeof(buffer));
    HANDLE file = open(path, L"", FILE_READ_EA);
    CHECK_IO(NtQueryEaFile(file, &io, &buffer, sizeof(buffer), FALSE, NULL, 0, NULL, TRUE), io, EA_SIZE);
    close(file);
    CHECK(buffer.Record.NextEntryOffset, 0);
    CHECK(buffer.Record.Flags, 0);
    CHECK(buffer.Record.EaNameLength, sizeof(EA_NAME) - 1);
    CHECK(buffer.Record.EaValueLength, EA_VALUE_SIZE);
    CHECK_BYTES(buffer.Bytes, &expected, EA_SIZE);
    for (ULONG i = EA_SIZE; i < sizeof(buffer); ++i) CHECK(buffer.Bytes[i], GUARD);
}

/* FileLinkInformation or FileRenameInformation, which share one layout. The
 * name is absolute and counted, without a root handle or a terminator. */
static NTSTATUS set_name(HANDLE file, IO_STATUS_BLOCK *io, FILE_INFORMATION_CLASS class, const WCHAR *path,
                         BOOLEAN replace)
{
    static union {
        FILE_RENAME_INFORMATION Info;
        UCHAR Bytes[sizeof(FILE_RENAME_INFORMATION) + NAME_MAX * sizeof(WCHAR)];
    } buffer;
    ULONG length = length_of(path);
    if (length > NAME_MAX) fail(__LINE__, "name length", length, NAME_MAX);
    set_bytes(&buffer, GUARD, sizeof(buffer));
    buffer.Info.ReplaceIfExists = replace;
    buffer.Info.RootDirectory = NULL;
    buffer.Info.FileNameLength = length * sizeof(WCHAR);
    for (ULONG i = 0; i < length; ++i) buffer.Info.FileName[i] = path[i];
    return NtSetInformationFile(file, io, &buffer,
                                FIELD_OFFSET(FILE_RENAME_INFORMATION, FileName) + buffer.Info.FileNameLength, class);
}

static void rename(const WCHAR *from, const WCHAR *to, BOOLEAN replace)
{
    IO_STATUS_BLOCK io = FRESH_IO;
    HANDLE file = open(from, L"", DELETE | FILE_READ_ATTRIBUTES);
    CHECK_IO(set_name(file, &io, FileRenameInformation, to, replace), io, 0);
    close(file);
    require_absent(from);
}

static void check_volume(void)
{
    static const WCHAR expected[] = L"CowFs";
    const ULONG bytes = sizeof(expected) - sizeof(WCHAR);
    IO_STATUS_BLOCK io = FRESH_IO;
    HANDLE root = NULL;
    union {
        FILE_FS_ATTRIBUTE_INFORMATION Info;
        UCHAR Bytes[128];
    } buffer;
    enter("volume");
    CHECK_IO(create(&root, &io, VOLUME, L"", FILE_READ_ATTRIBUTES, SHARE_ALL, FILE_OPEN, FILE_DIRECTORY_FILE), io,
             FILE_OPENED);
    set_bytes(&buffer, GUARD, sizeof(buffer));
    CHECK_IO(NtQueryVolumeInformationFile(root, &io, &buffer, sizeof(buffer), FileFsAttributeInformation), io,
             FIELD_OFFSET(FILE_FS_ATTRIBUTE_INFORMATION, FileSystemName) + bytes);
    CHECK(buffer.Info.FileSystemNameLength, bytes);
    CHECK_BYTES(buffer.Info.FileSystemName, expected, bytes);
    close(root);
}

/* Read from the current position with Win32: these bytes, then a zero read. */
static void win32_read(HANDLE file, const UCHAR *expected, ULONG size)
{
    DWORD count = 0;
    set_bytes(scratch, GUARD, sizeof(scratch));
    CHECK_WIN32(ReadFile(file, scratch, size + GUARD_SIZE, &count, NULL));
    CHECK(count, size);
    CHECK_BYTES(scratch, expected, size);
    CHECK(scratch[size], GUARD);
    count = ~0u;
    CHECK_WIN32(ReadFile(file, scratch, 1, &count, NULL));
    CHECK(count, 0);
}

static HANDLE win32_open(const WCHAR *path, DWORD access, DWORD disposition)
{
    name_subject(path, L"");
    HANDLE file = CreateFileW(DOS_PATH(subject), access, 0, NULL, disposition, FILE_ATTRIBUTE_NORMAL, NULL);
    CHECK_WIN32(file != INVALID_HANDLE_VALUE);
    return file;
}

static void exercise_create(const PROBE *probe)
{
    const WCHAR *path = probe->Names[MAIN];
    LARGE_INTEGER start = {.QuadPart = 0};
    DWORD count = 0;
    enter("create");
    HANDLE file = win32_open(path, GENERIC_READ | GENERIC_WRITE, CREATE_NEW);
    CHECK_WIN32(WriteFile(file, other, BODY_SIZE, &count, NULL));
    CHECK(count, BODY_SIZE);
    CHECK_WIN32(FlushFileBuffers(file));
    CHECK_WIN32(SetFilePointerEx(file, start, NULL, FILE_BEGIN));
    win32_read(file, other, BODY_SIZE);
    CHECK_WIN32(CloseHandle(file));
    refuse_open(path, FILE_READ_ATTRIBUTES, FILE_CREATE, STATUS_OBJECT_NAME_COLLISION);
}

static LONG64 exercise_links(const PROBE *probe)
{
    IO_STATUS_BLOCK io = FRESH_IO;
    enter("links");
    HANDLE file = open(probe->Names[MAIN], L"", FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES);
    LONG64 id = file_id(file);
    check_standard(file, BODY_SIZE, 1);
    CHECK_IO(set_name(file, &io, FileLinkInformation, probe->Names[LINK], FALSE), io, 0);
    check_standard(file, BODY_SIZE, 2);
    CHECK_IO(set_name(file, &io, FileLinkInformation, probe->Names[SPARE], FALSE), io, 0);
    CHECK_STATUS(set_name(file, &io, FileLinkInformation, probe->Names[LINK], FALSE), STATUS_OBJECT_NAME_COLLISION);
    close(file);
    for (ULONG i = MAIN; i <= SPARE; ++i) check_link(probe->Names[i], id, 3, other);
    return id;
}

/* Written through one link and read through another. Neither stream's bytes
 * may reach the other or the unnamed data. */
static void exercise_streams(const PROBE *probe, LONG64 id, const IDENTITY *identity)
{
    enter("streams");
    HANDLE file = open_shared(probe->Names[LINK], PROOF_STREAM, FILE_WRITE_DATA, SHARE_ALL, FILE_CREATE);
    write(file, stream, STREAM_SIZE);
    close(file);
    file = open_shared(probe->Names[MAIN], IDENTITY_STREAM, FILE_WRITE_DATA, SHARE_ALL, FILE_CREATE);
    write(file, identity, sizeof(*identity));
    close(file);
    check_link(probe->Names[MAIN], id, 3, other);

    file = open(probe->Names[SPARE], L"", FILE_WRITE_DATA);
    write(file, body, BODY_SIZE);
    close(file);
    for (ULONG i = MAIN; i <= SPARE; ++i) {
        check_link(probe->Names[i], id, 3, body);
        check_stream(probe->Names[i], PROOF_STREAM, id, 3, stream, STREAM_SIZE);
        check_stream(probe->Names[i], IDENTITY_STREAM, id, 3, identity, sizeof(*identity));
    }
}

static void exercise_handles(const PROBE *probe)
{
    IO_STATUS_BLOCK io = FRESH_IO;
    LARGE_INTEGER offset = {.QuadPart = 0};
    FILE_STANDARD_INFORMATION info;

    enter("sharing");
    HANDLE file = open_shared(probe->Names[MAIN], L"", FILE_READ_DATA, 0, FILE_OPEN);
    refuse_open(probe->Names[LINK], FILE_READ_DATA, FILE_OPEN, STATUS_SHARING_VIOLATION);
    close(open(probe->Names[LINK], PROOF_STREAM, FILE_READ_DATA)); /* Another stream is not shared. */
    close(file);

    enter("access");
    file = open(probe->Names[LINK], L"", FILE_READ_DATA);
    CHECK_STATUS(NtWriteFile(file, NULL, NULL, NULL, &io, other, 1, &offset, NULL), STATUS_ACCESS_DENIED);
    check_read(file, body, BODY_SIZE);
    close(file);
    CHECK_STATUS(NtQueryInformationFile(file, &io, &info, sizeof(info), FileStandardInformation),
                 STATUS_INVALID_HANDLE);
}

static void exercise_basic(const PROBE *probe)
{
    IO_STATUS_BLOCK io = FRESH_IO;
    /* A time of 0 leaves that time alone. */
    FILE_BASIC_INFORMATION info = {.CreationTime.QuadPart = probe->Created, .FileAttributes = ATTRIBUTES};
    enter("basic");
    HANDLE file = open(probe->Names[MAIN], L"", FILE_WRITE_ATTRIBUTES);
    CHECK_IO(NtSetInformationFile(file, &io, &info, sizeof(info), FileBasicInformation), io, 0);
    close(file);
    for (ULONG i = MAIN; i <= SPARE; ++i) {
        file = open(probe->Names[i], L"", FILE_READ_ATTRIBUTES);
        check_basic(file, probe);
        close(file);
    }
}

/* Set through one link and read through all of them. */
static void exercise_ea(const PROBE *probe, LONG64 id)
{
    IO_STATUS_BLOCK io = FRESH_IO;
    EA_RECORD ea;
    enter("ea");
    make_ea(&ea, probe);
    HANDLE file = open(probe->Names[LINK], L"", FILE_WRITE_EA);
    CHECK_IO(NtSetEaFile(file, &io, &ea, EA_SIZE), io, 0);
    close(file);
    for (ULONG i = MAIN; i <= SPARE; ++i) {
        check_ea(probe->Names[i], probe);
        check_link(probe->Names[i], id, 3, body);
    }
}

static void exercise_rename(const PROBE *probe, LONG64 id)
{
    const WCHAR *moved = probe->Names[MOVED], *final = probe->Names[FINAL];
    IO_STATUS_BLOCK io = FRESH_IO;
    enter("rename");
    rename(probe->Names[LINK], moved, FALSE);
    check_link(moved, id, 3, body);

    /* The victim is a different, closed file with its own bytes. */
    HANDLE file = open_shared(final, L"", FILE_WRITE_DATA | FILE_READ_ATTRIBUTES, 0, FILE_CREATE);
    write(file, stream, STREAM_SIZE);
    LONG64 victim = file_id(file);
    if (victim == id) fail(__LINE__, "victim must have its own ID", victim, 0);
    close(file);

    file = open(moved, L"", DELETE);
    CHECK_STATUS(set_name(file, &io, FileRenameInformation, final, FALSE), STATUS_OBJECT_NAME_COLLISION);
    close(file);
    check_link(moved, id, 3, body);
    check_stream(final, L"", victim, 1, stream, STREAM_SIZE);

    enter("replace");
    rename(moved, final, TRUE);
    check_link(final, id, 3, body);
    check_link(probe->Names[MAIN], id, 3, body);
}

static void exercise_delete(const PROBE *probe, LONG64 id)
{
    IO_STATUS_BLOCK io = FRESH_IO;
    FILE_DISPOSITION_INFORMATION info = {TRUE};
    enter("delete");
    HANDLE file = open(probe->Names[SPARE], L"", DELETE);
    CHECK_IO(NtSetInformationFile(file, &io, &info, sizeof(info), FileDispositionInformation), io, 0);
    close(file);
    require_absent(probe->Names[SPARE]);
    check_link(probe->Names[MAIN], id, 2, body);
    check_link(probe->Names[FINAL], id, 2, body);
}

static void exercise_cross_volume(const PROBE *probe, LONG64 id)
{
    IO_STATUS_BLOCK io = FRESH_IO;
    enter("cross-volume");
    require_absent(CROSS_NAME);
    HANDLE file = open(probe->Names[MAIN], L"", FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES);
    CHECK_STATUS(set_name(file, &io, FileLinkInformation, CROSS_NAME, FALSE), STATUS_NOT_SAME_DEVICE);
    close(file);
    require_absent(CROSS_NAME);
    check_link(probe->Names[MAIN], id, 2, body);
}

static void flush(const WCHAR *path, const WCHAR *suffix)
{
    HANDLE file = open(path, suffix, FILE_WRITE_DATA);
    CHECK_WIN32(FlushFileBuffers(file));
    CHECK_WIN32(CloseHandle(file));
}

static void make_identity(IDENTITY *identity, const PROBE *probe, LONG64 id)
{
    static const UCHAR magic[8] = {0xc0, 0x00, 0x0f, 0xff, 0x00, 0x1d, 0x80};
    for (ULONG i = 0; i < sizeof(magic); ++i) identity->Magic[i] = magic[i];
    identity->Magic[7] = probe->Salt;
    identity->Id = id;
    identity->Inverse = ~id;
}

/* The state an exercise leaves, using read access only. The recorded ID ties
 * both names and all streams to the file that the exercise created. */
static void check_final_state(const PROBE *probe)
{
    static const ULONG names[] = {MAIN, FINAL};
    enter("final-state");
    require_absent(probe->Names[LINK]);
    require_absent(probe->Names[SPARE]);
    require_absent(probe->Names[MOVED]);

    for (ULONG n = 0; n < ARRAYSIZE(names); ++n) {
        const WCHAR *path = probe->Names[names[n]], *canonical = VOLUME_PATH(path);
        const ULONG name_bytes = length_of(canonical) * sizeof(WCHAR);
        union {
            FILE_NAME_INFORMATION Info;
            UCHAR Bytes[4 + NAME_MAX * sizeof(WCHAR)];
        } name;
        WCHAR swapped[NAME_MAX];
        IDENTITY identity;
        IO_STATUS_BLOCK io = FRESH_IO;
        ULONG i;

        HANDLE file = win32_open(path, GENERIC_READ, OPEN_EXISTING);
        win32_read(file, body, BODY_SIZE);
        LONG64 id = file_id(file);
        CHECK_WIN32(CloseHandle(file));

        make_identity(&identity, probe, id);
        check_link(path, id, 2, body);
        check_stream(path, IDENTITY_STREAM, id, 2, &identity, sizeof(identity));
        check_stream(path, PROOF_STREAM, id, 2, stream, STREAM_SIZE);
        check_ea(path, probe);

        /* Open with every letter's case swapped. The stored spelling comes back. */
        for (i = 0; path[i]; ++i) {
            WCHAR letter = path[i] | 0x20;
            swapped[i] = letter >= L'a' && letter <= L'z' ? path[i] ^ 0x20 : path[i];
        }
        swapped[i] = 0;
        file = open(swapped, L"", FILE_READ_ATTRIBUTES);
        CHECK(file_id(file), id);
        check_basic(file, probe);
        set_bytes(&name, GUARD, sizeof(name));
        CHECK_IO(NtQueryInformationFile(file, &io, &name, sizeof(name), FileNameInformation), io,
                 FIELD_OFFSET(FILE_NAME_INFORMATION, FileName) + name_bytes);
        CHECK(name.Info.FileNameLength, name_bytes);
        CHECK_BYTES(name.Info.FileName, canonical, name_bytes);
        close(file);
    }
}

static void exercise(const PROBE *probe)
{
    IDENTITY identity;
    enter("absent");
    require_all_absent(&seed);
    require_all_absent(&disposable);

    exercise_create(probe);
    LONG64 id = exercise_links(probe);
    make_identity(&identity, probe, id);
    exercise_streams(probe, id, &identity);
    exercise_handles(probe);
    exercise_basic(probe);
    exercise_ea(probe, id);
    exercise_rename(probe, id);
    exercise_delete(probe, id);
    exercise_cross_volume(probe, id);

    enter("flush");
    flush(probe->Names[MAIN], L"");
    flush(probe->Names[FINAL], PROOF_STREAM);
    flush(probe->Names[FINAL], IDENTITY_STREAM);
    check_final_state(probe);
}

/* Leave a delete-on-close file open on purpose: its handle is neither closed
 * nor returned, so only the end of the process, or of the whole launch, can
 * close it and delete the file. A later mode fails if the name is still there. */
static void leave_transient_open(void)
{
    IO_STATUS_BLOCK io = FRESH_IO;
    HANDLE file = NULL;
    enter("transient");
    require_absent(TRANSIENT_NAME);
    CHECK_IO(create(&file, &io, TRANSIENT_NAME, L"", DELETE | FILE_READ_DATA | FILE_WRITE_DATA | FILE_READ_ATTRIBUTES,
                    0, FILE_CREATE, FILE_NON_DIRECTORY_FILE | FILE_DELETE_ON_CLOSE), io, FILE_CREATED);
    write(file, stream, STREAM_SIZE);
    CHECK_WIN32(FlushFileBuffers(file));
    check_standard(file, STREAM_SIZE, 1);
    check_read(file, stream, STREAM_SIZE);
}

static BOOLEAN is_blank(WCHAR c) { return c == L' ' || c == L'\t'; }

/* The text after the program's name, which may be quoted. */
static const WCHAR *arguments(void)
{
    const WCHAR *text = GetCommandLineW();
    if (*text == L'"') {
        do ++text;
        while (*text && *text != L'"');
        if (*text) ++text;
    } else {
        while (*text && !is_blank(*text)) ++text;
    }
    while (is_blank(*text)) ++text;
    return text;
}

/* Exactly this word, apart from trailing blanks. */
static BOOLEAN is_mode(const WCHAR *text, const WCHAR *mode)
{
    while (*mode)
        if (*text++ != *mode++) return FALSE;
    while (is_blank(*text)) ++text;
    return !*text;
}

__attribute__((noreturn)) void CowProofEntry(void)
{
    const WCHAR *mode = arguments();
    const PROBE *probe = is_mode(mode, seed.Mode) ? &seed : is_mode(mode, disposable.Mode) ? &disposable : NULL;
    BOOLEAN verify = is_mode(mode, L"verify");
    if (!probe && !verify) fail(__LINE__, "need one mode: seed, verify or disposable", *mode, 0);

    const char *label = verify ? "verify" : probe->Label;
    DbgPrint("[COWFS] %s BEGIN\n", label);
    if (verify) probe = &seed;
    fill(body, BODY_SIZE, probe->Salt);
    fill(stream, STREAM_SIZE, probe->Salt ^ 0x5a);
    fill(other, BODY_SIZE, probe->Salt ^ 0xff);

    check_volume();
    enter("transient-absent");
    require_absent(TRANSIENT_NAME);
    if (verify) {
        enter("isolation");
        require_all_absent(&disposable);
        check_final_state(probe);
    } else {
        exercise(probe);
        if (probe == &seed) leave_transient_open(); /* Last: stays open through PASS and ExitProcess. */
    }
    DbgPrint("[COWFS] %s PASS\n", label);
    ExitProcess(0);
}
