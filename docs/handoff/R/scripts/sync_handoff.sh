#!/bin/bash
# copy scratchpad/handoff -> docs/handoff (sets/ dirs made by sets2docs.py are kept), scrubbed
set -euo pipefail
H=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/handoff
D=/home/dave/Dev/fsc/docs/handoff
mkdir -p $D
rsync -a --exclude '__pycache__/' --exclude '*.pyc' --exclude 'main/memory/reference-mdai-host.md' \
      --exclude '*.swp' "$H/" "$D/"
find "$D" -type f -size +1M -printf 'BIG %s %p\n'
