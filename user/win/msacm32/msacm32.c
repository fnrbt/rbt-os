// msacm32.dll: synchronous audio conversion by one built-in driver, the default one.
//
// Acm.fs has the sample arithmetic. This file validates everything that it relies on, and has the
// streams and their prepared headers. Conversions are
//   PCM of 8 or 16 bits, mono or stereo, to any of the same, at any sample rates;
//   Microsoft ADPCM with the standard coefficients, mono or stereo, to 16-bit PCM of as many channels and
//   the same sample rate.
// Only whole units are converted: a PCM frame, or an ADPCM block. Sample rates change by repeating or dropping
// frames, without interpolation, and each call starts afresh. So a stream has no state to start or end.
// There are no other codecs, filters, drivers or async streams.
#define WIN32_LEAN_AND_MEAN
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <mmsystem.h>
#include <mmreg.h>
#include <msacm.h>

enum { Coefficients = 7, AdpcmExtra = 4 + Coefficients * 4, AdpcmHeader = 7 }; // AdpcmHeader is per channel.
_Static_assert(sizeof(ACMSTREAMHEADER) == 124 && offsetof(ACMSTREAMHEADER, pbSrc) == 16 &&
               offsetof(ACMSTREAMHEADER, pbDst) == 40 && offsetof(ACMSTREAMHEADER, dwReservedDriver) == 64,
               "ACMSTREAMHEADER layout");
_Static_assert(sizeof(PCMWAVEFORMAT) == 16 && offsetof(WAVEFORMATEX, cbSize) == 16 && sizeof(WAVEFORMATEX) == 18 &&
               offsetof(ADPCMWAVEFORMAT, wSamplesPerBlock) == 18 && offsetof(ADPCMWAVEFORMAT, wNumCoef) == 20 &&
               offsetof(ADPCMWAVEFORMAT, aCoef) == 22 && AdpcmExtra == 32, "wave format layouts");

void WINAPI RbtAcmPcm(const BYTE *src, BYTE *dst, int64_t frames, int64_t srcChannels, int64_t srcBits,
                      int64_t dstChannels, int64_t dstBits);
// Returns the number of source frames consumed in the low 32 bits, and of `dst` frames written in the high 32, both
// unsigned. `frames` and `room`, that of `dst` in frames, are DWORDs and may be 0.
uint64_t WINAPI RbtAcmResample(const BYTE *src, BYTE *dst, int64_t frames, int64_t room, int64_t srcRate,
                               int64_t dstRate, int64_t srcChannels, int64_t srcBits, int64_t dstChannels,
                               int64_t dstBits);
void WINAPI RbtAcmAdpcm(const BYTE *src, BYTE *dst, int64_t blocks, int64_t channels, int64_t blockBytes);

struct Format { BOOL adpcm; DWORD channels, rate, bits, align, samples; }; // `samples` are per unit.

// If the rates are equal, each `srcUnit` bytes become `dstUnit` bytes. Otherwise these are single PCM frames.
struct Plan { BOOL adpcm; DWORD srcChannels, srcBits, dstChannels, dstBits, srcUnit, dstUnit, srcRate, dstRate; };

// What is used of an ACMSTREAMHEADER, as read once under the lock.
struct Header { BYTE *src, *dst; DWORD srcLength, dstLength, status; };

struct Prepared {
    struct Prepared *next;
    const ACMSTREAMHEADER *header; // Only compared: the application may have freed it.
    struct Header original;
    BOOL busy; // Being converted without the lock, so it and its stream must stay.
};

struct Stream {
    struct Stream *next;
    uintptr_t id; // The handle: never a pointer, and never reused.
    struct Plan plan;
    struct Prepared *prepared;
};

// Guards all of the below, and the fields of the ACMSTREAMHEADER passed to a call. Sample buffers are
// not accessed under it.
static CRITICAL_SECTION lock;
static struct Stream *streams;
static uintptr_t lastId;

static void *allocate(size_t size) { return HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, size); }
static void release(void *memory) { if (memory) HeapFree(GetProcessHeap(), 0, memory); }

// --- formats --------------------------------------------------------------------

static int16_t read16(const BYTE *at) { return (int16_t)(at[0] | at[1] << 8); }

static BOOL make_pcm(DWORD channels, DWORD rate, DWORD bits, struct Format *out)
{
    if ((channels != 1 && channels != 2) || (bits != 8 && bits != 16) || !rate) return FALSE;
    const DWORD align = channels * bits / 8;
    if (rate > UINT32_MAX / align) return FALSE; // nAvgBytesPerSec
    *out = (struct Format){FALSE, channels, rate, bits, align, 1};
    return TRUE;
}

static BOOL parse_adpcm(const WAVEFORMATEX *format, struct Format *out)
{
    static const int16_t standard[Coefficients * 2] = {256, 0, 512, -256, 0, 0, 192, 64, 240, 0, 460, -208, 392, -232};
    const DWORD channels = format->nChannels, align = format->nBlockAlign;
    if ((channels != 1 && channels != 2) || format->wBitsPerSample != 4 || !format->nSamplesPerSec ||
        align < AdpcmHeader * channels || format->cbSize != AdpcmExtra) return FALSE;
    const ADPCMWAVEFORMAT *adpcm = (const ADPCMWAVEFORMAT *)format;
    const DWORD samples = (align - AdpcmHeader * channels) * 2 / channels + 2; // The header has two.
    if (adpcm->wSamplesPerBlock != samples || adpcm->wNumCoef != Coefficients) return FALSE;
    const BYTE *pairs = (const BYTE *)format + offsetof(ADPCMWAVEFORMAT, aCoef);
    for (DWORD i = 0; i < Coefficients * 2; ++i)
        if (read16(pairs + i * 2) != standard[i]) return FALSE;
    *out = (struct Format){TRUE, channels, format->nSamplesPerSec, 4, align, samples};
    return TRUE;
}

// Reads no more than 16 bytes of PCM, which may be a PCMWAVEFORMAT.
static BOOL parse(const WAVEFORMATEX *format, struct Format *out)
{
    if (format->wFormatTag == WAVE_FORMAT_ADPCM) return parse_adpcm(format, out);
    return format->wFormatTag == WAVE_FORMAT_PCM &&
           make_pcm(format->nChannels, format->nSamplesPerSec, format->wBitsPerSample, out) &&
           format->nBlockAlign == out->align && format->nAvgBytesPerSec == out->rate * out->align;
}

static BOOL make_plan(const struct Format *src, const struct Format *dst, struct Plan *out)
{
    if (dst->adpcm) return FALSE;
    if (src->adpcm && (dst->bits != 16 || dst->channels != src->channels || dst->rate != src->rate)) return FALSE;
    *out = (struct Plan){src->adpcm, src->channels, src->bits, dst->channels, dst->bits,
                         src->align, src->samples * dst->align, src->rate, dst->rate};
    return TRUE;
}

MMRESULT ACMAPI acmFormatSuggest(HACMDRIVER had, LPWAVEFORMATEX pwfxSrc, LPWAVEFORMATEX pwfxDst, DWORD cbwfxDst,
                                 DWORD fdwSuggest)
{
    const DWORD known = ACM_FORMATSUGGESTF_WFORMATTAG | ACM_FORMATSUGGESTF_NCHANNELS |
                        ACM_FORMATSUGGESTF_NSAMPLESPERSEC | ACM_FORMATSUGGESTF_WBITSPERSAMPLE;
    if (had) return MMSYSERR_INVALHANDLE; // No function gives out driver handles.
    if (fdwSuggest & ~known) return MMSYSERR_INVALFLAG;
    if (!pwfxSrc || !pwfxDst || cbwfxDst < sizeof(PCMWAVEFORMAT)) return MMSYSERR_INVALPARAM;

    struct Format src, dst;
    struct Plan plan;
    if (!parse(pwfxSrc, &src)) return ACMERR_NOTPOSSIBLE;
    if ((fdwSuggest & ACM_FORMATSUGGESTF_WFORMATTAG) && pwfxDst->wFormatTag != WAVE_FORMAT_PCM)
        return ACMERR_NOTPOSSIBLE;
    const DWORD channels = fdwSuggest & ACM_FORMATSUGGESTF_NCHANNELS ? pwfxDst->nChannels : src.channels;
    const DWORD rate = fdwSuggest & ACM_FORMATSUGGESTF_NSAMPLESPERSEC ? pwfxDst->nSamplesPerSec : src.rate;
    const DWORD bits = fdwSuggest & ACM_FORMATSUGGESTF_WBITSPERSAMPLE ? pwfxDst->wBitsPerSample
                       : src.adpcm ? 16 : src.bits;
    if (!make_pcm(channels, rate, bits, &dst) || !make_plan(&src, &dst, &plan)) return ACMERR_NOTPOSSIBLE;

    pwfxDst->wFormatTag = WAVE_FORMAT_PCM;
    pwfxDst->nChannels = (WORD)dst.channels;
    pwfxDst->nSamplesPerSec = dst.rate;
    pwfxDst->nAvgBytesPerSec = dst.rate * dst.align;
    pwfxDst->nBlockAlign = (WORD)dst.align;
    pwfxDst->wBitsPerSample = (WORD)dst.bits;
    if (cbwfxDst >= sizeof(WAVEFORMATEX)) pwfxDst->cbSize = 0;
    return MMSYSERR_NOERROR;
}

// --- streams --------------------------------------------------------------------

// Lock held.
static struct Stream *find_stream(HACMSTREAM has)
{
    struct Stream *stream = streams;
    while (stream && stream->id != (uintptr_t)has) stream = stream->next;
    return stream;
}

// Lock held.
static struct Prepared *find_prepared(const struct Stream *stream, const ACMSTREAMHEADER *header)
{
    struct Prepared *entry = stream->prepared;
    while (entry && entry->header != header) entry = entry->next;
    return entry;
}

static void free_stream(struct Stream *stream)
{
    while (stream->prepared) {
        struct Prepared *entry = stream->prepared;
        stream->prepared = entry->next;
        release(entry);
    }
    release(stream);
}

MMRESULT ACMAPI acmStreamOpen(LPHACMSTREAM phas, HACMDRIVER had, LPWAVEFORMATEX pwfxSrc, LPWAVEFORMATEX pwfxDst,
                              LPWAVEFILTER pwfltr, DWORD_PTR dwCallback, DWORD_PTR dwInstance, DWORD fdwOpen)
{
    (void)dwInstance; // Only for callbacks
    const DWORD known = ACM_STREAMOPENF_QUERY | ACM_STREAMOPENF_ASYNC | ACM_STREAMOPENF_NONREALTIME | CALLBACK_TYPEMASK;
    const BOOL query = (fdwOpen & ACM_STREAMOPENF_QUERY) != 0; // Ignores `phas`.
    if (fdwOpen & ~known) return MMSYSERR_INVALFLAG;
    if (!query) {
        if (!phas) return MMSYSERR_INVALPARAM;
        *phas = NULL;
    }
    if (had) return MMSYSERR_INVALHANDLE;
    if (!pwfxSrc || !pwfxDst) return MMSYSERR_INVALPARAM;
    if ((fdwOpen & ACM_STREAMOPENF_ASYNC) || pwfltr) return ACMERR_NOTPOSSIBLE;
    // Synchronous streams never call back, so asking for it is a mistake.
    if (dwCallback || (fdwOpen & CALLBACK_TYPEMASK)) return MMSYSERR_INVALPARAM;

    struct Format src, dst;
    struct Plan plan;
    if (!parse(pwfxSrc, &src) || !parse(pwfxDst, &dst) || !make_plan(&src, &dst, &plan)) return ACMERR_NOTPOSSIBLE;
    if (query) return MMSYSERR_NOERROR;

    struct Stream *stream = allocate(sizeof *stream);
    if (!stream) return MMSYSERR_NOMEM;
    stream->plan = plan;
    EnterCriticalSection(&lock);
    const uintptr_t id = ++lastId;
    stream->id = id;
    stream->next = streams;
    streams = stream;
    LeaveCriticalSection(&lock);
    *phas = (HACMSTREAM)id;
    return MMSYSERR_NOERROR;
}

// Headers that are still prepared are forgotten, but not accessed.
MMRESULT ACMAPI acmStreamClose(HACMSTREAM has, DWORD fdwClose)
{
    MMRESULT result = MMSYSERR_NOERROR;
    EnterCriticalSection(&lock);
    struct Stream *stream = find_stream(has);
    if (!stream) result = MMSYSERR_INVALHANDLE;
    else if (fdwClose) result = MMSYSERR_INVALFLAG;
    else {
        for (const struct Prepared *entry = stream->prepared; entry; entry = entry->next)
            if (entry->busy) result = ACMERR_BUSY;
    }
    if (result == MMSYSERR_NOERROR) {
        struct Stream **link = &streams;
        while (*link != stream) link = &(*link)->next;
        *link = stream->next;
    }
    LeaveCriticalSection(&lock);
    if (result == MMSYSERR_NOERROR) free_stream(stream);
    return result;
}

// In both directions, a partial unit of input counts as a whole one if the rates are equal, and is ignored
// otherwise. With unequal rates, the scaled size is rounded up to a byte, then down to a frame. As in Wine, a
// result of 0 is a success then, but is refused with equal rates.
MMRESULT ACMAPI acmStreamSize(HACMSTREAM has, DWORD cbInput, LPDWORD pdwOutputBytes, DWORD fdwSize)
{
    if (!pdwOutputBytes) return MMSYSERR_INVALPARAM;
    *pdwOutputBytes = 0;
    DWORD from = 0, to = 0, fromRate = 0, toRate = 0;
    EnterCriticalSection(&lock);
    const struct Stream *stream = find_stream(has);
    if (stream) {
        const BOOL forward = fdwSize == ACM_STREAMSIZEF_SOURCE;
        from = forward ? stream->plan.srcUnit : stream->plan.dstUnit;
        to = forward ? stream->plan.dstUnit : stream->plan.srcUnit;
        fromRate = forward ? stream->plan.srcRate : stream->plan.dstRate;
        toRate = forward ? stream->plan.dstRate : stream->plan.srcRate;
    }
    LeaveCriticalSection(&lock);
    if (!from) return MMSYSERR_INVALHANDLE;
    if (fdwSize != ACM_STREAMSIZEF_SOURCE && fdwSize != ACM_STREAMSIZEF_DESTINATION) return MMSYSERR_INVALFLAG;
    uint64_t bytes;
    if (fromRate == toRate) bytes = ((uint64_t)cbInput + from - 1) / from * to;
    else {
        // make_pcm has checked that toRate * to fits in a DWORD, so the sum is at most
        // (2^32 - 1)^2 + 2^32 - 2, which is below 2^64.
        const uint64_t scaled = (uint64_t)(cbInput / from) * (toRate * to);
        bytes = (scaled + fromRate - 1) / fromRate;
        bytes -= bytes % to;
    }
    if ((!bytes && fromRate == toRate) || bytes > UINT32_MAX) return ACMERR_NOTPOSSIBLE;
    *pdwOutputBytes = (DWORD)bytes;
    return MMSYSERR_NOERROR;
}

// --- headers --------------------------------------------------------------------

// The checks that all header functions begin with. Lock held.
static MMRESULT read_header(const struct Stream *stream, const ACMSTREAMHEADER *header, DWORD flags, DWORD known,
                            struct Header *out)
{
    if (!stream) return MMSYSERR_INVALHANDLE;
    if (flags & ~known) return MMSYSERR_INVALFLAG;
    if (!header || header->cbStruct < sizeof *header) return MMSYSERR_INVALPARAM;
    out->src = header->pbSrc;
    out->dst = header->pbDst;
    out->srcLength = header->cbSrcLength;
    out->dstLength = header->cbDstLength;
    out->status = header->fdwStatus;
    return MMSYSERR_NOERROR;
}

static BOOL is_range(const void *at, size_t size) { return at && size && size <= UINTPTR_MAX - (uintptr_t)at; }

static BOOL overlap(const void *a, size_t aSize, const void *b, size_t bSize)
{
    return (uintptr_t)a < (uintptr_t)b + bSize && (uintptr_t)b < (uintptr_t)a + aSize;
}

static BOOL can_prepare(const ACMSTREAMHEADER *header, const struct Header *now)
{
    return is_range(now->src, now->srcLength) && is_range(now->dst, now->dstLength) &&
           !overlap(now->src, now->srcLength, now->dst, now->dstLength) &&
           !overlap(header, sizeof *header, now->src, now->srcLength) &&
           !overlap(header, sizeof *header, now->dst, now->dstLength);
}

// While prepared, the buffers may be used in part, but not moved or extended.
static BOOL is_within(const struct Header *now, const struct Header *original)
{
    return now->src == original->src && now->dst == original->dst &&
           now->srcLength <= original->srcLength && now->dstLength <= original->dstLength;
}

MMRESULT ACMAPI acmStreamPrepareHeader(HACMSTREAM has, LPACMSTREAMHEADER pash, DWORD fdwPrepare)
{
    struct Header now;
    EnterCriticalSection(&lock);
    struct Stream *stream = find_stream(has), *owner = streams;
    struct Prepared *entry = NULL;
    MMRESULT result = read_header(stream, pash, fdwPrepare, 0, &now);
    if (result != MMSYSERR_NOERROR) goto unlock;
    for (; owner; owner = owner->next)
        if ((entry = find_prepared(owner, pash))) break;
    if (entry && entry->busy) result = ACMERR_BUSY;
    else if (entry && owner != stream) result = MMSYSERR_INVALPARAM;
    else if (now.status & ACMSTREAMHEADER_STATUSF_PREPARED) {
        // Already prepared, unless the flag is forged, copied, or left from a closed stream.
        if (!entry || !is_within(&now, &entry->original)) result = MMSYSERR_INVALPARAM;
    } else if (!can_prepare(pash, &now)) result = MMSYSERR_INVALPARAM;
    else if (now.srcLength < stream->plan.srcUnit) result = ACMERR_NOTPOSSIBLE; // Later uses may be this short.
    else {
        // An entry whose header lacks the flag is of an abandoned header at the same address.
        if (!entry) {
            entry = allocate(sizeof *entry);
            if (!entry) {
                result = MMSYSERR_NOMEM;
                goto unlock;
            }
            entry->header = pash;
            entry->next = stream->prepared;
            stream->prepared = entry;
        }
        entry->original = now;
        pash->fdwStatus = (now.status & ACMSTREAMHEADER_STATUSF_DONE) | ACMSTREAMHEADER_STATUSF_PREPARED;
    }
unlock:
    LeaveCriticalSection(&lock);
    return result;
}

MMRESULT ACMAPI acmStreamUnprepareHeader(HACMSTREAM has, LPACMSTREAMHEADER pash, DWORD fdwUnprepare)
{
    struct Header now;
    EnterCriticalSection(&lock);
    struct Stream *stream = find_stream(has);
    struct Prepared *entry = NULL;
    MMRESULT result = read_header(stream, pash, fdwUnprepare, 0, &now);
    if (result != MMSYSERR_NOERROR) goto unlock;
    if (now.status & ACMSTREAMHEADER_STATUSF_PREPARED) entry = find_prepared(stream, pash);
    if (!entry) result = ACMERR_UNPREPARED;
    else if (entry->busy) result = ACMERR_BUSY;
    else if (!is_within(&now, &entry->original) || !is_within(&entry->original, &now)) result = MMSYSERR_INVALPARAM;
    else {
        struct Prepared **link = &stream->prepared;
        while (*link != entry) link = &(*link)->next;
        *link = entry->next;
        release(entry);
        pash->fdwStatus = now.status & ~(DWORD)ACMSTREAMHEADER_STATUSF_PREPARED;
    }
unlock:
    LeaveCriticalSection(&lock);
    return result;
}

// Each block begins with a predictor index per channel, then a 16-bit delta per channel.
static BOOL are_blocks_valid(const BYTE *block, DWORD count, DWORD channels, DWORD size)
{
    for (; count; --count, block += size)
        for (DWORD i = 0; i < channels; ++i)
            if (block[i] >= Coefficients || read16(block + channels + i * 2) <= 0) return FALSE;
    return TRUE;
}

// ACM_STREAMCONVERTF_BLOCKALIGN, START and END change nothing: units are always whole, and no call depends on
// an earlier one.
MMRESULT ACMAPI acmStreamConvert(HACMSTREAM has, LPACMSTREAMHEADER pash, DWORD fdwConvert)
{
    const DWORD known = ACM_STREAMCONVERTF_BLOCKALIGN | ACM_STREAMCONVERTF_START | ACM_STREAMCONVERTF_END;
    struct Header now;
    struct Plan plan = {0};
    struct Prepared *entry = NULL;
    EnterCriticalSection(&lock);
    const struct Stream *stream = find_stream(has);
    MMRESULT result = read_header(stream, pash, fdwConvert, known, &now);
    if (result == MMSYSERR_NOERROR) {
        if (now.status & ACMSTREAMHEADER_STATUSF_PREPARED) entry = find_prepared(stream, pash);
        if (!entry) result = ACMERR_UNPREPARED;
        else if (entry->busy) result = ACMERR_BUSY;
        else if (!is_within(&now, &entry->original)) result = MMSYSERR_INVALPARAM;
        else {
            plan = stream->plan;
            entry->busy = TRUE;
        }
    }
    LeaveCriticalSection(&lock);
    if (result != MMSYSERR_NOERROR) return result;

    const DWORD available = now.srcLength / plan.srcUnit, room = now.dstLength / plan.dstUnit;
    const DWORD units = available < room ? available : room;
    DWORD consumed = units, written = units;
    DWORD status = now.status & ~(DWORD)ACMSTREAMHEADER_STATUSF_DONE;
    if (plan.adpcm && !are_blocks_valid(now.src, units, plan.srcChannels, plan.srcUnit)) {
        result = ACMERR_NOTPOSSIBLE;
        consumed = written = 0;
    } else {
        if (plan.srcRate != plan.dstRate) {
            // If `dst` fills up, it may end with some repeats of a frame not consumed.
            const uint64_t counts = RbtAcmResample(now.src, now.dst, available, room, plan.srcRate, plan.dstRate,
                                                   plan.srcChannels, plan.srcBits, plan.dstChannels, plan.dstBits);
            consumed = (DWORD)counts;
            written = (DWORD)(counts >> 32);
        } else if (units && plan.adpcm) RbtAcmAdpcm(now.src, now.dst, units, plan.srcChannels, plan.srcUnit);
        else if (units) RbtAcmPcm(now.src, now.dst, units, plan.srcChannels, plan.srcBits, plan.dstChannels, plan.dstBits);
        status |= ACMSTREAMHEADER_STATUSF_DONE;
    }

    EnterCriticalSection(&lock);
    pash->cbSrcLengthUsed = consumed * plan.srcUnit; // Neither exceeds its buffer's length.
    pash->cbDstLengthUsed = written * plan.dstUnit;
    pash->fdwStatus = status;
    entry->busy = FALSE;
    LeaveCriticalSection(&lock);
    return result;
}

BOOL WINAPI DllMain(HINSTANCE, DWORD reason, LPVOID terminating)
{
    if (reason == DLL_PROCESS_ATTACH) InitializeCriticalSection(&lock);
    else if (reason == DLL_PROCESS_DETACH && !terminating) {
        while (streams) {
            struct Stream *stream = streams;
            streams = stream->next;
            free_stream(stream);
        }
        DeleteCriticalSection(&lock);
    }
    return TRUE;
}
