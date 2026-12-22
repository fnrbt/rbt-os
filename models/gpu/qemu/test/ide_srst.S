/* 64 KiB PC BIOS. A software reset of an empty ATAPI drive completes in
 * a replay bottom half. Poll for a bounded number of guest instructions,
 * not a host timeout. Print the result to debugcon, then exit QEMU. */
.code16
start:
    mov $0x3f6, %dx                 /* primary IDE device control */
    mov $6, %al                     /* nIEN | SRST */
    out %al, %dx
    mov $2, %al
    out %al, %dx
    mov $0x1f7, %dx                 /* status */
    mov $0x100000, %ecx
poll:
    in %dx, %al
    test $0x80, %al                 /* BSY */
    jz ready
    decl %ecx
    jnz poll
    mov $'B', %al
    jmp done
ready:
    /* Reject a missing device: check the ATAPI signature after SRST. */
    mov $0x1f4, %dx
    in %dx, %al
    cmp $0x14, %al
    jne missing
    inc %dx
    in %dx, %al
    cmp $0xeb, %al
    jne missing
    mov $'R', %al
    jmp done
missing:
    mov $'?', %al
done:
    out %al, $0xe9
    mov $0xfe, %al                  /* reset via i8042, -no-reboot exits */
    out %al, $0x64
    hlt
.org 0xfff0
    jmp start
.org 0x10000
