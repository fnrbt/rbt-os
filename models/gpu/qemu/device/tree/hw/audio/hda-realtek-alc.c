/*
 * Realtek ALC256 analog HDA codec, as on the System76 Darter Pro darp8
 * (Clevo NS50PU, Alder Lake-P): codec address 0, vendor 0x10ec0256,
 * revision 0x100002, subsystem 0x15587716.
 *
 * Sources (real hardware; see also the coefficient table below):
 *  [NUC11] alsa-info of an Intel NUC11PAHi5, ALC256 rev 0x100002:
 *          https://gist.github.com/snj33v/c851bb87df395a415b73740fffb93493
 *          -> node list, widget caps, amp caps, pin caps, connection
 *             lists, PCM caps, power states, GPIO count, processing caps
 *  [DELL]  ALC256 rev 0x100002 codec dump (Dell 1028:0798):
 *          https://gist.github.com/Nihhaar/505b363ce11e80d23182d2e7f664230f
 *          -> cross-check of the node graph (pin 0x14 connects 0x02 only)
 *  [DARP8] System76 firmware-open models/darp8/coreboot-collector.txt and
 *          coreboot src/mainboard/system76/adl/variants/darp8/hda_verb.c
 *          -> vendor/revision/subsystem, pin configuration defaults (what
 *             the firmware programs; this model powers up in that state,
 *             since our firmware does not run coreboot's verb table)
 *
 * Topology: 0x02/0x03 DACs, 0x06 S/PDIF out converter, 0x07/0x08/0x09
 * ADCs, 0x12 internal (digital) mic, 0x13 unused mic, 0x14 speaker,
 * 0x18 0x19 0x1a 0x1b analog jacks (0x19 = the combo-jack headset mic on
 * darp8), 0x1d PC beep / "ass" config pin, 0x1e S/PDIF out pin, 0x21
 * headphone jack, 0x22/0x23 input mixers, 0x24 selector, 0x20 the Realtek
 * vendor processing-coefficient widget.  NIDs 0x53/0x57 are hidden
 * (outside the AFG node range) but answer coefficient verbs: Linux
 * alc256_init / alc_headset_mode_* write them.
 *
 * Jack: property "jack" = none | headphone | headset (CTIA) | headset-omtp,
 * changeable at run time (qom-set).  Pin 0x21 senses presence and sends an
 * unsolicited response when enabled.  The headset type is what Linux reads
 * back in coefficient 0x46 bits 6:4 while it biases the jack through
 * coefficient 0x45 (realtek.c alc_determine_headset_type).
 *
 * Streams (QEMU virtual clock, no audio backend, replay-safe):
 *  - playback: a DAC with a running stream consumes the controller DMA at
 *    its format's rate and checks the samples against the pcmpat test
 *    pattern (models/gpu/multi/audio/pcmpat.c); at stream stop it logs
 *    "hda-realtek-alc: playback ..." with the pattern result and how many
 *    frames reached the speaker / headphone (pin enabled, unmuted, EAPD,
 *    selected, jack plugged).
 *  - capture: an ADC with a running stream produces the pcmpat pattern when
 *    its input path reaches a live source (internal mic 0x12 always, the
 *    headset mic 0x19 with a headset plugged), with the ADC and pin boost
 *    gains applied, and zeros otherwise.
 *
 * This program is free software; you can redistribute it and/or modify it
 * under the terms of the GNU General Public License version 2 or later.
 */

#include "qemu/osdep.h"
#include "qemu/timer.h"
#include "qemu/log.h"
#include "qemu/module.h"
#include "qapi/error.h"
#include "qapi/visitor.h"
#include "hw/core/qdev-properties.h"
#include "intel-hda.h"
#include "intel-hda-defs.h"
#include "migration/vmstate.h"
#include "qom/object.h"
#include <math.h>

#define TYPE_HDA_REALTEK_ALC "hda-realtek-alc"
OBJECT_DECLARE_SIMPLE_TYPE(HDARealtekState, HDA_REALTEK_ALC)

#define NID_FIRST   0x02
#define NID_LAST    0x24
#define NUM_NODES   (NID_LAST - NID_FIRST + 1)
#define MAX_CONN    6
#define NUM_COEF    0x80          /* per coefficient node (0x20 has 91 [NUC11]) */
#define COEF_NODES  3             /* 0x20, 0x53, 0x57 */

/* widget types (wcaps 23:20) */
#define WT_OUT   0x0
#define WT_IN    0x1
#define WT_MIX   0x2
#define WT_SEL   0x3
#define WT_PIN   0x4
#define WT_VEND  0xf

typedef struct ALCNodeInfo {
    uint8_t  nid;
    uint32_t wcaps;
    uint32_t pincap;
    uint32_t amp_in_caps;
    uint32_t amp_out_caps;
    uint32_t pcm;            /* param 0x0a; formats param 0x0b = 1 (PCM) */
    uint32_t config;         /* pin config default after firmware [DARP8] */
    uint8_t  nconn;
    uint8_t  conn[MAX_CONN];
    uint8_t  amp_in_reset;   /* reset value of each amp-in (L=R) */
    uint8_t  amp_out_reset;
} ALCNodeInfo;

/*
 * [NUC11] values, pin configs from [DARP8].  Amp reset values: the unused
 * widgets in [NUC11] show the power-on values (DAC 0x03 [0x57 0x57], ADCs
 * 0x08/0x09 [0x97 0x97], mixer inputs [0x80 0x80], pin amp-out [0x80],
 * pin boost [0x00]).
 */
static const ALCNodeInfo alc256_nodes[] = {
    { 0x02, 0x00041d, 0, 0, 0x00025757, 0x000e0060, 0, 0, {0}, 0, 0x57 },
    { 0x03, 0x00041d, 0, 0, 0x00025757, 0x000e0060, 0, 0, {0}, 0, 0x57 },
    { 0x04, 0xf00000 },
    { 0x05, 0xf00000 },
    { 0x06, 0x000611, 0, 0, 0, 0x000e05e0, 0, 0, {0}, 0, 0 },
    { 0x07, 0x10051b, 0, 0x80023f17, 0, 0x000e0560, 0, 1, {0x24}, 0x97, 0 },
    { 0x08, 0x10051b, 0, 0x80023f17, 0, 0x000e0560, 0, 1, {0x23}, 0x97, 0 },
    { 0x09, 0x10051b, 0, 0x80023f17, 0, 0x000e0560, 0, 1, {0x22}, 0x97, 0 },
    { 0x0a, 0xf00000 }, { 0x0b, 0xf00000 }, { 0x0c, 0xf00000 },
    { 0x0d, 0xf00000 }, { 0x0e, 0xf00000 }, { 0x0f, 0xf00000 },
    { 0x10, 0xf00000 }, { 0x11, 0xf00000 },
    { 0x12, 0x40040b, 0x00000020, 0x00270300, 0, 0, 0x90a60130, 0, {0}, 0, 0 },
    { 0x13, 0x40040b, 0x00000020, 0x00270300, 0, 0, 0x40000000, 0, {0}, 0, 0 },
    { 0x14, 0x40058d, 0x00010014, 0, 0x80000000, 0, 0x90170110, 1, {0x02}, 0, 0x80 },
    { 0x15, 0xf00000 }, { 0x16, 0xf00000 }, { 0x17, 0xf00000 },
    { 0x18, 0x40048b, 0x00003724, 0x00270300, 0, 0, 0x411111f0, 0, {0}, 0, 0 },
    { 0x19, 0x40048b, 0x00003724, 0x00270300, 0, 0, 0x411111f0, 0, {0}, 0, 0 },
    { 0x1a, 0x40048b, 0x00003724, 0x00270300, 0, 0, 0x411111f0, 0, {0}, 0, 0 },
    { 0x1b, 0x40058f, 0x00013734, 0x00270300, 0x80000000, 0, 0x411111f0, 2,
      {0x02, 0x03}, 0, 0x80 },
    { 0x1c, 0xf00000 },
    { 0x1d, 0x400400, 0x00000020, 0, 0, 0, 0x41700001, 0, {0}, 0, 0 },
    { 0x1e, 0x400781, 0x00000014, 0, 0, 0, 0x411111f0, 1, {0x06}, 0, 0 },
    { 0x1f, 0xf00000 },
    { 0x20, 0xf00040 },
    { 0x21, 0x40058d, 0x0001001c, 0, 0x80000000, 0, 0x02211020, 2,
      {0x02, 0x03}, 0, 0x80 },
    { 0x22, 0x20010b, 0, 0x80000000, 0, 0, 0, 5,
      {0x18, 0x19, 0x1a, 0x1b, 0x1d}, 0x80, 0 },
    { 0x23, 0x20010b, 0, 0x80000000, 0, 0, 0, 6,
      {0x18, 0x19, 0x1a, 0x1b, 0x1d, 0x12}, 0x80, 0 },
    { 0x24, 0x300101, 0, 0, 0, 0, 0, 2, {0x12, 0x13}, 0, 0 },
};

/*
 * Processing coefficients: reset values with a real source.  Every other
 * index reads 0 until written and is logged once ("no known reset value")
 * so a reliance on an unknown value is visible.
 *   0x20/0x36 = 0x3717  Documentation/sound/hd-audio/realtek-pc-beep.rst:
 *                       documented power-on value on ALC256 (PC beep on
 *                       1Ah to headphone and speaker; reset after S3)
 *   0x20/0x10 = 0x1d20  read back on an ALC256 rev 0x100002 (ASUS
 *                       PM3406CHA) under Linux, bit 9 already cleared by
 *                       alc_fill_eapd_coef: https://github.com/omacom/omarchy/issues/11660
 *                       (reset value of bit 9 unknown; taken as read)
 * Coefficient 0x46 bits 6:4 are the jack-type sense (see alc_coef_read).
 */
typedef struct ALCCoefReset {
    uint8_t nid, idx;
    uint16_t val;
} ALCCoefReset;

static const ALCCoefReset alc256_coef_reset[] = {
    { 0x20, 0x36, 0x3717 },
    { 0x20, 0x10, 0x1d20 },
};

static const uint8_t coef_nids[COEF_NODES] = { 0x20, 0x53, 0x57 };

enum { JACK_NONE, JACK_HP, JACK_CTIA, JACK_OMTP };
static const char *const jack_names[] = {
    "none", "headphone", "headset", "headset-omtp"
};

typedef struct ALCNode {
    uint8_t  pinctl;
    uint8_t  conn_sel;
    uint8_t  eapd;
    uint8_t  unsol;
    uint8_t  power;
    uint8_t  amp_in[MAX_CONN][2];
    uint8_t  amp_out[2];
    uint32_t config;
    /* converters */
    uint16_t format;
    uint8_t  stream;           /* tag << 4 | channel */
    uint8_t  dig1, dig2, dig3;
    bool     running;
    int64_t  start_ns;
    uint64_t frames_done;
    /* playback pattern check / capture pattern generator */
    bool     have_phase;
    uint32_t phase;
    uint64_t pat_frames, pat_ok, pat_bad, pat_skipped;
    uint64_t pat_tail;         /* mismatches after the last good frame (drain tail) */
    uint64_t to_speaker, to_headphone;
    uint32_t seq;              /* stream start number (log grouping) */
} ALCNode;

struct HDARealtekState {
    HDACodecDevice hda;

    ALCNode node[NUM_NODES];
    uint8_t afg_power;
    uint32_t subsystem;
    uint8_t gpio_data, gpio_mask, gpio_dir, gpio_wake, gpio_unsol, gpio_sticky;
    uint8_t beep;
    uint16_t coef[COEF_NODES][NUM_COEF];
    uint8_t coef_idx[COEF_NODES];
    uint8_t coef_logged[COEF_NODES][NUM_COEF / 8];
    uint8_t jack;              /* JACK_* */
    uint32_t stream_seq;

    QEMUTimer *dma_timer;

    /* properties */
    uint32_t vendor_id;
    uint32_t subsystem_prop;
    uint32_t dma_us;
    uint32_t debug;
};

#define dbg(s, lvl, fmt, ...) do { \
        if ((s)->debug >= (lvl)) { \
            fprintf(stderr, "hda-realtek-alc: " fmt "\n", ## __VA_ARGS__); \
        } \
    } while (0)

static const ALCNodeInfo *ninfo(uint32_t nid)
{
    if (nid < NID_FIRST || nid > NID_LAST) {
        return NULL;
    }
    return &alc256_nodes[nid - NID_FIRST];
}

static ALCNode *nstate(HDARealtekState *s, uint32_t nid)
{
    return &s->node[nid - NID_FIRST];
}

static int wtype(const ALCNodeInfo *ni)
{
    return (ni->wcaps >> 20) & 0xf;
}

/* ------------------------------------------------------------------ */
/* test pattern (models/gpu/multi/audio/pcmpat.c)                          */

static uint16_t pat_l(uint32_t n) { return (uint16_t)(n * 3u + 0x1234u); }
static uint16_t pat_r(uint32_t n) { return pat_l(n) ^ 0x5a5a; }

/* ------------------------------------------------------------------ */
/* coefficients                                                         */

static int coef_slot(uint32_t nid)
{
    for (int i = 0; i < COEF_NODES; i++) {
        if (coef_nids[i] == nid) {
            return i;
        }
    }
    return -1;
}

static void coef_reset(HDARealtekState *s)
{
    memset(s->coef, 0, sizeof(s->coef));
    memset(s->coef_idx, 0, sizeof(s->coef_idx));
    for (size_t i = 0; i < ARRAY_SIZE(alc256_coef_reset); i++) {
        const ALCCoefReset *r = &alc256_coef_reset[i];
        s->coef[coef_slot(r->nid)][r->idx] = r->val;
    }
}

static bool coef_known(uint8_t nid, uint8_t idx)
{
    for (size_t i = 0; i < ARRAY_SIZE(alc256_coef_reset); i++) {
        if (alc256_coef_reset[i].nid == nid && alc256_coef_reset[i].idx == idx) {
            return true;
        }
    }
    return false;
}

/*
 * Jack-type sense in coefficient 0x46 bits 6:4.  Linux biases the combo
 * jack with coefficient 0x45 (0xd089: CTIA test, 0xe089: OMTP test) and
 * reads 0x46; (val & 0x70) == 0x70 means the plugged headset matches
 * (realtek.c alc_determine_headset_type, ALC256 case).
 * The comparator only reports while a test bias is applied (0x45 bit 10
 * clear: x089); with a mode latched (c489/d489/e489, bit 10 set) it reads 0.
 * Assumption, no datasheet: Linux only reads the sense right after writing
 * a x089 bias, and other 0x46 accesses (alc256_init's 3k pull-low update)
 * are read-modify-writes of bits 13:12 that must not see a stale "match".
 */
static uint16_t coef_jack_sense(HDARealtekState *s)
{
    uint16_t bias = s->coef[0][0x45] & 0xf000;

    if (s->coef[0][0x45] & 0x0400) {
        return 0;
    }

    if ((s->jack == JACK_CTIA && bias == 0xd000) ||
        (s->jack == JACK_OMTP && bias == 0xe000)) {
        return 0x70;
    }
    return 0;
}

static uint16_t alc_coef_read(HDARealtekState *s, int slot, uint8_t idx)
{
    uint8_t nid = coef_nids[slot];
    uint16_t v;

    if (idx >= NUM_COEF) {
        return 0;
    }
    v = s->coef[slot][idx];
    if (nid == 0x20 && idx == 0x46) {
        v = (v & ~0x70) | coef_jack_sense(s);
    } else if (!coef_known(nid, idx) &&
               !(s->coef_logged[slot][idx / 8] & (1 << (idx % 8)))) {
        s->coef_logged[slot][idx / 8] |= 1 << (idx % 8);
        /* always reported: a guest relying on an unknown value must show */
        fprintf(stderr, "hda-realtek-alc: coef nid 0x%02x idx 0x%02x read, "
                "no known reset value (returns 0x%04x)\n", nid, idx, v);
    }
    return v;
}

/* ------------------------------------------------------------------ */
/* routing                                                              */

static bool pin_plugged(HDARealtekState *s, uint32_t nid)
{
    switch (nid) {
    case 0x21: return s->jack != JACK_NONE;
    case 0x19: return s->jack == JACK_CTIA || s->jack == JACK_OMTP;
    default:   return false;
    }
}

static bool pin_out_live(HDARealtekState *s, uint32_t pin, uint32_t dac)
{
    const ALCNodeInfo *ni = ninfo(pin);
    ALCNode *n = nstate(s, pin);

    if (!(n->pinctl & 0x40) || n->power != 0) {
        return false;
    }
    if ((n->amp_out[0] & 0x80) && (n->amp_out[1] & 0x80)) {
        return false;
    }
    if ((ni->pincap & (1 << 16)) && !(n->eapd & 0x02)) {
        return false;
    }
    if (ni->nconn == 0 || ni->conn[MIN(n->conn_sel, ni->nconn - 1)] != dac) {
        return false;
    }
    return pin == 0x14 || pin_plugged(s, pin);
}

/* gain of an amp step in dB: (step - ofs) * (stepsize + 1) / 4 */
static double amp_db(uint32_t caps, uint8_t val)
{
    int ofs = caps & 0x7f;
    int stepsize = (caps >> 16) & 0x7f;
    return ((int)(val & 0x7f) - ofs) * (stepsize + 1) / 4.0;
}

/*
 * The live source pin of an ADC's input path and the total gain (dB);
 * 0 if no unmuted path reaches a live source.  The internal mic is always
 * live; the headset mic only with a headset plugged.
 */
static uint32_t adc_source(HDARealtekState *s, uint32_t adc, double *gain_db,
                           bool *muted)
{
    const ALCNodeInfo *ai = ninfo(adc);
    ALCNode *an = nstate(s, adc);
    uint32_t mid = ai->conn[0];
    const ALCNodeInfo *mi = ninfo(mid);
    ALCNode *mn = nstate(s, mid);
    uint32_t pin = 0;

    *muted = (an->amp_in[0][0] & 0x80) && (an->amp_in[0][1] & 0x80);
    *gain_db = amp_db(ai->amp_in_caps, an->amp_in[0][0]);
    if (wtype(mi) == WT_SEL) {
        pin = mi->conn[MIN(mn->conn_sel, mi->nconn - 1)];
    } else {
        for (int i = 0; i < mi->nconn; i++) {
            uint32_t p = mi->conn[i];
            if (!(mn->amp_in[i][0] & 0x80) &&
                ((p == 0x12) || pin_plugged(s, p))) {
                pin = p;
                break;
            }
        }
    }
    if (!pin) {
        return 0;
    }
    if (!(nstate(s, pin)->pinctl & 0x20)) {
        return 0;
    }
    if (pin != 0x12 && !pin_plugged(s, pin)) {
        return 0;
    }
    *gain_db += amp_db(ninfo(pin)->amp_in_caps, nstate(s, pin)->amp_in[0][0]);
    return pin;
}

/* ------------------------------------------------------------------ */
/* streams                                                              */

static uint32_t fmt_rate(uint16_t fmt)
{
    uint32_t base = (fmt & (1 << 14)) ? 44100 : 48000;
    return base * (((fmt >> 11) & 7) + 1) / (((fmt >> 8) & 7) + 1);
}

static uint32_t fmt_frame_bytes(uint16_t fmt)
{
    uint32_t bits = (fmt >> 4) & 7;
    return ((fmt & 0xf) + 1) * (bits == 0 ? 1 : bits == 1 ? 2 : 4);
}

static bool fmt_is_pattern(uint16_t fmt)
{
    return (fmt & 0x00ff) == 0x0011;     /* 16-bit, 2 channels */
}

static void play_check(HDARealtekState *s, uint32_t nid, ALCNode *c,
                       const uint8_t *buf, uint32_t len)
{
    uint64_t frames = 0;

    if (!fmt_is_pattern(c->format)) {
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
            c->pat_bad += c->pat_tail;   /* mismatches followed by good data */
            c->pat_tail = 0;
        } else {
            c->pat_tail++;
        }
        c->phase++;
        frames++;
    }
    if (pin_out_live(s, 0x14, nid)) {
        c->to_speaker += frames;
    }
    if (pin_out_live(s, 0x21, nid)) {
        c->to_headphone += frames;
    }
}

static void capture_fill(HDARealtekState *s, uint32_t nid, ALCNode *c,
                         uint8_t *buf, uint32_t len)
{
    double gain_db;
    bool muted;
    uint32_t src = adc_source(s, nid, &gain_db, &muted);
    double g = pow(10.0, gain_db / 20.0);

    memset(buf, 0, len);
    if (!fmt_is_pattern(c->format)) {
        return;
    }
    for (uint32_t i = 0; i + 4 <= len; i += 4) {
        uint16_t l = 0, r = 0;
        if (src && !muted) {
            l = pat_l(c->phase);
            r = pat_r(c->phase);
            if (fabs(gain_db) > 0.001) {
                l = (uint16_t)(int16_t)lrint(MAX(-32768.0, MIN(32767.0, (int16_t)l * g)));
                r = (uint16_t)(int16_t)lrint(MAX(-32768.0, MIN(32767.0, (int16_t)r * g)));
            }
            c->pat_ok++;
        }
        c->phase++;
        c->pat_frames++;
        buf[i] = l; buf[i + 1] = l >> 8; buf[i + 2] = r; buf[i + 3] = r >> 8;
    }
    c->to_speaker = src;       /* capture: remember the source for the log */
}

static void stream_log(HDARealtekState *s, uint32_t nid, ALCNode *c)
{
    const ALCNodeInfo *ni = ninfo(nid);

    if (wtype(ni) == WT_OUT) {
        fprintf(stderr, "hda-realtek-alc: playback seq %u cvt 0x%02x tag %u fmt 0x%04x "
                "frames %" PRIu64 " pattern ok %" PRIu64 " bad %" PRIu64
                " tail %" PRIu64 " lead-zero %" PRIu64 " speaker %" PRIu64 " headphone %" PRIu64
                " jack %s\n", c->seq, nid, c->stream >> 4, c->format, c->pat_frames,
                c->pat_ok, c->pat_bad, c->pat_tail, c->pat_skipped, c->to_speaker,
                c->to_headphone, jack_names[s->jack]);
    } else {
        fprintf(stderr, "hda-realtek-alc: capture seq %u cvt 0x%02x tag %u fmt 0x%04x "
                "frames %" PRIu64 " pattern %" PRIu64 " source 0x%02x jack %s\n",
                c->seq, nid, c->stream >> 4, c->format, c->pat_frames, c->pat_ok,
                (unsigned)c->to_speaker, jack_names[s->jack]);
    }
}

static void alc_dma_arm(HDARealtekState *s)
{
    for (int i = 0; i < NUM_NODES; i++) {
        if (s->node[i].running) {
            timer_mod(s->dma_timer, qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL) +
                      (int64_t)s->dma_us * 1000);
            return;
        }
    }
    timer_del(s->dma_timer);
}

static void alc_dma_tick(void *opaque)
{
    HDARealtekState *s = opaque;
    int64_t now = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);
    uint8_t buf[4096];

    for (int i = 0; i < NUM_NODES; i++) {
        uint32_t nid = NID_FIRST + i;
        ALCNode *c = &s->node[i];
        const ALCNodeInfo *ni = ninfo(nid);
        bool output = wtype(ni) == WT_OUT;
        uint8_t tag = c->stream >> 4;
        bool lead = true;
        uint64_t due;
        uint32_t fb;

        if (!c->running) {
            continue;
        }
        /*
         * Converters bound to the same stream tag all receive the same link
         * samples (Linux runs the speaker and headphone DACs on one stream):
         * the first running converter on a tag paces the single transfer
         * and every converter on the tag sees the data.
         */
        if (output) {
            for (int k = 0; k < i; k++) {
                if (s->node[k].running && (s->node[k].stream >> 4) == tag &&
                    wtype(ninfo(NID_FIRST + k)) == WT_OUT) {
                    lead = false;
                    break;
                }
            }
            if (!lead) {
                continue;
            }
        }
        fb = fmt_frame_bytes(c->format);
        due = muldiv64(now - c->start_ns, fmt_rate(c->format),
                       NANOSECONDS_PER_SECOND);
        while (c->running && c->frames_done < due) {
            uint32_t frames = MIN(due - c->frames_done, sizeof(buf) / fb);
            uint32_t n = frames * fb;
            if (!output) {
                capture_fill(s, nid, c, buf, n);
            }
            if (!hda_codec_xfer(&s->hda, tag, output, buf, n)) {
                for (int k = i; k < NUM_NODES; k++) {
                    ALCNode *o = &s->node[k];
                    if (o->running && (o->stream >> 4) == tag &&
                        wtype(ninfo(NID_FIRST + k)) == wtype(ni)) {
                        o->running = false;
                        stream_log(s, NID_FIRST + k, o);
                    }
                }
                break;
            }
            if (output) {
                for (int k = i; k < NUM_NODES; k++) {
                    ALCNode *o = &s->node[k];
                    if (o->running && (o->stream >> 4) == tag &&
                        wtype(ninfo(NID_FIRST + k)) == WT_OUT) {
                        play_check(s, NID_FIRST + k, o, buf, n);
                        o->frames_done += frames;
                    }
                }
            } else {
                c->frames_done += frames;
            }
        }
    }
    alc_dma_arm(s);
}

static void alc_stream(HDACodecDevice *hda, uint32_t stnr, bool running,
                       bool output)
{
    HDARealtekState *s = HDA_REALTEK_ALC(hda);

    if (running) {
        s->stream_seq++;
    }
    for (int i = 0; i < NUM_NODES; i++) {
        uint32_t nid = NID_FIRST + i;
        const ALCNodeInfo *ni = ninfo(nid);
        ALCNode *c = &s->node[i];
        int t = wtype(ni);

        if (!((output && t == WT_OUT) || (!output && t == WT_IN)) ||
            stnr == 0 || (c->stream >> 4) != stnr) {
            continue;
        }
        if (running && !c->running) {
            c->running = true;
            c->start_ns = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);
            c->frames_done = 0;
            c->have_phase = false;
            c->phase = 0;
            c->pat_frames = c->pat_ok = c->pat_bad = c->pat_skipped = 0;
            c->pat_tail = 0;
            c->to_speaker = c->to_headphone = 0;
            c->seq = s->stream_seq;
            dbg(s, 1, "cvt 0x%02x stream %u start fmt 0x%04x", nid, stnr, c->format);
        } else if (!running && c->running) {
            c->running = false;
            stream_log(s, nid, c);
        }
    }
    alc_dma_arm(s);
}

/* ------------------------------------------------------------------ */
/* jack                                                                 */

static void alc_jack_event(HDARealtekState *s)
{
    ALCNode *hp = nstate(s, 0x21);

    /*
     * Presence detect works in every power state (pin sense is powered from
     * the AFG; EPSS keeps D3 context).  With the link up the codec sends the
     * unsolicited response in any state; with the link in reset the bus turns
     * it into an SDI wake (intel-hda: STATESTS + PME).
     */
    if (hp->unsol & 0x80) {
        /* tag in 31:26; Realtek sets nothing else for a presence change */
        hda_codec_response(&s->hda, false, (uint32_t)(hp->unsol & 0x3f) << 26);
    }
}

static char *alc_get_jack(Object *obj, Error **errp)
{
    return g_strdup(jack_names[HDA_REALTEK_ALC(obj)->jack]);
}

static void alc_set_jack(Object *obj, const char *val, Error **errp)
{
    HDARealtekState *s = HDA_REALTEK_ALC(obj);

    for (int i = 0; i < (int)ARRAY_SIZE(jack_names); i++) {
        if (!strcmp(val, jack_names[i])) {
            bool presence_changed = (s->jack == JACK_NONE) != (i == JACK_NONE);
            s->jack = i;
            dbg(s, 1, "jack %s", val);
            if (presence_changed) {
                alc_jack_event(s);
            }
            return;
        }
    }
    error_setg(errp, "jack must be none, headphone, headset or headset-omtp");
}

/* ------------------------------------------------------------------ */
/* verbs                                                                */

static uint32_t alc_param(HDARealtekState *s, uint32_t nid, uint32_t par)
{
    const ALCNodeInfo *ni;

    if (nid == 0) {
        switch (par) {
        case 0x00: return s->vendor_id;
        case 0x02: return 0x00100002;                /* revision [DARP8] */
        case 0x04: return 0x00010001;                /* AFG at 1 */
        }
        return 0;
    }
    if (nid == 1) {
        switch (par) {
        case 0x04: return (NID_FIRST << 16) | NUM_NODES;
        case 0x05: return 0x00000101;                /* AFG, unsol capable [NUC11] */
        case 0x08: return 0x00000808;                /* AFG caps: delays (guess) */
        case 0x0a: return 0x000e0560;                /* default PCM [NUC11] */
        case 0x0b: return 0x00000001;
        case 0x0f: return 0xc000001f;                /* D0-D3 D3cold CLKSTOP EPSS */
        case 0x11: return 0x40000003;                /* 3 GPIOs, unsol [NUC11] */
        }
        return 0;
    }
    ni = ninfo(nid);
    if (!ni) {
        return 0;
    }
    switch (par) {
    case 0x09: return ni->wcaps;
    case 0x0a: return (wtype(ni) == WT_OUT || wtype(ni) == WT_IN) ? ni->pcm : 0;
    case 0x0b: return (wtype(ni) == WT_OUT || wtype(ni) == WT_IN) ? 1 : 0;
    case 0x0c: return ni->pincap;
    case 0x0d: return ni->amp_in_caps;
    case 0x0e: return ni->nconn;
    case 0x0f: return wtype(ni) == WT_VEND ? 0 : 0x8000000f; /* D0-D3 EPSS */
    case 0x10: return nid == 0x20 ? 0x00005b00 : 0;          /* ncoeff 91 */
    case 0x12: return ni->amp_out_caps;
    case 0x13: return 0;
    }
    return 0;
}

static void node_reset(HDARealtekState *s, uint32_t nid, bool keep_config)
{
    const ALCNodeInfo *ni = ninfo(nid);
    ALCNode *n = nstate(s, nid);
    uint32_t config = n->config;

    memset(n, 0, sizeof(*n));
    for (int i = 0; i < MAX_CONN; i++) {
        n->amp_in[i][0] = n->amp_in[i][1] = ni->amp_in_reset;
    }
    n->amp_out[0] = n->amp_out[1] = ni->amp_out_reset;
    if (ni->pincap & (1 << 16)) {
        n->eapd = 0x02;                              /* EAPD 0x2 [NUC11] */
    }
    n->config = keep_config ? config : ni->config;
}

/* full power-on reset */
static void alc_reset_state(HDARealtekState *s, bool keep_config)
{
    for (uint32_t nid = NID_FIRST; nid <= NID_LAST; nid++) {
        node_reset(s, nid, keep_config);
    }
    s->afg_power = 0;
    if (!keep_config) {
        s->subsystem = s->subsystem_prop;
    }
    s->gpio_data = s->gpio_mask = s->gpio_dir = 0;
    s->gpio_wake = s->gpio_unsol = s->gpio_sticky = 0;
    s->beep = 0;
    if (s->dma_timer) {
        timer_del(s->dma_timer);
    }
}

static uint32_t amp_get(ALCNode *n, const ALCNodeInfo *ni, uint32_t payload)
{
    bool out = payload & 0x8000;
    int ch = (payload & 0x2000) ? 0 : 1;
    int idx = payload & 0xf;

    if (out) {
        return ni->amp_out_caps ? n->amp_out[ch] : 0;
    }
    if (!ni->amp_in_caps || idx >= MAX_CONN) {
        return 0;
    }
    return n->amp_in[idx][ch];
}

static void amp_set(ALCNode *n, const ALCNodeInfo *ni, uint32_t payload)
{
    int idx = (payload >> 8) & 0xf;
    uint8_t v = payload & 0xff;

    if ((payload & 0x8000) && ni->amp_out_caps) {
        if (payload & 0x2000) {
            n->amp_out[0] = v;
        }
        if (payload & 0x1000) {
            n->amp_out[1] = v;
        }
    }
    if ((payload & 0x4000) && ni->amp_in_caps && idx < MAX_CONN) {
        if (payload & 0x2000) {
            n->amp_in[idx][0] = v;
        }
        if (payload & 0x1000) {
            n->amp_in[idx][1] = v;
        }
    }
}

static uint32_t conn_list(const ALCNodeInfo *ni, uint32_t off)
{
    uint32_t r = 0;

    for (int i = 0; i < 4 && off + i < ni->nconn; i++) {
        r |= (uint32_t)ni->conn[off + i] << (8 * i);
    }
    return r;
}

static uint32_t coef_verb(HDARealtekState *s, int slot, uint32_t verb,
                          uint32_t payload, bool *handled)
{
    uint32_t r = 0;

    *handled = true;
    switch (verb) {
    case 0x5:                                         /* set coef index */
        s->coef_idx[slot] = payload & 0xff;
        break;
    case 0xd:                                         /* get coef index */
        r = s->coef_idx[slot];
        break;
    case 0x4:                                         /* set proc coef */
        if (s->coef_idx[slot] < NUM_COEF) {
            s->coef[slot][s->coef_idx[slot]] = payload;
        }
        s->coef_idx[slot]++;
        break;
    case 0xc:                                         /* get proc coef */
        r = alc_coef_read(s, slot, s->coef_idx[slot]);
        s->coef_idx[slot]++;
        break;
    default:
        *handled = false;
    }
    return r;
}

static void alc_command(HDACodecDevice *hda, uint32_t nid, uint32_t data)
{
    HDARealtekState *s = HDA_REALTEK_ALC(hda);
    const ALCNodeInfo *ni;
    ALCNode *n;
    uint32_t verb, payload, resp = 0;
    uint32_t v4 = (data >> 16) & 0xf;
    int slot = coef_slot(nid);
    bool handled = false;

    /* 4-bit verbs with a 16-bit payload: 2/A format, 3/B amp, 4/C 5/D coef */
    if (v4 == 0x2 || v4 == 0xa || v4 == 0x3 || v4 == 0xb ||
        v4 == 0x4 || v4 == 0xc || v4 == 0x5 || v4 == 0xd) {
        verb = v4;
        payload = data & 0xffff;
    } else {
        verb = (data >> 8) & 0xfff;
        payload = data & 0xff;
    }

    if (slot >= 0 && verb < 0x10) {
        resp = coef_verb(s, slot, verb, payload, &handled);
        if (handled) {
            goto done;
        }
    }
    if (verb == 0xf00) {
        resp = alc_param(s, nid, payload);
        goto done;
    }
    if (nid == 1) {
        switch (verb) {
        case 0xf05:
            resp = (s->afg_power << 4) | s->afg_power | (1 << 9);  /* CLK_STOP_OK */
            break;
        case 0x705: s->afg_power = payload & 0xf; break;
        case 0xf20: resp = s->subsystem; break;
        case 0x720: case 0x721: case 0x722: case 0x723: {
            int sh = (verb - 0x720) * 8;
            s->subsystem = (s->subsystem & ~(0xffu << sh)) | (payload << sh);
            break;
        }
        case 0xf15: resp = s->gpio_data; break;
        case 0x715: s->gpio_data = payload & 7; break;
        case 0xf16: resp = s->gpio_mask; break;
        case 0x716: s->gpio_mask = payload & 7; break;
        case 0xf17: resp = s->gpio_dir; break;
        case 0x717: s->gpio_dir = payload & 7; break;
        case 0xf18: resp = s->gpio_wake; break;
        case 0x718: s->gpio_wake = payload & 7; break;
        case 0xf19: resp = s->gpio_unsol; break;
        case 0x719: s->gpio_unsol = payload & 7; break;
        case 0xf1a: resp = s->gpio_sticky; break;
        case 0x71a: s->gpio_sticky = payload & 7; break;
        case 0xf0a: resp = s->beep; break;
        case 0x70a: s->beep = payload; break;
        case 0x7ff:                                    /* function reset */
            /* pin configs and the subsystem ID are what the firmware
             * programmed and survive a function group reset */
            alc_reset_state(s, true);
            break;
        default:
            qemu_log_mask(LOG_UNIMP, "hda-realtek-alc: AFG verb 0x%03x\n", verb);
        }
        goto done;
    }
    ni = ninfo(nid);
    if (!ni || wtype(ni) == WT_VEND) {
        if (slot < 0) {
            qemu_log_mask(LOG_GUEST_ERROR, "hda-realtek-alc: verb 0x%x to "
                          "nid 0x%x\n", verb, nid);
        }
        goto done;
    }
    n = nstate(s, nid);
    switch (verb) {
    case 0xa: resp = n->format; break;
    case 0x2: n->format = payload; break;
    case 0xb: resp = amp_get(n, ni, payload); break;
    case 0x3: amp_set(n, ni, payload); break;
    case 0xf01: resp = n->conn_sel; break;
    case 0x701:
        if (payload < ni->nconn) {
            n->conn_sel = payload;
        }
        break;
    case 0xf02: resp = conn_list(ni, payload); break;
    case 0xf05: resp = (n->power << 4) | n->power; break;
    case 0x705: n->power = payload & 0xf; break;
    case 0xf06: resp = n->stream; break;
    case 0x706: n->stream = payload; break;
    case 0xf07: resp = n->pinctl; break;
    case 0x707: n->pinctl = payload; break;
    case 0xf08: resp = n->unsol; break;
    case 0x708: n->unsol = payload & 0xbf; break;
    case 0xf09:
        resp = (wtype(ni) == WT_PIN && (ni->pincap & 0x4) && pin_plugged(s, nid))
               ? 0x80000000 : 0;
        break;
    case 0x709: break;                                  /* execute sense */
    case 0xf0c: resp = n->eapd; break;
    case 0x70c: n->eapd = payload & 0x07; break;
    case 0xf0d: resp = n->dig1 | (n->dig2 << 8) | (n->dig3 << 16); break;
    case 0x70d: n->dig1 = payload; break;
    case 0x70e: n->dig2 = payload; break;
    case 0x73e: n->dig3 = payload; break;
    case 0xf1c: resp = n->config; break;
    case 0x71c: case 0x71d: case 0x71e: case 0x71f: {
        int sh = (verb - 0x71c) * 8;
        n->config = (n->config & ~(0xffu << sh)) | (payload << sh);
        break;
    }
    case 0xf2d: resp = 0; break;                        /* converter channel count */
    case 0x72d: break;
    default:
        qemu_log_mask(LOG_UNIMP, "hda-realtek-alc: nid 0x%02x verb 0x%03x\n",
                      nid, verb);
    }
done:
    dbg(s, 2, "nid 0x%02x verb 0x%03x payload 0x%04x -> 0x%08x", nid, verb,
        payload, resp);
    hda_codec_response(hda, true, resp);
}

/* ------------------------------------------------------------------ */

static void alc_init(HDACodecDevice *hda, Error **errp)
{
    HDARealtekState *s = HDA_REALTEK_ALC(hda);

    if (!s->dma_us) {
        s->dma_us = 1000;
    }
    s->dma_timer = timer_new_ns(QEMU_CLOCK_VIRTUAL, alc_dma_tick, s);
    coef_reset(s);
    alc_reset_state(s, false);
}

static void alc_exit(HDACodecDevice *hda)
{
    HDARealtekState *s = HDA_REALTEK_ALC(hda);

    timer_free(s->dma_timer);
    s->dma_timer = NULL;
}

static void alc_reset(DeviceState *dev)
{
    HDARealtekState *s = HDA_REALTEK_ALC(dev);
    HDACodecBus *bus = HDA_BUS(qdev_get_parent_bus(dev));

    /*
     * A link reset keeps the codec's context when the AFG is in D3 (the
     * AFG reports EPSS); the controller's DMA engines are reset, so no
     * stream runs.  The firmware-programmed pin configs, subsystem ID and
     * coefficients survive any link reset.  Power-on: full reset.
     */
    if (bus->link_reset) {
        for (int i = 0; i < NUM_NODES; i++) {
            if (s->node[i].running) {
                s->node[i].running = false;
                stream_log(s, NID_FIRST + i, &s->node[i]);
            }
        }
        if (s->dma_timer) {
            timer_del(s->dma_timer);
        }
        if (s->afg_power == 3) {
            dbg(s, 1, "link reset in D3: context kept");
            return;
        }
        alc_reset_state(s, true);
        return;
    }
    coef_reset(s);
    alc_reset_state(s, false);
}

static const VMStateDescription vmstate_alc_node = {
    .name = "hda-realtek-alc-node",
    .version_id = 1,
    .fields = (const VMStateField[]) {
        VMSTATE_UINT8(pinctl, ALCNode),
        VMSTATE_UINT8(conn_sel, ALCNode),
        VMSTATE_UINT8(eapd, ALCNode),
        VMSTATE_UINT8(unsol, ALCNode),
        VMSTATE_UINT8(power, ALCNode),
        VMSTATE_UINT8_2DARRAY(amp_in, ALCNode, MAX_CONN, 2),
        VMSTATE_UINT8_ARRAY(amp_out, ALCNode, 2),
        VMSTATE_UINT32(config, ALCNode),
        VMSTATE_UINT16(format, ALCNode),
        VMSTATE_UINT8(stream, ALCNode),
        VMSTATE_UINT8(dig1, ALCNode),
        VMSTATE_UINT8(dig2, ALCNode),
        VMSTATE_UINT8(dig3, ALCNode),
        VMSTATE_BOOL(running, ALCNode),
        VMSTATE_INT64(start_ns, ALCNode),
        VMSTATE_UINT64(frames_done, ALCNode),
        VMSTATE_BOOL(have_phase, ALCNode),
        VMSTATE_UINT32(phase, ALCNode),
        VMSTATE_UINT64(pat_frames, ALCNode),
        VMSTATE_UINT64(pat_ok, ALCNode),
        VMSTATE_UINT64(pat_bad, ALCNode),
        VMSTATE_UINT64(pat_tail, ALCNode),
        VMSTATE_UINT64(pat_skipped, ALCNode),
        VMSTATE_UINT64(to_speaker, ALCNode),
        VMSTATE_UINT64(to_headphone, ALCNode),
        VMSTATE_UINT32(seq, ALCNode),
        VMSTATE_END_OF_LIST()
    }
};

static int alc_post_load(void *opaque, int version)
{
    alc_dma_arm(opaque);
    return 0;
}

static const VMStateDescription vmstate_alc = {
    .name = "hda-realtek-alc",
    .version_id = 1,
    .post_load = alc_post_load,
    .fields = (const VMStateField[]) {
        VMSTATE_STRUCT_ARRAY(node, HDARealtekState, NUM_NODES, 0,
                             vmstate_alc_node, ALCNode),
        VMSTATE_UINT8(afg_power, HDARealtekState),
        VMSTATE_UINT32(subsystem, HDARealtekState),
        VMSTATE_UINT8(gpio_data, HDARealtekState),
        VMSTATE_UINT8(gpio_mask, HDARealtekState),
        VMSTATE_UINT8(gpio_dir, HDARealtekState),
        VMSTATE_UINT8(gpio_wake, HDARealtekState),
        VMSTATE_UINT8(gpio_unsol, HDARealtekState),
        VMSTATE_UINT8(gpio_sticky, HDARealtekState),
        VMSTATE_UINT8(beep, HDARealtekState),
        VMSTATE_UINT16_2DARRAY(coef, HDARealtekState, COEF_NODES, NUM_COEF),
        VMSTATE_UINT8_ARRAY(coef_idx, HDARealtekState, COEF_NODES),
        VMSTATE_UINT8(jack, HDARealtekState),
        VMSTATE_UINT32(stream_seq, HDARealtekState),
        VMSTATE_TIMER_PTR(dma_timer, HDARealtekState),
        VMSTATE_END_OF_LIST()
    }
};

static const Property alc_properties[] = {
    DEFINE_PROP_UINT32("vendor-id", HDARealtekState, vendor_id, 0x10ec0256),
    DEFINE_PROP_UINT32("subsystem-id", HDARealtekState, subsystem_prop,
                       0x15587716),
    DEFINE_PROP_UINT32("dma-us", HDARealtekState, dma_us, 1000),
    DEFINE_PROP_UINT32("debug", HDARealtekState, debug, 0),
};

static void alc_class_init(ObjectClass *klass, const void *data)
{
    DeviceClass *dc = DEVICE_CLASS(klass);
    HDACodecDeviceClass *k = HDA_CODEC_DEVICE_CLASS(klass);

    k->init = alc_init;
    k->exit = alc_exit;
    k->command = alc_command;
    k->stream = alc_stream;
    set_bit(DEVICE_CATEGORY_SOUND, dc->categories);
    dc->desc = "Realtek ALC256 HDA codec (System76 darp8 configuration)";
    device_class_set_legacy_reset(dc, alc_reset);
    dc->vmsd = &vmstate_alc;
    device_class_set_props(dc, alc_properties);
    object_class_property_add_str(klass, "jack", alc_get_jack, alc_set_jack);
}

static const TypeInfo alc_info = {
    .name          = TYPE_HDA_REALTEK_ALC,
    .parent        = TYPE_HDA_CODEC_DEVICE,
    .instance_size = sizeof(HDARealtekState),
    .class_init    = alc_class_init,
};

static void alc_register_types(void)
{
    type_register_static(&alc_info);
}

type_init(alc_register_types)
