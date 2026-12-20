# shellcheck shell=bash
# iwl: emulated Intel AX210/AX211 (set IWL_PLATFORM=ax210 for TY) plus its simulated
# Air (4 APs: fsc-open 2.4 GHz, fsc-wpa2 / fsc-wpa3 5 GHz, fsc-6g) bridged to
# its own QEMU user-net (10.0.8.0/24); the smoke test only uses its DHCP and gateway.
# OS mode: the fsc OS Wi-Fi stack (os/wifi.fs class, os/wlan.fs 802.11 layer,
# os/iwl.fs driver) loads the firmware + PNVM through the firmware service from a
# FAT32 disk (ESP:/firmware/...), scans, joins fsc-open, gets an address by DHCP
# through the one network stack and pings the gateway; the os/wifitest.fs client
# runs the steps (fw_cfg opt/fsc/wifitest/iwl) and prints [WIFITEST] lines.
# The model log must stay free of protocol errors.
# Linux mode: SKIP here (fakewifi/harness/run_iwl.sh is the Linux judge).
# Slot 08.0 (the real CNVi sits at 00:14.3 next to the xHCI; the model does not
# depend on the address).  q35 only (the firmware disk sits on the ICH9 AHCI).
DEV_SLOT=08.0
WF_SO="$ROOT/fakewifi/Native/out/libfakewifi_iwl.so"
WF_FWD="$FW_DIR/intel/iwlwifi"
WF_PLATFORM="${IWL_PLATFORM:-adl-p}"
case "$WF_PLATFORM" in
    adl-p|adl-s) WF_FAMILY=so; WF_MODEL=AX211 ;;
    ax210) WF_FAMILY=ty; WF_MODEL=AX210 ;;
    *) echo "unknown IWL_PLATFORM: $WF_PLATFORM" >&2; return 1 ;;
esac
WF_UCODE=iwlwifi-$WF_FAMILY-a0-gf-a0-89.ucode
WF_PNVM=iwlwifi-$WF_FAMILY-a0-gf-a0.pnvm
WF_MAC=00:93:37:a2:11:01
WF_NET=10.0.8
WF_SECURITY="${WIFI_SECURITY:-open}"
case "$WF_SECURITY" in
    open) WF_SSID=fsc-open; WF_CONNECT=connect:fsc-open ;;
    wpa2) WF_SSID=fsc-wpa2; WF_CONNECT=connect:fsc-wpa2:fsc-passphrase ;;
    wpa3) WF_SSID=fsc-wpa3; WF_CONNECT=connect:fsc-wpa3:fsc-sae-password ;;
    *) echo "unknown WIFI_SECURITY: $WF_SECURITY" >&2; return 1 ;;
esac
WF_STEPS="${WIFI_STEPS:-scan $WF_CONNECT dhcp ping:3 status}"

dev_check_available() {
    [[ "$MODE" = os ]] || { echo "Linux judge is fakewifi/harness/run_iwl.sh"; return 1; }
    [[ "$MACHINE" = q35 ]] || { echo "q35 only (firmware disk on ICH9 AHCI)"; return 1; }
    [[ -r "$WF_SO" ]] || { echo "model not built: $WF_SO (native:fakewifi/Native)"; return 1; }
    [[ -r "$WF_FWD/$WF_UCODE.zst" && -r "$WF_FWD/$WF_PNVM.zst" ]] || { echo "no $WF_UCODE / $WF_PNVM in $WF_FWD"; return 1; }
}
dev_prepare() {
    cp "$WF_SO" "$DEV_DIR/model.so" || return 1
    mkdir -p "$DEV_DIR/fwdisk/firmware" || return 1
    zstd -q -d -f -o "$DEV_DIR/$WF_UCODE" "$WF_FWD/$WF_UCODE.zst" || return 1
    cp "$DEV_DIR/$WF_UCODE" "$DEV_DIR/fwdisk/firmware/" || return 1
    zstd -q -d -f -o "$DEV_DIR/fwdisk/firmware/$WF_PNVM" "$WF_FWD/$WF_PNVM.zst" || return 1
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
    printf '%s\n' -netdev "user,id=mwifi8,net=$WF_NET.0/24" -device
    local args="--fw $DEV_DIR/$WF_UCODE --pnvm $DEV_DIR/fwdisk/firmware/$WF_PNVM --platform $WF_PLATFORM ${IWL_MODEL_ARGS:-}"
    if [[ -f "$DEV_DIR/air.txt" ]]; then args+=" --env-file $DEV_DIR/air.txt"; fi
    python3 -I -c 'import json,sys; print(json.dumps({"driver":"fsc-pci-model","model":sys.argv[1],
        "netdev":"mwifi8","id":"wifi_iwl","mac":sys.argv[4],"log":sys.argv[3],"romfile":"","addr":sys.argv[2],
        "args":sys.argv[5]}))' \
        "$DEV_DIR/model.so" "$DEV_ADDR" "$DEV_DIR/model.log" "$WF_MAC" "$args"
    # firmware disk: MBR FAT32 image on ICH9 AHCI port 3; the firmware service finds it as MBR FAT
    printf '%s\n' -drive "if=none,id=wffw8,format=raw,file=$DEV_DIR/fw.img" -device ide-hd,drive=wffw8,bus=ide.3
    printf '%s\n' -fw_cfg "name=opt/fsc/wifitest/iwl,string=$WF_STEPS"
}
dev_os_done() { echo '\[WIFITEST\] done ok='; }
dev_os_env() { printf '%s\n' ICOUNT=off OS_TIMEOUT=900 POST_READY_MAX=900; }
dev_os_check() {
    local s="$SERIAL_LOG" net="${WF_NET//./\\.}" n efi
    # the image this boot used (pin integrity line); multi.sh fails the run when there is none
    efi=$(cat "$RUN/os/efi-path.txt" 2>/dev/null)
    [[ -s "$efi" ]] || { echo "EFI BUILD FAILED: no OS EFI recorded in $RUN/os/efi-path.txt"; return 2; }
    echo "EFI: $efi sha256=$(sha256sum "$efi" | cut -c1-16) built=$(stat -c %Y "$efi")"
    grep -aE '\[(IWL|WLAN|WPA|WIFITEST|FW)\]' "$s" >"$DEV_DIR/wifi.log"
    grep -aq '\[IWL\] dev 8086:' "$s" || { echo "driver did not find the $WF_MODEL"; return 1; }
    grep -aqF "$WF_UCODE" "$DEV_DIR/wifi.log" || { echo "wrong firmware family for $WF_MODEL"; return 1; }
    grep -aqF 'PNVM verified:' "$DEV_DIR/model.log" || { echo "PNVM payloads not verified"; return 1; }
    grep -aq '\[IWL\] ALIVE' "$s" || { echo "firmware never reported ALIVE"; tail -3 "$DEV_DIR/wifi.log"; return 1; }
    grep -aq '\[WIFITEST\] done ok=' "$s" || { echo "test client did not finish"; tail -3 "$DEV_DIR/wifi.log"; return 1; }
    for x in fsc-open fsc-wpa2 fsc-wpa3 fsc-6g; do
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
    grep -aq '\[WIFITEST\] ping 3/3' "$s" || { echo "ping did not receive all replies"; return 1; }
    grep -aq '\[WIFITEST\] done ok=[0-9]* fail=0' "$s" || { echo "test steps failed: $(grep -a 'WIFITEST\] FAIL' "$s" | head -3 | tr '\n' ' ')"; return 1; }
    n=$(grep -aciE '(^|\] )error:' "$DEV_DIR/model.log")
    [[ "$n" = 0 ]] || { echo "model log: $n protocol error(s): $(grep -aiE '(^|\] )error:' "$DEV_DIR/model.log" | head -2 | tr '\n' ' ')"; return 1; }
    echo "$WF_MODEL: fw ALIVE, PNVM verified, scan 4 APs, $WF_SECURITY connect, $(grep -ao 'dhcp ip [0-9.]*' "$s" | head -1), $(grep -aoE 'ping [0-9]+/[0-9]+' "$s" | tail -1), model errors 0"
}
