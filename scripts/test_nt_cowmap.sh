#!/usr/bin/env bash
# Boot one isolated NT desktop under KVM and wait for the program that uses its W:. Builds nothing.
#   OS_EFI=... ENGINE_PAGES=.../engine.pages bash scripts/test_nt_cowmap.sh deny|allow|bootscan|oracle|consumer
# The program and its arguments are packaged in ENGINE_PAGES; the mode must match them:
#   deny      cowmap.exe deny: no execute grant. Needs "[COWMAP] deny PASS".
#   allow     cowmap.exe allow: the only mode with opt/fsc/nt-cow-exec. Needs "[COWMAP] allow PASS".
#   bootscan  cowmap.exe bootscan, without the grant: it searches the boot volume. Package
#             it with the settings that "cowmap_probe.sh OUT bootscan" prints, whose
#             RBT_NT_DATA names two of three sibling files. Needs "[COWMAP] bootscan PASS".
#   oracle    coworacle.exe, without the grant. Needs "COWDIFF END".
#   consumer  any program, without the grant. Needs logon.c to report that the one
#             program it launched exited with status 0.
# A probe's FAIL, a nonzero exit, a crash or a panic before that fails the run.
# NT_COW_DISKS=/absolute/nt-disks.raw attaches existing media holding the partitions
# FSCVM-nt-a and FSCVM-nt-b, each with a CowFs volume. It is WRITTEN IN PLACE and never
# created or formatted. It must be a regular file of yours, mode 0600 or less, with no
# symlink in its path and no other hard link. The run then also needs the program's exit,
# the saved hives and the desktop's retirement, so ENGINE_PAGES must hold a package.
# Without it, W: is volatile.
# Optional: QEMU_BIN, WORKDIR (parent of the private work directory, default .cache),
#   TIMEOUT (seconds from QEMU's start, default 120), MEMORY (MiB, default 2048).
# A standalone host needs only this file and hostfiles.sh, with QEMU_BIN set. Where
# tools/build/b exists, it gives a VM slot first. Then this takes /tmp/vst-nt.lock
# itself (300 s wait, exit 3): the caller must not hold it.
set -euo pipefail
export LC_ALL=C
root=$(cd "$(dirname "$0")/.." && pwd)
usage() { echo "test_nt_cowmap.sh: $1" >&2; exit 2; }
[[ $# == 1 ]] || usage 'need one mode: deny, allow, bootscan, oracle or consumer'
mode=$1
grant=()
log_line='^\[COMP-LOG\] [0-9]+: '
# A PASS for the other grant state is a failure too.
other=allow
case $mode in
    deny)     want=$log_line'\[COWMAP\] deny PASS$' ;;
    allow)    want=$log_line'\[COWMAP\] allow PASS$'; other=deny
              grant=(-fw_cfg name=opt/fsc/nt-cow-exec,string=1) ;;
    bootscan) want=$log_line'\[COWMAP\] bootscan PASS$'; other='(deny|allow)' ;;
    oracle)   want=$log_line'COWDIFF END$' ;;
    consumer) want= ;;
    *) usage "unknown mode: $mode" ;;
esac
# Only the desktop with identity 10 launches the program, and logon.c names it by this path.
launch='^\[COMP-LOG\] 10: Desktop: (C:\\ReactOS\\System32\\[^\]+) launched pid [1-9][0-9]*$'
hives='^\[COMP-LOG\] 10: RBT hive saved generation=[0-9]+ identity=10$'
retired='^\[PAGER\] snapshots mode=10 pages=[0-9]+ held=0$'
bad='KERNEL PANIC|\[PANIC\]|\*\*\* system halted|\[PAGER\].*(FAIL|failed)'
bad+='|(COWMAP|COWDIFF|COWFS)[^ ]* (.* )?FAIL'
bad+="|\\[COWMAP\\] $other PASS"
bad+='|(Desktop|Split) client fault|\[SPLIT\] uncaptured svc|RBT hive .*failed'
bad+='|\] [0-9]+: Desktop: .*( failed: [0-9]| exited status 0*[1-9a-f])'
bad+='|\] 10: Desktop: no external program'

efi=${OS_EFI:-${B_PIN_EFI:?set OS_EFI or use the pinned EFI}}
pages=$(realpath -e -- "${ENGINE_PAGES:?set ENGINE_PAGES to the engine.pages file}")
[[ -f $pages && -s $pages ]] || usage "missing or empty: $pages"
# The text of BootScan-Hidden.dat, which cowmap_probe.sh writes.
if [[ $mode == bootscan ]] && grep -aqF 'cowmap bootscan: this file was never granted' "$pages"; then
    usage 'BootScan-Hidden.dat must not be granted'
fi
seconds=${TIMEOUT:-120}
mem=${MEMORY:-2048}
[[ $seconds =~ ^[1-9][0-9]*$ ]] || usage 'TIMEOUT must be a positive integer'
media=${NT_COW_DISKS:-}
disks=()
if [[ -n $media ]]; then
    [[ $media == /* ]] || usage 'NT_COW_DISKS must be absolute'
    [[ ! -L $media && -f $media && -s $media ]] || usage "not a regular file with data: $media"
    [[ $(realpath -e -- "$media") == "$media" ]] || usage "NT_COW_DISKS must be a canonical path, without symlinks: $media"
    read -r owner links access < <(stat -c '%u %h %a' -- "$media")
    [[ $owner == "$EUID" && $links == 1 ]] || usage "NT_COW_DISKS must be yours, with one hard link: $media"
    (( (8#$access & 077) == 0 )) || usage "NT_COW_DISKS must be private (chmod 600): $media"
    [[ -r $media && -w $media ]] || usage "NT_COW_DISKS must be readable and writable: $media"
    disks=(-drive "file=${media//,/,,},if=none,id=test-drive,format=raw,cache=writeback"
           -device nvme,drive=test-drive,serial=fsc-nt-disks
           -fw_cfg name=opt/fsc/nt/disk0,string=FSCVM-nt-a
           -fw_cfg name=opt/fsc/nt/disk1,string=FSCVM-nt-b)
fi
source "$root/scripts/hostfiles.sh"
qemu=$(realpath -e -- "${QEMU_BIN:-$root/models/gpu/qemu/prefix/bin/qemu-system-x86_64}")
parent=${WORKDIR:-$root/.cache}
mkdir -p -- "$parent"
work=$(mktemp -d -p "$parent" "nt-cowmap-$mode.XXXXXXXX")
work=$(realpath -- "$work")
echo "NT cowmap $mode: $work${media:+ (writes $media)}"
install -Dm0644 -- "$efi" "$work/esp/EFI/BOOT/BOOTX64.EFI"
install -m0600 -- "$OVMF_VARS" "$work/vars.fd"
log=$work/serial.log
: > "$log"

if [[ -x $root/tools/build/b ]]; then
    "$root/tools/build/b" vm hold --pid "$BASHPID" --kvm --weight 2 --mem "$mem" \
        --max "$((seconds + 300))" --tag "nt-cowmap $mode"
fi
[[ -e /tmp/vst-nt.lock ]] || : >> /tmp/vst-nt.lock
exec {lock}< /tmp/vst-nt.lock
flock -w 300 -E 3 "$lock" || { echo 'FAIL: /tmp/vst-nt.lock is busy' >&2; exit 3; }

# SIGTERM lets QEMU finish its disk requests. The serial pipe ends when it exits, and
# after 10 s it is killed. It also dies with this script, even if that is killed.
pid=
stop() {
    [[ -n $pid ]] || return 0
    kill -TERM "$pid" 2>/dev/null || :
    timeout 10 cat <&"$serial" >> "$log" || :
    kill -KILL "$pid" 2>/dev/null || :
    wait "$pid" 2>/dev/null || :
    pid=
}
trap stop EXIT
trap 'exit 130' INT
trap 'exit 143' TERM HUP
cd "$work"
exec {serial}< <(exec setpriv --pdeathsig KILL "$qemu" -machine q35,accel=kvm -cpu host -m "$mem" -smp 2 \
    -drive "if=pflash,unit=0,format=raw,readonly=on,file=${OVMF_CODE//,/,,}" \
    -drive if=pflash,unit=1,format=raw,file=vars.fd "${disks[@]}" \
    -drive format=raw,file=fat:rw:esp -display none -vga none \
    -device virtio-gpu-pci,xres=1920,yres=1080 -nic none -monitor none \
    -fw_cfg name=opt/fsc/theme,string=motif \
    -fw_cfg "name=opt/fsc/pager,file=${pages//,/,,}" \
    -fw_cfg name=opt/fsc/engine,string=1 -fw_cfg name=opt/fsc/engine-screen,string=1 \
    -fw_cfg name=opt/fsc/engine-print,string=RAW1 "${grant[@]}" \
    -serial stdio -no-reboot < /dev/null 2> qemu.err)
pid=$!

# Each read blocks until the guest prints a line, QEMU exits or the time is up.
app= exited=0 found=0 saved=0
verdict=
end=$((SECONDS + seconds))
while (( (left = end - SECONDS) > 0 )); do
    status=0
    IFS= read -r -t "$left" -u "$serial" line || status=$?
    line=${line//$'\r'/}
    [[ -z $line && $status != 0 ]] || printf '%s\n' "$line" >> "$log"
    if [[ $line =~ $bad ]]; then verdict="guest: $line"; break; fi
    if ((status > 128)); then break; fi
    if ((status)); then verdict='QEMU exited early'; break; fi

    if [[ -z $app && $line =~ $launch ]]; then
        app=${BASH_REMATCH[1]}
    elif [[ -n $app && $line == "[COMP-LOG] 10: Desktop: $app exited status 00000000" ]]; then
        exited=1
        [[ $mode != consumer ]] || { found=1; evidence=$line; }
    elif [[ -n $want && $line =~ $want ]]; then
        found=1 evidence=$line
    elif ((exited)) && [[ $line =~ $hives ]]; then
        saved=1
    elif [[ $line =~ $retired ]]; then
        # The hives are saved and every file client is gone. CowFs commits each
        # operation as it goes, so nothing is left to write.
        ((found && exited && saved)) || { verdict='the desktop retired too early'; break; }
        ((${#disks[@]} == 0)) || found=2
    fi
    if ((found == 2 || (found && ${#disks[@]} == 0))); then
        stop
        echo "PASS: NT cowmap $mode: $evidence ($log)"
        exit 0
    fi
done
[[ -n $verdict ]] || verdict="time is up after $seconds s"
verdict+=" (program=${app:-none} exited=$exited marker=$found hives=$saved)"
stop
tail -n 25 qemu.err "$log" >&2
echo "FAIL: NT cowmap $mode: $verdict ($log)" >&2
exit 1
