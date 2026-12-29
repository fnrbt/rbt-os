// Map the pages written by image.py and call the consumer's Win64 entry point.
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
typedef int __attribute__((ms_abi)) Entry(unsigned);

// Permit only what reporting the result needs. Anything else, including the
// i386 and x32 ABIs, kills the process with SIGSYS. Zero on success.
static int restrict_syscalls(void)
{
    struct sock_filter filter[] = {
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, arch)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, AUDIT_ARCH_X86_64, 0, 4),
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, nr)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_write, 3, 0),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_exit, 2, 0),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_rt_sigreturn, 1, 0),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_KILL_PROCESS),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW),
    };
    const struct sock_fprog program = {.len = sizeof filter / sizeof *filter, .filter = filter};
    if (prctl(PR_SET_NO_NEW_PRIVS, 1UL, 0UL, 0UL, 0UL)) return -1;
    return (int)syscall(SYS_seccomp, (unsigned long)SECCOMP_SET_MODE_FILTER, 0UL, &program);
}

int main(int argc, char **argv)
{
    if (argc != 3) { fputs("usage: run IMAGE NAME\n", stderr); return 2; }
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

    // USER32's guest system call number means something else to Linux, so never
    // enter PE code without the filter.
    if (restrict_syscalls()) { perror("seccomp"); return 2; }
    int line = ((Entry *)(uintptr_t)header[0])(0);

    char text[256];
    int length = line ? snprintf(text, sizeof text, "%s:%d: check failed\n", argv[2], line)
                      : snprintf(text, sizeof text, "%s: passed\n", argv[2]);
    if (length >= (int)sizeof text) length = sizeof text - 1;
    int written = write(line ? STDERR_FILENO : STDOUT_FILENO, text, (size_t)length) == length;
    syscall(SYS_exit, line || !written); // The filter does not permit exit_group.
    __builtin_unreachable();
}
