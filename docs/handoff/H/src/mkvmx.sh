#!/bin/bash
# regenerate ov/os/vmx.fs from src/ + stubs
H=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackH
cd $H && TMPDIR=$H/out ov/scripts/hv_stubs.sh > out/stubs.fs && cat src/vmx_head.fs out/stubs.fs src/vmx_body.fs > ov/os/vmx.fs
