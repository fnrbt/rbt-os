// winmm.dll: read-only RIFF access to files and caller memory, as comctl32's animation control uses it.
//
// The F# side parses chunks; this file is the Win32 side: handles, positions and bounded windows of
// the data. There are no custom I/O procedures and no writes. Independent of the audio device.
//
// A handle encodes a slot and the slot's key, so it is checked without being dereferenced. A call
// claims the slot by setting Busy in its key. A handle in use by another thread is refused like an
// invalid one, so a racing close fails instead of freeing what the other call is using.
#define WIN32_LEAN_AND_MEAN
#include <limits.h>
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <mmsystem.h>

enum {
    MaxStreams = 64,
    HeaderBytes = 12, // Chunk id, size, and the type of a RIFF or LIST.
    Busy = 1, Open = 2, Generation = 4, // Slot key: two flags below a count of the slot's uses.
};
_Static_assert(sizeof(HMMIO) == 8, "handles hold a 64-bit key");
_Static_assert(sizeof(MMCKINFO) == 20 && offsetof(MMCKINFO, cksize) == 4 && offsetof(MMCKINFO, fccType) == 8 &&
               offsetof(MMCKINFO, dwDataOffset) == 12 && offsetof(MMCKINFO, dwFlags) == 16, "F# MMCKINFO layout");

int64_t WINAPI MmioChunkEnd(int64_t chunk, int64_t limit);
int64_t WINAPI MmioFind(int64_t window, int64_t count, int64_t start, int64_t limit, int64_t wanted, int64_t result);

// Whoever set Busy owns all but the key. Offsets and sizes are at most LONG_MAX.
static struct Stream {
    uint64_t key;
    const char *memory; // The caller's data, or NULL for a file.
    HANDLE file;
    int64_t size, position;
    // Bytes [start, start + count) of the file. Without MMIO_ALLOCBUF, `buffer` is `header`.
    char *buffer;
    int64_t capacity, start, count;
    char header[HeaderBytes];
} streams[MaxStreams];

// --- handles ----------------------------------------------------------------

static BOOL claim_key(struct Stream *stream, uint64_t key)
{
    return __atomic_compare_exchange_n(&stream->key, &key, key | Busy, FALSE, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED);
}

static struct Stream *claim(HMMIO handle)
{
    uint64_t value = (uint64_t)handle, key = value / MaxStreams;
    struct Stream *stream = &streams[value % MaxStreams];
    return (key & (Open | Busy)) == Open && claim_key(stream, key) ? stream : NULL;
}

static struct Stream *claim_free(void)
{
    for (int i = 0; i < MaxStreams; ++i) {
        uint64_t key = __atomic_load_n(&streams[i].key, __ATOMIC_RELAXED);
        if (!(key & (Open | Busy)) && claim_key(&streams[i], key)) return &streams[i];
    }
    return NULL;
}

static void release(struct Stream *stream)
{
    uint64_t key = __atomic_load_n(&stream->key, __ATOMIC_RELAXED);
    __atomic_store_n(&stream->key, key & ~(uint64_t)Busy, __ATOMIC_RELEASE);
}

// --- data -------------------------------------------------------------------

// Read exactly `bytes` of the file. The range is within its size, so less means it was truncated.
static BOOL load(struct Stream *stream, int64_t offset, char *target, int64_t bytes)
{
    if (SetFilePointer(stream->file, (LONG)offset, NULL, FILE_BEGIN) != (DWORD)offset) return FALSE;
    while (bytes) {
        DWORD got = 0;
        if (!ReadFile(stream->file, target, (DWORD)bytes, &got, NULL) || !got) return FALSE;
        target += got;
        bytes -= got;
    }
    return TRUE;
}

// Point `window` at the data from `offset` on. Returns the bytes there, at least `need`, or -1 if
// reading fails. `need` must be within both the stream and the buffer's capacity.
static int64_t view(struct Stream *stream, int64_t offset, int64_t need, const char **window)
{
    int64_t left = stream->size - offset;
    if (stream->memory) {
        *window = stream->memory + offset;
        return left;
    }
    int64_t skip = offset - stream->start;
    if (skip < 0 || stream->count - skip < need) {
        int64_t count = left < stream->capacity ? left : stream->capacity;
        stream->count = 0; // A failed read leaves the buffer undefined.
        if (!load(stream, offset, stream->buffer, count)) return -1;
        stream->start = offset;
        stream->count = count;
        skip = 0;
    }
    *window = stream->buffer + skip;
    return stream->count - skip;
}

// --- open and close ---------------------------------------------------------

static UINT open_error(DWORD error)
{
    switch (error) {
    case ERROR_FILE_NOT_FOUND: return MMIOERR_FILENOTFOUND;
    case ERROR_PATH_NOT_FOUND: return MMIOERR_PATHNOTFOUND;
    case ERROR_ACCESS_DENIED: return MMIOERR_ACCESSDENIED;
    case ERROR_SHARING_VIOLATION: return MMIOERR_SHARINGVIOLATION;
    case ERROR_TOO_MANY_OPEN_FILES: return MMIOERR_TOOMANYOPENFILES;
    default: return MMIOERR_CANNOTOPEN;
    }
}

static UINT open_memory(struct Stream *stream, const MMIOINFO *info, DWORD flags)
{
    if (flags != MMIO_READ) return MMSYSERR_INVALFLAG;
    if (!info->pchBuffer || info->cchBuffer < 0) return MMSYSERR_INVALPARAM;
    stream->memory = (const char *)info->pchBuffer;
    stream->file = NULL;
    stream->size = info->cchBuffer;
    return MMSYSERR_NOERROR;
}

static UINT open_file(struct Stream *stream, LPCWSTR path, DWORD flags)
{
    DWORD share, high = 0;
    if (flags & ~(DWORD)(MMIO_ALLOCBUF | MMIO_SHAREMODE)) return MMSYSERR_INVALFLAG;
    switch (flags & MMIO_SHAREMODE) {
    case MMIO_COMPAT:
    case MMIO_DENYNONE: share = FILE_SHARE_READ | FILE_SHARE_WRITE; break;
    case MMIO_DENYWRITE: share = FILE_SHARE_READ; break;
    case MMIO_DENYREAD: share = FILE_SHARE_WRITE; break;
    case MMIO_EXCLUSIVE: share = 0; break;
    default: return MMSYSERR_INVALFLAG;
    }
    HANDLE file = CreateFileW(path, GENERIC_READ, share, NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (file == INVALID_HANDLE_VALUE) return open_error(GetLastError());

    UINT error = MMIOERR_CANNOTOPEN;
    DWORD size = GetFileSize(file, &high);
    if (high || size > LONG_MAX) goto close_file; // Includes INVALID_FILE_SIZE.
    stream->buffer = stream->header;
    stream->capacity = HeaderBytes;
    if (flags & MMIO_ALLOCBUF) {
        error = MMIOERR_OUTOFMEMORY;
        stream->buffer = HeapAlloc(GetProcessHeap(), 0, MMIO_DEFAULTBUFFER);
        if (!stream->buffer) goto close_file;
        stream->capacity = MMIO_DEFAULTBUFFER;
    }
    stream->memory = NULL;
    stream->file = file;
    stream->size = size;
    stream->start = stream->count = 0;
    return MMSYSERR_NOERROR;

close_file:
    CloseHandle(file);
    return error;
}

static UINT open_stream(struct Stream *stream, LPCWSTR path, const MMIOINFO *info, DWORD flags)
{
    if (info && info->pIOProc) return MMSYSERR_INVALPARAM;
    if (info && info->fccIOProc == FOURCC_MEM) return path ? MMSYSERR_INVALPARAM : open_memory(stream, info, flags);
    // A caller's buffer for a file is not supported.
    if (!path || (info && (info->fccIOProc || info->pchBuffer || info->cchBuffer))) return MMSYSERR_INVALPARAM;
    return open_file(stream, path, flags);
}

HMMIO WINAPI mmioOpenW(LPWSTR path, LPMMIOINFO info, DWORD flags)
{
    HMMIO handle = NULL;
    UINT error = MMIOERR_TOOMANYOPENFILES;
    struct Stream *stream = claim_free();
    if (stream) {
        error = open_stream(stream, path, info, flags);
        if (error == MMSYSERR_NOERROR) {
            uint64_t key = (__atomic_load_n(&stream->key, __ATOMIC_RELAXED) + Generation) | Open; // Still busy.
            stream->position = 0;
            __atomic_store_n(&stream->key, key, __ATOMIC_RELAXED);
            handle = (HMMIO)((key & ~(uint64_t)Busy) * MaxStreams + (uint64_t)(stream - streams));
        }
        release(stream);
    }
    if (info) info->wErrorRet = error;
    return handle;
}

MMRESULT WINAPI mmioClose(HMMIO handle, UINT flags)
{
    if (flags) return MMSYSERR_INVALFLAG;
    struct Stream *stream = claim(handle);
    if (!stream) return MMSYSERR_INVALHANDLE;
    MMRESULT result = MMSYSERR_NOERROR;
    if (!stream->memory) {
        if (!CloseHandle(stream->file)) result = MMIOERR_CANNOTCLOSE; // The stream is gone regardless.
        if (stream->buffer != stream->header) HeapFree(GetProcessHeap(), 0, stream->buffer);
    }
    // Only now may the slot be reused. The next open changes the generation.
    uint64_t key = __atomic_load_n(&stream->key, __ATOMIC_RELAXED);
    __atomic_store_n(&stream->key, key & ~(uint64_t)(Open | Busy), __ATOMIC_RELEASE);
    return result;
}

// --- position and data ------------------------------------------------------

LONG WINAPI mmioRead(HMMIO handle, HPSTR target, LONG bytes)
{
    if (bytes < 0 || (bytes && !target)) return -1;
    struct Stream *stream = claim(handle);
    if (!stream) return -1;
    int64_t count = stream->size - stream->position;
    if (count > bytes) count = bytes;

    BOOL read = TRUE;
    BOOL direct = !stream->memory && (stream->buffer == stream->header || count >= stream->capacity);
    if (count && direct) {
        read = load(stream, stream->position, (char *)target, count);
    } else if (count) {
        const char *window;
        read = view(stream, stream->position, count, &window) >= 0;
        for (int64_t i = 0; read && i < count; ++i) target[i] = window[i];
    }
    if (read) stream->position += count;
    release(stream);
    return read ? (LONG)count : -1;
}

LONG WINAPI mmioSeek(HMMIO handle, LONG offset, int origin)
{
    struct Stream *stream = claim(handle);
    if (!stream) return -1;
    int64_t target = -1;
    switch (origin) {
    case SEEK_SET: target = offset; break;
    case SEEK_CUR: target = stream->position + offset; break;
    case SEEK_END: target = stream->size - offset; break; // As in Wine, the offset counts back from the end.
    }
    // Unlike Wine, positions past the end are refused.
    if (target < 0 || target > stream->size) target = -1;
    else stream->position = target;
    release(stream);
    return (LONG)target;
}

// --- chunks -----------------------------------------------------------------

static BOOL is_container(const MMCKINFO *chunk)
{
    return chunk->ckid == FOURCC_RIFF || chunk->ckid == FOURCC_LIST;
}

// Find a chunk from the current position on, among the children of `parent` if there is one.
static MMRESULT find(struct Stream *stream, const MMCKINFO *parent, uint64_t wanted, MMCKINFO *found)
{
    int64_t start = stream->position, limit = stream->size;
    if (parent) {
        if (!is_container(parent) || start < (int64_t)parent->dwDataOffset + 4) return MMIOERR_CHUNKNOTFOUND;
        limit = MmioChunkEnd((int64_t)parent, limit);
    }
    while (start < limit) {
        const char *window;
        int64_t left = limit - start;
        int64_t count = view(stream, start, left < HeaderBytes ? left : HeaderBytes, &window);
        if (count < 0) return MMIOERR_CANNOTREAD;
        if (count > left) count = left;
        int64_t next = MmioFind((int64_t)window, count, start, limit, (int64_t)wanted, (int64_t)found);
        if (!next) return MMSYSERR_NOERROR;
        if (next <= start) break; // Malformed: the position stays.
        if (next == limit) stream->position = limit; // No match: the position moves past the siblings.
        start = next; // Otherwise the search goes on beyond this window.
    }
    return MMIOERR_CHUNKNOTFOUND;
}

MMRESULT WINAPI mmioDescend(HMMIO handle, LPMMCKINFO chunk, const MMCKINFO *parent, UINT flags)
{
    uint64_t wanted = 0; // Id in the low half, type in the high half; zero matches any.
    if (!chunk) return MMSYSERR_INVALPARAM;
    switch (flags) {
    case 0: break; // `chunk` is output only.
    case MMIO_FINDCHUNK: wanted = chunk->ckid; break;
    case MMIO_FINDRIFF: wanted = (uint64_t)chunk->fccType << 32 | FOURCC_RIFF; break;
    case MMIO_FINDLIST: wanted = (uint64_t)chunk->fccType << 32 | FOURCC_LIST; break;
    default: return MMSYSERR_INVALFLAG;
    }
    struct Stream *stream = claim(handle);
    if (!stream) return MMSYSERR_INVALHANDLE;
    MMCKINFO found;
    MMRESULT result = find(stream, parent, wanted, &found);
    if (result == MMSYSERR_NOERROR) {
        stream->position = (int64_t)found.dwDataOffset + (is_container(&found) ? 4 : 0);
        *chunk = found;
    }
    release(stream);
    return result;
}

MMRESULT WINAPI mmioAscend(HMMIO handle, LPMMCKINFO chunk, UINT flags)
{
    if (flags) return MMSYSERR_INVALFLAG;
    if (!chunk) return MMSYSERR_INVALPARAM;
    if (chunk->dwFlags & MMIO_DIRTY) return MMIOERR_CANNOTWRITE; // Its size would have to be updated.
    struct Stream *stream = claim(handle);
    if (!stream) return MMSYSERR_INVALHANDLE;
    int64_t end = MmioChunkEnd((int64_t)chunk, stream->size);
    if (end >= 0) stream->position = end;
    release(stream);
    return end >= 0 ? MMSYSERR_NOERROR : MMIOERR_CANNOTSEEK;
}
