/* Linked first by build.sh, so _start is the first byte of the image.
 * RDI, RSI and RDX pass through to init. UserProcess enters with RSP at 8
 * modulo 16. */
    .text
    .globl _start
_start:
    xor %ebp, %ebp
    and $-16, %rsp
    call init
    ud2
    .section .note.GNU-stack, "", @progbits
