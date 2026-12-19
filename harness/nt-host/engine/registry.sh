#!/usr/bin/env bash
set -euo pipefail
src=$1
(cd "$src" && sha256sum -c --quiet - <<'EOF'
e26eda153ae8b1b9ab4de9eae7942c1bd154dbe2b6b67355ae093ea859b40c05  config/cmsysini.c
80dd473f2a6be6d229ea4ea4cb460cda8077ba5c91d681340f686df9eaf7a7db  config/cmdelay.c
EOF
)
# Preserve CM through the locked master hive, Machine and User. No loader
# block, hardware detection, system volume or persistent hive authority.
sed '1773a\
    extern BOOLEAN NTAPI RbtMountHives(PSECURITY_DESCRIPTOR);\
    return RbtMountHives(SecurityDescriptor);
' "$src/config/cmsysini.c" > cmsysini.c.new

# A negative 64-bit timeout is relative; the upstream ULONG multiplication
# wraps to a positive 32-bit value and schedules against absolute time.
sed 's/IntervalInSeconds \* -10000000;/IntervalInSeconds * -10000000LL;/' \
    "$src/config/cmdelay.c" > cmdelay.c.new
