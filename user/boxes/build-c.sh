#!/usr/bin/env bash
# Trusted freestanding scalar C, not an arbitrary ELF loader.
set -euo pipefail
if [[ $# != 3 || ! $3 =~ ^[a-zA-Z_][a-zA-Z_0-9]*$ ]]; then
    echo 'usage: build-c.sh OUT.rbx SOURCE.c FUNCTION' >&2
    exit 2
fi
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
# Compile together so the compiler sees the actual prototype. Like Port.input,
# the adapter reads the word before the context. No context goes to the leaf.
"${CC:-cc}" -m64 -mno-red-zone -mgeneral-regs-only -ffreestanding -fPIE \
    -fno-asynchronous-unwind-tables -fno-stack-protector -fvisibility=hidden \
    -Wall -Wextra -Werror -O2 -include "$2" -x c -c -o "$work/leaf.o" - <<EOF
typedef unsigned long long rbx_word;
_Static_assert(_Generic(&$3, rbx_word (*)(rbx_word): 1,
    unsigned long (*)(unsigned long): 1, default: 0), "expected unsigned 64-bit word -> word");
rbx_word rbx_entry(const rbx_word *context) { return $3(context[-1]); }
EOF
# A flat link must not bake in addresses. No GOT, imported services or TLS.
LC_ALL=C readelf -Wr "$work/leaf.o" | awk '
    /R_X86_64_/ && $3 != "R_X86_64_PC32" && $3 != "R_X86_64_PLT32" {
        print "unsupported relocation: " $3 > "/dev/stderr"; exit 1
    }'
ld -m elf_x86_64 -T "$here/scalar.ld" -o "$work/leaf.rbx" "$work/leaf.o"
mv -- "$work/leaf.rbx" "$1"
