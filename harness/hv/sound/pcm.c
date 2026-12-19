/* Exercise the guest's real ALSA PCM ABI without a userspace sound server. */
#include <errno.h>
#include <fcntl.h>
#include <glob.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <unistd.h>
#include <sound/asound.h>

#define PERIOD 1024u
#define PERIODS 8u
#define FRAMES (32u * PERIOD)
#define TAIL (4u * PERIOD)

static void fail(const char *what)
{
    perror(what);
    exit(EXIT_FAILURE);
}

static void pcm_fail(int fd, unsigned period, const char *what)
{
    int error = errno;
    struct snd_pcm_status status = {0};
    if (!ioctl(fd, SNDRV_PCM_IOCTL_STATUS, &status))
        fprintf(stderr, "PCM at period %u: state=%d appl=%lu hw=%lu\n",
                period, status.state, status.appl_ptr, status.hw_ptr);
    errno = error;
    fail(what);
}

static void mask(struct snd_pcm_hw_params *p, unsigned param, unsigned val)
{
    struct snd_mask *m = p->masks + param - SNDRV_PCM_HW_PARAM_FIRST_MASK;
    memset(m, 0, sizeof(*m));
    m->bits[val / 32] = 1u << (val % 32);
}

static void interval(struct snd_pcm_hw_params *p, unsigned param, unsigned val)
{
    struct snd_interval *i = p->intervals + param - SNDRV_PCM_HW_PARAM_FIRST_INTERVAL;
    *i = (struct snd_interval){.min = val, .max = val, .integer = 1};
}

static void params(struct snd_pcm_hw_params *p, unsigned rate)
{
    memset(p, 0, sizeof(*p));
    memset(p->masks, 255, sizeof(p->masks));
    for (size_t i = 0; i < sizeof(p->intervals) / sizeof(p->intervals[0]); i++)
        p->intervals[i].max = UINT32_MAX;
    p->rmask = UINT32_MAX;
    mask(p, SNDRV_PCM_HW_PARAM_ACCESS, SNDRV_PCM_ACCESS_RW_INTERLEAVED);
    mask(p, SNDRV_PCM_HW_PARAM_FORMAT, SNDRV_PCM_FORMAT_S16_LE);
    mask(p, SNDRV_PCM_HW_PARAM_SUBFORMAT, SNDRV_PCM_SUBFORMAT_STD);
    interval(p, SNDRV_PCM_HW_PARAM_CHANNELS, 2);
    interval(p, SNDRV_PCM_HW_PARAM_RATE, rate);
    interval(p, SNDRV_PCM_HW_PARAM_PERIOD_SIZE, PERIOD);
    interval(p, SNDRV_PCM_HW_PARAM_PERIODS, PERIODS);
    interval(p, SNDRV_PCM_HW_PARAM_BUFFER_SIZE, PERIOD * PERIODS);
}

static uint16_t left(unsigned n)
{
    return (n * 3091u + 0x1234u) & 0x7fffu;
}

int main(void)
{
    glob_t nodes = {0};
    if (glob("/dev/snd/pcmC*D*p", 0, NULL, &nodes) || nodes.gl_pathc != 1) {
        fputs("HVSOUND: expected exactly one ALSA playback device\n", stderr);
        return EXIT_FAILURE;
    }
    int fd = open(nodes.gl_pathv[0], O_WRONLY);
    if (fd < 0) fail("ALSA playback open");
    globfree(&nodes);
    if (glob("/dev/snd/pcmC*D*c", 0, NULL, &nodes) != GLOB_NOMATCH) {
        fputs("HVSOUND: no capture device was granted\n", stderr);
        return EXIT_FAILURE;
    }
    globfree(&nodes);
    struct snd_pcm_info info = {0};
    if (ioctl(fd, SNDRV_PCM_IOCTL_INFO, &info) < 0) fail("PCM INFO");
    struct snd_pcm_hw_params hw;
    params(&hw, 12345);
    if (ioctl(fd, SNDRV_PCM_IOCTL_HW_PARAMS, &hw) != -1 || errno != EINVAL) {
        fputs("HVSOUND: invalid sample rate was not rejected\n", stderr);
        return EXIT_FAILURE;
    }
    params(&hw, 48000);
    if (ioctl(fd, SNDRV_PCM_IOCTL_HW_PARAMS, &hw) < 0) fail("PCM HW_PARAMS");
    struct snd_pcm_sw_params sw = {
        .avail_min = PERIOD, .start_threshold = PERIOD * PERIODS,
        .stop_threshold = PERIOD * PERIODS, .boundary = PERIOD * PERIODS,
    };
    while (sw.boundary * 2 < (1ul << 30)) sw.boundary *= 2;
    if (ioctl(fd, SNDRV_PCM_IOCTL_SW_PARAMS, &sw) < 0) fail("PCM SW_PARAMS");
    if (ioctl(fd, SNDRV_PCM_IOCTL_PREPARE) < 0) fail("PCM PREPARE");
    if (ioctl(fd, SNDRV_PCM_IOCTL_RESET) < 0) fail("PCM RESET");
    // Let the emulator finish its last host audio callback before shutdown.
    for (unsigned period = 0; period < (FRAMES + TAIL) / PERIOD; period++) {
        uint16_t samples[PERIOD][2];
        for (unsigned i = 0; i < PERIOD; i++) {
            samples[i][0] = period < FRAMES / PERIOD ? left(period * PERIOD + i) : 0;
            samples[i][1] = period < FRAMES / PERIOD ? samples[i][0] ^ 0xa55au : 0;
        }
        unsigned done = 0;
        while (done < PERIOD) {
            struct snd_xferi x = {.buf = samples + done, .frames = PERIOD - done};
            if (ioctl(fd, SNDRV_PCM_IOCTL_WRITEI_FRAMES, &x) < 0)
                pcm_fail(fd, period, "PCM WRITEI");
            if (x.result <= 0 || (unsigned long)x.result > PERIOD - done) {
                fputs("HVSOUND: invalid ALSA transfer length\n", stderr);
                return EXIT_FAILURE;
            }
            done += (unsigned)x.result;
        }
    }
    if (ioctl(fd, SNDRV_PCM_IOCTL_DRAIN) < 0)
        pcm_fail(fd, (FRAMES + TAIL) / PERIOD, "PCM DRAIN");
    if (close(fd) < 0) fail("PCM close");
    printf("HVSOUND-ALSA-OK %u frames playback only\n", FRAMES);
}
