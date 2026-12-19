#define _GNU_SOURCE
#include <inttypes.h>
#include <stdio.h>
#include <sys/mman.h>

#include "executive.h"

int main(void)
{
    int64_t *time = mmap(NULL, sizeof(*time), PROT_READ | PROT_WRITE,
                         MAP_PRIVATE | MAP_ANONYMOUS | MAP_32BIT, -1, 0);
    if (time == MAP_FAILED) {
        perror("mmap time output");
        return 1;
    }
    *time = -1;
    executive_init();
    int32_t status = NtQuerySystemTime(time);
    uint32_t processor = NtGetCurrentProcessorNumber();
    if (status != 0 || (uint64_t)*time != executive_time() || processor != 7) {
        fprintf(stderr, "unexpected result: status=%#" PRIx32 " time=%#" PRIx64
                        " processor=%" PRIu32 "\n", (uint32_t)status, (uint64_t)*time, processor);
        return 1;
    }
    printf("executive: NtQuerySystemTime=%#" PRIx64 ", NtGetCurrentProcessorNumber=%" PRIu32 "\n",
           (uint64_t)*time, processor);
    return 0;
}
