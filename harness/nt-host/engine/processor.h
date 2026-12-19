#pragma once
#if defined(_NTOSKRNL_) || defined(_WIN32K_)
#include <intrin.h>
/* Both sides execute at CPL3. FS holds the local processor block; GS
 * remains the application's TEB across calls, including user callbacks. */
#define RBT_PCR(type, offset) (*(volatile type __seg_fs *)(unsigned long long)(offset))
#define __readgsbyte(n) RBT_PCR(unsigned char, n)
#define __readgsdword(n) RBT_PCR(unsigned long, n)
#define __readgsqword(n) RBT_PCR(unsigned long long, n)
#define __writegsbyte(n, x) (RBT_PCR(unsigned char, n) = (x))
#define __addgsdword(n, x) (RBT_PCR(unsigned long, n) += (x))
/* NT runs one cooperative processor per component. RBT preempts the entire
 * component; a masked NT interrupt never masks an RBT timer or another CPU. */
#define __readcr8() __readgsbyte(0x50)
static __inline__ void RbtCheckInterrupts(void)
{
    if (__readgsbyte(0xc1) && !__readgsbyte(0xc0))
        ((void (*)(void))__readgsqword(0xc8))();
}
#define __writecr8(n) do { __writegsbyte(0x50, (unsigned char)(n)); RbtCheckInterrupts(); } while (0)
#define _disable() __writegsbyte(0xc0, 1)
#define _enable() do { __writegsbyte(0xc0, 0); RbtCheckInterrupts(); } while (0)
#define __writeeflags(n) do { __writegsbyte(0xc0, !((n) & 0x200)); RbtCheckInterrupts(); } while (0)
#define __readeflags() ((__readeflags() & ~0x200ULL) | (__readgsbyte(0xc0) ? 0 : 0x200ULL))
#endif
