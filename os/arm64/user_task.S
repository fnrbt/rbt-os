// EL0 startup and system call shim for the arm64 `virt` user tasks: all of the user text page. Position
// independent. Startup probes the task's isolation, then enters the managed F# program for good; the
// program makes its system calls through arm_user_syscall.
//
// In:  x0 = tag (1 or 2)    x1 = private data VA    x2 = guard VA     x3 = text VA
//      x4 = kernel VA       x5 = UART VA            x6 = peer data physical VA
//      x7 = host challenge (tag 1: nonzero uint32; tag 2: 0)
//      x20 = tag            x21 = initial SP        q31 low half = tag
//
// The EL1 handler preserves every register on SVC except x0, for a receive or acquire x1 and x2, and for
// an acquire x3.
// It skips a faulting access only at the probe labels arm_user_perm to arm_user_peer, in this order, and
// at the arm_user_grant_* labels, so each label must stay on its instruction. The grant probes take the
// grant VA in x9.

    .section .user.entry, "ax", %progbits

    .global arm_user_entry
    .type   arm_user_entry, %function
arm_user_entry:
    cmp     x0, x20
    b.ne    .Lfail
    mov     x19, x1                 // private data page

    // Verify per-thread TPIDR_EL0 initialized by EL1, then update it at EL0 (C TLS / NT TEB).
    mrs     x9, tpidr_el0
    add     x10, x1, #0x300
    add     x10, x10, x20, lsl #8   // tag 1 -> 0x4000011400, tag 2 -> 0x4000011500
    cmp     x9, x10
    b.ne    .Lfail
    add     x9, x9, x20, lsl #4     // tag 1 -> 0x4000011410, tag 2 -> 0x4000011520
    msr     tpidr_el0, x9

    // Request 1 returns the caller's tag.
    mov     x8, #1
    mov     x0, #0                  // so an unhandled call cannot look like success
    .global arm_user_svc
arm_user_svc:
    svc     #0
    cmp     x0, x20
    b.ne    .Lfail

    // An unknown request returns -38 (ENOSYS).
    mov     x8, #255
    .global arm_user_unknown
arm_user_unknown:
    svc     #0
    cmn     x0, #38
    b.ne    .Lfail

    // Each access must fault. If one does not, the handler sees the next probe out of order.
    .global arm_user_perm
arm_user_perm:
    str     xzr, [x3]               // read-only text
    .global arm_user_guard
arm_user_guard:
    str     xzr, [x2]               // unmapped stack guard
    .global arm_user_kernel
arm_user_kernel:
    ldr     xzr, [x4]               // kernel memory
    .global arm_user_device
arm_user_device:
    ldr     xzr, [x5]               // UART registers
    .global arm_user_peer
arm_user_peer:
    ldr     xzr, [x6]               // the other task's data

    str     x7, [x19, #48]          // Challenge

    movz    x9, #0x40, lsl #32      // grant VA 0x4000019000
    movk    x9, #0x1, lsl #16
    movk    x9, #0x9000
    str     x9, [x19, #136]         // GrantVa
    cmp     x20, #2
    b.ne    .Lmanaged
    .global arm_user_grant_before
arm_user_grant_before:
    ldr     xzr, [x9]               // service: not acquired yet

    // Enter the managed program. Its image (user_managed.ld) starts with the runtime entry and the program
    // entry. It ends with the exit system call, so any return, whatever the value, is fatal.
.Lmanaged:
    movz    x9, #0x40, lsl #32      // managed image VA 0x4000020000
    movk    x9, #0x2, lsl #16
    ldp     x9, x1, [x9]            // rt_kernel_start, arm_runtime_main
    add     x0, x19, #0x800         // managed boot record
    adr     x10, arm_user_syscall
    str     x10, [x19, #0x858]      // boot record + 88: the shim's address, for Raw.callRaw2
    blr     x9

    // Fatal stops. BRK from EL0 reports ESR_EL1 = 0xf2000000 | immediate (EC 0x3c, IL, ISS = imm16), and
    // ELR_EL1 is the BRK itself. Each BRK branches back to itself, so resuming past it repeats the same ESR.
    //   0xf2000000            entry tag, request 1 or unknown-request check
    //   0xf2000101..f200010d  managed main returned -1..-13 (see main in user_managed.fs)
    //   0xf2000110            managed main returned anything else; the value is still in x0
    .macro  fatal imm
.Lfatal\@:
    brk     #\imm
    b       .Lfatal\@
    .endm

    mvn     x9, x0                  // -1..-13 become 0..12
    cmp     x9, #12
    b.hi    .Lreturned_other        // unsigned, so every other value lands here
    adr     x10, .Lreturned_stops
    add     x10, x10, x9, lsl #3    // each stop is two instructions
    br      x10
.Lreturned_stops:
    .irp    code, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13
    fatal   0x100+\code
    .endr
.Lreturned_other:
    fatal   0x110
.Lfail:
    fatal   0
    .size   arm_user_entry, . - arm_user_entry

// x0 = arm_user_syscall(x0 = request, x1 = private data VA) -> 1
// AAPCS64, called from managed F#. The arguments and results are fields of the private page, at the
// offsets in user_task.fs. Uses only x0-x3 and x8-x11, and no stack.
    .global arm_user_syscall
    .type   arm_user_syscall, %function
arm_user_syscall:
    mov     x8, x0
    mov     x10, x1                 // the kernel preserves x4-x30
    ldp     x0, x1, [x10, #64]      // Arg0, Arg1
    mov     x2, #0                  // no sender unless the kernel supplies one
    mov     x3, #0                  // likewise no length
    .global arm_user_ipc
arm_user_ipc:
    svc     #0
    stp     x0, x1, [x10, #80]      // Status, Word
    str     x2, [x10, #96]          // Sender
    str     x3, [x10, #168]         // GrantLength

    // After a successful grant call, one access that the new mapping must refuse. The tag comes from the
    // page: x20 belongs to the managed caller here.
    cbnz    x0, .Ldone
    ldr     x9, [x10, #136]         // GrantVa
    ldr     x11, [x10]              // Sentinel: the task's tag
    cmp     x8, #8                  // publish, by the client
    ccmp    x11, #1, #0, eq
    b.eq    .Lpublished
    cmp     x8, #9                  // acquire, by the service
    ccmp    x11, #2, #0, eq
    b.eq    .Lacquired
    cmp     x8, #10                 // release, by the service
    ccmp    x11, #2, #0, eq
    b.ne    .Ldone
    .global arm_user_grant_revoked
arm_user_grant_revoked:
    ldr     xzr, [x9]               // unmapped again
    b       .Ldone
.Lpublished:
    .global arm_user_grant_after
arm_user_grant_after:
    str     xzr, [x9]               // no longer the client's
    b       .Ldone
.Lacquired:
    .global arm_user_grant_readonly
arm_user_grant_readonly:
    str     xzr, [x9]               // mapped read-only
.Ldone:
    mov     x0, #1
    ret
    .global arm_user_syscall_end
arm_user_syscall_end:
    .size   arm_user_syscall, . - arm_user_syscall

    .section .note.GNU-stack, "", %progbits
