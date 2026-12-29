// Map the mailbox that integration.fsx serves, then run the image in the shared PE sandbox.
#define main run_pe
#include "../../d3d11/tests/run.c"
#undef main
#include <fcntl.h>

enum { MailboxBytes = 8192, Seconds = 120 };

int main(int argc, char **argv)
{
    if (argc != 4) { fputs("usage: run MAILBOX IMAGE NAME\n", stderr); return 2; }
    const int file = open(argv[1], O_RDWR | O_CLOEXEC);
    if (file < 0) { perror(argv[1]); return 2; }
    if (lseek(file, 0, SEEK_END) != MailboxBytes) { fprintf(stderr, "%s: wrong size\n", argv[1]); return 2; }
    void *wanted = (void *)(uintptr_t)MAILBOX;
    void *mailbox = mmap(wanted, MailboxBytes, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_FIXED_NOREPLACE, file, 0);
    if (mailbox == MAP_FAILED) { perror("mmap mailbox"); return 2; }
    if (mailbox != wanted) { fputs("mmap: mailbox address unavailable\n", stderr); return 2; }
    close(file);

    // The PE code spins while it waits for a reply. If the peer dies without killing this process,
    // SIGALRM ends it, which needs no system call from inside the sandbox.
    alarm(Seconds);
    return run_pe(argc - 1, argv + 1);
}
