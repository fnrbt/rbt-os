#!/usr/bin/env bash
# bash scripts/test_intel_gen9_panel_linux.sh /path/to/linux/drivers/gpu/drm/i915/display
# Linux v6.12: intel_{backlight,pps}.c and intel_{backlight,pps}_regs.h from
# https://github.com/torvalds/linux/tree/v6.12/drivers/gpu/drm/i915/display
# Run the actual i915 routines on a host MMIO trace sink. No GPU required.
set -euo pipefail
src=$(realpath "${1:?pass Linux v6.12 i915 display directory}")
root=$(cd "$(dirname "$0")/.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
cd "$src"
sha256sum -c --quiet <<'EOF'
f0ea40a438782bec4d09aac570bcd191592f755dbe69a4ab06a475d009bb2b78  intel_pps.c
15c972d101e72009be74bbe3588622adda384e6fbb3a03b1db5dc376b00191b2  intel_backlight.c
7f53df4462fca48fac7d1176885e3b578d4b638f14351f3de7386be68d9dc38e  intel_pps_regs.h
fe411d1e4987cd0cb17c45b5ddd005efab1ee5c44ca0de23a70bc03dff7c98b7  intel_backlight_regs.h
EOF
{
cat <<'EOF'
#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
typedef uint32_t u32, i915_reg_t, intel_wakeref_t;
#define REG_BIT(n) (1u << (n))
#define REG_GENMASK(h,l) ((UINT32_MAX >> (31-(h))) & (UINT32_MAX << (l)))
#define REG_FIELD_PREP(mask, value) (((u32)(value) << __builtin_ctz(mask)) & (mask))
#define _MMIO(offset) (offset)
EOF
sed '/^#include/d' intel_pps_regs.h intel_backlight_regs.h
cat <<'EOF'
struct intel_display { struct { bool mutex; u32 mmio_base; } pps; } display;
static struct intel_display *const current_display = &display;
struct intel_dp { struct { unsigned last_power_on, last_backlight_off, backlight_on_delay, backlight_off_delay; } pps; } dp;
struct intel_connector { struct intel_dp *port; } connector = { &dp };
struct drm_i915_private { u32 pwm; } dev;
struct drm_connector_state { struct intel_connector *connector; } state = { &connector };
#define to_intel_display(port) current_display
#define __to_intel_display(port) current_display
#define intel_attached_dp(c) ((c)->port)
#define to_intel_connector(c) (c)
#define to_i915(d) (&dev)
#define intel_dp_is_edp(port) ((port) == &dp)
#define _pp_ctrl_reg(port) PP_CONTROL(&display, 0)
#define HAS_DDI(d) true
#define drm_WARN_ON(d, expr) (expr)
#define drm_dbg_kms(d, ...) assert(!display->pps.mutex)
#define lockdep_assert_held(m) assert(*(m))
#define with_intel_pps_lock(port, ref) for (ref = display->pps.mutex = true; ref; ref = display->pps.mutex = false)
#define jiffies 0
static u32 control;
static u32 intel_de_read(void *d, u32 reg) {
    if (reg == BLC_PWM_PCH_CTL2) return dev.pwm;
    assert(reg == PP_CONTROL(&display, 0) && display.pps.mutex);
    return control;
}
static void intel_de_write(void *d, u32 reg, u32 val) {
    printf(" %08x:%08x", reg, val);
    if (reg == BLC_PWM_PCH_CTL2) dev.pwm = val;
    else { assert(reg == PP_CONTROL(&display, 0) && display.pps.mutex); control = val; }
}
static void intel_de_posting_read(void *d, u32 reg) {
    assert(intel_de_read(d, reg) == control);
    printf(" post");
}
static void wait_remaining_ms_from_jiffies(unsigned start, unsigned ms) {
    assert(!display.pps.mutex && start == jiffies);
    printf(" wait:%u", ms * 1000);
}
EOF
sed -n -E '/^(static +)?(void|u32) +(wait_backlight_on|edp_wait_backlight_off|ilk_get_pp_control|intel_pps_backlight_(on|off|power))\(/,/^}/p' intel_pps.c
sed -n '/^static void lpt_set_backlight(/,/^}/p' intel_backlight.c
cat <<'EOF'
int main(void) {
    display.pps.mmio_base = PCH_PPS_BASE;
    for (unsigned flags = 0; flags < 4; flags++)
    for (unsigned i = 0; i < 4; i++)
    for (unsigned pct = 1; pct <= 100; pct++) {
        const unsigned ticks[] = { 0, 1, 515, 8191 };
        unsigned on = ticks[i], off = ticks[3-i];
        unsigned period = flags & 1 ? 50000 : 1000;
        control = PANEL_POWER_ON | EDP_BLC_ENABLE |
                  (flags & 1 ? PANEL_POWER_RESET : 0) | (flags & 2 ? EDP_FORCE_VDD : 0);
        dev.pwm = period << 16 | period / 2;
        dp.pps.backlight_on_delay = on ? (on + 9) / 10 : 50;
        dp.pps.backlight_off_delay = off ? (off + 9) / 10 : 50;
        printf("%x %x %x %x %x", control, dev.pwm, on, off, pct);
        intel_pps_backlight_power(&connector, false);
        intel_pps_backlight_power(&connector, false);
        if (pct != 50) lpt_set_backlight(&state, pct * period / 100);
        intel_pps_backlight_power(&connector, true);
        intel_pps_backlight_power(&connector, true);
        putchar('\n');
    }
}
EOF
} > "$work/oracle.c"
cd "$work"
cc -std=c11 -Werror oracle.c -o oracle
./oracle > traces
dotnet fsi --exec "$root/scripts/test_intel_gen9_panel.fsx" "$work/traces"
