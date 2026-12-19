#include "host.h"
#include <windef.h>
#include <wingdi.h>
#include <winddi.h>

#define CHECK(condition) do { if (!(condition)) return __LINE__; } while (0)

static int driver(PFN_DrvEnableDriver enable)
{
    DRVENABLEDATA data = {0};
    CHECK(!enable(DDI_DRIVER_VERSION_NT5_01, sizeof(data) - 1, &data));
    CHECK(enable(DDI_DRIVER_VERSION_NT5_01, sizeof(data), &data));
    CHECK(data.iDriverVersion == DDI_DRIVER_VERSION_NT5);
    PFN_DrvGetModes modes = NULL;
    PFN_DrvSetPalette palette = NULL;
    ULONG lifecycle = 0;
    for (ULONG i = 0; i < data.c; ++i) {
        const DRVFN fn = data.pdrvfn[i];
        switch (fn.iFunc) {
        case INDEX_DrvEnablePDEV:     lifecycle |= 1; break;
        case INDEX_DrvCompletePDEV:   lifecycle |= 2; break;
        case INDEX_DrvDisablePDEV:    lifecycle |= 4; break;
        case INDEX_DrvEnableSurface:  lifecycle |= 8; break;
        case INDEX_DrvDisableSurface: lifecycle |= 16; break;
        case INDEX_DrvAssertMode:     lifecycle |= 32; break;
        case INDEX_DrvGetModes:       modes = (PFN_DrvGetModes)(void (*)(void))fn.pfn; break;
        case INDEX_DrvSetPalette:     palette = (PFN_DrvSetPalette)(void (*)(void))fn.pfn; break;
        }
    }
    CHECK(lifecycle == 63 && modes && palette);
    /* Exercise the real EngDeviceIoControl invalid-device path, not a fake PDEV
     * or an invented device object. Valid devices require the native executive. */
    CHECK(modes(NULL, 0, NULL) == 0);
    CHECK(!palette(NULL, NULL, 0, 0, 0));
    return 0;
}

static int aperture(ULONG *producer, const ULONG *consumer, ULONG *other)
{
    struct fb_grant grant = {producer, 64, 3, 2, 16, 60, 7, 32, 0};
    struct fb_aperture a, b;
    union {
        VIDEO_MODE req_mode;
        VIDEO_NUM_MODES count;
        VIDEO_MODE_INFORMATION mode;
        VIDEO_MEMORY req_map;
        VIDEO_MEMORY_INFORMATION map;
    } io;
    ULONG_PTR done;
    struct fb_frame frame;

    grant.length = 31;
    CHECK(fb_aperture_init(&a, &grant) == STATUS_INVALID_PARAMETER);
    grant.length = 64;
    grant.width = MAXULONG;
    CHECK(fb_aperture_init(&a, &grant) == STATUS_INVALID_PARAMETER);
    grant.width = 3;
    CHECK(fb_aperture_init(&a, &grant) == STATUS_SUCCESS);
    grant.base = other;
    grant.mode_index = 9;
    CHECK(fb_aperture_init(&b, &grant) == STATUS_SUCCESS);

#define CONTROL(device, command, in, out) \
    fb_aperture_control(&(device), IOCTL_VIDEO_##command, &io, (in), (out), &done)
    CHECK(CONTROL(a, QUERY_NUM_AVAIL_MODES, 0, sizeof(io.count)) == STATUS_SUCCESS);
    CHECK(done == sizeof(io.count) && io.count.NumModes == 1 &&
          io.count.ModeInformationLength == sizeof(io.mode));
    CHECK(CONTROL(a, QUERY_AVAIL_MODES, 0, sizeof(io.mode)) == STATUS_SUCCESS);
    CHECK(done == sizeof(io.mode) && io.mode.ModeIndex == 7 && io.mode.VisScreenWidth == 3 &&
          io.mode.VisScreenHeight == 2 && io.mode.ScreenStride == 16 &&
          io.mode.NumberOfPlanes == 1 && io.mode.BitsPerPlane == 32 && io.mode.Frequency == 60);

    io.req_map.RequestedVirtualAddress = NULL;
    CHECK(CONTROL(a, MAP_VIDEO_MEMORY, sizeof(io.req_map), sizeof(io.map)) == STATUS_DEVICE_NOT_READY);
    CHECK(!fb_aperture_frame(&a, &frame));
    io.req_mode.RequestedMode = 9;
    CHECK(CONTROL(a, SET_CURRENT_MODE, sizeof(io.req_mode), 0) == STATUS_INVALID_PARAMETER);
    CHECK(CONTROL(b, SET_CURRENT_MODE, sizeof(io.req_mode), 0) == STATUS_SUCCESS);
    io.req_map.RequestedVirtualAddress = NULL;
    CHECK(CONTROL(b, MAP_VIDEO_MEMORY, sizeof(io.req_map), sizeof(io.map)) == STATUS_SUCCESS);
    CHECK(io.map.FrameBufferBase == other);
    io.req_mode.RequestedMode = 7;
    CHECK(CONTROL(a, SET_CURRENT_MODE, sizeof(io.req_mode), 0) == STATUS_SUCCESS);
    io.req_map.RequestedVirtualAddress = other;
    CHECK(CONTROL(a, MAP_VIDEO_MEMORY, sizeof(io.req_map), sizeof(io.map)) == STATUS_INVALID_PARAMETER);
    io.req_map.RequestedVirtualAddress = NULL;
    CHECK(CONTROL(a, MAP_VIDEO_MEMORY, sizeof(io.req_map), sizeof(io.map) - 1) == STATUS_BUFFER_TOO_SMALL);
    CHECK(done == 0 && !fb_aperture_frame(&a, &frame));
    CHECK(CONTROL(a, MAP_VIDEO_MEMORY, sizeof(io.req_map), sizeof(io.map)) == STATUS_SUCCESS);
    CHECK(done == sizeof(io.map) && io.map.VideoRamBase == producer && io.map.VideoRamLength == 32 &&
          io.map.FrameBufferBase == producer && io.map.FrameBufferLength == 32);
    ULONG *mapped = io.map.FrameBufferBase;
    io.req_map.RequestedVirtualAddress = NULL;
    CHECK(CONTROL(a, MAP_VIDEO_MEMORY, sizeof(io.req_map), sizeof(io.map)) == STATUS_DEVICE_BUSY);
    CHECK(fb_aperture_frame(&a, &frame));
    CHECK(frame.base == producer && frame.length == 32 && frame.width == 3 && frame.height == 2 &&
          frame.stride == 16 && frame.bits_per_pixel == 32 && !frame.palette &&
          frame.red_mask == 0x00ff0000 && frame.green_mask == 0x0000ff00 && frame.blue_mask == 0x000000ff);
    /* A mapped byte reaches the distinct reader alias, never another grant. */
    *mapped = 0x00551723;
    CHECK(consumer[0] == 0x00551723 && other[0] == 0);
    io.req_map.RequestedVirtualAddress = producer;
    CHECK(CONTROL(b, UNMAP_VIDEO_MEMORY, sizeof(io.req_map), 0) == STATUS_INVALID_PARAMETER);
    CHECK(CONTROL(a, RESET_DEVICE, 0, 0) == STATUS_SUCCESS && !fb_aperture_frame(&a, &frame));
    io.req_mode.RequestedMode = 7;
    CHECK(CONTROL(a, SET_CURRENT_MODE, sizeof(io.req_mode), 0) == STATUS_SUCCESS);
    CHECK(fb_aperture_frame(&a, &frame) && frame.base == producer && consumer[0] == 0x00551723);
    io.req_map.RequestedVirtualAddress = producer;
    CHECK(CONTROL(a, UNMAP_VIDEO_MEMORY, sizeof(io.req_map), 0) == STATUS_SUCCESS);
    CHECK(!fb_aperture_frame(&a, &frame) && fb_aperture_frame(&b, &frame) && frame.base == other);
    io.req_map.RequestedVirtualAddress = other;
    CHECK(CONTROL(b, UNMAP_VIDEO_MEMORY, sizeof(io.req_map), 0) == STATUS_SUCCESS);
#undef CONTROL
    return 0;
}

static int indexed(PVOID buffer)
{
    const struct fb_grant grant = {buffer, 32, 3, 2, 4, 60, 0, 8, 6};
    struct fb_aperture fb;
    ULONG_PTR done;
    VIDEO_MODE mode = {0};
    VIDEO_MEMORY_INFORMATION memory = {0};
    VIDEO_CLUT clut = {.NumEntries = 1, .FirstEntry = 255,
                       .LookupTable = {{.RgbArray = {63, 33, 5, 0}}}};
    struct fb_frame frame;
    CHECK(fb_aperture_init(&fb, &grant) == STATUS_SUCCESS);
    CHECK(fb_aperture_control(&fb, IOCTL_VIDEO_SET_CURRENT_MODE,
                              &mode, sizeof(mode), 0, &done) == STATUS_SUCCESS);
    CHECK(fb_aperture_control(&fb, IOCTL_VIDEO_MAP_VIDEO_MEMORY,
                              &memory, sizeof(VIDEO_MEMORY), sizeof(memory), &done) == STATUS_SUCCESS);
    CHECK(fb_aperture_control(&fb, IOCTL_VIDEO_SET_COLOR_REGISTERS,
                              &clut, sizeof(clut), 0, &done) == STATUS_SUCCESS);
    CHECK(fb_aperture_frame(&fb, &frame) && frame.dac_bits == 6 && frame.length == 8);
    CHECK(frame.palette[255].Red == 63 && frame.palette[255].Green == 33 && frame.palette[255].Blue == 5);
    clut.NumEntries = 2;
    CHECK(fb_aperture_control(&fb, IOCTL_VIDEO_SET_COLOR_REGISTERS,
                              &clut, sizeof(clut), 0, &done) == STATUS_INVALID_PARAMETER);
    return 0;
}

int framebuf_test(PFN_DrvEnableDriver enable, ULONG *producer, const ULONG *consumer, ULONG *other)
{
    int rc = driver(enable);
    if (!rc)
        rc = aperture(producer, consumer, other);
    return rc ? rc : indexed(other);
}
