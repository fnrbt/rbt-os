// One scanline of XRGB8888 -> raw PBM. The caller sets the width (1..8192),
// fills rgb each row and initializes error[0..width] to 128 once per image.
// A single page suffices regardless of image height. No imports, no heap.
enum { max_width = 8192 };
struct page {
    unsigned rgb[max_width];
    unsigned char error[max_width + 1];
    unsigned char raster[max_width / 8];
};

unsigned long long dither(unsigned long long width) {
    struct page *p = (struct page *)0;
    unsigned x = 0, bits = 0, left = 128, above_left = 128;
    do {
        unsigned rgb = p->rgb[x];
        unsigned r = (rgb >> 16) & 255, g = (rgb >> 8) & 255, b = rgb & 255;
        unsigned gray = (77 * r + 150 * g + 29 * b + 128) >> 8;

        // Floyd-Steinberg, rounded to the nearest gray level. Errors in
        // [-127,127] are biased by 128; the weights sum to 16 so the bias
        // survives the shift. Save the old row's error before overwriting.
        unsigned above = p->error[x], above_right = p->error[x + 1];
        unsigned err = above_left + 5 * above + 3 * above_right + 7 * left;
        unsigned value = gray + ((err + 8) >> 4);
        unsigned black = value < 256;
        left = value - (black ? 0 : 255);
        above_left = above;
        p->error[x] = left;

        bits = (bits << 1) | black;
        p->raster[x >> 3] = bits;
    } while (++x < (unsigned)width);
    // Left align a partial byte and discard bits from the previous group.
    p->raster[(x - 1) >> 3] = bits << (-x & 7);
    return (x + 7) >> 3;
}
