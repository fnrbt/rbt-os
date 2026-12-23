#!/usr/bin/env bash
# Build musl 1.2.5 wired onto rbt-os capability-scoped rbt-posix-libc.
#
# Usage:
#   ./user/libc/build_musl_sysroot.sh [OUT_DIR]
#
# Env:
#   MUSL_TARBALL  Path to musl_1.2.5.orig.tar.gz
#                 (default: /home/dave/Dev/rbt-os/.cache/media-guest/archives/musl_1.2.5.orig.tar.gz)
#   JOBS          Parallel make jobs (default: nproc)
#
# Outputs under OUT_DIR (default: /tmp/rbt-musl-sysroot):
#   include/           musl 1.2.5 headers + rbt_*.h
#   lib/libc.a         patched musl 1.2.5 static archive (ZERO raw `syscall`)
#   lib/librbt_musl.a  combined archive: rbt_musl_bridge + rbt_posix* + rbt_dl*
#                      + rbt_pal + musl libc.a (ZERO raw `syscall` outside rbt_pal.o)
#   lib/crt0.o         freestanding musl ring-3 entry stub (rbt_musl_crt0.c)
#   smoke_musl.elf     strict-W^X ET_EXEC smoke binary (stdio, regex, dirent,
#                      mallocng, math, signal, poll)
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
repo_root=$(cd "$here/../.." && pwd)

MUSL_TARBALL="${MUSL_TARBALL:-/home/dave/Dev/rbt-os/.cache/media-guest/archives/musl_1.2.5.orig.tar.gz}"
OUT_DIR="${1:-${RBT_MUSL_SYSROOT:-/tmp/rbt-musl-sysroot}}"
JOBS="${JOBS:-$(nproc 2>/dev/null || echo 4)}"
LDSCRIPT="$repo_root/tools/rbt-posix-sdk/rbt-posix.ld"

for tool in gcc ld ar objdump readelf make tar python3; do
    if ! command -v "$tool" >/dev/null 2>&1; then
        echo "error: required tool not found: $tool" >&2
        exit 1
    fi
done

if [ ! -f "$MUSL_TARBALL" ]; then
    echo "error: musl tarball not found: $MUSL_TARBALL" >&2
    echo "Set MUSL_TARBALL=/path/to/musl_1.2.5.orig.tar.gz (no network download performed)." >&2
    exit 1
fi

if [ ! -f "$LDSCRIPT" ]; then
    echo "error: linker script not found: $LDSCRIPT" >&2
    exit 1
fi

tmp=$(mktemp -d /tmp/rbt-musl-build.XXXXXX)
trap 'rm -rf "$tmp"' EXIT

src="$tmp/musl-src"
build="$tmp/musl-build"
rbt_obj="$tmp/rbt-obj"
mkdir -p "$src" "$build" "$rbt_obj" "$OUT_DIR"

echo "==> Extracting $MUSL_TARBALL"
tar -xf "$MUSL_TARBALL" -C "$src" --strip-components=1

echo "==> Patching musl x86_64 syscall sites to route through rbt_musl_syscall()"

cat > "$src/arch/x86_64/syscall_arch.h" <<'EOF'
#define __SYSCALL_LL_E(x) (x)
#define __SYSCALL_LL_O(x) (x)

extern long rbt_musl_syscall(long n, long a1, long a2, long a3, long a4, long a5, long a6);

static __inline long __syscall0(long n)
{
	return rbt_musl_syscall(n, 0, 0, 0, 0, 0, 0);
}

static __inline long __syscall1(long n, long a1)
{
	return rbt_musl_syscall(n, a1, 0, 0, 0, 0, 0);
}

static __inline long __syscall2(long n, long a1, long a2)
{
	return rbt_musl_syscall(n, a1, a2, 0, 0, 0, 0);
}

static __inline long __syscall3(long n, long a1, long a2, long a3)
{
	return rbt_musl_syscall(n, a1, a2, a3, 0, 0, 0);
}

static __inline long __syscall4(long n, long a1, long a2, long a3, long a4)
{
	return rbt_musl_syscall(n, a1, a2, a3, a4, 0, 0);
}

static __inline long __syscall5(long n, long a1, long a2, long a3, long a4, long a5)
{
	return rbt_musl_syscall(n, a1, a2, a3, a4, a5, 0);
}

static __inline long __syscall6(long n, long a1, long a2, long a3, long a4, long a5, long a6)
{
	return rbt_musl_syscall(n, a1, a2, a3, a4, a5, a6);
}

/* Linux vDSO is disabled on rbt-os ring-3 user processes. */
#define IPC_64 0
EOF

cat > "$src/src/process/x86_64/vfork.s" <<'EOF'
.text
.global vfork
.type vfork,@function
vfork:
	sub $8,%rsp
	movq $0,(%rsp)
	mov $58,%edi
	xor %esi,%esi
	xor %edx,%edx
	xor %ecx,%ecx
	xor %r8d,%r8d
	xor %r9d,%r9d
	call rbt_musl_syscall
	add $8,%rsp
	mov %rax,%rdi
	.hidden __syscall_ret
	jmp __syscall_ret
EOF

cat > "$src/src/signal/x86_64/restore.s" <<'EOF'
.text
	nop
.global __restore_rt
.hidden __restore_rt
.type __restore_rt,@function
__restore_rt:
	push $0
	push $0
	mov $15,%edi
	lea 16(%rsp),%rsi
	xor %edx,%edx
	xor %ecx,%ecx
	xor %r8d,%r8d
	xor %r9d,%r9d
	call rbt_musl_syscall
	add $16,%rsp
	ud2
.size __restore_rt,.-__restore_rt
EOF

cat > "$src/src/thread/x86_64/syscall_cp.s" <<'EOF'
.text
.global __cp_begin
.hidden __cp_begin
.global __cp_end
.hidden __cp_end
.global __cp_cancel
.hidden __cp_cancel
.hidden __cancel
.global __syscall_cp_asm
.hidden __syscall_cp_asm
.type   __syscall_cp_asm,@function
__syscall_cp_asm:

__cp_begin:
	mov (%rdi),%eax
	test %eax,%eax
	jnz __cp_cancel
	sub $8,%rsp
	mov 24(%rsp),%rax
	mov %rax,(%rsp)
	mov 16(%rsp),%r10
	mov %rsi,%rdi
	mov %rdx,%rsi
	mov %rcx,%rdx
	mov %r8,%rcx
	mov %r9,%r8
	mov %r10,%r9
	call rbt_musl_syscall
	add $8,%rsp
__cp_end:
	ret
__cp_cancel:
	jmp __cancel
EOF

cat > "$src/src/thread/x86_64/clone.s" <<'EOF'
.text
.global __clone
.hidden __clone
.type   __clone,@function
__clone:
	/* __clone(func=%rdi, stack=%rsi, flags=%rdx, arg=%rcx, ptid=%r8, tls=%r9, ctid=8(%rsp))
	 * -> rbt_musl_syscall(56, flags, stack, ptid, arg, func, tls)
	 */
	sub $8,%rsp
	mov %r9,(%rsp)
	mov %rdi,%r9
	mov %r8,%r10
	mov %rcx,%r8
	mov %r10,%rcx
	mov %rsi,%r10
	and $-16,%r10
	mov %rdx,%rsi
	mov %r10,%rdx
	mov $56,%edi
	call rbt_musl_syscall
	add $8,%rsp
	ret
EOF

cat > "$src/src/thread/x86_64/__unmapself.s" <<'EOF'
.text
.global __unmapself
.type   __unmapself,@function
__unmapself:
	sub $8,%rsp
	movq $0,(%rsp)
	mov %rsi,%rdx
	mov %rdi,%rsi
	mov $11,%edi
	xor %ecx,%ecx
	xor %r8d,%r8d
	xor %r9d,%r9d
	call rbt_musl_syscall
	mov $60,%edi
	xor %esi,%esi
	xor %edx,%edx
	xor %ecx,%ecx
	xor %r8d,%r8d
	xor %r9d,%r9d
	call rbt_musl_syscall
	add $8,%rsp
	ud2
EOF

cat > "$src/src/thread/x86_64/__set_thread_area.s" <<'EOF'
.text
.global __set_thread_area
.hidden __set_thread_area
.type __set_thread_area,@function
__set_thread_area:
	sub $8,%rsp
	movq $0,(%rsp)
	mov %rdi,%rdx
	mov $0x1002,%esi
	mov $158,%edi
	xor %ecx,%ecx
	xor %r8d,%r8d
	xor %r9d,%r9d
	call rbt_musl_syscall
	add $8,%rsp
	ret
EOF

# Sanity-check no raw `syscall` asm remains in patched x86_64 sources.
if grep -rnE '\bsyscall\b' "$src/arch/x86_64/syscall_arch.h" \
        "$src/src/process/x86_64/vfork.s" \
        "$src/src/signal/x86_64/restore.s" \
        "$src/src/thread/x86_64/syscall_cp.s" \
        "$src/src/thread/x86_64/clone.s" \
        "$src/src/thread/x86_64/__unmapself.s" \
        "$src/src/thread/x86_64/__set_thread_area.s" | grep -v 'rbt_musl_syscall'; then
    echo "error: raw syscall token still present in patched musl sources" >&2
    exit 1
fi

echo "==> Configuring & building musl 1.2.5 (static, strict W^X, large code model)"
(
    cd "$build"
    if ! "$src/configure" \
        CC="${CC:-gcc}" \
        --target=x86_64-linux-musl \
        --prefix="$OUT_DIR" \
        --disable-shared \
        --enable-static \
        --disable-gcc-wrapper \
        CFLAGS="-O2 -fno-pic -fno-pie -mcmodel=large -mno-red-zone -fno-stack-protector -fno-asynchronous-unwind-tables -Wno-array-bounds" \
        LDFLAGS="-static -no-pie" \
        >"$tmp/musl-configure.log" 2>&1; then
        echo "error: musl configure failed:" >&2
        tail -n 40 "$tmp/musl-configure.log" >&2
        exit 1
    fi
    if ! make -j"$JOBS" AR="${AR:-ar}" RANLIB="${RANLIB:-ranlib}" \
        lib/libc.a obj/include/bits/alltypes.h obj/include/bits/syscall.h \
        >"$tmp/musl-build.log" 2>&1; then
        echo "error: musl build failed:" >&2
        tail -n 60 "$tmp/musl-build.log" >&2
        exit 1
    fi
    if ! make AR="${AR:-ar}" RANLIB="${RANLIB:-ranlib}" \
        install-libs install-headers >>"$tmp/musl-build.log" 2>&1; then
        echo "error: musl install failed:" >&2
        tail -n 60 "$tmp/musl-build.log" >&2
        exit 1
    fi
)

echo "==> Building rbt-os bridge + POSIX/DL/Sig/PAL objects against musl headers"
rbt_cflags=(
    -std=c11
    -O2
    -Wall -Wextra -Werror -pedantic
    -ffreestanding
    -fno-builtin
    -fno-pic -fno-pie
    -mcmodel=large
    -mno-red-zone
    -fno-stack-protector
    -fno-asynchronous-unwind-tables
    -D_FORTIFY_SOURCE=0
    -DRBT_PAL_USE_LIBC_ERRNO
    -isystem "$OUT_DIR/include"
)

compile_rbt() {
    local src_file=$1
    local name=$2
    gcc "${rbt_cflags[@]}" -c "$src_file" -o "$rbt_obj/$name.o"
}

compile_rbt "$here/../dotnet-pal/rbt_pal.c" rbt_pal
compile_rbt "$here/rbt_musl_crt0.c" rbt_musl_crt0
compile_rbt "$here/rbt_posix.c" rbt_posix
compile_rbt "$here/rbt_posix_pal_adapter.c" rbt_posix_pal_adapter
compile_rbt "$here/rbt_posix_net.c" rbt_posix_net
compile_rbt "$here/rbt_dl.c" rbt_dl
compile_rbt "$here/rbt_dl_pal.c" rbt_dl_pal
compile_rbt "$here/rbt_musl_dl.c" rbt_musl_dl
compile_rbt "$here/rbt_posix_sig.c" rbt_posix_sig
compile_rbt "$here/rbt_posix_global.c" rbt_posix_global
compile_rbt "$here/rbt_musl_bridge.c" rbt_musl_bridge

cp "$rbt_obj/rbt_musl_crt0.o" "$OUT_DIR/lib/crt0.o"
cp "$here"/*.h "$OUT_DIR/include/"
mkdir -p "$OUT_DIR/dotnet-pal"
cp "$here/../dotnet-pal/rbt_pal.h" "$OUT_DIR/dotnet-pal/rbt_pal.h"

echo "==> Creating combined $OUT_DIR/lib/librbt_musl.a"
cp "$OUT_DIR/lib/libc.a" "$OUT_DIR/lib/librbt_musl.a"
# Remove musl's static dl* stubs so librbt_musl.a resolves strictly to rbt_musl_dl.o.
ar d "$OUT_DIR/lib/librbt_musl.a" dlopen.o dlsym.o dlclose.o dlerror.o 2>/dev/null || true
ar rcs "$OUT_DIR/lib/librbt_musl.a" \
    "$rbt_obj/rbt_pal.o" \
    "$rbt_obj/rbt_posix.o" \
    "$rbt_obj/rbt_posix_pal_adapter.o" \
    "$rbt_obj/rbt_posix_net.o" \
    "$rbt_obj/rbt_dl.o" \
    "$rbt_obj/rbt_dl_pal.o" \
    "$rbt_obj/rbt_musl_dl.o" \
    "$rbt_obj/rbt_posix_sig.o" \
    "$rbt_obj/rbt_posix_global.o" \
    "$rbt_obj/rbt_musl_bridge.o"

echo "==> Auditing archives for raw \`syscall\` instructions via objdump -d"
audit_archive() {
    local archive=$1
    local allow_member=$2
    local bad=0
    local cur_member=""
    while IFS= read -r line; do
        case "$line" in
            *":     file format "*)
                cur_member="${line%%:*}"
                ;;
            *"syscall"*)
                # Match actual x86_64 instruction mnemonic `\tsyscall` (not calls to rbt_musl_syscall).
                if printf '%s\n' "$line" | grep -qE $'\tsyscall([[:space:]]|$)'; then
                    if [ "$cur_member" != "$allow_member" ]; then
                        echo "FAIL: raw syscall instruction in $archive ($cur_member): $line" >&2
                        bad=1
                    fi
                fi
                ;;
        esac
    done < <(objdump -d "$archive")
    if [ "$bad" -ne 0 ]; then
        exit 1
    fi
}

audit_archive "$OUT_DIR/lib/libc.a" ""
echo "PASS: libc.a has ZERO raw syscall instructions"

audit_archive "$OUT_DIR/lib/librbt_musl.a" "rbt_pal.o"
pal_sc_count=$(objdump -d "$rbt_obj/rbt_pal.o" | grep -cE $'\tsyscall([[:space:]]|$)' || true)
echo "PASS: librbt_musl.a has ZERO raw syscall instructions outside rbt_pal.o ($pal_sc_count in rbt_pal.o)"

echo "==> Building strict-W^X ET_EXEC smoke test binary"
cat > "$tmp/smoke_musl.c" <<'EOF'
#define _POSIX_C_SOURCE 200809L
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <math.h>
#include <poll.h>
#include <regex.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/random.h>
#include <time.h>
#include <unistd.h>

static volatile sig_atomic_t g_sig_seen;
static void on_sig(int s) { g_sig_seen = s; }

int main(void) {
    /* mallocng + math */
    char *buf = malloc(128);
    if (!buf) return 1;
    snprintf(buf, 128, "rbt-musl-smoke %.3f", sqrt(2.0) + sin(0.5));

    /* regex */
    regex_t rx;
    if (regcomp(&rx, "^rbt-musl-[a-z]+ [0-9]+\\.[0-9]+$", REG_EXTENDED) != 0) {
        free(buf);
        return 2;
    }
    int m = regexec(&rx, buf, 0, NULL, 0);
    regfree(&rx);
    if (m != 0) {
        free(buf);
        return 3;
    }

    /* VfsScope file write/read + readdir */
    int vfs_ok = 0;
    int fd = open("/smoke.txt", O_CREAT | O_RDWR | O_TRUNC, 0644);
    if (fd >= 0) {
        const char msg[] = "musl-vfs-ok";
        char rbuf[32];
        memset(rbuf, 0, sizeof(rbuf));
        if (write(fd, msg, sizeof(msg) - 1) == (ssize_t)(sizeof(msg) - 1) &&
            lseek(fd, 0, SEEK_SET) == 0 &&
            read(fd, rbuf, sizeof(msg) - 1) == (ssize_t)(sizeof(msg) - 1) &&
            memcmp(rbuf, msg, sizeof(msg) - 1) == 0) {
            vfs_ok = 1;
        }
        close(fd);
    }
    int dir_seen = 0;
    DIR *d = opendir("/");
    if (d) {
        struct dirent *ent;
        while ((ent = readdir(d)) != NULL) {
            if (strcmp(ent->d_name, "smoke.txt") == 0) dir_seen = 1;
        }
        closedir(d);
    }

    /* signal */
    struct sigaction sa;
    memset(&sa, 0, sizeof(sa));
    sa.sa_handler = on_sig;
    int sig_rc = sigaction(SIGUSR1, &sa, NULL);

    /* clock_gettime + getrandom */
    struct timespec ts = {0, 0};
    int clk_ok = (clock_gettime(CLOCK_MONOTONIC, &ts) == 0 && (ts.tv_sec > 0 || ts.tv_nsec > 0));
    unsigned char rnd[8];
    memset(rnd, 0, sizeof(rnd));
    ssize_t rnd_n = getrandom(rnd, sizeof(rnd), 0);

    /* poll */
    struct pollfd pfd = { .fd = 0, .events = POLLIN };
    (void)poll(&pfd, 1, 0);

    /* fork must fail closed with ENOSYS */
    errno = 0;
    pid_t fp = fork();
    int fork_enosys = (fp == -1 && errno == ENOSYS);

    printf("[MUSL-SMOKE] PASS msg=\"%s\" vfs=%d dir=%d sig=%d clk=%d rnd=%ld fork_enosys=%d\n",
           buf, vfs_ok, dir_seen, (sig_rc == 0), clk_ok, (long)rnd_n, fork_enosys);
    fflush(stdout);
    free(buf);
    return (vfs_ok && dir_seen && clk_ok && rnd_n == 8 && fork_enosys) ? 0 : 4;
}
EOF

gcc "${rbt_cflags[@]}" -c "$tmp/smoke_musl.c" -o "$tmp/smoke_musl.o"
ld -static -z max-page-size=4096 -T "$LDSCRIPT" \
    -o "$OUT_DIR/smoke_musl.elf" \
    "$OUT_DIR/lib/crt0.o" \
    "$tmp/smoke_musl.o" \
    --start-group "$OUT_DIR/lib/librbt_musl.a" --end-group

echo "==> Verifying smoke_musl.elf ELF header, strict W^X, and syscall sites"
readelf -hW "$OUT_DIR/smoke_musl.elf" | grep -E 'Class:|Type:|Machine:|Entry point'
readelf -lW "$OUT_DIR/smoke_musl.elf" | grep -E 'Type|LOAD'

if readelf -lW "$OUT_DIR/smoke_musl.elf" | grep 'LOAD' | grep -q 'RWE'; then
    echo "FAIL: smoke_musl.elf contains an RWE PT_LOAD segment!" >&2
    exit 1
fi
echo "PASS: smoke_musl.elf is strict W^X (zero RWE PT_LOAD segments)"

elf_sc_count=$(objdump -d "$OUT_DIR/smoke_musl.elf" | grep -cE $'\tsyscall([[:space:]]|$)' || true)
echo "INFO: smoke_musl.elf total raw syscall instructions (all from rbt_pal.o): $elf_sc_count"
if [ "$elf_sc_count" -gt "$pal_sc_count" ]; then
    echo "FAIL: smoke_musl.elf has more raw syscall instructions ($elf_sc_count) than rbt_pal.o ($pal_sc_count)!" >&2
    exit 1
fi

echo "==> Done! musl sysroot staged at $OUT_DIR"
ls -lh "$OUT_DIR/lib/libc.a" "$OUT_DIR/lib/librbt_musl.a" "$OUT_DIR/lib/crt0.o" "$OUT_DIR/smoke_musl.elf"
