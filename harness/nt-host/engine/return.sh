#!/usr/bin/env bash
set -euo pipefail
src=$1
(cd "$src/../sdk/include/asm" && sha256sum -c --quiet - <<'EOF'
0e42ea54bba8f79ea9c9f70d5d53ca3efed75a8aba8b9b5cb905a645fa30d274  trapamd64.inc
EOF
)

python3 - "$src/../sdk/include/asm/trapamd64.inc" <<'PY'
from pathlib import Path
import os
import re
import sys

split = os.environ.get('RBT_NT_SPLIT', '0')
if split not in ('0', '1'):
    sys.exit(f'return.sh: RBT_NT_SPLIT must be 0 or 1, not {split!r}')
desktop = os.environ.get('RBT_NT_DESKTOP_SPLIT', '0')
if desktop not in ('0', '1') or (desktop == '1' and split != '1'):
    sys.exit(f'return.sh: RBT_NT_DESKTOP_SPLIT must be 0, or 1 with RBT_NT_SPLIT=1, not {desktop!r}')
upstream = Path(sys.argv[1]).read_text()
trap = Path('trap.S.new')
text = trap.read_text()


def replace_once(text, old, new):
    if text.count(old) != 1:
        sys.exit(f'return.sh: expected exactly one {old!r}')
    return text.replace(old, new, 1)


def hosted_macro(name, hosted_name):
    macros = re.findall(rf'^MACRO\({name}[,)][\s\S]*?^ENDM$', upstream, re.M)
    if len(macros) != 1:
        sys.exit(f'return.sh: expected exactly one upstream {name} macro')
    return replace_once(macros[0], f'MACRO({name}', f'MACRO({hosted_name}')


# Clone only the macros used by the service/exception return. FS keeps the
# PCR and GS keeps the TEB, so the service exit does not restore NT segments.
irql_check = hosted_macro('ASSERT_TRAP_FRAME_IRQL_VALID', 'RbtAssertTrapFrameIrqlValid')
irql_check = replace_once(irql_check, 'mov rax, cr8', 'movzx eax, byte ptr fs:[0x50]')
passive_check = hosted_macro('ASSERT_IRQL_PASSIVE', 'RbtAssertIrqlPassive')
passive_check = replace_once(passive_check, 'mov rax, cr8', 'movzx eax, byte ptr fs:[0x50]')
exit_trap = hosted_macro('ExitTrap', 'RbtExitTrap')
exit_trap = replace_once(exit_trap, 'ASSERT_TRAP_FRAME_IRQL_VALID', 'RbtAssertTrapFrameIrqlValid')
exit_trap = replace_once(exit_trap, 'ASSERT_IRQL_PASSIVE', 'RbtAssertIrqlPassive')
exit_trap = replace_once(exit_trap, 'gs:[PcCurrentThread]', 'fs:[PcCurrentThread]')
exit_trap = replace_once(exit_trap, '''    if (Flags AND TF_SEGMENTS)
        /* Restore segment selectors */
        mov ds, [rbp + KTRAP_FRAME_SegDs]
        mov es, [rbp + KTRAP_FRAME_SegEs]
        mov fs, [rbp + KTRAP_FRAME_SegFs]
    endif

''', '')
exit_trap = replace_once(exit_trap, '''    cli

    /* Swap gs to user mode */
    swapgs

kernel_mode_return:''', '''kernel_mode_return:
    /* The software IF follows the restored NT frame. */
    test dword ptr [rbp + KTRAP_FRAME_EFlags], HEX(200)
    setz byte ptr fs:[0xc0]

    /* Long-mode IRETQ at the same CPL still restores RSP and RFLAGS.
       Use the real selectors, not NT's logical user/kernel selectors.
       Keep the logical CS until the upstream user APC check has run. */
    mov ax, cs
    mov [rbp + KTRAP_FRAME_SegCs], ax
    mov ax, ss
    mov [rbp + KTRAP_FRAME_SegSs], ax''')
include = '#include <trapamd64.inc>\n'
text = replace_once(text, include, include + '\n' + '\n\n'.join((irql_check, passive_check, exit_trap)) + '\n')
text = replace_once(text, 'ExitTrap (TF_SEGMENTS or TF_CHECKUSERAPC)', 'RbtExitTrap TF_CHECKUSERAPC')

# The genuine APC helper runs at software APC_LEVEL with interrupts enabled
# during delivery. No hardware interrupt masking is needed around its epilog.
start = 'PUBLIC KiInitiateUserApc\n.PROC KiInitiateUserApc\n'
end = '\n.ENDP\n'
_, found, tail = text.partition(start)
body, closed, _ = tail.partition(end)
if not found or not closed:
    sys.exit('return.sh: missing KiInitiateUserApc body')
apc = replace_once(body, '    mov rax, APC_LEVEL\n    mov cr8, rax', '    mov byte ptr fs:[0x50], APC_LEVEL')
apc = replace_once(apc, '    sti', '    mov byte ptr fs:[0xc0], 0')
apc = replace_once(apc, '''    /* Disable interrupts again */
    cli

    /* Go back to PASSIVE_LEVEL */
    mov rax, PASSIVE_LEVEL
    mov cr8, rax''', '''    /* Go back to PASSIVE_LEVEL */
    mov byte ptr fs:[0x50], PASSIVE_LEVEL''')
text = replace_once(text, start + body + end, start + apc + end)

# An isolated client never runs on this root. Where a user thread's startup
# would IRETQ to it, hand the finished trap frame to the executive's trap loop
# on the same kernel stack. Exits to kernel mode keep the upstream IRETQ.
if split == '1' and desktop == '0':
    text = replace_once(text, '''    /* Return */
    mov rbp, rsp
    RbtExitTrap TF_CHECKUSERAPC
.ENDP
''', '''    /* Return */
    mov rbp, rsp
    test byte ptr [rbp + KTRAP_FRAME_SegCs], 1
    jnz RbtSplitDispatch
    RbtExitTrap TF_CHECKUSERAPC
.ENDP


EXTERN RbtSplitEnter:PROC

/* rsp and rbp point to the user trap frame. Does not return. */
PUBLIC RbtSplitDispatch
.PROC RbtSplitDispatch
    .PUSHFRAME
    .ALLOCSTACK (KTRAP_FRAME_LENGTH - MachineFrameLength)
    sub rsp, 32
    .ALLOCSTACK 32
    .ENDPROLOG

    mov rdx, fs:[PcCurrentThread]
    HANDLE_USER_APCS rdx, rbp
    mov rcx, rbp
    call RbtSplitEnter
    ud2
.ENDP
''')

# In the desktop split only an external process is isolated. Its threads use the
# same service entry, dispatcher and exits as every other thread, but arrive from
# and leave through split_desktop.inc. Trusted threads keep the local return.
if desktop == '1':
    text = replace_once(text, 'EXTERN KiSystemCallHandler:PROC\n', '''EXTERN KiSystemCallHandler:PROC
EXTERN RbtSplitIsolated:PROC
EXTERN RbtSplitBegin:PROC
EXTERN RbtSplitEnd:PROC
EXTERN RbtSplitReturn:PROC
''')
    # RbtSplitEntry joins here, with the frame and registers already in place.
    text = replace_once(text, '''    /* Get the current thread and the trap frame */
    mov rax, fs:[PcCurrentThread]
''', '''GLOBAL_LABEL RbtSplitServiceEntry

    /* Get the current thread and the trap frame */
    mov rax, fs:[PcCurrentThread]
''')
    # Take the handler and register arguments from the home space, where they
    # are out of reach of a context set by another thread.
    text = replace_once(text, '''    /* Call the C-handler (will enable interrupts) */
    call KiSystemCallHandler

    /* The return value from KiSystemCallHandler is the address of the Nt-function */
    mov rcx, [rsp + MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_Rcx]
    mov rdx, [rsp + MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_Rdx]
    mov r8, [rsp + MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_R8]
    mov r9, [rsp + MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_R9]
    call rax
''', '''    /* Check an isolated client's call, which may choose the handler */
    lea rcx, [rsp + MAX_SYSCALL_PARAM_SIZE]
    call RbtSplitBegin
    test rax, rax
    jnz RbtSplitHandlerChosen

    /* Call the C-handler (will enable interrupts) */
    call KiSystemCallHandler

RbtSplitHandlerChosen:
    lea rcx, [rsp + MAX_SYSCALL_PARAM_SIZE]
    mov rdx, rax
    call RbtSplitEnd

    /* P5 is the address of the Nt-function */
    mov rax, [rsp + MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_P5]
    mov rcx, [rsp + MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_P1Home]
    mov rdx, [rsp + MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_P2Home]
    mov r8, [rsp + MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_P3Home]
    mov r9, [rsp + MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_P4Home]
    call rax
''')
    text = replace_once(text, '''    /* Check for pending user APCs */
    mov rcx, fs:[PcCurrentThread]
''', '''    /* The check below, and any APC, will need the result */
    mov [rsp + MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_Rax], rax

    /* Publish an isolated client's outputs, which may change the result. The
       service's own arguments, dead by now, are the callee's home space. */
    lea rcx, [rsp + MAX_SYSCALL_PARAM_SIZE]
    mov rdx, rax
    call RbtSplitReturn
    mov rax, [rsp + MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_Rax]

    /* Check for pending user APCs */
    mov rcx, fs:[PcCurrentThread]
''')
    text = replace_once(text, '''    /* Restore MCXSR */
    ldmxcsr [rsp + MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_MxCsr]
''', '''    /* Never load an isolated client's state here */
    call RbtSplitIsolated
    test al, al
    jnz RbtSplitServiceReturn
    mov rax, [rsp + MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_Rax]

    /* Restore MCXSR */
    ldmxcsr [rsp + MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_MxCsr]
''')
    text = replace_once(text, '''    /* Return */
    mov rbp, rsp
    RbtExitTrap TF_CHECKUSERAPC
.ENDP
''', '''    /* Return */
    mov rbp, rsp
    test byte ptr [rbp + KTRAP_FRAME_SegCs], 1
    jz RbtLocalExit

    /* The trap frame starts with the callee's home space */
    call RbtSplitIsolated
    test al, al
    jz RbtLocalExit
    sub rsp, MAX_SYSCALL_PARAM_SIZE
    jmp RbtSplitExit

RbtLocalExit:
    RbtExitTrap TF_CHECKUSERAPC
.ENDP


EXTERN RbtSplitSeed:PROC
EXTERN RbtSplitFault:PROC
EXTERN RbtSplitFinishService:PROC
EXTERN RbtSplitExitFrame:PROC
EXTERN RbtSplitResume:PROC

/* These procedures share KiSystemCallEntry64's stack layout, so NT can unwind
   from any call in them to the trap frame. None of them returns. */

/* rcx is the private record of a client that has just stopped. */
PUBLIC RbtSplitEntry
.PROC RbtSplitEntry
    .PUSHFRAME
    .ALLOCSTACK (KTRAP_FRAME_LENGTH + MAX_SYSCALL_PARAM_SIZE - MachineFrameLength)
    .SAVEREG rbp, MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_Rbp
    .ENDPROLOG

    /* Save the user mode rsp in the PCR and leave the old stack at once */
    mov rax, [rcx + 56]
    mov fs:[PcUserRsp], rax
    mov rsp, fs:[PcRspBase]
    sub rsp, (KTRAP_FRAME_LENGTH + MAX_SYSCALL_PARAM_SIZE)
    ldmxcsr fs:[PcMxCsr]

    lea rcx, [rsp + MAX_SYSCALL_PARAM_SIZE]
    call RbtSplitSeed

    /* Nonvolatile registers stay live, as after a real trap */
    mov rbx, [rax + 8]
    mov rsi, [rax + 32]
    mov rdi, [rax + 40]
    mov rbp, [rax + 48]
    mov r12, [rax + 96]
    mov r13, [rax + 104]
    mov r14, [rax + 112]
    mov r15, [rax + 120]
    movaps xmm6, [rax + 448]
    movaps xmm7, [rax + 464]
    movaps xmm8, [rax + 480]
    movaps xmm9, [rax + 496]
    movaps xmm10, [rax + 512]
    movaps xmm11, [rax + 528]
    movaps xmm12, [rax + 544]
    movaps xmm13, [rax + 560]
    movaps xmm14, [rax + 576]
    movaps xmm15, [rax + 592]

    /* RbtSplitResume admits only a syscall (1), the end of a quantum (2) or a
       fault (3), with RBT_NT_ASYNC or without. RbtSplitFault takes the last two */
    cmp qword ptr [rax + 160], 1
    je RbtSplitServiceEntry

    lea rcx, [rsp + MAX_SYSCALL_PARAM_SIZE]
    call RbtSplitFault
    jmp RbtSplitExit
.ENDP

/* A service has returned; rbp is live and the result is in the trap frame. */
PUBLIC RbtSplitServiceReturn
.PROC RbtSplitServiceReturn
    .PUSHFRAME
    .ALLOCSTACK (KTRAP_FRAME_LENGTH + MAX_SYSCALL_PARAM_SIZE - MachineFrameLength)
    .SAVEREG rbp, MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_Rbp
    .ENDPROLOG

    mov [rsp + MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_Rbp], rbp
    lea rcx, [rsp + MAX_SYSCALL_PARAM_SIZE]
    call RbtSplitFinishService
    jmp RbtSplitExitNoApc
.ENDP

/* The trap frame is complete and the other nonvolatile registers are live. */
PUBLIC RbtSplitExit
.PROC RbtSplitExit
    .PUSHFRAME
    .ALLOCSTACK (KTRAP_FRAME_LENGTH + MAX_SYSCALL_PARAM_SIZE - MachineFrameLength)
    .SAVEREG rbp, MAX_SYSCALL_PARAM_SIZE + KTRAP_FRAME_Rbp
    .ENDPROLOG

    mov rdx, fs:[PcCurrentThread]
    lea r10, [rsp + MAX_SYSCALL_PARAM_SIZE]
    HANDLE_USER_APCS rdx, r10

GLOBAL_LABEL RbtSplitExitNoApc

    call RbtSplitExitFrame
    mov [rax + 8], rbx
    mov [rax + 32], rsi
    mov [rax + 40], rdi
    mov [rax + 96], r12
    mov [rax + 104], r13
    mov [rax + 112], r14
    mov [rax + 120], r15
    movaps [rax + 448], xmm6
    movaps [rax + 464], xmm7
    movaps [rax + 480], xmm8
    movaps [rax + 496], xmm9
    movaps [rax + 512], xmm10
    movaps [rax + 528], xmm11
    movaps [rax + 544], xmm12
    movaps [rax + 560], xmm13
    movaps [rax + 576], xmm14
    movaps [rax + 592], xmm15

    lea rcx, [rsp + MAX_SYSCALL_PARAM_SIZE]
    call RbtSplitResume
    ud2
.ENDP
''')

    # A user callback starts at the dispatcher with everything but RSP zeroed.
    # The nonvolatile registers already are.
    callback = Path('usercall_asm.S.new')
    code = callback.read_text()
    code = replace_once(code, 'EXTERN KiInitiateUserApc:PROC\n', '''EXTERN KiInitiateUserApc:PROC
EXTERN RbtSplitIsolated:PROC
EXTERN RbtSplitFinishCallback:PROC
EXTERN RbtSplitExit:PROC
''')
    code = replace_once(code, '    /* Check for pending user APC */\n', '''    /* The trap frame starts with the callee's home space */
    call RbtSplitIsolated
    test al, al
    jz RbtLocalCallback
    mov rcx, rsp
    call RbtSplitFinishCallback
    sub rsp, MAX_SYSCALL_PARAM_SIZE
    jmp RbtSplitExit

RbtLocalCallback:
    /* Check for pending user APC */
''')
    callback.write_text(code)
trap.write_text(text)
PY
