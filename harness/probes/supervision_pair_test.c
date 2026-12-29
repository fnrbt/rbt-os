/*
 * Native Linux x86-64 test of supervision_pair.S built with SUPERVISION_PAIR_HOST,
 * where the final syscall is a return. It checks the stimulus alone: it is not
 * evidence that RBT overlaps, faults or interrupts the two lanes.
 *
 * Each case is a private child process with a fresh shared mapping, which the parent
 * inspects once the child has been reaped.
 */
#define _GNU_SOURCE
#include <pthread.h>
#include <signal.h>
#include <stdatomic.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <sys/time.h>
#include <sys/wait.h>
#include <time.h>
#include <ucontext.h>
#include <unistd.h>

#define CANARY 0x5052494fu
#define WINDOW_USEC 150000
#define WATCHDOG_SEC 10

struct pair_page {
	uint32_t phase0;
	uint32_t reserved0[15];
	uint32_t phase1;
	uint32_t reserved1[15];
	uint32_t mode;
	uint32_t reserved2[991];
};
_Static_assert(offsetof(struct pair_page, phase0) == 0, "lane 0 phase");
_Static_assert(offsetof(struct pair_page, phase1) == 64, "lane 1 phase");
_Static_assert(offsetof(struct pair_page, mode) == 128, "mode");
_Static_assert(sizeof(struct pair_page) == 4096, "one page");

struct shared {
	struct pair_page page;		/* all the worker sees */
	_Atomic uint32_t armed;		/* the short timer replaced the watchdog */
	_Atomic uint32_t returned;	/* lane bit mask */
	_Atomic uint32_t faulted;	/* lane bit mask; 4 = unknown lane */
	uint32_t value[2];
};

struct test_case {
	const char *name;
	uint32_t mode;
	uint32_t lanes;
	int signal;			/* 0: exits normally */
	uint32_t phase0, phase1;
	uint32_t returned, faulted;
};

/* The full-width lane matches the worker's RDI contract. */
extern uint32_t supervision_pair(uint64_t lane, struct pair_page *page);

static struct shared *shared;
static pthread_barrier_t start;

static void die(const char *what)
{
	perror(what);
	_exit(2);
}

/*
 * Record which lane faulted, then leave the other lane a window in which a wrong
 * return or fault is seen too. Returning re-executes the UD2 with the default action.
 */
static void on_sigill(int number, siginfo_t *info, void *context)
{
	const ucontext_t *user = context;
	const struct timespec window = { 0, WINDOW_USEC * 1000L };
	greg_t lane = user->uc_mcontext.gregs[REG_RDI];

	(void)info;
	atomic_fetch_or(&shared->faulted, lane == 0 ? 1u : lane == 1 ? 2u : 4u);
	nanosleep(&window, NULL);
	signal(number, SIG_DFL);
}

static void run_lane(uint32_t lane)
{
	shared->value[lane] = supervision_pair(lane, &shared->page);
	atomic_fetch_or(&shared->returned, 1u << lane);
	if (shared->page.mode != 0)
		_exit(3);		/* no other mode may return */
}

static void *second_lane(void *unused)
{
	(void)unused;
	pthread_barrier_wait(&start);
	run_lane(1);
	return NULL;
}

static _Noreturn void run_child(const struct test_case *test)
{
	struct sigaction action = { .sa_sigaction = on_sigill, .sa_flags = SA_SIGINFO };
	sigset_t none;
	pthread_t peer = 0;

	signal(SIGALRM, SIG_DFL);
	sigemptyset(&none);
	if (sigprocmask(SIG_SETMASK, &none, NULL))
		die("sigprocmask");
	alarm(WATCHDOG_SEC);
	if (prctl(PR_SET_DUMPABLE, 0))
		die("prctl");
	sigemptyset(&action.sa_mask);
	if (sigaction(SIGILL, &action, NULL))
		die("sigaction");

	if (pthread_barrier_init(&start, NULL, test->lanes))
		die("pthread_barrier_init");
	if (test->lanes == 2 && pthread_create(&peer, NULL, second_lane, NULL))
		die("pthread_create");
	pthread_barrier_wait(&start);

	if (test->signal == SIGALRM) {
		/* Replaces the watchdog: both use ITIMER_REAL. */
		const struct itimerval window = { .it_value = { 0, WINDOW_USEC } };

		if (setitimer(ITIMER_REAL, &window, NULL))
			die("setitimer");
		atomic_store(&shared->armed, 1);
	}
	run_lane(0);
	if (test->lanes == 2 && pthread_join(peer, NULL))
		die("pthread_join");
	_exit(0);
}

static int run_case(const struct test_case *test)
{
	const struct pair_page expected = {
		.phase0 = test->phase0, .phase1 = test->phase1, .mode = test->mode,
	};
	uint32_t armed, returned, faulted;
	int status, ended, ok;
	pid_t child;

	shared = mmap(NULL, sizeof(*shared), PROT_READ | PROT_WRITE,
		      MAP_SHARED | MAP_ANONYMOUS, -1, 0);
	if (shared == MAP_FAILED)
		die("mmap");
	shared->page.mode = test->mode;

	child = fork();
	if (child < 0)
		die("fork");
	if (child == 0)
		run_child(test);
	if (waitpid(child, &status, 0) != child)
		die("waitpid");

	armed = atomic_load(&shared->armed);
	returned = atomic_load(&shared->returned);
	faulted = atomic_load(&shared->faulted);
	ended = test->signal ? WIFSIGNALED(status) && WTERMSIG(status) == test->signal
			     : WIFEXITED(status) && WEXITSTATUS(status) == 0;
	ok = ended && armed == (test->signal == SIGALRM) &&
	     returned == test->returned && faulted == test->faulted &&
	     memcmp(&shared->page, &expected, sizeof(expected)) == 0;
	if (test->mode == 0)
		ok = ok && shared->value[0] == CANARY && shared->value[1] == CANARY + 1;

	if (ok)
		printf("native host: %s: ok\n", test->name);
	else
		fprintf(stderr,
			"native host: %s: FAILED: wait status %#x, phases %u/%u, mode %u, "
			"armed %u, returned %#x, faulted %#x, values %#x/%#x\n",
			test->name, (unsigned)status, shared->page.phase0,
			shared->page.phase1, shared->page.mode, armed, returned, faulted,
			shared->value[0], shared->value[1]);
	if (munmap(shared, sizeof(*shared)))
		die("munmap");
	return ok;
}

int main(void)
{
	static const struct test_case tests[] = {
		{ "mode 0, both lanes return", 0, 2, 0, 3, 3, 3, 0 },
		{ "mode 1, only lane 0 faults", 1, 2, SIGILL, 1, 1, 0, 1 },
		{ "mode 2, both lanes spin", 2, 2, SIGALRM, 1, 1, 0, 0 },
		{ "mode 3, solo lane 0 waits", 3, 1, SIGALRM, 1, 0, 0, 0 },
	};
	int ok = 1;

	for (size_t i = 0; i < sizeof(tests) / sizeof(tests[0]); i++)
		ok &= run_case(&tests[i]);
	if (!ok)
		return EXIT_FAILURE;
	puts("native host stimulus test passed (not proof of RBT overlap)");
	return EXIT_SUCCESS;
}
