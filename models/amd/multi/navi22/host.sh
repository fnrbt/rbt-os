# shellcheck shell=bash
# Independent Navi 22 probe; never reuse the Vega VFCT or UMA.
DEV_SLOT=08.0
AMD_SO="${FAKEAMD_SO:-$ROOT/models/amd/Native/out/libfakeamd.so}"
NAVI22_STAGE="${NAVI22_STAGE:-aperture}"
dev_check_available() {
    case "$NAVI22_STAGE" in
        aperture|discovery|rom|bind) ;;
        *) echo "NAVI22_STAGE must be aperture, discovery, rom or bind"; return 1 ;;
    esac
    [[ -r "$AMD_SO" ]] || { echo "model not built: $AMD_SO"; return 1; }
    if [[ -n ${NAVI22_VBIOS:-} && ! -r "$NAVI22_VBIOS" ]]; then
        echo "cannot read the supplied Navi 22 VBIOS: $NAVI22_VBIOS"; return 1
    fi
    if [[ "$MODE" = linux && "$NAVI22_STAGE" != aperture ]]; then
        compgen -G "$MOD_DIR/kernel/drivers/gpu/drm/amd/amdgpu/amdgpu.ko*" >/dev/null || { echo "no amdgpu module for $KVER"; return 1; }
    fi
}
dev_memory() { echo 1536; }
dev_prepare() {
    cp "$AMD_SO" "$DEV_DIR/model.so" || return 1
    if [[ -n ${NAVI22_DISCOVERY:-} ]]; then
        cp -- "$NAVI22_DISCOVERY" "$DEV_DIR/discovery.bin" || return 1
    fi
    if [[ -n ${NAVI22_VBIOS:-} ]]; then
        install -m 600 -- "$NAVI22_VBIOS" "$DEV_DIR/vbios.rom" || return 1
    fi
    if [[ "$MODE" = os ]]; then
        # Explicit BDF, not a request to find an arbitrary AMD function.
        printf '%b' "\\x00\\x${DEV_SLOT%.*}\\x0${DEV_SLOT#*.}" >"$DEV_DIR/boot-port"
    elif [[ "$NAVI22_STAGE" = aperture ]]; then
        "$ROOT/tools/build/b" slot -- cc -O2 -static "$DEV_HOOK_DIR/vram.c" -o "$DEV_DIR/vram"
    fi
}
dev_files() { if [[ "$NAVI22_STAGE" = aperture ]]; then echo "$DEV_DIR/vram bin/navi22-vram"; fi; }
dev_qemu_args() {
    printf '%s\n' -device
    local args='--chip navi22'
    [[ -z ${NAVI22_DISCOVERY:-} ]] || args+=" --discovery $DEV_DIR/discovery.bin"
    [[ -z ${NAVI22_VBIOS:-} ]] || args+=" --vbios $DEV_DIR/vbios.rom"
    python3 -I -c 'import json,sys; print(json.dumps({"driver":"fsc-pci-model","model":sys.argv[1],"log":sys.argv[2],"addr":sys.argv[3],"romfile":"","args":sys.argv[4]}))' "$DEV_DIR/model.so" "$DEV_DIR/model.log" "$DEV_ADDR" "$args"
}
dev_kmods() { if [[ "$NAVI22_STAGE" != aperture ]]; then echo amdgpu; fi; }
dev_fw_filter() { echo 'amdgpu ^amdgpu/navy_flounder_'; }
dev_kernel_append() { if [[ "$NAVI22_STAGE" != aperture ]]; then echo drm.debug=1; fi; }
dev_os_qemu_args() {
    dev_qemu_args
    printf '%s\n' -fw_cfg "name=opt/fsc/navi22-native,file=$DEV_DIR/boot-port"
}
navi22_rom_expectation() {
    # Hash only the legacy image exposed to Linux, excluding any appended EFI
    # image or padding in the caller's ROM. No ROM bytes enter the guest log.
    python3 -I - "$1" <<'PY'
import hashlib
import sys

if sys.argv[1]:
    with open(sys.argv[1], "rb") as rom:
        header = rom.read(3)
        if len(header) != 3 or header[:2] != b"\x55\xaa" or not header[2]:
            sys.exit("invalid legacy VBIOS header")
        length = header[2] * 512
        rom.seek(0)
        image = rom.read(length)
        if len(image) != length:
            sys.exit("truncated legacy VBIOS image")
    state = f"legacy bytes={length}"
else:
    image = b"\xff" * 60
    state = "erased"
print(f"NAVI22 SMUIO ROM {state}")
print(f"NAVI22 SMUIO ROM SHA256 {hashlib.sha256(image).hexdigest()}")
PY
}
dev_linux_check() {
    local expected_rom="" rom_path=""
    if [[ "$NAVI22_STAGE" = aperture ]]; then
        [[ -z ${NAVI22_VBIOS:-} ]] || rom_path="$DEV_DIR/vbios.rom"
        expected_rom=$(navi22_rom_expectation "$rom_path") || {
            rm -f "$DEV_DIR/model.so" "$DEV_DIR/vbios.rom"
            return 1
        }
    fi
    rm -f "$DEV_DIR/model.so" "$DEV_DIR/vbios.rom"
    grep -qxF 'NAVI22 PCI 0x1002:0x73df' "$DEV_GUEST_LOG" || { echo 'PCI enumeration not observed'; return 1; }
    if [[ "$NAVI22_STAGE" = aperture ]]; then
        grep -q 'NAVI22 VRAM BAR0/indirect coherent' "$DEV_GUEST_LOG" || { echo 'PCI enumerated; VRAM coherence not established'; return 1; }
        grep -qx 'NAVI22 BIOS scratch bank and lock transitions verified' "$DEV_GUEST_LOG" ||
            { echo 'NBIO BIOS scratch bank and lock transitions not established'; return 1; }
        grep -qxF 'NAVI22 discovery ready with PSP sOS cold' "$DEV_GUEST_LOG" &&
        grep -qF 'navi22 MP0 sOS sign-of-life read: cold' "$DEV_DIR/model.log" ||
            { echo 'discovery readiness was not separated from PSP sOS'; return 1; }
        if [[ -z ${NAVI22_DISCOVERY:-} ]]; then
            grep -qxF 'NAVI22 VRAM discovery verified; harvest=empty' "$DEV_GUEST_LOG" ||
                { echo 'model VRAM discovery and empty harvest table not established'; return 1; }
        else
            grep -qxE 'NAVI22 VRAM discovery verified; harvest=(absent|empty|present)' "$DEV_GUEST_LOG" ||
                { echo 'supplied VRAM discovery not established'; return 1; }
        fi
        local rom_line
        while IFS= read -r rom_line; do
            grep -qxF "$rom_line" "$DEV_GUEST_LOG" ||
                { echo "SMUIO ROM transport did not establish: $rom_line"; return 1; }
        done <<<"$expected_rom"
        echo 'PCI identity, VRAM, BIOS scratch, cold PSP state, discovery and SMUIO ROM transport passed; amdgpu bind is not claimed'
        return 0
    fi
    if [[ "$NAVI22_STAGE" = discovery || "$NAVI22_STAGE" = rom ]]; then
        if [[ -z ${NAVI22_DISCOVERY:-} ]] && grep -qF "amdgpu $DEV_PCI: invalid harvest table offset" "$DMESG"; then
            echo 'amdgpu did not find the model harvest table'
            return 1
        fi
        grep -qF 'navi22 VRAM discovery header read' "$DEV_DIR/model.log" ||
            { echo 'amdgpu did not read discovery via the VRAM MM_INDEX window'; return 1; }
        # Match the segment sequence printed under each matching IP header.
        awk '
            function bases(expected,    words, n, i) {
                n = split(expected, words, " ")
                for (i = 1; i <= n; i++)
                    if (getline <= 0 || $NF != words[i]) return 0
                return 1
            }
            /GC\(11\) #0 v10\.3\.2:$/    { gc  = bases("0x00001260 0x0000a000 0x0001c000 0x02402c00") }
            /MP0\(255\) #0 v11\.0\.11:$/ { mp0 = bases("0x00016000 0x00dc0000 0x00e00000 0x00e40000 0x0243fc00") }
            /MMHUB\(34\) #0 v2\./       { mm  = bases("0x0001a000 0x02408800") }
            /DMU\(271\) #0 v3\.0\.0:$/  { dmu = bases("0x00000012 0x000000c0 0x000034c0 0x00009000 0x02403c00") }
            END { exit !(gc && mp0 && mm && dmu) }
        ' "$DMESG" || { echo 'Linux did not decode the Navi 22 GC, MP0, MMHUB and DMU bases'; return 1; }
        local block
        for block in 'gmc_v10_0_[0-9]+> \(gmc_v10_0\)' 'psp_v11_0_[0-9]+> \(psp\)' 'dce_v[0-9_]+> \(dm\)'; do
            grep -Eq "amdgpu 0000:00:$DEV_SLOT: detected ip block number [0-9]+ <$block$" "$DMESG" ||
                { echo "amdgpu did not select the expected $block for Navi 22"; return 1; }
        done
        if [[ "$NAVI22_STAGE" = discovery ]]; then
            navi22_boundary
            echo 'amdgpu decoded Navi 22 IP bases from VRAM and selected GMC, PSP and DM; not a bind'
            return 0
        fi
        if [[ -z ${NAVI22_VBIOS:-} ]]; then
            navi22_model_rom_path 'SMUIO ROM read: no image' 'SMUIO erased ROM header read from byte 0 through 59' &&
            ! grep -qF 'navi22 MP0 sOS sign-of-life read:' "$DEV_DIR/model.log" &&
            navi22_linux_rom_boundary missing &&
            grep -qxF 'NAVI22 driver not bound' "$DEV_GUEST_LOG" ||
                { navi22_boundary; echo 'did not prove that the erased SMUIO header caused the unbound amdgpu -EINVAL probe'; return 1; }
            echo 'amdgpu read the complete erased SMUIO header, reported missing VBIOS and stopped before reset/POST (-EINVAL, unbound)'
        else
            navi22_model_rom_path 'SMUIO ROM read: supplied image' 'MP0 sOS sign-of-life read: cold' &&
            navi22_linux_rom_boundary supplied ||
                { navi22_boundary; echo 'amdgpu did not parse the supplied SMUIO ATOM image and reach cold ASIC POST'; return 1; }
            navi22_boundary
            echo 'amdgpu parsed the supplied SMUIO ATOM VBIOS and entered cold ASIC POST; POST completion and bind are not claimed'
        fi
        return 0
    fi
    if ! grep -qx 'NAVI22 driver /sys/bus/pci/drivers/amdgpu' "$DEV_GUEST_LOG" ||
       ! grep -qE "\\[drm\\] Initialized amdgpu .* for ${DEV_PCI//./\\.} on minor [0-9]+" "$DMESG"; then
        navi22_boundary
        [[ -n ${NAVI22_VBIOS:-} ]] || echo 'bind requires a board-matched Navi 22 ATOM VBIOS (NAVI22_VBIOS)'
        return 1
    fi
    echo 'amdgpu initialized and bound; engine functionality is not claimed'
}
# Evidence must occur in order in the model, independently of Linux's log.
navi22_model_rom_path() {
    awk -v source="$1" -v end="$2" '
        {
            sub(/^.*\] navi22 /, "", $0)
            if ($0 == "VRAM discovery header read") phase = 1
            else if ($0 == "NBIO ASIC strap read" && phase == 1) phase = 2
            else if ($0 == source && phase == 2) phase = 3
            else if ($0 == end && phase == 3) phase = 4
            else if ($0 == "NBIO ASIC strap read" || $0 == source || $0 == end) wrong = 1
        }
        END { exit (wrong || phase != 4) }
    ' "$DEV_DIR/model.log"
}

navi22_linux_rom_boundary() {
    # amdgpu_device_ip_early_init returns -EINVAL when common early init
    # reaches amdgpu_get_bios and the required image is absent. A detected
    # IP block isn't initialized; reject later errors masquerading as this.
    awk -v prefix="amdgpu $DEV_PCI: " -v mode="$1" '
        (i = index($0, prefix)) != 0 {
            msg = substr($0, i + length(prefix))
            if (msg ~ /^detected ip block number [0-9]+ <common_v[0-9_]+> \(nv_common\)$/) {
                if (phase) wrong = 1
                phase = 1
            } else if (mode == "missing") {
                if (msg == "Unable to locate a BIOS ROM" && phase == 1) phase = 2
                else if (msg == "Fatal error during GPU init" && phase == 2) phase = 3
                else if (msg == "probe with driver amdgpu failed with error -22" && phase == 3) phase = 4
                else if (msg ~ /^(Unable to locate a BIOS ROM|Fatal error during GPU init|probe .*failed|Fetched VBIOS|(\[drm\] )?ATOM BIOS:|GPU posting now|amdgpu_atombios_init failed|asic reset on init failed|gpu post error|(early|sw|hw)_init of IP block)/) wrong = 1
            } else if (phase < 4) {
                if (msg == "Fetched VBIOS from ROM" && phase == 1) phase = 2
                else if (msg ~ /^(\[drm\] )?ATOM BIOS: / && phase == 2) phase = 3
                else if (msg == "GPU posting now..." && phase == 3) phase = 4
                else if (msg ~ /^(Fetched VBIOS|(\[drm\] )?ATOM BIOS:|GPU posting now|Unable to locate a BIOS ROM|Fatal error during GPU init|probe .*failed|amdgpu_atombios_init failed|(early|sw|hw)_init of IP block)/) wrong = 1
            }
        }
        END { exit (wrong || phase != 4) }
    ' "$DMESG"
}

navi22_boundary() {
    local failure
    failure=$(grep -F "amdgpu $DEV_PCI: " "$DMESG" | grep -m1 -E 'invalid .*discovery|Failed to add|Unable to locate a BIOS ROM|ATOMBIOS|gpu post error|early_init of IP block|sw_init of IP block|hw_init of IP block|probe.*failed')
    echo "${failure:-No amdgpu failure marker for Navi 22; see dmesg}"
}
dev_os_check() {
    rm -f "$DEV_DIR/model.so" "$DEV_DIR/vbios.rom"
    local rom=absent model='no image'
    if [[ -n ${NAVI22_VBIOS:-} ]]; then rom='ATOM header'; model='supplied image'; fi
    local ips=13
    if [[ -n ${NAVI22_DISCOVERY:-} ]]; then
        ips=$(python3 -I - "$DEV_DIR/discovery.bin" <<'PY'
import struct, sys
with open(sys.argv[1], "rb") as source:
    data = source.read(10240)
def u16(offset):
    return struct.unpack_from("<H", data, offset)[0]
print(u16(u16(u16(12) + 16) + 2))
PY
        ) || return 1
    fi
    if ! grep -qxF "[NAVI22-NATIVE] VRAM MiB=12288 IPs=$ips PSP sOS=cold" "$SERIAL_LOG" ||
       ! grep -qxF "[NAVI22-NATIVE] 1002:73df ASIC strap and VRAM discovery valid; VBIOS $rom" "$SERIAL_LOG" ||
       ! grep -qF 'navi22 VRAM discovery header read' "$DEV_DIR/model.log" ||
       ! grep -qF 'navi22 MP0 sOS sign-of-life read: cold' "$DEV_DIR/model.log" ||
       ! grep -qF 'navi22 NBIO ASIC strap read' "$DEV_DIR/model.log" ||
       ! grep -qF "navi22 SMUIO ROM read: $model" "$DEV_DIR/model.log"; then
        grep '^\[NAVI22-NATIVE\]' "$SERIAL_LOG"
        echo 'native Navi 22 did not prove the scoped NBIO, discovery and ROM boundary'; return 1
    fi
    if [[ -n ${NAVI22_VBIOS:-} ]]; then
        python3 -I - "$NAVI22_VBIOS" "$SERIAL_LOG" <<'PY' || return 1
import struct, sys
with open(sys.argv[1], "rb") as source:
    data = source.read(255 * 512)
def u16(offset):
    return struct.unpack_from("<H", data, offset)[0]
info = u16(u16(u16(0x48) + 32) + 12)
_, major, minor, revision, sclk, mclk, caps = struct.unpack_from("<HBBIIII", data, info)
expected = (f"[NAVI22-NATIVE] FirmwareInfo {major}.{minor} revision=0x{revision:08x}"
            f" capabilities=0x{caps:08x}")
if 1 <= minor <= 4:
    expected += f" boot-sclk-10kHz={sclk} boot-mclk-10kHz={mclk}"
with open(sys.argv[2], errors="replace") as log:
    if not any(line.rstrip().lower() == expected.lower() for line in log):
        sys.exit("native FirmwareInfo differs from the supplied board ROM")
PY
    fi
    echo "native Navi 22 verified NBIO and $ips discovery entries; VBIOS $rom; no engine init"
}
