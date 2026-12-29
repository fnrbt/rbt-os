/*
 * Paired-worker supervision stimulus: flat PIC, entry at .text+0, no stack.
 *
 * In:  RDI = lane (0/1), RSI = shared RW page; both are preserved.
 * Page: u32 phase at lane*64 (written only by that lane), u32 mode at +128.
 *
 * Mode 0: rendezvous at phases 1, 2, 3, then syscall with EAX = canary+lane.
 * Mode 1: after phase 1, lane 0 faults (#UD); lane 1 spins at phase 1.
 * Mode 2: after phase 1, both lanes spin at phase 1.
 * Mode 3: solo lane; the absent peer holds it in the first wait.
 *
 * Spins are unbounded here: the gate's external one-shot timer ends them,
 * and an interrupted lane is never resumed.
 */
	.text
	.globl	supervision_pair
	.type	supervision_pair, @function
supervision_pair:
	mov	%edi, %edx
	shl	$6, %edx
	mov	%edx, %ecx
	xor	$64, %ecx
	add	%rsi, %rdx		/* own phase */
	add	%rsi, %rcx		/* peer phase */

	mov	$1, %eax
	xchg	%eax, (%rdx)
1:	pause
	cmpl	$1, (%rcx)
	jb	1b

	mov	128(%rsi), %eax
	test	%eax, %eax
	jnz	4f

	mov	$2, %eax
	xchg	%eax, (%rdx)
2:	pause
	cmpl	$2, (%rcx)
	jb	2b

	mov	$3, %eax
	xchg	%eax, (%rdx)
3:	pause
	cmpl	$3, (%rcx)
	jb	3b

	lea	0x5052494f(%rdi), %eax	/* distinct per-lane canary */
#ifdef SUPERVISION_PAIR_HOST
	ret; nop			/* host test only: same size as syscall */
#else
	syscall
#endif
	ud2				/* success must not return */

4:	cmp	$1, %eax
	jne	5f
	test	%edi, %edi
	jnz	5f
	ud2				/* mode 1, lane 0 */
5:	pause
	jmp	5b
	.size	supervision_pair, . - supervision_pair

	.section .note.GNU-stack, "", @progbits
