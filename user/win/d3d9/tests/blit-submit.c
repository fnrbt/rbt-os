// Replaces rbt_submit_desktop.c in blit.sh: sends each frame over standard output to
// blit-replay.fsx, which executes it at once, and receives readbacks on standard input.
// A request is uint32 frame bytes, uint32 readback bytes (0: none), then the frame.
// Only a readback has a reply, which is exactly its bytes.
//
// With D3D9_TRACE_ASYNC, for resident-scene-replay.fsx, bit 31 of the readback bytes marks
// the frames of RbtSubmitDrawGpu. blit-replay.fsx does not know that bit.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>

// The limits of rbt_submit_desktop.c, so that nothing passes here that it refuses.
enum {
    SubmitMinBytes = 28, SubmitMaxBytes = 4194304,
    ReadMaxBytes = 1024, ReadMaxOutput = 262144,
    EnvelopeMagic = 0x31444e52, EnvelopeHeader = 16
};
#ifdef D3D9_TRACE_ASYNC
#define DRAW_ROUTE 0x80000000u
#else
#define DRAW_ROUTE 0u
#endif

static BOOL put(const void *data, DWORD size)
{
    const HANDLE file = GetStdHandle(STD_OUTPUT_HANDLE);
    const BYTE *at = data;
    while (size) {
        DWORD done = 0;
        if (!WriteFile(file, at, size, &done, NULL) || !done || done > size) return FALSE;
        at += done;
        size -= done;
    }
    return TRUE;
}

static BOOL get(void *data, DWORD size)
{
    const HANDLE file = GetStdHandle(STD_INPUT_HANDLE);
    BYTE *at = data;
    while (size) {
        DWORD done = 0;
        if (!ReadFile(file, at, size, &done, NULL) || !done || done > size) return FALSE;
        at += done;
        size -= done;
    }
    return TRUE;
}

static BOOL request(const uint32_t *frame, UINT bytes, UINT outputBytes)
{
    const uint32_t header[2] = {bytes, outputBytes};
    return put(header, sizeof header) && put(frame, bytes);
}

BOOL WINAPI RbtSubmitGpu(HWND window, const uint32_t *frame, UINT bytes)
{
    if (!window || !frame || bytes < SubmitMinBytes || bytes > SubmitMaxBytes || (bytes & 3)) return FALSE;
    return request(frame, bytes, 0);
}

BOOL WINAPI RbtSubmitDrawGpu(HWND window, const uint32_t *frame, UINT bytes)
{
    if (!window || !frame || bytes < SubmitMinBytes || bytes > SubmitMaxBytes || (bytes & 3) || frame[3]) return FALSE;
    return request(frame, bytes, DRAW_ROUTE);
}

BOOL WINAPI RbtReadGpu(HWND window, const uint32_t *frame, UINT bytes, void *output, UINT outputBytes)
{
    if (!window || !frame || bytes < SubmitMinBytes || bytes > ReadMaxBytes || (bytes & 3) ||
        !output || outputBytes < 4 || outputBytes > ReadMaxOutput || (outputBytes & 3)) return FALSE;
    const UINT room = bytes - EnvelopeHeader;
    if (frame[0] != EnvelopeMagic || frame[1] > room || room - frame[1] > 3 || frame[2] || frame[3]) return FALSE;
    return request(frame, bytes, outputBytes) && get(output, outputBytes);
}
