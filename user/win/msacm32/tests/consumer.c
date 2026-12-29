// A Win64 Audio Compression Manager application, using only the SDK headers and msacm32.lib.
//
//   consumer.exe [WAV RAW]...   Check the msacm32.dll beside this program. Each WAV is Microsoft ADPCM, and
//                               RAW is what another decoder made of it, as S16LE.
//   consumer.exe --reference    Check another msacm32.dll, such as Wine's, on valid PCM only.
//
// Expected samples are computed here from the definitions of the formats. The SDK does not say how stereo
// becomes mono: Windows adds the channels as signed 16-bit samples and clips, as Wine's conformance tests
// record. Buffers end at an inaccessible page and are otherwise filled with Canary, so that no access
// outside them goes unnoticed.
#include <windows.h>
#include <mmsystem.h>
#include <mmreg.h>
#include <msacm.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

enum {
    Rate = 22050, Frames = 512, Page = 4096, Canary = 0xa5, Header = sizeof(ACMSTREAMHEADER),
    Prepared = ACMSTREAMHEADER_STATUSF_PREPARED, Done = ACMSTREAMHEADER_STATUSF_DONE,
    StatusMask = Prepared | Done | ACMSTREAMHEADER_STATUSF_INQUEUE,
    BlockSamples = 500, // In 256 bytes per channel
};
_Static_assert(sizeof(ACMSTREAMHEADER) == 124, "Win64 ACMSTREAMHEADER");

#pragma pack(push, 1)
typedef struct { // ADPCMWAVEFORMAT with its coefficients
    WAVEFORMATEX wfx;
    WORD samples, count;
    int16_t coefficients[7][2];
} Adpcm;
typedef struct { // Room for the largest format of any driver
    WAVEFORMATEX wfx;
    BYTE extra[256];
} AnyFormat;
#pragma pack(pop)
_Static_assert(sizeof(Adpcm) == 50, "ADPCMWAVEFORMAT with seven coefficient pairs");

static _Noreturn void fail(int line, const char *text)
{
    fflush(stdout);
    fprintf(stderr, "consumer.c:%d: %s\n", line, text);
    exit(1);
}

static void expect(int line, const char *text, MMRESULT actual, MMRESULT expected)
{
    if (actual == expected) return;
    fprintf(stderr, "result %u, expected %u\n", actual, expected);
    fail(line, text);
}

#define CHECK(condition) do { if (!(condition)) fail(__LINE__, #condition); } while (0)
#define RESULT(call, code) expect(__LINE__, #call, (call), (code))
#define OK(call) RESULT(call, MMSYSERR_NOERROR)
#define IMPOSSIBLE(call) RESULT(call, ACMERR_NOTPOSSIBLE)
#define INVALID(call) RESULT(call, MMSYSERR_INVALPARAM)
#define BAD_FLAG(call) RESULT(call, MMSYSERR_INVALFLAG)
#define BAD_HANDLE(call) RESULT(call, MMSYSERR_INVALHANDLE)
// For errors whose code the SDK leaves open.
#define REJECTED(call) CHECK((call) != MMSYSERR_NOERROR)
#define COUNT(array) (sizeof(array) / sizeof *(array))

// --- buffers ----------------------------------------------------------------

typedef struct {
    BYTE *base, *data;
    DWORD size;
} Buffer;

static void refill(Buffer buffer)
{
    memset(buffer.base, Canary, (size_t)(buffer.data - buffer.base) + buffer.size);
}

static Buffer guarded(DWORD size)
{
    const SIZE_T pages = ((SIZE_T)size + 2 * Page - 1) / Page * Page; // At least one byte in front
    BYTE *base = VirtualAlloc(NULL, pages + Page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    DWORD old;
    CHECK(base && VirtualProtect(base + pages, Page, PAGE_NOACCESS, &old));
    const Buffer buffer = {base, base + pages - size, size};
    refill(buffer);
    return buffer;
}

static Buffer guarded_copy(const void *data, DWORD size)
{
    const Buffer buffer = guarded(size);
    memcpy(buffer.data, data, size);
    return buffer;
}

static void release(Buffer buffer) { CHECK(VirtualFree(buffer.base, 0, MEM_RELEASE)); }

static bool is_canary(const BYTE *data, size_t size)
{
    for (size_t i = 0; i < size; ++i)
        if (data[i] != Canary) return false;
    return true;
}

// The first `used` bytes are `expected`, and nothing else was written.
static void check_output(Buffer target, const BYTE *expected, DWORD used)
{
    CHECK(used <= target.size);
    for (DWORD i = 0; i < used; ++i)
        if (target.data[i] != expected[i]) {
            fprintf(stderr, "output byte %lu: %u, expected %u\n", i, target.data[i], expected[i]);
            fail(__LINE__, "wrong output");
        }
    CHECK(is_canary(target.base, (size_t)(target.data - target.base)));
    CHECK(is_canary(target.data + used, target.size - used));
}

static void check_untouched(Buffer target) { check_output(target, NULL, 0); }

// --- formats ----------------------------------------------------------------

static WAVEFORMATEX pcm(int channels, int bits)
{
    const WORD align = (WORD)(channels * bits / 8);
    return (WAVEFORMATEX){WAVE_FORMAT_PCM, (WORD)channels, Rate, (DWORD)Rate * align, align, (WORD)bits, 0};
}

static Adpcm adpcm(int channels)
{
    const WORD align = (WORD)(256 * channels);
    return (Adpcm){
        {WAVE_FORMAT_ADPCM, (WORD)channels, Rate, (DWORD)Rate * align / BlockSamples, align, 4, 32},
        BlockSamples, 7,
        {{256, 0}, {512, -256}, {0, 0}, {192, 64}, {240, 0}, {460, -208}, {392, -232}},
    };
}

static void check_field(int line, const char *name, DWORD actual, DWORD expected)
{
    if (actual == expected) return;
    fprintf(stderr, "%s is %lu, expected %lu\n", name, actual, expected);
    fail(line, "wrong format");
}

static void check_pcm_at(int line, const WAVEFORMATEX *format, int channels, int bits, DWORD rate)
{
    check_field(line, "wFormatTag", format->wFormatTag, WAVE_FORMAT_PCM);
    check_field(line, "nChannels", format->nChannels, (DWORD)channels);
    check_field(line, "wBitsPerSample", format->wBitsPerSample, (DWORD)bits);
    check_field(line, "nSamplesPerSec", format->nSamplesPerSec, rate);
    check_field(line, "nBlockAlign", format->nBlockAlign, (DWORD)(channels * bits / 8));
    check_field(line, "nAvgBytesPerSec", format->nAvgBytesPerSec, rate * format->nBlockAlign);
}
#define check_pcm(format, channels, bits, rate) check_pcm_at(__LINE__, (format), (channels), (bits), (rate))

// Combination 0 to 15 of mono, stereo, 8 and 16 bits on either side.
static void combine(int index, WAVEFORMATEX *from, WAVEFORMATEX *to)
{
    *from = pcm(index & 1 ? 2 : 1, index & 2 ? 16 : 8);
    *to = pcm(index & 4 ? 2 : 1, index & 8 ? 16 : 8);
}

// --- streams ----------------------------------------------------------------

static MMRESULT query(WAVEFORMATEX *from, WAVEFORMATEX *to)
{
    return acmStreamOpen(NULL, NULL, from, to, NULL, 0, 0, ACM_STREAMOPENF_QUERY);
}

static HACMSTREAM open_stream(WAVEFORMATEX *from, WAVEFORMATEX *to)
{
    HACMSTREAM stream = NULL;
    OK(acmStreamOpen(&stream, NULL, from, to, NULL, 0, 0, 0));
    CHECK(stream);
    return stream;
}

static ACMSTREAMHEADER make_header(Buffer source, Buffer target)
{
    return (ACMSTREAMHEADER){
        .cbStruct = Header, .dwUser = 0x1122334455667788, .dwSrcUser = 0x99aabbccddeeff01, .dwDstUser = 0x123456789abcdef0,
        .pbSrc = source.data, .cbSrcLength = source.size, .pbDst = target.data, .cbDstLength = target.size,
    };
}

// Everything that belongs to the application is as it was in `original`.
static void check_header(const ACMSTREAMHEADER *header, const ACMSTREAMHEADER *original)
{
    CHECK(header->cbStruct == original->cbStruct);
    CHECK(header->dwUser == original->dwUser);
    CHECK(header->dwSrcUser == original->dwSrcUser && header->dwDstUser == original->dwDstUser);
    CHECK(header->pbSrc == original->pbSrc && header->cbSrcLength == original->cbSrcLength);
    CHECK(header->pbDst == original->pbDst && header->cbDstLength == original->cbDstLength);
}

static void convert(HACMSTREAM stream, ACMSTREAMHEADER *header, DWORD flags, DWORD sourceUsed, DWORD targetUsed)
{
    const ACMSTREAMHEADER before = *header;
    OK(acmStreamConvert(stream, header, flags));
    check_header(header, &before);
    CHECK((header->fdwStatus & StatusMask) == (Prepared | Done));
    if (header->cbSrcLengthUsed != sourceUsed || header->cbDstLengthUsed != targetUsed) {
        fprintf(stderr, "used %lu and %lu bytes, expected %lu and %lu\n",
                header->cbSrcLengthUsed, header->cbDstLengthUsed, sourceUsed, targetUsed);
        fail(__LINE__, "wrong counts");
    }
}

// The whole life of a stream that converts all of `input`, which must be exactly `expected`.
static void transfer(WAVEFORMATEX *from, WAVEFORMATEX *to, const void *input, DWORD inputBytes,
                     const void *expected, DWORD expectedBytes)
{
    OK(query(from, to));
    HACMSTREAM stream = open_stream(from, to);
    DWORD bytes = 0;
    OK(acmStreamSize(stream, inputBytes, &bytes, ACM_STREAMSIZEF_SOURCE));
    CHECK(bytes == expectedBytes);
    OK(acmStreamSize(stream, expectedBytes, &bytes, ACM_STREAMSIZEF_DESTINATION));
    CHECK(bytes == inputBytes);

    const Buffer source = guarded_copy(input, inputBytes), target = guarded(expectedBytes);
    const ACMSTREAMHEADER original = make_header(source, target);
    ACMSTREAMHEADER header = original;
    OK(acmStreamPrepareHeader(stream, &header, 0));
    check_header(&header, &original);
    CHECK((header.fdwStatus & StatusMask) == Prepared);
    convert(stream, &header, ACM_STREAMCONVERTF_BLOCKALIGN, inputBytes, expectedBytes);
    check_output(target, expected, expectedBytes);
    check_output(source, input, inputBytes);
    OK(acmStreamUnprepareHeader(stream, &header, 0));
    CHECK(!(header.fdwStatus & Prepared));
    check_header(&header, &original);
    OK(acmStreamClose(stream, 0));
    release(source);
    release(target);
}

// --- PCM --------------------------------------------------------------------

static int load(const BYTE *data, int bits, DWORD index)
{
    if (bits == 8) return (data[index] - 128) * 256;
    int16_t sample;
    memcpy(&sample, data + index * 2, 2);
    return sample;
}

static void store(BYTE *data, int bits, DWORD index, int value)
{
    const int16_t sample = (int16_t)value;
    if (bits == 8) data[index] = (BYTE)(((uint16_t)sample >> 8) ^ 0x80);
    else memcpy(data + index * 2, &sample, 2);
}

// All pairs of edge values, then noise.
static int stimulus(DWORD index)
{
    static const int edges[] = {-32768, -32767, -257, -256, -255, -1, 0, 1, 255, 256, 32767};
    const DWORD count = COUNT(edges), pair = index / 2;
    if (pair < count * count) return edges[index & 1 ? pair % count : pair / count];
    return (int16_t)(((index + 1) * 2654435761u) >> 16);
}

static void make_input(BYTE *data, const WAVEFORMATEX *format, DWORD frames)
{
    for (DWORD i = 0; i < frames * format->nChannels; ++i)
        if (format->wBitsPerSample == 8 && i < 256) data[i] = (BYTE)i;
        else store(data, format->wBitsPerSample, i, stimulus(i));
}

// Stereo to mono is the sum, clipped to 16 bits before it is narrowed to 8. Mono is only ever copied.
static void make_expected(BYTE *output, const WAVEFORMATEX *to, const BYTE *input, const WAVEFORMATEX *from, DWORD frames)
{
    for (DWORD i = 0; i < frames; ++i) {
        const int left = load(input, from->wBitsPerSample, i * from->nChannels);
        const int right = from->nChannels == 2 ? load(input, from->wBitsPerSample, i * 2 + 1) : left;
        if (to->nChannels == 2) {
            store(output, to->wBitsPerSample, i * 2, left);
            store(output, to->wBitsPerSample, i * 2 + 1, right);
        } else if (from->nChannels == 2) {
            const int sum = left + right;
            store(output, to->wBitsPerSample, i, sum > 32767 ? 32767 : sum < -32768 ? -32768 : sum);
        } else store(output, to->wBitsPerSample, i, left);
    }
}

static void check_pcm_conversions(void)
{
    // Literal values first, which do not depend on make_expected.
    static int16_t wide[] = {-32768, -257, -256, -1, 0, 1, 255, 256, 32767};
    static const BYTE narrow[] = {0, 126, 127, 127, 128, 128, 128, 129, 255};
    static BYTE bytes[] = {0, 127, 128, 129, 255};
    static const int16_t widened[] = {-32768, -256, 0, 256, 32512};
    static const int16_t doubled[] = {-32768, -32768, -256, -256, 0, 0, 256, 256, 32512, 32512};
    static const int16_t pairs[][2] = {
        {0x0100, 0x0302}, {-32768, -32768}, {32767, 32767}, {-32768, 32767}, {32767, 1}, {-32768, -1},
        {-1, 0}, {1, 0}, {0, -3}, {3, 0}, {100, 300}, {255, 1},
    };
    static const int16_t mixed[] = {0x0402, -32768, 32767, -1, 32767, -32768, -1, 1, -3, 3, 400, 256};
    static const BYTE mixedNarrow[] = {132, 0, 255, 127, 255, 0, 127, 128, 127, 128, 129, 129};
    static const BYTE bytePairs[][2] = {{0, 1}, {64, 64}, {127, 128}, {128, 128}, {129, 130}, {0, 255}, {255, 129}, {255, 255}};
    static const BYTE mixedBytes[] = {0, 0, 127, 128, 131, 127, 255, 255};
    WAVEFORMATEX mono8 = pcm(1, 8), mono16 = pcm(1, 16), stereo8 = pcm(2, 8), stereo16 = pcm(2, 16);
    transfer(&mono16, &mono8, wide, sizeof(wide), narrow, sizeof(narrow));
    transfer(&mono8, &mono16, bytes, sizeof(bytes), widened, sizeof(widened));
    transfer(&mono8, &stereo16, bytes, sizeof(bytes), doubled, sizeof(doubled));
    transfer(&stereo16, &mono16, pairs, sizeof(pairs), mixed, sizeof(mixed));
    transfer(&stereo16, &mono8, pairs, sizeof(pairs), mixedNarrow, sizeof(mixedNarrow));
    transfer(&stereo8, &mono8, bytePairs, sizeof(bytePairs), mixedBytes, sizeof(mixedBytes));

    for (int i = 0; i < 16; ++i) {
        WAVEFORMATEX from, to;
        combine(i, &from, &to);
        BYTE input[Frames * 4] = {0}, expected[Frames * 4] = {0};
        make_input(input, &from, Frames);
        make_expected(expected, &to, input, &from, Frames);
        transfer(&from, &to, input, (DWORD)Frames * from.nBlockAlign, expected, (DWORD)Frames * to.nBlockAlign);
    }
}

// One header for every shorter source and destination, down to less than a frame.
static void check_partial_conversions(void)
{
    enum { Few = 4 };
    static const DWORD flags[] = {
        0, ACM_STREAMCONVERTF_START, ACM_STREAMCONVERTF_BLOCKALIGN, ACM_STREAMCONVERTF_END,
        ACM_STREAMCONVERTF_BLOCKALIGN | ACM_STREAMCONVERTF_START | ACM_STREAMCONVERTF_END,
    };
    for (int i = 0; i < 16; ++i) {
        WAVEFORMATEX from, to;
        combine(i, &from, &to);
        const DWORD in = from.nBlockAlign, out = to.nBlockAlign;
        BYTE input[Few * 4] = {0}, expected[Few * 4] = {0};
        make_input(input, &from, Few);
        make_expected(expected, &to, input, &from, Few);
        const Buffer source = guarded_copy(input, Few * in), target = guarded(Few * out);
        const ACMSTREAMHEADER original = make_header(source, target);
        ACMSTREAMHEADER header = original;
        HACMSTREAM stream = open_stream(&from, &to);
        OK(acmStreamPrepareHeader(stream, &header, 0));
        DWORD turn = 0;
        for (DWORD given = source.size; given; --given)
            for (DWORD room = target.size; room; --room) {
                const DWORD frames = min(given / in, room / out);
                refill(target);
                header.cbSrcLength = given;
                header.cbDstLength = room;
                convert(stream, &header, flags[turn++ % COUNT(flags)], frames * in, frames * out);
                check_output(target, expected, frames * out);
            }
        header.cbSrcLength = original.cbSrcLength;
        header.cbDstLength = original.cbDstLength;
        OK(acmStreamUnprepareHeader(stream, &header, 0));
        check_header(&header, &original);
        OK(acmStreamClose(stream, 0));
        release(source);
        release(target);
    }
}

// --- sample rates -----------------------------------------------------------

static WAVEFORMATEX at_rate(WAVEFORMATEX format, DWORD rate)
{
    format.nSamplesPerSec = rate;
    format.nAvgBytesPerSec = rate * format.nBlockAlign;
    return format;
}

// One call with its own header and buffers, of `given` and `room` bytes. All of `expected` is written.
static void resample(HACMSTREAM stream, DWORD flags, const void *input, DWORD given, DWORD room,
                     DWORD consumed, const void *expected, DWORD written)
{
    const Buffer source = guarded_copy(input, given), target = guarded(room);
    ACMSTREAMHEADER header = make_header(source, target);
    OK(acmStreamPrepareHeader(stream, &header, 0));
    convert(stream, &header, flags, consumed, written);
    check_output(target, expected, written);
    check_output(source, input, given);
    OK(acmStreamUnprepareHeader(stream, &header, 0));
    release(source);
    release(target);
}

static void check_rate_conversions(void)
{
    enum {
        Start = ACM_STREAMCONVERTF_START, End = ACM_STREAMCONVERTF_END, Align = ACM_STREAMCONVERTF_BLOCKALIGN,
        Count = 14, Longer = Count + 1,
    };
    static const int16_t input[Count] = {-32768, -7001, -513, -1, 0, 1, 255, 256, 1234, 4097, 9999, 16385, 30000, 32767};
    WAVEFORMATEX mono22 = pcm(1, 16), mono44 = at_rate(mono22, 44100), mono48 = at_rate(mono22, 48000);

    // Every frame twice. A frame whose repeat does not fit is not consumed, and the next call repeats it in full.
    static const int16_t twice[] = {-32768, -32768, -7001, -7001, -513, -513, -1, -1};
    OK(query(&mono22, &mono44));
    HACMSTREAM stream = open_stream(&mono22, &mono44);
    resample(stream, 0, input, 8, 16, 8, twice, 16);
    resample(stream, Start | Align, input, 8, 6, 2, twice, 6);
    resample(stream, Align, input + 1, 7, 7, 2, twice + 2, 6);
    resample(stream, End, input + 3, 2, 9, 2, twice + 6, 4);
    OK(acmStreamClose(stream, 0));

    // Every other frame, from the second. A lone frame is lost, whatever came before it.
    static const int16_t half[] = {-7001, -1, 1, 256};
    stream = open_stream(&mono44, &mono22);
    resample(stream, 0, input, 16, 16, 16, half, 8);
    resample(stream, Start, input, 16, 4, 10, half, 4);
    resample(stream, 0, input, 2, 4, 2, NULL, 0);
    resample(stream, Align, input + 1, 3, 4, 2, NULL, 0);
    resample(stream, End, input + 2, 2, 4, 2, NULL, 0);
    OK(acmStreamClose(stream, 0));

    // In two calls, each begins anew: the second repeats or skips a frame that a single call does not.
    static const int16_t longer[] = {-32768, -7001, -513, -1, 0, 1, 1, 255, 256, 1234, 4097, 9999, 16385, 30000, 32767};
    static const int16_t longerSecond[] = {256, 1234, 4097, 9999, 16385, 30000, 30000, 32767};
    stream = open_stream(&mono44, &mono48);
    resample(stream, 0, input, 28, 40, 28, longer, 30);
    resample(stream, Start | Align, input, 15, 17, 14, longer, 16);
    resample(stream, Align, input + 7, 14, 17, 14, longerSecond, 16);
    resample(stream, End, input + 7, 14, 40, 14, longerSecond, 16);
    resample(stream, Start | Align | End, input, 28, 30, 28, longer, 30);
    OK(acmStreamClose(stream, 0));

    static const int16_t shorter[] = {-32768, -7001, -513, -1, 0, 1, 256, 1234, 4097, 9999, 16385, 30000, 32767};
    stream = open_stream(&mono48, &mono44);
    resample(stream, 0, input, 28, 40, 28, shorter, 26);
    resample(stream, Start | Align, input, 15, 17, 14, shorter, 12);
    resample(stream, End, input + 7, 14, 17, 14, shorter + 6, 12);
    OK(acmStreamClose(stream, 0));

    // Literal values of other formats, then all combinations.
    static const int16_t pairs[][2] = {{0, 0}, {100, 300}, {1, 1}, {32767, 1}, {5, 5}, {-32768, -1}};
    static const BYTE mixed[] = {129, 255, 0}, bytes[] = {0, 129, 255};
    static const int16_t widened[] = {-32768, -32768, -32768, -32768, 256, 256, 256, 256, 32512, 32512, 32512, 32512};
    WAVEFORMATEX from = at_rate(pcm(2, 16), 44100), to = pcm(1, 8);
    stream = open_stream(&from, &to);
    resample(stream, 0, pairs, sizeof(pairs), 5, sizeof(pairs), mixed, sizeof(mixed));
    OK(acmStreamClose(stream, 0));
    from = pcm(1, 8);
    to = at_rate(pcm(2, 16), 44100);
    stream = open_stream(&from, &to);
    resample(stream, 0, bytes, sizeof(bytes), sizeof(widened) + 3, sizeof(bytes), widened, sizeof(widened));
    OK(acmStreamClose(stream, 0));

    static const BYTE origins[Longer] = {0, 1, 2, 3, 4, 5, 5, 6, 7, 8, 9, 10, 11, 12, 13};
    for (int i = 0; i < 16; ++i) {
        combine(i, &from, &to);
        from = at_rate(from, 44100);
        to = at_rate(to, 48000);
        const DWORD in = from.nBlockAlign, out = to.nBlockAlign;
        BYTE frames[(Count + 1) * 4] = {0}, converted[Count * 4] = {0}, expected[Longer * 4] = {0};
        for (DWORD j = 0; j < Count * from.nChannels; ++j) store(frames, from.wBitsPerSample, j, (int16_t)(j * 4099));
        make_expected(converted, &to, frames, &from, Count);
        for (DWORD j = 0; j < Longer; ++j) memcpy(expected + j * out, converted + origins[j] * out, out);
        stream = open_stream(&from, &to);
        // With a partial frame at the end of both buffers
        resample(stream, 0, frames, Count * in + in - 1, Longer * out + out - 1, Count * in, expected, Longer * out);
        OK(acmStreamClose(stream, 0));
    }
}

// --- sizes ------------------------------------------------------------------

static void check_size(HACMSTREAM stream, DWORD given, DWORD flags, DWORD expected)
{
    DWORD bytes = 0xdeadbeef;
    OK(acmStreamSize(stream, given, &bytes, flags));
    if (bytes == expected) return;
    fprintf(stderr, "size of %lu with flags %lu: %lu, expected %lu\n", given, flags, bytes, expected);
    fail(__LINE__, "wrong size");
}

static void check_no_size(HACMSTREAM stream, DWORD given, DWORD flags)
{
    DWORD bytes = 0xdeadbeef;
    REJECTED(acmStreamSize(stream, given, &bytes, flags));
    CHECK(bytes == 0);
}

static void check_rate_sizes(bool reference)
{
    static const DWORD up[][2] = {{0, 0}, {1, 0}, {15, 16}, {16, 18}, {101, 108}, {103, 112}, {882, 960}};
    static const DWORD down[][2] = {{15, 12}, {16, 14}, {960, 882}};
    WAVEFORMATEX mono44 = at_rate(pcm(1, 16), 44100), mono48 = at_rate(mono44, 48000);
    WAVEFORMATEX narrow = at_rate(pcm(2, 8), 44100), wide = at_rate(pcm(2, 16), 48000);
    HACMSTREAM stream = open_stream(&mono44, &mono48);
    for (size_t i = 0; i < COUNT(up); ++i) check_size(stream, up[i][0], ACM_STREAMSIZEF_SOURCE, up[i][1]);
    for (size_t i = 0; i < COUNT(down); ++i) check_size(stream, down[i][0], ACM_STREAMSIZEF_DESTINATION, down[i][1]);
    if (!reference) {
        // The last size that fits in a DWORD, and the first that does not
        check_size(stream, 3946001203, ACM_STREAMSIZEF_SOURCE, 0xfffffffe);
        check_no_size(stream, 3946001204, ACM_STREAMSIZEF_SOURCE);
        check_no_size(stream, MAXDWORD, ACM_STREAMSIZEF_SOURCE);
    }
    OK(acmStreamClose(stream, 0));
    stream = open_stream(&mono48, &mono44);
    for (size_t i = 0; i < COUNT(down); ++i) check_size(stream, down[i][0], ACM_STREAMSIZEF_SOURCE, down[i][1]);
    OK(acmStreamClose(stream, 0));
    stream = open_stream(&narrow, &wide);
    check_size(stream, 15, ACM_STREAMSIZEF_SOURCE, 28);
    check_size(stream, 882, ACM_STREAMSIZEF_SOURCE, 1920);
    OK(acmStreamClose(stream, 0));
}

// Partial units count as whole ones.
static void check_unit_sizes(WAVEFORMATEX *from, WAVEFORMATEX *to, DWORD in, DWORD out)
{
    HACMSTREAM stream = open_stream(from, to);
    for (DWORD units = 1; units <= 3; ++units) {
        check_size(stream, (units - 1) * in + 1, ACM_STREAMSIZEF_SOURCE, units * out);
        check_size(stream, units * in, ACM_STREAMSIZEF_SOURCE, units * out);
        check_size(stream, (units - 1) * out + 1, ACM_STREAMSIZEF_DESTINATION, units * in);
        check_size(stream, units * out, ACM_STREAMSIZEF_DESTINATION, units * in);
    }
    check_no_size(stream, 0, ACM_STREAMSIZEF_SOURCE);
    check_no_size(stream, 0, ACM_STREAMSIZEF_DESTINATION);
    OK(acmStreamClose(stream, 0));
}

static void check_sizes(void)
{
    WAVEFORMATEX from, to;
    for (int i = 0; i < 16; ++i) {
        combine(i, &from, &to);
        check_unit_sizes(&from, &to, from.nBlockAlign, to.nBlockAlign);
    }
    for (int channels = 1; channels <= 2; ++channels) {
        Adpcm packed = adpcm(channels);
        to = pcm(channels, 16);
        check_unit_sizes(&packed.wfx, &to, packed.wfx.nBlockAlign, (DWORD)BlockSamples * to.nBlockAlign);
        HACMSTREAM stream = open_stream(&packed.wfx, &to);
        check_no_size(stream, MAXDWORD, ACM_STREAMSIZEF_SOURCE);
        OK(acmStreamClose(stream, 0));
    }

    // Around the largest DWORD: twice the size, then the same size but rounded up.
    from = pcm(1, 16);
    to = pcm(2, 16);
    HACMSTREAM stream = open_stream(&from, &to);
    check_size(stream, 0x7ffffffe, ACM_STREAMSIZEF_SOURCE, 0xfffffffc);
    check_no_size(stream, 0x7fffffff, ACM_STREAMSIZEF_SOURCE);
    check_no_size(stream, 0x80000000, ACM_STREAMSIZEF_SOURCE);
    check_no_size(stream, MAXDWORD, ACM_STREAMSIZEF_SOURCE);
    OK(acmStreamClose(stream, 0));
    stream = open_stream(&to, &to);
    check_size(stream, 0xfffffffc, ACM_STREAMSIZEF_SOURCE, 0xfffffffc);
    check_no_size(stream, 0xfffffffd, ACM_STREAMSIZEF_SOURCE);
    OK(acmStreamClose(stream, 0));
}

// --- suggestions ------------------------------------------------------------

// A well-formed PCM format of the driver's choice, to which it really converts `from`.
static void check_negotiated(WAVEFORMATEX *from, WAVEFORMATEX *to)
{
    const char *problem = NULL;
    MMRESULT result = MMSYSERR_NOERROR;
    if (to->wFormatTag != WAVE_FORMAT_PCM) problem = "suggested wFormatTag is not PCM";
    else if (to->nChannels != 1 && to->nChannels != 2) problem = "suggested nChannels is not 1 or 2";
    else if (to->wBitsPerSample != 8 && to->wBitsPerSample != 16) problem = "suggested wBitsPerSample is not 8 or 16";
    else if (!to->nSamplesPerSec) problem = "suggested nSamplesPerSec is 0";
    else if (to->nBlockAlign != to->nChannels * to->wBitsPerSample / 8) problem = "suggested nBlockAlign is inconsistent";
    else if (to->nAvgBytesPerSec != (uint64_t)to->nSamplesPerSec * to->nBlockAlign)
        problem = "suggested nAvgBytesPerSec is inconsistent";
    else if ((result = query(from, to)) != MMSYSERR_NOERROR) problem = "no stream opens to the suggested format";
    if (!problem) return;
    fprintf(stderr, "from %u channels, %u bits, %lu Hz to tag %u, %u channels, %u bits, %lu Hz, "
                    "nBlockAlign %u, nAvgBytesPerSec %lu: result %u\n",
            from->nChannels, from->wBitsPerSample, from->nSamplesPerSec, to->wFormatTag, to->nChannels,
            to->wBitsPerSample, to->nSamplesPerSec, to->nBlockAlign, to->nAvgBytesPerSec, result);
    fail(__LINE__, problem);
}

static void check_portable_suggestions(bool reference)
{
    for (int i = 0; i < 16; ++i) {
        WAVEFORMATEX from, wanted;
        combine(i, &from, &wanted);
        AnyFormat format = {.wfx = {.wFormatTag = WAVE_FORMAT_PCM}};
        OK(acmFormatSuggest(NULL, &from, &format.wfx, sizeof(format), ACM_FORMATSUGGESTF_WFORMATTAG));
        check_negotiated(&from, &format.wfx);
        // Unconstrained fields are up to whichever driver answers: Wine's MP3 driver always suggests 16 bits.
        // Ours keeps those of the source.
        if (!reference) check_pcm(&format.wfx, from.nChannels, from.wBitsPerSample, Rate);
        format = (AnyFormat){.wfx = wanted};
        OK(acmFormatSuggest(NULL, &from, &format.wfx, sizeof(format),
                            ACM_FORMATSUGGESTF_WFORMATTAG | ACM_FORMATSUGGESTF_NCHANNELS |
                            ACM_FORMATSUGGESTF_NSAMPLESPERSEC | ACM_FORMATSUGGESTF_WBITSPERSAMPLE));
        check_pcm(&format.wfx, wanted.nChannels, wanted.wBitsPerSample, Rate);
    }
}

// Without flags, whatever the destination held is ignored, and a PCMWAVEFORMAT is enough room.
static void check_default(WAVEFORMATEX *from, int bits)
{
    const Buffer exact = guarded(sizeof(PCMWAVEFORMAT));
    OK(acmFormatSuggest(NULL, from, (WAVEFORMATEX *)exact.data, exact.size, 0));
    check_pcm((WAVEFORMATEX *)exact.data, from->nChannels, bits, Rate);
    release(exact);

    AnyFormat format;
    memset(&format, Canary, sizeof(format));
    OK(acmFormatSuggest(NULL, from, &format.wfx, sizeof(PCMWAVEFORMAT), 0));
    check_pcm(&format.wfx, from->nChannels, bits, Rate);
    CHECK(is_canary((BYTE *)&format + sizeof(PCMWAVEFORMAT), sizeof(format) - sizeof(PCMWAVEFORMAT)));

    memset(&format, 0, sizeof(format));
    OK(acmFormatSuggest(NULL, from, &format.wfx, sizeof(WAVEFORMATEX), 0));
    check_pcm(&format.wfx, from->nChannels, bits, Rate);
    CHECK(format.wfx.cbSize == 0);
}

static MMRESULT suggest(WAVEFORMATEX *from, WAVEFORMATEX wanted, DWORD flags)
{
    AnyFormat format = {.wfx = wanted};
    return acmFormatSuggest(NULL, from, &format.wfx, sizeof(format), flags);
}

static void check_suggestions(void)
{
    WAVEFORMATEX stereo = pcm(2, 16), wanted = stereo;
    for (int i = 0; i < 4; ++i) {
        WAVEFORMATEX from = pcm(i & 1 ? 2 : 1, i & 2 ? 16 : 8);
        check_default(&from, from.wBitsPerSample);
        const Buffer shortest = guarded_copy(&from, sizeof(PCMWAVEFORMAT));
        check_default((WAVEFORMATEX *)shortest.data, from.wBitsPerSample);
        release(shortest);
    }

    // Each constraint on its own.
    AnyFormat format = {.wfx = {.nChannels = 1}};
    OK(acmFormatSuggest(NULL, &stereo, &format.wfx, sizeof(format), ACM_FORMATSUGGESTF_NCHANNELS));
    check_pcm(&format.wfx, 1, 16, Rate);
    format = (AnyFormat){.wfx = {.wBitsPerSample = 8}};
    OK(acmFormatSuggest(NULL, &stereo, &format.wfx, sizeof(format), ACM_FORMATSUGGESTF_WBITSPERSAMPLE));
    check_pcm(&format.wfx, 2, 8, Rate);
    format = (AnyFormat){.wfx = {.nSamplesPerSec = Rate}};
    OK(acmFormatSuggest(NULL, &stereo, &format.wfx, sizeof(format), ACM_FORMATSUGGESTF_NSAMPLESPERSEC));
    check_pcm(&format.wfx, 2, 16, Rate);

    format = (AnyFormat){.wfx = {.nSamplesPerSec = 48000}};
    OK(acmFormatSuggest(NULL, &stereo, &format.wfx, sizeof(format), ACM_FORMATSUGGESTF_NSAMPLESPERSEC));
    check_pcm(&format.wfx, 2, 16, 48000);
    check_negotiated(&stereo, &format.wfx);

    wanted.nSamplesPerSec = 0;
    IMPOSSIBLE(suggest(&stereo, wanted, ACM_FORMATSUGGESTF_NSAMPLESPERSEC));
    wanted.nSamplesPerSec = 0x40000000; // Too many bytes per second for a DWORD
    IMPOSSIBLE(suggest(&stereo, wanted, ACM_FORMATSUGGESTF_NSAMPLESPERSEC));
    wanted.nChannels = 3;
    IMPOSSIBLE(suggest(&stereo, wanted, ACM_FORMATSUGGESTF_NCHANNELS));
    wanted.wBitsPerSample = 24;
    IMPOSSIBLE(suggest(&stereo, wanted, ACM_FORMATSUGGESTF_WBITSPERSAMPLE));
    wanted.wFormatTag = WAVE_FORMAT_ADPCM;
    IMPOSSIBLE(suggest(&stereo, wanted, ACM_FORMATSUGGESTF_WFORMATTAG));

    for (int channels = 1; channels <= 2; ++channels) {
        Adpcm packed = adpcm(channels);
        check_default(&packed.wfx, 16);
        OK(suggest(&packed.wfx, pcm(channels, 16),
                   ACM_FORMATSUGGESTF_WFORMATTAG | ACM_FORMATSUGGESTF_NCHANNELS |
                   ACM_FORMATSUGGESTF_NSAMPLESPERSEC | ACM_FORMATSUGGESTF_WBITSPERSAMPLE));
        IMPOSSIBLE(suggest(&packed.wfx, pcm(3 - channels, 16), ACM_FORMATSUGGESTF_NCHANNELS));
        IMPOSSIBLE(suggest(&packed.wfx, pcm(channels, 8), ACM_FORMATSUGGESTF_WBITSPERSAMPLE));
        IMPOSSIBLE(suggest(&packed.wfx, at_rate(pcm(channels, 16), 2 * Rate), ACM_FORMATSUGGESTF_NSAMPLESPERSEC));
        IMPOSSIBLE(suggest(&packed.wfx, packed.wfx, ACM_FORMATSUGGESTF_WFORMATTAG));
    }

    BAD_FLAG(suggest(&stereo, stereo, 1));
    INVALID(acmFormatSuggest(NULL, NULL, &format.wfx, sizeof(format), 0));
    INVALID(acmFormatSuggest(NULL, &stereo, NULL, sizeof(format), 0));
    memset(&format, Canary, sizeof(format));
    REJECTED(acmFormatSuggest(NULL, &stereo, &format.wfx, sizeof(PCMWAVEFORMAT) - 1, 0));
    CHECK(is_canary((BYTE *)&format, sizeof(format)));
}

// --- refusals ---------------------------------------------------------------

static void refuse(WAVEFORMATEX *from, WAVEFORMATEX *to)
{
    HACMSTREAM stream = NULL;
    IMPOSSIBLE(query(from, to));
    IMPOSSIBLE(acmStreamOpen(&stream, NULL, from, to, NULL, 0, 0, 0));
}

static void check_unsupported(void)
{
    WAVEFORMATEX mono = pcm(1, 16), stereo = pcm(2, 16), bytes = pcm(1, 8), other = mono;
    other.nSamplesPerSec *= 2; // Contradicts nAvgBytesPerSec
    refuse(&mono, &other);
    refuse(&other, &mono);
    other = at_rate(mono, 0);
    refuse(&mono, &other);
    refuse(&other, &mono);
    other = pcm(1, 24);
    refuse(&other, &mono);
    refuse(&mono, &other);
    other = pcm(3, 16);
    refuse(&other, &stereo);
    other = pcm(1, 32);
    other.wFormatTag = WAVE_FORMAT_IEEE_FLOAT;
    refuse(&other, &mono);

    MPEGLAYER3WAVEFORMAT mp3 = {
        .wfx = {WAVE_FORMAT_MPEGLAYER3, 2, 44100, 16000, 1, 0, MPEGLAYER3_WFX_EXTRA_BYTES},
        .wID = MPEGLAYER3_ID_MPEG, .fdwFlags = MPEGLAYER3_FLAG_PADDING_OFF,
        .nBlockSize = 417, .nFramesPerBlock = 1, .nCodecDelay = 1393,
    };
    other = stereo;
    other.nSamplesPerSec = 44100;
    other.nAvgBytesPerSec = 176400;
    refuse(&mp3.wfx, &other);
    IMPOSSIBLE(suggest(&mp3.wfx, other, 0));

    for (int channels = 1; channels <= 2; ++channels) {
        const Adpcm good = adpcm(channels);
        Adpcm bad = good, same = good;
        WAVEFORMATEX to = pcm(channels, 16);
        OK(query(&bad.wfx, &to));
        refuse(&to, &bad.wfx); // There is no encoder
        refuse(&bad.wfx, &same.wfx);
        other = pcm(3 - channels, 16);
        refuse(&bad.wfx, &other);
        other = pcm(channels, 8);
        refuse(&bad.wfx, &other);
        other = at_rate(to, Rate / 2);
        refuse(&bad.wfx, &other);
        other = at_rate(to, Rate * 2);
        refuse(&bad.wfx, &other);

#define MALFORMED(change) do { \
    bad = good; \
    change; \
    refuse(&bad.wfx, &to); \
    IMPOSSIBLE(suggest(&bad.wfx, to, 0)); \
} while (0)
        MALFORMED(bad.wfx.cbSize = 0);
        MALFORMED(bad.wfx.cbSize = 31);
        MALFORMED(bad.wfx.wBitsPerSample = 8);
        MALFORMED(bad.wfx.nBlockAlign = 0);
        MALFORMED(bad.wfx.nBlockAlign = (WORD)(7 * channels - 1));
        MALFORMED(bad.wfx.nBlockAlign = (WORD)(good.wfx.nBlockAlign - channels));
        MALFORMED(bad.samples = 0);
        MALFORMED(bad.samples = BlockSamples - 1);
        MALFORMED(bad.samples = BlockSamples + 1);
        MALFORMED(bad.count = 6);
        MALFORMED(bad.coefficients[6][1] = 232);
#undef MALFORMED
    }

    HACMSTREAM stream = NULL;
    WAVEFILTER filter = {.cbStruct = sizeof(filter), .dwFilterTag = WAVE_FILTER_VOLUME};
    IMPOSSIBLE(acmStreamOpen(&stream, NULL, &mono, &bytes, &filter, 0, 0, 0));
    IMPOSSIBLE(acmStreamOpen(&stream, NULL, &mono, &bytes, NULL, 0, 0, ACM_STREAMOPENF_ASYNC));
    BAD_FLAG(acmStreamOpen(&stream, NULL, &mono, &bytes, NULL, 0, 0, 0x100));
    INVALID(acmStreamOpen(NULL, NULL, &mono, &bytes, NULL, 0, 0, 0));
    INVALID(acmStreamOpen(&stream, NULL, NULL, &bytes, NULL, 0, 0, 0));
    INVALID(acmStreamOpen(&stream, NULL, &mono, NULL, NULL, 0, 0, 0));
}

// --- lifecycle --------------------------------------------------------------

static void check_bad_handle(HACMSTREAM stream, ACMSTREAMHEADER *header)
{
    const ACMSTREAMHEADER before = *header;
    DWORD bytes = 0xdeadbeef;
    BAD_HANDLE(acmStreamSize(stream, 4, &bytes, ACM_STREAMSIZEF_SOURCE));
    CHECK(bytes == 0);
    BAD_HANDLE(acmStreamPrepareHeader(stream, header, 0));
    BAD_HANDLE(acmStreamConvert(stream, header, 0));
    BAD_HANDLE(acmStreamUnprepareHeader(stream, header, 0));
    BAD_HANDLE(acmStreamClose(stream, 0));
    CHECK(memcmp(header, &before, sizeof(before)) == 0);
}

static void check_lifecycle(void)
{
    static BYTE nothing[4096]; // Readable, but not a stream
    WAVEFORMATEX from = pcm(1, 16), to = pcm(2, 8);
    // The formats may be PCMWAVEFORMATs, and need not outlive the call.
    const Buffer shortFrom = guarded_copy(&from, sizeof(PCMWAVEFORMAT)), shortTo = guarded_copy(&to, sizeof(PCMWAVEFORMAT));
    HACMSTREAM stream = NULL, other = open_stream(&from, &to);
    OK(query((WAVEFORMATEX *)shortFrom.data, (WAVEFORMATEX *)shortTo.data));
    OK(acmStreamOpen(&stream, NULL, (WAVEFORMATEX *)shortFrom.data, (WAVEFORMATEX *)shortTo.data, NULL, 0, 0,
                     ACM_STREAMOPENF_NONREALTIME));
    CHECK(stream && stream != other);
    release(shortFrom);
    release(shortTo);

    BYTE input[32] = {0}, expected[32] = {0};
    make_input(input, &from, 16);
    make_expected(expected, &to, input, &from, 16);
    const Buffer source = guarded_copy(input, sizeof(input)), target = guarded(sizeof(expected));
    const ACMSTREAMHEADER original = make_header(source, target);
    ACMSTREAMHEADER header = original;

    RESULT(acmStreamConvert(stream, &header, 0), ACMERR_UNPREPARED);
    RESULT(acmStreamUnprepareHeader(stream, &header, 0), ACMERR_UNPREPARED);
    BAD_FLAG(acmStreamPrepareHeader(stream, &header, 1));
    INVALID(acmStreamPrepareHeader(stream, NULL, 0));
    INVALID(acmStreamConvert(stream, NULL, 0));
    INVALID(acmStreamUnprepareHeader(stream, NULL, 0));
    INVALID(acmStreamSize(stream, 4, NULL, ACM_STREAMSIZEF_SOURCE));
    header.cbStruct = Header - 1;
    INVALID(acmStreamPrepareHeader(stream, &header, 0));
    header.cbStruct = Header;
    header.cbSrcLength = 0;
    INVALID(acmStreamPrepareHeader(stream, &header, 0));
    header.cbSrcLength = 1; // Less than a frame
    IMPOSSIBLE(acmStreamPrepareHeader(stream, &header, 0));
    header.cbSrcLength = original.cbSrcLength;
    check_header(&header, &original);
    CHECK(!(header.fdwStatus & Prepared));

    OK(acmStreamPrepareHeader(stream, &header, 0));
    OK(acmStreamPrepareHeader(stream, &header, 0));
    check_header(&header, &original);
    CHECK((header.fdwStatus & StatusMask) == Prepared);

    // The header belongs to `stream`, although `other` has the same formats.
    REJECTED(acmStreamPrepareHeader(other, &header, 0));
    REJECTED(acmStreamConvert(other, &header, 0));
    REJECTED(acmStreamUnprepareHeader(other, &header, 0));
    check_bad_handle(NULL, &header);
    check_bad_handle((HACMSTREAM)nothing, &header);

    // A copy has the flag, but was never prepared itself.
    ACMSTREAMHEADER copy = header;
    REJECTED(acmStreamPrepareHeader(stream, &copy, 0));
    RESULT(acmStreamConvert(stream, &copy, 0), ACMERR_UNPREPARED);
    RESULT(acmStreamUnprepareHeader(stream, &copy, 0), ACMERR_UNPREPARED);
    CHECK(memcmp(&copy, &header, sizeof(copy)) == 0);

    DWORD bytes = 0xdeadbeef;
    BAD_FLAG(acmStreamSize(stream, 4, &bytes, 2));
    CHECK(bytes == 0);
    BAD_FLAG(acmStreamConvert(stream, &header, 1));
    BAD_FLAG(acmStreamUnprepareHeader(stream, &header, 1));
    BAD_FLAG(acmStreamClose(stream, 1));

    // Other buffers, or longer ones, than were prepared.
#define CHANGED(change) do { \
    const ACMSTREAMHEADER saved = header; \
    change; \
    REJECTED(acmStreamConvert(stream, &header, 0)); \
    INVALID(acmStreamUnprepareHeader(stream, &header, 0)); \
    header = saved; \
} while (0)
    CHANGED(header.pbSrc += 2);
    CHANGED(header.pbDst += 2);
    CHANGED(++header.cbSrcLength);
    CHANGED(++header.cbDstLength);
#undef CHANGED
    check_untouched(target);
    check_output(source, input, sizeof(input));

    // None of the above did any harm. Preparing again keeps DONE. Shorter lengths convert, but must be restored.
    convert(stream, &header, 0, 32, 32);
    check_output(target, expected, 32);
    OK(acmStreamPrepareHeader(stream, &header, 0));
    CHECK((header.fdwStatus & StatusMask) == (Prepared | Done));
    refill(target);
    header.cbSrcLength = 9;
    convert(stream, &header, 0, 8, 8);
    check_output(target, expected, 8);
    INVALID(acmStreamUnprepareHeader(stream, &header, 0));
    header.cbSrcLength = 32;
    header.cbDstLength = 30;
    INVALID(acmStreamUnprepareHeader(stream, &header, 0));
    CHECK(header.fdwStatus & Prepared);
    header.cbDstLength = 32;
    OK(acmStreamUnprepareHeader(stream, &header, 0));
    CHECK((header.fdwStatus & StatusMask) == Done);
    check_header(&header, &original);
    RESULT(acmStreamUnprepareHeader(stream, &header, 0), ACMERR_UNPREPARED);
    RESULT(acmStreamConvert(stream, &header, 0), ACMERR_UNPREPARED);

    // Released by one stream, it can be used with another.
    OK(acmStreamClose(stream, 0));
    check_bad_handle(stream, &header);
    refill(target);
    OK(acmStreamPrepareHeader(other, &header, 0));
    CHECK((header.fdwStatus & StatusMask) == (Prepared | Done));
    convert(other, &header, 0, 32, 32);
    check_output(target, expected, 32);
    OK(acmStreamUnprepareHeader(other, &header, 0));
    OK(acmStreamClose(other, 0));
    check_bad_handle(other, &header);
    release(source);
    release(target);
}

// --- ADPCM ------------------------------------------------------------------

// Coefficients 1 are twice the last sample minus the one before, so with zero nibbles a block goes on as
// it begins, in a straight line: rising on the left, falling on the right.
static void make_line(BYTE *block, int16_t *samples, int channels, int start)
{
    memset(block, 0, (size_t)(256 * channels));
    for (int channel = 0; channel < channels; ++channel) {
        const int step = channel ? -5 : 3;
        const int16_t delta = 16, newer = (int16_t)(start + step), older = (int16_t)start;
        block[channel] = 1;
        memcpy(block + channels + 2 * channel, &delta, 2);
        memcpy(block + 3 * channels + 2 * channel, &newer, 2);
        memcpy(block + 5 * channels + 2 * channel, &older, 2);
        for (int i = 0; i < BlockSamples; ++i) samples[i * channels + channel] = (int16_t)(start + i * step);
    }
}

// With `bad` in place of a source field, the whole call fails and writes nothing. With the field restored,
// the same header converts `in` bytes to the `out` bytes of `expected`.
static void check_bad_field(HACMSTREAM stream, ACMSTREAMHEADER *header, Buffer target, BYTE *field,
                            const void *bad, size_t size, const BYTE *expected, DWORD in, DWORD out)
{
    const ACMSTREAMHEADER before = *header;
    BYTE good[2] = {0};
    CHECK(size <= sizeof(good));
    memcpy(good, field, size);
    memcpy(field, bad, size);
    refill(target);
    header->cbSrcLengthUsed = header->cbDstLengthUsed = MAXDWORD; // Must be reset
    IMPOSSIBLE(acmStreamConvert(stream, header, 0));
    check_untouched(target);
    check_header(header, &before);
    CHECK(header->cbSrcLengthUsed == 0 && header->cbDstLengthUsed == 0);
    CHECK(header->fdwStatus & Prepared);
    memcpy(field, good, size);
    convert(stream, header, 0, in, out);
    check_output(target, expected, out);
}

static void check_adpcm_blocks(void)
{
    enum { Blocks = 3 };
    for (int channels = 1; channels <= 2; ++channels) {
        Adpcm from = adpcm(channels);
        WAVEFORMATEX to = pcm(channels, 16);
        const DWORD in = from.wfx.nBlockAlign, out = (DWORD)BlockSamples * to.nBlockAlign;
        BYTE input[Blocks * 512] = {0};
        int16_t samples[Blocks * BlockSamples * 2] = {0};
        for (int i = 0; i < Blocks; ++i)
            make_line(input + (DWORD)i * in, samples + i * BlockSamples * channels, channels, 1000 * i - 700);
        const BYTE *expected = (const BYTE *)samples;
        transfer(&from.wfx, &to, input, Blocks * in, expected, Blocks * out);

        // Two blocks and a truncated one, which begins with a predictor that does not exist.
        const Buffer source = guarded(2 * in + 88), target = guarded(Blocks * out);
        memcpy(source.data, input, 2 * in);
        const ACMSTREAMHEADER original = make_header(source, target);
        ACMSTREAMHEADER header = original;
        HACMSTREAM stream = open_stream(&from.wfx, &to);
        OK(acmStreamPrepareHeader(stream, &header, 0));
        const struct { DWORD given, room, blocks; } cases[] = {
            {source.size, target.size, 2}, {source.size, 2 * out, 2}, {source.size, 2 * out - 1, 1},
            {2 * in - 1, target.size, 1}, {in, out, 1}, {in, out - 1, 0}, {in - 1, target.size, 0}, {1, 1, 0},
        };
        for (size_t i = 0; i < COUNT(cases); ++i) {
            refill(target);
            header.cbSrcLength = cases[i].given;
            header.cbDstLength = cases[i].room;
            convert(stream, &header, 0, cases[i].blocks * in, cases[i].blocks * out);
            check_output(target, expected, cases[i].blocks * out);
        }
        header.cbSrcLength = original.cbSrcLength;
        header.cbDstLength = original.cbDstLength;

        // A bad predictor or delta of any channel in any block spoils the whole call, but not the header.
        for (DWORD at = 0; at < 2 * in; at += in)
            for (int channel = 0; channel < channels; ++channel) {
                static const BYTE predictors[] = {7, 255};
                static const int16_t deltas[] = {0, -1, -32768};
                BYTE *block = source.data + at;
                for (size_t i = 0; i < COUNT(predictors); ++i)
                    check_bad_field(stream, &header, target, block + channel, &predictors[i], 1, expected, 2 * in, 2 * out);
                for (size_t i = 0; i < COUNT(deltas); ++i)
                    check_bad_field(stream, &header, target, block + channels + 2 * channel, &deltas[i], 2,
                                    expected, 2 * in, 2 * out);
            }
        OK(acmStreamUnprepareHeader(stream, &header, 0));
        OK(acmStreamClose(stream, 0));
        release(source);
        release(target);
    }
}

// --- files ------------------------------------------------------------------

static Buffer read_file(const char *path)
{
    enum { Limit = 16 << 20 };
    FILE *file = fopen(path, "rb");
    if (!file) {
        fprintf(stderr, "cannot open %s\n", path);
        exit(1);
    }
    CHECK(fseek(file, 0, SEEK_END) == 0);
    const long size = ftell(file);
    CHECK(size > 0 && size <= Limit && fseek(file, 0, SEEK_SET) == 0);
    const Buffer content = guarded((DWORD)size);
    CHECK(fread(content.data, 1, content.size, file) == content.size);
    fclose(file);
    return content;
}

static DWORD read32(const BYTE *data)
{
    DWORD value;
    memcpy(&value, data, 4);
    return value;
}

// Find the only chunk `name` of a RIFF WAVE file. The result is a part of `file`.
static Buffer find_chunk(Buffer file, const char *name)
{
    CHECK(file.size >= 12 && !memcmp(file.data, "RIFF", 4) && !memcmp(file.data + 8, "WAVE", 4));
    const DWORD length = read32(file.data + 4);
    CHECK(length >= 4 && length <= file.size - 8);
    const DWORD end = length + 8;
    Buffer found = {0};
    for (DWORD at = 12; at < end;) {
        CHECK(end - at >= 8);
        const DWORD size = read32(file.data + at + 4);
        CHECK(size <= end - at - 8);
        if (!memcmp(file.data + at, name, 4)) {
            CHECK(!found.data);
            found = (Buffer){file.base, file.data + at + 8, size};
        }
        at += 8 + size;
        if (size & 1 && at < end) ++at;
    }
    CHECK(found.data && found.size);
    return found;
}

static void check_file(const char *wavPath, const char *rawPath)
{
    const Buffer wav = read_file(wavPath), raw = read_file(rawPath);
    const Buffer chunk = find_chunk(wav, "fmt "), data = find_chunk(wav, "data");
    AnyFormat from = {0};
    CHECK(chunk.size >= sizeof(WAVEFORMATEX) && chunk.size <= sizeof(from));
    memcpy(&from, chunk.data, chunk.size);
    CHECK(from.wfx.cbSize <= chunk.size - sizeof(WAVEFORMATEX));
    CHECK(from.wfx.wFormatTag == WAVE_FORMAT_ADPCM && from.wfx.nBlockAlign);
    CHECK(from.wfx.nChannels == 1 || from.wfx.nChannels == 2);
    const DWORD in = from.wfx.nBlockAlign, blocks = data.size / in;
    CHECK(blocks && data.size % in == 0 && raw.size % blocks == 0);
    const DWORD out = raw.size / blocks;

    WAVEFORMATEX to = {0};
    OK(acmFormatSuggest(NULL, &from.wfx, &to, sizeof(to), 0));
    check_pcm(&to, from.wfx.nChannels, 16, from.wfx.nSamplesPerSec);
    transfer(&from.wfx, &to, data.data, data.size, raw.data, raw.size);

    // Again as a player does it: one small buffer, and less in the last round.
    const DWORD batch = blocks > 3 ? 3 : 1;
    const Buffer source = guarded(batch * in), target = guarded(batch * out);
    const ACMSTREAMHEADER original = make_header(source, target);
    ACMSTREAMHEADER header = original;
    HACMSTREAM stream = open_stream(&from.wfx, &to);
    OK(acmStreamPrepareHeader(stream, &header, 0));
    for (DWORD at = 0; at < blocks;) {
        const DWORD count = min(batch, blocks - at);
        DWORD flags = ACM_STREAMCONVERTF_BLOCKALIGN;
        if (at == 0) flags |= ACM_STREAMCONVERTF_START;
        if (at + count == blocks) flags |= ACM_STREAMCONVERTF_END;
        memcpy(source.data, data.data + at * in, count * in);
        refill(target);
        header.cbSrcLength = count * in;
        convert(stream, &header, flags, count * in, count * out);
        check_output(target, raw.data + at * out, count * out);
        at += count;
    }
    header.cbSrcLength = original.cbSrcLength;
    OK(acmStreamUnprepareHeader(stream, &header, 0));
    OK(acmStreamClose(stream, 0));
    printf("PASS: %s: %lu blocks, %lu bytes of PCM\n", wavPath, blocks, raw.size);
    release(source);
    release(target);
    release(wav);
    release(raw);
}

// --- main -------------------------------------------------------------------

// Whether the msacm32.dll in use is the one in this program's directory.
static bool is_local(void)
{
    WCHAR program[2048], library[2048];
    const HMODULE module = GetModuleHandleW(L"msacm32.dll");
    CHECK(module);
    DWORD length = GetModuleFileNameW(NULL, program, COUNT(program));
    CHECK(length && length < COUNT(program));
    length = GetModuleFileNameW(module, library, COUNT(library));
    CHECK(length && length < COUNT(library));
    printf("msacm32.dll: %ls\n", library);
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
    const bool reference = argc > 1 && strcmp(argv[1], "--reference") == 0;
    if (reference ? argc != 2 : argc % 2 != 1) {
        fprintf(stderr, "usage: consumer.exe --reference | [WAV RAW]...\n");
        return 2;
    }
    if (is_local() == reference) {
        fprintf(stderr, reference ? "wrong DLL: --reference must not use the msacm32.dll beside this program\n"
                                  : "wrong DLL: not the msacm32.dll beside this program\n");
        return 2;
    }

    check_portable_suggestions(reference);
    passed("PCM suggestions");
    check_pcm_conversions();
    passed("PCM conversions");
    check_rate_conversions();
    check_rate_sizes(reference);
    passed("PCM sample rates");
    if (reference) return 0;

    check_suggestions();
    passed("default and constrained suggestions");
    check_sizes();
    passed("sizes");
    check_partial_conversions();
    passed("partial conversions");
    check_unsupported();
    passed("unsupported formats and flags");
    check_lifecycle();
    passed("stream and header lifecycle");
    check_adpcm_blocks();
    passed("ADPCM blocks");
    for (int i = 1; i < argc; i += 2) check_file(argv[i], argv[i + 1]);
    return 0;
}
