/*
 * Intel display audio codec (iDisp HDMI/DP codec) on the HDA link,
 * as found on Alder Lake:  vendor 0x80862815 "Alderlake HDMI" (ADL-S) or
 * 0x8086281c "Alderlake-P HDMI" (ADL-P), codec address 2.
 *
 * Topology (as read back from real ADL-S/ADL-P parts, alsa-info codec dumps):
 *   0x00 root, 0x01 AFG (subsystem 0x80860101, rev 0x100000)
 *   0x02 vendor widget, not in the AFG node range (start 0x03, 13 nodes);
 *        verbs 0xf81/0x781: bit0 enable 2nd+ pins/converters, bit1 DP1.2
 *   0x03 0x05 0x07 0x09  audio output converters, wcaps 0x6611 (8ch digital)
 *   0x04 0x06 0x08 0x0a 0x0b 0x0c 0x0d 0x0e 0x0f  pin complexes,
 *        wcaps 0x40778d, pincap 0x0b000094 (ADL-P 0x09000094),
 *        config default 0x18560010.  The pin index in this list is the i915
 *        DDI port (Linux intelhdmi.c probe_i915_tgl_hdmi port map).
 *   Pin connection lists read back as empty (CONNLIST_LEN 0) and DEVLIST_LEN
 *   is 0 for a single-stream sink; Linux uses its HSW+ fixups for both
 *   (intel_hsw_fixup: the converters are the mux inputs in NID order).
 *
 * The pins reflect what the display engine programmed, read from the GPU
 * model (gpu=ID of an fsc-intel-gpu, export fakegpu_audio_pin):
 * presence/ELD-valid (AUD_PIN_ELD_CP_VLD) for pin sense, device list and
 * unsolicited responses, and the hardware ELD buffer for the 0xf2f verb.
 *
 * Streams: a converter bound to a stream tag consumes the controller's DMA
 * at the rate of its format on the QEMU virtual clock (no audio backend:
 * the samples are dropped), so the DMA position advances as on hardware and
 * the whole thing is deterministic under icount/record-replay.
 *
 * This program is free software; you can redistribute it and/or modify it
 * under the terms of the GNU General Public License version 2 or later.
 */

#include "qemu/osdep.h"
#include "qemu/timer.h"
#include "qemu/log.h"
#include "qemu/module.h"
#include "qapi/error.h"
#include "hw/core/qdev-properties.h"
#include "intel-hda.h"
#include "intel-hda-defs.h"
#include "migration/vmstate.h"
#include "hw/display/fsc_audio.h"
#include "qom/object.h"

#define TYPE_HDA_INTEL_HDMI "hda-intel-hdmi"
OBJECT_DECLARE_SIMPLE_TYPE(HDAIntelHDMIState, HDA_INTEL_HDMI)

#define NUM_CVTS      4
#define NUM_PINS      9
#define NUM_DEVS      4         /* device entries per pin (DP-MST) */
#define NUM_TRANS     4         /* transcoders A..D in the display engine */
#define DIP_PACKETS   8
#define DIP_BYTES     32
#define ELD_BUF_SIZE  84        /* hardware ELD buffer, bytes */
#define VENDOR_NID    0x02

static const uint8_t cvt_nids[NUM_CVTS] = { 0x03, 0x05, 0x07, 0x09 };
static const uint8_t pin_nids[NUM_PINS] = {
    0x04, 0x06, 0x08, 0x0a, 0x0b, 0x0c, 0x0d, 0x0e, 0x0f
};

/* HDA power state field */
#define PS_SETTING(v) ((v) & 0xf)
#define PWRST_CLK_STOP_OK (1u << 9)

typedef struct HDMIDev {
    uint8_t conn_sel;
    uint8_t dip_index;                  /* packet << 5 | byte */
    uint8_t dip_xmit[DIP_PACKETS];
    uint8_t dip[DIP_PACKETS][DIP_BYTES];
    uint8_t cp_ctrl;
    uint8_t slot[8];                    /* ASP slot -> converter channel */
} HDMIDev;

typedef struct HDMIPin {
    uint32_t config;
    uint8_t pinctl;
    uint8_t unsol;                      /* bit7 enable, 5:0 tag */
    uint8_t power;
    uint8_t amp_mute[2];                /* L, R: bit7 mute, 6:0 gain */
    uint8_t dev_sel;
    HDMIDev dev[NUM_DEVS];
    /* last state reported by unsolicited response */
    uint8_t last_sense;
} HDMIPin;

typedef struct HDMICvt {
    uint16_t format;
    uint8_t stream;                     /* tag 7:4, channel 3:0 */
    uint8_t power;
    uint8_t dig1, dig2, dig3;
    uint8_t chan_count;                 /* channels - 1 */
    /* DMA pacing */
    bool running;
    int64_t start_ns;
    uint64_t bytes_done;
    /* playback pattern check (models/gpu/multi/audio/pcmpat.c) and routing */
    uint32_t seq;
    bool have_phase;
    uint32_t phase;
    uint64_t pat_frames, pat_ok, pat_bad, pat_tail, pat_skipped;
    uint64_t to_sink;          /* frames sent while the route to a sink was live */
    int32_t sink_pin;          /* last live route: pin index, -1 none */
    int32_t sink_port;
    uint8_t sink_ifr;          /* audio infoframe (DIP packet 0) transmitted */
} HDMICvt;

struct HDAIntelHDMIState {
    HDACodecDevice hda;

    uint8_t afg_power;
    uint32_t subsystem;
    uint8_t vendor_param;
    uint32_t stream_seq;
    HDMICvt cvt[NUM_CVTS];
    HDMIPin pin[NUM_PINS];

    QEMUTimer *dma_timer;
    QEMUTimer *poll_timer;
    Object *gpu_obj;
    bool gpu_resolved;

    /* properties */
    char *gpu;
    char *variant;
    uint32_t vendor_id;
    uint32_t subsystem_prop;
    uint32_t pincap;
    uint32_t poll_ms;
    uint32_t dma_us;
    uint32_t debug;
};

#define dbg(s, lvl, fmt, ...) do { \
        if ((s)->debug >= (lvl)) { \
            fprintf(stderr, "hda-intel-hdmi: " fmt "\n", ## __VA_ARGS__); \
        } \
    } while (0)

/* ------------------------------------------------------------------ */
/* display side                                                        */

static Object *hdmi_gpu(HDAIntelHDMIState *s)
{
    if (!s->gpu_resolved) {
        s->gpu_resolved = true;
        if (s->gpu) {
            Object *per = object_resolve_path_component(qdev_get_machine(),
                                                        "peripheral");
            s->gpu_obj = per ? object_resolve_path_component(per, s->gpu) : NULL;
        } else {
            /* the iDisp link is wired to the integrated GPU: take the only one */
            bool ambiguous = false;
            s->gpu_obj = object_resolve_path_type("", "fsc-intel-gpu", &ambiguous);
            if (ambiguous) {
                s->gpu_obj = NULL;
            }
        }
    }
    return s->gpu_obj;
}

/*
 * State of pin index p (= DDI port p), device entry d.  For a single-stream
 * sink only device entry 0 carries the state of the transcoder driving the
 * port; entry d of an MST port is transcoder/pipe d.
 * Returns the ELD byte count (0 = none) and fills *pd and *eldv.
 */
static int hdmi_pin_state(HDAIntelHDMIState *s, int p, int d,
                          bool *pd, bool *eldv, uint8_t *eld, int eld_max)
{
    Object *gpu = hdmi_gpu(s);
    uint8_t tmp[256];
    int t;

    *pd = *eldv = false;
    if (!gpu) {
        return 0;
    }
    for (t = 0; t < NUM_TRANS; t++) {
        uint32_t f = 0;
        int n = fsc_model_audio_pin(gpu, t, &f, eld ? eld : tmp,
                                    eld ? eld_max : sizeof(tmp));
        if (n < -1) {
            return 0;           /* no model / no export: nothing connected */
        }
        if (n < 0 || FSC_AUDIO_PORT(f) != p) {
            continue;
        }
        if (d != 0 && d != t) {
            continue;
        }
        *pd = f & FSC_AUDIO_PD;
        *eldv = f & FSC_AUDIO_ELDV;
        if (!*eldv) {
            return 0;
        }
        n = MIN(n, FSC_AUDIO_ELD_DW(f) * 4);
        return MIN(n, ELD_BUF_SIZE);
    }
    return 0;
}

static uint8_t hdmi_sense_bits(HDAIntelHDMIState *s, int p, int d)
{
    bool pd, eldv;
    hdmi_pin_state(s, p, d, &pd, &eldv, NULL, 0);
    return (pd ? 1 : 0) | (eldv ? 2 : 0);
}

/* ------------------------------------------------------------------ */
/* stream pacing                                                       */

static uint32_t fmt_rate(uint16_t fmt)
{
    uint32_t base = (fmt & (1 << 14)) ? 44100 : 48000;
    uint32_t mult = ((fmt >> 11) & 7) + 1;
    uint32_t div = ((fmt >> 8) & 7) + 1;
    return base * mult / div;
}

static uint32_t fmt_frame_bytes(uint16_t fmt)
{
    uint32_t ch = (fmt & 0xf) + 1;
    uint32_t bits = (fmt >> 4) & 7;
    uint32_t cont = bits == 0 ? 1 : bits == 1 ? 2 : 4;   /* 8 | 16 | 20/24/32 */
    return ch * cont;
}

/*
 * Where converter c's samples go: the pin (device entry) that selects it with
 * its output enabled, on a port whose transcoder has audio output enabled by
 * the display engine (AUD_PIN_ELD_CP_VLD AUDIO_OUTPUT_ENABLE, the codec's
 * presence detect).  ELD valid is not needed: i915 conveys the ELD through
 * the audio component and leaves the hardware ELD invalid.  The converter's
 * DIGEN bit does not gate it either: Linux (intelhdmi) never sets it on the
 * iDisp converters and real parts play.  Returns the pin index or -1.
 */
static int hdmi_route(HDAIntelHDMIState *s, int c, int *port)
{
    int p, d;

    *port = -1;
    for (p = 0; p < NUM_PINS; p++) {
        HDMIPin *pin = &s->pin[p];
        if (!(pin->pinctl & 0x40)) {
            continue;
        }
        for (d = 0; d < NUM_DEVS; d++) {
            bool pd, eldv;
            if (pin->dev[d].conn_sel != c) {
                continue;
            }
            hdmi_pin_state(s, p, d, &pd, &eldv, NULL, 0);
            if (pd) {
                *port = p;
                return p;
            }
        }
    }
    return -1;
}

static uint16_t pat_l(uint32_t n) { return (uint16_t)(n * 3u + 0x1234u); }
static uint16_t pat_r(uint32_t n) { return pat_l(n) ^ 0x5a5a; }

static void hdmi_play_check(HDAIntelHDMIState *s, int ci, const uint8_t *buf,
                            uint32_t len)
{
    HDMICvt *c = &s->cvt[ci];
    uint64_t frames = 0;
    int port, p;

    if ((c->format & 0x00ff) != 0x0011) {       /* 16-bit, 2 channels */
        return;
    }
    for (uint32_t i = 0; i + 4 <= len; i += 4) {
        uint16_t l = buf[i] | buf[i + 1] << 8, r = buf[i + 2] | buf[i + 3] << 8;
        if (!c->have_phase) {
            if (l == 0 && r == 0) {
                c->pat_skipped++;
                continue;
            }
            c->phase = (uint16_t)(l - 0x1234u) * 0xaaabu & 0xffff;
            c->have_phase = true;
        }
        c->pat_frames++;
        if (l == pat_l(c->phase) && r == pat_r(c->phase)) {
            c->pat_ok++;
            c->pat_bad += c->pat_tail;
            c->pat_tail = 0;
        } else {
            c->pat_tail++;
        }
        c->phase++;
        frames++;
    }
    p = hdmi_route(s, ci, &port);
    if (p >= 0) {
        HDMIDev *dev = &s->pin[p].dev[0];
        c->to_sink += frames;
        c->sink_pin = p;
        c->sink_port = port;
        c->sink_ifr = (dev->dip_xmit[0] & 0xc0) != 0 && dev->dip[0][0] == 0x84;
    }
}

static void hdmi_stream_log(HDAIntelHDMIState *s, int ci)
{
    HDMICvt *c = &s->cvt[ci];

    fprintf(stderr, "hda-intel-hdmi: playback seq %u cvt 0x%02x tag %u fmt 0x%04x "
            "frames %" PRIu64 " pattern ok %" PRIu64 " bad %" PRIu64 " tail %" PRIu64
            " lead-zero %" PRIu64 " sink %" PRIu64 " pin 0x%02x port %d ch %u"
            " infoframe %u\n", c->seq, cvt_nids[ci], c->stream >> 4, c->format,
            c->pat_frames, c->pat_ok, c->pat_bad, c->pat_tail, c->pat_skipped,
            c->to_sink, c->sink_pin >= 0 ? pin_nids[c->sink_pin] : 0,
            c->sink_port, c->chan_count + 1u, c->sink_ifr);
}

static void hdmi_dma_arm(HDAIntelHDMIState *s)
{
    int i;
    for (i = 0; i < NUM_CVTS; i++) {
        if (s->cvt[i].running) {
            timer_mod(s->dma_timer, qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL) +
                      (int64_t)s->dma_us * 1000);
            return;
        }
    }
    timer_del(s->dma_timer);
}

static void hdmi_dma_tick(void *opaque)
{
    HDAIntelHDMIState *s = opaque;
    int64_t now = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);
    uint8_t buf[4096];
    int i;

    for (i = 0; i < NUM_CVTS; i++) {
        HDMICvt *c = &s->cvt[i];
        uint64_t due, left;
        uint32_t fb;

        if (!c->running) {
            continue;
        }
        fb = fmt_frame_bytes(c->format);
        /* whole frames due since the stream started */
        due = (uint64_t)muldiv64(now - c->start_ns, fmt_rate(c->format),
                                 NANOSECONDS_PER_SECOND) * fb;
        if (due <= c->bytes_done) {
            continue;
        }
        left = due - c->bytes_done;
        while (left > 0) {
            uint32_t n = MIN(left, sizeof(buf) - sizeof(buf) % fb);
            if (!hda_codec_xfer(&s->hda, c->stream >> 4, true, buf, n)) {
                /* controller stream gone: stop until it restarts */
                c->running = false;
                hdmi_stream_log(s, i);
                break;
            }
            hdmi_play_check(s, i, buf, n);
            c->bytes_done += n;
            left -= n;
        }
    }
    hdmi_dma_arm(s);
}

static void hdmi_cvt_update(HDAIntelHDMIState *s, HDMICvt *c, uint32_t stnr,
                            bool running)
{
    if (running && !c->running) {
        c->running = true;
        c->start_ns = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);
        c->bytes_done = 0;
        c->seq = ++s->stream_seq;
        c->have_phase = false;
        c->phase = 0;
        c->pat_frames = c->pat_ok = c->pat_bad = c->pat_tail = c->pat_skipped = 0;
        c->to_sink = 0;
        c->sink_pin = c->sink_port = -1;
        c->sink_ifr = 0;
    } else if (!running && c->running) {
        c->running = false;
        hdmi_stream_log(s, c - s->cvt);
    }
}

static void hdmi_stream(HDACodecDevice *hda, uint32_t stnr, bool running,
                        bool output)
{
    HDAIntelHDMIState *s = HDA_INTEL_HDMI(hda);
    int i;

    if (!output) {
        return;
    }
    for (i = 0; i < NUM_CVTS; i++) {
        HDMICvt *c = &s->cvt[i];
        if (stnr != 0 && (c->stream >> 4) == stnr) {
            dbg(s, 1, "cvt 0x%02x stream %u %s fmt 0x%04x", cvt_nids[i], stnr,
                running ? "start" : "stop", c->format);
            hdmi_cvt_update(s, c, stnr, running);
        }
    }
    hdmi_dma_arm(s);
}

/* ------------------------------------------------------------------ */
/* unsolicited responses                                               */

static void hdmi_poll_arm(HDAIntelHDMIState *s)
{
    int i;
    for (i = 0; i < NUM_PINS; i++) {
        if (s->pin[i].unsol & 0x80) {
            timer_mod(s->poll_timer, qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL) +
                      (int64_t)s->poll_ms * SCALE_MS);
            return;
        }
    }
    timer_del(s->poll_timer);
}

static void hdmi_poll_tick(void *opaque)
{
    HDAIntelHDMIState *s = opaque;
    int i;

    for (i = 0; i < NUM_PINS; i++) {
        HDMIPin *pin = &s->pin[i];
        uint8_t now;

        if (!(pin->unsol & 0x80)) {
            continue;
        }
        now = hdmi_sense_bits(s, i, 0);
        if (now != pin->last_sense) {
            /* tag 31:26, subtag 0 (intrinsic), device entry 0, ELDV, PD */
            uint32_t res = ((uint32_t)(pin->unsol & 0x3f) << 26) | now;
            dbg(s, 1, "unsol pin 0x%02x 0x%08x", pin_nids[i], res);
            pin->last_sense = now;
            hda_codec_response(&s->hda, false, res);
        }
    }
    hdmi_poll_arm(s);
}

/* ------------------------------------------------------------------ */
/* verbs                                                               */

static int find_idx(const uint8_t *tab, int n, uint32_t nid)
{
    int i;
    for (i = 0; i < n; i++) {
        if (tab[i] == nid) {
            return i;
        }
    }
    return -1;
}

static uint32_t widget_power(HDAIntelHDMIState *s, uint8_t setting)
{
    uint8_t actual = MAX(setting, s->afg_power);
    return (actual << 4) | setting;
}

static uint32_t hdmi_param(HDAIntelHDMIState *s, uint32_t nid, uint32_t par)
{
    int c = find_idx(cvt_nids, NUM_CVTS, nid);
    int p = find_idx(pin_nids, NUM_PINS, nid);

    if (nid == 0) {
        switch (par) {
        case 0x00: return s->vendor_id;
        case 0x02: return 0x00100000;
        case 0x04: return (1 << 16) | 1;
        }
        return 0;
    }
    if (nid == 1) {
        switch (par) {
        case 0x04: return (0x03 << 16) | 13;
        case 0x05: return 0x00000001;              /* AFG, no unsol */
        case 0x08: return 0;                       /* AFG caps */
        case 0x0f: return 0xc0000009;              /* D0 D3 CLKSTOP EPSS */
        }
        return 0;
    }
    if (c >= 0) {
        switch (par) {
        case 0x09: return 0x00006611;
        case 0x0a: return 0x001a07f0;              /* 16/24/32 bit, 32k-192k */
        case 0x0b: return 0x00000005;              /* PCM, AC3 */
        case 0x0f: return 0x80000009;              /* D0 D3 EPSS */
        }
        return 0;
    }
    if (p >= 0) {
        switch (par) {
        case 0x09: return 0x0040778d;
        case 0x0c: return s->pincap;
        case 0x0e: return 0;                       /* connection list hidden */
        case 0x0f: return 0x80000009;
        case 0x12: return 0x80000000;              /* out amp: mute only */
        case 0x15: return 0;                       /* DEVLIST_LEN: SST */
        }
        return 0;
    }
    return 0;
}

static void hdmi_reset_state(HDAIntelHDMIState *s)
{
    int i, d, k;

    s->afg_power = 0;
    s->subsystem = s->subsystem_prop;
    s->vendor_param = 0;
    for (i = 0; i < NUM_CVTS; i++) {
        HDMICvt *c = &s->cvt[i];
        memset(c, 0, sizeof(*c));
        c->chan_count = 1;
    }
    for (i = 0; i < NUM_PINS; i++) {
        HDMIPin *pin = &s->pin[i];
        memset(pin, 0, sizeof(*pin));
        pin->config = 0x18560010;
        pin->amp_mute[0] = pin->amp_mute[1] = 0x80;
        for (d = 0; d < NUM_DEVS; d++) {
            for (k = 0; k < 8; k++) {
                pin->dev[d].slot[k] = (k << 4) | k;
            }
        }
    }
    if (s->dma_timer) {
        timer_del(s->dma_timer);
    }
    if (s->poll_timer) {
        timer_del(s->poll_timer);
    }
}

static uint32_t hdmi_pin_verb(HDAIntelHDMIState *s, int p, uint32_t verb,
                              uint32_t payload)
{
    HDMIPin *pin = &s->pin[p];
    HDMIDev *dev = &pin->dev[pin->dev_sel];
    uint32_t pkt, byte;

    switch (verb) {
    case 0xf01: return dev->conn_sel;
    case 0x701:
        if (payload < NUM_CVTS) {
            dev->conn_sel = payload;
        }
        return 0;
    case 0xf02: return 0;
    case 0xf07: return pin->pinctl;
    case 0x707: pin->pinctl = payload; return 0;
    case 0xf08: return pin->unsol;
    case 0x708:
        pin->unsol = payload & 0xbf;
        pin->last_sense = hdmi_sense_bits(s, p, 0);
        hdmi_poll_arm(s);
        return 0;
    case 0xf09: {
        uint8_t b = hdmi_sense_bits(s, p, pin->dev_sel);
        return ((b & 1) ? 0x80000000u : 0) | ((b & 2) ? 0x40000000u : 0);
    }
    case 0x709: return 0;
    case 0xf1c: return pin->config;
    case 0x71c: case 0x71d: case 0x71e: case 0x71f: {
        int sh = (verb - 0x71c) * 8;
        pin->config = (pin->config & ~(0xffu << sh)) | (payload << sh);
        return 0;
    }
    case 0xf2e:
        if (payload & 0x08) {
            return ELD_BUF_SIZE;
        }
        return (payload & 7) == 0 ? DIP_BYTES - 1 : 0;
    case 0xf2f: {
        uint8_t eld[ELD_BUF_SIZE];
        bool pd, eldv;
        int n = hdmi_pin_state(s, p, pin->dev_sel, &pd, &eldv, eld, sizeof(eld));
        if (!eldv || payload >= ELD_BUF_SIZE) {
            return 0;
        }
        return 0x80000000u | (payload < n ? eld[payload] : 0);
    }
    case 0xf30: return dev->dip_index;
    case 0x730: dev->dip_index = payload; return 0;
    case 0xf31: case 0x731:
        pkt = (dev->dip_index >> 5) & 7;
        byte = dev->dip_index & 0x1f;
        if (verb == 0x731) {
            dev->dip[pkt][byte] = payload;
        }
        dev->dip_index = (pkt << 5) | ((byte + 1) & 0x1f);
        return verb == 0x731 ? 0 : dev->dip[pkt][byte];
    case 0xf32: return dev->dip_xmit[(dev->dip_index >> 5) & 7];
    case 0x732: dev->dip_xmit[(dev->dip_index >> 5) & 7] = payload & 0xc0; return 0;
    case 0xf33: return dev->cp_ctrl;
    case 0x733: dev->cp_ctrl = payload; return 0;
    case 0xf34: return (dev->slot[payload & 7] & 0xf0) | (payload & 7);
    case 0x734: dev->slot[payload & 7] = payload & 0xf0; return 0;
    case 0xf35: return pin->dev_sel;
    case 0x735:
        if (payload < NUM_DEVS) {
            pin->dev_sel = payload;
        }
        return 0;
    case 0xf36: {
        /* 4 bits per entry: IA 2, ELDV 1, PD 0 */
        return hdmi_sense_bits(s, p, 0);
    }
    case 0xf05: return widget_power(s, pin->power);
    case 0x705: pin->power = PS_SETTING(payload); return 0;
    }
    return 0;
}

static uint32_t hdmi_cvt_verb(HDAIntelHDMIState *s, int c, uint32_t verb,
                              uint32_t payload)
{
    HDMICvt *cv = &s->cvt[c];

    switch (verb) {
    case 0xf06: return cv->stream;
    case 0x706: {
        uint8_t old = cv->stream;
        cv->stream = payload;
        if ((old >> 4) != (payload >> 4)) {
            /* moved to another stream: (re)start pacing on the next start */
            if (cv->running) {
                cv->running = false;
                hdmi_stream_log(s, c);
            }
            hdmi_dma_arm(s);
        }
        return 0;
    }
    case 0xf0d: return cv->dig1 | (cv->dig2 << 8) | (cv->dig3 << 16);
    case 0x70d: cv->dig1 = payload; return 0;
    case 0x70e: cv->dig2 = payload & 0x7f; return 0;
    case 0x73e: cv->dig3 = payload & 0x8f; return 0;
    case 0xf2d: return cv->chan_count;
    case 0x72d: cv->chan_count = payload & 7; return 0;
    case 0xf05: return widget_power(s, cv->power);
    case 0x705: cv->power = PS_SETTING(payload); return 0;
    }
    return 0;
}

static void hdmi_command(HDACodecDevice *hda, uint32_t nid, uint32_t data)
{
    HDAIntelHDMIState *s = HDA_INTEL_HDMI(hda);
    uint32_t verb, payload, resp = 0;
    int c, p;

    if ((data & 0xf0000) == 0x20000 || (data & 0xf0000) == 0xa0000 ||
        (data & 0xf0000) == 0x30000 || (data & 0xf0000) == 0xb0000) {
        /* 4-bit verbs with a 16-bit payload: stream format, amp */
        verb = data >> 16;
        payload = data & 0xffff;
    } else {
        verb = data >> 8;
        payload = data & 0xff;
    }

    c = find_idx(cvt_nids, NUM_CVTS, nid);
    p = find_idx(pin_nids, NUM_PINS, nid);

    if (verb == 0xf00) {
        resp = hdmi_param(s, nid, payload);
    } else if (nid == 1) {
        switch (verb) {
        case 0xf05:
            resp = (s->afg_power << 4) | s->afg_power | PWRST_CLK_STOP_OK;
            break;
        case 0x705: s->afg_power = PS_SETTING(payload); break;
        case 0xf20: resp = s->subsystem; break;
        case 0x720: case 0x721: case 0x722: case 0x723: {
            int sh = (verb - 0x720) * 8;
            s->subsystem = (s->subsystem & ~(0xffu << sh)) | (payload << sh);
            break;
        }
        case 0x7ff:                           /* function reset */
            hdmi_reset_state(s);
            break;
        }
    } else if (nid == VENDOR_NID) {
        if (verb == 0xf81) {
            resp = s->vendor_param;
        } else if (verb == 0x781) {
            s->vendor_param = payload & 0x03;
        }
    } else if (c >= 0) {
        if (verb == 0xa) {
            resp = s->cvt[c].format;
        } else if (verb == 0x2) {
            s->cvt[c].format = payload;
        } else {
            resp = hdmi_cvt_verb(s, c, verb, payload);
        }
    } else if (p >= 0) {
        HDMIPin *pin = &s->pin[p];
        if (verb == 0xb) {
            /* bit15 output, bit13 left */
            resp = (payload & 0x8000) ? pin->amp_mute[(payload & 0x2000) ? 0 : 1] : 0;
        } else if (verb == 0x3) {
            if (payload & 0x8000) {
                if (payload & 0x2000) {
                    pin->amp_mute[0] = payload & 0xff;
                }
                if (payload & 0x1000) {
                    pin->amp_mute[1] = payload & 0xff;
                }
            }
        } else {
            resp = hdmi_pin_verb(s, p, verb, payload);
        }
    } else {
        qemu_log_mask(LOG_GUEST_ERROR, "hda-intel-hdmi: verb 0x%x to nid 0x%x\n",
                      verb, nid);
    }
    dbg(s, 2, "nid 0x%02x verb 0x%03x payload 0x%04x -> 0x%08x", nid, verb,
        payload, resp);
    hda_codec_response(hda, true, resp);
}

/* ------------------------------------------------------------------ */

static void hdmi_init(HDACodecDevice *hda, Error **errp)
{
    HDAIntelHDMIState *s = HDA_INTEL_HDMI(hda);

    if (!s->variant || !strcmp(s->variant, "adl-s")) {
        if (!s->vendor_id) {
            s->vendor_id = 0x80862815;
        }
        if (!s->pincap) {
            s->pincap = 0x0b000094;
        }
    } else if (!strcmp(s->variant, "adl-p")) {
        if (!s->vendor_id) {
            s->vendor_id = 0x8086281c;
        }
        if (!s->pincap) {
            s->pincap = 0x09000094;
        }
    } else {
        error_setg(errp, "hda-intel-hdmi: variant must be adl-s or adl-p");
        return;
    }
    if (!s->poll_ms) {
        s->poll_ms = 10;
    }
    if (!s->dma_us) {
        s->dma_us = 1000;
    }
    s->dma_timer = timer_new_ns(QEMU_CLOCK_VIRTUAL, hdmi_dma_tick, s);
    s->poll_timer = timer_new_ns(QEMU_CLOCK_VIRTUAL, hdmi_poll_tick, s);
    hdmi_reset_state(s);
}

static void hdmi_exit(HDACodecDevice *hda)
{
    HDAIntelHDMIState *s = HDA_INTEL_HDMI(hda);

    timer_free(s->dma_timer);
    timer_free(s->poll_timer);
    s->dma_timer = s->poll_timer = NULL;
}

static void hdmi_reset(DeviceState *dev)
{
    HDAIntelHDMIState *s = HDA_INTEL_HDMI(dev);
    HDACodecBus *bus = HDA_BUS(qdev_get_parent_bus(dev));
    int i;

    /*
     * A link reset with the function group in D3 keeps the codec context
     * (the AFG reports EPSS): converter stream ID and format, pin and DIP
     * state survive.  Linux relies on this for the ADL-P keep-alive silent
     * stream (intelhdmi.c: no_stream_clean_at_suspend: "stream-id should
     * remain programmed when codec goes to runtime suspend").  The
     * controller's DMA engines are reset, so nothing is running any more.
     * A power-on / system reset, or a link reset in D0, is a full reset.
     */
    if (bus->link_reset && s->afg_power == 3) {
        dbg(s, 1, "link reset in D3: context kept");
        for (i = 0; i < NUM_CVTS; i++) {
            if (s->cvt[i].running) {
                s->cvt[i].running = false;
                hdmi_stream_log(s, i);
            }
        }
        if (s->dma_timer) {
            timer_del(s->dma_timer);
        }
        return;
    }
    hdmi_reset_state(s);
}

static const VMStateDescription vmstate_hdmi_dev = {
    .name = "hda-intel-hdmi-dev",
    .version_id = 1,
    .fields = (const VMStateField[]) {
        VMSTATE_UINT8(conn_sel, HDMIDev),
        VMSTATE_UINT8(dip_index, HDMIDev),
        VMSTATE_UINT8_ARRAY(dip_xmit, HDMIDev, DIP_PACKETS),
        VMSTATE_UINT8_2DARRAY(dip, HDMIDev, DIP_PACKETS, DIP_BYTES),
        VMSTATE_UINT8(cp_ctrl, HDMIDev),
        VMSTATE_UINT8_ARRAY(slot, HDMIDev, 8),
        VMSTATE_END_OF_LIST()
    }
};

static const VMStateDescription vmstate_hdmi_pin = {
    .name = "hda-intel-hdmi-pin",
    .version_id = 1,
    .fields = (const VMStateField[]) {
        VMSTATE_UINT32(config, HDMIPin),
        VMSTATE_UINT8(pinctl, HDMIPin),
        VMSTATE_UINT8(unsol, HDMIPin),
        VMSTATE_UINT8(power, HDMIPin),
        VMSTATE_UINT8_ARRAY(amp_mute, HDMIPin, 2),
        VMSTATE_UINT8(dev_sel, HDMIPin),
        VMSTATE_STRUCT_ARRAY(dev, HDMIPin, NUM_DEVS, 1, vmstate_hdmi_dev, HDMIDev),
        VMSTATE_UINT8(last_sense, HDMIPin),
        VMSTATE_END_OF_LIST()
    }
};

static const VMStateDescription vmstate_hdmi_cvt = {
    .name = "hda-intel-hdmi-cvt",
    .version_id = 1,
    .fields = (const VMStateField[]) {
        VMSTATE_UINT16(format, HDMICvt),
        VMSTATE_UINT8(stream, HDMICvt),
        VMSTATE_UINT8(power, HDMICvt),
        VMSTATE_UINT8(dig1, HDMICvt),
        VMSTATE_UINT8(dig2, HDMICvt),
        VMSTATE_UINT8(dig3, HDMICvt),
        VMSTATE_UINT8(chan_count, HDMICvt),
        VMSTATE_BOOL(running, HDMICvt),
        VMSTATE_INT64(start_ns, HDMICvt),
        VMSTATE_UINT64(bytes_done, HDMICvt),
        VMSTATE_UINT32(seq, HDMICvt),
        VMSTATE_BOOL(have_phase, HDMICvt),
        VMSTATE_UINT32(phase, HDMICvt),
        VMSTATE_UINT64(pat_frames, HDMICvt),
        VMSTATE_UINT64(pat_ok, HDMICvt),
        VMSTATE_UINT64(pat_bad, HDMICvt),
        VMSTATE_UINT64(pat_tail, HDMICvt),
        VMSTATE_UINT64(pat_skipped, HDMICvt),
        VMSTATE_UINT64(to_sink, HDMICvt),
        VMSTATE_INT32(sink_pin, HDMICvt),
        VMSTATE_INT32(sink_port, HDMICvt),
        VMSTATE_UINT8(sink_ifr, HDMICvt),
        VMSTATE_END_OF_LIST()
    }
};

static const VMStateDescription vmstate_hdmi = {
    .name = "hda-intel-hdmi",
    .version_id = 1,
    .fields = (const VMStateField[]) {
        VMSTATE_UINT8(afg_power, HDAIntelHDMIState),
        VMSTATE_UINT32(subsystem, HDAIntelHDMIState),
        VMSTATE_UINT8(vendor_param, HDAIntelHDMIState),
        VMSTATE_UINT32(stream_seq, HDAIntelHDMIState),
        VMSTATE_STRUCT_ARRAY(cvt, HDAIntelHDMIState, NUM_CVTS, 1,
                             vmstate_hdmi_cvt, HDMICvt),
        VMSTATE_STRUCT_ARRAY(pin, HDAIntelHDMIState, NUM_PINS, 1,
                             vmstate_hdmi_pin, HDMIPin),
        VMSTATE_TIMER_PTR(dma_timer, HDAIntelHDMIState),
        VMSTATE_TIMER_PTR(poll_timer, HDAIntelHDMIState),
        VMSTATE_END_OF_LIST()
    }
};

static const Property hdmi_properties[] = {
    DEFINE_PROP_STRING("gpu", HDAIntelHDMIState, gpu),
    DEFINE_PROP_STRING("variant", HDAIntelHDMIState, variant),
    DEFINE_PROP_UINT32("vendor-id", HDAIntelHDMIState, vendor_id, 0),
    DEFINE_PROP_UINT32("subsystem-id", HDAIntelHDMIState, subsystem_prop, 0x80860101),
    DEFINE_PROP_UINT32("pincap", HDAIntelHDMIState, pincap, 0),
    DEFINE_PROP_UINT32("poll-ms", HDAIntelHDMIState, poll_ms, 10),
    DEFINE_PROP_UINT32("dma-us", HDAIntelHDMIState, dma_us, 1000),
    DEFINE_PROP_UINT32("debug", HDAIntelHDMIState, debug, 0),
};

static void hdmi_class_init(ObjectClass *klass, const void *data)
{
    DeviceClass *dc = DEVICE_CLASS(klass);
    HDACodecDeviceClass *k = HDA_CODEC_DEVICE_CLASS(klass);

    k->init = hdmi_init;
    k->exit = hdmi_exit;
    k->command = hdmi_command;
    k->stream = hdmi_stream;
    set_bit(DEVICE_CATEGORY_SOUND, dc->categories);
    dc->desc = "Intel display audio (HDMI/DP) codec, Alder Lake";
    dc->vmsd = &vmstate_hdmi;
    device_class_set_legacy_reset(dc, hdmi_reset);
    device_class_set_props(dc, hdmi_properties);
}

static const TypeInfo hdmi_info = {
    .name          = TYPE_HDA_INTEL_HDMI,
    .parent        = TYPE_HDA_CODEC_DEVICE,
    .instance_size = sizeof(HDAIntelHDMIState),
    .class_init    = hdmi_class_init,
};

static void hdmi_register_types(void)
{
    type_register_static(&hdmi_info);
}

type_init(hdmi_register_types)
