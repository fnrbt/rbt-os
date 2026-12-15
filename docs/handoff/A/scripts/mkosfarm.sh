#!/bin/bash
# Rebuild root/os: symlinks to the shared os/ plus the overlay's os files,
# and an os/files.txt with hda.fs + hda_test.fs after igc_test.fs.
A=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackA
S=/home/dave/Dev/fsc/os
R=$A/root/os
# top level: link every shared entry the farm lacks (new compiler files etc.)
for f in /home/dave/Dev/fsc/* /home/dave/Dev/fsc/.[!.]*; do
    b=$(basename "$f"); [ -e "$A/root/$b" ] || [ -L "$A/root/$b" ] || ln -s "$f" "$A/root/$b"
done
find "$A/root" -maxdepth 1 -xtype l -delete
rm -rf "$R"; mkdir -p "$R"
for f in "$S"/* "$S"/.[!.]*; do [ -e "$f" ] && ln -s "$f" "$R/$(basename "$f")"; done
for f in "$A"/overlay/os/*; do rm -f "$R/$(basename "$f")"; ln -s "$f" "$R/$(basename "$f")"; done
# files.txt + kernel.fs hook: exactly what the set's patch makes
"$A/mkospatch.sh" >/dev/null
for f in files.txt kernel.fs; do rm -f "$R/$f"; ln -s "$A/tmp/ospatch/os/$f" "$R/$f"; done
grep -c hda "$R/files.txt"
# fakegpu/ and fakegpu/multi/: link what the farm lacks (audio stays the overlay)
for d in fakegpu fakegpu/multi; do
    for f in /home/dave/Dev/fsc/$d/*; do
        b=$(basename "$f"); [ -e "$A/root/$d/$b" ] || [ -L "$A/root/$d/$b" ] || ln -s "$f" "$A/root/$d/$b"
    done
    find "$A/root/$d" -maxdepth 1 -xtype l -delete
done
