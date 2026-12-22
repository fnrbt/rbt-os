# fakehid EC guest side (busybox sh). Prints the lines ec_verdict.py reads.
for a in /sys/bus/acpi/devices/*; do
    case "$(cat $a/hid 2>/dev/null)" in
        PNP0C09|PNP0C0A|PNP0C0C|PNP0C0D|ACPI0003|LNXVIDEO|INT33D5)
            drv=$(basename "$(readlink "$a/physical_node/driver" 2>/dev/null || readlink "$a/driver" 2>/dev/null)" 2>/dev/null)
            echo "[ecmon] acpi $(basename $a) hid=$(cat $a/hid) path=$(cat $a/path) status=$(cat $a/status 2>/dev/null) driver=$drv" ;;
    esac
done
/bin/ecmon 90
for f in /sys/firmware/acpi/interrupts/gpe[0-9A-F][0-9A-F] /sys/firmware/acpi/interrupts/sci; do
    set -- $(cat $f 2>/dev/null)
    [ -n "$1" ] && [ "$1" != 0 ] && echo "[ecmon] irq $(basename $f) $*"
done
