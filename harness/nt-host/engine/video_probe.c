#include <win32k.h>

typedef BOOLEAN (NTAPI *PAINT)(PVOID, ULONG);

static BOOLEAN NTAPI paint(PVOID context, ULONG color)
{
    SURFOBJ *surface = context;
    RECTL rect = {1, 1, surface->sizlBitmap.cx - 1, surface->sizlBitmap.cy - 1};
    return EngEraseSurface(surface, &rect, color) != FALSE;
}

/* Exercise the real discovery path before any USER client is started. Do
 * not initialize USER here: that is the subsystem server's responsibility. */
NTSTATUS NTAPI RbtProbeDisplay(ULONG width, ULONG height, ULONG color,
                               PDEVICE_OBJECT *adapter, PVOID *scanout, PAINT *draw, PVOID *context)
{
    NTSTATUS status = EngpUpdateGraphicsDeviceList();
    if (!NT_SUCCESS(status)) return status;
    PGRAPHICS_DEVICE device = EngpFindGraphicsDevice(NULL, 0);
    if (!device || !(device->StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) ||
        EngpFindGraphicsDevice(NULL, 1)) return STATUS_NO_SUCH_DEVICE;
    if (!LDEVOBJ_bBuildDevmodeList(device)) return STATUS_DRIVER_UNABLE_TO_LOAD;
    if (device->cDevModes != 1 || !device->pDevModeList) return STATUS_INVALID_DEVICE_STATE;
    PDEVMODEW mode = device->pDevModeList[0].pdm;
    if (!mode || mode->dmPelsWidth != width || mode->dmPelsHeight != height ||
        mode->dmBitsPerPel != 32 || mode->dmDisplayFrequency != 60) return STATUS_DATA_ERROR;
    /* Exercise the complete GDI display driver path, independent of USER.
     * This probe owns the DirectDraw session for its entire lifetime. */
    status = DxDdStartupDxGraphics(0, NULL, 0, NULL, NULL, PsGetCurrentProcess());
    if (!NT_SUCCESS(status)) return status;
    PPDEVOBJ pdev = PDEVOBJ_Create(device, mode, 0, LDEV_DEVICE_DISPLAY);
    if (!pdev || !pdev->pSurface) return STATUS_DEVICE_CONFIGURATION_ERROR;
    SURFOBJ *surface = &pdev->pSurface->SurfObj;
    if (surface->iBitmapFormat != BMF_32BPP || surface->lDelta != (LONG)(width * 4) ||
        surface->sizlBitmap.cx != (LONG)width || surface->sizlBitmap.cy != (LONG)height ||
        !surface->pvScan0 || surface->pvScan0 != surface->pvBits) return STATUS_INVALID_IMAGE_FORMAT;
    if (!paint(surface, color)) return STATUS_UNSUCCESSFUL;
    *draw = paint;
    *context = surface;
    *scanout = surface->pvScan0;
    *adapter = device->DeviceObject;
    ObReferenceObject(*adapter);
    return STATUS_SUCCESS;
}
