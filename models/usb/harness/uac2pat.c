/* uac2pat: the pcmpat test pattern for the UAC2 dock audio checks (the same
 * formula as models/gpu/multi/audio/pcmpat.c and the model's Uac2Stream):
 *     L(n) = (uint16_t)(n * 3 + 0x1234),  R(n) = L(n) ^ 0x5a5a
 * usage:
 *   uac2pat gen FRAMES [16|24]   stereo S16_LE (default) or S24_3LE (the
 *                                16-bit sample in the top two bytes) to stdout
 *   uac2pat check FILE CHANNELS  verify captured S16_LE: channel 0 must be
 *                                L(n) from the phase of the first non-zero
 *                                frame (leading zero frames skipped), every
 *                                other channel R(n); no gap, repeat or damage
 * check prints "uac2pat: frames=N ok=K bad=B first_bad=I skipped=Z" and
 * exits 0 only if N > 0 and B == 0. */
#include <stdio.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

static uint16_t L(uint32_t n) { return (uint16_t)(n * 3u + 0x1234u); }
static uint16_t R(uint32_t n) { return L(n) ^ 0x5a5a; }

int main(int argc, char **argv)
{
    if ((argc == 3 || argc == 4) && !strcmp(argv[1], "gen")) {
        uint32_t frames = (uint32_t)strtoul(argv[2], NULL, 0);
        int bits = argc == 4 ? atoi(argv[3]) : 16;
        uint8_t buf[6 * 1024];
        for (uint32_t n = 0; n < frames;) {
            size_t o = 0;
            for (uint32_t k = 0; k < 1024 && n < frames; k++, n++) {
                uint16_t v[2] = { L(n), R(n) };
                for (int c = 0; c < 2; c++) {
                    if (bits == 24)
                        buf[o++] = 0;
                    buf[o++] = (uint8_t)v[c];
                    buf[o++] = (uint8_t)(v[c] >> 8);
                }
            }
            if (fwrite(buf, 1, o, stdout) != o)
                return 1;
        }
        return 0;
    }
    if (argc == 4 && !strcmp(argv[1], "check")) {
        FILE *f = fopen(argv[2], "rb");
        int ch = atoi(argv[3]);
        if (!f || ch < 1 || ch > 8) {
            fprintf(stderr, "uac2pat: cannot open %s\n", argv[2]);
            return 2;
        }
        uint16_t fr[8];
        uint64_t frames = 0, ok = 0, bad = 0, skipped = 0;
        int64_t first_bad = -1;
        int have = 0;
        uint32_t n = 0;
        while (fread(fr, 2, (size_t)ch, f) == (size_t)ch) {
            int zero = 1;
            for (int c = 0; c < ch; c++)
                if (fr[c]) zero = 0;
            if (!have) {
                if (zero) { skipped++; continue; }
                /* L = 3n + 0x1234 (mod 2^16) -> n; 3^-1 mod 2^16 = 0xaaab */
                n = (uint32_t)(((uint16_t)(fr[0] - 0x1234)) * 0xaaabu) & 0xffff;
                have = 1;
            }
            int good = fr[0] == L(n);
            for (int c = 1; c < ch; c++)
                if (fr[c] != R(n)) good = 0;
            if (good) ok++;
            else { bad++; if (first_bad < 0) first_bad = (int64_t)frames; }
            frames++;
            n++;
        }
        fclose(f);
        printf("uac2pat: frames=%llu ok=%llu bad=%llu first_bad=%lld skipped=%llu\n",
               (unsigned long long)frames, (unsigned long long)ok, (unsigned long long)bad,
               (long long)first_bad, (unsigned long long)skipped);
        return frames > 0 && bad == 0 ? 0 : 1;
    }
    fprintf(stderr, "usage: uac2pat gen FRAMES [16|24] | uac2pat check FILE CHANNELS\n");
    return 2;
}
