/* pcmio: raw ALSA PCM play/record through the kernel ioctls, for oracle guests
 * without alsa-lib (the test pattern comes from and goes to uac2pat).
 *   pcmio play DEV RATE BITS CHANNELS < raw      16 = S16_LE, 24 = S24_3LE
 *   pcmio rec  DEV RATE BITS CHANNELS FRAMES > raw
 * Periods of rate/10 frames, buffer of 4.  Any xrun is a failure. */
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <unistd.h>
#include <sound/asound.h>

static struct snd_interval *ival(struct snd_pcm_hw_params *p, int k)
{
    return &p->intervals[k - SNDRV_PCM_HW_PARAM_FIRST_INTERVAL];
}
static void setmask(struct snd_pcm_hw_params *p, int k, unsigned v)
{
    struct snd_mask *m = &p->masks[k - SNDRV_PCM_HW_PARAM_FIRST_MASK];
    memset(m, 0, sizeof *m);
    m->bits[v / 32] = 1u << (v % 32);
}
static void setint(struct snd_pcm_hw_params *p, int k, unsigned v)
{
    struct snd_interval *i = ival(p, k);
    memset(i, 0, sizeof *i);
    i->min = i->max = v;
    i->integer = 1;
}
static int die(const char *what)
{
    fprintf(stderr, "pcmio: %s: %s\n", what, strerror(errno));
    return 1;
}

int main(int argc, char **argv)
{
    int rec = argc == 7 && !strcmp(argv[1], "rec");
    if (!rec && !(argc == 6 && !strcmp(argv[1], "play"))) {
        fprintf(stderr, "usage: pcmio play DEV RATE BITS CH | rec DEV RATE BITS CH FRAMES\n");
        return 2;
    }
    unsigned rate = atoi(argv[3]), bits = atoi(argv[4]), ch = atoi(argv[5]);
    unsigned fb = bits / 8 * ch, period = rate / 10, buffer = period * 4;
    int fd = open(argv[2], O_RDWR);
    if (fd < 0)
        return die("open");
    struct snd_pcm_hw_params p;
    memset(&p, 0, sizeof p);
    for (size_t i = 0; i < sizeof p.masks / sizeof p.masks[0]; i++)
        memset(&p.masks[i], 0xff, sizeof p.masks[i]);
    for (size_t i = 0; i < sizeof p.intervals / sizeof p.intervals[0]; i++)
        p.intervals[i].max = UINT_MAX;
    p.rmask = ~0u;
    p.info = ~0u;
    setmask(&p, SNDRV_PCM_HW_PARAM_ACCESS, SNDRV_PCM_ACCESS_RW_INTERLEAVED);
    setmask(&p, SNDRV_PCM_HW_PARAM_FORMAT, bits == 24 ? SNDRV_PCM_FORMAT_S24_3LE : SNDRV_PCM_FORMAT_S16_LE);
    setint(&p, SNDRV_PCM_HW_PARAM_CHANNELS, ch);
    setint(&p, SNDRV_PCM_HW_PARAM_RATE, rate);
    setint(&p, SNDRV_PCM_HW_PARAM_PERIOD_SIZE, period);
    setint(&p, SNDRV_PCM_HW_PARAM_BUFFER_SIZE, buffer);
    if (ioctl(fd, SNDRV_PCM_IOCTL_HW_PARAMS, &p) < 0)
        return die("HW_PARAMS");
    if (ioctl(fd, SNDRV_PCM_IOCTL_PREPARE) < 0)
        return die("PREPARE");
    char *buf = malloc((size_t)buffer * fb);
    if (rec) {
        unsigned left = strtoul(argv[6], NULL, 0);
        while (left) {
            struct snd_xferi x = { .buf = buf, .frames = left < period ? left : period };
            if (ioctl(fd, SNDRV_PCM_IOCTL_READI_FRAMES, &x) < 0)
                return die("READI");
            if (fwrite(buf, fb, x.result, stdout) != (size_t)x.result)
                return die("write");
            left -= x.result;
        }
        return fflush(stdout) ? die("flush") : 0;
    }
    size_t n;
    while ((n = fread(buf, fb, buffer, stdin)) > 0) {
        struct snd_xferi x = { .buf = buf, .frames = n };
        if (ioctl(fd, SNDRV_PCM_IOCTL_WRITEI_FRAMES, &x) < 0)
            return die("WRITEI");
        if ((size_t)x.result != n) {
            errno = EIO;
            return die("short WRITEI");
        }
    }
    if (ioctl(fd, SNDRV_PCM_IOCTL_DRAIN) < 0)
        return die("DRAIN");
    return 0;
}
