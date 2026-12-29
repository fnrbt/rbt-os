// Map the pages written by native-image.py and call PipelineMain. Like
// d3d11/tests/run.c, except that PE code may write frames to standard output, so
// messages go only to standard error.
#define _GNU_SOURCE
#include <linux/audit.h>
#include <linux/filter.h>
#include <linux/seccomp.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <sys/syscall.h>
#include <unistd.h>

#if !defined(__linux__) || !defined(__x86_64__)
#error "The PE images need native x86-64 Linux"
#endif

enum { Page = 4096 };
typedef int __attribute__((ms_abi)) Entry(void);

// Permit only exit, and write to standard output and standard error. Anything else,
// including the i386 and x32 ABIs, kills the process with SIGSYS. Zero on success.
static int restrict_syscalls(void)
{
    struct sock_filter filter[] = {
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, arch)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, AUDIT_ARCH_X86_64, 0, 6),
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, nr)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_exit, 5, 0),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_write, 0, 3),
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, args)), // Low half of the descriptor.
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, STDOUT_FILENO, 2, 0),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, STDERR_FILENO, 1, 0),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_KILL_PROCESS),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW),
    };
    const struct sock_fprog program = {.len = sizeof filter / sizeof *filter, .filter = filter};
    if (prctl(PR_SET_NO_NEW_PRIVS, 1UL, 0UL, 0UL, 0UL)) return -1;
    return (int)syscall(SYS_seccomp, (unsigned long)SECCOMP_SET_MODE_FILTER, 0UL, &program);
}

int main(int argc, char **argv)
{
    if (argc != 2) { fputs("usage: native-run IMAGE > FRAMES\n", stderr); return 2; }
    FILE *file = fopen(argv[1], "rb");
    uint64_t header[2]; // Entry address, page count.
    if (!file || fread(header, sizeof header, 1, file) != 1) { perror(argv[1]); return 2; }
    for (uint64_t i = 0; i < header[1]; ++i) {
        uint64_t record[2]; // Address, protection.
        static unsigned char data[Page];
        if (fread(record, sizeof record, 1, file) != 1 || fread(data, Page, 1, file) != 1) {
            fprintf(stderr, "%s: truncated image\n", argv[1]);
            return 2;
        }
        void *wanted = (void *)(uintptr_t)record[0];
        void *page = mmap(wanted, Page, PROT_READ | PROT_WRITE,
                          MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
        if (page == MAP_FAILED) { perror("mmap"); return 2; }
        // Kernels before 4.17 treat the address as a hint.
        if (page != wanted) { fputs("mmap: fixed address unavailable\n", stderr); return 2; }
        memcpy(page, data, Page);
        if (mprotect(page, Page, (int)record[1])) { perror("mprotect"); return 2; }
    }
    fclose(file);

    if (restrict_syscalls()) { perror("seccomp"); return 2; }
    const int line = ((Entry *)(uintptr_t)header[0])();
    int failed = line != 0;
    if (failed) {
        char text[64];
        const int length = snprintf(text, sizeof text, "pipeline.c:%d: check failed\n", line);
        if (write(STDERR_FILENO, text, (size_t)length) != length) failed = 2;
    }
    syscall(SYS_exit, failed); // The filter does not permit exit_group.
    __builtin_unreachable();
}
