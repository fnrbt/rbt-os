#include <win32k.h>

BOOL RbtPdevPublishGranted(PPDEVOBJ granted);

int NTAPI
RbtPublishDisplay(PPDEVOBJ granted)
{
    PPDEVOBJ primary;
    BOOL matches;

    if (!granted || !RbtPdevPublishGranted(granted))
        return FALSE;

    /* GreOpenDCW uses this lookup with a NULL display name. The MDEV owns
     * a reference independently of the temporary lookup reference. */
    primary = EngpGetPDEV(NULL);
    matches = primary == granted;
    if (primary)
        PDEVOBJ_vRelease(primary);
    return matches;
}
