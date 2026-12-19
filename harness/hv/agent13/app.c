#include <stdint.h>
#include <sys/timerfd.h>
#include <unistd.h>

// The allowlisted app counts real monotonic 25 ms timer expirations. Stdout
// goes only to the agent's private progress pipe (not to the console port).
int main(void)
{
    int timer = timerfd_create(CLOCK_MONOTONIC, TFD_CLOEXEC);
    const struct itimerspec tick = {
        .it_interval = { .tv_nsec = 25000000 },
        .it_value = { .tv_nsec = 25000000 },
    };
    if (timer < 0 || timerfd_settime(timer, 0, &tick, NULL) < 0) return 1;
    uint32_t progress = 0;
    for (;;) {
        uint64_t elapsed;
        if (read(timer, &elapsed, sizeof elapsed) != sizeof elapsed) return 1;
        progress = elapsed > UINT32_MAX - progress ? UINT32_MAX : progress + (uint32_t)elapsed;
        if (write(STDOUT_FILENO, &progress, sizeof progress) != sizeof progress) return 1;
    }
}
