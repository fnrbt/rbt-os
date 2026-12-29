// The native test's KERNEL32, and an RbtResourceCall that asks integration.fsx over shared memory.
// Nothing here decides about printing: every answer comes from the peer's PrintGrant.fs.
#define _KERNEL32_ // Define these functions instead of importing them.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stddef.h>
#include <stdint.h>

BOOL WINAPI DllMain(HINSTANCE, DWORD, LPVOID); // winspool.c
extern IMAGE_DOS_HEADER __ImageBase;

static int violations;

// --- the mailbox ----------------------------------------------------------------------

enum { Idle, Request, MaxPayload = 4096 };

// integration.fsx uses the same offsets.
struct Mailbox {
    uint32_t state; // The guest stores Request, the peer stores Idle once the reply is complete.
    int64_t service, op, argument, length, result;
    BYTE reserved[4096 - 48];
    BYTE payload[MaxPayload];
};
_Static_assert(offsetof(struct Mailbox, service) == 8 && offsetof(struct Mailbox, result) == 40, "header");
_Static_assert(offsetof(struct Mailbox, payload) == 4096 && sizeof(struct Mailbox) == 8192, "payload");

static struct Mailbox *const mailbox = (struct Mailbox *)MAILBOX;

static int64_t exchange(int64_t service, int64_t op, int64_t argument, const void *data, int64_t length)
{
    mailbox->service = service;
    mailbox->op = op;
    mailbox->argument = argument;
    mailbox->length = length; // The peer rejects one that is out of range.
    if (length > 0 && length <= MaxPayload)
        for (int64_t i = 0; i < length; ++i) mailbox->payload[i] = ((const BYTE *)data)[i];
    __atomic_store_n(&mailbox->state, Request, __ATOMIC_RELEASE);
    while (__atomic_load_n(&mailbox->state, __ATOMIC_ACQUIRE) != Idle) __builtin_ia32_pause();
    return mailbox->result;
}

// --- the library's lock ---------------------------------------------------------------

static CRITICAL_SECTION *live; // The only one, while it is initialized
static BOOL held, unloading;

static void expect(BOOL condition) { if (!condition) ++violations; }

void WINAPI InitializeCriticalSection(CRITICAL_SECTION *section)
{
    expect(section && !live);
    live = section;
    held = FALSE;
}

void WINAPI DeleteCriticalSection(CRITICAL_SECTION *section)
{
    expect(section && section == live && !held);
    live = NULL;
}

void WINAPI EnterCriticalSection(CRITICAL_SECTION *section)
{
    expect(section && section == live && !held); // The library has no reason to nest.
    held = TRUE;
}

void WINAPI LeaveCriticalSection(CRITICAL_SECTION *section)
{
    expect(section && section == live && held);
    held = FALSE;
}

// --- the rest of KERNEL32 -------------------------------------------------------------

static DWORD lastError;

DWORD WINAPI GetLastError(void) { return lastError; }
void WINAPI SetLastError(DWORD error) { lastError = error; }

BOOL WINAPI DisableThreadLibraryCalls(HMODULE module)
{
    expect(module == (HMODULE)&__ImageBase);
    return TRUE;
}

// --- the system call ------------------------------------------------------------------

int64_t RbtResourceCall(int64_t service, int64_t op, void *buffer, int64_t length)
{
    expect(held || unloading); // transport.c has one static frame, so its calls must be serialized.
    const int64_t result = exchange(service, op, 0, buffer, length);
    // As the pager does, publish only as many bytes as the result says.
    if (result > 0 && result <= length)
        for (int64_t i = 0; i < result; ++i) ((BYTE *)buffer)[i] = mailbox->payload[i];
    return result;
}

// --- for consumer.c -------------------------------------------------------------------

enum { ServiceTest = 0x54455354, OpGrant = 1, OpRevoke, OpOutputSize, OpOutputEquals };

void TestGrant(unsigned bytes) { exchange(ServiceTest, OpGrant, bytes, NULL, 0); }
void TestRevoke(void) { exchange(ServiceTest, OpRevoke, 0, NULL, 0); }

int TestOutput(const void *data, unsigned bytes)
{
    // The size is 0 only if nothing was committed: an empty document counts as -1.
    if (exchange(ServiceTest, OpOutputSize, 0, NULL, 0) != bytes) return FALSE;
    for (unsigned at = 0; at < bytes; at += MaxPayload) {
        const unsigned count = bytes - at < MaxPayload ? bytes - at : MaxPayload;
        if (exchange(ServiceTest, OpOutputEquals, at, (const BYTE *)data + at, count) != 1) return FALSE;
    }
    return TRUE;
}

int TestLoad(void)
{
    return DllMain((HINSTANCE)&__ImageBase, DLL_PROCESS_ATTACH, NULL) && live && !violations;
}

int TestUnload(void)
{
    unloading = TRUE; // No other call can be running, so this one needs no lock.
    const BOOL done = DllMain((HINSTANCE)&__ImageBase, DLL_PROCESS_DETACH, NULL);
    unloading = FALSE;
    return done && !live && !violations;
}
