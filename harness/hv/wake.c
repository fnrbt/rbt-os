// Measure the Linux timer path after the quiet window, outside the host
// CPU samples. Make each deadline relative to now: a late wake should not
// make subsequent measurements into polls of an already expired timer.
#include <errno.h>
#include <stdio.h>
#include <stdlib.h>
#include <time.h>

static int compare(const void *a, const void *b)
{
    long long x = *(const long long *)a, y = *(const long long *)b;
    return (x > y) - (x < y);
}

int main(void)
{
    long long late[40];
    for (int i = 0; i < 40; ++i) {
        struct timespec deadline, now;
        if (clock_gettime(CLOCK_MONOTONIC, &deadline)) return 1;
        deadline.tv_nsec += 10000000;
        if (deadline.tv_nsec >= 1000000000) {
            deadline.tv_nsec -= 1000000000;
            ++deadline.tv_sec;
        }
        int rc;
        do rc = clock_nanosleep(CLOCK_MONOTONIC, TIMER_ABSTIME, &deadline, NULL);
        while (rc == EINTR);
        if (rc || clock_gettime(CLOCK_MONOTONIC, &now)) return 1;
        long long ns = (now.tv_sec - deadline.tv_sec) * 1000000000LL + now.tv_nsec - deadline.tv_nsec;
        if (ns < 0) return 1;
        late[i] = ns / 1000;
    }
    qsort(late, 40, sizeof(*late), compare);
    printf("p50-us=%lld p95-us=%lld max-us=%lld\n", late[19], late[37], late[39]);
    return 0;
}
