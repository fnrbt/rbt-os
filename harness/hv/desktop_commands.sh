#!/bin/busybox sh
case ${0##*/} in
    film) echo HV-DESKTOP-RECORD > /dev/ttyS0 ;;
    term)
        xterm -title 'Linux guest' -geometry 74x13+180+122 -bg '#132235' -fg '#e3f6ff' \
            -fn 7x14 -xrm 'XTerm*cursorBlink: false' \
            -xrm 'XTerm*color1: #ad3981' -xrm 'XTerm*color2: #25b767' \
            -xrm 'XTerm*color3: #d7aa38' -xrm 'XTerm*color4: #5c6ae1' \
            -xrm 'XTerm*color5: #9145bf' -e /bin/sh -i >/dev/null 2>&1 &
        pid=$!
        while ! desktop-capture --ready-second; do
            kill -0 "$pid" 2>/dev/null || exit 1
            sleep 1
        done
        echo HV-DESKTOP-TERM > /dev/ttyS0 ;;
    again) sync; reboot -f ;;
    finish) sync; halt -f ;;
    *) exit 2 ;;
esac
