#!/bin/sh
# Build strict-W^X freestanding -fPIC shared libraries for the rbt-os C GPU env:
#   out/lib/libGLESv2.so.2
#   out/lib/libEGL.so.1
#   out/lib/libvulkan.so.1
# Also builds standalone strict-W^X ring-3 demo ELFs (gles_3d_demo.elf, vk_3d_demo.elf)
# linked with rbt_crt0.o + rbt_pal.o + the exact same C library sources so they boot
# directly via opt/fsc/pal-guest on rbt-os QEMU/VirGL!
set -eu

HERE=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
REPO=$(CDPATH= cd -- "$HERE/../.." && pwd)
OUT=${1:-"$HERE/out"}
LIB_OUT="$OUT/lib"
INC_OUT="$OUT/include"
OBJ_PIC="$OUT/obj-pic"
OBJ_STATIC="$OUT/obj-static"
BIN_OUT="$OUT/bin"
mkdir -p "$LIB_OUT" "$INC_OUT" "$OBJ_PIC" "$OBJ_STATIC" "$BIN_OUT"

CC=${CC:-gcc}
LD=${LD:-ld}

BASE_CFLAGS="-std=c11 -O2 -Wall -Wextra -Werror -pedantic -ffreestanding -fno-builtin -mno-red-zone -fno-stack-protector -fno-asynchronous-unwind-tables -U__linux__ -U__unix__ -U_FORTIFY_SOURCE -D_FORTIFY_SOURCE=0 -I$HERE/include -I$HERE/src -I$REPO/user/dotnet-pal"
PIC_CFLAGS="$BASE_CFLAGS -fPIC -fno-plt"
STATIC_CFLAGS="$BASE_CFLAGS -fno-pic -fno-pie -mcmodel=large"

SHARED_LD="$OUT/rbt-gpu-shared.ld"
cat > "$SHARED_LD" <<'EOF'
PHDRS
{
    text PT_LOAD FLAGS(5); /* PF_R | PF_X */
    data PT_LOAD FLAGS(6); /* PF_R | PF_W */
    dynamic PT_DYNAMIC FLAGS(6);
}
SECTIONS
{
    . = 0x0 + SIZEOF_HEADERS;
    .hash          : { *(.hash) } :text
    .dynsym        : { *(.dynsym) } :text
    .dynstr        : { *(.dynstr) } :text
    .rela.dyn      : { *(.rela.dyn) *(.rela.data*) *(.rela.got*) *(.rela.rodata*) } :text
    .rela.plt      : { *(.rela.plt) } :text
    .plt           : { *(.plt) *(.plt.*) } :text
    .text          : { *(.text .text.*) } :text
    .rodata        : { *(.rodata .rodata.* .rodata.str*) } :text
    . = ALIGN(0x1000);
    .data.rel.ro   : { *(.data.rel.ro .data.rel.ro.*) } :data
    .dynamic       : { *(.dynamic) } :data :dynamic
    .got           : { *(.got) *(.got.plt) } :data
    .data          : { *(.data .data.*) } :data
    .bss           : { *(.bss .bss.*) *(COMMON) } :data
    /DISCARD/ : { *(.eh_frame*) *(.note*) *(.comment*) *(.gnu.hash*) }
}
EOF

echo "==> Compiling -fPIC objects for libGLESv2.so.2, libEGL.so.1, libvulkan.so.1"
$CC $PIC_CFLAGS -c "$HERE/src/glsl_tgsi.c"   -o "$OBJ_PIC/glsl_tgsi.o"
$CC $PIC_CFLAGS -c "$HERE/src/spirv_tgsi.c"  -o "$OBJ_PIC/spirv_tgsi.o"
$CC $PIC_CFLAGS -c "$HERE/src/rbt_gles2.c"   -o "$OBJ_PIC/rbt_gles2.o"
$CC $PIC_CFLAGS -c "$HERE/src/rbt_egl.c"     -o "$OBJ_PIC/rbt_egl.o"
$CC $PIC_CFLAGS -c "$HERE/src/rbt_vulkan.c"  -o "$OBJ_PIC/rbt_vulkan.o"

echo "==> Linking shared libraries"
$LD -shared -z max-page-size=0x1000 --hash-style=sysv -Bsymbolic -soname libGLESv2.so.2 -T "$SHARED_LD" \
    -o "$LIB_OUT/libGLESv2.so.2" "$OBJ_PIC/glsl_tgsi.o" "$OBJ_PIC/rbt_gles2.o"
$LD -shared -z max-page-size=0x1000 --hash-style=sysv -Bsymbolic -soname libEGL.so.1 -T "$SHARED_LD" \
    -o "$LIB_OUT/libEGL.so.1" "$OBJ_PIC/rbt_egl.o" -L"$LIB_OUT" -l:libGLESv2.so.2
$LD -shared -z max-page-size=0x1000 --hash-style=sysv -Bsymbolic -soname libvulkan.so.1 -T "$SHARED_LD" \
    -o "$LIB_OUT/libvulkan.so.1" "$OBJ_PIC/spirv_tgsi.o" "$OBJ_PIC/rbt_vulkan.o"

ln -sfn libGLESv2.so.2 "$LIB_OUT/libGLESv2.so"
ln -sfn libEGL.so.1    "$LIB_OUT/libEGL.so"
ln -sfn libvulkan.so.1 "$LIB_OUT/libvulkan.so"
cp -r "$HERE/include/." "$INC_OUT/"

check_so() {
    so="$1"
    name=$(basename "$so")
    if readelf -lW "$so" | grep -q 'RWE'; then
        echo "FAIL: $name contains RWE PT_LOAD segment!" >&2; exit 1
    fi
    if readelf -dW "$so" | grep -q 'TEXTREL'; then
        echo "FAIL: $name contains DT_TEXTREL!" >&2; exit 1
    fi
    sc_cnt=$(objdump -d "$so" | grep -cE '\bsyscall\b' || true)
    if [ "$sc_cnt" -ne 0 ]; then
        echo "FAIL: $name contains $sc_cnt raw syscall instructions!" >&2; exit 1
    fi
    echo "PASS: $name (strict W^X, zero RWE, zero DT_TEXTREL, zero raw syscall)"
}

check_so "$LIB_OUT/libGLESv2.so.2"
check_so "$LIB_OUT/libEGL.so.1"
check_so "$LIB_OUT/libvulkan.so.1"

echo "==> Building standalone ring-3 strict-W^X demo ELFs (gles_3d_demo.elf, vk_3d_demo.elf)"
$CC $STATIC_CFLAGS -c "$REPO/user/libc/rbt_crt0.c"      -o "$OBJ_STATIC/rbt_crt0.o"
$CC $STATIC_CFLAGS -c "$REPO/user/dotnet-pal/rbt_pal.c" -o "$OBJ_STATIC/rbt_pal.o"
$CC $STATIC_CFLAGS -c "$HERE/src/glsl_tgsi.c"           -o "$OBJ_STATIC/glsl_tgsi.o"
$CC $STATIC_CFLAGS -c "$HERE/src/spirv_tgsi.c"          -o "$OBJ_STATIC/spirv_tgsi.o"
$CC $STATIC_CFLAGS -c "$HERE/src/rbt_gles2.c"           -o "$OBJ_STATIC/rbt_gles2.o"
$CC $STATIC_CFLAGS -c "$HERE/src/rbt_egl.c"             -o "$OBJ_STATIC/rbt_egl.o"
$CC $STATIC_CFLAGS -c "$HERE/src/rbt_vulkan.c"          -o "$OBJ_STATIC/rbt_vulkan.o"
$CC $STATIC_CFLAGS -c "$HERE/demos/gles_3d_demo.c"      -o "$OBJ_STATIC/gles_3d_demo.o"
$CC $STATIC_CFLAGS -c "$HERE/demos/vk_3d_demo.c"        -o "$OBJ_STATIC/vk_3d_demo.o"

echo "==> Compiling unmodified upstream es2gears (Mesa) + vkcube (Khronos)"
UPSTREAM_CFLAGS="$STATIC_CFLAGS -I$HERE/demos/compat -I$HERE/demos/upstream"
$CC $UPSTREAM_CFLAGS -Wno-pedantic -Wno-unused-parameter -Wno-unused-function -Wno-sign-compare -Wno-old-style-declaration \
    -Dmain=es2gears_upstream_main -c "$HERE/demos/upstream/es2gears.c" -o "$OBJ_STATIC/es2gears_upstream.o"
$CC $UPSTREAM_CFLAGS -Wno-pedantic -Wno-unused-parameter -Wno-unused-function \
    -c "$HERE/demos/upstream/matrix.c" -o "$OBJ_STATIC/es2gears_matrix.o"
$CC $UPSTREAM_CFLAGS -c "$HERE/demos/rbt_es2gears_eglut.c" -o "$OBJ_STATIC/rbt_es2gears_eglut.o"
$CC $UPSTREAM_CFLAGS -Wno-pedantic -Wno-unused-function \
    -c "$HERE/demos/rbt_vkcube.c" -o "$OBJ_STATIC/rbt_vkcube.o"

# Tiny crt glue: naked _start aligns RSP to 16B per SysV ABI -> rbt_demo_entry -> rbt_pal_exit
cat > "$OUT/demo_glue.c" <<'EOF'
#include <stdint.h>
#include "rbt_pal.h"
extern int main(void);
static rbt_pal_tls_t g_main_tls;
void rbt_demo_entry(void) {
    (void)rbt_pal_init_tls(&g_main_tls);
    int rc = main();
    rbt_pal_exit((int64_t)rc);
}
__asm__(
    ".text\n"
    ".globl _start\n"
    "_start:\n"
    "  andq $-16, %rsp\n"
    "  xorq %rbp, %rbp\n"
    "  call rbt_demo_entry\n"
    "  ud2\n"
);
void *memcpy(void *d, const void *s, size_t n) {
    uint8_t *dp = (uint8_t *)d;
    const uint8_t *sp = (const uint8_t *)s;
    for (size_t i = 0; i < n; i++) dp[i] = sp[i];
    return d;
}
void *memset(void *d, int v, size_t n) {
    uint8_t *dp = (uint8_t *)d;
    for (size_t i = 0; i < n; i++) dp[i] = (uint8_t)v;
    return d;
}
EOF
$CC $STATIC_CFLAGS -c "$OUT/demo_glue.c" -o "$OBJ_STATIC/demo_glue.o"

$LD -static -z max-page-size=4096 -T "$REPO/tools/rbt-posix-sdk/rbt-posix.ld" \
    -o "$BIN_OUT/gles_3d_demo.elf" \
    "$OBJ_STATIC/demo_glue.o" "$OBJ_STATIC/rbt_pal.o" "$OBJ_STATIC/glsl_tgsi.o" \
    "$OBJ_STATIC/rbt_gles2.o" "$OBJ_STATIC/rbt_egl.o" "$OBJ_STATIC/gles_3d_demo.o"

$LD -static -z max-page-size=4096 -T "$REPO/tools/rbt-posix-sdk/rbt-posix.ld" \
    -o "$BIN_OUT/vk_3d_demo.elf" \
    "$OBJ_STATIC/demo_glue.o" "$OBJ_STATIC/rbt_pal.o" "$OBJ_STATIC/spirv_tgsi.o" \
    "$OBJ_STATIC/rbt_vulkan.o" "$OBJ_STATIC/vk_3d_demo.o"

$LD -static -z max-page-size=4096 --wrap=mat4_frustum_gl -T "$REPO/tools/rbt-posix-sdk/rbt-posix.ld" \
    -o "$BIN_OUT/es2gears.elf" \
    "$OBJ_STATIC/demo_glue.o" "$OBJ_STATIC/rbt_pal.o" "$OBJ_STATIC/glsl_tgsi.o" \
    "$OBJ_STATIC/rbt_gles2.o" "$OBJ_STATIC/rbt_egl.o" \
    "$OBJ_STATIC/es2gears_upstream.o" "$OBJ_STATIC/es2gears_matrix.o" "$OBJ_STATIC/rbt_es2gears_eglut.o"

$LD -static -z max-page-size=4096 -T "$REPO/tools/rbt-posix-sdk/rbt-posix.ld" \
    -o "$BIN_OUT/vkcube.elf" \
    "$OBJ_STATIC/demo_glue.o" "$OBJ_STATIC/rbt_pal.o" "$OBJ_STATIC/spirv_tgsi.o" \
    "$OBJ_STATIC/rbt_vulkan.o" "$OBJ_STATIC/rbt_vkcube.o"

check_elf() {
    elf="$1"
    name=$(basename "$elf")
    if readelf -lW "$elf" | grep -q 'RWE'; then
        echo "FAIL: $name contains RWE PT_LOAD segment!" >&2; exit 1
    fi
    if readelf -dW "$elf" 2>/dev/null | grep -q 'TEXTREL'; then
        echo "FAIL: $name contains DT_TEXTREL!" >&2; exit 1
    fi
    echo "PASS: $name (strict W^X, zero RWE, zero DT_TEXTREL)"
}

check_elf "$BIN_OUT/gles_3d_demo.elf"
check_elf "$BIN_OUT/vk_3d_demo.elf"
check_elf "$BIN_OUT/es2gears.elf"
check_elf "$BIN_OUT/vkcube.elf"
# Verify zero raw syscall outside rbt_pal.o
for obj in glsl_tgsi.o spirv_tgsi.o rbt_gles2.o rbt_egl.o rbt_vulkan.o es2gears_upstream.o es2gears_matrix.o rbt_es2gears_eglut.o rbt_vkcube.o; do
    sc=$(objdump -d "$OBJ_STATIC/$obj" | grep -cE '\bsyscall\b' || true)
    if [ "$sc" -ne 0 ]; then
        echo "FAIL: $obj contains $sc raw syscall instructions!" >&2; exit 1
    fi
done
echo "PASS: zero raw syscall instructions outside rbt_pal.o"
echo "==> Done: $OUT"
