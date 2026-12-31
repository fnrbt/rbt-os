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

// Canonical RBT-OS mapped Read-Only kernel clock & per-process status pages.
// Matches os/clock_page.fs, user/nt/native.h, and user/dotnet-pal/rbt_pal.h.
#define RBT_CLOCK_PAGE_VA         UINT64_C(0x803FFFE000)
#define RBT_PROC_STATUS_PAGE_VA   UINT64_C(0x803FFFF000)
#define RBT_CLOCK_MAGIC           UINT64_C(0x524254434C4B3031)
#define RBT_STATUS_MAGIC          UINT64_C(0x5242545354413031)
#define RBT_CLOCK_FLAG_VALID      1U
#define RBT_CLOCK_FLAG_TSC_INV    2U
#define RBT_STATUS_FLAG_WIN32_SEQ 1U

typedef struct {
    uint64_t magic;
    uint32_t version;
    uint32_t flags;
    uint64_t tsc_freq_hz;
    uint32_t tsc_mult;
    uint32_t tsc_shift;
    uint64_t tsc_base;
    uint64_t mono_ns_base;
    uint64_t wall_unix_ns_base;
    uint64_t tick_count_ms;
    uint64_t qpc_freq_hz;
    uint64_t irq_ticks;
    uint64_t reserved[6];
    uint32_t kusd_tick_low;
    uint32_t kusd_reserved;
    uint64_t kusd_interrupt_100ns;
    uint64_t kusd_system_100ns;
    uint64_t kusd_tick_count_quad;
} RbtClockPage;

typedef struct {
    uint64_t magic;
    uint32_t version;
    uint32_t flags;
    uint32_t win32_msg_seq;
    uint32_t win32_pending;
    uint64_t process_id;
    uint32_t thread_msg_seq[64];
} RbtProcStatusPage;

static inline int rbt_win_clock_read_ns(const volatile RbtClockPage *cp, uint64_t *out_ns, uint64_t *out_qpc_freq)
{
    if (!cp) return 0;
    for (;;) {
        uint32_t v1 = __atomic_load_n(&cp->version, __ATOMIC_ACQUIRE);
        if (v1 & 1U) {
            __asm__ volatile("pause" ::: "memory");
            continue;
        }
        if (cp->magic != RBT_CLOCK_MAGIC || !(cp->flags & RBT_CLOCK_FLAG_VALID))
            return 0;
        uint64_t tsc_base = cp->tsc_base;
        uint64_t mono_base = cp->mono_ns_base;
        uint32_t mult = cp->tsc_mult;
        uint32_t shift = cp->tsc_shift;
        uint64_t qpc_freq = cp->qpc_freq_hz;
        uint64_t tick_ms = cp->tick_count_ms;
        uint32_t flags = cp->flags;
        uint64_t now_tsc = tsc_base;
        if (mult != 0U && (flags & RBT_CLOCK_FLAG_TSC_INV)) {
            uint32_t lo, hi;
            __asm__ volatile("lfence\n\trdtsc\n\tlfence" : "=a"(lo), "=d"(hi) : : "memory");
            now_tsc = ((uint64_t)hi << 32) | (uint64_t)lo;
        }
        __atomic_thread_fence(__ATOMIC_ACQUIRE);
        uint32_t v2 = __atomic_load_n(&cp->version, __ATOMIC_RELAXED);
        if (v1 != v2) {
            __asm__ volatile("pause" ::: "memory");
            continue;
        }
        uint64_t ns;
        if (mult != 0U && shift < 64U && (flags & RBT_CLOCK_FLAG_TSC_INV)) {
            uint64_t delta = (now_tsc >= tsc_base) ? (now_tsc - tsc_base) : 0ULL;
            ns = mono_base + (uint64_t)(((__uint128_t)delta * (uint64_t)mult) >> shift);
        } else {
            uint64_t tick_ns = tick_ms * UINT64_C(1000000);
            ns = (mono_base >= tick_ns) ? mono_base : tick_ns;
        }
        if (out_ns) *out_ns = ns;
        if (out_qpc_freq) *out_qpc_freq = qpc_freq ? qpc_freq : UINT64_C(1000000);
        return 1;
    }
}

#endif
