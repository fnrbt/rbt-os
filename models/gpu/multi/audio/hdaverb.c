/* hdaverb: send HDA verbs through the hwdep interface (CONFIG_SND_HDA_HWDEP)
 * and print the responses; used by the audio guest check to read codec
 * state the driver programmed (e.g. Realtek coefficients).
 * usage: hdaverb DEV NID VERB PARAM [NID VERB PARAM ...]
 *   VERB 12-bit (e.g. 0xf09) with an 8-bit PARAM, or 4-bit (0x2..0xd) with
 *   a 16-bit PARAM.   coef read:  hdaverb /dev/snd/hwC0D0 0x20 0x5 0x45 0x20 0xc 0
 * prints one "0xNN 0xVVV 0xPPPP -> 0xRRRRRRRR" line per verb. */
#include <stdio.h>
#include <stdint.h>
#include <stdlib.h>
#include <fcntl.h>
#include <unistd.h>
#include <sys/ioctl.h>

struct hda_verb_ioctl { uint32_t verb, res; };
#define HDA_IOCTL_VERB_WRITE _IOWR('H', 0x11, struct hda_verb_ioctl)

int main(int argc, char **argv)
{
    if (argc < 5 || (argc - 2) % 3) {
        fprintf(stderr, "usage: hdaverb DEV NID VERB PARAM...\n");
        return 2;
    }
    int fd = open(argv[1], O_RDWR);
    if (fd < 0) { perror("hdaverb: open"); return 1; }
    for (int i = 2; i + 2 < argc; i += 3) {
        uint32_t nid = strtoul(argv[i], NULL, 0), verb = strtoul(argv[i + 1], NULL, 0);
        uint32_t par = strtoul(argv[i + 2], NULL, 0);
        /* the ioctl takes nid << 24 | verb << 8 | param (12-bit verb) or
         * nid << 24 | verb << 16 | param (4-bit verb) */
        uint32_t v = verb < 0x10 ? (nid << 24) | (verb << 16) | (par & 0xffff)
                                 : (nid << 24) | (verb << 8) | (par & 0xff);
        struct hda_verb_ioctl x = { v, 0 };
        if (ioctl(fd, HDA_IOCTL_VERB_WRITE, &x) < 0) { perror("hdaverb: ioctl"); return 1; }
        printf("0x%02x 0x%03x 0x%04x -> 0x%08x\n", nid, verb, par, x.res);
    }
    return 0;
}
