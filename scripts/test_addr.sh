#!/usr/bin/env bash
# Typed addresses, raw memory, MMIO, overlays and units in a native RBT guest.
exec "$(dirname "$0")/test_rbt_layer.sh" addr \
    'A 1 B 4660 C 1500 D 32769 E 3 F 4660 G 1500 H 1600 I 4101 J 40 K 24 L 0 M 59 N 591751049 O 1 P 85001 Q 0 R 7 S 8 T 8 U 12290 V -2147483634 W 1 X 103 Y 192077 Z 12216 bits 90 ring 11'
