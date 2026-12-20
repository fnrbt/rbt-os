/* RFC 1950/1951/1952. The network reader supplies already dechunked input;
 * only the 32 KiB history window is retained across output notifications.
 * WOFF tables use the same decoder over two caller-owned memory spans. */
struct inflater {
    const unsigned char *p;
    unsigned n, bits, available;
    unsigned char *out;
    unsigned count, limit, window, checksum;
    unsigned long wire_budget;
    int memory, gzip, err;
};

static int more(struct inflater *d) {
    if (d->n) return 1;
    if (d->memory || d->err) return 0;
    int n = payload(&d->p);
    if (n < 0) d->err = n;
    if (n <= 0) return 0;
    /* A stream of empty blocks or gzip members need never produce a byte. */
    if ((unsigned)n > d->wire_budget) { d->err = HTTP_TOO_LARGE; return 0; }
    d->wire_budget -= n;
    d->n = n;
    return 1;
}
static unsigned octet(struct inflater *d) {
    if (!d->n && !more(d)) {
        if (!d->err) d->err = HTTP_ENCODING;
        return 0;
    }
    d->n--;
    return *d->p++;
}
static unsigned take(struct inflater *d, unsigned n) {
    while (d->available < n) {
        d->bits |= octet(d) << d->available;
        d->available += 8;
    }
    unsigned x = d->bits & ((1u<<n)-1);
    d->available -= n;
    d->bits >>= n;
    return x;
}
static void align_byte(struct inflater *d) { d->available = d->bits = 0; }

static unsigned crc_byte(unsigned crc, unsigned v) {
    static const unsigned table[16] = {
        0,0x1db71064,0x3b6e20c8,0x26d930ac,0x76dc4190,0x6b6b51f4,0x4db26158,0x5005713c,
        0xedb88320,0xf00f9344,0xd6d6a3e8,0xcb61b38c,0x9b64c2b0,0x86d3d2d4,0xa00ae278,0xbdbdf21c
    };
    crc ^= v;
    crc = table[crc&15] ^ (crc>>4);
    return table[crc&15] ^ (crc>>4);
}
static unsigned adler(unsigned sum, const unsigned char *p, unsigned n) {
    unsigned a = sum&65535, b = sum>>16;
    while (n) {
        unsigned k = n > 5552 ? 5552 : n;
        n -= k;
        while (k--) { a += *p++; b += a; }
        a %= 65521;
        b %= 65521;
    }
    return b<<16 | a;
}
static void flush_window(struct inflater *d, unsigned n) {
    if (!n) return;
    unsigned char *p = d->memory ? d->out+d->count-n : d->out;
    if (d->gzip) {
        unsigned crc = d->checksum;
        for (unsigned i=0; i<n; i++) crc = crc_byte(crc,p[i]);
        d->checksum = crc;
    } else d->checksum = adler(d->checksum,p,n);
    if (!d->memory) d->err = deliver(p,n);
}
static unsigned index_out(struct inflater *d, unsigned pos) {
    return d->memory ? pos : pos & 32767;
}
static void emit(struct inflater *d, unsigned v) {
    if (d->err) return;
    if (d->count == d->limit) { d->err = HTTP_TOO_LARGE; return; }
    d->out[index_out(d,d->count)] = v;
    if (!(++d->count & 32767)) flush_window(d,32768);
}

struct huffman {
    unsigned short count[16], symbols[288];
};
/* Canonical codes sorted by bit length, then symbol number. */
static int tree(struct huffman *t, const unsigned char *lengths, unsigned n, int complete) {
    unsigned short offset[16];
    for (unsigned i=0; i<16; i++) t->count[i] = 0;
    for (unsigned i=0; i<n; i++) t->count[lengths[i]]++;
    int free = 1;
    unsigned base = 0;
    for (unsigned i=1; i<=15; i++) {
        free = free*2-t->count[i];
        if (free < 0) return 0;
        offset[i] = base;
        base += t->count[i];
    }
    if (free && (complete || base != t->count[1])) return 0;
    for (unsigned i=0; i<n; i++) if (lengths[i]) t->symbols[offset[lengths[i]]++] = i;
    return 1;
}
static unsigned symbol(struct inflater *d, const struct huffman *t) {
    unsigned code = 0, first = 0, index = 0;
    for (unsigned len=1; len<=15; len++) {
        code = (code<<1) | take(d,1);
        unsigned count = t->count[len];
        if (code-first < count) return t->symbols[index+code-first];
        index += count;
        first = (first+count)<<1;
    }
    if (!d->err) d->err = HTTP_ENCODING;
    return 0;
}
static int trees(struct inflater *d, int dynamic, struct huffman *lit, struct huffman *dist) {
    unsigned char lens[320];
    if (!dynamic) {
        for (unsigned i=0; i<288; i++) lens[i] = i<144 ? 8 : i<256 ? 9 : i<280 ? 7 : 8;
        for (unsigned i=288; i<320; i++) lens[i] = 5;
        return tree(lit,lens,288,1) && tree(dist,lens+288,32,1);
    }
    static const unsigned char order[] = {16,17,18,0,8,7,9,6,10,5,11,4,12,3,13,2,14,1,15};
    unsigned nl = 257+take(d,5);
    unsigned nd = 1+take(d,5);
    unsigned nc = 4+take(d,4);
    if (nl > 286) return 0;
    for (unsigned i=0; i<19; i++) lens[order[i]] = i < nc ? take(d,3) : 0;
    if (!tree(lit,lens,19,1)) return 0;
    for (unsigned i=0; i<nl+nd;) {
        unsigned v = symbol(d,lit), n = 1;
        if (d->err) return 0;
        if (v == 16) {
            if (!i) return 0;
            n = 3+take(d,2);
            v = lens[i-1];
        } else if (v >= 17) {
            n = v == 17 ? 3+take(d,3) : 11+take(d,7);
            v = 0;
        }
        if (n > nl+nd-i) return 0;
        while (n--) lens[i++] = v;
    }
    return lens[256] && tree(lit,lens,nl,0) && tree(dist,lens+nl,nd,0);
}

static int blocks(struct inflater *d) {
    static const unsigned short lengths[29] = {
        3,4,5,6,7,8,9,10,11,13,15,17,19,23,27,31,35,43,51,59,67,83,99,115,131,163,195,227,258
    };
    struct huffman lit, dist;
    unsigned last;
    do {
        last = take(d,1);
        unsigned type = take(d,2);
        if (!type) {
            align_byte(d);
            unsigned n = take(d,16);
            if ((n ^ take(d,16)) != 65535) return 0;
            while (n-- && !d->err) emit(d,octet(d));
        } else {
            if (type == 3 || !trees(d,type == 2,&lit,&dist)) return 0;
            while (!d->err) {
                unsigned v = symbol(d,&lit);
                if (v < 256) { emit(d,v); continue; }
                if (v == 256) break;
                if (v > 285) return 0;
                v -= 257;
                unsigned n = lengths[v]+take(d,v < 8 || v == 28 ? 0 : (v>>2)-1);
                unsigned code = symbol(d,&dist);
                if (code >= 30) return 0;
                unsigned extra = code < 4 ? 0 : (code>>1)-1;
                unsigned back = code < 4 ? code+1 : ((2+(code&1))<<extra)+1+take(d,extra);
                if (back > d->count || back > d->window) return 0;
                while (n-- && !d->err) emit(d,d->out[index_out(d,d->count-back)]);
            }
        }
    } while (!last && !d->err);
    if (d->err) return 0;
    align_byte(d);
    flush_window(d,d->count & 32767);
    return !d->err;
}

static int gzip_header(struct inflater *d) {
    unsigned crc = ~0u, flags = 0;
    for (unsigned i=0; i<10; i++) {
        unsigned c = octet(d);
        if ((i == 0 && c != 31) || (i == 1 && c != 139) || (i == 2 && c != 8)) return 0;
        if (i == 3) flags = c;
        crc = crc_byte(crc,c);
    }
    if (flags & 224) return 0;
    if (flags & 4) {
        unsigned lo = octet(d), hi = octet(d);
        crc = crc_byte(crc_byte(crc,lo),hi);
        unsigned n = lo+(hi<<8);
        while (n-- && !d->err) crc = crc_byte(crc,octet(d));
    }
    for (unsigned flag=8; flag<=16; flag<<=1) if (flags & flag) {
        unsigned n = 0, c;
        do {
            if (++n > 65536) return 0;
            c = octet(d);
            crc = crc_byte(crc,c);
        } while (c);
    }
    return !(flags & 2) || take(d,16) == (~crc & 65535);
}
static unsigned word(struct inflater *d, int little) {
    unsigned v = 0;
    for (unsigned i=0; i<4; i++) v |= octet(d) << (little ? i*8 : 24-i*8);
    return v;
}
static int member(struct inflater *d) {
    if (d->gzip) {
        if (!gzip_header(d)) return 0;
        d->window = 32768;
        d->checksum = ~0u;
    } else {
        unsigned cmf = octet(d), flags = octet(d);
        if ((cmf&15) != 8 || cmf >= 128 || (flags&32) || (cmf*256+flags)%31) return 0;
        d->window = 256u<<(cmf>>4);
        d->checksum = 1;
    }
    if (d->err || !blocks(d)) return 0;
    if (d->gzip) return word(d,1) == ~d->checksum && word(d,1) == d->count;
    return word(d,0) == d->checksum;
}
static int decompress(enum coding coding) {
    struct inflater d = {.out=tx.history, .gzip=coding == GZIP, .wire_budget=2UL*tx.limit+131072};
    do {
        d.count = 0;
        d.limit = tx.limit-tx.response->size;
        if (!member(&d) || d.err) return d.err ? d.err : HTTP_ENCODING;
        if (!more(&d)) return d.err;
    } while (d.gzip);
    return HTTP_ENCODING;
}

int http_inflate(const void *src, unsigned n, void *out, unsigned capacity) {
    struct inflater d = {.p=src, .n=n, .out=out, .limit=capacity, .memory=1};
    if (!member(&d) || d.err || d.n) return d.err ? d.err : HTTP_ENCODING;
    return d.count > __INT_MAX__ ? HTTP_TOO_LARGE : (int)d.count;
}
