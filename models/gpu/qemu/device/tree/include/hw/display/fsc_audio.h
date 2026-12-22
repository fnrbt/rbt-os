/*
 * fsc display-audio link: lets an HDA codec model (hda-intel-hdmi) read the
 * per-transcoder audio state that the GPU model's display engine holds
 * (AUD_PIN_ELD_CP_VLD, the hardware ELD buffer, transcoder -> DDI routing).
 *
 * The GPU model provides it through the optional export (fsc_pci_model.h)
 *   int fakegpu_audio_pin(void *m, int trans, uint32_t *flags,
 *                         uint8_t *eld, int eld_max);
 */
#ifndef HW_DISPLAY_FSC_AUDIO_H
#define HW_DISPLAY_FSC_AUDIO_H

#include "qom/object.h"

#define FSC_AUDIO_PD          (1u << 0)   /* presence detect */
#define FSC_AUDIO_ELDV        (1u << 1)   /* ELD valid */
#define FSC_AUDIO_OUT_EN      (1u << 2)   /* audio output enabled */
#define FSC_AUDIO_ELD_DW(f)   (((f) >> 8) & 0xff)
#define FSC_AUDIO_PORT(f)     (((f) >> 16) & 0xff)  /* i915 enum port, 0xff = none */

/*
 * Query transcoder @trans (0..3 = A..D) of the fsc-pci-model/fsc-intel-gpu
 * instance @obj.  Returns the model's answer (ELD byte count, 0 = no valid
 * ELD, -1 = trans out of range), or -2 when @obj is not a started fsc model
 * with the fakegpu_audio_pin export.  Call with the BQL held.
 */
int fsc_model_audio_pin(Object *obj, int trans, uint32_t *flags,
                        uint8_t *eld, int eld_max);

#endif
