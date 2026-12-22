/*
 * uvccap: capture N frames from a V4L2 capture node and verify the fakeusb
 * test pattern (models/usb/Core/Pattern.fs, same rules re-implemented here).
 *
 *   uvccap DEV FOURCC W H FPS N [--keep K OUTDIR]
 *
 * For every dequeued buffer: V4L2 sequence, timestamp, bytesused, flags;
 * decode (YUYV / GREY as is, MJPG with libjpeg = a standard decoder), read
 * the frame counter from the top and bottom bands (torn if different),
 * compare the whole frame with the regenerated pattern (bit-exact for raw
 * formats, luma PSNR for MJPEG), and check counter continuity (drops /
 * duplicates) and timestamp spacing against the frame interval.
 * Prints "UVCCAP ... RESULT PASS|FAIL"; exit 0 on PASS.
 * Exit 3 when the device went away (ENODEV), for the hot-unplug test.
 */
#include <errno.h>
#include <fcntl.h>
#include <math.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <unistd.h>
#include <linux/videodev2.h>
#include <jpeglib.h>
#include <setjmp.h>

static const int bars[8][3] = {
    {180, 128, 128}, {162, 44, 142}, {131, 156, 44}, {112, 72, 58},
    {84, 184, 198}, {65, 100, 212}, {35, 212, 114}, {16, 128, 128},
};

static void pixel(int w, int h, int seq, int x, int y, int *Y, int *Cb, int *Cr)
{
    int by = -1;
    if (y < 16) by = y;
    else if (y >= h - 16) by = y - (h - 16);
    if (by >= 0) {
        int cell = x * 16 / w; if (cell > 15) cell = 15;
        int b = (seq >> (15 - cell)) & 1;
        if (by >= 8) b = 1 - b;
        *Y = b ? 235 : 16; *Cb = 128; *Cr = 128;
        return;
    }
    if (y < 32) {
        *Y = 16 + x * 219 / (w - 1 > 1 ? w - 1 : 1);
        *Cb = 128 + (x * 64 / w) - 32;
        *Cr = 128 - (x * 64 / w) + 32;
        return;
    }
    int midY = h / 2 - 8;
    int cells = w / 16 > 1 ? w / 16 : 1;
    int sx = (seq % cells) * 16;
    if (y >= midY && y < midY + 16 && x >= sx && x < sx + 16) { *Y = 128; *Cb = 128; *Cr = 128; return; }
    int bi = x * 8 / w; if (bi > 7) bi = 7;
    *Y = bars[bi][0]; *Cb = bars[bi][1]; *Cr = bars[bi][2];
}

static void expect_yuyv(int w, int h, int seq, uint8_t *o)
{
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x += 2) {
            int Y0, U, V, Y1, d1, d2;
            pixel(w, h, seq, x, y, &Y0, &U, &V);
            pixel(w, h, seq, x + 1, y, &Y1, &d1, &d2);
            uint8_t *p = o + (y * w + x) * 2;
            p[0] = Y0; p[1] = U; p[2] = Y1; p[3] = V;
        }
}

static int read_counter(const uint8_t *luma, int w, int y0)
{
    int v = 0;
    for (int cell = 0; cell < 16; cell++) {
        int cx = (cell * w + w / 2) / 16;
        int b = luma[(y0 + 3) * w + cx] >= 128;
        int nb = luma[(y0 + 11) * w + cx] >= 128;
        if (b == nb) return -1;
        v = (v << 1) | b;
    }
    return v;
}

struct jerr { struct jpeg_error_mgr pub; jmp_buf jb; char msg[JMSG_LENGTH_MAX]; };
static int jwarn_count; static char jwarn_msg[JMSG_LENGTH_MAX];
static void jerr_emit(j_common_ptr c, int level)
{
    if (level < 0) {   /* warning: corrupt data etc. */
        if (!jwarn_count++) (*c->err->format_message)(c, jwarn_msg);
    }
}
static void jerr_exit(j_common_ptr c)
{
    struct jerr *e = (struct jerr *)c->err;
    (*c->err->format_message)(c, e->msg);
    longjmp(e->jb, 1);
}

/* decode to luma (w*h); returns 0 ok */
static int jpeg_luma(const uint8_t *buf, size_t len, int w, int h, uint8_t *luma, char *why, size_t whylen)
{
    struct jpeg_decompress_struct d;
    struct jerr e;
    d.err = jpeg_std_error(&e.pub);
    e.pub.error_exit = jerr_exit;
    e.pub.emit_message = jerr_emit;
    jwarn_count = 0;
    if (setjmp(e.jb)) { snprintf(why, whylen, "libjpeg: %s", e.msg); jpeg_destroy_decompress(&d); return -1; }
    jpeg_create_decompress(&d);
    jpeg_mem_src(&d, (unsigned char *)buf, len);
    jpeg_read_header(&d, TRUE);
    d.out_color_space = JCS_YCbCr;
    jpeg_start_decompress(&d);
    if ((int)d.output_width != w || (int)d.output_height != h) {
        snprintf(why, whylen, "jpeg %ux%u != %dx%d", d.output_width, d.output_height, w, h);
        jpeg_abort_decompress(&d); jpeg_destroy_decompress(&d); return -1;
    }
    uint8_t *row = malloc(w * 3);
    while (d.output_scanline < d.output_height) {
        int y = d.output_scanline;
        JSAMPROW r = row;
        jpeg_read_scanlines(&d, &r, 1);
        for (int x = 0; x < w; x++) luma[y * w + x] = row[x * 3];
    }
    free(row);
    jpeg_finish_decompress(&d);
    jpeg_destroy_decompress(&d);
    if (jwarn_count) { snprintf(why, whylen, "libjpeg warning x%d: %s", jwarn_count, jwarn_msg); return -1; }
    return 0;
}

int main(int argc, char **argv)
{
    if (argc < 7) {
        fprintf(stderr, "usage: uvccap DEV FOURCC W H FPS N [--keep K OUTDIR]\n");
        return 2;
    }
    const char *dev = argv[1], *fcc = argv[2];
    int w = atoi(argv[3]), h = atoi(argv[4]), fps = atoi(argv[5]), n = atoi(argv[6]);
    int keep = 0; const char *outdir = NULL;
    if (argc >= 10 && !strcmp(argv[7], "--keep")) { keep = atoi(argv[8]); outdir = argv[9]; }
    uint32_t pf = v4l2_fourcc(fcc[0], fcc[1], fcc[2], fcc[3]);
    int fd = open(dev, O_RDWR);
    if (fd < 0) { printf("UVCCAP %s open: %s RESULT FAIL\n", dev, strerror(errno)); return 1; }
    struct v4l2_format f = { .type = V4L2_BUF_TYPE_VIDEO_CAPTURE };
    f.fmt.pix.width = w; f.fmt.pix.height = h; f.fmt.pix.pixelformat = pf; f.fmt.pix.field = V4L2_FIELD_NONE;
    if (ioctl(fd, VIDIOC_S_FMT, &f) < 0 || f.fmt.pix.width != (unsigned)w || f.fmt.pix.height != (unsigned)h ||
        f.fmt.pix.pixelformat != pf) {
        printf("UVCCAP %s S_FMT %s %dx%d failed (%s; got %ux%u) RESULT FAIL\n", dev, fcc, w, h, strerror(errno),
               f.fmt.pix.width, f.fmt.pix.height);
        return 1;
    }
    struct v4l2_streamparm sp = { .type = V4L2_BUF_TYPE_VIDEO_CAPTURE };
    sp.parm.capture.timeperframe.numerator = 1; sp.parm.capture.timeperframe.denominator = fps;
    if (ioctl(fd, VIDIOC_S_PARM, &sp) < 0) { printf("UVCCAP S_PARM: %s RESULT FAIL\n", strerror(errno)); return 1; }
    double ival = (double)sp.parm.capture.timeperframe.numerator / sp.parm.capture.timeperframe.denominator;
    struct frame { double ts; size_t len; unsigned flags, seq; uint8_t *data; };
    struct frame *fr = calloc(n + 1, sizeof *fr);
    struct v4l2_requestbuffers rb = { .count = 8, .type = V4L2_BUF_TYPE_VIDEO_CAPTURE, .memory = V4L2_MEMORY_MMAP };
    if (ioctl(fd, VIDIOC_REQBUFS, &rb) < 0) { printf("UVCCAP REQBUFS: %s RESULT FAIL\n", strerror(errno)); return 1; }
    void *maps[32]; size_t lens[32];
    for (unsigned i = 0; i < rb.count; i++) {
        struct v4l2_buffer b = { .type = V4L2_BUF_TYPE_VIDEO_CAPTURE, .memory = V4L2_MEMORY_MMAP, .index = i };
        ioctl(fd, VIDIOC_QUERYBUF, &b);
        lens[i] = b.length;
        maps[i] = mmap(NULL, b.length, PROT_READ | PROT_WRITE, MAP_SHARED, fd, b.m.offset);
        ioctl(fd, VIDIOC_QBUF, &b);
    }
    int type = V4L2_BUF_TYPE_VIDEO_CAPTURE;
    if (ioctl(fd, VIDIOC_STREAMON, &type) < 0) { printf("UVCCAP STREAMON: %s RESULT FAIL\n", strerror(errno)); return 1; }
    int grey = pf == V4L2_PIX_FMT_GREY, mjpg = pf == V4L2_PIX_FMT_MJPEG;
    size_t rawsize = (size_t)w * h * (grey ? 1 : 2);
    uint8_t *exp = malloc((size_t)w * h * 2), *luma = malloc((size_t)w * h);
    int got = 0, errflag = 0, torn = 0, bad = 0, drops = 0, dups = 0, sizebad = 0, gone = 0;
    int last = -1;
    double t0 = -1, tl = -1, dtmin = 1e9, dtmax = 0;
    double psnr_min = 1e9;
    char why[256] = "";
    while (got < n) {
        struct pollfd p = { .fd = fd, .events = POLLIN };
        int pr = poll(&p, 1, 5000);
        if (pr <= 0) { snprintf(why, sizeof why, "timeout after %d frames", got); break; }
        struct v4l2_buffer b = { .type = V4L2_BUF_TYPE_VIDEO_CAPTURE, .memory = V4L2_MEMORY_MMAP };
        if (ioctl(fd, VIDIOC_DQBUF, &b) < 0) {
            if (errno == ENODEV || errno == EPIPE || errno == EIO) gone = 1;
            snprintf(why, sizeof why, "DQBUF: %s after %d frames", strerror(errno), got);
            break;
        }
        /* keep the loop light: copy out and requeue at once (a slow consumer
         * starves uvcvideo of buffers and it drops frames, as on real HW);
         * all checks run after STREAMOFF */
        fr[got].ts = b.timestamp.tv_sec + b.timestamp.tv_usec / 1e6;
        fr[got].len = b.bytesused; fr[got].flags = b.flags; fr[got].seq = b.sequence;
        fr[got].data = malloc(b.bytesused ? b.bytesused : 1);
        memcpy(fr[got].data, maps[b.index], b.bytesused);
        got++;
        if (ioctl(fd, VIDIOC_QBUF, &b) < 0) { gone = errno == ENODEV; snprintf(why, sizeof why, "QBUF: %s", strerror(errno)); break; }
        if (got == 1) {
            /* The cable test waits for a real data completion, not a
             * sleep guessed from the guest clock or device startup time. */
            puts("UVCCAP active");
            fflush(stdout);
        }
    }
    ioctl(fd, VIDIOC_STREAMOFF, &type);
    for (int k = 0; k < got; k++) {
        double ts = fr[k].ts;
        const uint8_t *d = fr[k].data;
        size_t len = fr[k].len;
        struct { unsigned flags, sequence; } b = { fr[k].flags, fr[k].seq };
        int ok = 1, top = -1, bot = -1;
        if (b.flags & V4L2_BUF_FLAG_ERROR) { errflag++; ok = 0; }
        if (!mjpg && len != rawsize) { sizebad++; ok = 0; }
        if (ok) {
            if (mjpg) {
                char jw[200];
                if (jpeg_luma(d, len, w, h, luma, jw, sizeof jw)) { bad++; ok = 0; snprintf(why, sizeof why, "%s", jw); }
            } else if (grey) memcpy(luma, d, (size_t)w * h);
            else for (size_t i = 0; i < (size_t)w * h; i++) luma[i] = d[i * 2];
        }
        if (ok) {
            top = read_counter(luma, w, 0);
            bot = read_counter(luma, w, h - 16);
            if (top < 0 || top != bot) { torn++; ok = 0; }
        }
        if (ok) {
            expect_yuyv(w, h, top, exp);
            if (mjpg) {
                double se = 0;
                for (size_t i = 0; i < (size_t)w * h; i++) { double e = (double)luma[i] - exp[i * 2]; se += e * e; }
                double ps = se > 0 ? 10 * log10(255.0 * 255.0 * w * h / se) : 99;
                if (ps < psnr_min) psnr_min = ps;
                if (ps < 30) { bad++; ok = 0; snprintf(why, sizeof why, "MJPEG luma PSNR %.1f dB", ps); }
            } else if (grey) {
                for (size_t i = 0; i < (size_t)w * h; i++)
                    if (d[i] != exp[i * 2]) { bad++; ok = 0; snprintf(why, sizeof why, "GREY pixel %zu", i); break; }
            } else if (memcmp(d, exp, rawsize)) {
                size_t i = 0; while (d[i] == exp[i]) i++;
                bad++; ok = 0; snprintf(why, sizeof why, "YUYV byte %zu: %u != %u (seq %d)", i, d[i], exp[i], top);
            }
        }
        if (ok) {
            if (last >= 0) {
                int dlt = (top - last) & 0xffff;
                if (dlt == 0) dups++;
                else if (dlt > 1) drops += dlt - 1;
            }
            last = top;
        }
        if (t0 < 0) t0 = ts;
        if (tl >= 0) { double dt = ts - tl; if (dt < dtmin) dtmin = dt; if (dt > dtmax) dtmax = dt; }
        tl = ts;
        if (outdir && k < keep) {
            char pth[512]; snprintf(pth, sizeof pth, "%s/f%03d.%s", outdir, k, mjpg ? "jpg" : "raw");
            FILE *o = fopen(pth, "wb"); if (o) { fwrite(d, 1, len, o); fclose(o); }
        }
        if (k < 3 || !ok)
            printf("UVCCAP frame %d seq=%u ts=%.6f len=%zu flags=0x%x counter=%d/%d %s\n", k, b.sequence, ts, len,
                   b.flags, top, bot, ok ? "ok" : "BAD");
        free(fr[k].data);
    }
    double avg = got > 1 ? (tl - t0) / (got - 1) : 0;
    /* timestamps: average within 5 % of the interval, no gap beyond 2.5 intervals */
    int tsok = got > 1 && fabs(avg - ival) <= 0.05 * ival && dtmax <= 2.5 * ival && dtmin > 0;
    int pass = got == n && !errflag && !torn && !bad && !drops && !dups && !sizebad && tsok;
    printf("UVCCAP %s %s %dx%d@%d frames=%d/%d errflag=%d size=%d torn=%d bad=%d drops=%d dups=%d "
           "dt_avg=%.4f dt_min=%.4f dt_max=%.4f ival=%.4f psnr_min=%.1f%s%s RESULT %s\n",
           dev, fcc, w, h, fps, got, n, errflag, sizebad, torn, bad, drops, dups, avg, dtmin == 1e9 ? 0 : dtmin, dtmax,
           ival, mjpg ? psnr_min : 0.0, why[0] ? " why=" : "", why, pass ? "PASS" : (gone ? "GONE" : "FAIL"));
    for (unsigned i = 0; i < rb.count; i++) munmap(maps[i], lens[i]);
    close(fd);
    return pass ? 0 : gone ? 3 : 1;
}
