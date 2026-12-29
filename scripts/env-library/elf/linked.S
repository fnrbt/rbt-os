# Freestanding x86-64 consumer of the three veneer libraries.
# Exits 0 on success, otherwise with the number of the failed check.

# All three libraries export rbtx_kind; bind one alias to each symbol version.
.symver mem_kind, rbtx_kind@rbtx_mem
.symver surface_kind, rbtx_kind@rbtx_surface
.symver graphics_kind, rbtx_kind@rbtx_graphics

.equ WIDTH, 3
.equ HEIGHT, 2
.equ PIXELS, WIDTH * HEIGHT
.equ OLD_TINT, 0x11223344
.equ NEW_TINT, 0x55667788

# Require %rax == want, or exit with the check number.
.macro expect want, number
	mov	$\number, %edi
	cmp	$\want, %rax
	jne	.Lexit
.endm

.text
.globl _start
.type _start, @function
_start:					# the kernel ABI leaves %rsp 16-byte aligned
	xor	%ebp, %ebp

	xor	%edi, %edi
	call	mem_kind@PLT
	expect	1, 1
	xor	%edi, %edi
	call	surface_kind@PLT
	expect	2, 2
	xor	%edi, %edi
	call	graphics_kind@PLT
	expect	3, 3

	# Compare equal prefixes, then an unsigned difference in both directions.
	lea	high(%rip), %rdi
	lea	low(%rip), %rsi
	mov	$1, %edx
	call	rbtx_memcmp@PLT
	expect	0, 4
	lea	high(%rip), %rdi
	lea	low(%rip), %rsi
	mov	$2, %edx
	call	rbtx_memcmp@PLT
	expect	254, 5
	lea	low(%rip), %rdi
	lea	high(%rip), %rsi
	mov	$2, %edx
	call	rbtx_memcmp@PLT
	expect	-254, 6

	mov	$WIDTH, %edi
	mov	$HEIGHT, %esi
	mov	$OLD_TINT, %edx
	call	rbtx_create@PLT
	mov	$7, %edi
	test	%rax, %rax
	jle	.Lexit
	mov	%rax, %rbx			# surface ID

	mov	%rbx, %rdi
	mov	$NEW_TINT, %esi
	lea	pixels(%rip), %rdx
	mov	$PIXELS * 4, %ecx
	call	rbtx_paint@PLT
	expect	OLD_TINT, 8

	lea	pixels(%rip), %rdi
	mov	$NEW_TINT, %eax
	mov	$PIXELS, %ecx
	repe scasl
	mov	$9, %edi
	jne	.Lexit
	mov	guard(%rip), %eax
	expect	0, 10

	mov	%rbx, %rdi
	call	rbtx_tint@PLT
	expect	NEW_TINT, 11
	mov	%rbx, %rdi
	call	rbtx_destroy@PLT
	expect	1, 12
	mov	%rbx, %rdi
	call	rbtx_tint@PLT
	expect	-1, 13

	xor	%edi, %edi
.Lexit:
	mov	$60, %eax			# exit(%edi)
	syscall
.size _start, . - _start

.section .rodata
high:	.byte 0x2a, 0xff
low:	.byte 0x2a, 0x01

.bss
.balign 4
pixels:	.skip PIXELS * 4
guard:	.skip 4				# must remain zero

.section .note.GNU-stack, "", @progbits
