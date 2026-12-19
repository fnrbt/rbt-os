#!/usr/bin/env bash
# Real page-backed DMA buffers and rings, including allocation failure and page accounting.
exec "$(dirname "$0")/test_rbt_layer.sh" dev \
    'INIT_VALID 0 INIT_FREE 1 A 1 B 8192 C 1 D 100 ZERO_REUSED 1 E 20 F 74565 G 80 H 129 I 32 LAST_WORD 77 RECLAIMED 2 J 1 K 0 OOM_LEAK 0 FULL_VALID 0 FULL_LEAK 0'
