#!/usr/bin/env bash
# Native clock, deadlines, spin waits, conversions and pre-calibration diagnostic.
exec "$(dirname "$0")/test_rbt_layer.sh" time \
    'I 1 J 1 K 1 NEVER 1 TICKS 1 A 1 B 0 C 1 D 1 E 0 F 100 G 12 H 1 NOW_MS 1 WRAP 1 ORDER 1 STORAGE 1 ZERO 1'
