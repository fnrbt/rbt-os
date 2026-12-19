#define _GNU_SOURCE
#include "binding.h"
#include <setjmp.h>
#include <signal.h>
#include <stdlib.h>
#include <unistd.h>

/* Only faults in the caller's designated guard page and explicit NT raises
 * may recover. This synchronous host boundary does not unwind Windows SEH. */
struct recovery {
    sigjmp_buf env;
    struct recovery *previous;
};
static _Thread_local struct recovery *active;
static _Thread_local uintptr_t guard_base;

struct recovery *switch_recovery(struct recovery *next)
{
    struct recovery *previous = active;
    active = next;
    return previous;
}

static void fault(int sig, siginfo_t *si, void *context)
{
    (void)context;
    if (active && (si->si_code == SI_TKILL || (uintptr_t)si->si_addr - guard_base < 4096))
        siglongjmp(active->env, 1);
    _exit(128 + sig);
}

void install_fault_boundary(void *guard)
{
    guard_base = (uintptr_t)guard;
    struct sigaction sa = {.sa_sigaction = fault, .sa_flags = SA_SIGINFO | SA_NODEFER};
    if (sigaction(SIGSEGV, &sa, NULL)) abort();
}

extern uint64_t call_native(entry, const uint64_t *, unsigned);
uint64_t invoke(entry target, const uint64_t *args, unsigned count)
{
    struct recovery here;
    here.previous = active;
    if (sigsetjmp(here.env, 0)) {
        active = here.previous;
        return 0xc0000005;
    }
    active = &here;
    uint64_t value = call_native(target, args, count);
    active = here.previous;
    return value;
}
