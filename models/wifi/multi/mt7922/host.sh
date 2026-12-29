# shellcheck shell=bash
# mt7922: emulated MediaTek MT7922 (fakewifi Mt7922 model on fsc-pci-model, with
# --hw-lint) plus its simulated Air (4 APs: fsc-open 2.4 GHz, fsc-wpa2 /
# fsc-wpa3 5 GHz, fsc-6g) bridged to its own QEMU user-net (10.0.9.0/24).
# The smoke test only uses that network's DHCP and gateway.
# OS mode: the fsc OS Wi-Fi stack (services/network/wifi.fs class, services/network/wlan.fs 802.11 layer,
# drivers/network/mt7922.fs driver) loads the ROM patch + RAM code through the firmware
# service from a FAT32 disk (ESP:/firmware/mediatek/...), scans, joins fsc-open,
# gets an address by DHCP through the one network stack and pings the gateway;
# the harness/probes/wifitest.fs client runs the steps (fw_cfg opt/fsc/wifitest/mt7922).
# The model log must stay free of protocol errors and lint findings.
# Linux mode: SKIP here (models/wifi/Mt7922/harness/run_mt7922.sh is the Linux judge).
# Slot 09.0.  q35 only (the firmware disk sits on the ICH9 AHCI).
# Each chip has its own fw_cfg test script; grant only the selected test session.
DEV_SLOT=09.0
WF_SO="$ROOT/models/wifi/NativeMt7922/out/libfakewifi_mt7922.so"
WF_FWD="$FW_DIR/mediatek"
WF_PATCH=WIFI_MT7922_patch_mcu_1_1_hdr.bin
WF_RAM=WIFI_RAM_CODE_MT7922_1.bin
WF_MAC=00:0c:43:79:22:09
WF_NET=10.0.9
WF_SECURITY="${WIFI_SECURITY:-open}"
case "$WF_SECURITY" in
    open) WF_SSID="${WIFI_SSID:-fsc-open}"; WF_CONNECT="connect:$WF_SSID" ;;
    wpa2) WF_SSID="${WIFI_SSID:-fsc-wpa2}"; WF_CONNECT="connect:$WF_SSID:fsc-passphrase" ;;
    wpa3) WF_SSID="${WIFI_SSID:-fsc-wpa3}"; WF_CONNECT="connect:$WF_SSID:fsc-sae-password" ;;
    *) echo "unknown WIFI_SECURITY: $WF_SECURITY" >&2; return 1 ;;
esac
WF_STEPS="${WIFI_STEPS:-scan $WF_CONNECT dhcp ping:3 status}"

dev_check_available() {
    [[ "$MODE" = os ]] || { echo "Linux judge is models/wifi/Mt7922/harness/run_mt7922.sh"; return 1; }
    [[ "$MACHINE" = q35 ]] || { echo "q35 only (firmware disk on ICH9 AHCI)"; return 1; }
    [[ -r "$WF_SO" ]] || { echo "model not built: $WF_SO (native:models/wifi/NativeMt7922)"; return 1; }
    [[ -r "$WF_FWD/$WF_PATCH.zst" && -r "$WF_FWD/$WF_RAM.zst" ]] || { echo "no $WF_PATCH / $WF_RAM in $WF_FWD"; return 1; }
}
dev_prepare() {
    cp "$WF_SO" "$DEV_DIR/model.so" || return 1
    mkdir -p "$DEV_DIR/fwdisk/firmware/mediatek" || return 1
    zstd -q -d -f -o "$DEV_DIR/fwdisk/firmware/mediatek/$WF_PATCH" "$WF_FWD/$WF_PATCH.zst" || return 1
    zstd -q -d -f -o "$DEV_DIR/fwdisk/firmware/mediatek/$WF_RAM" "$WF_FWD/$WF_RAM.zst" || return 1
    # firmware disk: MBR + one FAT32 partition (a private copy; QEMU vvfat FAT32 is
    # untested and a read-only node cannot back ide-hd)
    rm -f "$DEV_DIR/fw.img"; truncate -s 72M "$DEV_DIR/fw.img" || return 1
    echo "start=2048, type=c" | sfdisk -q "$DEV_DIR/fw.img" >/dev/null || return 1
    mkfs.fat -F 32 -S 512 -s 1 -n WFFW --offset=2048 "$DEV_DIR/fw.img" $((70*1024)) >/dev/null 2>&1 || return 1
    MTOOLS_SKIP_CHECK=1 mcopy -s -i "$DEV_DIR/fw.img@@1M" "$DEV_DIR/fwdisk/firmware" ::/ || return 1
    if [[ -n ${WIFI_ENV_SPEC:-} ]]; then printf '%s\n' "$WIFI_ENV_SPEC" >"$DEV_DIR/air.txt"; fi
}
dev_qemu_args() {
    # Secure associations require hardware entropy; this TCG CPU exposes RDRAND.
    if [[ "$WF_SECURITY" != open ]]; then printf '%s\n' -cpu max; fi
    printf '%s\n' -netdev "user,id=mwifi9,net=$WF_NET.0/24" -device
    local args="--hw-lint ${MT7922_MODEL_ARGS:-}"
    if [[ -f "$DEV_DIR/air.txt" ]]; then args+=" --env-file $DEV_DIR/air.txt"; fi
    python3 -I -c 'import json,sys; print(json.dumps({"driver":"fsc-pci-model","model":sys.argv[1],
        "netdev":"mwifi9","id":"wifi_mt7922","mac":sys.argv[4],"log":sys.argv[3],"romfile":"","addr":sys.argv[2],
        "args":sys.argv[5]}))' \
        "$DEV_DIR/model.so" "$DEV_ADDR" "$DEV_DIR/model.log" "$WF_MAC" "$args"
    # firmware disk: MBR FAT32 image on ICH9 AHCI port 4; the firmware service finds it as MBR FAT
    printf '%s\n' -drive "if=none,id=wffw9,format=raw,file=$DEV_DIR/fw.img" -device ide-hd,drive=wffw9,bus=ide.4
    printf '%s\n' -fw_cfg "name=opt/fsc/wifitest/mt7922,string=$WF_STEPS"
}
dev_os_done() {
    if [[ ${MT7922_ALLOW_ERRORS:-0} = 1 ]]; then echo '\[WIFITEST\] done ok=|\[MT7922\] bring-up FAILED'
    else echo '\[WIFITEST\] done ok=|\[MT7922\] (bring-up FAILED|ERROR:)'; fi
}
dev_os_env() { printf '%s\n' ICOUNT=off OS_TIMEOUT=900 POST_READY_MAX=900; }
dev_os_check() {
    local s="$SERIAL_LOG" net="${WF_NET//./\\.}" n efi
    # the image this boot used (pin integrity line); multi.sh fails the run when there is none
    efi=$(cat "$RUN/os/efi-path.txt" 2>/dev/null)
    [[ -s "$efi" ]] || { echo "EFI BUILD FAILED: no OS EFI recorded in $RUN/os/efi-path.txt"; return 2; }
    echo "EFI: $efi sha256=$(sha256sum "$efi" | cut -c1-16) built=$(stat -c %Y "$efi")"
    grep -aE '\[(MT7922|WLAN|WPA|WIFITEST|FW)\]' "$s" >"$DEV_DIR/wifi.log"
    grep -aq '\[MT7922\] dev 14c3:0616' "$s" || { echo "driver did not find the MT7922"; return 1; }
    grep -aq '\[MT7922\] firmware running' "$s" || { echo "firmware never started"; tail -3 "$DEV_DIR/wifi.log"; return 1; }
    if [[ ${MT7922_ALLOW_ERRORS:-0} != 1 ]] && grep -aqF '[MT7922] ERROR:' "$s"; then echo "driver reported error"; return 1; fi
    grep -aq '\[WIFITEST\] done ok=' "$s" || { echo "test client did not finish"; tail -3 "$DEV_DIR/wifi.log"; return 1; }
    local expected="fsc-open fsc-wpa2 fsc-wpa3 fsc-6g"
    if [[ -n ${WIFI_SCAN_EXPECT+x} ]]; then expected="$WIFI_SCAN_EXPECT"
    elif [[ -n ${WIFI_ENV_SPEC:-} ]]; then
        expected=$(python3 -I -c 'import sys; ssids=[]; [ssids.append(k.split("=",1)[1]) for e in sys.argv[1].split(";") for k in e.split(",") if k.startswith("ssid=") and k.split("=",1)[1] not in ssids]; print(" ".join(ssids))' "$WIFI_ENV_SPEC")
    fi
    for x in $expected; do
        grep -aq "\[WIFITEST\] bss '$x'" "$s" || { echo "scan did not list $x"; return 1; }
    done
    grep -aq "\[WIFITEST\] connected '$WF_SSID'" "$s" || { echo "no $WF_SECURITY connect"; return 1; }
    if [[ "$WF_SECURITY" != open ]]; then
        grep -aq '\[WPA\] handshake complete' "$s" || { echo "no WPA handshake"; return 1; }
        grep -aF "ap[$WF_SSID]: $WF_MAC: 4-way handshake complete" "$DEV_DIR/model.log" >/dev/null ||
            { echo "simulated AP did not complete the 4-way handshake"; return 1; }
        if [[ "$WF_SECURITY" = wpa3 ]]; then
            grep -aq '\[WPA\] SAE authenticated' "$s" || { echo "no SAE authentication"; return 1; }
            grep -aq '\[WPA\] IGTK id ' "$s" || { echo "no management key"; return 1; }
        fi
    fi
    grep -aqE "\\[WIFITEST\\] dhcp ip $net\\.[0-9]+ gw $net\\.2 " "$s" || { echo "no DHCP lease from simulated AP uplink"; return 1; }
    if [[ ${WIFI_EXPECT_LATCH:-0} != 1 ]]; then
        grep -aq '\[WIFITEST\] ping 3/3' "$s" || { echo "ping did not receive all replies"; return 1; }
    fi
    grep -aq '\[WIFITEST\] done ok=[0-9]* fail=0' "$s" || { echo "test steps failed: $(grep -a 'WIFITEST\] FAIL' "$s" | head -3 | tr '\n' ' ')"; return 1; }
    n=$(grep -aciE '(^|\] )(error|lint)[: ]' "$DEV_DIR/model.log")
    [[ "$n" = 0 ]] || { echo "model log: $n error/lint line(s): $(grep -aiE '(^|\] )(error|lint)[: ]' "$DEV_DIR/model.log" | head -2 | tr '\n' ' ')"; return 1; }
    # the model's exit summary (when QEMU got to print it) must say protoErr=0 lint=0
    if grep -aq ' PASS fw=\| FAIL fw=' "$DEV_DIR/model.log"; then
        grep -aq ' PASS fw=.*protoErr=0 .*lint=0 ' "$DEV_DIR/model.log" || { echo "model summary: $(grep -aoE '(PASS|FAIL) fw=[^ ]*|protoErr=[0-9]+|lint=[0-9]+' "$DEV_DIR/model.log" | tr '\n' ' ')"; return 1; }
    fi
    echo "MT7922: fw running, scan 4 APs, $WF_SECURITY connect, $(grep -ao 'dhcp ip [0-9.]*' "$s" | head -1), $(grep -aoE 'ping [0-9]+/[0-9]+' "$s" | tail -1), model errors 0"
}
