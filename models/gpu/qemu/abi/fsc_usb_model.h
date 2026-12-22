/*
 * fsc_usb_model.h -- USB device model ABI for the QEMU `fsc-usb-model`
 * device (track W, sibling of fsc_pci_model.h; own version number).
 *
 * FSC_USB_MODEL_ABI 1 (2026-12-14, track W).
 *
 * A USB model .so exports the life-cycle entry points of fakegpu_model.h
 * (fakegpu_abi_version, create, destroy, reset, start, stop, on_timer,
 * passed), optionally fakegpu_attach_host_ext / fakegpu_control (log,
 * instance id, ctl -- see fsc_pci_model.h), and the fsc_usb_* exports below.
 * The PCI identity / BAR / config exports are not looked up.
 *
 *   -device fsc-usb-model,id=cam0,model=X.so[,args=..][,log=..][,bus=xhci.0]
 *           [,port=N][,pcap=FILE][,isolate=..]
 *
 * The device is a USBDevice: it plugs into any QEMU USB bus (qemu-xhci,
 * ich9-usb-ehci1/uhci companions, usb-hub), at a chosen root port with
 * port=N, and can be hot-plugged (device_add/device_del) like any USB
 * device.  The model owns the wire protocol: EVERY control request on EP0
 * (standard, class and vendor; GET_DESCRIPTOR included) goes to
 * fsc_usb_control.  The host only keeps QEMU's own bookkeeping in step with
 * what the model accepted:
 *   SET_ADDRESS                 -> dev->addr (the model sees the request too);
 *   SET_CONFIGURATION / SET_INTERFACE (success) -> QEMU's endpoint table
 *       (type, interface, wMaxPacketSize incl. HS mult) is rebuilt from the
 *       configuration descriptor that fsc_usb_config_desc returns, for the
 *       current alternate setting of every interface;
 *   SET/CLEAR_FEATURE(DEVICE_REMOTE_WAKEUP) -> dev->remote_wakeup.
 *
 * Threading / record-replay: every entry point runs with the BQL held, from
 * QEMU's main loop or a vCPU thread; the model has no threads of its own and
 * its outputs depend only on its inputs (calls, args, clock_now_ns).  The
 * host callbacks below never re-enter the model: wakeup/attach requests made
 * from inside a model call are queued and executed from a replay bottom half
 * (replay_bh_schedule_event) after the call returns.
 */
#ifndef FSC_USB_MODEL_H
#define FSC_USB_MODEL_H

#include <stdint.h>

#define FSC_USB_MODEL_ABI 1

/* speeds (QEMU's USB_SPEED_* numbering) and masks */
#define FSC_USB_SPEED_LOW   0
#define FSC_USB_SPEED_FULL  1
#define FSC_USB_SPEED_HIGH  2
#define FSC_USB_SPEED_SUPER 3
#define FSC_USB_SPEED_MASK(s) (1u << (s))

/* return codes of fsc_usb_control / fsc_usb_data */
#define FSC_USB_STALL  (-1)    /* protocol / functional stall (EP halt)    */
#define FSC_USB_NAK    (-2)    /* no data now (bulk/interrupt only); the
                                  model calls usb->wakeup(ep) when it has  */
#define FSC_USB_BABBLE (-3)    /* device sent more than the host asked for */
#define FSC_USB_IOERR  (-4)    /* transaction error (CRC/timeout on wire)  */

typedef struct fsc_usb_info {
    uint32_t size;          /* in: sizeof as the host knows it            */
    uint32_t abi;           /* out: FSC_USB_MODEL_ABI                      */
    uint32_t speedmask;     /* out: FSC_USB_SPEED_MASK(..) | ...           */
    uint32_t flags;         /* out: reserved, 0                            */
    char     product[32];   /* out: QEMU "info usb" name, NUL-terminated   */
} fsc_usb_info;

/* Required.  Called once after fakegpu_create (and attach_host_ext). */
int  fsc_usb_get_info(void *m, fsc_usb_info *out);          /* 1 = ok */

/*
 * Host services for the model (passed once, right after fsc_usb_get_info;
 * valid until fakegpu_destroy).  Fields grow only at the end; check size.
 */
typedef struct fsc_usb_host {
    uint32_t size;
    uint32_t reserved0;
    void    *opaque;
    /* IN data is ready on an endpoint that NAKed (ep = address incl. 0x80);
     * the host controller retries its pending transfer.  Deferred. */
    void   (*wakeup)(void *opaque, int ep);
    /* plug (1) / unplug (0) the cable: the port sees a connect / disconnect
     * (the QEMU device stays).  Deferred; calls fsc_usb_attached after. */
    void   (*set_attached)(void *opaque, int attached);
    /* 1 = attached to a port now */
    int    (*attached)(void *opaque);
    /* negotiated bus speed (FSC_USB_SPEED_*), -1 when detached */
    int    (*speed)(void *opaque);
    /* signal remote wakeup to a suspended port (no-op unless the host has
     * enabled DEVICE_REMOTE_WAKEUP).  Deferred. */
    void   (*remote_wakeup)(void *opaque);
    /* current USB (micro)frame from the host controller's view, in 125 us
     * units of the virtual clock (clock_now_ns / 125000) */
    int64_t (*uframe)(void *opaque);
} fsc_usb_host;
void fsc_usb_attach_host(void *m, const fsc_usb_host *h);   /* required */

/*
 * Control transfer on EP0, called once per request:
 *   device-to-host: at the SETUP stage, data = buffer of len = wLength
 *     bytes to fill; return the number of bytes (<= wLength) or an error;
 *   host-to-device: after the whole OUT data stage arrived, data holds
 *     len = wLength bytes; return 0 (or >= 0) to ACK the status stage.
 * setup is the raw 8-byte SETUP packet (bmRequestType, bRequest, wValue,
 * wIndex, wLength little endian).  FSC_USB_STALL stalls the request.
 */
int  fsc_usb_control(void *m, const uint8_t *setup, uint8_t *data,
                     uint32_t len);

/*
 * Bulk / interrupt / isochronous transfer on a non-zero endpoint.
 *   ep:   endpoint address (0x81 = EP1 IN, 0x02 = EP2 OUT);
 *   IN:   fill up to len bytes of buf, return the count (0 = zero-length
 *         packet), FSC_USB_NAK (not for iso), FSC_USB_STALL, ...;
 *         len is the host's transfer size (for iso: one (micro)frame's TD,
 *         at most the endpoint's wMaxPacketSize * mult);
 *   OUT:  buf holds len bytes; return len (consumed), NAK or STALL.
 *   flags: FSC_USB_XF_ISO for isochronous endpoints.
 */
#define FSC_USB_XF_ISO 0x1u
int  fsc_usb_data(void *m, int ep, uint8_t *buf, uint32_t len,
                  uint32_t flags);

/*
 * The full configuration descriptor set (config, IADs, interfaces,
 * class-specific descriptors, endpoints) for bConfigurationValue `value`
 * at the current speed, as GET_DESCRIPTOR(CONFIGURATION) would return it;
 * used by the host only to rebuild QEMU's endpoint table.  Returns the
 * total length (may exceed len: the host retries bigger), 0 = no such
 * configuration.  Must not change model state.
 */
int  fsc_usb_config_desc(void *m, int value, uint8_t *buf, uint32_t len);

/* Optional.  USB bus reset on the port (SE0 >= 10 ms): the device goes to
 * the Default state (address 0, unconfigured).  Absent: fakegpu_reset. */
void fsc_usb_port_reset(void *m);

/* Optional.  The cable was plugged into a port (speed = negotiated speed)
 * or unplugged (speed = -1): device_add, device_del, set_attached, or the
 * host controller's own port power / detach. */
void fsc_usb_attached(void *m, int speed);

/* Optional.  The host cancelled a pending (NAKed) transfer on ep. */
void fsc_usb_cancel(void *m, int ep);

#endif /* FSC_USB_MODEL_H */
