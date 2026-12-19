"""Retarget the MinGW compiler's assembly directives, not its instructions or ABI."""
import pathlib
import re
import sys

source, destination = map(pathlib.Path, sys.argv[1:])
lines = []
seh_data = False
for line in source.read_text().splitlines():
    text = line.strip()
    # PE unwind tables cannot describe a Linux fault; they are not executable.
    if text in ('.seh_handlerdata', '.seh_code'):
        seh_data = text == '.seh_handlerdata'
        continue
    if seh_data or text.startswith(('.seh_', '.def\t', '.linkonce')):
        continue
    section = re.fullmatch(r'\.section\s+(\S+?),\s*"([bdrwx]+)"', text)
    if section:
        name, flags = section.groups()
        if name.startswith('.rdata$.refptr.'):
            symbol = name.removeprefix('.rdata$')
            # Cross-image pointer cells need loader relocation before RELRO.
            line = f'.section .data.rel.ro.{symbol}, "awG", @progbits, {symbol}, comdat'
        else:
            elf_flags = 'ax' if 'x' in flags else 'aw' if 'w' in flags or 'b' in flags else 'a'
            elf_type = '@nobits' if 'b' in flags else '@progbits'
            line = f'.section {name}, "{elf_flags}", {elf_type}'
    elif text == '.rdata':
        line = '.section .rodata'
    elif text == 'PUBLIC KiUserCallbackExit':
        lines.append('.section .text.KiUserCallbackExit, "ax", @progbits')
    elif text in ('.PROC KiCallUserMode', '.PROC KiCallbackReturn'):
        lines.append(f'.section .text.{text.split()[1]}, "ax", @progbits')
    # These library calls use Microsoft registers, not Linux libc's ABI.
    line = re.sub(r'\b(memcpy|memmove|memset|memcmp)\b', r'HostWin_\1', line)
    lines.append(line)

if seh_data:
    raise SystemExit(f'Unterminated SEH metadata in {source}')
lines.append('.section .note.GNU-stack, "", @progbits')
destination.write_text('\n'.join(lines) + '\n')
