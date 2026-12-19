#!/usr/bin/env bash
set -euo pipefail
[[ $# == 2 && $1 = /* && $2 = /* ]] || { echo 'usage: imagemap.sh PINNED_SRC ABSOLUTE_OUTPUT' >&2; exit 2; }

marea=$1/ntoskrnl/mm/marea.c
sed -n '232,322p' "$marea" | sha256sum | grep -q '^fb6cb193ce69451bc84bdb28d768e1b8d1a07e4dcb296e99d27cfa0b3d3900cc '
# The mirror's pages are owned by the grant, not by ReactOS MM. Still remove
# the native VAD and free the memory area on rollback or ordinary unmap.
sed '236a\extern BOOLEAN NTAPI RbtIsImageMirror(PMEMORY_AREA Area);
     264,266d;
     283i\        if (!RbtIsImageMirror(MemoryArea))\
        {\
            ULONG_PTR Address;\
            PVOID EndAddress;
     283,312s/^./    &/;
     312a\        }
' "$marea" > "$2/marea.new"

# section.new already contains the other hosted section edits. Match the
# pinned blocks relative to their function names rather than fixed offsets.
section=$2/section.new
segment=$(grep -nFx 'MmMapViewOfSegment(' "$section"); segment=${segment%%:*}
image=$(grep -nFx 'MmMapViewOfSection(' "$section"); image=${image%%:*}
sed -n "$((segment - 1)),$((segment + 8))p;$((segment + 45)),$((segment + 77))p;$((image + 119)),$((image + 149))p" "$section" |
    sha256sum | grep -q '^c8689c7d0443183268bddeba819cc8f0165ccca0b544a739c041c6cf91db4d0a '

# A failed region allocation must not publish a half-initialized mirror VAD.
# The native unmap helper owns its segment lock, including during rollback.
sed -i -e "$((segment - 1))i\extern BOOLEAN NTAPI RbtIsImageMirror(PMEMORY_AREA Area);" \
    -e "$((segment + 62))d" \
    -e "$((segment + 72))a\\
    if (!MArea->SectionData.RegionListHead.Flink && RbtIsImageMirror(MArea))\\
    {\\
        MmFreeMemoryArea(AddressSpace, MArea, NULL, NULL);\\
        return STATUS_NO_MEMORY;\\
    }\\
    InterlockedIncrement64(Segment->ReferenceCount);" \
    -e "$((image + 144))d; $((image + 146))d" "$section"
