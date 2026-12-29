#ifndef RBT_WIN_PROTOCOL_H
#define RBT_WIN_PROTOCOL_H

#include <stdint.h>

enum {
    WinCompactWidth = 320, WinCompactHeight = 200,
    WinXrgb8888 = 1,
    // WinPoll word 2: wait in ms, 0 = try once, UINT32_MAX = indefinite.
    WinOpen = 1, WinPresent = 3, WinPoll = 4, WinDestroy = 5, WinTicks = 6,
    WinSubmitGpu = 7,
    // Words 2-3: token, byte count. Maps that much of the grant for commands
    // larger than the view; it lasts until WinDestroy.
    WinReserveGpu = 8,
    // Desktop profile. Map replies 1 once the transfer pages are mapped; any
    // other reply means there are none. Offer has words 2-3: UTF-16LE byte
    // count, sensitive (0 or 1). An approved paste arrives from WinPoll as
    // WM_PASTE, with its UTF-16 unit count in wParam.
    WinClipboardMap = 9, WinClipboardOffer = 10,
    WinGpuMinBytes = 28, WinGpuMaxBytes = 4 * 1024 * 1024
};

#ifdef APP_DESKTOP
// Each projection has a private writable data section. WinOpen requests
// resize events in word 4; WinPoll delivers the granted extent as WM_SIZE.
extern int WinWidth, WinHeight;
#else
enum { WinWidth = WinCompactWidth, WinHeight = WinCompactHeight };
#endif
#define WinStride (WinWidth * 4)
#define WinPixelBytes (WinStride * WinHeight)

// Maps this process's own zero-initialized grant. The wire carries only a
// session token, offset, byte count, stride, and format, never this address.
#define WIN_PIXEL_BASE UINT64_C(0x8002000000)

// This process's private 65536-byte RW/NX clipboard transfer pages.
#define WIN_CLIPBOARD_BASE UINT64_C(0x8002600000)

#endif
