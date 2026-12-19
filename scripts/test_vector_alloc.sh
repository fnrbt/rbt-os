#!/usr/bin/env bash
# Native interrupt-vector allocation across the full available range.
exec "$(dirname "$0")/test_rbt_layer.sh" vector_alloc \
    'A 0 B 239 C 4 D 160 E 1'
