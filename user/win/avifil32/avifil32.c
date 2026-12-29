// avifil32.dll: reads the frames of uncompressed AVI files.
//
// Avi.fs validates a whole file and finds its frames. This file is the Win64 ABI, the file access and the
// ownership: a get-frame context keeps its stream, which keeps its file.
// Only the video stream is exposed, of 24 or 32-bit BI_RGB. There are no codecs, format conversions, writing or
// custom file handlers. The handles are opaque, and not COM objects: they have no vtables, so they are only for
// the functions here.
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <vfw.h>

enum { MaxFileBytes = 256 << 20 }; // The most that AviParse accepts.

// Offsets are from the start of the file.
struct Meta {
    uint32_t header, format; // Offsets of the video stream's strh and strf data
    uint32_t ordinal;        // Of the video stream, among all streams
    uint32_t frames, frameBytes;
    uint32_t name; // Offset of the NUL-terminated strn data, or 0
};
_Static_assert(sizeof(struct Meta) == 24 && offsetof(struct Meta, format) == 4 && offsetof(struct Meta, ordinal) == 8 &&
               offsetof(struct Meta, frames) == 12 && offsetof(struct Meta, frameBytes) == 16 &&
               offsetof(struct Meta, name) == 20, "Avi.fs metadata layout");

// Avi.fs. `offsets` is 0, or has room for the frame count that a call without it gave for the same bytes.
enum { ParseOk = 0, ParseUnsupported = 2 };
int64_t AviParse(int64_t bytes, int64_t length, int64_t meta, int64_t offsets);

// strh data. AVIStreamHeader in vfw.h differs: its RECT has 32-bit fields.
struct StreamHeader {
    DWORD type, handler, flags;
    WORD priority, language;
    DWORD initialFrames, scale, rate, start, length, suggestedBufferSize, quality, sampleSize;
    int16_t left, top, right, bottom;
};
_Static_assert(sizeof(struct StreamHeader) == 56 && offsetof(struct StreamHeader, initialFrames) == 16 &&
               offsetof(struct StreamHeader, left) == 48, "strh layout");
_Static_assert(sizeof(BITMAPINFOHEADER) == 40 && sizeof(AVISTREAMINFOA) == 140, "vfw.h layouts");

// The video stream of a file, and part of it. All references to the stream together hold one to the file.
struct Stream {
    _Atomic ULONG references;
    struct File *file;
};

// Immutable once open, except for the counts.
struct File {
    _Atomic ULONG references;
    HANDLE handle; // Kept open for its share mode.
    BYTE *bytes;
    uint32_t *offsets; // Of each frame's pixels
    struct Meta meta;
    struct Stream stream;
};

// `header` and `pixels` are the packed DIB given to the application, valid until the next frame.
struct Frame {
    struct Stream *stream;
    BITMAPINFOHEADER header;
    BYTE pixels[];
};
_Static_assert(offsetof(struct Frame, pixels) == offsetof(struct Frame, header) + sizeof(BITMAPINFOHEADER), "packed DIB");

static _Atomic(HANDLE) heap; // The process heap, once AVIFileInit has run.

// May be repeated, and by several threads at once: the handle is always the same.
void WINAPI AVIFileInit(void) { heap = GetProcessHeap(); }

// Applications may leave out AVIFileInit.
static void *allocate(size_t size)
{
    if (!heap) AVIFileInit();
    return HeapAlloc(heap, 0, size);
}

static void release(void *memory) { if (memory) HeapFree(heap, 0, memory); }

static struct StreamHeader read_header(const struct File *file)
{
    struct StreamHeader header;
    __builtin_memcpy(&header, file->bytes + file->meta.header, sizeof header); // May be unaligned.
    return header;
}

// The format of the frames as given out: with their size, and without a color table.
static BITMAPINFOHEADER read_format(const struct File *file)
{
    BITMAPINFOHEADER format;
    __builtin_memcpy(&format, file->bytes + file->meta.format, sizeof format);
    format.biSizeImage = file->meta.frameBytes;
    format.biClrUsed = format.biClrImportant = 0;
    return format;
}

// --- files --------------------------------------------------------------------

static HRESULT read_all(HANDLE handle, BYTE *bytes, DWORD size)
{
    for (DWORD done = 0; done < size;) {
        DWORD count = 0;
        if (!ReadFile(handle, bytes + done, size - done, &count, NULL) || !count) return AVIERR_FILEREAD;
        done += count;
    }
    return AVIERR_OK;
}

static HRESULT parse(struct File *file, DWORD size)
{
    const int64_t result = AviParse((int64_t)file->bytes, size, (int64_t)&file->meta, (int64_t)file->offsets);
    return result == ParseOk ? AVIERR_OK : result == ParseUnsupported ? AVIERR_UNSUPPORTED : AVIERR_BADFORMAT;
}

// On failure, the caller still frees what `file` has.
static HRESULT load(struct File *file)
{
    DWORD high = 0;
    const DWORD size = GetFileSize(file->handle, &high);
    if (size == INVALID_FILE_SIZE && !high) return AVIERR_FILEREAD;
    if (high || size > MaxFileBytes) return AVIERR_UNSUPPORTED;
    if (!size) return AVIERR_BADFORMAT;
    file->bytes = VirtualAlloc(NULL, size, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!file->bytes) return AVIERR_MEMORY;
    HRESULT hr = read_all(file->handle, file->bytes, size);
    if (SUCCEEDED(hr)) hr = parse(file, size);
    if (FAILED(hr)) return hr;
    file->offsets = allocate(file->meta.frames * sizeof *file->offsets);
    return file->offsets ? parse(file, size) : AVIERR_MEMORY;
}

static void free_file(struct File *file)
{
    if (file->bytes) VirtualFree(file->bytes, 0, MEM_RELEASE);
    release(file->offsets);
    CloseHandle(file->handle);
    release(file);
}

static ULONG release_file(struct File *file)
{
    const ULONG references = --file->references;
    if (!references) free_file(file);
    return references;
}

// The file is read whole, so later writes do not affect the frames. It stays open to keep out writers until it is
// freed, except with OF_SHARE_DENY_NONE. Modes that promise to keep out other readers are refused.
HRESULT WINAPI AVIFileOpenA(PAVIFILE *ppfile, LPCSTR szFile, UINT uMode, LPCLSID lpHandler)
{
    if (ppfile) *ppfile = NULL;
    if (!ppfile || !szFile) return AVIERR_BADPARAM;
    if (uMode != (OF_READ | OF_SHARE_COMPAT) && uMode != (OF_READ | OF_SHARE_DENY_WRITE) &&
        uMode != (OF_READ | OF_SHARE_DENY_NONE)) return AVIERR_BADFLAGS;
    if (lpHandler) return AVIERR_UNSUPPORTED;

    const DWORD share = uMode & OF_SHARE_DENY_NONE ? FILE_SHARE_READ | FILE_SHARE_WRITE : FILE_SHARE_READ;
    const HANDLE handle = CreateFileA(szFile, GENERIC_READ, share, NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (handle == INVALID_HANDLE_VALUE) return AVIERR_FILEOPEN;
    struct File *file = allocate(sizeof *file);
    if (!file) {
        CloseHandle(handle);
        return AVIERR_MEMORY;
    }
    *file = (struct File){.references = 1, .handle = handle, .stream = {.file = file}};
    const HRESULT hr = load(file);
    if (SUCCEEDED(hr)) *ppfile = (PAVIFILE)file;
    else free_file(file);
    return hr;
}

ULONG WINAPI AVIFileRelease(PAVIFILE pfile)
{
    return pfile ? release_file((struct File *)pfile) : 0;
}

// --- streams ------------------------------------------------------------------

static ULONG release_stream(struct Stream *stream)
{
    const ULONG references = --stream->references;
    if (!references) release_file(stream->file);
    return references;
}

// `lParam` counts streams of the type `fccType`, or all streams if that is 0. Each call gives the same handle, with
// a new reference.
HRESULT WINAPI AVIFileGetStream(PAVIFILE pfile, PAVISTREAM *ppavi, DWORD fccType, LONG lParam)
{
    if (ppavi) *ppavi = NULL;
    if (!pfile) return AVIERR_BADHANDLE;
    if (!ppavi || lParam < 0) return AVIERR_BADPARAM;
    struct File *file = (struct File *)pfile;
    const BOOL found = fccType == streamtypeVIDEO ? !lParam
                       : fccType == streamtypeANY && (DWORD)lParam == file->meta.ordinal;
    if (!found) return AVIERR_NODATA;

    if (++file->stream.references == 1) ++file->references;
    *ppavi = (PAVISTREAM)&file->stream;
    return AVIERR_OK;
}

ULONG WINAPI AVIStreamRelease(PAVISTREAM pavi)
{
    return pavi ? release_stream((struct Stream *)pavi) : 0;
}

HRESULT WINAPI AVIStreamInfoA(PAVISTREAM pavi, LPAVISTREAMINFOA psi, LONG lSize)
{
    if (!pavi) return AVIERR_BADHANDLE;
    if (!psi) return AVIERR_BADPARAM;
    if (lSize < (LONG)sizeof *psi) return AVIERR_BADSIZE;
    const struct File *file = ((struct Stream *)pavi)->file;
    const struct StreamHeader header = read_header(file);
    const BOOL unnamed = !header.handler || header.handler == mmioFOURCC('N', 'O', 'N', 'E');
    psi->fccType = header.type;
    psi->fccHandler = unnamed ? comptypeDIB : header.handler;
    psi->dwFlags = header.flags;
    psi->dwCaps = AVIFILECAPS_CANREAD;
    psi->wPriority = header.priority;
    psi->wLanguage = header.language;
    psi->dwScale = header.scale;
    psi->dwRate = header.rate;
    psi->dwStart = header.start;
    psi->dwLength = header.length;
    psi->dwInitialFrames = header.initialFrames;
    psi->dwSuggestedBufferSize = file->meta.frameBytes; // Writers may leave out the header's, or the row padding.
    psi->dwQuality = header.quality;
    psi->dwSampleSize = header.sampleSize;
    if (header.left < header.right && header.top < header.bottom)
        psi->rcFrame = (RECT){header.left, header.top, header.right, header.bottom};
    else {
        const BITMAPINFOHEADER format = read_format(file);
        const LONG height = format.biHeight < 0 ? -format.biHeight : format.biHeight; // Negative if top-down.
        psi->rcFrame = (RECT){0, 0, format.biWidth, height};
    }
    psi->dwEditCount = 0;
    psi->dwFormatChangeCount = 0;

    // Truncated if necessary. The rest is zeroed.
    const char *name = file->meta.name ? (const char *)file->bytes + file->meta.name : "";
    for (size_t i = 0; i < sizeof psi->szName; ++i) {
        psi->szName[i] = i < sizeof psi->szName - 1 ? *name : 0;
        if (*name) ++name;
    }
    return AVIERR_OK;
}

// --- frames -------------------------------------------------------------------

// Resolutions and biClrImportant mean nothing for these formats, and biSizeImage may be 0 with BI_RGB. A nonzero
// biClrUsed asks for a color table, which is not supported.
static BOOL is_same_format(const BITMAPINFOHEADER *wanted, const BITMAPINFOHEADER *native)
{
    return wanted->biSize == native->biSize && wanted->biWidth == native->biWidth &&
           wanted->biHeight == native->biHeight && wanted->biPlanes == native->biPlanes &&
           wanted->biBitCount == native->biBitCount && wanted->biCompression == native->biCompression &&
           !wanted->biClrUsed &&
           (!wanted->biSizeImage || wanted->biSizeImage == native->biSizeImage);
}

// Without a wanted format, or with AVIGETFRAMEF_BESTDISPLAYFMT in place of the pointer, frames have the native one.
PGETFRAME WINAPI AVIStreamGetFrameOpen(PAVISTREAM pavi, LPBITMAPINFOHEADER lpbiWanted)
{
    if (!pavi) return NULL;
    struct Stream *stream = (struct Stream *)pavi;
    if (lpbiWanted && (uintptr_t)lpbiWanted != AVIGETFRAMEF_BESTDISPLAYFMT) {
        const BITMAPINFOHEADER native = read_format(stream->file);
        if (!is_same_format(lpbiWanted, &native)) return NULL;
    }
    struct Frame *frame = allocate(sizeof *frame + stream->file->meta.frameBytes);
    if (!frame) return NULL;
    frame->stream = stream;
    ++stream->references;
    return (PGETFRAME)frame;
}

// The DIB is written anew each time, since the application may have changed it.
LPVOID WINAPI AVIStreamGetFrame(PGETFRAME pg, LONG lPos)
{
    if (!pg) return NULL;
    struct Frame *frame = (struct Frame *)pg;
    const struct File *file = frame->stream->file;
    const int64_t index = (int64_t)lPos - read_header(file).start;
    if (index < 0 || index >= file->meta.frames) return NULL;
    frame->header = read_format(file);
    const BYTE *pixels = file->bytes + file->offsets[index];
    const size_t size = file->meta.frameBytes;
    for (size_t i = 0; i < size; ++i) frame->pixels[i] = pixels[i];
    return &frame->header;
}

HRESULT WINAPI AVIStreamGetFrameClose(PGETFRAME pg)
{
    if (!pg) return AVIERR_OK;
    struct Frame *frame = (struct Frame *)pg;
    release_stream(frame->stream);
    release(frame);
    return AVIERR_OK;
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(instance);
    return TRUE;
}
