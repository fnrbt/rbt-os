/* The isolated NTDLL's service entry, mapped RX at 0x80017ff000.
 *
 * A veneer jumps here with EAX = service and the caller's ordinary Win64
 * frame: RCX, RDX, R8, R9 and 40(%rsp). RAX returns the NTSTATUS. This is a
 * leaf: it uses only volatile registers and no stack, and after the doorbell
 * it reloads everything from the ring instead of trusting saved registers.
 *
 * The doorbell is synchronous, so a call starts with no unread response and
 * ends with exactly one. The ring has one producer: calls from several
 * threads of a process must be serialized by the caller. Any transport
 * violation is fatal, since no NTSTATUS could describe it truthfully.
 *
 * RBT_NT_ASYNC=1, for the desktop split only, replaces the doorbell. The
 * executive polls the ring, and this side sends no pointer and stores the
 * answer itself. */
#if defined(RBT_NT_ASYNC) && !defined(RBT_NT_DESKTOP_SPLIT)
#error RBT_NT_ASYNC requires RBT_NT_DESKTOP_SPLIT
#endif
#define RING        0x800c000000
#define HEAD        0x0         /* Page 0, own control, RW. */
#define TAIL        0x40
#define PEER_HEAD   0x1000      /* Page 1, peer control, RO. */
#define PEER_TAIL   0x1040
#define CLOSED      0x2000      /* Page 2, kernel status, RO. */
#define TX          0x3000      /* Pages 3..18, RW. */
#define RX          0x13000     /* Pages 19..34, RO. */
#ifdef RBT_NT_DESKTOP_SPLIT
/* Outside both NT service tables: 0x10b1 and 0x10b2 are GUI services. */
#ifdef RBT_NT_ASYNC
#define RINGLINK    0x71000005  /* RDI = 1, park; RSI = 1, until readable. */
#define SPINS       128
#else
#define DOORBELL    0x71000000
/* The kernel's clock, in the status page. It writes these only while no client
 * runs. SEQ changes on every slice, and is 0 when the clock is unavailable. */
#define SEQ         64
#define TSC0        72          /* TSC at microsecond 0. */
#define RATE        80          /* TSC ticks per microsecond. */
#define SLICE       88          /* TSC at the start of this slice. */
#define VERSION     96          /* QPC1, only if all of this is valid. */
#define FLOOR       104         /* The count already reached, in microseconds. */
#define QPC1        0x31435051
#define FREQUENCY   1000000
#define MAX_RATE    1000000
#define MAX_AGE     5000        /* Microseconds since SLICE. */
#endif
#define WINDOW      0x40000     /* 0x8000000000 in 2 MiB units. */
#define DEBUG       0x71000001
#define OWNER       0x100       /* Page 0, bit 0: a thread owns the ring. */
#else
#define DOORBELL    0x10b1
#endif

    .text
#ifdef RBT_NT_DESKTOP_SPLIT
/* Go to \client if RCX is in a range that os/usermode.fs (engineClient) or
 * os/nt_sparse.fs gives to clients, which excludes the ring's own pages. Fall
 * through if it is in the last one, and otherwise go direct. Uses R10 and R11. */
.macro client_range client
    mov %rcx, %r10
    shr $21, %r10
    lea -WINDOW-10(%r10), %r11      /* 10..31 */
    cmp $22, %r11
    jb \client
    lea -WINDOW-52(%r10), %r11      /* 52..95 */
    cmp $44, %r11
    jb \client
    lea -WINDOW-129(%r10), %r11     /* 129..509 */
    cmp $381, %r11
    jb \client
    lea -WINDOW-2048(%r10), %r11    /* Sparse: 0x8100000000, 256 GiB. */
    cmp $131072, %r11
    jae .Ldirect
.endm

/* The desktop split's isolated page. It is packed at RVA 0x17fe000 and mapped
 * at 0x80017ff000 only in an isolated root, over the trusted trampoline. The
 * entries at +0 and +32 match that trampoline's. Nothing here may refer to the
 * executive. pack.py checks these bytes and replaces the placeholder with
 * NtQuerySystemTime's number; every other service, of any width, traps with
 * the caller's frame intact.
 *
 * Threads need not serialize their calls here. One takes OWNER and uses the
 * ring; any other makes the same request as a syscall, without waiting. An
 * owner which dies or faults keeps the flag, so later calls stay direct and
 * never see its half-finished exchange. Ring data only ever becomes RAX or a
 * comparison, never a branch target or an unmasked index. */
    cmp $0x7fffffff, %eax
    je .Lring
.Ldirect:
    mov %rcx, %r10
    syscall
    ret

/* DebugService(service, bytes, count, arg1, arg2), in the Win64 convention:
 * R10, RDX, R8, R9 and 40(%rsp) at the trap. RAX returns the NTSTATUS. */
    .org 32, 0xcc
    mov %rcx, %r10
    mov $DEBUG, %eax
    syscall
    ret

#ifdef RBT_NT_ASYNC
/* Only R10, R11 and flags change before a call goes direct, so its frame is
 * intact. RCX must name eight bytes within one page, in a client range.
 * Whether the page is mapped and writable is left to the store. pack.py checks
 * these bytes up to the first ring access. */
.Lring:
    mov %ecx, %r11d
    and $0xfff, %r11d
    cmp $0xff8, %r11d
    ja .Ldirect
    client_range .Lclient

.Lclient:
    movabs $RING, %r10
    lock btsl $0, OWNER(%r10)
    jc .Ldirect
    cmpl $0, CLOSED(%r10)
    jne .Lfatal
    mov %rcx, %r8               /* The output, from here to the store. */
    mov TAIL(%r10), %r11d
    cmp PEER_HEAD(%r10), %r11d
    jne .Lfatal
    mov HEAD(%r10), %ecx
    mov %ecx, %r11d
    sub PEER_TAIL(%r10), %r11d  /* Modulo 2^32. */
    cmp $16, %r11d
    jae .Lfatal                 /* Full, or an impossible distance. */

    mov %ecx, %r11d
    and $15, %r11d
    shl $12, %r11d
    lea TX(%r10,%r11), %r11
    mov %eax, (%r11)            /* tag */
    movl $0, 4(%r11)            /* len: no arguments */
    movq $0, 8(%r11)            /* sidecar, reserved */
    inc %ecx
    mov %ecx, HEAD(%r10)        /* Release: x86 keeps stores in order. */

    mov $SPINS, %ecx
.Lspin:
    cmpl $0, CLOSED(%r10)
    jne .Lfatal
    mov PEER_HEAD(%r10), %eax   /* Acquire: loads stay in order too. */
    sub TAIL(%r10), %eax
    jne .Lreply
    pause
    dec %ecx
    jnz .Lspin

/* Sleep in the kernel. RDI and RSI are nonvolatile in Win64, and this leaf has
 * no unwind data with which to save them on the stack. The syscall must
 * preserve every register but RAX, RCX and R11. */
.Lwait:
    mov %rdi, %rdx
    mov %rsi, %r9
    mov $1, %edi
    mov $1, %esi
    mov $RINGLINK, %eax
    syscall
    mov %rdx, %rdi
    mov %r9, %rsi
    cmp $1, %rax                /* 1 readable, 0 timeout. */
    ja .Lfatal                  /* An error, or not an answer at all. */
    cmpl $0, CLOSED(%r10)
    jne .Lfatal
    mov PEER_HEAD(%r10), %eax
    sub TAIL(%r10), %eax
    je .Lwait

.Lreply:
    cmp $1, %eax
    jne .Lfatal
    mov TAIL(%r10), %ecx
    and $15, %ecx
    shl $12, %ecx
    lea RX(%r10,%rcx), %r11
    /* Our own slot still holds the service this response must answer. */
    mov HEAD(%r10), %eax
    dec %eax
    and $15, %eax
    shl $12, %eax
    mov TX(%r10,%rax), %eax
    cmp %eax, (%r11)
    jne .Lfatal
    cmpl $16, 4(%r11)
    jne .Lfatal
    cmpq $0, 8(%r11)
    jne .Lfatal
    mov 16(%r11), %rax          /* NTSTATUS, zero extended */
    mov 24(%r11), %rcx          /* time */
    mov %rax, %r11
    shr $32, %r11
    jnz .Lfatal
    incl TAIL(%r10)             /* Release: the slot has been read. */
    movl $0, OWNER(%r10)        /* Release: the exchange is complete. */
    test %eax, %eax
    jns .Lstore
    ret

.Lfatal:
    ud2

/* The only access to client memory, made without owning the ring. The executive
 * knows this address: if the store cannot be resolved, it resumes the client at
 * +0x310 instead. */
    .org 0x300, 0xcc
.Lstore:
    mov %rcx, (%r8)
    ret
    .org 0x310, 0xcc
    mov $0xc0000005, %eax       /* STATUS_ACCESS_VIOLATION */
    ret
#else
/* Only R10 and flags change before a loser leaves, so its frame is intact. */
.Lring:
    movabs $RING, %r10
    lock btsl $0, OWNER(%r10)
    jc .Ldirect
#endif
#endif
#ifndef RBT_NT_ASYNC
    movabs $RING, %r10
    cmpl $0, CLOSED(%r10)
    jne .Lfatal
    mov TAIL(%r10), %r11d
    cmp PEER_HEAD(%r10), %r11d
    jne .Lfatal
    mov HEAD(%r10), %r11d
    sub PEER_TAIL(%r10), %r11d  /* Modulo 2^32. */
    cmp $16, %r11d
    jae .Lfatal                 /* Full, or an impossible distance. */

    mov HEAD(%r10), %r11d
    and $15, %r11d
    shl $12, %r11d
    lea TX(%r10,%r11), %r11
    mov %eax, (%r11)            /* tag */
    movl $40, 4(%r11)           /* len */
    movq $0, 8(%r11)            /* sidecar, reserved */
    mov %rcx, 16(%r11)
    mov %rdx, 24(%r11)
    mov %r8, 32(%r11)
    mov %r9, 40(%r11)
    mov 40(%rsp), %rax
    mov %rax, 48(%r11)
    incl HEAD(%r10)
    mfence

    mov $DOORBELL, %eax
    syscall
    test %rax, %rax
    jne .Lfatal

    movabs $RING, %r10
    cmpl $0, CLOSED(%r10)
    jne .Lfatal
    mov TAIL(%r10), %r11d
    mov PEER_HEAD(%r10), %eax
    sub %r11d, %eax
    cmp $1, %eax
    jne .Lfatal
    and $15, %r11d
    shl $12, %r11d
    lea RX(%r10,%r11), %r11
    /* Our own slot still holds the service this response must answer. */
    mov HEAD(%r10), %eax
    dec %eax
    and $15, %eax
    shl $12, %eax
    mov TX(%r10,%rax), %eax
    cmp %eax, (%r11)
    jne .Lfatal
    cmpl $8, 4(%r11)
    jne .Lfatal
    cmpq $0, 8(%r11)
    jne .Lfatal
    mov 16(%r11), %rax
    incl TAIL(%r10)
    mfence
#ifdef RBT_NT_DESKTOP_SPLIT
    movl $0, OWNER(%r10)        /* Release: the exchange is complete. */
#endif
    ret

.Lfatal:
    ud2

#ifdef RBT_NT_DESKTOP_SPLIT
/* NtQueryPerformanceCounter(counter, frequency). NTDLL's veneer for this one
 * service jumps here, where the trusted trampoline has another jump to the
 * executive. It answers from the kernel's clock without a trap, never touches
 * OWNER or the ring, and gives anything unusual to .Ldirect with EAX, RCX and
 * RDX as they came. pack.py checks every byte from here on.
 *
 * Both outputs must be aligned, distinct and in one client page, so they are
 * writable together or not at all. */
    .org 0x400, 0xcc
    mov %rcx, %r10
    xor %rdx, %r10
    je .Ldirect
    cmp $0xfff, %r10
    ja .Ldirect
    mov %ecx, %r11d
    or %edx, %r11d
    test $7, %r11b
    jne .Ldirect
    client_range .Lqpc_client

.Lqpc_client:
    movabs $RING+CLOSED, %r11
    mov SEQ(%r11), %r10
    test %r10, %r10
    je .Ldirect
    cmpl $QPC1, VERSION(%r11)
    jne .Ldirect
    mov %eax, %r8d              /* The service and RDX, for the fallback. */
    mov %rdx, %r9
    lfence                      /* Sample after SEQ, and before the rest. */
    rdtsc
    lfence
    shl $32, %rdx
    or %rdx, %rax

    /* The TSC need not be invariant or agree between CPUs. The kernel vouches
     * for it only on this CPU and only for a short slice. */
    cmp SLICE(%r11), %rax
    jb .Lqpc_fallback
    imul $MAX_AGE, RATE(%r11), %rdx
    add SLICE(%r11), %rdx
    cmp %rdx, %rax
    ja .Lqpc_fallback
    sub TSC0(%r11), %rax
    js .Lqpc_fallback

    /* A new slice may change RATE between loads, so divide by the very value
     * that was checked. With RDX = 0 and R11 > 0, DIV cannot fault. */
    mov RATE(%r11), %r11
    lea -1(%r11), %rdx
    cmp $MAX_RATE-1, %rdx
    ja .Lqpc_fallback
    xor %edx, %edx
    div %r11
    movabs $RING+CLOSED, %r11
    mov FLOOR(%r11), %rdx
    cmp %rdx, %rax
    cmovl %rdx, %rax

    /* Every load above came from one slice only if SEQ has not changed. x86
     * keeps loads in order. */
    cmpl $QPC1, VERSION(%r11)
    jne .Lqpc_fallback
    cmp SEQ(%r11), %r10
    jne .Lqpc_fallback
    jmp .Lqpc_counter

/* The only accesses to client memory. The executive knows these two addresses:
 * a fault at either resumes at +0x630, which makes the call direct instead. The
 * counter goes first, so its fault leaves the frequency untouched. */
    .org 0x610, 0xcc
.Lqpc_counter:
    mov %rax, (%rcx)
    jmp .Lqpc_frequency
    .org 0x620, 0xcc
.Lqpc_frequency:
    movq $FREQUENCY, (%r9)
    xor %eax, %eax              /* STATUS_SUCCESS */
    ret
    .org 0x630, 0xcc
.Lqpc_fallback:
    mov %r8d, %eax
    mov %r9, %rdx
    jmp .Ldirect
#endif
#endif
