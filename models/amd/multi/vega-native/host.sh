# shellcheck shell=bash
# Cross-engine Raven/Picasso acceptance, through Linux amdgpu and native RBT.
source "$ROOT/models/amd/multi/vega/host.sh"

dev_prepare() (
    source "$ROOT/models/amd/multi/vega/host.sh"
    dev_prepare || return
    if [[ "$MODE" = linux ]]; then
        TMPDIR="$DEV_DIR" gcc -O2 -Wall -Wextra -Werror -static \
            -o "$DEV_DIR/vega-cross-engine" "$DEV_HOOK_DIR/cross_engine.c"
        return
    fi
    local ip fw
    for ip in sdma pfp ce me; do
        fw="$FW_DIR/amdgpu/${AMD_CHIP}_$ip.bin"
        if [[ -r "$fw" ]]; then
            cp -L "$fw" "$DEV_DIR/$ip.bin" || return
        elif [[ -r "$fw.zst" ]]; then
            zstd -dq -c <"$fw.zst" >"$DEV_DIR/$ip.bin" || return
        else
            echo "missing firmware: $fw (or .zst)"; return 77
        fi
    done
)

dev_files() {
    printf '%s\n' "$DEV_DIR/vega-cross-engine bin/vega-cross-engine" \
        "$ROOT/models/amd/multi/vega/guest.sh bin/vega-bind-check"
}

dev_linux_check() {
    # The shared bind verdict expects the vega hook name in the harness end
    # marker. Translate the tag in its input copy, preserving the exit code.
    local bind_log="$DEV_DIR/vega-bind.log"
    sed 's/^@@multi end vega-native rc=/@@multi end vega rc=/' "$DEV_GUEST_LOG" >"$bind_log" || return 1
    (
        source "$ROOT/models/amd/multi/vega/host.sh"
        DEV_GUEST_LOG="$bind_log" dev_linux_check
    ) || {
        grep -a '^VEGA-LINUX ' "$DEV_GUEST_LOG"
        echo "$AMD_CHIP: Linux guest or amdgpu bind verdict failed"; return 1
    }
    if ! diff -u <(printf '%s\n' \
        'VEGA-LINUX PASS SDMA->GFX9 round=1 blocked copy=1024 sdma_fence=0x51daf00d gfx_fence=0x6f580001' \
        'VEGA-LINUX PASS SDMA->GFX9 round=2 blocked copy=1024 sdma_fence=0x51daf00e gfx_fence=0x6f580002' \
        'VEGA-LINUX PASS GFX9->SDMA blocked fill+blit 1024x768 pitch=4352 visible-fnv32=0x38a750f0' \
        'VEGA-LINUX PASS SDMA subwindow=17x4x2 pitch=48->64 GFX9 L2 copy=8192 padding intact' \
        'VEGA-LINUX PASS GFX9 atomic return32/64 CAS miss, SDMA4 ADD64, two-way CAS64 blocked and resumed' \
        'VEGA-LINUX PASS GFX9 conditional IB loop=69 chained, WAIT_REG_MEM64 blocked and resumed by SDMA4' \
        'VEGA-LINUX PASS SDMA broadcast=4128 guards intact, GFX9 Boolean64/32 polarity, MEC COND_EXEC take/skip/take') \
        <(grep -a '^VEGA-LINUX ' "$DEV_GUEST_LOG"); then
        echo "$AMD_CHIP: missing ordered Linux SDMA->GFX9 submissions"; return 1
    fi
    echo "$AMD_CHIP: Linux SDMA->GFX9->MEC fences, pitch, broadcast, L2, atomics, chained IB, wait64 and predication verified"
}

dev_os_qemu_args() {
    AMD_SCANOUT=1 dev_qemu_args || return
    local ip
    printf '%s\n' -fw_cfg name=opt/fsc/vega-native,string=1 -fw_cfg name=opt/fsc/vega-display,string=1
    for ip in sdma pfp ce me; do
        printf '%s\n' -fw_cfg "name=opt/fsc/vega-$ip,file=$DEV_DIR/$ip.bin"
    done
}

# Wait for both the early queue/flip diagnostic and normal GPU process adoption.
dev_os_done() { echo '^\[GPU-AMD\]'; }

dev_os_check() {
    local ids did prefix
    ids=$(_amd_ids) || return 1
    read -r _ did _ <<<"$ids"
    prefix="[VEGA-NATIVE] PASS 1002:${did#0x}"
    rm -f "$DEV_DIR/model.so" "$DEV_DIR"/{sdma,pfp,ce,me}.bin
    if ! diff -u <(printf '%s\n' \
        "$prefix SDMA->GFX9 direct blocked copy=1024 sdma_fence=0x51daf00d sdma_rptr=64 gfx_fence=0x6f580001 gfx_rptr_dw=256" \
        "$prefix SDMA->GFX9 indirect blocked copy=1024 sdma_fence=0x51daf00e sdma_rptr=128 gfx_fence=0x6f580002 gfx_rptr_dw=512" \
        "$prefix GFX9->SDMA blocked fill+blit 1024x768 pitch=4352 visible-fnv32=0x38a750f0 DCN1 flip restored" \
        "$prefix SDMA->GFX9 queues stopped") \
        <(grep -aE '^\[VEGA-NATIVE\] (PASS|FAIL) ' "$SERIAL_LOG"); then
        grep -a '^\[VEGA-NATIVE\]' "$SERIAL_LOG"
        echo "$AMD_CHIP: missing ordered native SDMA->GFX9 submissions or clean shutdown"; return 1
    fi
    if ! grep -aFxq '[GPU-AMD] DCN1 HUBP=0 mode=1024x768 pitch=4352 BAR0+0x0000000000100000' "$SERIAL_LOG" ||
       ! awk '/DCN1 HUBP0 latched offset=0x800000 visible-fnv32=0x38a750f0$/ { image = 1 }
              /DCN1 HUBP0 latched offset=0x100000 / && image { restored = 1 }
              END { exit !restored }' "$DEV_DIR/model.log"; then
        echo "$AMD_CHIP: missing DCN1 fetched pixels, restoration or GPU process handoff"; return 1
    fi
    if grep -Fq " FAIL $AMD_CHIP " "$DEV_DIR/model.log" ||
       ! grep -Eq " PASS $AMD_CHIP 1002:${did#0x} .*HWLINT 0 .*CP [1-9][0-9]* packets 0 EOPs; SDMA [1-9][0-9]* packets 0 traps$" "$DEV_DIR/model.log"; then
        tail -n 20 "$DEV_DIR/model.log"
        echo "$AMD_CHIP: missing clean model completion with CP and SDMA packets executed"; return 1
    fi
    echo "$AMD_CHIP: two-way SDMA/GFX9 fences and writeback, DCN1 scanout, recovery and adoption, HWLINT 0"
}
