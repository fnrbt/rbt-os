/* hda_pins: read the iDisp codec's own view of its pins through the HDA
 * hwdep verb ioctl (CONFIG_SND_HDA_HWDEP), independent of the i915 audio
 * component: pin sense (PD/ELDV, from AUD_PIN_ELD_CP_VLD) and, when the ELD
 * is valid, the ELD bytes from the hardware ELD buffer (verb 0xf2f).
 * usage: hda_pins [/dev/snd/hwC0D2]
 * (the hwdep ioctl takes nid << 24 | verb << 8 | param)
 * output: "pin 0xNN pd=X eldv=Y [name=MONITOR] [eld=HEX]" per pin. */
#include <stdio.h>
#include <stdint.h>
#include <fcntl.h>
#include <unistd.h>
#include <sys/ioctl.h>

struct hda_verb_ioctl { uint32_t verb, res; };
#define HDA_IOCTL_VERB_WRITE _IOWR('H', 0x11, struct hda_verb_ioctl)

static int fd;
static uint32_t verb(int nid, int v, int p)
{
    struct hda_verb_ioctl x = { ((uint32_t)nid << 24) | ((uint32_t)v << 8) | (uint32_t)p, 0 };
    if (ioctl(fd, HDA_IOCTL_VERB_WRITE, &x) < 0) return 0xffffffffu;
    return x.res;
}

int main(int argc, char **argv)
{
    static const int pins[] = { 0x04, 0x06, 0x08, 0x0a, 0x0b, 0x0c, 0x0d, 0x0e, 0x0f };
    fd = open(argc > 1 ? argv[1] : "/dev/snd/hwC0D2", O_RDWR);
    if (fd < 0) { perror("open hwdep"); return 1; }
    for (unsigned i = 0; i < sizeof pins / sizeof pins[0]; i++) {
        uint32_t s = verb(pins[i], 0xf09, 0);
        int pd = !!(s & 0x80000000u), eldv = !!(s & 0x40000000u);
        printf("pin 0x%02x pd=%d eldv=%d", pins[i], pd, eldv);
        if (eldv) {
            uint8_t e[84]; int n = 0;
            for (int k = 0; k < 84; k++) {
                uint32_t r = verb(pins[i], 0xf2f, k);
                e[k] = r & 0xff;
                if (r & 0x80000000u) n = k + 1;
            }
            /* ELD header: byte 2 = baseline length in dwords */
            if (n > 4 && 4 + e[2] * 4 < n) n = 4 + e[2] * 4;
            int mnl = n > 4 ? e[4] & 0x1f : 0;
            printf(" name=");
            for (int k = 0; k < mnl && 20 + k < n; k++) putchar(e[20 + k]);
            printf(" eld=");
            for (int k = 0; k < n; k++) printf("%02x", e[k]);
        }
        putchar('\n');
    }
    return 0;
}
