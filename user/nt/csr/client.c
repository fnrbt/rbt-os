#include <stddef.h>
#include <stdint.h>
#ifdef RBT_CSR_RING_DIRECT
#include "../../dotnet-pal/rbt_ring.h"
#endif

/* The amd64 ABI subset used by the selected, pinned CSR source. */
typedef void VOID, *PVOID, *HANDLE;
typedef uint32_t ULONG, *PULONG;
typedef int32_t LONG, NTSTATUS;
typedef int16_t CSHORT;
typedef uintptr_t ULONG_PTR, *PULONG_PTR, LPC_SIZE_T;
typedef struct { HANDLE UniqueProcess, UniqueThread; } LPC_CLIENT_ID;

#define _In_
#define _In_opt_
#define _Inout_
#define _Inout_opt_
#define _Out_
#define NTAPI
#define LPC_MAX_MESSAGE_LENGTH 512
#define LPC_MAX_DATA_LENGTH (LPC_MAX_MESSAGE_LENGTH - sizeof(PORT_MESSAGE))
#define NTDDI_WS03 0x05020000
#define NTDDI_VERSION NTDDI_WS03
#define ANYSIZE_ARRAY 1
#define MAXSHORT INT16_MAX
#define MAXLONG INT32_MAX
#define C_ASSERT(expr) _Static_assert(expr, #expr)
#define FIELD_OFFSET(type, field) ((LONG)offsetof(type, field))
#define NT_SUCCESS(code) ((code) >= 0)
#define DPRINT(...) ((void)0)
#define DPRINT1(...) ((void)0)

#include "port-message.inc"
#include "csrmsg.h"

#define STATUS_SUCCESS ((NTSTATUS)0)
#define STATUS_INVALID_HANDLE ((NTSTATUS)0xc0000008)
#define STATUS_INVALID_PARAMETER ((NTSTATUS)0xc000000d)
#define STATUS_ACCESS_DENIED ((NTSTATUS)0xc0000022)
#define STATUS_OBJECT_NAME_COLLISION ((NTSTATUS)0xc0000035)
#define STATUS_PORT_DISCONNECTED ((NTSTATUS)0xc0000037)
#define STATUS_REVISION_MISMATCH ((NTSTATUS)0xc0000059)
#define STATUS_INSUFFICIENT_RESOURCES ((NTSTATUS)0xc000009a)

#define CSR_EXCHANGE ((uint8_t *)(uintptr_t)0x8000030000ULL)
#define CAPTURE_START 512u
#define CAPTURE_CAPACITY 3072u
#define FSC_SERVER_ID 0xf5c0u
#define CSR_OPEN 0u
#define CSR_CALL 1u
#define CSR_CLOSE 2u

C_ASSERT(sizeof(PORT_MESSAGE) == 40);
C_ASSERT(FIELD_OFFSET(CSR_API_MESSAGE, CsrCaptureData) == 40);
C_ASSERT(FIELD_OFFSET(CSR_API_MESSAGE, ApiNumber) == 48);
C_ASSERT(FIELD_OFFSET(CSR_API_MESSAGE, Status) == 52);
C_ASSERT(FIELD_OFFSET(CSR_API_MESSAGE, Data) == 64);
C_ASSERT(sizeof(CSR_API_MESSAGE) == 376);
C_ASSERT(FIELD_OFFSET(CSR_CAPTURE_BUFFER, PointerCount) == 16);
C_ASSERT(FIELD_OFFSET(CSR_CAPTURE_BUFFER, BufferEnd) == 24);
C_ASSERT(FIELD_OFFSET(CSR_CAPTURE_BUFFER, PointerOffsetsArray) == 32);
C_ASSERT(FIELD_OFFSET(CSR_CLIENT_CONNECT, ConnectionInfo) == 8);
C_ASSERT(FIELD_OFFSET(CSR_CLIENT_CONNECT, ConnectionInfoSize) == 16);
C_ASSERT(sizeof(CSR_CLIENT_CONNECT) == 24);
C_ASSERT(CAPTURE_START >= sizeof(CSR_API_MESSAGE) && CAPTURE_START + CAPTURE_CAPACITY < 4096);

typedef struct {
    uint8_t *Exchange;
#ifdef RBT_CSR_RING_DIRECT
    rbt_ring Ring;
#endif
} RbtCsr;
extern NTSTATUS CsrTrap(ULONG operation, ULONG length);
__declspec(dllimport) void *memmove(void *, const void *, size_t);

#ifdef RBT_CSR_RING_DIRECT
#define RBT_CSR_TAG_OPEN  0x43530000U
#define RBT_CSR_TAG_CALL  0x43530001U
#define RBT_CSR_TAG_CLOSE 0x43530002U
#define RBT_CSR_TAG_RESP  0x43530003U

static NTSTATUS RbtCsrRingTransact(rbt_ring *ring, uint32_t tag, const void *tx, size_t tx_len,
                                   uint8_t *rx, size_t rx_cap, size_t *rx_len)
{
    int64_t rc = rbt_ring_send(ring, tag, tx, tx_len);
    while (rc == -RBT_RING_EAGAIN) {
        if (rbt_ring_wait(ring, RBT_RING_WRITE) < 0) return STATUS_PORT_DISCONNECTED;
        rc = rbt_ring_send(ring, tag, tx, tx_len);
    }
    if (rc < 0) return STATUS_PORT_DISCONNECTED;

    uint32_t resp_tag = 0;
    rc = rbt_ring_recv(ring, &resp_tag, rx, rx_cap);
    while (rc == -RBT_RING_EAGAIN) {
        if (rbt_ring_wait(ring, RBT_RING_READ) < 0) return STATUS_PORT_DISCONNECTED;
        rc = rbt_ring_recv(ring, &resp_tag, rx, rx_cap);
    }
    if (rc < 12 || resp_tag != RBT_CSR_TAG_RESP) return STATUS_PORT_DISCONNECTED;
    *rx_len = (size_t)rc;
    return *(const NTSTATUS *)(const void *)rx;
}
#endif

static void RtlZeroMemory(void *region, size_t size)
{
    uint8_t *bytes = region;
    for (size_t i = 0; i < size; ++i) bytes[i] = 0;
}

#define RtlMoveMemory memmove

// CsrAllocateCaptureBuffer does the upstream bounds/alignments. This guest
// gets exactly one synchronous allocation, never the process or port heap.
static PCSR_CAPTURE_BUFFER RbtCsrAllocate(RbtCsr *context, ULONG size)
{
    if (size > CAPTURE_CAPACITY) return NULL;
    void *region = context->Exchange + CAPTURE_START;
    RtlZeroMemory(region, size);
    return region;
}

static void CsrFreeCaptureBuffer(RbtCsr *context, PCSR_CAPTURE_BUFFER capture)
{
    RtlZeroMemory(context->Exchange + CAPTURE_START, capture->Size);
}

static void adjustSlots(PCSR_API_MESSAGE message, const CSR_CAPTURE_BUFFER *capture, ULONG_PTR delta)
{
    for (ULONG i = 0; i < capture->PointerCount; ++i)
    {
        ULONG_PTR offset = capture->PointerOffsetsArray[i];
        if (offset) *(ULONG_PTR *)((uint8_t *)message + offset) += delta;
    }
}

static NTSTATUS RbtCsrRequest(RbtCsr *context, PCSR_API_MESSAGE message, PCSR_CAPTURE_BUFFER capture)
{
    // The upstream send has converted pointers to view-relative offsets.
    // The RBT record grants only a capture-relative target to the receiver.
    if (capture) adjustSlots(message, capture, (ULONG_PTR)0 - CAPTURE_START);
    ULONG length = (ULONG)message->Header.u1.s1.TotalLength;
    RtlMoveMemory(context->Exchange, message, length);
    NTSTATUS status = CsrTrap(CSR_CALL, length);
    if (NT_SUCCESS(status)) RtlMoveMemory(message, context->Exchange, length);
    if (capture) adjustSlots(message, capture, CAPTURE_START);
    return status;
}

#include "capture.inc"
#include "connect.inc"

static NTSTATUS negotiate(RbtCsr *context, ULONG serverId, ULONG (*versions)[2])
{
    ULONG size = sizeof(*versions);
    return RbtCsrConnectServer(context, serverId, versions, &size);
}

static int rejectsBadRecord(RbtCsr *context)
{
    PCSR_API_MESSAGE wire = (void *)context->Exchange;
    PCSR_CAPTURE_BUFFER capture = (void *)(context->Exchange + CAPTURE_START);
    const ULONG length = FIELD_OFFSET(CSR_API_MESSAGE, Data) + sizeof(CSR_CLIENT_CONNECT);
    RtlZeroMemory(wire, length);
    wire->Header.u1.s1.DataLength = length - sizeof(PORT_MESSAGE);
    wire->Header.u1.s1.TotalLength = length;
    wire->CsrCaptureData = (void *)(uintptr_t)CAPTURE_START;
    wire->Data.CsrClientConnect.ServerId = FSC_SERVER_ID;
    wire->Data.CsrClientConnect.ConnectionInfo = (void *)(uintptr_t)36; // Inside the relocation table.
    wire->Data.CsrClientConnect.ConnectionInfoSize = 8;
    RtlZeroMemory(capture, 48);
    capture->Size = 48;
    capture->PointerCount = 1;
    capture->PointerOffsetsArray[0] = FIELD_OFFSET(CSR_API_MESSAGE, Data.CsrClientConnect.ConnectionInfo);
    uint8_t *data = (uint8_t *)capture + 40;
    data[0] = 0xA5;
    return CsrTrap(CSR_CALL, length - 1) == STATUS_INVALID_PARAMETER &&
           CsrTrap(CSR_CALL, length) == STATUS_INVALID_PARAMETER &&
           data[0] == 0xA5 && wire->Status == STATUS_SUCCESS &&
           (uintptr_t)wire->Data.CsrClientConnect.ConnectionInfo == 36;
}

int CsrProbe(void)
{
    RbtCsr context = { CSR_EXCHANGE };
    if (CsrTrap(CSR_CALL, 88) != STATUS_INVALID_HANDLE) return 80;
    if (CsrTrap(CSR_OPEN, 0) != STATUS_SUCCESS || CsrTrap(CSR_OPEN, 0) != STATUS_INVALID_HANDLE) return 81;
    if (!rejectsBadRecord(&context)) return 82;

    context.Exchange[CAPTURE_START - 1] = 0x5a;
    context.Exchange[CAPTURE_START + CAPTURE_CAPACITY] = 0xa5;
    ULONG versions[2] = { 1, 3 };
    if (negotiate(&context, FSC_SERVER_ID + 1, &versions) != STATUS_ACCESS_DENIED ||
        versions[0] != 1 || versions[1] != 3) return 83;
    versions[0] = 2;
    if (negotiate(&context, FSC_SERVER_ID, &versions) != STATUS_REVISION_MISMATCH ||
        versions[0] != 2 || versions[1] != 3) return 84;
    versions[0] = 1;
    if (negotiate(&context, FSC_SERVER_ID, &versions) != STATUS_SUCCESS ||
        versions[0] != 1 || versions[1] != CAPTURE_CAPACITY) return 85;
    if (context.Exchange[CAPTURE_START - 1] != 0x5a ||
        context.Exchange[CAPTURE_START + CAPTURE_CAPACITY] != 0xa5) return 86;
    if (negotiate(&context, FSC_SERVER_ID, &versions) != STATUS_OBJECT_NAME_COLLISION) return 87;
    if (CsrTrap(CSR_CLOSE, 0) != STATUS_SUCCESS || CsrTrap(CSR_CLOSE, 0) != STATUS_PORT_DISCONNECTED ||
        CsrTrap(CSR_OPEN, 0) != STATUS_PORT_DISCONNECTED ||
        negotiate(&context, FSC_SERVER_ID, &versions) != STATUS_PORT_DISCONNECTED) return 88;
    return 0;
}
