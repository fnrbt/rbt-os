/* Boot a directly supplied display driver. The graphics device belongs to
 * this engine until its root retires, along with the pinned aperture. */
#include <win32k.h>

PPDEVOBJ RbtCreatePdev(PGRAPHICS_DEVICE, PDEVMODEW, ULONG, ULONG, PFN_DrvEnableDriver);
int NTAPI RbtPublishDisplay(PPDEVOBJ);

BOOLEAN NTAPI
RbtEnableSurface(PDEVICE_OBJECT device, PFN_DrvEnableDriver enable, PVOID base, SIZE_T bytes,
                 ULONG identity)
{
    static GRAPHICS_DEVICE graphics;
    DEVMODEW mode = {0};
    PPDEVOBJ pdev;
    SURFOBJ *surface;
    ULONG i;
    static const ULONG bars[] = {0xffffff, 0xffff00, 0x00ffff, 0x00ff00,
                                 0xff00ff, 0xff0000, 0x0000ff, 0x000000};
    if (!device || !enable || !base || bytes != 640 * 480 * 4 || graphics.DeviceObject)
        return FALSE;
    graphics.DeviceObject = device;
    graphics.pwszDescription = L"RBT display";
    mode.dmSize = sizeof(mode);
    mode.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_BITSPERPEL | DM_DISPLAYFREQUENCY;
    mode.dmPelsWidth = 640;
    mode.dmPelsHeight = 480;
    mode.dmBitsPerPel = 32;
    mode.dmDisplayFrequency = 60;
    pdev = RbtCreatePdev(&graphics, &mode, 0, LDEV_DEVICE_DISPLAY, enable);
    if (!pdev || !pdev->dhpdev || !pdev->pSurface || !pdev->ppalSurf)
        return FALSE;
    surface = &pdev->pSurface->SurfObj;
    if (surface->hdev != (HDEV)pdev || surface->dhpdev != pdev->dhpdev ||
        surface->pvScan0 != base || surface->pvBits != base || surface->lDelta != 2560 ||
        surface->sizlBitmap.cx != 640 || surface->sizlBitmap.cy != 480 ||
        surface->iBitmapFormat != BMF_32BPP || surface->cjBits != bytes)
        return FALSE;

    if (!RbtPublishDisplay(pdev))
        return FALSE;

    /* A scanout test, not a desktop. Both patterns use only Win32k primitives. */
    for (i = 0; i < RTL_NUMBER_OF(bars); ++i)
    {
        RECTL area = {i * 80, 0, (i + 1) * 80, 480};
        ULONG color = bars[identity == 1 ? i : 7 - i];
        const volatile ULONG *pixels = base;
        if (!EngEraseSurface(surface, &area, color) ||
            pixels[i * 80] != color || pixels[479 * 640 + i * 80 + 79] != color)
            return FALSE;
    }
    return TRUE;
}
