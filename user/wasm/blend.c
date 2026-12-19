// Renderer/1 blend: source in the high word, destination in the low word.
// Premultiplied BGRA, with /255 rounded independently in each 16-bit lane.
typedef unsigned int pixel;
typedef unsigned long long pair;

static const pixel lanes = 0x00ff00ffu;

static inline pixel scale(pixel channels, pixel inverse_alpha) {
    pixel biased = channels * inverse_alpha + 0x00800080u;
    return ((biased + ((biased >> 8) & lanes)) >> 8) & lanes;
}

pair blend(pair input) {
    pixel src = input >> 32, dst = input;
    pixel alpha = src >> 24, inv = 255u - alpha;
    // Ignore stray RGB when transparent. At alpha 0 and 255, scale is
    // exactly the identity and zero respectively, so no branches are needed.
    src = alpha ? src : 0u;
    pixel rb = (src & lanes) + scale(dst & lanes, inv);
    pixel ag = ((src >> 8) & lanes) + scale((dst >> 8) & lanes, inv);
    return rb | (ag << 8);
}
