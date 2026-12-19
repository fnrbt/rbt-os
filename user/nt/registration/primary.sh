#!/usr/bin/env bash
set -euo pipefail

mdev=$1/win32ss/gdi/eng/mdevobj.c
work=$2
pdev=$work/pdevobj.new

# Keep upstream MDEV allocation, insertion and ownership. Only substitute
# the source of the PDEV: the grant is the sole member, not a device name.
sed -n '55,161p' "$mdev" | sha256sum | grep -q '^4f88966fe036549b7cec7ffc019231070240bcb593f062ec8c2925ae8ab27d21 '
{
    sed '56s/^/static /;
         57s/MDEVOBJ_Create/MDEVOBJ_CreateInternal/;
         59s/pdm)/pdm, _In_opt_ PPDEVOBJ granted)/;
         85s/TRUE/!granted || iDevNum == 0/;
         87i\        if (granted)\
        {\
            ppdev = granted;\
            pGraphicsDevice = ppdev->pGraphicsDevice;\
            iDevNum++;\
        }\
        else\
        {
         87,118s/^    /        /;
         118a\        }
    ' "$mdev"
    cat <<'EOF'

PMDEVOBJ
MDEVOBJ_Create(PUNICODE_STRING pustrDeviceName, PDEVMODEW pdm)
{
    return MDEVOBJ_CreateInternal(pustrDeviceName, pdm, NULL);
}

PMDEVOBJ
RbtMdevCreateGranted(PPDEVOBJ granted)
{
    return MDEVOBJ_CreateInternal(NULL, NULL, granted);
}
EOF
} > "$work/mdevobj.new"

# Layer onto hosted.sh's existing PDEV binding. Check the unmodified
# display-settings body relative to its signature, not to the prior edits.
signature=$(grep -nFx 'PDEVOBJ_lChangeDisplaySettings(' "$pdev")
start=$((${signature%%:*} - 1))
sed -n "${start},$((start + 162))p" "$pdev" | sha256sum | grep -q '^9c3273798a0a8a7ee442166bd6d9eca95735b4c5f429dad8a2612d6f93c35c93 '
{
    sed -e "${start}i PMDEVOBJ RbtMdevCreateGranted(PPDEVOBJ granted);\n" \
        -e "${start}s/^LONG$/static LONG/" \
        -e "$((start + 1))s/PDEVOBJ_lChangeDisplaySettings/PDEVOBJ_lChangeDisplaySettingsInternal/" \
        -e "$((start + 6))s/bSearchClosestMode)/bSearchClosestMode, _In_opt_ PPDEVOBJ granted)/" \
        -e "$((start + 73))s/MDEVOBJ_Create(pustrDeviceName, pdm)/granted ? RbtMdevCreateGranted(granted) : MDEVOBJ_Create(pustrDeviceName, pdm)/" \
        "$pdev"
    cat <<'EOF'

LONG
PDEVOBJ_lChangeDisplaySettings(PUNICODE_STRING pustrDeviceName, PDEVMODEW RequestedMode,
                               PMDEVOBJ pmdevOld, PMDEVOBJ *ppmdevNew, BOOL bSearchClosestMode)
{
    return PDEVOBJ_lChangeDisplaySettingsInternal(pustrDeviceName, RequestedMode, pmdevOld,
                                                   ppmdevNew, bSearchClosestMode, NULL);
}

BOOL
RbtPdevPublishGranted(PPDEVOBJ granted)
{
    LONG result = DISP_CHANGE_FAILED;

    /* The upstream routine stores the MDEV before setting ppdevGlobal.
     * Keep DC lookups out until both writes have completed. */
    EngAcquireSemaphore(ghsemPDEV);
    if (!gpmdev)
        result = PDEVOBJ_lChangeDisplaySettingsInternal(NULL, NULL, NULL, &gpmdev, TRUE, granted);
    EngReleaseSemaphore(ghsemPDEV);
    return result == DISP_CHANGE_SUCCESSFUL;
}
EOF
} > "$work/pdevobj-primary.new"
mv "$work/pdevobj-primary.new" "$pdev"
