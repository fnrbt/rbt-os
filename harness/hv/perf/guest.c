#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <sched.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

static void die(const char *s) { perror(s); exit(1); }
static uint64_t ns(clockid_t id) {
    struct timespec t;
    if (clock_gettime(id, &t)) die("clock_gettime");
    return (uint64_t)t.tv_sec * 1000000000 + t.tv_nsec;
}
static void xfer(int fd, void *p, size_t n, int wr) {
    ssize_t r;
    do { r = wr ? write(fd, p, n) : read(fd, p, n); } while (r < 0 && errno == EINTR);
    if (r != (ssize_t)n) die(wr ? "write" : "read");
}
static void pin(int cpu) {
    cpu_set_t set;
    CPU_ZERO(&set);
    CPU_SET(cpu, &set);
    if (sched_setaffinity(0, sizeof(set), &set)) die("sched_setaffinity");
}
static int compare_ns(const void *a, const void *b) {
    uint64_t x = *(const uint64_t *)a, y = *(const uint64_t *)b;
    return (x > y) - (x < y);
}
enum { ROUNDS = 1000, BLOCKS = 128, SIZE = 4096 };
static void tag_sectors(void *block, int index) {
    uint32_t *p = block;
    for (int i = 0; i < SIZE / 512; i++) p[i * 128] = index * (SIZE / 512) + i;
}
int main(void) {
    int a[2], b[2];
    uint64_t latency[ROUNDS];
    unsigned char byte = 0;
    uint64_t start, end, cpu;
    struct timespec delay = {1, 0};
    start = ns(CLOCK_MONOTONIC); cpu = ns(CLOCK_PROCESS_CPUTIME_ID);
    while (nanosleep(&delay, &delay)) if (errno != EINTR) die("nanosleep");
    end = ns(CLOCK_MONOTONIC); cpu = ns(CLOCK_PROCESS_CPUTIME_ID) - cpu;
    printf("PERF idle requested_ns=1000000000 elapsed_ns=%llu process_cpu_ns=%llu\n", (unsigned long long)(end-start), (unsigned long long)cpu); fflush(stdout);
    // Force each handoff to wake the other vCPU, not a task on the same
    // runqueue. Exclude fork and migration from the timed interval.
    pin(0);
    if (pipe(a) || pipe(b)) die("pipe");
    pid_t pid = fork(); if (pid < 0) die("fork");
    if (!pid) {
        close(a[1]); close(b[0]);
        pin(1);
        xfer(b[1], &byte, 1, 1);
        for (int i=0; i<ROUNDS; i++) {
            xfer(a[0], &byte, 1, 0);
            byte++;
            xfer(b[1], &byte, 1, 1);
        }
        _exit(0);
    }
    close(a[0]); close(b[1]);
    xfer(b[0], &byte, 1, 0);
    start = ns(CLOCK_MONOTONIC);
    end = start;
    for (int i=0; i<ROUNDS; i++) {
        uint64_t prev = end;
        xfer(a[1], &byte, 1, 1);
        xfer(b[0], &byte, 1, 0);
        end = ns(CLOCK_MONOTONIC);
        if (byte != (unsigned char)(i + 1) || end < prev) {
            fprintf(stderr, "invalid handoff %d\n", i);
            return 1;
        }
        latency[i] = end - prev;
    }
    int status; if (waitpid(pid, &status, 0) != pid || !WIFEXITED(status) || WEXITSTATUS(status)) die("waitpid");
    qsort(latency, ROUNDS, sizeof(*latency), compare_ns);
    printf("PERF pipe cpus=0,1 roundtrips=%d elapsed_ns=%llu p50_ns=%llu p99_ns=%llu max_ns=%llu\n",
           ROUNDS, (unsigned long long)(end-start), (unsigned long long)latency[ROUNDS/2-1],
           (unsigned long long)latency[ROUNDS*99/100-1], (unsigned long long)latency[ROUNDS-1]);
    fflush(stdout);
    void *buf, *readbuf;
    if (posix_memalign(&buf, SIZE, SIZE) || posix_memalign(&readbuf, SIZE, SIZE)) die("posix_memalign");
    for (int i=0; i<SIZE; i++) ((unsigned char *)buf)[i] = (unsigned char)(i * 37 + 11);
    int fd = open("/dev/vda", O_RDWR | O_DIRECT); if (fd < 0) die("open vda");
    start = ns(CLOCK_MONOTONIC);
    for (int i=0; i<BLOCKS; i++) {
        tag_sectors(buf, i);
        if (pwrite(fd, buf, SIZE, (off_t)i*SIZE) != SIZE) die("pwrite");
    }
    if (fsync(fd)) die("fsync");
    end = ns(CLOCK_MONOTONIC);
    printf("PERF block_write bytes=%d operations=%d fsync=1 elapsed_ns=%llu\n", BLOCKS*SIZE, BLOCKS, (unsigned long long)(end-start)); fflush(stdout);
    start = ns(CLOCK_MONOTONIC);
    for (int i=0; i<BLOCKS; i++) {
        if (pread(fd, readbuf, SIZE, (off_t)i*SIZE) != SIZE) die("pread");
        tag_sectors(buf, i);
        if (memcmp(buf, readbuf, SIZE)) { fprintf(stderr, "block mismatch %d\n", i); return 1; }
    }
    end = ns(CLOCK_MONOTONIC);
    printf("PERF block_read_verify bytes=%d operations=%d elapsed_ns=%llu\n", BLOCKS*SIZE, BLOCKS, (unsigned long long)(end-start));
    close(fd); free(buf); free(readbuf); puts("PERF DONE"); return 0;
}
