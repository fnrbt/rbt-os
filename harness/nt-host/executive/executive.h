#ifndef NT_HOST_EXECUTIVE_H
#define NT_HOST_EXECUTIVE_H

#include <stdint.h>

/* Installs persistent hosted GS on this host thread. The process must leave
 * 0x7ffe0000 free for read-only SharedUserData. No NT exception unwinding. */
void executive_init(void);
uint64_t executive_time(void);

/* Real UserMode probing: all eight bytes must be below 0x80000000. */
__attribute__((ms_abi)) int32_t NtQuerySystemTime(int64_t *time);
__attribute__((ms_abi)) uint32_t NtGetCurrentProcessorNumber(void);

#endif
