#!/bin/sh
# xhci-kbd (guest): the QEMU USB keyboard shows up as an input device with
# an evdev node.
n=0
while [ $n -lt 30 ]; do
    for i in /sys/class/input/input*; do
        [ -r "$i/name" ] || continue
        case "$(cat $i/name)" in *Keyboard*)
            ev=$(ls -d $i/event* 2>/dev/null | head -n1)
            if [ -n "$ev" ] && [ -c /dev/input/$(basename $ev) ]; then
                echo "MULTI-KBD OK '$(cat $i/name)' /dev/input/$(basename $ev) after ${n}s"; exit 0
            fi ;;
        esac
    done
    sleep 1; n=$((n + 1))
done
echo "MULTI-KBD FAIL no keyboard input device after ${n}s"
ls /sys/class/input/ 2>/dev/null
exit 1
