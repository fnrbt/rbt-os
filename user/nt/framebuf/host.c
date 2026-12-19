#include "host.h"

NTSTATUS fb_aperture_init(struct fb_aperture *fb, const struct fb_grant *grant)
{
    const ULONG depth = grant->bits_per_pixel;
    const BOOLEAN indexed = depth == 8;
    if (depth != 8 && depth != 16 && depth != 24 && depth != 32)
        return STATUS_NOT_SUPPORTED;

    const ULONGLONG bytes = (ULONGLONG)grant->stride * grant->height;
    if (!grant->base || ((ULONG_PTR)grant->base & 3) || !grant->width || !grant->height ||
        !grant->refresh_hz || (grant->stride & 3) ||
        (ULONGLONG)grant->width * (depth / 8) > grant->stride ||
        bytes > MAXLONG || bytes > grant->length ||
        (ULONG_PTR)grant->base > MAXULONG_PTR - bytes ||
        (grant->mode_index & (VIDEO_MODE_MAP_MEM_LINEAR | VIDEO_MODE_NO_ZERO_MEMORY)) ||
        (indexed && (grant->dac_bits == 0 || grant->dac_bits > 8)))
        return STATUS_INVALID_PARAMETER;

    const ULONG channels = indexed ? grant->dac_bits : depth == 16 ? 5 : 8;
    fb->mode = (VIDEO_MODE_INFORMATION){
        .Length = sizeof(fb->mode), .ModeIndex = grant->mode_index,
        .VisScreenWidth = grant->width, .VisScreenHeight = grant->height,
        .ScreenStride = grant->stride, .NumberOfPlanes = 1,
        .BitsPerPlane = depth, .Frequency = grant->refresh_hz,
        .NumberRedBits = channels, .NumberGreenBits = depth == 16 ? 6 : channels,
        .NumberBlueBits = channels,
        .RedMask = indexed ? 0 : depth == 16 ? 0xf800 : 0x00ff0000,
        .GreenMask = indexed ? 0 : depth == 16 ? 0x07e0 : 0x0000ff00,
        .BlueMask = indexed ? 0 : depth == 16 ? 0x001f : 0x000000ff,
        .AttributeFlags = VIDEO_MODE_COLOR | VIDEO_MODE_GRAPHICS | VIDEO_MODE_LINEAR |
                          VIDEO_MODE_NO_OFF_SCREEN |
                          (indexed ? VIDEO_MODE_PALETTE_DRIVEN | VIDEO_MODE_MANAGED_PALETTE : 0),
        .VideoMemoryBitmapWidth = grant->width, .VideoMemoryBitmapHeight = grant->height,
    };
    fb->base = grant->base;
    fb->length = (ULONG)bytes;
    fb->active = fb->mapped = FALSE;
    if (indexed)
        RtlZeroMemory(fb->palette, sizeof(fb->palette));
    return STATUS_SUCCESS;
}

NTSTATUS fb_aperture_control(struct fb_aperture *fb, ULONG code, PVOID buffer,
                            ULONG in_bytes, ULONG out_bytes, PULONG_PTR done)
{
    *done = 0;
    switch (code) {
    case IOCTL_VIDEO_QUERY_NUM_AVAIL_MODES:
        if (out_bytes < sizeof(VIDEO_NUM_MODES))
            return STATUS_BUFFER_TOO_SMALL;
        *(VIDEO_NUM_MODES *)buffer = (VIDEO_NUM_MODES){1, sizeof(fb->mode)};
        *done = sizeof(VIDEO_NUM_MODES);
        return STATUS_SUCCESS;
    case IOCTL_VIDEO_QUERY_CURRENT_MODE:
        if (!fb->active)
            return STATUS_DEVICE_NOT_READY;
        /* fall through */
    case IOCTL_VIDEO_QUERY_AVAIL_MODES:
        if (out_bytes < sizeof(fb->mode))
            return STATUS_BUFFER_TOO_SMALL;
        *(VIDEO_MODE_INFORMATION *)buffer = fb->mode;
        *done = sizeof(fb->mode);
        return STATUS_SUCCESS;
    case IOCTL_VIDEO_SET_CURRENT_MODE:
        if (in_bytes < sizeof(VIDEO_MODE))
            return STATUS_BUFFER_TOO_SMALL;
        if ((((const VIDEO_MODE *)buffer)->RequestedMode &
             ~(VIDEO_MODE_MAP_MEM_LINEAR | VIDEO_MODE_NO_ZERO_MEMORY)) != fb->mode.ModeIndex)
            return STATUS_INVALID_PARAMETER;
        fb->active = TRUE;
        return STATUS_SUCCESS;
    case IOCTL_VIDEO_RESET_DEVICE:
        fb->active = FALSE;
        return STATUS_SUCCESS;
    case IOCTL_VIDEO_MAP_VIDEO_MEMORY: {
        if (in_bytes < sizeof(VIDEO_MEMORY) || out_bytes < sizeof(VIDEO_MEMORY_INFORMATION))
            return STATUS_BUFFER_TOO_SMALL;
        if (((const VIDEO_MEMORY *)buffer)->RequestedVirtualAddress)
            return STATUS_INVALID_PARAMETER;
        if (!fb->active)
            return STATUS_DEVICE_NOT_READY;
        if (fb->mapped)
            return STATUS_DEVICE_BUSY;
        VIDEO_MEMORY_INFORMATION *info = buffer;
        RtlZeroMemory(info, sizeof(*info));
        info->VideoRamBase = info->FrameBufferBase = fb->base;
        info->VideoRamLength = info->FrameBufferLength = fb->length;
        *done = sizeof(*info);
        fb->mapped = TRUE;
        return STATUS_SUCCESS;
    }
    case IOCTL_VIDEO_UNMAP_VIDEO_MEMORY:
        if (in_bytes < sizeof(VIDEO_MEMORY))
            return STATUS_BUFFER_TOO_SMALL;
        if (!fb->mapped || ((const VIDEO_MEMORY *)buffer)->RequestedVirtualAddress != fb->base)
            return STATUS_INVALID_PARAMETER;
        fb->mapped = FALSE;
        return STATUS_SUCCESS;
    case IOCTL_VIDEO_SET_COLOR_REGISTERS: {
        const SIZE_T header = FIELD_OFFSET(VIDEO_CLUT, LookupTable);
        if (in_bytes < header)
            return STATUS_BUFFER_TOO_SMALL;
        const VIDEO_CLUT *clut = buffer;
        const ULONG first = clut->FirstEntry, count = clut->NumEntries;
        if (fb->mode.BitsPerPlane != 8 || first + count > RTL_NUMBER_OF(fb->palette))
            return STATUS_INVALID_PARAMETER;
        if (!fb->active)
            return STATUS_DEVICE_NOT_READY;
        const SIZE_T size = count * sizeof(VIDEO_CLUTDATA);
        if (size > in_bytes - header)
            return STATUS_BUFFER_TOO_SMALL;
        RtlCopyMemory(fb->palette + first, (const UCHAR *)buffer + header, size);
        return STATUS_SUCCESS;
    }
    default:
        return STATUS_INVALID_DEVICE_REQUEST;
    }
}

BOOLEAN fb_aperture_frame(const struct fb_aperture *fb, struct fb_frame *frame)
{
    if (!fb->active || !fb->mapped)
        return FALSE;
    const VIDEO_MODE_INFORMATION *mode = &fb->mode;
    const BOOLEAN indexed = mode->BitsPerPlane == 8;
    *frame = (struct fb_frame){
        .base = fb->base, .length = fb->length,
        .width = mode->VisScreenWidth, .height = mode->VisScreenHeight,
        .stride = mode->ScreenStride, .bits_per_pixel = mode->BitsPerPlane,
        .red_mask = mode->RedMask, .green_mask = mode->GreenMask, .blue_mask = mode->BlueMask,
        .dac_bits = indexed ? mode->NumberRedBits : 0, .palette = indexed ? fb->palette : NULL,
    };
    return TRUE;
}
