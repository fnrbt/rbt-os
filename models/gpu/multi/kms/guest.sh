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
    # A downstream unplug must drop just one connector, not the whole MST
    # topology. On replug, modeset the returned connector even if a sibling
    # already offers the replacement monitor's mode.
    mst_fail() { echo "[km] STEP-FAIL $*"; exit 1; }
    conns() { sed -n 's/^\[km\] conn \(DP-[0-9]*\) status=connected.*/\1/p'; }
    has_conn() { printf '%s\n' "$1" | grep -Fxq "$2"; }
    snapshot=$(kms_matrix list) || mst_fail "could not list MST connectors"
    ALL=$(printf '%s\n' "$snapshot" | conns); N=$(printf '%s\n' "$ALL" | grep -c .)
    echo "[km] mst connectors: $(echo $ALL)"
    [ "$N" -ge 2 ] || mst_fail "only $N connected DP connector(s) behind the dock"
    for c in $ALL; do kms_matrix set "$c" 0 || mst_fail "initial modeset failed on $c"; done

    step "dock port 2 unplug"; ctl mst-unplug 2
    i=0
    while [ "$i" -lt 30 ]; do
        snapshot=$(kms_matrix list) || mst_fail "could not list MST connectors after unplug"
        REMAIN=$(printf '%s\n' "$snapshot" | conns)
        count=$(printf '%s\n' "$REMAIN" | grep -c .)
        [ "$count" -lt "$N" ] && break
        sleep 0.5; i=$((i + 1))
    done
    [ "$count" -eq "$((N - 1))" ] || mst_fail "$count connectors after the port 2 unplug, want $((N - 1))"
    for c in $REMAIN; do
        has_conn "$ALL" "$c" || mst_fail "unexpected connector $c after unplug"
        kms_matrix set "$c" 0 || mst_fail "sibling modeset failed on $c after unplug"
    done

    want=${SWAP#*:}; resolution=${want%-audio}; resolution=${resolution%@*}
    step "dock port 2 plug $want"; ctl mst-plug 2 "$want"
    i=0; NEW=; preferred=
    while [ "$i" -lt 30 ]; do
        snapshot=$(kms_matrix list) || mst_fail "could not list MST connectors after replug"
        AFTER=$(printf '%s\n' "$snapshot" | conns)
        count=$(printf '%s\n' "$AFTER" | grep -c .)
        if [ "$count" -eq "$N" ]; then
            for c in $REMAIN; do
                has_conn "$AFTER" "$c" || mst_fail "sibling $c disappeared on replug"
            done
            for c in $AFTER; do
                has_conn "$REMAIN" "$c" || NEW=$c
            done
            preferred=$(printf '%s\n' "$snapshot" | awk -v c="$NEW" '$1 == "[km]" && $2 == "conn" && $3 == c { split($6, mode, "@"); print mode[1] }')
            [ "$preferred" = "$resolution" ] && break
        fi
        sleep 0.5; i=$((i + 1))
    done
    [ "$count" -eq "$N" ] || mst_fail "$count connectors after the port 2 replug, want $N"
    [ "$preferred" = "$resolution" ] || mst_fail "$NEW has preferred mode ${preferred:-none} after replug, want $resolution"
    kms_matrix set "$NEW" 0 || mst_fail "replacement modeset failed on $NEW"
    ctl "# mst hotplug complete"
    ;;
esac
# Finally the canonical probe (as the gpu hook): set the first connected
# connector, flip, hold the picture for the strict verdict's scanout sample.
/bin/drm_kms_probe /dev/dri/card0 -1 &
n=0
while [ ! -e /kms_ready ] && [ "$n" -lt 120 ]; do sleep 1; n=$((n + 1)); done
if [ -e /kms_ready ]; then echo "[probe] kms ready: $(cat /kms_ready) after ${n}s"
else echo "[probe] kms not ready after ${n}s"; exit 1; fi
