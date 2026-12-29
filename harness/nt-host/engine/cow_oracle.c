/* coworacle.exe: a Win64 program that records what a volume does. Run the same
 * binary on genuine Windows with NTFS, and in the engine with CowFs, then compare
 * the transcripts. It judges nothing itself.
 *
 *   coworacle.exe           use W:\CowOracle
 *   coworacle.exe --local   use CowOracle in the current directory, which must be
 *                           on a fixed drive, and not be the root of one
 *
 * Any other argument, or an unsuitable current directory, exits with 2 before
 * any output or file access. The transcript never shows which root was used.
 *
 *   COWDIFF <key> <hex fields>   one observation; each key appears at most once
 *   COWDIFF END                  the last line, missing if the program died
 *   COWINFO volume <UTF-16>      the file system's name, not for comparison
 *
 * Every line goes to standard output, if there is one, and to DbgPrint.
 *
 * Fields: a native call gives its NTSTATUS, then the status block's Status and
 * Information, then any results. The block starts as deadbeef and all ones, so
 * those values mean that the call did not write it. A Win32 call gives its
 * success and error. Bytes and names appear as 64-bit FNV-1a digests. File IDs,
 * times and allocation sizes vary from run to run, so only comparisons of them
 * are printed, and handles and addresses never are.
 *
 * Everything happens in CowOracle, which must not exist: it is made with an
 * exclusive create, and nothing runs if that fails. It is left for inspection.
 *
 * Categories share no files. One that cannot go on prints "<category>.done 0",
 * and the next one runs. Services that the engine may lack are looked up at run
 * time, so that they cannot keep the program from being packaged. */
#define WIN32_NO_STATUS
#include <windows.h>
#undef WIN32_NO_STATUS
#include <winioctl.h>
#include <winternl.h>
#include <ntstatus.h>

__declspec(dllimport) ULONG __cdecl DbgPrint(const char *format, ...);
__declspec(dllimport) NTSTATUS NTAPI NtReadFile(HANDLE file, HANDLE event, PIO_APC_ROUTINE apc, PVOID context,
                                                PIO_STATUS_BLOCK io, PVOID buffer, ULONG length,
                                                PLARGE_INTEGER offset, PULONG key);
__declspec(dllimport) NTSTATUS NTAPI NtWriteFile(HANDLE file, HANDLE event, PIO_APC_ROUTINE apc, PVOID context,
                                                 PIO_STATUS_BLOCK io, const void *buffer, ULONG length,
                                                 PLARGE_INTEGER offset, PULONG key);

/* Null if NTDLL does not export it. */
static struct {
    NTSTATUS (NTAPI *NewEvent)(PHANDLE event, ACCESS_MASK access, POBJECT_ATTRIBUTES attributes, ULONG type,
                               BOOLEAN signaled); /* CreateEvent is a macro. */
    NTSTATUS (NTAPI *CreateSection)(PHANDLE section, ACCESS_MASK access, POBJECT_ATTRIBUTES attributes,
                                    PLARGE_INTEGER size, ULONG protection, ULONG type, HANDLE file);
    NTSTATUS (NTAPI *MapView)(HANDLE section, HANDLE process, PVOID *base, ULONG_PTR zero_bits, SIZE_T commit,
                              PLARGE_INTEGER offset, PSIZE_T size, ULONG inherit, ULONG type, ULONG protection);
    NTSTATUS (NTAPI *UnmapView)(HANDLE process, PVOID base);
    NTSTATUS (NTAPI *FlushMemory)(HANDLE process, PVOID *base, PSIZE_T size, PIO_STATUS_BLOCK io);
    NTSTATUS (NTAPI *FlushFile)(HANDLE file, PIO_STATUS_BLOCK io);
    NTSTATUS (NTAPI *LockFile)(HANDLE file, HANDLE event, PIO_APC_ROUTINE apc, PVOID context, PIO_STATUS_BLOCK io,
                               PLARGE_INTEGER offset, PLARGE_INTEGER length, ULONG key, BOOLEAN immediate,
                               BOOLEAN exclusive);
    NTSTATUS (NTAPI *UnlockFile)(HANDLE file, PIO_STATUS_BLOCK io, PLARGE_INTEGER offset, PLARGE_INTEGER length,
                                 ULONG key);
    NTSTATUS (NTAPI *NotifyDirectory)(HANDLE directory, HANDLE event, PIO_APC_ROUTINE apc, PVOID context,
                                      PIO_STATUS_BLOCK io, PVOID buffer, ULONG length, ULONG filter, BOOLEAN tree);
    NTSTATUS (NTAPI *CancelIo)(HANDLE file, PIO_STATUS_BLOCK io);
    NTSTATUS (NTAPI *FsControl)(HANDLE file, HANDLE event, PIO_APC_ROUTINE apc, PVOID context, PIO_STATUS_BLOCK io,
                                ULONG code, PVOID in, ULONG in_length, PVOID out, ULONG out_length);
} nt;

/* Paths are written for W:, and locate() moves them for --local. */
#define ROOT L"\\??\\W:\\CowOracle"
#define AT(name) ROOT L"\\" name
#define NT_PREFIX 4 /* The length of "\??\". */
#define DOS_PATH(path) ((path) + NT_PREFIX) /* "W:\CowOracle..." */
#define LOCAL_MAX 180 /* Keeps every Win32 path below MAX_PATH. */
#define PATH_CHARS (LOCAL_MAX + 64) /* "\??\" and the names below need less than 64. */

#define SHARE_RW (FILE_SHARE_READ | FILE_SHARE_WRITE)
#define SHARE_ALL (SHARE_RW | FILE_SHARE_DELETE)
#define CAN_READ (FILE_READ_DATA | FILE_READ_ATTRIBUTES)
#define CAN_WRITE (FILE_WRITE_DATA | FILE_WRITE_ATTRIBUTES)
#define AS_FILE (FILE_NON_DIRECTORY_FILE | FILE_SYNCHRONOUS_IO_NONALERT)
#define AS_DIRECTORY (FILE_DIRECTORY_FILE | FILE_SYNCHRONOUS_IO_NONALERT)

#define BODY_SIZE 8192
#define PART 5000 /* More than a page, and the last page is partial. */
#define PATCH 16
#define GUARD 0xa5
#define SELF ((HANDLE)(LONG_PTR)-1) /* This process. */

static HANDLE output;
static IO_STATUS_BLOCK io; /* Of the latest synchronous call. */
static UCHAR body[BODY_SIZE], scratch[BODY_SIZE + 64];

/* ---- Transcript ---- */

static ULONG append(char *line, ULONG used, const char *text)
{
    while (*text) line[used++] = *text++;
    return used;
}

/* At most 16 fields, to stay within DbgPrint's 512 bytes. */
static void emit(const char *prefix, const char *key, const ULONG64 *fields, ULONG count)
{
    char line[400];
    DWORD written;
    ULONG used = append(line, append(line, 0, prefix), key);
    for (ULONG i = 0; i < count; ++i) {
        ULONG shift = 60;
        while (shift && !(fields[i] >> shift)) shift -= 4;
        line[used++] = ' ';
        for (;; shift -= 4) {
            line[used++] = "0123456789abcdef"[fields[i] >> shift & 15];
            if (!shift) break;
        }
    }
    line[used++] = '\n';
    line[used] = 0;
    DbgPrint("%s", line);
    if (output && output != INVALID_HANDLE_VALUE) WriteFile(output, line, used, &written, NULL);
}

#define SAY(key, ...) \
    emit("COWDIFF ", key, (const ULONG64[]){__VA_ARGS__}, sizeof((const ULONG64[]){__VA_ARGS__}) / sizeof(ULONG64))

/* The call must take fresh() as its status block. Later fields are evaluated
 * after it, and the value is its status. */
#define NATIVE(key, call, ...) \
    ({ \
        NTSTATUS status_ = (call); \
        SAY(key, (ULONG)status_, (ULONG)io.Status, io.Information, ##__VA_ARGS__); \
        status_; \
    })

static PIO_STATUS_BLOCK fresh(void)
{
    io.Status = (NTSTATUS)0xdeadbeef;
    io.Information = ~(ULONG_PTR)0;
    return &io;
}

static ULONG64 digest(const void *data, SIZE_T size)
{
    ULONG64 hash = 0xcbf29ce484222325;
    for (SIZE_T i = 0; i < size; ++i) hash = (hash ^ ((const UCHAR *)data)[i]) * 0x100000001b3;
    return hash;
}

/* ---- File operations ---- */

static ULONG length_of(const WCHAR *text)
{
    ULONG length = 0;
    while (text[length]) ++length;
    return length;
}

static WCHAR local[LOCAL_MAX + 1]; /* Replaces "W:", unless it is empty. */

/* The result is good until the next call. */
static const WCHAR *locate(const WCHAR *path)
{
    static WCHAR located[PATH_CHARS];
    ULONG used = 0;
    if (!local[0]) return path;
    for (; used < NT_PREFIX; ++used) located[used] = path[used];
    for (ULONG i = 0; local[i]; ++i) located[used++] = local[i];
    for (path += NT_PREFIX + 2; *path; ++path) located[used++] = *path;
    located[used] = 0;
    return located;
}

static NTSTATUS try_open(HANDLE *file, const WCHAR *path, ACCESS_MASK access, ULONG share, ULONG disposition,
                         ULONG options)
{
    UNICODE_STRING name;
    OBJECT_ATTRIBUTES attributes;
    path = locate(path);
    name.Buffer = (WCHAR *)path;
    name.Length = name.MaximumLength = (USHORT)(length_of(path) * sizeof(WCHAR));
    InitializeObjectAttributes(&attributes, &name, OBJ_CASE_INSENSITIVE, NULL, NULL);
    *file = NULL;
    NTSTATUS status = NtCreateFile(file, access | SYNCHRONIZE, &attributes, fresh(), NULL, FILE_ATTRIBUTE_NORMAL,
                                   share, disposition, options, NULL, 0);
    if (!NT_SUCCESS(status)) *file = NULL;
    return status;
}

static HANDLE open(const char *key, const WCHAR *path, ACCESS_MASK access, ULONG share, ULONG disposition,
                   ULONG options)
{
    HANDLE file;
    NATIVE(key, try_open(&file, path, access, share, disposition, options));
    return file;
}

static HANDLE create(const char *key, const WCHAR *path)
{
    return open(key, path, CAN_READ | CAN_WRITE | DELETE, SHARE_ALL, FILE_CREATE, AS_FILE);
}

static HANDLE reopen(const char *key, const WCHAR *path, ACCESS_MASK access)
{
    return open(key, path, access, SHARE_ALL, FILE_OPEN, AS_FILE);
}

static void shut(HANDLE file)
{
    if (file) NtClose(file);
}

static NTSTATUS write_at(const char *key, HANDLE file, LONG64 at, const void *data, ULONG size)
{
    LARGE_INTEGER offset = {.QuadPart = at};
    return NATIVE(key, NtWriteFile(file, NULL, NULL, NULL, fresh(), data, size, &offset, NULL));
}

static void guard(void)
{
    for (ULONG i = 0; i < sizeof(scratch); ++i) scratch[i] = GUARD;
}

/* Is everything in the buffer after the bytes that were read unchanged? */
static BOOLEAN guarded(SIZE_T count)
{
    for (SIZE_T i = count; i < sizeof(scratch); ++i)
        if (scratch[i] != GUARD) return FALSE;
    return TRUE;
}

/* Extra fields: the digest of the bytes read, and whether the rest is intact. */
static void read_at(const char *key, HANDLE file, LONG64 at, ULONG length)
{
    LARGE_INTEGER offset = {.QuadPart = at};
    guard();
    NTSTATUS status = NtReadFile(file, NULL, NULL, NULL, fresh(), scratch, length, &offset, NULL);
    SIZE_T count = NT_SUCCESS(status) && io.Information <= length ? io.Information : 0;
    SAY(key, (ULONG)status, (ULONG)io.Status, io.Information, digest(scratch, count), guarded(count));
}

static NTSTATUS set(const char *key, HANDLE file, const void *info, ULONG size, FILE_INFORMATION_CLASS class)
{
    return NATIVE(key, NtSetInformationFile(file, fresh(), (PVOID)info, size, class));
}

static NTSTATUS set_size(const char *key, HANDLE file, LONG64 size, FILE_INFORMATION_CLASS class)
{
    LARGE_INTEGER info = {.QuadPart = size};
    return set(key, file, &info, sizeof(info), class);
}

static NTSTATUS set_delete(const char *key, HANDLE file, BOOLEAN pending)
{
    FILE_DISPOSITION_INFORMATION info = {pending};
    return set(key, file, &info, sizeof(info), FileDispositionInformation);
}

/* Extra fields: end of file, allocation (0 none, 1 less than the end of file, 2
 * enough for it), links, delete pending, directory. */
static void standard(const char *key, HANDLE file)
{
    FILE_STANDARD_INFORMATION info = {0};
    NATIVE(key, NtQueryInformationFile(file, fresh(), &info, sizeof(info), FileStandardInformation),
           info.EndOfFile.QuadPart,
           !info.AllocationSize.QuadPart ? 0 : info.AllocationSize.QuadPart < info.EndOfFile.QuadPart ? 1 : 2,
           info.NumberOfLinks, info.DeletePending, info.Directory);
}

/* Extra fields: is the ID nonzero, and is it the other one? */
static LONG64 identity(const char *key, HANDLE file, LONG64 other)
{
    FILE_INTERNAL_INFORMATION info = {0};
    NATIVE(key, NtQueryInformationFile(file, fresh(), &info, sizeof(info), FileInternalInformation),
           info.IndexNumber.QuadPart != 0, info.IndexNumber.QuadPart == other);
    return info.IndexNumber.QuadPart;
}

/* ---- Categories. Each returns whether it got to its end. ---- */

/* Extra field: the end of file right after the open, before five new bytes. */
static BOOLEAN run_disposition(void)
{
    static const WCHAR path[] = AT(L"disposition.bin"), missing[] = AT(L"disposition-none.bin");
    static const struct {
        const char *Key;
        const WCHAR *Path;
        ULONG Disposition, Options;
    } cases[] = {
        {"disposition.open_missing", missing, FILE_OPEN, AS_FILE},
        {"disposition.overwrite_missing", missing, FILE_OVERWRITE, AS_FILE},
        {"disposition.parent_missing", AT(L"none\\file"), FILE_CREATE, AS_FILE},
        {"disposition.create", path, FILE_CREATE, AS_FILE},
        {"disposition.create_exists", path, FILE_CREATE, AS_FILE},
        {"disposition.open", path, FILE_OPEN, AS_FILE},
        {"disposition.open_if", path, FILE_OPEN_IF, AS_FILE},
        {"disposition.overwrite", path, FILE_OVERWRITE, AS_FILE},
        {"disposition.overwrite_if", path, FILE_OVERWRITE_IF, AS_FILE},
        {"disposition.supersede", path, FILE_SUPERSEDE, AS_FILE},
        {"disposition.open_if_new", AT(L"disposition-1.bin"), FILE_OPEN_IF, AS_FILE},
        {"disposition.overwrite_if_new", AT(L"disposition-2.bin"), FILE_OVERWRITE_IF, AS_FILE},
        {"disposition.supersede_new", AT(L"disposition-3.bin"), FILE_SUPERSEDE, AS_FILE},
        {"disposition.file_as_directory", path, FILE_OPEN, AS_DIRECTORY},
        {"disposition.directory_as_file", ROOT, FILE_OPEN, AS_FILE},
    };
    for (ULONG i = 0; i < ARRAYSIZE(cases); ++i) {
        FILE_STANDARD_INFORMATION info = {0};
        IO_STATUS_BLOCK other;
        LARGE_INTEGER offset = {.QuadPart = 0};
        HANDLE file;
        NTSTATUS status = try_open(&file, cases[i].Path, CAN_READ | CAN_WRITE, SHARE_ALL, cases[i].Disposition,
                                   cases[i].Options);
        if (file) NtQueryInformationFile(file, &other, &info, sizeof(info), FileStandardInformation);
        SAY(cases[i].Key, (ULONG)status, (ULONG)io.Status, io.Information, info.EndOfFile.QuadPart);
        if (file) NtWriteFile(file, NULL, NULL, NULL, &other, body, 5, &offset, NULL);
        shut(file);
    }
    return TRUE;
}

/* Fields: success, error, count, digest, and whether the rest is intact. At the
 * file position, or at an offset with an OVERLAPPED, where the end is an error. */
static void win32_read(const char *key, HANDLE file, LONG offset, ULONG length)
{
    OVERLAPPED at = {.Offset = (DWORD)offset};
    DWORD count = 0;
    guard();
    BOOL success = ReadFile(file, scratch, length, &count, offset < 0 ? NULL : &at);
    DWORD error = success ? 0 : GetLastError();
    if (count > length) count = 0;
    SAY(key, success != 0, error, count, digest(scratch, count), guarded(count));
}

static void win32_write(const char *key, HANDLE file, ULONG length)
{
    DWORD count = 0;
    BOOL success = WriteFile(file, body, length, &count, NULL);
    DWORD error = success ? 0 : GetLastError();
    SAY(key, success != 0, error, count);
}

/* Fields: success and the last error, which some successful opens set too. */
static HANDLE win32_open(const char *key, const WCHAR *path, DWORD access, DWORD disposition)
{
    path = locate(path);
    SetLastError(0);
    HANDLE file = CreateFileW(DOS_PATH(path), access, 0, NULL, disposition, FILE_ATTRIBUTE_NORMAL, NULL);
    DWORD error = GetLastError();
    if (file == INVALID_HANDLE_VALUE) file = NULL;
    SAY(key, file != NULL, error);
    return file;
}

static BOOLEAN run_win32(void)
{
    static const WCHAR path[] = AT(L"win32.bin"), missing[] = AT(L"win32-none.bin");
    static const struct {
        const char *Key;
        const WCHAR *Path;
        DWORD Disposition;
    } cases[] = {
        {"win32.open_missing", missing, OPEN_EXISTING},
        {"win32.truncate_missing", missing, TRUNCATE_EXISTING},
        {"win32.parent_missing", AT(L"none\\file"), CREATE_NEW},
        {"win32.open_directory", ROOT, OPEN_EXISTING},
        {"win32.create_new", path, CREATE_NEW},
        {"win32.create_new_exists", path, CREATE_NEW},
        {"win32.create_always_exists", path, CREATE_ALWAYS},
        {"win32.open_always_exists", path, OPEN_ALWAYS},
        {"win32.open_always_new", AT(L"win32-1.bin"), OPEN_ALWAYS},
        {"win32.intermediate_file", AT(L"win32.bin\\file"), OPEN_EXISTING}, /* Below a file, not a directory. */
    };
    for (ULONG i = 0; i < ARRAYSIZE(cases); ++i)
        shut(win32_open(cases[i].Key, cases[i].Path, GENERIC_READ | GENERIC_WRITE, cases[i].Disposition));

    HANDLE file = win32_open("win32.open", path, GENERIC_READ | GENERIC_WRITE, OPEN_EXISTING);
    if (!file) return FALSE;
    win32_write("win32.write", file, PART);
    win32_read("win32.read_position_end", file, -1, 64);
    win32_read("win32.read_partial", file, PART - 10, 64);
    win32_read("win32.read_offset_end", file, PART, 64);
    shut(win32_open("win32.share_conflict", path, GENERIC_READ, OPEN_EXISTING));
    shut(file);

    file = win32_open("win32.open_read_only", path, GENERIC_READ, OPEN_EXISTING);
    if (!file) return FALSE;
    win32_write("win32.write_denied", file, 1);
    shut(file);
    return TRUE;
}

#define BULK_MAX 0x200000
#define BULK_EDGE 4096 /* The guard on each side of the buffer. */

static UCHAR bulk[BULK_EDGE + BULK_MAX + BULK_EDGE];

static BOOLEAN bulk_guarded(ULONG from, ULONG to)
{
    for (; from < to; ++from)
        if (bulk[from] != GUARD) return FALSE;
    return TRUE;
}

/* Extra fields: the digest of the bytes read, then whether the rest of the
 * requested length, the guard before it, and everything after it are intact. */
static void bulk_read(const char *key, HANDLE file, LONG64 at, ULONG length)
{
    LARGE_INTEGER offset = {.QuadPart = at};
    UCHAR *buffer = bulk + BULK_EDGE;
    /* Volatile, so that this does not become a call to memset. */
    for (ULONG i = 0; i < sizeof(bulk); ++i) ((volatile UCHAR *)bulk)[i] = GUARD;
    NTSTATUS status = NtReadFile(file, NULL, NULL, NULL, fresh(), buffer, length, &offset, NULL);
    ULONG count = NT_SUCCESS(status) && io.Information <= length ? (ULONG)io.Information : 0;
    SAY(key, (ULONG)status, (ULONG)io.Status, io.Information, digest(buffer, count),
        bulk_guarded(BULK_EDGE + count, BULK_EDGE + length), bulk_guarded(0, BULK_EDGE),
        bulk_guarded(BULK_EDGE + length, sizeof(bulk)));
}

/* Requests far longer than the file. 7za reads 1 MiB at a time. */
static BOOLEAN eof_bulk(void)
{
    static const WCHAR path[] = AT(L"eof-bulk.bin");
    static const struct {
        const char *Key;
        ULONG Offset, Length;
    } cases[] = {
        {"eof.bulk_1m_whole", 0, 0x100000},
        {"eof.bulk_1m_cross_page", 4090, 0x100000},
        {"eof.bulk_1m_tail", PART - 10, 0x100000},
        {"eof.bulk_1m_end", PART, 0x100000},
        {"eof.bulk_2m_whole", 0, BULK_MAX},
        {"eof.bulk_2m_cross_page", 4090, BULK_MAX},
        {"eof.bulk_2m_tail", PART - 10, BULK_MAX},
        {"eof.bulk_2m_end", PART, BULK_MAX},
    };
    HANDLE file = create("eof.bulk_create", path);
    if (!file) return FALSE;
    BOOLEAN written = NT_SUCCESS(write_at("eof.bulk_write", file, 0, body, PART));
    for (ULONG i = 0; written && i < ARRAYSIZE(cases); ++i)
        bulk_read(cases[i].Key, file, cases[i].Offset, cases[i].Length);
    shut(file);
    if (!written) return FALSE;

    file = reopen("eof.bulk_open_write_only", path, FILE_WRITE_DATA);
    if (!file) return FALSE;
    bulk_read("eof.bulk_1m_denied", file, 0, 0x100000);
    bulk_read("eof.bulk_2m_denied", file, 0, BULK_MAX);
    shut(file);
    return TRUE;
}

static BOOLEAN run_eof(void)
{
    HANDLE file = create("eof.create", AT(L"eof.bin"));
    if (!file) return FALSE;
    read_at("eof.read_empty", file, 0, 64);
    BOOLEAN written = NT_SUCCESS(write_at("eof.write", file, 0, body, PART));
    if (written) {
        read_at("eof.read_whole", file, 0, PART);
        read_at("eof.read_partial", file, PART - 10, 64);
        read_at("eof.read_end", file, PART, 64);
        read_at("eof.read_beyond", file, PART + 1000, 64);
        read_at("eof.read_nothing", file, PART, 0);
        write_at("eof.write_gap", file, PART + 1000, body, PATCH);
        read_at("eof.read_gap", file, PART - 10, 1100);
        set_size("eof.truncate", file, 100, FileEndOfFileInformation);
        read_at("eof.read_truncated", file, 90, 64);
        set_size("eof.extend", file, 200, FileEndOfFileInformation);
        read_at("eof.read_extended", file, 90, 200); /* The old bytes must not return. */
        standard("eof.standard", file);
    }
    shut(file);
    return eof_bulk() && written; /* It runs whatever happened above. */
}

static const FILE_BASIC_INFORMATION stamps = {
    .CreationTime.QuadPart = 0x01d4c0de12345678,
    .LastAccessTime.QuadPart = 0x01d4c1de23456789,
    .LastWriteTime.QuadPart = 0x01d4c2de3456789a,
    .ChangeTime.QuadPart = 0x01d4c3de456789ab,
    .FileAttributes = FILE_ATTRIBUTE_HIDDEN | FILE_ATTRIBUTE_ARCHIVE,
};

/* Extra fields: whether the creation, access, write and change times equal those
 * in stamps, or all equal the creation time for a new file, then attributes. */
static void basic(const char *key, HANDLE file, BOOLEAN new)
{
    FILE_BASIC_INFORMATION info = {0};
    NTSTATUS status = NtQueryInformationFile(file, fresh(), &info, sizeof(info), FileBasicInformation);
    LONG64 created = info.CreationTime.QuadPart;
    SAY(key, (ULONG)status, (ULONG)io.Status, io.Information,
        new ? created != 0 : created == stamps.CreationTime.QuadPart,
        info.LastAccessTime.QuadPart == (new ? created : stamps.LastAccessTime.QuadPart),
        info.LastWriteTime.QuadPart == (new ? created : stamps.LastWriteTime.QuadPart),
        info.ChangeTime.QuadPart == (new ? created : stamps.ChangeTime.QuadPart), info.FileAttributes);
}

static BOOLEAN run_metadata(void)
{
    static const WCHAR path[] = AT(L"metadata.bin");
    static const FILE_BASIC_INFORMATION read_only = {.FileAttributes = FILE_ATTRIBUTE_READONLY}; /* Keeps the times. */
    HANDLE file = create("metadata.create", path);
    if (!file) return FALSE;
    basic("metadata.new", file, TRUE);
    standard("metadata.new_size", file);
    set_size("metadata.set_eof", file, 1234, FileEndOfFileInformation);
    standard("metadata.eof_size", file);
    set_size("metadata.set_allocation", file, 65536, FileAllocationInformation);
    standard("metadata.allocation_size", file);
    set_size("metadata.shrink_allocation", file, 100, FileAllocationInformation);
    standard("metadata.shrunk_size", file);

    set("metadata.set_basic", file, &stamps, sizeof(stamps), FileBasicInformation);
    basic("metadata.basic", file, FALSE);
    set("metadata.set_read_only", file, &read_only, sizeof(read_only), FileBasicInformation);
    basic("metadata.read_only", file, FALSE);
    shut(reopen("metadata.read_only_write", path, FILE_WRITE_DATA));
    set_delete("metadata.read_only_delete", file, TRUE);
    shut(file);

    file = reopen("metadata.reopen", path, FILE_READ_ATTRIBUTES);
    if (!file) return FALSE;
    basic("metadata.reopened", file, FALSE);
    standard("metadata.reopened_size", file);
    shut(file);
    return TRUE;
}

/* One line for each pair of opens, in both orders. Fields for each order: the
 * first open's status, then the second's status and status block. If the first
 * one failed, there is no second, and its fields are 0. */
static BOOLEAN run_sharing(void)
{
    static const WCHAR path[] = AT(L"sharing.bin");
    static const struct {
        const char *Key;
        struct { ACCESS_MASK Access; ULONG Share; } Open[2];
    } cases[] = {
        {"sharing.read_none.read_all", {{FILE_READ_DATA, 0}, {FILE_READ_DATA, SHARE_ALL}}},
        {"sharing.read_read.read_read", {{FILE_READ_DATA, FILE_SHARE_READ}, {FILE_READ_DATA, FILE_SHARE_READ}}},
        {"sharing.read_read.write_all", {{FILE_READ_DATA, FILE_SHARE_READ}, {FILE_WRITE_DATA, SHARE_ALL}}},
        {"sharing.read_rw.write_read", {{FILE_READ_DATA, SHARE_RW}, {FILE_WRITE_DATA, FILE_SHARE_READ}}},
        {"sharing.write_write.read_all", {{FILE_WRITE_DATA, FILE_SHARE_WRITE}, {FILE_READ_DATA, SHARE_ALL}}},
        {"sharing.read_rw.delete_all", {{FILE_READ_DATA, SHARE_RW}, {DELETE, SHARE_ALL}}},
        {"sharing.read_all.delete_read", {{FILE_READ_DATA, SHARE_ALL}, {DELETE, FILE_SHARE_READ}}},
        {"sharing.attributes_none.write_none", {{FILE_READ_ATTRIBUTES, 0}, {FILE_WRITE_DATA, 0}}},
    };
    HANDLE file = create("sharing.create", path);
    if (!file) return FALSE;
    shut(file);
    for (ULONG i = 0; i < ARRAYSIZE(cases); ++i) {
        ULONG64 fields[8] = {0};
        for (ULONG order = 0; order < 2; ++order) {
            ULONG64 *field = fields + 4 * order;
            HANDLE first, second = NULL;
            field[0] = (ULONG)try_open(&first, path, cases[i].Open[order].Access, cases[i].Open[order].Share,
                                       FILE_OPEN, AS_FILE);
            if (first) {
                field[1] = (ULONG)try_open(&second, path, cases[i].Open[!order].Access, cases[i].Open[!order].Share,
                                           FILE_OPEN, AS_FILE);
                field[2] = (ULONG)io.Status;
                field[3] = io.Information;
            }
            shut(second);
            shut(first);
        }
        emit("COWDIFF ", cases[i].Key, fields, ARRAYSIZE(fields));
    }
    return TRUE;
}

static BOOLEAN run_deletion(void)
{
    static const WCHAR path[] = AT(L"deletion.bin"), closing[] = AT(L"deletion-close.bin");
    HANDLE file = create("deletion.create", path);
    if (!file) return FALSE;
    write_at("deletion.write", file, 0, body, PATCH);
    HANDLE other = reopen("deletion.open_other", path, CAN_READ);
    set_delete("deletion.set", file, TRUE);
    standard("deletion.set_standard", file);
    set_delete("deletion.clear", file, FALSE);
    shut(reopen("deletion.cleared_open", path, CAN_READ));
    set_delete("deletion.set_again", file, TRUE);
    shut(reopen("deletion.pending_open", path, CAN_READ));
    shut(create("deletion.pending_create", path));
    shut(file);
    if (other) { /* The name stays until the last handle closes. */
        standard("deletion.other_standard", other);
        read_at("deletion.other_read", other, 0, 64);
        shut(reopen("deletion.other_pending_open", path, CAN_READ));
        shut(other);
    }
    shut(reopen("deletion.final_open", path, CAN_READ));
    shut(create("deletion.recreate", path));

    file = open("deletion.on_close_create", closing, CAN_READ | CAN_WRITE | DELETE, SHARE_ALL, FILE_CREATE,
                AS_FILE | FILE_DELETE_ON_CLOSE);
    if (!file) return FALSE;
    other = reopen("deletion.on_close_other", closing, CAN_READ);
    standard("deletion.on_close_standard", file);
    shut(file);
    if (other) {
        standard("deletion.on_close_other_standard", other);
        shut(reopen("deletion.on_close_pending_open", closing, CAN_READ));
        shut(other);
    }
    shut(reopen("deletion.on_close_final_open", closing, CAN_READ));
    return TRUE;
}

static NTSTATUS make_link(const char *key, HANDLE file, const WCHAR *path)
{
    static union {
        FILE_LINK_INFORMATION Info;
        UCHAR Bytes[sizeof(FILE_LINK_INFORMATION) + PATH_CHARS * sizeof(WCHAR)];
    } buffer;
    path = locate(path);
    ULONG length = length_of(path);
    buffer.Info.ReplaceIfExists = FALSE;
    buffer.Info.RootDirectory = NULL;
    buffer.Info.FileNameLength = length * sizeof(WCHAR);
    for (ULONG i = 0; i < length; ++i) buffer.Info.FileName[i] = path[i];
    return set(key, file, &buffer, FIELD_OFFSET(FILE_LINK_INFORMATION, FileName) + buffer.Info.FileNameLength,
               FileLinkInformation);
}

static BOOLEAN run_link(void)
{
    static const WCHAR path[] = AT(L"link.bin"), alias[] = AT(L"link-alias.bin");
    HANDLE file = create("link.create", path), other = NULL;
    BOOLEAN done = FALSE;
    if (!file) return FALSE;
    write_at("link.write", file, 0, body, PART);
    LONG64 id = identity("link.id", file, 0);
    if (!NT_SUCCESS(make_link("link.make", file, alias))) goto out;
    make_link("link.make_exists", file, alias);
    standard("link.standard", file);
    other = reopen("link.open_alias", alias, CAN_READ | CAN_WRITE);
    if (!other) goto out;
    identity("link.alias_id", other, id);
    standard("link.alias_standard", other);
    read_at("link.alias_read", other, 0, PART);
    write_at("link.alias_write", other, 100, body, PATCH);
    read_at("link.read", file, 0, PART);
    shut(other);
    other = NULL;

    set_delete("link.delete", file, TRUE);
    shut(file);
    file = NULL;
    shut(reopen("link.deleted_open", path, CAN_READ));
    other = reopen("link.survivor_open", alias, CAN_READ);
    if (!other) goto out;
    identity("link.survivor_id", other, id);
    standard("link.survivor_standard", other);
    read_at("link.survivor_read", other, 0, PART);
    done = TRUE;
out:
    shut(other);
    shut(file);
    return done;
}

/* A line for the call, then one for each stream: name digest, name bytes, size. */
static void list_streams(const char *key, HANDLE file, const char *const entries[], ULONG limit)
{
    static union {
        FILE_STREAM_INFORMATION Info;
        UCHAR Bytes[1024];
    } buffer;
    const ULONG fixed = FIELD_OFFSET(FILE_STREAM_INFORMATION, StreamName);
    ULONG_PTR at = 0;
    if (!NT_SUCCESS(NATIVE(key, NtQueryInformationFile(file, fresh(), &buffer, sizeof(buffer),
                                                       FileStreamInformation)))) return;
    ULONG_PTR size = io.Information <= sizeof(buffer) ? io.Information : 0;
    for (ULONG i = 0; i < limit && at + fixed <= size; ++i) {
        const FILE_STREAM_INFORMATION *info = (const void *)(buffer.Bytes + at);
        if (info->StreamNameLength > size - at - fixed) break;
        SAY(entries[i], digest(buffer.Bytes + at + fixed, info->StreamNameLength), info->StreamNameLength,
            info->StreamSize.QuadPart);
        if (!info->NextEntryOffset) break;
        at += info->NextEntryOffset;
    }
}

static BOOLEAN run_stream(void)
{
    static const WCHAR path[] = AT(L"stream.bin"), named[] = AT(L"stream.bin:alpha");
    static const char *const before[] = {"stream.list.0", "stream.list.1", "stream.list.2"};
    static const char *const after[] = {"stream.final_list.0", "stream.final_list.1", "stream.final_list.2"};
    HANDLE file = create("stream.create", path);
    if (!file) return FALSE;
    write_at("stream.write", file, 0, body, PART);
    LONG64 id = identity("stream.id", file, 0);
    shut(reopen("stream.named_missing", named, CAN_READ));
    HANDLE other = create("stream.named_create", named);
    if (other) {
        write_at("stream.named_write", other, 0, body + 1000, 777);
        identity("stream.named_id", other, id);
        standard("stream.named_standard", other);
        read_at("stream.named_read", other, 0, PART);
        standard("stream.standard", file);
        read_at("stream.read", file, 0, PART);
        list_streams("stream.list", file, before, ARRAYSIZE(before));
        set_delete("stream.named_delete", other, TRUE);
        shut(other);
        shut(reopen("stream.named_deleted_open", named, CAN_READ));
        list_streams("stream.final_list", file, after, ARRAYSIZE(after));
        read_at("stream.final_read", file, 0, PART);
    }
    shut(file);
    return other != NULL;
}

/* PATCH bytes at an offset, and never waiting for them. */
static NTSTATUS lock(const char *key, HANDLE file, LONG64 at, BOOLEAN exclusive)
{
    LARGE_INTEGER offset = {.QuadPart = at}, length = {.QuadPart = PATCH};
    return NATIVE(key, nt.LockFile(file, NULL, NULL, NULL, fresh(), &offset, &length, 0, TRUE, exclusive));
}

static NTSTATUS unlock(const char *key, HANDLE file, LONG64 at)
{
    LARGE_INTEGER offset = {.QuadPart = at}, length = {.QuadPart = PATCH};
    return NATIVE(key, nt.UnlockFile(file, fresh(), &offset, &length, 0));
}

static BOOLEAN run_lock(void)
{
    static const WCHAR path[] = AT(L"lock.bin");
    if (!nt.LockFile || !nt.UnlockFile) return FALSE;
    HANDLE file = create("lock.create", path), other = NULL;
    BOOLEAN done = FALSE;
    if (!file) return FALSE;
    write_at("lock.write", file, 0, body, 256);
    other = reopen("lock.open_other", path, CAN_READ | CAN_WRITE);
    if (!other || !NT_SUCCESS(lock("lock.exclusive", file, 0, TRUE))) goto out;
    lock("lock.other_conflict", other, 8, TRUE);
    lock("lock.other_shared_conflict", other, 8, FALSE);
    read_at("lock.other_read", other, 0, PATCH);
    write_at("lock.other_write", other, 0, body, PATCH);
    read_at("lock.other_read_outside", other, PATCH, PATCH);
    read_at("lock.owner_read", file, 0, PATCH);
    unlock("lock.other_unlock", other, 0);
    unlock("lock.unlock", file, 0);
    unlock("lock.unlock_again", file, 0);
    read_at("lock.released_read", other, 0, PATCH);

    lock("lock.other_exclusive", other, 0, TRUE);
    lock("lock.owner_conflict", file, 0, TRUE);
    shut(other); /* This releases its lock. */
    lock("lock.after_close", file, 0, TRUE);
    unlock("lock.after_close_unlock", file, 0);

    other = reopen("lock.reopen_other", path, CAN_READ | CAN_WRITE);
    if (!other) goto out;
    lock("lock.shared", file, 0, FALSE);
    lock("lock.other_shared", other, 0, FALSE);
    write_at("lock.shared_write", file, 0, body, PATCH);
    done = TRUE;
out:
    shut(other);
    shut(file);
    return done;
}

/* Static, because a request that is never completed may still write to them. */
static IO_STATUS_BLOCK notify_io;
static union {
    FILE_NOTIFY_INFORMATION Info;
    UCHAR Bytes[512];
} changes;

/* The status block belongs to the request until it completes, so only the
 * status is printed. */
static NTSTATUS notify_arm(const char *key, HANDLE directory, HANDLE event)
{
    notify_io.Status = (NTSTATUS)0xdeadbeef;
    notify_io.Information = ~(ULONG_PTR)0;
    NTSTATUS status = nt.NotifyDirectory(directory, event, NULL, NULL, &notify_io, &changes, sizeof(changes),
                                         FILE_NOTIFY_CHANGE_FILE_NAME, FALSE);
    SAY(key, (ULONG)status);
    return status;
}

static BOOLEAN notify_wait(const char *key, HANDLE event, LONG milliseconds)
{
    LARGE_INTEGER timeout = {.QuadPart = -10000LL * milliseconds};
    NTSTATUS status = NtWaitForSingleObject(event, FALSE, &timeout);
    SAY(key, (ULONG)status);
    return status == STATUS_SUCCESS;
}

/* An event that the caller may wait for but not set must be refused, without a
 * write to the status block or the buffer. The directory, status block and buffer
 * are this request's own, in case it is accepted and never completes. */
static BOOLEAN notify_denied(void)
{
    static IO_STATUS_BLOCK block;
    static union {
        FILE_NOTIFY_INFORMATION Info;
        UCHAR Bytes[512];
    } buffer;
    HANDLE event = NULL;
    BOOLEAN done = FALSE, intact = TRUE;
    HANDLE directory = open("notify.denied_create", AT(L"notify-denied"), FILE_LIST_DIRECTORY, SHARE_ALL,
                            FILE_CREATE, FILE_DIRECTORY_FILE);
    if (!directory) return FALSE;
    NTSTATUS status = nt.NewEvent(&event, SYNCHRONIZE, NULL, 0 /* NotificationEvent */, FALSE);
    SAY("notify.denied_event", (ULONG)status);
    if (!NT_SUCCESS(status)) {
        event = NULL;
        goto out;
    }
    block.Status = (NTSTATUS)0xdeadbeef;
    block.Information = ~(ULONG_PTR)0;
    for (ULONG i = 0; i < sizeof(buffer); ++i) buffer.Bytes[i] = GUARD;
    status = nt.NotifyDirectory(directory, event, NULL, NULL, &block, &buffer, sizeof(buffer),
                                FILE_NOTIFY_CHANGE_FILE_NAME, FALSE);
    SAY("notify.denied_arm", (ULONG)status);
    if (status == STATUS_PENDING) {
        NATIVE("notify.denied_cancel", nt.CancelIo(directory, fresh()));
        /* Until it completes, the block and the buffer are not ours to read. */
        if (!notify_wait("notify.denied_cancel_wait", event, 5000)) goto out;
    }
    /* The status block, and whether the whole buffer is unchanged. */
    for (ULONG i = 0; i < sizeof(buffer); ++i)
        if (((volatile UCHAR *)buffer.Bytes)[i] != GUARD) intact = FALSE;
    SAY("notify.denied_result", (ULONG)((volatile IO_STATUS_BLOCK *)&block)->Status,
        ((volatile IO_STATUS_BLOCK *)&block)->Information, intact);
    done = TRUE;
out:
    shut(directory);
    shut(event);
    return done;
}

static BOOLEAN run_notify(void)
{
    const ULONG fixed = FIELD_OFFSET(FILE_NOTIFY_INFORMATION, FileName);
    HANDLE event = NULL;
    BOOLEAN done = FALSE;
    if (!nt.NewEvent || !nt.NotifyDirectory || !nt.CancelIo) return FALSE;
    /* Asynchronous: a synchronous handle would wait inside the request. */
    HANDLE directory = open("notify.create", AT(L"notify"), FILE_LIST_DIRECTORY, SHARE_ALL, FILE_CREATE,
                            FILE_DIRECTORY_FILE);
    if (!directory) return FALSE;
    NTSTATUS status = nt.NewEvent(&event, EVENT_ALL_ACCESS, NULL, 0 /* NotificationEvent */, FALSE);
    SAY("notify.event", (ULONG)status);
    if (!NT_SUCCESS(status)) {
        shut(directory);
        return FALSE;
    }
    if (!NT_SUCCESS(notify_arm("notify.arm", directory, event))) goto out;

    shut(create("notify.child", AT(L"notify\\child.bin")));
    if (notify_wait("notify.wait", event, 5000)) {
        /* The first record: action, name digest and name bytes. */
        BOOLEAN valid = notify_io.Information >= fixed && notify_io.Information <= sizeof(changes) &&
                        changes.Info.FileNameLength <= notify_io.Information - fixed;
        ULONG bytes = valid ? changes.Info.FileNameLength : 0;
        SAY("notify.result", (ULONG)notify_io.Status, notify_io.Information, valid ? changes.Info.Action : 0,
            digest(changes.Bytes + fixed, bytes), bytes);
        if (!NT_SUCCESS(notify_arm("notify.rearm", directory, event))) goto out;
        notify_wait("notify.idle", event, 100);
    }
    NATIVE("notify.cancel", nt.CancelIo(directory, fresh()));
    done = notify_wait("notify.cancel_wait", event, 5000);
    if (done) SAY("notify.cancelled", (ULONG)notify_io.Status, notify_io.Information);
out:
    /* Closing the directory ends a request that ignored the cancel. */
    shut(directory);
    shut(event);
    return notify_denied() && done; /* It runs whatever happened above. */
}

static BOOLEAN run_sparse(void)
{
    const LONG64 distant = 0x100001000; /* 4 GiB + 4 KiB */
    FILE_BASIC_INFORMATION info = {0};
    if (!nt.FsControl) return FALSE;
    HANDLE file = create("sparse.create", AT(L"sparse.bin"));
    BOOLEAN done = FALSE;
    if (!file) return FALSE;
    NTSTATUS status = NATIVE("sparse.set", nt.FsControl(file, NULL, NULL, NULL, fresh(), FSCTL_SET_SPARSE, NULL, 0,
                                                        NULL, 0));
    /* Only the attributes: the times depend on the clock's tick here. */
    NATIVE("sparse.attributes", NtQueryInformationFile(file, fresh(), &info, sizeof(info), FileBasicInformation),
           info.FileAttributes);
    /* Without a sparse file, the distant write could allocate all of its 4 GiB. */
    if (!NT_SUCCESS(status) || !(info.FileAttributes & FILE_ATTRIBUTE_SPARSE_FILE)) goto out;
    if (!NT_SUCCESS(write_at("sparse.write", file, distant, body, PATCH))) goto out;
    standard("sparse.standard", file);
    read_at("sparse.read_start", file, 0, 4096);
    read_at("sparse.read_4gib", file, 0xfffffff8, 64);
    read_at("sparse.read_boundary", file, distant - 8, 64);
    read_at("sparse.read_end", file, distant + PATCH, 64);
    set_size("sparse.extend", file, 0x180000000, FileEndOfFileInformation);
    standard("sparse.extended", file);
    read_at("sparse.read_extended", file, 0x180000000 - 8, 64);
    set_size("sparse.truncate", file, distant + 4, FileEndOfFileInformation);
    standard("sparse.truncated", file);
    read_at("sparse.read_truncated", file, distant - 8, 64);
    done = TRUE;
out:
    shut(file);
    return done;
}

static UCHAR *map(const char *key, HANDLE section)
{
    PVOID base = NULL;
    SIZE_T size = 0;
    NTSTATUS status = nt.MapView(section, SELF, &base, 0, 0, NULL, &size, 2 /* ViewUnmap */, 0,
                                 PAGE_READWRITE);
    SAY(key, (ULONG)status, size);
    if (!NT_SUCCESS(status)) return NULL;
    if (size >= BODY_SIZE) return base;
    nt.UnmapView(SELF, base);
    return NULL;
}

static void unmap(const char *key, UCHAR *view)
{
    if (view) SAY(key, (ULONG)nt.UnmapView(SELF, view));
}

static void store(UCHAR *view, UCHAR value)
{
    for (ULONG i = 0; i < PATCH; ++i) ((volatile UCHAR *)view)[i] = (UCHAR)(value + i);
}

/* Last, because a fault in a view ends the program. */
static BOOLEAN run_mapping(void)
{
    static const WCHAR path[] = AT(L"mapping.bin");
    HANDLE section = NULL, other;
    UCHAR *one = NULL, *two = NULL;
    BOOLEAN done = FALSE;
    if (!nt.CreateSection || !nt.MapView || !nt.UnmapView || !nt.FlushMemory || !nt.FlushFile) return FALSE;
    HANDLE file = create("mapping.create", path);
    if (!file) return FALSE;
    if (!NT_SUCCESS(write_at("mapping.write", file, 0, body, BODY_SIZE))) goto out;
    NTSTATUS status = nt.CreateSection(&section, SECTION_QUERY | SECTION_MAP_READ | SECTION_MAP_WRITE, NULL, NULL,
                                       PAGE_READWRITE, SEC_COMMIT, file);
    SAY("mapping.section", (ULONG)status);
    if (!NT_SUCCESS(status)) {
        section = NULL;
        goto out;
    }
    one = map("mapping.map_one", section);
    two = map("mapping.map_two", section);
    if (!one || !two) goto out;
    SAY("mapping.views", digest(one, BODY_SIZE), digest(two, BODY_SIZE));

    /* File to views. */
    write_at("mapping.file_write", file, 100, body + 1000, PATCH);
    SAY("mapping.file_to_views", digest(one + 100, PATCH), digest(two + 100, PATCH));
    /* Each view to the other and to the file, before any flush. */
    store(one + 4200, 0x10);
    SAY("mapping.one_to_two", digest(two + 4200, PATCH));
    read_at("mapping.one_to_file", file, 4200, PATCH);
    store(two + 8000, 0x40);
    SAY("mapping.two_to_one", digest(one + 8000, PATCH));
    read_at("mapping.two_to_file", file, 8000, PATCH);

    /* Information counts the pages that the lazy writer had not reached yet, so
     * leave it out. */
    PVOID base = one;
    SIZE_T size = BODY_SIZE;
    status = nt.FlushMemory(SELF, &base, &size, fresh());
    SAY("mapping.flush_view", (ULONG)status, (ULONG)io.Status);
    NATIVE("mapping.flush_file", nt.FlushFile(file, fresh()));
    other = reopen("mapping.flushed_open", path, CAN_READ);
    if (other) read_at("mapping.flushed_read", other, 0, BODY_SIZE);
    shut(other);
    set_size("mapping.truncate_mapped", file, 0, FileEndOfFileInformation); /* No view is touched after this. */
    done = TRUE;
out:
    unmap("mapping.unmap_one", one);
    unmap("mapping.unmap_two", two);
    shut(section);
    shut(file);
    if (done) {
        file = reopen("mapping.final_open", path, CAN_READ | CAN_WRITE);
        if (file) {
            read_at("mapping.final_read", file, 0, BODY_SIZE);
            set_size("mapping.final_truncate", file, 0, FileEndOfFileInformation);
        }
        shut(file);
    }
    return done;
}

/* ---- Entry ---- */

/* Volatile: read from the image, so that its relocations matter. */
static const volatile struct {
    const char *Key;
    BOOLEAN (*Run)(void);
} categories[] = {
    {"disposition.done", run_disposition},
    {"win32.done", run_win32},
    {"eof.done", run_eof},
    {"metadata.done", run_metadata},
    {"sharing.done", run_sharing},
    {"deletion.done", run_deletion},
    {"link.done", run_link},
    {"stream.done", run_stream},
    {"lock.done", run_lock},
    {"notify.done", run_notify},
    {"sparse.done", run_sparse},
    {"mapping.done", run_mapping},
};

/* A line for each service: is it exported? */
static void find_services(void)
{
    HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
#define FIND(member, name) \
    nt.member = ntdll ? (void *)GetProcAddress(ntdll, name) : NULL; \
    SAY("api." name, nt.member != NULL)
    FIND(NewEvent, "NtCreateEvent");
    FIND(CreateSection, "NtCreateSection");
    FIND(MapView, "NtMapViewOfSection");
    FIND(UnmapView, "NtUnmapViewOfSection");
    FIND(FlushMemory, "NtFlushVirtualMemory");
    FIND(FlushFile, "NtFlushBuffersFile");
    FIND(LockFile, "NtLockFile");
    FIND(UnlockFile, "NtUnlockFile");
    FIND(NotifyDirectory, "NtNotifyChangeDirectoryFile");
    FIND(CancelIo, "NtCancelIoFile");
    FIND(FsControl, "NtFsControlFile");
#undef FIND
}

static void show_volume(HANDLE root)
{
    union {
        FILE_FS_ATTRIBUTE_INFORMATION Info;
        UCHAR Bytes[64];
    } buffer;
    ULONG64 name[8] = {0};
    ULONG count = 0;
    if (!NT_SUCCESS(NtQueryVolumeInformationFile(root, fresh(), &buffer, sizeof(buffer),
                                                 FileFsAttributeInformation))) return;
    const WCHAR *text = (const void *)(buffer.Bytes + FIELD_OFFSET(FILE_FS_ATTRIBUTE_INFORMATION, FileSystemName));
    for (; count < ARRAYSIZE(name) && count < buffer.Info.FileSystemNameLength / sizeof(WCHAR); ++count)
        name[count] = text[count];
    emit("COWINFO ", "volume", name, count);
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
static BOOLEAN is_word(const WCHAR *text, const WCHAR *word)
{
    while (*word)
        if (*text++ != *word++) return FALSE;
    while (is_blank(*text)) ++text;
    return !*text;
}

/* It must look like "C:\name", which rules out shares, device paths and drive
 * roots. The services are looked up here, so that the engine needs neither. */
static BOOLEAN use_current_directory(void)
{
    HMODULE kernel32 = GetModuleHandleW(L"kernel32.dll");
    if (!kernel32) return FALSE;
    DWORD (WINAPI *get_directory)(DWORD, WCHAR *) = (void *)GetProcAddress(kernel32, "GetCurrentDirectoryW");
    UINT (WINAPI *get_drive_type)(const WCHAR *) = (void *)GetProcAddress(kernel32, "GetDriveTypeW");
    if (!get_directory || !get_drive_type) return FALSE;

    DWORD length = get_directory(ARRAYSIZE(local), local);
    if (length < 4 || length >= ARRAYSIZE(local)) return FALSE;
    WCHAR letter = local[0] | 0x20;
    if (letter < L'a' || letter > L'z' || local[1] != L':' || local[2] != L'\\') return FALSE;
    if (local[length - 1] == L'\\') return FALSE;
    const WCHAR drive[] = {local[0], L':', L'\\', 0};
    return get_drive_type(drive) == DRIVE_FIXED;
}

/* Exits with 0 after a complete transcript, 1 without a fresh directory, or 2
 * for bad arguments. */
__attribute__((noreturn)) void CowOracleEntry(void)
{
    const WCHAR *text = arguments();
    if (*text && !(is_word(text, L"--local") && use_current_directory())) ExitProcess(2);

    output = GetStdHandle(STD_OUTPUT_HANDLE);
    for (ULONG i = 0; i < BODY_SIZE; ++i) body[i] = (UCHAR)(i * 197 ^ (i >> 8) * 31 ^ 0x31);

    HANDLE root = open("root.create", ROOT, FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES, SHARE_ALL, FILE_CREATE,
                       AS_DIRECTORY);
    if (root) {
        show_volume(root);
        shut(root);
        find_services();
        for (ULONG i = 0; i < ARRAYSIZE(categories); ++i) {
            BOOLEAN done = categories[i].Run();
            SAY(categories[i].Key, done);
        }
    }
    emit("COWDIFF ", "END", NULL, 0);
    ExitProcess(root ? 0 : 1);
}
