/* pcmpat: deterministic PCM test pattern, shared by the guest and the
 * emulated codecs (hw/audio/hda-realtek-alc.c implements the same formula).
 * S16_LE, 2 channels, frame n:
 *     L(n) = (uint16_t)(n * 3 + 0x1234)
 *     R(n) = L(n) ^ 0x5a5a
 * usage:
 *   pcmpat gen FRAMES            raw pattern to stdout (start at n = 0)
 *   pcmpat check FILE            verify a captured raw stream: find the
 *                                phase from the first frame, then every
 *                                frame must continue it (no gap, no repeat,
 *                                no corruption); leading zero frames (codec
 *                                not yet started) are skipped.
 * check prints "pcmpat: frames=N ok=K bad=B first_bad=I skipped=Z" and
 * exits 0 only if N > 0 and B == 0. */
#include <stdio.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

static uint16_t L(uint32_t n) { return (uint16_t)(n * 3u + 0x1234u); }
static uint16_t R(uint32_t n) { return L(n) ^ 0x5a5a; }

int main(int argc, char **argv)
{
    if (argc == 3 && !strcmp(argv[1], "gen")) {
        uint32_t frames = (uint32_t)strtoul(argv[2], NULL, 0);
        uint16_t buf[2 * 1024];
        for (uint32_t n = 0; n < frames;) {
            uint32_t k = 0;
            for (; k < 1024 && n < frames; k++, n++) {
                buf[2 * k] = L(n);
                buf[2 * k + 1] = R(n);
            }
            fwrite(buf, 4, k, stdout);
        }
        return 0;
    }
    if (argc == 3 && !strcmp(argv[1], "check")) {
        FILE *f = fopen(argv[2], "rb");
        if (!f) { perror("pcmpat"); return 2; }
        uint16_t fr[2];
        uint64_t frames = 0, ok = 0, bad = 0, skipped = 0, first_bad = 0;
        int have = 0;
        uint32_t n = 0;
        while (fread(fr, 4, 1, f) == 1) {
            if (!have) {
                if (fr[0] == 0 && fr[1] == 0) { skipped++; continue; }
                /* phase: L = 3n + 0x1234 (mod 2^16); 3 is invertible mod 2^16
                 * (inverse 0xaaab) */
                n = (uint32_t)((uint16_t)(fr[0] - 0x1234u) * 0xaaabu) & 0xffff;
                have = 1;
            }
            frames++;
            if (fr[0] == L(n) && fr[1] == R(n)) ok++;
            else { if (!bad) first_bad = frames - 1; bad++; }
            n++;
        }
        fclose(f);
        printf("pcmpat: frames=%llu ok=%llu bad=%llu first_bad=%llu skipped=%llu\n",
               (unsigned long long)frames, (unsigned long long)ok,
               (unsigned long long)bad, (unsigned long long)first_bad,
               (unsigned long long)skipped);
        return frames > 0 && bad == 0 ? 0 : 1;
    }
    fprintf(stderr, "usage: pcmpat gen FRAMES | check FILE\n");
    return 2;
}
