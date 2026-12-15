#!/bin/sh
# kms (guest): modeset matrix / hotplug scenario with kms_matrix.
# "@@ctl CMD" lines on the console are relayed by the host into the model.
SC=$(sed -n 1p /etc/kms_scenario); SWAP=$(sed -n 2p /etc/kms_scenario)
n=0; while [ ! -e /dev/dri/card0 ] && [ $n -lt 30 ]; do sleep 1; n=$((n + 1)); done
[ -e /dev/dri/card0 ] || { echo "[km] STEP-FAIL no /dev/dri/card0"; exit 1; }
kms_matrix list
EXT=$(kms_matrix list | sed -n 's/^\[km\] conn \([A-Za-z-]*-[0-9]*\) status=connected.*/\1/p' | grep -v '^eDP' | head -n 1)
EDP=$(kms_matrix list | sed -n 's/^\[km\] conn \(eDP-[0-9]*\) status=connected.*/\1/p' | head -n 1)
[ -n "$EXT" ] || { echo "[km] STEP-FAIL no connected external connector"; exit 1; }
echo "[km] external=$EXT edp=$EDP scenario=$SC"
ctl() { echo "@@ctl $*"; }
step() { echo "[km] STEP $*"; }

case "$SC" in
matrix)
    kms_matrix set "$EXT" all
    [ -n "$EDP" ] && kms_matrix set "$EDP" 0
    ;;
set:*)
    kms_matrix set "$EXT" $(echo "${SC#set:}" | tr '+' ' ')
    ;;
hotplug)
    # A person at the machine: cable out / in, a different monitor, a DP
    # glitch.  Like a desktop, outputs are switched off once their monitor
    # is gone (i915 would otherwise talk SCDC to whatever is plugged next).
    ORIG=$(sed -n 3p /etc/kms_scenario)
    swap_to() {  # SPEC: unplug, off, plug SPEC, wait for the new mode list
        step "unplug"; ctl unplug
        kms_matrix wait "$EXT" disconnected 15
        kms_matrix off
        step "plug $1"; ctl plug "$1"
        kms_matrix wait "$EXT" connected 15
        want=${1#*:}
        i=0; while [ $i -lt 30 ]; do
            kms_matrix list | grep "^\[km\] conn $EXT status=connected modes=[0-9]*: ${want}@" >/dev/null && break
            sleep 0.5; i=$((i + 1))
        done
        kms_matrix list | grep "$EXT"
        [ $i -lt 30 ] || echo "[km] STEP-FAIL $EXT did not re-probe to $want"
        kms_matrix set "$EXT" 0
    }
    kms_matrix set "$EXT" 0
    swap_to "$ORIG"
    swap_to "$SWAP"
    case "$EXT" in DP-*)
        step "replug (fast, 100 ms)"; ctl replug
        sleep 3
        kms_matrix wait "$EXT" connected 15 && kms_matrix set "$EXT" 0
        step irq-hpd; ctl irq-hpd
        sleep 2
        step link-loss; ctl link-loss
        sleep 4
        kms_matrix set "$EXT" 0
        ;;
    esac
    swap_to "$ORIG"
    ;;
mst)
    # An MST dock (sink=mst:A+B+..., "[C+D]" = a hub behind a dock port):
    # every monitor on it is its own DP connector.  Light each, then pull
    # what is on downstream port MP (CSN): its connector(s) go, the others
    # keep their picture; plug SWAP's monitor (or, swap=back, whatever was
    # there, hub included) back in: the connectors come back.
    MP=$(sed -n 4p /etc/kms_scenario); MP=${MP:-2}
    conns() { kms_matrix list | sed -n 's/^\[km\] conn \(DP-[0-9]*\) status=connected.*/\1/p'; }
    ALL=$(conns); N=$(echo "$ALL" | grep -c .)
    echo "[km] mst connectors: $(echo $ALL)"
    [ "$N" -ge 2 ] || echo "[km] STEP-FAIL only $N connected DP connector(s) behind the dock"
    for c in $ALL; do kms_matrix set "$c" 0; done
    step "dock port $MP unplug"; ctl mst-unplug "$MP"
    i=0; while [ $i -lt 30 ] && [ "$(conns | grep -c .)" -ge "$N" ]; do sleep 0.5; i=$((i + 1)); done
    [ $i -lt 30 ] || echo "[km] STEP-FAIL connector count stayed $N after the port $MP unplug"
    echo "[km] mst connectors after unplug: $(echo $(conns))"
    for c in $(conns); do kms_matrix set "$c" 0; done
    if [ "$SWAP" = back ] || [ "${SWAP#*:}" = back ]; then
        step "dock port $MP plug back"; ctl mst-plug "$MP"
        i=0; while [ $i -lt 40 ] && [ "$(conns | grep -c .)" -lt "$N" ]; do sleep 0.5; i=$((i + 1)); done
        echo "[km] mst connectors after replug: $(echo $(conns))"
        for c in $(conns); do kms_matrix set "$c" 0; done
    else
        want=${SWAP#*:}
        step "dock port $MP plug $want"; ctl mst-plug "$MP" "$want"
        i=0; while [ $i -lt 30 ]; do
            NEW=$(kms_matrix list | sed -n "s/^\[km\] conn \(DP-[0-9]*\) status=connected modes=[0-9]*: ${want}@.*/\1/p" | head -n 1)
            [ -n "$NEW" ] && break
            sleep 0.5; i=$((i + 1))
        done
        if [ -n "$NEW" ]; then kms_matrix set "$NEW" 0; else echo "[km] STEP-FAIL no connector with ${want} after the port $MP plug"; fi
    fi
    [ "$(conns | grep -c .)" -eq "$N" ] || echo "[km] STEP-FAIL $(conns | grep -c .) connectors after replug, want $N"
    ;;
esac
# Finally the canonical probe (as the gpu hook): set the first connected
# connector, flip, hold the picture for the strict verdict's scanout sample.
/bin/drm_kms_probe /dev/dri/card0 -1 &
n=0
while [ ! -e /kms_ready ] && [ "$n" -lt 120 ]; do sleep 1; n=$((n + 1)); done
if [ -e /kms_ready ]; then echo "[probe] kms ready: $(cat /kms_ready) after ${n}s"
else echo "[probe] kms not ready after ${n}s"; exit 1; fi
