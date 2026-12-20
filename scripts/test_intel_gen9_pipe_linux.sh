#!/usr/bin/env bash
# Linux v6.12 https://github.com/torvalds/linux/tree/v6.12/drivers/gpu/drm/i915
# Pass i915/display and optionally the path to its sibling i915_reg.h.
# Executes i915 clock decode, M/N and transcoder timings with an MMIO sink.
set -euo pipefail
src=$(realpath "${1:?pass Linux v6.12 i915/display}")
regs=$(realpath "${2:-$src/../i915_reg.h}")
root=$(cd "$(dirname "$0")/.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
cd "$src"
sha256sum -c --quiet <<EOF
87395a4ab0424c66f599e05e5c7bcaef6ba1c7e0803208bb2648866701193c78  $regs
5d243ea4edaed8082e227ef0616ee3a1c1589712020d77daaebaaaa48cf2ec10  intel_display.c
80efd229c1d29cfbdd62e2b039e3181c6021d040922b19bc9b041010df18b749  intel_dpll_mgr.c
EOF
{
cat <<'EOF'
#include <assert.h>
#include <stdint.h>
#include <stdio.h>
typedef uint32_t u32;
#define REG_GENMASK(h,l) ((UINT32_MAX >> (31-(h))) & (UINT32_MAX << (l)))
#define REG_FIELD_PREP(m,v) (((u32)(v) << __builtin_ctz(m)) & (m))
#define _MMIO_TRANS2(d,t,reg) ((reg) + (t) * 0x1000)
#define drm_WARN(d, test, ...) assert(!(test))
struct drm_i915_private { int drm; } dev;
struct intel_shared_dpll;
struct skl_dpll_hw_state { u32 ctrl1; };
struct intel_dpll_hw_state { struct skl_dpll_hw_state skl; };
#define mul_u32_u32(a,b) ((uint64_t)(a) * (b))
#define div_u64(a,b) ((a) / (b))
#define min_t(t,a,b) ((a) < (b) ? (a) : (b))
#define roundup_pow_of_two(n) (1u << (32 - __builtin_clz((n) - 1)))
EOF
sed -n '/^#define _TRANS_HTOTAL_A\b/,/^#define TRANS_MULT(/p; /^#define  DATA_LINK_\(M_N_MASK\|N_MAX\)/p; /^#define  DPLL_CTRL1_LINK_RATE/p' "$regs"
sed -n '/^static int skl_ddi_lcpll_get_freq(/,/^}/p' intel_dpll_mgr.c
echo 'static void'
sed -n '/^intel_reduce_m_n_ratio(/,/^}/p; /^static void compute_m_n(/,/^}/p' intel_display.c
cat <<'EOF'
enum pipe { PIPE_A, PIPE_B, PIPE_C };
enum transcoder { TRANSCODER_A, TRANSCODER_EDP = 15 };
struct intel_crtc { enum pipe pipe; } fixture;
struct drm_display_mode {
    u32 crtc_hdisplay, crtc_hblank_start, crtc_hblank_end, crtc_htotal, crtc_hsync_start, crtc_hsync_end;
    u32 crtc_vdisplay, crtc_vblank_start, crtc_vblank_end, crtc_vtotal, crtc_vsync_start, crtc_vsync_end;
    u32 flags;
};
struct intel_crtc_state {
    enum transcoder cpu_transcoder;
    struct { struct drm_display_mode adjusted_mode; } hw;
};
#define to_intel_crtc(x) (&fixture)
#define to_i915(x) (&dev)
#define DISPLAY_VER(d) 9
#define IS_HASWELL(d) 0
#define TRANS_SET_CONTEXT_LATENCY(d,t) 0
#define DRM_MODE_FLAG_INTERLACE 1
#define intel_crtc_has_type(d,type) 0
static void intel_de_write(void *d, u32 reg, u32 value) { printf(" %x:%x", reg, value); }
EOF
sed -n '/^static void intel_set_transcoder_timings(.*)$/,/^}/p' intel_display.c
cat <<'EOF'
int main(void) {
    const int clocks[] = {25175, 65000, 74250, 138500, 148500, 162000};
    for (int i = 0; i < 6; ++i) {
        struct intel_dpll_hw_state s = { .skl.ctrl1 = i << 1 | 1 };
        int rate = skl_ddi_lcpll_get_freq(&dev, NULL, &s);
        for (int l = 1; l <= 4; l *= 2) for (int p = 0; p < 6; ++p) {
            u32 m, n, lm, ln;
            int clock = clocks[p];
            if (clock * 3 > rate * l) continue;
            compute_m_n(&m, &n, clock * 3, rate * l, 0x8000000);
            compute_m_n(&lm, &ln, clock, rate, 0x80000);
            printf("mn %u %u %u %u %u %u %u %u\n", s.skl.ctrl1, rate, clock, l, m, n, lm, ln);
        }
    }
    struct intel_crtc_state s = { .hw.adjusted_mode = {
        1920,1920,2200,2200,2008,2052,1080,1080,1125,1125,1084,1089,0 } };
    for (int port = 0; port < 4; ++port) {
        s.cpu_transcoder = port ? TRANSCODER_A : TRANSCODER_EDP;
        printf("timing %d", port);
        intel_set_transcoder_timings(&s);
        putchar('\n');
    }
}
EOF
} > "$work/oracle.c"
cd "$work"
cc -std=c11 -Werror oracle.c -o oracle
./oracle > traces
dotnet fsi --exec "$root/scripts/test_intel_gen9_pipe.fsx" "$work/traces"
