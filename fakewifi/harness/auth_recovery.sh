#!/bin/sh
# Sourced by the Linux oracle guests. Only the public fakewifi AP fixtures are used.
auth_recovery() (
    iface=$1; dhcp_script=$2
    log=/tmp/auth-recovery.log
    conf=/tmp/auth-recovery.conf
    wpa() { wpa_cli -i "$iface" "$@" 2>/dev/null; }
    ok() { [ "$(wpa "$@")" = OK ]; }
    fail() { echo "[auth] $*"; exit 1; }
    secure_status() { # expected BSSID and negotiated AKM
        status=$(wpa status)
        echo "$status" | grep -qx 'wpa_state=COMPLETED' &&
        echo "$status" | grep -Fqx "bssid=$1" &&
        echo "$status" | grep -Fqx "key_mgmt=$2" &&
        echo "$status" | grep -qx 'pairwise_cipher=CCMP'
    }
    wait_secure() {
        for i in $(seq 1 60); do
            secure_status "$@" && return 0
            sleep 1
        done
        return 1
    }
    lease() {
        ip addr flush dev "$iface" &&
        udhcpc -i "$iface" -n -q -t 6 -T 2 -s "$dhcp_script" >/tmp/auth-dhcp.log 2>&1
    }
    ping_gateway() { ping -I "$iface" -c 3 -W 3 10.0.2.2 >/tmp/auth-ping.log 2>&1; }

    umask 077
    b2=02:f5:c0:00:00:02; b3=02:f5:c0:00:00:03
    fixture_psk=fsc-passphrase
    trap '[ ! -s /tmp/auth-wpa.pid ] || kill "$(cat /tmp/auth-wpa.pid)" 2>/dev/null; rm -f "$conf" /tmp/auth-wpa.pid' EXIT
    cat >"$conf" <<EOF
ctrl_interface=/var/run/wpa_supplicant
sae_pwe=2
network={
    ssid="fsc-wpa2"
    bssid=$b2
    proto=RSN
    key_mgmt=WPA-PSK
    psk="${fixture_psk}-wrong"
}
network={
    ssid="fsc-wpa3"
    bssid=$b3
    key_mgmt=SAE
    sae_password="fsc-sae-password"
    ieee80211w=2
    disabled=1
}
EOF
    ip link set "$iface" up &&
        wpa_supplicant -B -D nl80211 -i "$iface" -c "$conf" -f "$log" -P /tmp/auth-wpa.pid ||
        fail 'could not start Linux wpa_supplicant'

    # An explicit wrong-key event, not merely failure to associate or find the AP.
    for i in $(seq 1 45); do
        if grep -q 'CTRL-EVENT-SSID-TEMP-DISABLED id=0 ssid="fsc-wpa2" .*reason=WRONG_KEY' "$log"; then break; fi
        sleep 1
    done
    grep -q 'CTRL-EVENT-SSID-TEMP-DISABLED id=0 ssid="fsc-wpa2" .*reason=WRONG_KEY' "$log" || fail 'no WPA2 wrong-key rejection'
    ! grep -q 'CTRL-EVENT-CONNECTED' "$log" || fail 'connected with the wrong WPA2 key'
    echo '[auth] Linux rejected the wrong WPA2 fixture key'

    ok set_network 0 psk "\"$fixture_psk\"" && ok select_network 0 || fail 'could not correct WPA2 network'
    wait_secure "$b2" WPA2-PSK && lease && ping_gateway || fail 'WPA2 did not recover with the corrected key'
    echo '[auth] corrected the WPA2 key in the same supplicant; CCMP and gateway traffic restored'

    ok select_network 1 || fail 'could not select the WPA3 network'
    wait_secure "$b3" SAE && lease && ping_gateway || fail 'WPA3-SAE with required PMF did not pass traffic'
    echo '[auth] WPA3-SAE with required PMF passed gateway traffic'

    # Scope the evidence to this kick. A preexisting COMPLETED state, a local
    # disconnect or a reconnect to another BSSID is not recovery.
    first=$(( $(wc -l <"$log") + 1 ))
    echo "[ctl] ap $b3 deauth 2"
    for i in $(seq 1 60); do
        if tail -n +"$first" "$log" | awk -v b="$b3" '
            index($0, "CTRL-EVENT-DISCONNECTED bssid=" b " reason=2") &&
                /reason=2([[:space:]]|$)/ && !/locally_generated=1/ { dropped=1 }
            dropped && index($0, "CTRL-EVENT-CONNECTED - Connection to " b " completed") { recovered=1 }
            END { exit !recovered }
        ' && secure_status "$b3" SAE; then
            ping_gateway || fail 'WPA3 reconnected but gateway traffic did not recover'
            echo '[auth] remote reason-2 deauthentication; new SAE-network connection and gateway traffic restored'
            exit 0
        fi
        sleep 1
    done
    fail 'no ordered WPA3 remote deauthentication and same-BSSID reconnection'
)
