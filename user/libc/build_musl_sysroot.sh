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
#   RBT_POSIX_ENV_DIR
#                 Opt-in absolute path to a prebuilt user/environments/build.sh posix
#                 directory; packages its GPU libraries, matching libc facade, headers
#                 and demo apps under OUT_DIR/rbt-posix-env, and builds no C GPU
#                 libraries. OUT_DIR/lib keeps only the patched musl, for unported
#                 apps: never combine the two lib directories, as both provide
#                 libc.musl-x86_64.so.1. Requires an explicit absolute OUT_DIR that does
#                 not exist yet; OUT_DIR is removed again on failure. Honors TMPDIR.
#
# Outputs under OUT_DIR (default: /tmp/rbt-musl-sysroot):
#   include/           musl 1.2.5 headers + rbt_*.h
#   lib/libc.a         patched musl 1.2.5 static archive (ZERO raw `syscall`)
#   lib/librbt_musl.a  combined archive: rbt_musl_bridge + rbt_posix* + rbt_dl*
#                      + rbt_pal + musl libc.a (ZERO raw `syscall` outside rbt_pal.o)
#   lib/libc.musl-x86_64.so.1
#                      -fPIC shared library build (strict W^X, zero DT_TEXTREL,
#                      ZERO raw `syscall` outside rbt_pal_*)
#   lib/libc.so        symlink -> libc.musl-x86_64.so.1
#   lib/ld-musl-x86_64.so.1
#                      symlink -> libc.musl-x86_64.so.1
#   smoke_dyn_app.so   dynamic test module with DT_NEEDED libc.musl-x86_64.so.1
#   lib/crt0.o         freestanding musl ring-3 entry stub (rbt_musl_crt0.c)
#   smoke_musl.elf     strict-W^X ET_EXEC smoke binary (stdio, regex, dirent,
#                      mallocng, math, signal, poll)
#   rbt-posix-env/{include,bin,lib}
#                      only with RBT_POSIX_ENV_DIR: the isolated GPU package
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
repo_root=$(cd "$here/../.." && pwd)

MUSL_TARBALL="${MUSL_TARBALL:-/home/dave/Dev/rbt-os/.cache/media-guest/archives/musl_1.2.5.orig.tar.gz}"
OUT_DIR="${1:-${RBT_MUSL_SYSROOT:-/tmp/rbt-musl-sysroot}}"
JOBS="${JOBS:-$(nproc 2>/dev/null || echo 4)}"
LDSCRIPT="$repo_root/tools/rbt-posix-sdk/rbt-posix.ld"

tmp_root=/tmp
if [ -n "${RBT_POSIX_ENV_DIR+set}" ]; then
    tmp_root=${TMPDIR:-/tmp}
    if [[ "$tmp_root" != /* ]]; then
        echo "error: TMPDIR must be an absolute path" >&2
        exit 1
    fi
    if [[ "$RBT_POSIX_ENV_DIR" != /* || ! -d "$RBT_POSIX_ENV_DIR" ]]; then
        echo "error: RBT_POSIX_ENV_DIR must be an absolute path to a directory" >&2
        exit 1
    fi
    if [[ $# -ne 1 || "$1" != /* || -e "$1" || -L "$1" ]]; then
        echo "error: RBT_POSIX_ENV_DIR requires one absolute OUT_DIR argument that does not exist" >&2
        exit 1
    fi
    if [ ! -f "$here/../gpu-c/build.sh" ]; then
        echo "error: RBT_POSIX_ENV_DIR requires $here/../gpu-c/build.sh" >&2
        exit 1
    fi
fi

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

tmp=$(mktemp -d "$tmp_root/rbt-musl-build.XXXXXX")
trap 'rm -rf "$tmp"' EXIT
if [ -n "${RBT_POSIX_ENV_DIR+set}" ]; then
    mkdir -- "$OUT_DIR" # fails if it appeared meanwhile, so cleanup only removes our own
    env_done=0
    trap '[ "$env_done" = 1 ] || rm -rf -- "$OUT_DIR"; rm -rf "$tmp"' EXIT
    echo "==> Packaging GPU libraries, libc facade and apps from $RBT_POSIX_ENV_DIR"
    sh "$here/../gpu-c/build.sh" "$OUT_DIR/rbt-posix-env"
fi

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
	call rbt_musl_syscall@PLT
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
	call rbt_musl_syscall@PLT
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
	call rbt_musl_syscall@PLT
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
	jmp rbt_musl_clone_entry@PLT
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
	call rbt_musl_syscall@PLT
	mov $60,%edi
	xor %esi,%esi
	xor %edx,%edx
	xor %ecx,%ecx
	xor %r8d,%r8d
	xor %r9d,%r9d
	call rbt_musl_syscall@PLT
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
	call rbt_musl_syscall@PLT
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
# Remove musl's static dl*/dynamic-TLS stubs so librbt_musl.a resolves strictly to rbt_musl_dl.o.
ar d "$OUT_DIR/lib/librbt_musl.a" dlopen.o dlsym.o __dlsym.o dlclose.o dlerror.o dladdr.o dlinfo.o dl_iterate_phdr.o __tls_get_addr.o 2>/dev/null || true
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

echo "==> Building shared -fPIC musl 1.2.5 (libc.musl-x86_64.so.1)"
build_pic="$tmp/musl-build-pic"
rbt_obj_pic="$tmp/rbt-obj-pic"
mkdir -p "$build_pic" "$rbt_obj_pic"

(
    cd "$build_pic"
    if ! "$src/configure" \
        CC="${CC:-gcc}" \
        --target=x86_64-linux-musl \
        --prefix="$OUT_DIR" \
        --disable-shared \
        --enable-static \
        --disable-gcc-wrapper \
        CFLAGS="-O2 -fPIC -mno-red-zone -fno-stack-protector -fno-asynchronous-unwind-tables -Wno-array-bounds" \
        LDFLAGS="" \
        >"$tmp/musl-pic-configure.log" 2>&1; then
        echo "error: musl PIC configure failed:" >&2
        tail -n 40 "$tmp/musl-pic-configure.log" >&2
        exit 1
    fi
    if ! make -j"$JOBS" AR="${AR:-ar}" RANLIB="${RANLIB:-ranlib}" \
        lib/libc.a \
        >"$tmp/musl-pic-build.log" 2>&1; then
        echo "error: musl PIC build failed:" >&2
        tail -n 60 "$tmp/musl-pic-build.log" >&2
        exit 1
    fi
)

rbt_pic_cflags=(
    -std=c11
    -O2
    -Wall -Wextra -Werror -pedantic
    -ffreestanding
    -fno-builtin
    -fPIC
    -mno-red-zone
    -fno-stack-protector
    -fno-asynchronous-unwind-tables
    -D_FORTIFY_SOURCE=0
    -DRBT_PAL_USE_LIBC_ERRNO
    -isystem "$OUT_DIR/include"
)

compile_rbt_pic() {
    local src_file=$1
    local name=$2
    gcc "${rbt_pic_cflags[@]}" -c "$src_file" -o "$rbt_obj_pic/$name.o"
}

compile_rbt_pic "$here/../dotnet-pal/rbt_pal.c" rbt_pal
compile_rbt_pic "$here/rbt_posix.c" rbt_posix
compile_rbt_pic "$here/rbt_posix_pal_adapter.c" rbt_posix_pal_adapter
compile_rbt_pic "$here/rbt_posix_net.c" rbt_posix_net
compile_rbt_pic "$here/rbt_dl.c" rbt_dl
compile_rbt_pic "$here/rbt_dl_pal.c" rbt_dl_pal
compile_rbt_pic "$here/rbt_musl_dl.c" rbt_musl_dl
compile_rbt_pic "$here/rbt_posix_sig.c" rbt_posix_sig
compile_rbt_pic "$here/rbt_posix_global.c" rbt_posix_global
compile_rbt_pic "$here/rbt_musl_bridge.c" rbt_musl_bridge

cp "$build_pic/lib/libc.a" "$tmp/libc_pic.a"
# Remove musl's static dl* stubs and __tls_get_addr (both .o and .lo names) so rbt_musl_dl.o owns them cleanly.
ar d "$tmp/libc_pic.a" \
    dlopen.o dlsym.o __dlsym.o dlclose.o dlerror.o dladdr.o dlinfo.o dl_iterate_phdr.o __tls_get_addr.o \
    dlopen.lo dlsym.lo __dlsym.lo dlclose.lo dlerror.lo dladdr.lo dlinfo.lo dl_iterate_phdr.lo __tls_get_addr.lo \
    2>/dev/null || true

so_out="$OUT_DIR/lib/libc.musl-x86_64.so.1"
echo "==> Linking $so_out"
gcc -shared -nostdlib \
    -Wl,-soname,libc.musl-x86_64.so.1 \
    -Wl,-Bsymbolic \
    -Wl,-z,now \
    -Wl,-z,noexecstack \
    -Wl,-z,max-page-size=4096 \
    -Wl,-z,common-page-size=4096 \
    -Wl,--hash-style=both \
    -Wl,--build-id=none \
    -Wl,--no-undefined \
    -o "$so_out" \
    "$rbt_obj_pic/rbt_pal.o" \
    "$rbt_obj_pic/rbt_posix.o" \
    "$rbt_obj_pic/rbt_posix_pal_adapter.o" \
    "$rbt_obj_pic/rbt_posix_net.o" \
    "$rbt_obj_pic/rbt_dl.o" \
    "$rbt_obj_pic/rbt_dl_pal.o" \
    "$rbt_obj_pic/rbt_musl_dl.o" \
    "$rbt_obj_pic/rbt_posix_sig.o" \
    "$rbt_obj_pic/rbt_posix_global.o" \
    "$rbt_obj_pic/rbt_musl_bridge.o" \
    -Wl,--whole-archive "$tmp/libc_pic.a" -Wl,--no-whole-archive \
    -lgcc

ln -sfn libc.musl-x86_64.so.1 "$OUT_DIR/lib/libc.so"
ln -sfn libc.musl-x86_64.so.1 "$OUT_DIR/lib/ld-musl-x86_64.so.1"

echo "==> Auditing $so_out"
readelf -hW "$so_out" | grep -E 'Class:|Type:|Machine:'
readelf -lW "$so_out" | grep -E 'Type|LOAD'

if readelf -lW "$so_out" | grep 'LOAD' | grep -q 'RWE'; then
    echo "FAIL: libc.musl-x86_64.so.1 contains an RWE PT_LOAD segment!" >&2
    exit 1
fi
echo "PASS: libc.musl-x86_64.so.1 is strict W^X (zero RWE PT_LOAD segments)"

if readelf -dW "$so_out" | grep -qE 'TEXTREL'; then
    echo "FAIL: libc.musl-x86_64.so.1 contains DT_TEXTREL!" >&2
    exit 1
fi
echo "PASS: libc.musl-x86_64.so.1 has zero DT_TEXTREL"

so_soname=$(readelf -dW "$so_out" | sed -n 's/.*(SONAME).*Library soname: \[\(.*\)\].*/\1/p')
if [ "$so_soname" != "libc.musl-x86_64.so.1" ]; then
    echo "FAIL: unexpected SONAME '$so_soname' (expected libc.musl-x86_64.so.1)" >&2
    exit 1
fi
echo "PASS: SONAME is $so_soname"

# Audit raw syscall instructions outside rbt_pal_*.
so_bad_sc=$(objdump -d "$so_out" | python3 -c '
import re, sys
cur = ""
bad = []
for line in sys.stdin:
    m = re.match(r"^[0-9a-f]+ <([^>]+)>:", line)
    if m:
        cur = m.group(1)
        continue
    if re.search(r"\tsyscall(\s|$)", line):
        if not cur.startswith("rbt_pal_"):
            bad.append(f"{cur}: {line.strip()}")
for b in bad:
    print(b, file=sys.stderr)
print(len(bad))
')
if [ "$so_bad_sc" -ne 0 ]; then
    echo "FAIL: libc.musl-x86_64.so.1 has $so_bad_sc raw syscall instructions outside rbt_pal_*" >&2
    exit 1
fi
so_pal_sc=$(objdump -d "$so_out" | grep -cE $'\tsyscall([[:space:]]|$)' || true)
echo "PASS: libc.musl-x86_64.so.1 has zero raw syscall instructions outside rbt_pal_* ($so_pal_sc in rbt_pal_*)"

# Verify key exports exist in .dynsym (defined, non-UND).
python3 - "$so_out" <<'PY'
import subprocess, sys
so_path = sys.argv[1]
out = subprocess.check_output(["readelf", "--dyn-syms", "-W", so_path], text=True)
defined = set()
for line in out.splitlines():
    parts = line.split()
    if len(parts) >= 8 and parts[0].endswith(":") and parts[6] != "UND":
        defined.add(parts[7])
required = [
    "printf",
    "malloc",
    "pthread_create",
    "dlopen",
    "rbt_musl_syscall",
    "rbt_pal_exit",
    "rbt_pal_surface_map",
    "__tls_get_addr",
]
missing = [sym for sym in required if sym not in defined]
if missing:
    print("FAIL: missing .dynsym exports:", missing, file=sys.stderr)
    sys.exit(1)
print(f"PASS: .dynsym contains all required exports ({len(defined)} defined dynamic symbols)")
PY

# Verify PT_LOAD spans fit inside rbt_dl's 16 MiB slot (15 MiB RO+RX, 1 MiB RW).
python3 - "$so_out" <<'PY'
import subprocess, sys
so_path = sys.argv[1]
out = subprocess.check_output(["readelf", "-lW", so_path], text=True)
segs = []
for line in out.splitlines():
    parts = line.split()
    if not parts or parts[0] != "LOAD":
        continue
    vaddr = int(parts[2], 16)
    memsz = int(parts[5], 16)
    # readelf -lW can print flags as "R", "R E", "RW", "RWE" before align
    align_idx = len(parts) - 1
    flags = "".join(parts[6:align_idx])
    if memsz == 0:
        continue
    is_rw = "W" in flags
    if is_rw and "E" in flags:
        print("FAIL: RWE segment", line, file=sys.stderr)
        sys.exit(1)
    vstart = vaddr & ~0xfff
    vend = (vaddr + memsz + 0xfff) & ~0xfff
    segs.append((vstart, vend, is_rw, flags))
ro_rx = [s for s in segs if not s[2]]
rw = [s for s in segs if s[2]]
ro_rx_min = min(s[0] for s in ro_rx)
ro_rx_max = max(s[1] for s in ro_rx)
rw_min = min(s[0] for s in rw)
rw_max = max(s[1] for s in rw)
ro_rx_span = rw_min - ro_rx_min
rw_span = rw_max - rw_min
RX_LIMIT = 0x00F00000  # 15 MiB
RW_LIMIT = 0x00100000  # 1 MiB
print(f"INFO: PT_LOAD count={len(segs)} RO+RX span={ro_rx_span:#x} (limit {RX_LIMIT:#x}), RW span={rw_span:#x} (limit {RW_LIMIT:#x})")
if ro_rx_max > rw_min:
    print("FAIL: RO+RX overlaps RW", file=sys.stderr)
    sys.exit(1)
if ro_rx_span > RX_LIMIT:
    print(f"FAIL: RO+RX span {ro_rx_span:#x} exceeds 15 MiB slot limit!", file=sys.stderr)
    sys.exit(1)
if rw_span > RW_LIMIT:
    print(f"FAIL: RW span {rw_span:#x} exceeds 1 MiB slot limit!", file=sys.stderr)
    sys.exit(1)
print("PASS: libc.musl-x86_64.so.1 fits inside rbt_dl 16 MiB slot (15 MiB RO+RX, 1 MiB RW)")
PY

echo "==> Building dynamic smoke module smoke_dyn_app.so (DT_NEEDED libc.musl-x86_64.so.1)"
cat > "$tmp/smoke_dyn_app.c" <<'EOF'
#include <dlfcn.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

extern int rbt_pal_surface_map(unsigned long long surface_cap, void *out_info);

/* Exported GOT/data pointers resolved strictly from libc.musl-x86_64.so.1 .dynsym. */
void *const smoke_dyn_printf_ref = (void *)(uintptr_t)printf;
void *const smoke_dyn_malloc_ref = (void *)(uintptr_t)malloc;
void *const smoke_dyn_dlopen_ref = (void *)(uintptr_t)dlopen;
void *const smoke_dyn_surface_map_ref = (void *)(uintptr_t)rbt_pal_surface_map;

int smoke_dyn_entry(char *out, size_t cap) {
    if (out == NULL || cap == 0U) {
        return -1;
    }
    char *buf = (char *)malloc(64U);
    if (buf == NULL) {
        return -2;
    }
    int n = snprintf(buf, 64U, "dyn-libc-ok:%zu", strlen("rbt-os"));
    if (n > 0) {
        size_t copy = ((size_t)n < cap - 1U) ? (size_t)n : (cap - 1U);
        memcpy(out, buf, copy);
        out[copy] = '\0';
    }
    free(buf);
    return n;
}
EOF

dyn_app_out="$OUT_DIR/smoke_dyn_app.so"
gcc "${rbt_pic_cflags[@]}" -c "$tmp/smoke_dyn_app.c" -o "$tmp/smoke_dyn_app.o"
gcc -shared -nostdlib \
    -L"$OUT_DIR/lib" \
    -Wl,-soname,smoke_dyn_app.so \
    -Wl,-z,now \
    -Wl,-z,noexecstack \
    -Wl,-z,max-page-size=4096 \
    -Wl,-z,common-page-size=4096 \
    -Wl,--hash-style=both \
    -Wl,--build-id=none \
    -Wl,--no-undefined \
    -o "$dyn_app_out" \
    "$tmp/smoke_dyn_app.o" \
    -lc

if readelf -lW "$dyn_app_out" | grep 'LOAD' | grep -q 'RWE'; then
    echo "FAIL: smoke_dyn_app.so contains an RWE PT_LOAD segment!" >&2
    exit 1
fi
if readelf -dW "$dyn_app_out" | grep -qE 'TEXTREL'; then
    echo "FAIL: smoke_dyn_app.so contains DT_TEXTREL!" >&2
    exit 1
fi
if ! readelf -dW "$dyn_app_out" | grep -q 'Shared library: \[libc.musl-x86_64.so.1\]'; then
    echo "FAIL: smoke_dyn_app.so missing DT_NEEDED libc.musl-x86_64.so.1!" >&2
    exit 1
fi
dyn_sc=$(objdump -d "$dyn_app_out" | grep -cE $'\tsyscall([[:space:]]|$)' || true)
if [ "$dyn_sc" -ne 0 ]; then
    echo "FAIL: smoke_dyn_app.so contains $dyn_sc raw syscall instructions!" >&2
    exit 1
fi
echo "PASS: smoke_dyn_app.so is strict W^X, zero DT_TEXTREL, DT_NEEDED libc.musl-x86_64.so.1, zero raw syscalls"

if [ -n "${RBT_POSIX_ENV_DIR+set}" ]; then
    env_done=1 # packaged above, isolated from this musl sysroot
elif [ -x "$here/../gpu-c/build.sh" ]; then
    echo "==> Building & staging C-env GPU shared libraries (libEGL.so.1, libGLESv2.so.2, libvulkan.so.1)"
    gpu_tmp="$tmp/gpu-c"
    sh "$here/../gpu-c/build.sh" "$gpu_tmp"
    cp -r "$gpu_tmp/include/." "$OUT_DIR/include/"
    cp -a "$gpu_tmp/lib/libEGL.so"* "$gpu_tmp/lib/libGLESv2.so"* "$gpu_tmp/lib/libvulkan.so"* "$OUT_DIR/lib/"
fi

echo "==> Done! musl sysroot staged at $OUT_DIR"
ls -lh "$OUT_DIR/lib/libc.a" "$OUT_DIR/lib/librbt_musl.a" "$OUT_DIR/lib/crt0.o" \
    "$OUT_DIR/lib/libc.musl-x86_64.so.1" "$OUT_DIR/lib/libc.so" "$OUT_DIR/lib/ld-musl-x86_64.so.1" \
    "$OUT_DIR/smoke_dyn_app.so" "$OUT_DIR/smoke_musl.elf"
