#define _GNU_SOURCE
#include <asm/prctl.h>
#include <pthread.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/syscall.h>
#include <unistd.h>

#include "executive.h"
#include "layout.h"

#define PROCESSOR_NUMBER 7
#define USER_MODE 1
#define STATUS_ACCESS_VIOLATION UINT32_C(0xc0000005)
#define SAMPLE_TIME UINT64_C(0x01da123456789abc)
#define PC_PROCESSOR_NUMBER (PcCurrentThread - PbCurrentThread + PbNumber)

__attribute__((visibility("hidden")))
const uintptr_t MmUserProbeAddress = UINT64_C(0x80000000);

static pthread_once_t shared_data_once = PTHREAD_ONCE_INIT;
static _Thread_local unsigned char thread[ThPreviousMode + 1];
static _Thread_local _Alignas(void *) unsigned char pcr[PcCurrentThread + sizeof(void *)];

static _Noreturn void fail(const char *operation)
{
    perror(operation);
    abort();
}

extern __attribute__((ms_abi)) void KeSetTimeIncrement(uint32_t maximum, uint32_t minimum);

static void init_shared_data(void)
{
    KeSetTimeIncrement(156250, 5000);
    uint8_t *const address = (void *)HOST_SHARED_DATA;
    const size_t bytes = (size_t)sysconf(_SC_PAGESIZE);
    uint8_t *data = mmap(address, bytes, PROT_READ | PROT_WRITE,
                         MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    if (data == MAP_FAILED)
        fail("mmap executive SharedUserData");
    if (data != address) {
        fputs("executive SharedUserData did not map at its fixed address\n", stderr);
        abort();
    }

    const uint32_t low = (uint32_t)SAMPLE_TIME;
    const uint32_t high = SAMPLE_TIME >> 32;
    memcpy(data + UsSystemTime + StLowTime, &low, sizeof(low));
    memcpy(data + UsSystemTime + StHigh1Time, &high, sizeof(high));
    memcpy(data + UsSystemTime + StHigh2Time, &high, sizeof(high));
    if (mprotect(data, bytes, PROT_READ) != 0)
        fail("mprotect executive SharedUserData");
}

void executive_init(void)
{
    pthread_once(&shared_data_once, init_shared_data);

    thread[ThPreviousMode] = USER_MODE;
    pcr[PC_PROCESSOR_NUMBER] = PROCESSOR_NUMBER;
    void *current_thread = thread;
    memcpy(pcr + PcCurrentThread, &current_thread, sizeof(current_thread));
    if (syscall(SYS_arch_prctl, ARCH_SET_GS, pcr) != 0)
        fail("arch_prctl executive KPCR");
}

uint64_t executive_time(void)
{
    return SAMPLE_TIME;
}

/* The original ExRaiseAccessViolation reaches this host boundary only on an
 * explicit probe rejection. Hardware faults go directly to Linux, with their
 * original si_addr. Neither path claims to deliver/report dual-ABI NT SEH. */
__attribute__((ms_abi, visibility("hidden")))
_Noreturn void RtlRaiseStatus(uint32_t status)
{
    if (status == STATUS_ACCESS_VIOLATION)
        raise(SIGSEGV);
    abort();
}
