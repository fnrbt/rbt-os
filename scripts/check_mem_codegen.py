"""Inspect actual instruction boundaries, not opcode-looking bytes in immediates."""
from pathlib import Path
import re
import subprocess
import sys

efi = Path(sys.argv[1])
lines = efi.with_name('image.map').read_text().splitlines()
base = int(re.search(r'image base (0x[0-9a-fA-F]+)', lines[0])[1], 16)
functions = {}
for line in lines:
    if line and not line.startswith('#'):
        rva, size, section, module, name = line.split(maxsplit=4)
        if section == '.text' and name.startswith(('Addr_k', 'Mem_k')):
            functions[base + int(rva, 16)] = (name.split('$')[0], int(size, 16))


def check(root, pattern):
    pending = [addr for addr, (name, _) in functions.items() if name == root]
    seen = set()
    while pending:
        address = pending.pop()
        if address in seen:
            continue
        seen.add(address)
        name, size = functions[address]
        asm = subprocess.check_output([
            'objdump', '-d', '-Mintel', '--no-show-raw-insn',
            f'--start-address={address}', f'--stop-address={address + size}', str(efi)
        ], text=True)
        if re.search(pattern, asm):
            print(f'PASS: {root} reaches {pattern} in {name} ({size} bytes)')
            return
        for target in re.findall(r'\b(?:call|jmp)\s+(0x[0-9a-f]+)', asm):
            if int(target, 16) in functions:
                pending.append(int(target, 16))
    raise SystemExit(f'{root}: no reachable {pattern}; inspected {[functions[a][0] for a in seen]}')


check('Mem_kCopyRows', r'\brep movs')
# The thin measured-type wrappers kFill32 and kZeroL inline into callers.
check('Addr_kFillDwords', r'\brep stos\s+DWORD')
check('Addr_kClearBytes', r'\brep stos\s+DWORD')
