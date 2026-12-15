import struct, sys
VA = 0x8000001000
def P(n): return ((0x1111111111111111 * (n + 1)) ^ 0x0123456789ABCDEF ^ (n << 56)) & 0xFFFFFFFFFFFFFFFF
code = bytearray()
def emit(b): code.extend(b)
# align rsp, reserve 16
emit(b'\x48\x83\xE4\xF0')            # and rsp,-16
emit(b'\x48\x83\xEC\x10')            # sub rsp,16
for n in range(16):
    emit(b'\x48\xB8' + struct.pack('<Q', P(n)))                    # mov rax, P(n)
    emit(bytes([0x66, 0x4C if n >= 8 else 0x48, 0x0F, 0x6E, 0xC0 | ((n & 7) << 3)]))  # movq xmmN, rax
    r = [0x45] if n >= 8 else []
    emit(bytes([0x66] + r + [0x0F, 0x6C, 0xC0 | ((n & 7) << 3) | (n & 7)]))  # punpcklqdq xmmN,xmmN
emit(b'\x41\xBF' + struct.pack('<I', 200000))   # mov r15d, K
loop = len(code)
fails = []
for n in range(16):
    emit(b'\xBB' + struct.pack('<I', n))                           # mov ebx, n
    r = [0x44] if n >= 8 else []
    emit(bytes([0xF3] + r + [0x0F, 0x7F, 0x04 | ((n & 7) << 3), 0x24]))  # movdqu [rsp], xmmN
    emit(b'\x48\xB8' + struct.pack('<Q', P(n)))                    # mov rax, P(n)
    emit(b'\x48\x39\x04\x24')                                      # cmp [rsp], rax
    emit(b'\x0F\x85'); fails.append(len(code)); emit(b'\0\0\0\0')  # jne fail
    emit(b'\x48\x39\x44\x24\x08')                                  # cmp [rsp+8], rax
    emit(b'\x0F\x85'); fails.append(len(code)); emit(b'\0\0\0\0')
emit(b'\x49\xFF\xCF')                                              # dec r15
emit(b'\x0F\x85' + struct.pack('<i', loop - (len(code) + 6)))      # jnz loop
emit(b'\xB8\x55\x00\x00\x00\xBF\x2E\x00\x00\x00\x0F\x05')          # putc '.'
emit(b'\x41\xBF' + struct.pack('<I', 200000))                      # mov r15d, K
emit(b'\xE9' + struct.pack('<i', loop - (len(code) + 5)))          # jmp loop
fail = len(code)
for f in fails: code[f:f+4] = struct.pack('<i', fail - (f + 4))
emit(b'\xB8\x55\x00\x00\x00\xBF\x58\x00\x00\x00\x0F\x05')          # putc 'X'
emit(b'\x89\xDF\x83\xC7\x61\xB8\x55\x00\x00\x00\x0F\x05')          # putc 'a'+n
emit(b'\xB8\x55\x00\x00\x00\xBF\x0A\x00\x00\x00\x0F\x05')          # putc '\n'
spin = len(code)
emit(b'\xB8\x60\x00\x00\x00\x0F\x05')                              # yield
emit(b'\xE9' + struct.pack('<i', spin - (len(code) + 5)))          # jmp spin
off = 64 + 56
eh = b'\x7fELF' + bytes([2, 1, 1, 0]) + bytes(8)
eh += struct.pack('<HHIQQQIHHHHHH', 2, 0x3E, 1, VA, 64, 0, 0, 64, 56, 1, 64, 0, 0)
ph = struct.pack('<IIQQQQQQ', 1, 5, off, VA, VA, len(code), len(code), 0x1000)
elf = eh + ph + bytes(code)
assert len(eh) == 64 and len(ph) == 56
out = ['', '// Ring-3 SIMD-state test (fw_cfg opt/fsc/xmmtest): fills XMM0-15 with',
       '// distinct 128-bit patterns, then re-checks them forever; prints "." every',
       '// 200k rounds, "X<reg a..p>" on a mismatch. Hand-assembled by',
       '// scripts/gen_xmm_test_elf.py (no toolchain needed).',
       'let xmmTestElfLen = %d' % len(elf), '', 'let xmmTestElf : int[] = [|']
for i in range(0, len(elf), 16):
    out.append('    ' + '; '.join('0x%02X' % b for b in elf[i:i+16]) + ';')
out[-1] = out[-1].rstrip(';')
out.append('|]')
sys.stdout.write('\n'.join(out) + '\n')
