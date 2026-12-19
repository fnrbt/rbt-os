/* One cooperative processor per hosted kernel. No asynchronous device
 * interrupts enter this domain; pending work is dispatched at yield points.
 * Store the priority in the processor's own KPCR, never in the host's CR8. */
#if defined(_NTOSKRNL_) || defined(_WIN32K_)
#include <intrin.h>
#define __readcr8() __readgsbyte(0x50)
#define __writecr8(level) __writegsbyte(0x50, (unsigned char)(level))
/* HAL-owned KPCR byte: set while the cooperative processor masks external
 * delivery. Keep the remaining CPU flags intact for interrupt-save callers. */
#define _disable() __writegsbyte(0xc0, 1)
#define _enable() __writegsbyte(0xc0, 0)
#define __readeflags() ((__readeflags() & ~0x200ULL) | (__readgsbyte(0xc0) ? 0 : 0x200ULL))
#endif
