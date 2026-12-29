// Print requests to the launch's print provider. See PrintGrant.fs for the protocol.
//
// Freestanding: no CRT. Winspool serializes every call, so one static frame is
// enough, and it keeps the stack small enough to need no probing.
#include <stdint.h>

extern int64_t RbtResourceCall(int64_t service, int64_t op, void *buffer, int64_t length);

enum {
    SERVICE_PRINT = 3,

    OP_AVAILABLE = 1,
    OP_BEGIN = 2,
    OP_APPEND = 3,
    OP_COMMIT = 4,
    OP_CANCEL = 5,

    JOB_BYTES = 4,
    FRAME_BYTES = 4096,
    MAX_PAYLOAD = FRAME_BYTES - JOB_BYTES
};

enum {
    E_SUCCESS = 0,
    E_ACCESS_DENIED = 5,
    E_INVALID_HANDLE = 6,
    E_INVALID_DATA = 13,
    E_INVALID_PARAMETER = 87,
    E_BUSY = 170,
    E_NOT_ENOUGH_QUOTA = 1816
};

static uint8_t frame[FRAME_BYTES];

// Volatile stores keep the compiler from turning the loop into a memcpy call.
static void Copy(uint8_t *to, const uint8_t *from, uint32_t count)
{
    volatile uint8_t *out = to;
    for (uint32_t i = 0; i < count; i++) out[i] = from[i];
}

static void PutJob(uint32_t job)
{
    frame[0] = (uint8_t)job;
    frame[1] = (uint8_t)(job >> 8);
    frame[2] = (uint8_t)(job >> 16);
    frame[3] = (uint8_t)(job >> 24);
}

static uint32_t GetJob(void)
{
    return (uint32_t)frame[0] | (uint32_t)frame[1] << 8 |
           (uint32_t)frame[2] << 16 | (uint32_t)frame[3] << 24;
}

// Send the frame. A nonnegative result other than `expected` is malformed.
static uint32_t Send(uint32_t op, uint32_t length, int64_t expected)
{
    int64_t result = RbtResourceCall(SERVICE_PRINT, op, frame, length);
    if (result == expected) return E_SUCCESS;
    if (result >= 0) return E_INVALID_DATA;
    switch (result) {
    case -E_INVALID_HANDLE: return E_INVALID_HANDLE;
    case -E_INVALID_PARAMETER: return E_INVALID_PARAMETER;
    case -E_BUSY: return E_BUSY;
    case -E_NOT_ENOUGH_QUOTA: return E_NOT_ENOUGH_QUOTA;
    // Denied (-1), or a failure of the transport itself, whose codes are not Win32 errors.
    default: return E_ACCESS_DENIED;
    }
}

static uint32_t Begin(uint32_t *job)
{
    PutJob(0);
    uint32_t error = Send(OP_BEGIN, JOB_BYTES, JOB_BYTES);
    if (error) return error;
    uint32_t id = GetJob();
    if (id == 0 || id > 0x7FFFFFFFu) return E_INVALID_DATA;
    *job = id;
    return E_SUCCESS;
}

static uint32_t Append(uint32_t job, const uint8_t *data, uint32_t bytes)
{
    while (bytes) {
        uint32_t count = bytes < MAX_PAYLOAD ? bytes : MAX_PAYLOAD;
        PutJob(job);
        Copy(frame + JOB_BYTES, data, count);
        uint32_t error = Send(OP_APPEND, JOB_BYTES + count, 0);
        if (error) return error;
        data += count;
        bytes -= count;
    }
    return E_SUCCESS;
}

// Returns 0 or a Windows error. `job` is written only by a successful begin and
// is unused by availability; `data` and `bytes` are used only by append.
//
// A failed append may have delivered earlier chunks: the caller must cancel the
// job, never commit it.
uint32_t PrintRequest(uint32_t op, uint32_t *job, const void *data, uint32_t bytes)
{
    if (op == OP_AVAILABLE) return Send(OP_AVAILABLE, 0, 0);
    if (op < OP_BEGIN || op > OP_CANCEL || !job) return E_INVALID_PARAMETER;
    if (op == OP_BEGIN) return Begin(job);
    if (*job == 0) return E_INVALID_HANDLE;
    if (op == OP_APPEND) {
        if (bytes && !data) return E_INVALID_PARAMETER;
        return Append(*job, data, bytes);
    }
    PutJob(*job);
    return Send(op, JOB_BYTES, 0);
}
