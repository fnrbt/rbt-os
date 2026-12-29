// What clipboard.c needs from KERNEL32 and the rest of USER32, and a WindowCall that asks
// integration.fsx over shared memory. Nothing here decides about the clipboard.
#define _KERNEL32_ // Define these functions instead of importing them.
#define WINUSERAPI
#include <windows.h>
#include <stddef.h>
#include <stdint.h>
#include "../../win_protocol.h"

LRESULT CALLBACK TestWindowProc(HWND, UINT, WPARAM, LPARAM); // consumer.c

static int violations;

static BOOL expect(BOOL condition)
{
    if (!condition) ++violations;
    return condition;
}

// --- the system call ------------------------------------------------------------------

enum { Idle, Request };

// integration.fsx uses the same offsets. The page after this one is the transfer page, which
// clipboard.c accesses at its production address.
struct Mailbox {
    uint32_t state; // The guest stores Request, the peer stores Idle once the reply is complete.
    uint32_t words[8];
    int64_t result;
};
_Static_assert(offsetof(struct Mailbox, words) == 4 && offsetof(struct Mailbox, result) == 40, "header");
_Static_assert(MAILBOX + 4096 == WIN_CLIPBOARD_BASE, "transfer page");

static struct Mailbox *const mailbox = (struct Mailbox *)MAILBOX;
static unsigned calls;

int64_t WindowCall(const uint32_t *words)
{
    ++calls;
    for (int i = 0; i < 8; ++i) mailbox->words[i] = words[i];
    __atomic_store_n(&mailbox->state, Request, __ATOMIC_RELEASE);
    while (__atomic_load_n(&mailbox->state, __ATOMIC_ACQUIRE) != Idle) __builtin_ia32_pause();
    return mailbox->result;
}

// --- movable memory -------------------------------------------------------------------

enum { Blocks = 32, BlockBytes = 256 };

// Handles are neither addresses nor ever reused, so a stale one stays invalid.
static struct Block {
    HGLOBAL handle;
    SIZE_T bytes;
    unsigned locks;
    _Alignas(16) BYTE data[BlockBytes];
} blocks[Blocks];
static uintptr_t lastHandle = 0x40000000;

static struct Block *find(HGLOBAL handle)
{
    for (int i = 0; handle && i < Blocks; ++i)
        if (blocks[i].handle == handle) return &blocks[i];
    return NULL;
}

static struct Block *use(HGLOBAL handle)
{
    struct Block *block = find(handle);
    expect(block != NULL);
    return block;
}

static void fill(struct Block *block, BYTE value)
{
    for (int i = 0; i < BlockBytes; ++i) block->data[i] = value;
}

HGLOBAL WINAPI GlobalAlloc(UINT flags, SIZE_T bytes)
{
    if (!expect(flags == GMEM_MOVEABLE && bytes && bytes <= BlockBytes)) return NULL;
    for (int i = 0; i < Blocks; ++i) {
        if (blocks[i].handle) continue;
        fill(&blocks[i], 0xcc);
        blocks[i].handle = (HGLOBAL)(lastHandle += 16);
        blocks[i].bytes = bytes;
        return blocks[i].handle;
    }
    expect(FALSE);
    return NULL;
}

HGLOBAL WINAPI GlobalFree(HGLOBAL handle)
{
    struct Block *block = use(handle);
    if (!block || !expect(!block->locks)) return handle;
    fill(block, 0xdd);
    block->handle = NULL;
    return NULL;
}

SIZE_T WINAPI GlobalSize(HGLOBAL handle)
{
    const struct Block *block = use(handle);
    return block ? block->bytes : 0;
}

LPVOID WINAPI GlobalLock(HGLOBAL handle)
{
    struct Block *block = use(handle);
    if (!block) return NULL;
    ++block->locks;
    return block->data;
}

BOOL WINAPI GlobalUnlock(HGLOBAL handle)
{
    struct Block *block = use(handle);
    if (!block || !expect(block->locks)) return FALSE;
    return --block->locks != 0;
}

// --- the ASCII part of CP_ACP ---------------------------------------------------------

int WINAPI MultiByteToWideChar(UINT page, DWORD flags, LPCCH source, int length, LPWSTR dest, int capacity)
{
    if (!expect(page == CP_ACP && !flags && source && length > 0)) return 0;
    if (capacity && capacity < length) return 0;
    for (int i = 0; i < length; ++i) {
        if ((BYTE)source[i] > 0x7f) return 0;
        if (capacity) dest[i] = (BYTE)source[i];
    }
    return length;
}

int WINAPI WideCharToMultiByte(UINT page, DWORD flags, LPCWCH source, int length, LPSTR dest, int capacity,
                               LPCCH fallback, LPBOOL substituted)
{
    if (!expect(page == CP_ACP && !flags && source && length > 0 && !fallback && !substituted)) return 0;
    if (capacity && capacity < length) return 0;
    for (int i = 0; i < length; ++i) {
        if (source[i] > 0x7f) return 0;
        if (capacity) dest[i] = (CHAR)source[i];
    }
    return length;
}

// --- the session ----------------------------------------------------------------------

static DWORD lastError;

DWORD WINAPI GetLastError(void) { return lastError; }
void WINAPI SetLastError(DWORD error) { lastError = error; }

HWND AppWindow(void) { return (HWND)1; }
HWND WINAPI GetFocus(void) { return (HWND)2; } // A child, such as an edit control

LRESULT WINAPI SendMessageW(HWND window, UINT message, WPARAM wparam, LPARAM lparam)
{
    return TestWindowProc(window, message, wparam, lparam);
}

// --- for consumer.c -------------------------------------------------------------------

unsigned TestCalls(void) { return calls; }
BOOL TestLive(HGLOBAL handle) { return find(handle) != NULL; }

// Every block is freed, and no call here was invalid.
BOOL TestClean(void)
{
    for (int i = 0; i < Blocks; ++i) if (blocks[i].handle) return FALSE;
    return !violations;
}
