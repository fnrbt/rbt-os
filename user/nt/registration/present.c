/* Present the live framebuf backing through this instance's RBT graphics port. */
#include <win32k.h>
#include "../../win/win_protocol.h"

enum {
    DisplayWidth = 640,
    DisplayHeight = 480,
    DisplayStride = DisplayWidth * 4,
    DisplayBytes = DisplayStride * DisplayHeight,
    DisplayWaitMs = 10000
};

/* The low word is the window ID; the high word is its pixel-grant token. */
static ULONGLONG displayGrant;

static LONGLONG request(ULONG op, ULONG window, ULONG a, ULONG b,
                        ULONG c, ULONG d, ULONG e)
{
    volatile ULONG *exchange = (volatile ULONG *)0x8000030000ULL;
    exchange[0] = op;
    exchange[1] = window;
    exchange[2] = a;
    exchange[3] = b;
    exchange[4] = c;
    exchange[5] = d;
    exchange[6] = e;
    exchange[7] = 0;

    LONGLONG result;
    __asm__ volatile("syscall" : "=a"(result)
                     : "0"(0x1006bULL), "D"(0ULL), "S"(8 * sizeof(*exchange))
                     : "rcx", "r11", "memory");
    return result;
}

PVOID DisplayOpen(void)
{
    LONGLONG opened = request(WinOpen, 0, DisplayWidth, DisplayHeight, 0, 0, 0);
    if ((ULONG)opened != 1)
        return NULL;
    displayGrant = (ULONGLONG)opened;
    return (PVOID)WIN_PIXEL_BASE;
}

static BOOLEAN waitForClose(ULONG window)
{
    const LONGLONG start = request(WinTicks, window, 0, 0, 0, 0, 0);
    if (start == -1)
        return FALSE;
    for (;;)
    {
        /* The native syscall yields on an empty poll. Other events don't
         * change these pixels or extend the deadline. */
        LONGLONG event = request(WinPoll, window, 0, 0, 0, 0, 0);
        if (event == -1)
            return FALSE;
        if ((USHORT)event == WM_CLOSE)
            return TRUE;
        LONGLONG now = request(WinTicks, window, 0, 0, 0, 0, 0);
        if (now == -1)
            return FALSE;
        if (now - start >= DisplayWaitMs)
            return FALSE;
    }
}

int DisplayPresent(void)
{
    const ULONG window = (ULONG)displayGrant;
    if (!window)
        return 1;
    const ULONG token = (ULONG)(displayGrant >> 32);
    BOOLEAN ok = request(WinPresent, window, token, 0, DisplayBytes,
                         DisplayStride, WinXrgb8888) == 1 && waitForClose(window);
    displayGrant = 0;
    return request(WinDestroy, window, 0, 0, 0, 0, 0) == 1 && ok ? 0 : 1;
}
