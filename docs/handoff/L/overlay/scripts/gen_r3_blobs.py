#!/usr/bin/env python3
"""Hand-assembled ring-3 test programs for the OS (no toolchain needed).
Writes F# int-array ELF images to stdout, for os/user_blobs.fs:
  xmmTestElf  - SIMD-state checker: XMM0-15 = per-proc (seed in RDI) 128-bit
                patterns, re-checked forever; "." per 200k rounds,
                "X<reg a..p><seed digit>" on a foreign value.
  counterElf  - spins incrementing the qword at IPC page + 256 (fairness).
  ringEchoElf - ring handoff client: sends 1..1000 on handle 0, expects 3v
                back on handle 1, checks bad handles read -1, sends 0;
                "D" done, "E" wrong reply, "B" bad handle not refused.
  faultElf    - prints "F<kind>" then does fault <kind> (RDI): 1 read kernel
                low memory, 2 read the unmapped 0x100_0000_0000, 3 HLT (#GP),
                4 UD2, 5 divide by zero, 6 jump into kernel code, 7 write its own
                code, 8 execute its stack; prints
                "S<kind>" if it survives (isolation broken)."""
import struct, sys
VA = 0x8000001000
IPC = 0x8000010000

def P(n): return ((0x1111111111111111 * (n + 1)) ^ 0x0123456789ABCDEF ^ (n << 56)) & 0xFFFFFFFFFFFFFFFF

def xmm_code():
    code = bytearray()
    e = code.extend
    e(b'\x48\x83\xE4\xF0')                       # and rsp,-16
    e(b'\x48\x83\xEC\x10')                       # sub rsp,16
    e(b'\x49\x89\xFC')                           # mov r12, rdi (seed)
    e(b'\x48\xB8' + struct.pack('<Q', 0x0101010101010101))
    e(b'\x49\x89\xFD')                           # mov r13, rdi
    e(b'\x4C\x0F\xAF\xE8')                       # imul r13, rax  (r13 = seed * 0x0101..)
    for n in range(16):
        e(b'\x48\xB8' + struct.pack('<Q', P(n)))                   # mov rax, P(n)
        e(b'\x4C\x31\xE8')                                         # xor rax, r13
        e(bytes([0x66, 0x4C if n >= 8 else 0x48, 0x0F, 0x6E, 0xC0 | ((n & 7) << 3)]))  # movq xmmN, rax
        r = [0x45] if n >= 8 else []
        e(bytes([0x66] + r + [0x0F, 0x6C, 0xC0 | ((n & 7) << 3) | (n & 7)]))  # punpcklqdq
    e(b'\x41\xBF' + struct.pack('<I', 200000))   # mov r15d, K
    loop = len(code)
    fails = []
    for n in range(16):
        e(b'\xBB' + struct.pack('<I', n))                          # mov ebx, n
        r = [0x44] if n >= 8 else []
        e(bytes([0xF3] + r + [0x0F, 0x7F, 0x04 | ((n & 7) << 3), 0x24]))  # movdqu [rsp], xmmN
        e(b'\x48\xB8' + struct.pack('<Q', P(n)))
        e(b'\x4C\x31\xE8')                                         # xor rax, r13
        e(b'\x48\x39\x04\x24'); e(b'\x0F\x85'); fails.append(len(code)); e(b'\0\0\0\0')
        e(b'\x48\x39\x44\x24\x08'); e(b'\x0F\x85'); fails.append(len(code)); e(b'\0\0\0\0')
    e(b'\x49\xFF\xCF')                                             # dec r15
    e(b'\x0F\x85' + struct.pack('<i', loop - (len(code) + 6)))     # jnz loop
    e(b'\xB8\x55\x00\x00\x00\xBF\x2E\x00\x00\x00\x0F\x05')         # putc '.'
    e(b'\x41\xBF' + struct.pack('<I', 200000))
    e(b'\xE9' + struct.pack('<i', loop - (len(code) + 5)))         # jmp loop
    fail = len(code)
    for f in fails: code[f:f+4] = struct.pack('<i', fail - (f + 4))
    e(b'\xB8\x55\x00\x00\x00\xBF\x58\x00\x00\x00\x0F\x05')         # putc 'X'
    e(b'\x89\xDF\x83\xC7\x61\xB8\x55\x00\x00\x00\x0F\x05')         # putc 'a'+reg
    e(b'\x44\x89\xE7\x83\xC7\x30\xB8\x55\x00\x00\x00\x0F\x05')     # putc '0'+seed
    e(b'\xB8\x55\x00\x00\x00\xBF\x0A\x00\x00\x00\x0F\x05')         # putc '\n'
    spin = len(code)
    e(b'\xB8\x60\x00\x00\x00\x0F\x05')                             # yield
    e(b'\xE9' + struct.pack('<i', spin - (len(code) + 5)))
    return bytes(code)

def counter_code():
    return (b'\x48\xB8' + struct.pack('<Q', IPC + 256) +           # mov rax, IPC+256
            b'\x48\xFF\x00' + b'\xEB\xFB')                         # l: inc qword [rax] ; jmp l

def fault_code():
    c = bytearray(); e = c.extend
    def putc_imm(ch): e(b'\xBF' + struct.pack('<I', ch) + b'\xB8\x55\x00\x00\x00\x0F\x05')
    def putc_kind(): e(b'\x44\x89\xEF\x83\xC7\x30\xB8\x55\x00\x00\x00\x0F\x05')
    e(b'\x49\x89\xFD')                         # mov r13, rdi (kind)
    putc_imm(ord('F')); putc_kind(); putc_imm(10)
    faults = {
        1: b'\xB8\x00\x00\x10\x00\x48\x8B\x00',                    # mov eax,0x100000 ; mov rax,[rax]
        2: b'\x48\xB8' + struct.pack('<Q', 0x10000000000) + b'\x48\x8B\x00',
        3: b'\xF4',                                                    # hlt
        4: b'\x0F\x0B',                                                # ud2
        5: b'\x31\xD2\x31\xC0\x31\xC9\x48\xF7\xF1',                    # div rcx (rcx=0)
        6: b'\xB8\x00\x00\x10\x00\xFF\xE0',                            # jmp 0x100000
        7: b'\x48\x8D\x05\x00\x00\x00\x00\xC6\x00\xC3',                # write own code (W^X)
        8: b'\x48\x8D\x44\x24\xC0\xC6\x00\xC3\xFF\xD0',                # run a RET on the stack (NX)
    }
    jumps = {}
    for k in faults:
        e(bytes([0x41, 0x83, 0xFD, k, 0x0F, 0x84])); jumps[k] = len(c); e(b'\0\0\0\0')
    survive_jmps = []
    e(b'\xE9'); survive_jmps.append(len(c)); e(b'\0\0\0\0')       # unknown kind: survive
    for k, body in faults.items():
        c[jumps[k]:jumps[k]+4] = struct.pack('<i', len(c) - (jumps[k] + 4))
        e(body)
        e(b'\xE9'); survive_jmps.append(len(c)); e(b'\0\0\0\0')
    surv = len(c)
    for j in survive_jmps: c[j:j+4] = struct.pack('<i', surv - (j + 4))
    putc_imm(ord('S')); putc_kind(); putc_imm(10)
    spin = len(c)
    e(b'\xB8\x60\x00\x00\x00\x0F\x05')
    e(b'\xE9' + struct.pack('<i', spin - (len(c) + 5)))
    return bytes(c)

def ring_echo_code():
    c = bytearray(); e = c.extend
    def putc_imm(ch): e(b'\xBF' + struct.pack('<I', ch) + b'\xB8\x55\x00\x00\x00\x0F\x05')
    def sys_(n): e(b'\xB8' + struct.pack('<I', n) + b'\x0F\x05')
    def jcc(op):            # 0F op rel32, returns patch offset
        e(bytes([0x0F, op])); o = len(c); e(b'\0\0\0\0'); return o
    def jmp_to(target): e(b'\xE9' + struct.pack('<i', target - (len(c) + 5)))
    def patch(o, target): c[o:o+4] = struct.pack('<i', target - (o + 4))
    e(b'\x41\xBC\x01\x00\x00\x00')                 # mov r12d, 1
    loop = len(c)
    send = len(c)
    e(b'\x4C\x89\xE7\x48\xC1\xE7\x08')              # mov rdi, r12 ; shl rdi, 8 (handle 0)
    sys_(0x62)
    e(b'\x48\x85\xC0'); o_sent = jcc(0x85)          # test rax,rax ; jnz sent
    sys_(0x60); jmp_to(send)                         # full: yield, retry
    sent = len(c); patch(o_sent, sent)
    recv = len(c)
    e(b'\xBF\x01\x00\x00\x00'); sys_(0x63)          # read handle 1
    e(b'\x48\x83\xF8\xFF'); o_got = jcc(0x85)      # cmp rax,-1 ; jne got
    sys_(0x60); jmp_to(recv)
    got = len(c); patch(o_got, got)
    e(b'\x4B\x8D\x0C\x64')                          # lea rcx, [r12+r12*2]
    e(b'\x48\x39\xC8'); o_err = jcc(0x85)           # cmp rax, rcx ; jne err
    e(b'\x49\xFF\xC4')                              # inc r12
    e(b'\x49\x81\xFC' + struct.pack('<I', 1001))    # cmp r12, 1001
    o_loop = jcc(0x85); patch(o_loop, loop)
    e(b'\xBF\x07\x00\x00\x00'); sys_(0x63)          # unset handle 7
    e(b'\x48\x83\xF8\xFF'); o_b1 = jcc(0x85)
    e(b'\xBF\xC8\x00\x00\x00'); sys_(0x63)          # handle 200
    e(b'\x48\x83\xF8\xFF'); o_b2 = jcc(0x85)
    e(b'\x31\xFF'); sys_(0x62)                        # send 0: done
    putc_imm(ord('D')); putc_imm(10)
    spin = len(c); sys_(0x60); jmp_to(spin)
    err = len(c); patch(o_err, err)
    putc_imm(ord('E')); putc_imm(10); jmp_to(spin)
    bad = len(c); patch(o_b1, bad); patch(o_b2, bad)
    putc_imm(ord('B')); putc_imm(10); jmp_to(spin)
    return bytes(c)

def elf(code, flags=5):
    off = 64 + 56
    eh = b'\x7fELF' + bytes([2, 1, 1, 0]) + bytes(8)
    eh += struct.pack('<HHIQQQIHHHHHH', 2, 0x3E, 1, VA, 64, 0, 0, 64, 56, 1, 64, 0, 0)
    ph = struct.pack('<IIQQQQQQ', 1, flags, off, VA, VA, len(code), len(code), 0x1000)
    return eh + ph + code

def fs(name, comment, img):
    out = ['', '// ' + comment, '// Generated by scripts/gen_r3_blobs.py.',
           'let %sLen = %d' % (name, len(img)), '', 'let %s : int[] = [|' % name]
    for i in range(0, len(img), 16):
        out.append('    ' + '; '.join('0x%02X' % b for b in img[i:i+16]) + ';')
    out[-1] = out[-1].rstrip(';')
    out.append('|]')
    return '\n'.join(out) + '\n'

sys.stdout.write(fs('xmmTestElf', 'Ring-3 SIMD-state checker (opt/fsc/xmmtest): per-seed XMM0-15 patterns, "X<reg><seed>" on a mismatch.', elf(xmm_code())))
sys.stdout.write(fs('counterElf', 'Ring-3 counter (opt/fsc/r3multi): increments the qword at IPC page + 256 forever.', elf(counter_code())))
sys.stdout.write(fs('faultElf', 'Ring-3 fault test (opt/fsc/r3fault): "F<kind>", then fault <kind> (RDI); "S<kind>" = survived.', elf(fault_code())))
sys.stdout.write(fs('ringEchoElf', 'Ring-3 ring-handoff client (opt/fsc/r3ring): echo over handles 0/1, "D" when done.', elf(ring_echo_code())))
