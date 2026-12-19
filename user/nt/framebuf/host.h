#ifndef RBT_FRAMEBUF_HOST_H
#define RBT_FRAMEBUF_HOST_H

#include <ntddk.h>
#include <ntddvdeo.h>

/* The composer grants a private, pinned, writable CPU mapping of its buffer.
 * The endpoint borrows it; no allocation, ownership transfer, or implicit lookup.
 * The owner serializes device I/O, producer writes and buffer publication. */
struct fb_grant {
    PVOID base;
    SIZE_T length;
    ULONG width, height, stride, refresh_hz, mode_index;
    ULONG bits_per_pixel, dac_bits; /* dac_bits applies only to indexed 8bpp. */
};

struct fb_aperture {
    VIDEO_MODE_INFORMATION mode;
    PVOID base;
    ULONG length;
    BOOLEAN active, mapped;
    VIDEO_CLUTDATA palette[256];
};

struct fb_frame {
    const VOID *base;
    ULONG length, width, height, stride, bits_per_pixel;
    ULONG red_mask, green_mask, blue_mask, dac_bits;
    const VIDEO_CLUTDATA *palette;
};

NTSTATUS fb_aperture_init(struct fb_aperture *, const struct fb_grant *);
/* A METHOD_BUFFERED video request: the input and output share one system buffer. */
NTSTATUS fb_aperture_control(struct fb_aperture *, ULONG code, PVOID buffer,
                            ULONG in_bytes, ULONG out_bytes, PULONG_PTR done);
BOOLEAN fb_aperture_frame(const struct fb_aperture *, struct fb_frame *);

/* Native integration: bind dispatch on a dedicated driver and create an
 * unnamed device. The caller holds a driver reference through creation and
 * calls IopReadyDeviceObjects before handing the actual device to this
 * Win32k instance as hDriver. The bridge supplies neither a PDEV nor an
 * HSURF and does not discover devices.
 *
 * Publish only after real DrvEnableSurface succeeds. Use a 32bpp BGRX grant
 * for RBT composition. If the producer continues to write that aperture,
 * snapshot it with writes quiesced into a free compositor buffer and present
 * its capability and stride on the private port. A direct present is valid
 * only if the producer leaves the buffer immutable until the compositor
 * drops its reference. The frame is metadata, not a capability or a fence.
 *
 * Finish upstream surface/PDEV teardown and drain I/O and Win32k references
 * before deleting the device. A failed DrvEnableSurface can omit UNMAP; the
 * grant stays pinned until both producer and compositor references are gone. */
VOID fb_device_init_driver(PDRIVER_OBJECT);
NTSTATUS fb_device_create(PDRIVER_OBJECT, const struct fb_grant *, PDEVICE_OBJECT *);
VOID fb_device_destroy(PDEVICE_OBJECT);
BOOLEAN fb_device_frame(PDEVICE_OBJECT, struct fb_frame *);

#endif
