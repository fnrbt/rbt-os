#!/usr/bin/env bash
set -euo pipefail
src=$1
(cd "$src" && sha256sum -c --quiet - <<'HASH'
cc97d8dbf715ca23d68daf012cbc648d08e7978999763ed357fe707d06e0ae33  mm/ARM3/sysldr.c
HASH
)

# Preserve the stock name handling, module scan and lock cleanup. The packer
# has already mapped and bound the complete closure, so a miss never opens a
# file, and only a pending boot entry can report a successful first load.
sed -f - "$src/mm/ARM3/sysldr.c" > sysldr.c.new <<'SED'
/^MmLoadSystemImage(/,/^}$/ {
    /^            Status = STATUS_IMAGE_ALREADY_LOADED;$/c\
            /* Consume a pending activation while the loader lock is held. */\
            if (LdrEntry->LoadedImports == MM_SYSLDR_BOOT_LOADED &&\
                !(LdrEntry->Flags & LDRP_ENTRY_PROCESSED))\
            {\
                LdrEntry->Flags |= LDRP_ENTRY_PROCESSED;\
                Status = STATUS_SUCCESS;\
            }\
            else\
            {\
                Status = STATUS_IMAGE_ALREADY_LOADED;\
            }
    /^        \/\* It wasn't loaded, and we didn't have a previous attempt \*\/$/i\
        Status = STATUS_OBJECT_NAME_NOT_FOUND;\
        goto Quickie;
}
SED
