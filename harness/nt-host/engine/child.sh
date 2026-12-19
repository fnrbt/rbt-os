#!/usr/bin/env bash
set -euo pipefail
src=$1
(cd "$src" && sha256sum -c --quiet - <<'EOF'
b68d4b6bc8e42df44b00edb4b2f29a443da896322afd9958cb49d3cbbc4b308b  ps/process.c
3c7cdf3502a3c9d01888583cd0aa836f9c851718335383158d849f775508edde  mm/ARM3/wslist.cpp
EOF
)
# No NT-owned page tables to put on the trim list. Keep working-set
# initialization and linkage; the actual page tables belong to RBT.
sed '16c\#include <mm/ARM3/miarm.h>
380,400d' "$src/mm/ARM3/wslist.cpp" > wslist.cpp.new
sed '708c\    if (SectionObject) {\n        Status = PspMapSystemDll(Process, NULL, FALSE);\n        if (!NT_SUCCESS(Status)) goto CleanupWithRef;\n    }' "$src/ps/process.c" > process.c.new
# Preserve the startup routines and dispatcher lookup, replacing only
# mapping from a file with admission of the already-relocated image.
sed '158,159d;163,172c\    extern NTSTATUS NTAPI RbtMapImage(PEPROCESS, PVOID, PVOID *, PUNICODE_STRING, POBJECT_NAME_INFORMATION *);\n    Status = RbtMapImage(Process, PspSystemDllSection, &ImageBase, NULL, NULL);
511i\    extern VOID NTAPI RbtPhaseOne(PVOID);
516s/Phase1Initialization/RbtPhaseOne/' "$src/ps/psmgr.c" > psmgr.c.new
