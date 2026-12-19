/* Force-included before the unmodified ReactOS C translation units. */
#include <intrin.h>

unsigned long long HostReadCr8(void);
void HostWriteCr8(unsigned long long);
void HostDisableInterrupts(void);
void HostEnableInterrupts(void);
#define __readcr8 HostReadCr8
#define __writecr8 HostWriteCr8
#define _disable HostDisableInterrupts
#define _enable HostEnableInterrupts

/* Match ntoskrnl.h's AMD64 WDK aliases when opening ntifs.h early. */
#define IoAllocateAdapterChannel _IoAllocateAdapterChannel
#define KeGetCurrentThread _KeGetCurrentThread
#define RtlFillMemoryUlong _RtlFillMemoryUlong
#include <psdk/ntverp.h>
#include <ntifs.h>
#undef KeQueryInterruptTime
#undef KeQuerySystemTime
#undef KeQueryTickCount
ULONGLONG HostInterruptTime(void);
void HostSystemTime(PLARGE_INTEGER);
void HostTickCount(PLARGE_INTEGER);
#define KeQueryInterruptTime() HostInterruptTime()
#define KeQuerySystemTime(out) HostSystemTime(out)
#define KeQueryTickCount(out) HostTickCount(out)

/* Only the trap exit is replaced; the upstream call/return frames remain. */
#define KiUserCallbackExit HostUserCallbackExit
#include <ntoskrnl.h>
