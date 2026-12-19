#!/usr/bin/env bash
set -euo pipefail
src=$1
(cd "$src/../sdk/include/asm" && sha256sum -c --quiet - <<'EOF'
0e42ea54bba8f79ea9c9f70d5d53ca3efed75a8aba8b9b5cb905a645fa30d274  trapamd64.inc
EOF
)

python3 - "$src/../sdk/include/asm/trapamd64.inc" <<'PY'
from pathlib import Path
import re
import sys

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
trap.write_text(text)
PY
