#!/usr/bin/env bash
# Native register accessors, wait results, extended capabilities and BDF packing.
exec "$(dirname "$0")/test_rbt_layer.sh" hw \
    'A 305419896 B 21 C 1 D 4106 E 305419896 F 1 G 1 H 1 I 72 J 30175'
