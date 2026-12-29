// A Win64 AVIFile application, using only the SDK headers and avifil32.lib.
//
//   consumer.exe builtin    Check Wine's avifil32.dll, on valid files and portable errors only.
//   consumer.exe native     Check the avifil32.dll beside this program, also on what it must refuse.
//
// The AVI files are written here byte by byte, and frames are compared with the pixels that went into them.
#include <windows.h>
#include <vfw.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

enum {
    Frames = 4, Scale = 1001, Rate = 30000, Priority = 3, Language = 0x409, Quality = 7500,
    MaxFrame = 64, Canary = 0xa5,
    Header = sizeof(BITMAPINFOHEADER),
};
_Static_assert(Header == 40, "BITMAPINFOHEADER");

static const char Path[] = "fixture.avi";

static _Noreturn void fail(int line, const char *text)
{
    fflush(stdout);
    fprintf(stderr, "consumer.c:%d: %s\n", line, text);
    exit(1);
}

static void expect(int line, const char *text, HRESULT actual, HRESULT expected)
{
    if (actual == expected) return;
    fprintf(stderr, "result %#lx, expected %#lx\n", (DWORD)actual, (DWORD)expected);
    fail(line, text);
}

#define CHECK(condition) do { if (!(condition)) fail(__LINE__, #condition); } while (0)
#define RESULT(call, code) expect(__LINE__, #call, (call), (code))
#define OK(call) RESULT(call, AVIERR_OK)
#define COUNT(array) (sizeof(array) / sizeof *(array))

// --- fixtures ---------------------------------------------------------------

typedef enum { NoAudio, AudioFirst, AudioLast } Audio;

typedef struct {
    const char *name;
    LONG width, height;
    WORD bits;
    const char *type; // Of frame chunks: "db" or "dc"
    bool index, records;
    Audio audio;
    DWORD compression;
    int excess; // Bytes that the second frame has too many
} Layout;

typedef struct {
    BYTE bytes[4096];
    DWORD size;
    DWORD riff, hdrl, avih, strl, strh, strf, movi, frame; // Offsets of chunks: of the video stream, and its last frame
} Avi;

static const Layout Rgb24 = {.name = "24 bits", .width = 3, .height = 2, .bits = 24, .type = "db", .index = true};

static void put(Avi *avi, const void *data, DWORD size)
{
    CHECK(size <= sizeof(avi->bytes) - avi->size);
    memcpy(avi->bytes + avi->size, data, size);
    avi->size += size;
}

static void put16(Avi *avi, WORD value) { put(avi, &value, 2); }
static void put32(Avi *avi, DWORD value) { put(avi, &value, 4); }
static void set32(Avi *avi, DWORD at, DWORD value) { memcpy(avi->bytes + at, &value, 4); }

static DWORD begin(Avi *avi, const char *id)
{
    const DWORD at = avi->size;
    put(avi, id, 4);
    put32(avi, 0);
    return at;
}

static DWORD begin_list(Avi *avi, const char *id, const char *type)
{
    const DWORD at = begin(avi, id);
    put(avi, type, 4);
    return at;
}

static void end(Avi *avi, DWORD at)
{
    const DWORD size = avi->size - at - 8;
    set32(avi, at + 4, size);
    if (size & 1) put(avi, "", 1);
}

static void put_chunk(Avi *avi, const char *id, const void *data, DWORD size)
{
    const DWORD at = begin(avi, id);
    put(avi, data, size);
    end(avi, at);
}

static void put_junk(Avi *avi) { put_chunk(avi, "JUNK", "odd", 3); }

static DWORD stride(const Layout *layout) { return ((DWORD)layout->width * layout->bits + 31) / 32 * 4; }
static DWORD rows(const Layout *layout) { return (DWORD)labs(layout->height); }
static DWORD frame_size(const Layout *layout) { return stride(layout) * rows(layout); }

// Every byte of a pixel depends on the frame, the row and the column. Row padding is zero.
static void make_frame(BYTE *data, const Layout *layout, DWORD frame)
{
    CHECK(frame_size(layout) <= MaxFrame);
    memset(data, 0, MaxFrame);
    for (DWORD row = 0; row < rows(layout); ++row)
        for (DWORD i = 0; i < (DWORD)layout->width * layout->bits / 8; ++i)
            data[row * stride(layout) + i] = (BYTE)(61 * frame + 29 * row + 7 * i + 3);
}

static BITMAPINFOHEADER make_format(const Layout *layout)
{
    return (BITMAPINFOHEADER){
        .biSize = Header, .biWidth = layout->width, .biHeight = layout->height, .biPlanes = 1,
        .biBitCount = layout->bits, .biCompression = layout->compression, .biSizeImage = frame_size(layout),
    };
}

// The 56 bytes of the file format, whose rectangle has 16-bit fields.
static DWORD put_stream_header(Avi *avi, const char *type, const char *handler, DWORD scale, DWORD rate,
                               DWORD length, DWORD buffer, DWORD sampleSize, WORD width, WORD height)
{
    const DWORD at = begin(avi, "strh");
    put(avi, type, 4);
    put(avi, handler, 4);
    put32(avi, 0); // Flags
    put16(avi, Priority);
    put16(avi, Language);
    put32(avi, 0); // Initial frames
    put32(avi, scale);
    put32(avi, rate);
    put32(avi, 0); // Start
    put32(avi, length);
    put32(avi, buffer);
    put32(avi, Quality);
    put32(avi, sampleSize);
    put16(avi, 0);
    put16(avi, 0);
    put16(avi, width);
    put16(avi, height);
    end(avi, at);
    return at;
}

static void put_video_stream(Avi *avi, const Layout *layout)
{
    const BITMAPINFOHEADER format = make_format(layout);
    avi->strl = begin_list(avi, "LIST", "strl");
    avi->strh = put_stream_header(avi, "vids", "DIB ", Scale, Rate, Frames, frame_size(layout), 0,
                                  (WORD)layout->width, (WORD)rows(layout));
    avi->strf = avi->size;
    put_chunk(avi, "strf", &format, sizeof(format));
    put_junk(avi);
    end(avi, avi->strl);
}

static void put_audio_stream(Avi *avi)
{
    const PCMWAVEFORMAT format = {{WAVE_FORMAT_PCM, 1, 8000, 8000, 1}, 8};
    const DWORD list = begin_list(avi, "LIST", "strl");
    put_stream_header(avi, "auds", "\0\0\0", 1, 8000, 3 * Frames, 3, 1, 0, 0);
    put_chunk(avi, "strf", &format, sizeof(format));
    end(avi, list);
}

static Avi make_avi(const Layout *layout)
{
    Avi avi = {0};
    const DWORD size = frame_size(layout);
    const char video[] = {'0', layout->audio == AudioFirst ? '1' : '0', layout->type[0], layout->type[1]};
    const char *audio = layout->audio == AudioFirst ? "00wb" : "01wb";

    avi.riff = begin_list(&avi, "RIFF", "AVI ");
    avi.hdrl = begin_list(&avi, "LIST", "hdrl");
    avi.avih = begin(&avi, "avih");
    put32(&avi, 33367); // Microseconds per frame
    put32(&avi, size * 30);
    put32(&avi, 0); // Padding granularity
    put32(&avi, (layout->index ? AVIF_HASINDEX : 0) | (layout->audio ? AVIF_ISINTERLEAVED : 0));
    put32(&avi, Frames);
    put32(&avi, 0); // Initial frames
    put32(&avi, layout->audio ? 2 : 1);
    put32(&avi, size);
    put32(&avi, (DWORD)layout->width);
    put32(&avi, rows(layout));
    for (int i = 0; i < 4; ++i) put32(&avi, 0); // Reserved
    end(&avi, avi.avih);
    if (layout->audio == AudioFirst) put_audio_stream(&avi);
    put_video_stream(&avi, layout);
    if (layout->audio == AudioLast) put_audio_stream(&avi);
    put_junk(&avi);
    end(&avi, avi.hdrl);
    put_junk(&avi);

    DWORD offsets[Frames], sizes[Frames];
    avi.movi = begin_list(&avi, "LIST", "movi");
    for (DWORD i = 0; i < Frames; ++i) {
        BYTE pixels[MaxFrame];
        make_frame(pixels, layout, i);
        const DWORD record = layout->records ? begin_list(&avi, "LIST", "rec ") : 0;
        if (layout->audio) put_chunk(&avi, audio, "abc", 3);
        avi.frame = avi.size;
        offsets[i] = avi.size - (avi.movi + 8); // Counted from "movi"
        sizes[i] = i == 1 ? size + (DWORD)layout->excess : size;
        CHECK(sizes[i] <= sizeof(pixels));
        const DWORD chunk = begin(&avi, video);
        put(&avi, pixels, sizes[i]);
        end(&avi, chunk);
        if (layout->records) end(&avi, record);
        put_junk(&avi);
    }
    end(&avi, avi.movi);

    if (layout->index) {
        const DWORD index = begin(&avi, "idx1");
        for (int i = 0; i < Frames; ++i) {
            put(&avi, video, 4);
            put32(&avi, AVIIF_KEYFRAME);
            put32(&avi, offsets[i]);
            put32(&avi, sizes[i]);
        }
        end(&avi, index);
    }
    end(&avi, avi.riff);
    return avi;
}

static void write_file(const void *data, DWORD size)
{
    FILE *file = fopen(Path, "wb");
    CHECK(file && fwrite(data, 1, size, file) == size);
    CHECK(fclose(file) == 0);
}

// Opening the file without sharing it fails if anything still has a handle to it.
static void discard_file(void)
{
    const HANDLE file = CreateFileA(Path, GENERIC_READ | DELETE, 0, NULL, OPEN_EXISTING, FILE_FLAG_DELETE_ON_CLOSE, NULL);
    CHECK(file != INVALID_HANDLE_VALUE);
    CHECK(CloseHandle(file));
}

// --- valid files ------------------------------------------------------------

static PAVIFILE open_file(void)
{
    PAVIFILE file = NULL;
    OK(AVIFileOpenA(&file, Path, OF_READ | OF_SHARE_DENY_WRITE, NULL));
    CHECK(file);
    return file;
}

static PAVISTREAM open_stream(PAVIFILE file)
{
    PAVISTREAM stream = NULL;
    OK(AVIFileGetStream(file, &stream, streamtypeVIDEO, 0));
    CHECK(stream);
    return stream;
}

static void check_dib(const void *dib, const Layout *layout, DWORD frame)
{
    BITMAPINFOHEADER header;
    BYTE expected[MaxFrame];
    CHECK(dib);
    memcpy(&header, dib, sizeof(header));
    CHECK(header.biSize == Header && header.biPlanes == 1);
    CHECK(header.biWidth == layout->width && header.biHeight == layout->height);
    CHECK(header.biBitCount == layout->bits && header.biCompression == BI_RGB);
    CHECK(header.biSizeImage == frame_size(layout) && header.biClrUsed == 0);
    make_frame(expected, layout, frame);
    const BYTE *pixels = (const BYTE *)dib + Header;
    for (DWORD i = 0; i < frame_size(layout); ++i)
        if (pixels[i] != expected[i]) {
            fprintf(stderr, "%s, frame %lu, byte %lu: %u, expected %u\n", layout->name, frame, i, pixels[i], expected[i]);
            fail(__LINE__, "wrong pixels");
        }
}

static void check_frames(PGETFRAME getter, const Layout *layout)
{
    static const LONG order[] = {2, 0, 1, 1, 3, 0, 3, 2};
    for (size_t i = 0; i < COUNT(order); ++i)
        check_dib(AVIStreamGetFrame(getter, order[i]), layout, (DWORD)order[i]);
}

static void check_info(PAVISTREAM stream, const Layout *layout, bool native)
{
    struct { AVISTREAMINFOA info; BYTE after[16]; } buffer;
    memset(&buffer, Canary, sizeof(buffer));
    RESULT(AVIStreamInfoA(stream, &buffer.info, sizeof(buffer.info) - 1), AVIERR_BADSIZE);
    OK(AVIStreamInfoA(stream, &buffer.info, sizeof(buffer.info)));
    for (size_t i = 0; i < sizeof(buffer.after); ++i) CHECK(buffer.after[i] == Canary);

    const AVISTREAMINFOA *info = &buffer.info;
    CHECK(info->fccType == streamtypeVIDEO && info->fccHandler == mmioFOURCC('D', 'I', 'B', ' '));
    CHECK(info->dwFlags == 0 && info->wPriority == Priority && info->wLanguage == Language);
    CHECK(info->dwScale == Scale && info->dwRate == Rate);
    CHECK(info->dwStart == 0 && info->dwLength == Frames && info->dwInitialFrames == 0);
    CHECK(info->dwSuggestedBufferSize == frame_size(layout));
    CHECK(info->dwQuality == Quality && info->dwSampleSize == 0);
    CHECK(info->dwEditCount == 0 && info->dwFormatChangeCount == 0);
    CHECK(memchr(info->szName, 0, sizeof(info->szName)));
    // Older versions of Wine read this as 32-bit fields.
    if (native) {
        CHECK(info->rcFrame.left == 0 && info->rcFrame.top == 0);
        CHECK(info->rcFrame.right == layout->width && info->rcFrame.bottom == (LONG)rows(layout));
    }
}

static void check_layout(const Layout *layout, bool native)
{
    const Avi avi = make_avi(layout);
    write_file(avi.bytes, avi.size);

    PAVIFILE file = open_file();
    PAVISTREAM stream = open_stream(file), missing = NULL;
    check_info(stream, layout, native);
    RESULT(AVIFileGetStream(file, &missing, streamtypeVIDEO, 1), AVIERR_NODATA);
    if (!layout->audio) RESULT(AVIFileGetStream(file, &missing, streamtypeAUDIO, 0), AVIERR_NODATA);
    CHECK(!missing);

    BITMAPINFOHEADER format = make_format(layout);
    PGETFRAME getter = AVIStreamGetFrameOpen(stream, NULL), other = AVIStreamGetFrameOpen(stream, &format);
    CHECK(getter && other);
    check_frames(getter, layout);
    check_frames(other, layout);

    // The result belongs to its getter, so another one does not overwrite it.
    const void *first = AVIStreamGetFrame(getter, 1), *second = AVIStreamGetFrame(other, 3);
    check_dib(first, layout, 1);
    check_dib(second, layout, 3);
    OK(AVIStreamGetFrameClose(other));
    CHECK(!AVIStreamGetFrame(getter, -1));

    // The stream keeps the file alive, and the getter keeps the stream.
    AVIFileRelease(file);
    check_info(stream, layout, native);
    check_frames(getter, layout);
    AVIStreamRelease(stream);
    check_frames(getter, layout);
    OK(AVIStreamGetFrameClose(getter));
    discard_file();

    // The other way around: only the file is left.
    write_file(avi.bytes, avi.size);
    file = open_file();
    stream = open_stream(file);
    getter = AVIStreamGetFrameOpen(stream, NULL);
    CHECK(getter);
    OK(AVIStreamGetFrameClose(getter));
    AVIStreamRelease(stream);
    stream = open_stream(file);
    check_info(stream, layout, native);
    AVIStreamRelease(stream);
    AVIFileRelease(file);
    discard_file();
    printf("PASS: %s\n", layout->name);
    fflush(stdout);
}

static void check_portable_errors(void)
{
    static const char text[] = "This is not a RIFF file, although it is called one.";
    PAVIFILE file = NULL;
    AVISTREAMINFOA info;
    RESULT(AVIFileOpenA(&file, "missing.avi", OF_READ, NULL), AVIERR_FILEOPEN);
    CHECK(!file);
    write_file(text, sizeof(text));
    CHECK(FAILED(AVIFileOpenA(&file, Path, OF_READ, NULL)));
    CHECK(!file);
    discard_file();
    RESULT(AVIStreamInfoA(NULL, &info, sizeof(info)), AVIERR_BADHANDLE);
    CHECK(!AVIStreamGetFrame(NULL, 0));
}

// --- provider only ----------------------------------------------------------

static HANDLE open_writer(void)
{
    return CreateFileA(Path, GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL, OPEN_EXISTING, 0, NULL);
}

// Like FFmpeg's output: top-down, with padded rows but a biSizeImage that leaves out the padding. It also has no
// handler, and does not start at 0.
static void check_unusual_headers(void)
{
    enum { Start = 7 };
    Layout layout = Rgb24;
    layout.height = -layout.height;
    Avi avi = make_avi(&Rgb24);
    const DWORD header = avi.strh + 8, format = avi.strf + 8;
    set32(&avi, header + 4, 0);
    set32(&avi, header + 28, Start);
    set32(&avi, format + 8, (DWORD)layout.height);
    set32(&avi, format + 20, (DWORD)layout.width * rows(&layout) * 3);
    write_file(avi.bytes, avi.size);

    // Both ways to select the stream give the same one, and each adds a reference.
    PAVIFILE file = open_file();
    PAVISTREAM stream = open_stream(file), any = NULL;
    OK(AVIFileGetStream(file, &any, streamtypeANY, 0));
    CHECK(any == stream);
    CHECK(AVIStreamRelease(stream) == 1);
    CHECK(AVIStreamRelease(any) == 0);
    RESULT(AVIFileGetStream(file, &any, streamtypeANY, 1), AVIERR_NODATA);
    OK(AVIFileGetStream(file, &any, streamtypeANY, 0));

    AVISTREAMINFOA info;
    OK(AVIStreamInfoA(any, &info, sizeof(info)));
    CHECK(info.fccType == streamtypeVIDEO && info.fccHandler == mmioFOURCC('D', 'I', 'B', ' '));
    CHECK(info.dwCaps == AVIFILECAPS_CANREAD);
    CHECK(info.dwStart == Start && info.dwLength == Frames);
    CHECK(info.dwSuggestedBufferSize == frame_size(&layout));

    PGETFRAME getter = AVIStreamGetFrameOpen(any, (LPBITMAPINFOHEADER)(UINT_PTR)AVIGETFRAMEF_BESTDISPLAYFMT);
    CHECK(getter);
    CHECK(AVIFileRelease(file) == 1);
    CHECK(AVIStreamRelease(any) == 1);

    // Only the getter is left, and still keeps out writers.
    HANDLE writer = open_writer();
    CHECK(writer == INVALID_HANDLE_VALUE && GetLastError() == ERROR_SHARING_VIOLATION);
    for (DWORD i = 0; i < Frames; ++i) check_dib(AVIStreamGetFrame(getter, (LONG)(Start + i)), &layout, i);
    static const LONG outside[] = {0, Start - 1, Start + Frames};
    for (size_t i = 0; i < COUNT(outside); ++i) CHECK(!AVIStreamGetFrame(getter, outside[i]));
    OK(AVIStreamGetFrameClose(getter));
    writer = open_writer();
    CHECK(writer != INVALID_HANDLE_VALUE);
    CHECK(CloseHandle(writer));
    discard_file();
}

// --- refusals ---------------------------------------------------------------

// The SDK does not say which of its two errors a damaged file gets.
static bool is_malformed(HRESULT result) { return result == AVIERR_BADFORMAT || result == AVIERR_FILEREAD; }
static bool is_unsupported(HRESULT result) { return result == AVIERR_UNSUPPORTED; }
static bool is_failure(HRESULT result) { return FAILED(result); }

static void refuse(int line, const char *text, const Avi *avi, bool (*expected)(HRESULT))
{
    PAVIFILE file = NULL;
    write_file(avi->bytes, avi->size);
    const HRESULT result = AVIFileOpenA(&file, Path, OF_READ, NULL);
    if (!expected(result) || file) {
        fprintf(stderr, "file of %lu bytes: result %#lx, file %p\n", avi->size, (DWORD)result, (void *)file);
        fail(line, text);
    }
    discard_file();
}

// Whether a bad frame is found when opening the file or when reading the frame is not specified.
static void check_undelivered(const Avi *avi, LONG position)
{
    PAVIFILE file = NULL;
    write_file(avi->bytes, avi->size);
    if (SUCCEEDED(AVIFileOpenA(&file, Path, OF_READ, NULL))) {
        PAVISTREAM stream = open_stream(file);
        PGETFRAME getter = AVIStreamGetFrameOpen(stream, NULL);
        if (getter) {
            CHECK(!AVIStreamGetFrame(getter, position));
            OK(AVIStreamGetFrameClose(getter));
        }
        AVIStreamRelease(stream);
        AVIFileRelease(file);
    }
    discard_file();
}

static void check_damaged_files(void)
{
    const Avi good = make_avi(&Rgb24);
    Avi avi = good;
    for (avi.size = 0; avi.size < good.size; ++avi.size) refuse(__LINE__, "truncated file", &avi, is_malformed);

#define REFUSE(change, expected) do { \
    avi = good; \
    change; \
    refuse(__LINE__, #change, &avi, expected); \
} while (0)
    REFUSE(memcpy(avi.bytes, "RIFX", 4), is_malformed);
    REFUSE(memcpy(avi.bytes + 8, "WAVE", 4), is_malformed);
    REFUSE(memcpy(avi.bytes + avi.avih, "JUNK", 4), is_malformed);
    REFUSE(memcpy(avi.bytes + avi.strh, "JUNK", 4), is_malformed);
    REFUSE(memcpy(avi.bytes + avi.strf, "JUNK", 4), is_malformed);
    REFUSE(memcpy(avi.bytes + avi.movi + 8, "none", 4), is_malformed);
    REFUSE(put_chunk(&avi, "RIFF", "AVIX", 4), is_failure);

    const DWORD chunks[] = {good.riff, good.hdrl, good.avih, good.strl, good.strh, good.strf, good.movi, good.frame};
    static const DWORD sizes[] = {0, 1, 0x7fffffff, 0x80000000, 0xfffffff7, 0xfffffff8, 0xffffffff};
    for (size_t i = 0; i < COUNT(chunks); ++i)
        for (size_t j = 0; j < COUNT(sizes); ++j)
            // Sizes 0 and 1 leave the old content behind, which does not parse as chunks.
            REFUSE(set32(&avi, chunks[i] + 4, sizes[j]), is_failure);

    const DWORD format = good.strf + 8;
    REFUSE(set32(&avi, format, 0), is_failure);
    REFUSE(set32(&avi, format, Header - 1), is_failure);
    REFUSE(set32(&avi, format, 0xffffffff), is_failure);
    static const DWORD widths[] = {0, 0xffffffff, 0x80000000, 0x7fffffff, 0x20000003}; // The last wraps to the right stride
    for (size_t i = 0; i < COUNT(widths); ++i) REFUSE(set32(&avi, format + 4, widths[i]), is_failure);
    static const DWORD heights[] = {0, 0x80000000, 0x7fffffff, 0x40000002}; // The last wraps to the right size
    for (size_t i = 0; i < COUNT(heights); ++i) REFUSE(set32(&avi, format + 8, heights[i]), is_failure);
    static const WORD depths[] = {0, 1, 8, 16, 25, 0xffff};
    for (size_t i = 0; i < COUNT(depths); ++i) REFUSE(memcpy(avi.bytes + format + 14, &depths[i], 2), is_failure);
    static const DWORD imageSizes[] = {1, 17, 19, 23, 25, 0xffffffff}; // Neither 18 packed bytes nor 24 padded ones
    for (size_t i = 0; i < COUNT(imageSizes); ++i) REFUSE(set32(&avi, format + 20, imageSizes[i]), is_malformed);

    const DWORD header = good.strh + 8;
    REFUSE(set32(&avi, header + 24, 0), is_malformed); // Rate
    static const DWORD starts[] = {MAXLONG - Frames + 1, 0xffffffff}; // The end is beyond any LONG position
    for (size_t i = 0; i < COUNT(starts); ++i) REFUSE(set32(&avi, header + 28, starts[i]), is_malformed);
#undef REFUSE

    // Well-formed chunks with a wrong amount of pixels, and more frames promised than there are.
    static const int excesses[] = {-12, -1, 1, 12};
    for (size_t i = 0; i < COUNT(excesses); ++i) {
        Layout layout = Rgb24;
        layout.excess = excesses[i];
        avi = make_avi(&layout);
        check_undelivered(&avi, 1);
    }
    static const DWORD lengths[] = {Frames + 1, 0x7fffffff, 0xffffffff};
    for (size_t i = 0; i < COUNT(lengths); ++i) {
        avi = good;
        set32(&avi, good.strh + 8 + 32, lengths[i]);
        check_undelivered(&avi, Frames);
    }
}

static void check_codecs(void)
{
    static const DWORD codecs[] = {
        BI_RLE8, BI_BITFIELDS, mmioFOURCC('M', 'J', 'P', 'G'), mmioFOURCC('c', 'v', 'i', 'd'), mmioFOURCC('X', 'V', 'I', 'D'),
    };
    for (size_t i = 0; i < COUNT(codecs); ++i) {
        Layout layout = Rgb24;
        layout.type = "dc";
        layout.compression = codecs[i];
        layout.excess = -5; // Compressed frames have any size
        const Avi avi = make_avi(&layout);
        refuse(__LINE__, "unsupported compression", &avi, is_unsupported);
    }
}

static void check_arguments(void)
{
    const Avi avi = make_avi(&Rgb24);
    write_file(avi.bytes, avi.size);
    PAVIFILE file = NULL;
    CHECK(FAILED(AVIFileOpenA(NULL, Path, OF_READ, NULL)));
    CHECK(FAILED(AVIFileOpenA(&file, NULL, OF_READ, NULL)));
    CLSID handler = {0x00020000, 0, 0, {0xc0, 0, 0, 0, 0, 0, 0, 0x46}}; // CLSID_AVIFile
    CHECK(FAILED(AVIFileOpenA(&file, Path, OF_READ, &handler)));
    static const UINT modes[] = {
        OF_WRITE, OF_READWRITE, 3, OF_CREATE, OF_CREATE | OF_WRITE, OF_DELETE, 0x80000000,
    };
    for (size_t i = 0; i < COUNT(modes); ++i) CHECK(FAILED(AVIFileOpenA(&file, Path, modes[i], NULL)));
    CHECK(!file);

    // None of these modes touched the file.
    BYTE content[sizeof(avi.bytes)];
    FILE *input = fopen(Path, "rb");
    CHECK(input && fread(content, 1, sizeof(content), input) == avi.size);
    fclose(input);
    CHECK(memcmp(content, avi.bytes, avi.size) == 0);

    file = open_file();
    PAVISTREAM stream = NULL;
    CHECK(FAILED(AVIFileGetStream(NULL, &stream, streamtypeVIDEO, 0)));
    CHECK(FAILED(AVIFileGetStream(file, NULL, streamtypeVIDEO, 0)));
    CHECK(FAILED(AVIFileGetStream(file, &stream, streamtypeVIDEO, -1)));
    CHECK(!stream);
    stream = open_stream(file);
    CHECK(FAILED(AVIStreamInfoA(stream, NULL, sizeof(AVISTREAMINFOA))));
    CHECK(!AVIStreamGetFrameOpen(NULL, NULL));

    const BITMAPINFOHEADER good = make_format(&Rgb24);
    BITMAPINFOHEADER format;
#define REFUSE(change) do { format = good; format.change; CHECK(!AVIStreamGetFrameOpen(stream, &format)); } while (0)
    REFUSE(biSize = 0);
    REFUSE(biWidth = 4); // The same stride
    REFUSE(biHeight = 1);
    REFUSE(biHeight = -2);
    REFUSE(biBitCount = 32);
    REFUSE(biBitCount = 16);
    REFUSE(biCompression = mmioFOURCC('M', 'J', 'P', 'G'));
    REFUSE(biClrUsed = 1);
#undef REFUSE

    // The refusals did no harm.
    PGETFRAME getter = AVIStreamGetFrameOpen(stream, NULL);
    CHECK(getter);
    static const LONG outside[] = {Frames, MAXLONG, -1, MINLONG};
    for (size_t i = 0; i < COUNT(outside); ++i) {
        CHECK(!AVIStreamGetFrame(getter, outside[i]));
        check_dib(AVIStreamGetFrame(getter, (LONG)i), &Rgb24, (DWORD)i);
    }
    OK(AVIStreamGetFrameClose(getter));
    AVIStreamRelease(stream);
    AVIFileRelease(file);
    discard_file();
}

// --- main -------------------------------------------------------------------

// Whether the avifil32.dll in use is the one in this program's directory.
static bool is_local(void)
{
    WCHAR program[2048], library[2048];
    const HMODULE module = GetModuleHandleW(L"avifil32.dll");
    CHECK(module);
    DWORD length = GetModuleFileNameW(NULL, program, COUNT(program));
    CHECK(length && length < COUNT(program));
    length = GetModuleFileNameW(module, library, COUNT(library));
    CHECK(length && length < COUNT(library));
    printf("avifil32.dll: %ls\n", library);
    const WCHAR *programName = wcsrchr(program, L'\\'), *libraryName = wcsrchr(library, L'\\');
    CHECK(programName && libraryName);
    return programName - program == libraryName - library &&
           _wcsnicmp(program, library, (size_t)(programName - program)) == 0;
}

static void passed(const char *name)
{
    printf("PASS: %s\n", name);
    fflush(stdout); // A fault later on must not lose this
}

int main(int argc, char **argv)
{
    const bool native = argc == 2 && strcmp(argv[1], "native") == 0;
    if (!native && (argc != 2 || strcmp(argv[1], "builtin") != 0)) {
        fprintf(stderr, "usage: consumer.exe builtin|native\n");
        return 2;
    }
    if (is_local() != native) {
        fprintf(stderr, "wrong DLL: not the %s avifil32.dll\n", argv[1]);
        return 2;
    }

    AVIFileInit();
    check_portable_errors();
    passed("portable errors");
    check_layout(&Rgb24, native);
    static const Layout portable[] = {
        {.name = "32 bits, dc", .width = 3, .height = 3, .bits = 32, .type = "dc", .index = true},
        {.name = "24 bits, top-down", .width = 3, .height = -2, .bits = 24, .type = "db", .index = true},
    };
    for (size_t i = 0; i < COUNT(portable); ++i) check_layout(&portable[i], native);
    if (!native) return 0;

    static const Layout interleaved[] = {
        {.name = "no index", .width = 3, .height = 2, .bits = 24, .type = "db"},
        {.name = "audio first", .width = 3, .height = 2, .bits = 24, .type = "db", .audio = AudioFirst},
        {.name = "audio last", .width = 1, .height = 3, .bits = 24, .type = "dc", .audio = AudioLast},
        {.name = "records", .width = 2, .height = -2, .bits = 32, .type = "db", .records = true, .audio = AudioLast},
    };
    for (size_t i = 0; i < COUNT(interleaved); ++i) check_layout(&interleaved[i], native);
    check_unusual_headers();
    passed("unusual headers");
    check_damaged_files();
    passed("damaged files");
    check_codecs();
    passed("unsupported codecs");
    check_arguments();
    passed("arguments");
    return 0;
}
