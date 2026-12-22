#!/usr/bin/env bash
# Forbid literal host paths to guest-side files (OVMF images, linux-firmware,
# kernel modules) in harness and scripts: they must come from the pinned
# snapshot via scripts/hostfiles.sh (OVMF_CODE, OVMF_VARS, OVMF_FD, FW_DIR,
# MOD_DIR), or a distro update on the host -- or a different pool host --
# silently changes a verdict.  Guest-side paths inside the guest (initrd init
# scripts) are fine when they are not at the start of a word: "$W/lib/firmware".
# A line that must keep one ends with  # hostpath-ok: REASON
set -u
ROOT="${1:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)}"
cd "$ROOT" || exit 2
bad=$(grep -rnE "(^|[[:space:]\"'=(:-])(/usr/share/OVMF|/usr/share/ovmf|/lib/firmware|/lib/modules)" \
        --include='*.sh' --include='*.py' --include='*.bash' \
        scripts harness models/gpu/harness models/gpu/multi models/gpu/qemu/test fakenic fakehid fakewifi fakeaudio fakefch \
        models/*/harness models/*/multi os 2>/dev/null \
      | grep -v '/runs/' | grep -v '^scripts/hostfiles\.sh:' | grep -v '^scripts/lint_hostpaths\.sh:' \
      | grep -vE '^[^:]+:[0-9]+:[[:space:]]*#' | grep -v 'hostpath-ok:' | sort -u)
if [[ -n "$bad" ]]; then
    echo "$bad"
    echo "FAIL: literal host OVMF/firmware/module paths (use scripts/hostfiles.sh: \$OVMF_CODE \$OVMF_VARS \$OVMF_FD \$FW_DIR \$MOD_DIR)"
    exit 1
fi
echo "PASS: no literal host OVMF/firmware/module paths"
