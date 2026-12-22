/* Bounds-checked standard BEAM IFF (.beam) parser and compact-term decoder.
 *
 * Zero libc dependency, zero heap allocations, zero integer overflow.
 * Follows the public Erlang/OTP BEAM File Format and compact-term encoding.
 */
#include "beam.h"

static inline uint16_t read_be16(const uint8_t *p) {
    return (uint16_t)(((uint16_t)p[0] << 8) | (uint16_t)p[1]);
}

static inline uint32_t read_be32(const uint8_t *p) {
    return ((uint32_t)p[0] << 24) |
           ((uint32_t)p[1] << 16) |
           ((uint32_t)p[2] << 8)  |
           ((uint32_t)p[3]);
}

static inline int id_eq(const uint8_t *p, const char id[4]) {
    return p[0] == (uint8_t)id[0] &&
           p[1] == (uint8_t)id[1] &&
           p[2] == (uint8_t)id[2] &&
           p[3] == (uint8_t)id[3];
}

int beam_decode_operand(const uint8_t *buf, size_t len, size_t *pos, beam_operand_t *out) {
    if (buf == NULL || pos == NULL || out == NULL) {
        return BEAM_ERR_BAD_ARG;
    }
    if (*pos >= len) {
        return BEAM_ERR_TRUNCATED;
    }

    uint8_t b = buf[(*pos)++];
    uint8_t tag = b & 0x07U;
    out->tag = tag;
    out->z_subtag = 0U;
    out->val = 0;

    if (tag == BEAM_TAG_Z) {
        uint8_t sub = (uint8_t)(b >> 4);
        out->z_subtag = sub;
        if (sub == BEAM_Z_LIST || sub == BEAM_Z_ALLOC || sub == BEAM_Z_LITERAL) {
            beam_operand_t inner;
            int rc = beam_decode_operand(buf, len, pos, &inner);
            if (rc != BEAM_OK) {
                return rc;
            }
            if (inner.tag != BEAM_TAG_U || inner.val < 0) {
                return BEAM_ERR_BAD_OPERAND;
            }
            out->val = inner.val;
            return BEAM_OK;
        }
        if (sub == BEAM_Z_FLOATREG) {
            beam_operand_t inner;
            int rc = beam_decode_operand(buf, len, pos, &inner);
            if (rc != BEAM_OK) {
                return rc;
            }
            out->val = inner.val;
            return BEAM_OK;
        }
        return BEAM_ERR_BAD_OPERAND;
    }

    /* Single-byte value: bit 3 == 0. */
    if ((b & 0x08U) == 0U) {
        out->val = (int64_t)(b >> 4);
        return BEAM_OK;
    }

    /* Two-byte 11-bit unsigned value: bit 3 == 1, bit 4 == 0. */
    if ((b & 0x10U) == 0U) {
        if (*pos >= len) {
            return BEAM_ERR_TRUNCATED;
        }
        uint8_t b2 = buf[(*pos)++];
        out->val = (int64_t)(((uint32_t)(b & 0xE0U) << 3) | (uint32_t)b2);
        return BEAM_OK;
    }

    /* Multi-byte value: bit 3 == 1, bit 4 == 1. */
    uint8_t len_code = (uint8_t)(b >> 5);
    size_t nbytes = 0;
    if (len_code < 7U) {
        nbytes = (size_t)len_code + 2U;
    } else {
        beam_operand_t count_op;
        int rc = beam_decode_operand(buf, len, pos, &count_op);
        if (rc != BEAM_OK) {
            return rc;
        }
        if (count_op.tag != BEAM_TAG_U || count_op.val < 0 ||
            (uint64_t)count_op.val > 8ULL) {
            return BEAM_ERR_OVERFLOW;
        }
        nbytes = (size_t)count_op.val + 9U;
    }

    if (nbytes > 8U) {
        return BEAM_ERR_OVERFLOW;
    }
    if (len - *pos < nbytes) {
        return BEAM_ERR_TRUNCATED;
    }

    uint64_t raw = 0;
    for (size_t i = 0; i < nbytes; i++) {
        raw = (raw << 8) | (uint64_t)buf[(*pos)++];
    }

    if (tag == BEAM_TAG_I) {
        /* Sign-extend two's complement integer from nbytes*8 bits. */
        if (nbytes < 8U) {
            uint64_t sign_bit = 1ULL << (nbytes * 8U - 1U);
            if ((raw & sign_bit) != 0ULL) {
                raw |= ~((sign_bit << 1) - 1ULL);
            }
        }
        out->val = (int64_t)raw;
    } else {
        if (raw > (uint64_t)INT64_MAX) {
            return BEAM_ERR_OVERFLOW;
        }
        out->val = (int64_t)raw;
    }
    return BEAM_OK;
}

/* ========================================================================= */
/* Bounded freestanding RFC 1950 (zlib) + RFC 1951 (DEFLATE) inflate         */
/* Zero malloc, zero libc dependency, strict output & stream bounds checks.  */
/* ========================================================================= */

#define DEFLATE_MAX_BITS   15U
#define DEFLATE_MAX_LCODES 286U
#define DEFLATE_MAX_DCODES 30U
#define DEFLATE_MAX_CODES  (DEFLATE_MAX_LCODES + DEFLATE_MAX_DCODES)

typedef struct bit_reader {
    const uint8_t *src;
    size_t pos;
    size_t end;
    uint32_t bit_buf;
    uint32_t bit_cnt;
} bit_reader_t;

typedef struct huff_table {
    uint16_t counts[DEFLATE_MAX_BITS + 1U];
    uint16_t symbols[288U];
    uint32_t max_bits;
} huff_table_t;

static int br_read_bits(bit_reader_t *br, uint32_t n, uint32_t *out) {
    if (n == 0U) {
        *out = 0U;
        return BEAM_OK;
    }
    while (br->bit_cnt < n) {
        if (br->pos >= br->end) {
            return BEAM_ERR_TRUNCATED;
        }
        br->bit_buf |= ((uint32_t)br->src[br->pos++]) << br->bit_cnt;
        br->bit_cnt += 8U;
    }
    uint32_t mask = (n == 32U) ? 0xFFFFFFFFU : ((1U << n) - 1U);
    *out = br->bit_buf & mask;
    br->bit_buf >>= n;
    br->bit_cnt -= n;
    return BEAM_OK;
}

static void br_align_byte(bit_reader_t *br) {
    uint32_t skip = br->bit_cnt & 7U;
    br->bit_buf >>= skip;
    br->bit_cnt -= skip;
}

static int br_read_byte(bit_reader_t *br, uint8_t *out) {
    if (br->bit_cnt >= 8U) {
        *out = (uint8_t)(br->bit_buf & 0xFFU);
        br->bit_buf >>= 8;
        br->bit_cnt -= 8U;
        return BEAM_OK;
    }
    if (br->pos >= br->end) {
        return BEAM_ERR_TRUNCATED;
    }
    *out = br->src[br->pos++];
    return BEAM_OK;
}

static size_t br_bytes_left(const bit_reader_t *br) {
    return (br->end - br->pos) + (size_t)(br->bit_cnt / 8U);
}

static uint32_t adler32_compute(const uint8_t *data, size_t len) {
    uint32_t s1 = 1U;
    uint32_t s2 = 0U;
    for (size_t i = 0; i < len; i++) {
        s1 += (uint32_t)data[i];
        if (s1 >= 65521U) {
            s1 -= 65521U;
        }
        s2 += s1;
        if (s2 >= 65521U) {
            s2 -= 65521U;
        }
    }
    return (s2 << 16) | s1;
}

static int huff_build(huff_table_t *h, const uint8_t *lengths, uint32_t num_syms,
                      uint32_t max_bits) {
    uint16_t offs[DEFLATE_MAX_BITS + 1U];
    beam_zero(h->counts, sizeof(h->counts));
    h->max_bits = max_bits;

    for (uint32_t i = 0; i < num_syms; i++) {
        if (lengths[i] > max_bits) {
            return BEAM_ERR_CORRUPT;
        }
        h->counts[lengths[i]]++;
    }
    if (h->counts[0] == num_syms) {
        /* Empty tree (allowed for unused distance table in all-literal block). */
        h->max_bits = 0U;
        return BEAM_OK;
    }

    int32_t left = 1;
    for (uint32_t bits = 1; bits <= max_bits; bits++) {
        left <<= 1;
        left -= (int32_t)h->counts[bits];
        if (left < 0) {
            /* Oversubscribed Huffman tree. */
            return BEAM_ERR_CORRUPT;
        }
    }

    offs[1] = 0U;
    for (uint32_t bits = 1; bits < max_bits; bits++) {
        offs[bits + 1U] = (uint16_t)(offs[bits] + h->counts[bits]);
    }
    for (uint32_t sym = 0; sym < num_syms; sym++) {
        uint8_t l = lengths[sym];
        if (l != 0U) {
            h->symbols[offs[l]++] = (uint16_t)sym;
        }
    }
    return BEAM_OK;
}

static int huff_decode(bit_reader_t *br, const huff_table_t *h, uint32_t *out_sym) {
    if (h->max_bits == 0U) {
        return BEAM_ERR_CORRUPT;
    }
    uint32_t code = 0U;
    uint32_t first = 0U;
    uint32_t index = 0U;
    for (uint32_t len = 1; len <= h->max_bits; len++) {
        uint32_t bit = 0U;
        int rc = br_read_bits(br, 1U, &bit);
        if (rc != BEAM_OK) {
            return rc;
        }
        code |= bit;
        uint32_t count = h->counts[len];
        if (code < first + count) {
            *out_sym = h->symbols[index + (code - first)];
            return BEAM_OK;
        }
        index += count;
        first += count;
        first <<= 1;
        code <<= 1;
    }
    return BEAM_ERR_CORRUPT;
}

static int inflate_codes(bit_reader_t *br, const huff_table_t *lit_h,
                         const huff_table_t *dist_h,
                         uint8_t *out, size_t out_cap, size_t *out_pos) {
    static const uint16_t len_base[29] = {
        3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31,
        35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258
    };
    static const uint8_t len_extra[29] = {
        0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2,
        3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0
    };
    static const uint16_t dist_base[30] = {
        1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193,
        257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193,
        12289, 16385, 24577
    };
    static const uint8_t dist_extra[30] = {
        0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6,
        7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13
    };

    for (;;) {
        uint32_t sym = 0U;
        int rc = huff_decode(br, lit_h, &sym);
        if (rc != BEAM_OK) {
            return rc;
        }
        if (sym < 256U) {
            if (*out_pos >= out_cap) {
                return BEAM_ERR_OVERFLOW;
            }
            out[(*out_pos)++] = (uint8_t)sym;
        } else if (sym == 256U) {
            return BEAM_OK;
        } else {
            if (sym > 285U) {
                return BEAM_ERR_CORRUPT;
            }
            uint32_t lidx = sym - 257U;
            uint32_t extra = 0U;
            rc = br_read_bits(br, len_extra[lidx], &extra);
            if (rc != BEAM_OK) {
                return rc;
            }
            uint32_t match_len = (uint32_t)len_base[lidx] + extra;

            uint32_t dsym = 0U;
            rc = huff_decode(br, dist_h, &dsym);
            if (rc != BEAM_OK) {
                return rc;
            }
            if (dsym >= 30U) {
                return BEAM_ERR_CORRUPT;
            }
            uint32_t dextra = 0U;
            rc = br_read_bits(br, dist_extra[dsym], &dextra);
            if (rc != BEAM_OK) {
                return rc;
            }
            uint32_t dist = (uint32_t)dist_base[dsym] + dextra;
            if (dist == 0U || (size_t)dist > *out_pos) {
                return BEAM_ERR_CORRUPT;
            }
            if (match_len > out_cap - *out_pos) {
                return BEAM_ERR_OVERFLOW;
            }
            for (uint32_t i = 0; i < match_len; i++) {
                out[*out_pos] = out[*out_pos - (size_t)dist];
                (*out_pos)++;
            }
        }
    }
}

static int inflate_fixed(bit_reader_t *br, uint8_t *out, size_t out_cap, size_t *out_pos) {
    uint8_t lens[288U];
    huff_table_t lit_h, dist_h;
    for (uint32_t i = 0; i <= 143U; i++) lens[i] = 8U;
    for (uint32_t i = 144U; i <= 255U; i++) lens[i] = 9U;
    for (uint32_t i = 256U; i <= 279U; i++) lens[i] = 7U;
    for (uint32_t i = 280U; i <= 287U; i++) lens[i] = 8U;
    int rc = huff_build(&lit_h, lens, 288U, 9U);
    if (rc != BEAM_OK) {
        return rc;
    }
    for (uint32_t i = 0; i < 32U; i++) lens[i] = 5U;
    rc = huff_build(&dist_h, lens, 32U, 5U);
    if (rc != BEAM_OK) {
        return rc;
    }
    return inflate_codes(br, &lit_h, &dist_h, out, out_cap, out_pos);
}

static int inflate_dynamic(bit_reader_t *br, uint8_t *out, size_t out_cap, size_t *out_pos) {
    static const uint8_t clen_order[19] = {
        16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15
    };
    uint32_t hlit_raw = 0U, hdist_raw = 0U, hclen_raw = 0U;
    int rc = br_read_bits(br, 5U, &hlit_raw);
    if (rc != BEAM_OK) return rc;
    rc = br_read_bits(br, 5U, &hdist_raw);
    if (rc != BEAM_OK) return rc;
    rc = br_read_bits(br, 4U, &hclen_raw);
    if (rc != BEAM_OK) return rc;

    uint32_t nlen = hlit_raw + 257U;
    uint32_t ndist = hdist_raw + 1U;
    uint32_t ncode = hclen_raw + 4U;
    if (nlen > DEFLATE_MAX_LCODES || ndist > DEFLATE_MAX_DCODES) {
        return BEAM_ERR_CORRUPT;
    }

    uint8_t clens[19];
    beam_zero(clens, sizeof(clens));
    for (uint32_t i = 0; i < ncode; i++) {
        uint32_t v = 0U;
        rc = br_read_bits(br, 3U, &v);
        if (rc != BEAM_OK) return rc;
        clens[clen_order[i]] = (uint8_t)v;
    }

    huff_table_t code_h;
    rc = huff_build(&code_h, clens, 19U, 7U);
    if (rc != BEAM_OK) {
        return rc;
    }

    uint8_t lengths[DEFLATE_MAX_CODES];
    beam_zero(lengths, sizeof(lengths));
    uint32_t total = nlen + ndist;
    uint32_t idx = 0U;
    while (idx < total) {
        uint32_t sym = 0U;
        rc = huff_decode(br, &code_h, &sym);
        if (rc != BEAM_OK) {
            return rc;
        }
        if (sym < 16U) {
            lengths[idx++] = (uint8_t)sym;
        } else {
            uint8_t val = 0U;
            uint32_t rep = 0U;
            uint32_t extra = 0U;
            if (sym == 16U) {
                if (idx == 0U) {
                    return BEAM_ERR_CORRUPT;
                }
                val = lengths[idx - 1U];
                rc = br_read_bits(br, 2U, &extra);
                if (rc != BEAM_OK) return rc;
                rep = 3U + extra;
            } else if (sym == 17U) {
                rc = br_read_bits(br, 3U, &extra);
                if (rc != BEAM_OK) return rc;
                rep = 3U + extra;
            } else if (sym == 18U) {
                rc = br_read_bits(br, 7U, &extra);
                if (rc != BEAM_OK) return rc;
                rep = 11U + extra;
            } else {
                return BEAM_ERR_CORRUPT;
            }
            if (rep > total - idx) {
                return BEAM_ERR_CORRUPT;
            }
            for (uint32_t r = 0; r < rep; r++) {
                lengths[idx++] = val;
            }
        }
    }

    /* End-of-block symbol 256 must have a code length. */
    if (lengths[256] == 0U) {
        return BEAM_ERR_CORRUPT;
    }

    huff_table_t lit_h, dist_h;
    rc = huff_build(&lit_h, lengths, nlen, DEFLATE_MAX_BITS);
    if (rc != BEAM_OK) {
        return rc;
    }
    rc = huff_build(&dist_h, lengths + nlen, ndist, DEFLATE_MAX_BITS);
    if (rc != BEAM_OK) {
        return rc;
    }
    return inflate_codes(br, &lit_h, &dist_h, out, out_cap, out_pos);
}

static int inflate_stored(bit_reader_t *br, uint8_t *out, size_t out_cap, size_t *out_pos) {
    br_align_byte(br);
    uint8_t hdr[4];
    for (uint32_t i = 0; i < 4U; i++) {
        int rc = br_read_byte(br, &hdr[i]);
        if (rc != BEAM_OK) {
            return rc;
        }
    }
    uint16_t blen = (uint16_t)((uint16_t)hdr[0] | ((uint16_t)hdr[1] << 8));
    uint16_t nlen = (uint16_t)((uint16_t)hdr[2] | ((uint16_t)hdr[3] << 8));
    if (blen != (uint16_t)(~nlen)) {
        return BEAM_ERR_CORRUPT;
    }
    if ((size_t)blen > out_cap - *out_pos) {
        return BEAM_ERR_OVERFLOW;
    }
    if (br_bytes_left(br) < (size_t)blen) {
        return BEAM_ERR_TRUNCATED;
    }
    for (uint16_t i = 0; i < blen; i++) {
        int rc = br_read_byte(br, &out[(*out_pos)++]);
        if (rc != BEAM_OK) {
            return rc;
        }
    }
    return BEAM_OK;
}

static int zlib_inflate(const uint8_t *src, size_t src_len,
                        uint8_t *out, size_t out_cap, size_t *out_len) {
    if (src == NULL || out == NULL || out_len == NULL) {
        return BEAM_ERR_BAD_ARG;
    }
    /* Minimum RFC 1950 stream: 2-byte header + 4-byte Adler-32 trailer. */
    if (src_len < 6U) {
        return BEAM_ERR_TRUNCATED;
    }
    uint8_t cmf = src[0];
    uint8_t flg = src[1];
    if ((((uint32_t)cmf << 8) | (uint32_t)flg) % 31U != 0U) {
        return BEAM_ERR_CORRUPT;
    }
    if ((cmf & 0x0FU) != 8U || (cmf >> 4) > 7U) {
        return BEAM_ERR_CORRUPT;
    }
    if ((flg & 0x20U) != 0U) {
        /* Preset dictionary (FDICT=1) unsupported. */
        return BEAM_ERR_UNSUPPORTED;
    }

    bit_reader_t br;
    br.src = src;
    br.pos = 2U;
    br.end = src_len - 4U;
    br.bit_buf = 0U;
    br.bit_cnt = 0U;

    size_t out_pos = 0U;
    uint32_t bfinal = 0U;
    do {
        uint32_t btype = 0U;
        int rc = br_read_bits(&br, 1U, &bfinal);
        if (rc != BEAM_OK) return rc;
        rc = br_read_bits(&br, 2U, &btype);
        if (rc != BEAM_OK) return rc;

        if (btype == 0U) {
            rc = inflate_stored(&br, out, out_cap, &out_pos);
        } else if (btype == 1U) {
            rc = inflate_fixed(&br, out, out_cap, &out_pos);
        } else if (btype == 2U) {
            rc = inflate_dynamic(&br, out, out_cap, &out_pos);
        } else {
            return BEAM_ERR_CORRUPT;
        }
        if (rc != BEAM_OK) {
            return rc;
        }
    } while (bfinal == 0U);

    br_align_byte(&br);
    if (br_bytes_left(&br) != 0U) {
        return BEAM_ERR_CORRUPT;
    }

    uint32_t expected_adler = read_be32(src + src_len - 4U);
    uint32_t actual_adler = adler32_compute(out, out_pos);
    if (actual_adler != expected_adler) {
        return BEAM_ERR_CORRUPT;
    }

    *out_len = out_pos;
    return BEAM_OK;
}

static int skip_ext_list(const uint8_t *code, size_t code_len, size_t *pos, int64_t count,
                         int32_t *max_lit_idx, int is_select, int is_tuple_arity,
                         uint32_t lbl_count) {
    if (count < 0 || (uint64_t)count > (BEAM_SELECT_MAX_PAIRS * 2ULL)) {
        return BEAM_ERR_BAD_OPERAND;
    }
    if (is_select && (count & 1) != 0) {
        return BEAM_ERR_BAD_OPERAND;
    }
    for (int64_t i = 0; i < count; i++) {
        beam_operand_t elem;
        int rc = beam_decode_operand(code, code_len, pos, &elem);
        if (rc != BEAM_OK) {
            return rc;
        }
        if (elem.tag == BEAM_TAG_Z && elem.z_subtag == BEAM_Z_LIST) {
            return BEAM_ERR_BAD_OPERAND;
        }
        if (is_select && (i & 1) != 0) {
            if (elem.tag != BEAM_TAG_F || elem.val < 1 || (uint32_t)elem.val > lbl_count) {
                return BEAM_ERR_BAD_LABEL;
            }
        } else if (is_tuple_arity && (i & 1) == 0) {
            if (elem.tag != BEAM_TAG_U || elem.val < 0) {
                return BEAM_ERR_BAD_OPERAND;
            }
        } else if (elem.tag == BEAM_TAG_Z && elem.z_subtag == BEAM_Z_LITERAL) {
            if (elem.val < 0 || elem.val >= (int64_t)BEAM_MAX_LITERALS) {
                return BEAM_ERR_BAD_OPERAND;
            }
            if ((int32_t)elem.val > *max_lit_idx) {
                *max_lit_idx = (int32_t)elem.val;
            }
        }
    }
    return BEAM_OK;
}

/* Number of fixed operands for a supported BEAM opcode. Returns -1 if unknown. */
static int opcode_arity(uint8_t op) {
    switch (op) {
    case BEAM_OP_INT_CODE_END:
    case BEAM_OP_RETURN:
    case BEAM_OP_SEND:
    case BEAM_OP_REMOVE_MESSAGE:
    case BEAM_OP_TIMEOUT:
    case BEAM_OP_IF_END:
        return 0;

    case BEAM_OP_CALL_FUN:
    case BEAM_OP_LABEL:
    case BEAM_OP_DEALLOCATE:
    case BEAM_OP_LOOP_REC_END:
    case BEAM_OP_WAIT:
    case BEAM_OP_JUMP:
    case BEAM_OP_BADMATCH:
    case BEAM_OP_CASE_END:
    case BEAM_OP_INIT_YREGS:
        return 1;

    case BEAM_OP_CALL:
    case BEAM_OP_CALL_ONLY:
    case BEAM_OP_CALL_EXT:
    case BEAM_OP_CALL_EXT_ONLY:
    case BEAM_OP_BIF0:
    case BEAM_OP_ALLOCATE:
    case BEAM_OP_TEST_HEAP:
    case BEAM_OP_LOOP_REC:
    case BEAM_OP_WAIT_TIMEOUT:
    case BEAM_OP_IS_INTEGER:
    case BEAM_OP_IS_ATOM:
    case BEAM_OP_IS_PID:
    case BEAM_OP_IS_REFERENCE:
    case BEAM_OP_IS_NIL:
    case BEAM_OP_IS_FUNCTION:
    case BEAM_OP_IS_BINARY:
    case BEAM_OP_IS_LIST:
    case BEAM_OP_IS_NONEMPTY_LIST:
    case BEAM_OP_IS_TUPLE:
    case BEAM_OP_IS_MAP:
    case BEAM_OP_MOVE:
    case BEAM_OP_PUT_TUPLE2:
    case BEAM_OP_SWAP:
    case BEAM_OP_TRIM:
    case BEAM_OP_GET_HD:
    case BEAM_OP_GET_TL:
        return 2;

    case BEAM_OP_FUNC_INFO:
    case BEAM_OP_CALL_LAST:
    case BEAM_OP_CALL_EXT_LAST:
    case BEAM_OP_ALLOCATE_HEAP:
    case BEAM_OP_IS_LT:
    case BEAM_OP_IS_GE:
    case BEAM_OP_IS_EQ:
    case BEAM_OP_IS_NE:
    case BEAM_OP_IS_EQ_EXACT:
    case BEAM_OP_IS_NE_EXACT:
    case BEAM_OP_TEST_ARITY:
    case BEAM_OP_SELECT_VAL:
    case BEAM_OP_SELECT_TUPLE_ARITY:
    case BEAM_OP_GET_LIST:
    case BEAM_OP_GET_TUPLE_ELEMENT:
    case BEAM_OP_PUT_LIST:
    case BEAM_OP_BS_TEST_TAIL2:
    case BEAM_OP_MAKE_FUN3:
    case BEAM_OP_CALL_FUN2:
    case BEAM_OP_BS_MATCH:
    case BEAM_OP_IS_FUNCTION2:
    case BEAM_OP_GET_MAP_ELEMENTS:
    case BEAM_OP_HAS_MAP_FIELDS:
        return 3;

    case BEAM_OP_BIF1:
    case BEAM_OP_BS_START_MATCH3:
    case BEAM_OP_BS_START_MATCH4:
        return 4;

    case BEAM_OP_BIF2:
    case BEAM_OP_GC_BIF1:
    case BEAM_OP_BS_START_MATCH2:
    case BEAM_OP_BS_SKIP_BITS2:
    case BEAM_OP_PUT_MAP_ASSOC:
    case BEAM_OP_PUT_MAP_EXACT:
        return 5;

    case BEAM_OP_GC_BIF2:
    case BEAM_OP_BS_CREATE_BIN:
        return 6;

    case BEAM_OP_GC_BIF3:
    case BEAM_OP_BS_GET_INTEGER2:
    case BEAM_OP_BS_GET_BINARY2:
        return 7;

    default:
        return -1;
    }
}

static int parse_atom_chunk(const uint8_t *data, size_t len, int is_utf8, beam_module_t *mod) {
    if (len < 4U) {
        return BEAM_ERR_TRUNCATED;
    }
    uint32_t count = read_be32(data);
    if (count > BEAM_MAX_ATOMS) {
        return BEAM_ERR_OVERFLOW;
    }
    size_t pos = 4U;
    for (uint32_t i = 0; i < count; i++) {
        if (pos >= len) {
            return BEAM_ERR_TRUNCATED;
        }
        uint8_t alen = data[pos++];
        if (alen > BEAM_MAX_ATOM_LEN) {
            return BEAM_ERR_OVERFLOW;
        }
        if (len - pos < alen) {
            return BEAM_ERR_TRUNCATED;
        }
        mod->atoms[i].len = alen;
        beam_copy(mod->atoms[i].text, data + pos, alen);
        mod->atoms[i].text[alen] = '\0';
        pos += alen;
    }
    mod->atom_count = count;
    mod->atoms_utf8 = is_utf8;
    return BEAM_OK;
}

static int parse_impt_chunk(const uint8_t *data, size_t len, beam_module_t *mod) {
    if (len < 4U) {
        return BEAM_ERR_TRUNCATED;
    }
    uint32_t count = read_be32(data);
    if (count > BEAM_MAX_IMPORTS) {
        return BEAM_ERR_OVERFLOW;
    }
    if ((size_t)count > (len - 4U) / 12U) {
        return BEAM_ERR_TRUNCATED;
    }
    size_t pos = 4U;
    for (uint32_t i = 0; i < count; i++) {
        uint32_t m = read_be32(data + pos);
        uint32_t f = read_be32(data + pos + 4U);
        uint32_t a = read_be32(data + pos + 8U);
        if (a > BEAM_NUM_X_REGS) {
            return BEAM_ERR_BAD_CHUNK;
        }
        mod->imports[i].mod_atom = m;
        mod->imports[i].fun_atom = f;
        mod->imports[i].arity = a;
        pos += 12U;
    }
    mod->import_count = count;
    return BEAM_OK;
}

static int parse_expt_chunk(const uint8_t *data, size_t len, beam_module_t *mod) {
    if (len < 4U) {
        return BEAM_ERR_TRUNCATED;
    }
    uint32_t count = read_be32(data);
    if (count > BEAM_MAX_EXPORTS) {
        return BEAM_ERR_OVERFLOW;
    }
    if ((size_t)count > (len - 4U) / 12U) {
        return BEAM_ERR_TRUNCATED;
    }
    size_t pos = 4U;
    for (uint32_t i = 0; i < count; i++) {
        uint32_t f = read_be32(data + pos);
        uint32_t a = read_be32(data + pos + 4U);
        uint32_t lbl = read_be32(data + pos + 8U);
        if (a > BEAM_NUM_X_REGS) {
            return BEAM_ERR_BAD_CHUNK;
        }
        mod->exports[i].fun_atom = f;
        mod->exports[i].arity = a;
        mod->exports[i].label = lbl;
        pos += 12U;
    }
    mod->export_count = count;
    return BEAM_OK;
}

static int etf_validate_term(const uint8_t *buf, size_t len, size_t *pos, uint32_t depth) {
    if (depth > BEAM_COPY_MAX_DEPTH) {
        return BEAM_ERR_OVERFLOW;
    }
    if (*pos >= len) {
        return BEAM_ERR_TRUNCATED;
    }
    uint8_t tag = buf[(*pos)++];
    switch (tag) {
    case 97U: /* SMALL_INTEGER_EXT */
        if (len - *pos < 1U) {
            return BEAM_ERR_TRUNCATED;
        }
        *pos += 1U;
        return BEAM_OK;

    case 98U: /* INTEGER_EXT */
        if (len - *pos < 4U) {
            return BEAM_ERR_TRUNCATED;
        }
        *pos += 4U;
        return BEAM_OK;

    case 100U: /* ATOM_EXT */
    case 118U: /* ATOM_UTF8_EXT */ {
        if (len - *pos < 2U) {
            return BEAM_ERR_TRUNCATED;
        }
        uint16_t alen = read_be16(buf + *pos);
        *pos += 2U;
        if (alen > BEAM_MAX_ATOM_LEN) {
            return BEAM_ERR_OVERFLOW;
        }
        if (len - *pos < alen) {
            return BEAM_ERR_TRUNCATED;
        }
        *pos += alen;
        return BEAM_OK;
    }

    case 115U: /* SMALL_ATOM_EXT */
    case 119U: /* SMALL_ATOM_UTF8_EXT */ {
        if (len - *pos < 1U) {
            return BEAM_ERR_TRUNCATED;
        }
        uint8_t alen = buf[(*pos)++];
        if (alen > BEAM_MAX_ATOM_LEN) {
            return BEAM_ERR_OVERFLOW;
        }
        if (len - *pos < alen) {
            return BEAM_ERR_TRUNCATED;
        }
        *pos += alen;
        return BEAM_OK;
    }

    case 104U: /* SMALL_TUPLE_EXT */ {
        if (len - *pos < 1U) {
            return BEAM_ERR_TRUNCATED;
        }
        uint32_t ar = buf[(*pos)++];
        if (ar > BEAM_MAX_LIT_WORDS) {
            return BEAM_ERR_OVERFLOW;
        }
        for (uint32_t i = 0; i < ar; i++) {
            int rc = etf_validate_term(buf, len, pos, depth + 1U);
            if (rc != BEAM_OK) {
                return rc;
            }
        }
        return BEAM_OK;
    }

    case 105U: /* LARGE_TUPLE_EXT */ {
        if (len - *pos < 4U) {
            return BEAM_ERR_TRUNCATED;
        }
        uint32_t ar = read_be32(buf + *pos);
        *pos += 4U;
        if (ar > BEAM_MAX_LIT_WORDS) {
            return BEAM_ERR_OVERFLOW;
        }
        for (uint32_t i = 0; i < ar; i++) {
            int rc = etf_validate_term(buf, len, pos, depth + 1U);
            if (rc != BEAM_OK) {
                return rc;
            }
        }
        return BEAM_OK;
    }

    case 106U: /* NIL_EXT */
        return BEAM_OK;

    case 107U: /* STRING_EXT */ {
        if (len - *pos < 2U) {
            return BEAM_ERR_TRUNCATED;
        }
        uint16_t slen = read_be16(buf + *pos);
        *pos += 2U;
        if (len - *pos < slen) {
            return BEAM_ERR_TRUNCATED;
        }
        *pos += slen;
        return BEAM_OK;
    }

    case 108U: /* LIST_EXT */ {
        if (len - *pos < 4U) {
            return BEAM_ERR_TRUNCATED;
        }
        uint32_t llen = read_be32(buf + *pos);
        *pos += 4U;
        if (llen > BEAM_MAX_LIT_WORDS) {
            return BEAM_ERR_OVERFLOW;
        }
        for (uint32_t i = 0; i < llen; i++) {
            int rc = etf_validate_term(buf, len, pos, depth + 1U);
            if (rc != BEAM_OK) {
                return rc;
            }
        }
        return etf_validate_term(buf, len, pos, depth + 1U);
    }

    case 109U: /* BINARY_EXT */ {
        if (len - *pos < 4U) {
            return BEAM_ERR_TRUNCATED;
        }
        uint32_t blen = read_be32(buf + *pos);
        *pos += 4U;
        if (blen > BEAM_MAX_LIT_BYTES) {
            return BEAM_ERR_OVERFLOW;
        }
        if (len - *pos < blen) {
            return BEAM_ERR_TRUNCATED;
        }
        *pos += blen;
        return BEAM_OK;
    }

    case 110U: /* SMALL_BIG_EXT */ {
        if (len - *pos < 2U) {
            return BEAM_ERR_TRUNCATED;
        }
        uint8_t n = buf[(*pos)++];
        uint8_t sign = buf[(*pos)++];
        if (sign > 1U) {
            return BEAM_ERR_BAD_CHUNK;
        }
        if (n > 8U) {
            return BEAM_ERR_OVERFLOW;
        }
        if (len - *pos < n) {
            return BEAM_ERR_TRUNCATED;
        }
        /* Bound magnitude so value fits signed 61-bit small integer. */
        uint64_t mag = 0;
        for (uint8_t i = 0; i < n; i++) {
            mag |= ((uint64_t)buf[*pos + i]) << (i * 8U);
        }
        uint64_t lim = sign ? (1ULL << 60) : ((1ULL << 60) - 1ULL);
        if (mag > lim) {
            return BEAM_ERR_OVERFLOW;
        }
        *pos += n;
        return BEAM_OK;
    }

    case 116U: /* MAP_EXT */ {
        if (len - *pos < 4U) {
            return BEAM_ERR_TRUNCATED;
        }
        uint32_t ar = read_be32(buf + *pos);
        *pos += 4U;
        if (ar > BEAM_MAP_MAX_PAIRS) {
            return BEAM_ERR_OVERFLOW;
        }
        for (uint32_t i = 0; i < ar; i++) {
            int rc = etf_validate_term(buf, len, pos, depth + 1U);
            if (rc != BEAM_OK) {
                return rc;
            }
            rc = etf_validate_term(buf, len, pos, depth + 1U);
            if (rc != BEAM_OK) {
                return rc;
            }
        }
        return BEAM_OK;
    }

    default:
        return BEAM_ERR_UNSUPPORTED;
    }
}

static int parse_funt_chunk(const uint8_t *data, size_t len, beam_module_t *mod) {
    if (len < 4U) {
        return BEAM_ERR_TRUNCATED;
    }
    uint32_t count = read_be32(data);
    if (count > BEAM_MAX_FUNS) {
        return BEAM_ERR_OVERFLOW;
    }
    if ((size_t)count > (len - 4U) / 24U) {
        return BEAM_ERR_TRUNCATED;
    }
    size_t pos = 4U;
    for (uint32_t i = 0; i < count; i++) {
        uint32_t atom_idx = read_be32(data + pos);
        uint32_t arity = read_be32(data + pos + 4U);
        uint32_t lbl = read_be32(data + pos + 8U);
        uint32_t index = read_be32(data + pos + 12U);
        uint32_t num_free = read_be32(data + pos + 16U);
        uint32_t old_uniq = read_be32(data + pos + 20U);
        if (arity > BEAM_NUM_X_REGS || num_free > BEAM_FUN_MAX_FREE ||
            arity + num_free > BEAM_NUM_X_REGS) {
            return BEAM_ERR_BAD_CHUNK;
        }
        mod->lambdas[i].atom_idx = atom_idx;
        mod->lambdas[i].arity = arity;
        mod->lambdas[i].label = lbl;
        mod->lambdas[i].index = index;
        mod->lambdas[i].num_free = num_free;
        mod->lambdas[i].old_uniq = old_uniq;
        pos += 24U;
    }
    mod->lambda_count = count;
    return BEAM_OK;
}

static int parse_litt_chunk(const uint8_t *data, size_t len, beam_module_t *mod) {
    if (len < 4U) {
        return BEAM_ERR_TRUNCATED;
    }
    uint32_t uncomp_size = read_be32(data);
    const uint8_t *table = NULL;
    size_t table_len = 0U;

    if (uncomp_size != 0U) {
        if (uncomp_size > BEAM_MAX_LITT_INFLATE_BYTES) {
            return BEAM_ERR_OVERFLOW;
        }
        size_t inflated_len = 0U;
        int irc = zlib_inflate(data + 4U, len - 4U,
                               mod->lit_inflated, (size_t)uncomp_size,
                               &inflated_len);
        if (irc != BEAM_OK) {
            return irc;
        }
        if (inflated_len != (size_t)uncomp_size) {
            return BEAM_ERR_CORRUPT;
        }
        table = mod->lit_inflated;
        table_len = inflated_len;
    } else {
        table = data + 4U;
        table_len = len - 4U;
    }

    if (table_len < 4U) {
        return BEAM_ERR_TRUNCATED;
    }
    uint32_t count = read_be32(table);
    if (count > BEAM_MAX_LITERALS) {
        return BEAM_ERR_OVERFLOW;
    }
    size_t pos = 4U;
    mod->lit_data = table;
    mod->lit_data_len = table_len;
    for (uint32_t i = 0; i < count; i++) {
        if (table_len - pos < 4U) {
            return BEAM_ERR_TRUNCATED;
        }
        uint32_t item_len = read_be32(table + pos);
        pos += 4U;
        if (item_len == 0U || item_len > BEAM_MAX_LIT_BYTES) {
            return BEAM_ERR_BAD_CHUNK;
        }
        if (table_len - pos < item_len) {
            return BEAM_ERR_TRUNCATED;
        }
        /* Validate standard OTP ETF header (131) and bounded payload. */
        const uint8_t *item = table + pos;
        if (item[0] != 131U) {
            return BEAM_ERR_BAD_CHUNK;
        }
        size_t epos = 1U;
        int rc = etf_validate_term(item, item_len, &epos, 0U);
        if (rc != BEAM_OK) {
            return rc;
        }
        if (epos != item_len) {
            return BEAM_ERR_BAD_CHUNK;
        }
        mod->lit_off[i] = (uint32_t)pos;
        mod->lit_len[i] = item_len;
        pos += item_len;
    }
    if (uncomp_size != 0U && pos != table_len) {
        return BEAM_ERR_CORRUPT;
    }
    mod->lit_count = count;
    return BEAM_OK;
}

static int skip_init_yregs_list(const uint8_t *code, size_t code_len, size_t *pos,
                                int64_t count) {
    if (count < 0 || (uint64_t)count > BEAM_PROC_STACK_WORDS) {
        return BEAM_ERR_BAD_OPERAND;
    }
    for (int64_t i = 0; i < count; i++) {
        beam_operand_t elem;
        int rc = beam_decode_operand(code, code_len, pos, &elem);
        if (rc != BEAM_OK) {
            return rc;
        }
        if (elem.tag != BEAM_TAG_Y || elem.val < 0 ||
            elem.val >= (int64_t)BEAM_PROC_STACK_WORDS) {
            return BEAM_ERR_BAD_OPERAND;
        }
    }
    return BEAM_OK;
}

static int skip_bs_create_list(const uint8_t *code, size_t code_len, size_t *pos,
                               int64_t count, int32_t *max_lit_idx) {
    if (count < 0 || (count % 6) != 0 ||
        (uint64_t)count > BEAM_BS_CREATE_MAX_WORDS) {
        return BEAM_ERR_BAD_OPERAND;
    }
    for (int64_t i = 0; i < count; i++) {
        beam_operand_t elem;
        int rc = beam_decode_operand(code, code_len, pos, &elem);
        if (rc != BEAM_OK) {
            return rc;
        }
        if (elem.tag == BEAM_TAG_Z && elem.z_subtag == BEAM_Z_LIST) {
            return BEAM_ERR_BAD_OPERAND;
        }
        if ((i % 6) == 0 && (elem.tag != BEAM_TAG_A || elem.val < 1)) {
            return BEAM_ERR_BAD_OPERAND;
        }
        if (elem.tag == BEAM_TAG_Z && elem.z_subtag == BEAM_Z_LITERAL) {
            if (elem.val < 0 || elem.val >= (int64_t)BEAM_MAX_LITERALS) {
                return BEAM_ERR_BAD_OPERAND;
            }
            if ((int32_t)elem.val > *max_lit_idx) {
                *max_lit_idx = (int32_t)elem.val;
            }
        }
    }
    return BEAM_OK;
}

static int is_valid_map_operand(const beam_operand_t *op, int32_t *max_lit_idx) {
    if (op->tag == BEAM_TAG_X) {
        return op->val >= 0 && op->val < (int64_t)BEAM_NUM_X_REGS;
    }
    if (op->tag == BEAM_TAG_Y) {
        return op->val >= 0 && op->val < (int64_t)BEAM_PROC_STACK_WORDS;
    }
    if (op->tag == BEAM_TAG_I) {
        return 1;
    }
    if (op->tag == BEAM_TAG_A) {
        return op->val >= 0;
    }
    if (op->tag == BEAM_TAG_Z && op->z_subtag == BEAM_Z_LITERAL) {
        if (op->val < 0 || op->val >= (int64_t)BEAM_MAX_LITERALS) {
            return 0;
        }
        if ((int32_t)op->val > *max_lit_idx) {
            *max_lit_idx = (int32_t)op->val;
        }
        return 1;
    }
    return 0;
}

static int skip_map_kv_list(const uint8_t *code, size_t code_len, size_t *pos,
                            int64_t count, int32_t *max_lit_idx) {
    if (count < 0 || (count & 1) != 0 ||
        (uint64_t)count > (BEAM_MAP_MAX_PAIRS * 2ULL)) {
        return BEAM_ERR_BAD_OPERAND;
    }
    for (int64_t i = 0; i < count; i++) {
        beam_operand_t elem;
        int rc = beam_decode_operand(code, code_len, pos, &elem);
        if (rc != BEAM_OK) {
            return rc;
        }
        if (!is_valid_map_operand(&elem, max_lit_idx)) {
            return BEAM_ERR_BAD_OPERAND;
        }
    }
    return BEAM_OK;
}

static int skip_map_keys_list(const uint8_t *code, size_t code_len, size_t *pos,
                              int64_t count, int32_t *max_lit_idx) {
    if (count < 1 || (uint64_t)count > BEAM_MAP_MAX_PAIRS) {
        return BEAM_ERR_BAD_OPERAND;
    }
    for (int64_t i = 0; i < count; i++) {
        beam_operand_t elem;
        int rc = beam_decode_operand(code, code_len, pos, &elem);
        if (rc != BEAM_OK) {
            return rc;
        }
        if (!is_valid_map_operand(&elem, max_lit_idx)) {
            return BEAM_ERR_BAD_OPERAND;
        }
    }
    return BEAM_OK;
}

static int skip_map_get_list(const uint8_t *code, size_t code_len, size_t *pos,
                             int64_t count, int32_t *max_lit_idx) {
    if (count < 0 || (count & 1) != 0 ||
        (uint64_t)count > (BEAM_MAP_MAX_PAIRS * 2ULL)) {
        return BEAM_ERR_BAD_OPERAND;
    }
    for (int64_t i = 0; i < count; i++) {
        beam_operand_t elem;
        int rc = beam_decode_operand(code, code_len, pos, &elem);
        if (rc != BEAM_OK) {
            return rc;
        }
        if (elem.tag == BEAM_TAG_Z && elem.z_subtag == BEAM_Z_LIST) {
            return BEAM_ERR_BAD_OPERAND;
        }
        if ((i & 1) != 0) {
            if (elem.tag != BEAM_TAG_X && elem.tag != BEAM_TAG_Y) {
                return BEAM_ERR_BAD_OPERAND;
            }
        } else if (elem.tag == BEAM_TAG_Z && elem.z_subtag == BEAM_Z_LITERAL) {
            if (elem.val < 0 || elem.val >= (int64_t)BEAM_MAX_LITERALS) {
                return BEAM_ERR_BAD_OPERAND;
            }
            if ((int32_t)elem.val > *max_lit_idx) {
                *max_lit_idx = (int32_t)elem.val;
            }
        }
    }
    return BEAM_OK;
}

static int skip_bs_match_list(const uint8_t *code, size_t code_len, size_t *pos,
                              int64_t count, int32_t *max_lit_idx) {
    if (count < 0 || (uint64_t)count > BEAM_BS_MATCH_MAX_WORDS) {
        return BEAM_ERR_BAD_OPERAND;
    }
    for (int64_t i = 0; i < count; i++) {
        beam_operand_t elem;
        int rc = beam_decode_operand(code, code_len, pos, &elem);
        if (rc != BEAM_OK) {
            return rc;
        }
        if (elem.tag == BEAM_TAG_Z && elem.z_subtag == BEAM_Z_LIST) {
            return BEAM_ERR_BAD_OPERAND;
        }
        if (elem.tag == BEAM_TAG_Z && elem.z_subtag == BEAM_Z_LITERAL) {
            if (elem.val < 0 || elem.val >= (int64_t)BEAM_MAX_LITERALS) {
                return BEAM_ERR_BAD_OPERAND;
            }
            if ((int32_t)elem.val > *max_lit_idx) {
                *max_lit_idx = (int32_t)elem.val;
            }
        }
    }
    return BEAM_OK;
}

static int parse_code_chunk(const uint8_t *data, size_t len, beam_module_t *mod,
                            uint8_t label_seen[BEAM_MAX_LABELS + 1U],
                            int32_t *out_max_lit_idx,
                            int8_t fun_env_count[BEAM_MAX_FUNS],
                            int32_t *out_max_fun_idx) {
    if (len < 20U) {
        return BEAM_ERR_TRUNCATED;
    }
    uint32_t sub_size = read_be32(data);
    if (sub_size < 16U || (size_t)sub_size > len - 4U) {
        return BEAM_ERR_BAD_CODE;
    }
    uint32_t iset = read_be32(data + 4U);
    uint32_t op_max = read_be32(data + 8U);
    uint32_t lbl_count = read_be32(data + 12U);
    uint32_t fn_count = read_be32(data + 16U);

    if (iset != 0U) {
        return BEAM_ERR_UNSUPPORTED;
    }
    if (lbl_count > BEAM_MAX_LABELS) {
        return BEAM_ERR_OVERFLOW;
    }

    size_t code_start = 4U + (size_t)sub_size;
    if (code_start >= len) {
        return BEAM_ERR_TRUNCATED;
    }

    mod->code_sub_size = sub_size;
    mod->instruction_set = iset;
    mod->opcode_max = op_max;
    mod->label_count = lbl_count;
    mod->function_count = fn_count;
    mod->code = data + code_start;
    mod->code_len = len - code_start;

    /* Pre-scan and validate every instruction, index labels and func_info entries. */
    size_t pos = 0;
    int saw_end = 0;
    int32_t max_lit_idx = -1;
    int32_t max_fun_idx = -1;
    mod->func_count = 0U;
    while (pos < mod->code_len) {
        uint32_t ins_off = (uint32_t)pos;
        uint8_t op = mod->code[pos++];
        int arity = opcode_arity(op);
        if (arity < 0) {
            return BEAM_ERR_UNSUPPORTED;
        }
        if (op == BEAM_OP_LABEL) {
            beam_operand_t lbl;
            int rc = beam_decode_operand(mod->code, mod->code_len, &pos, &lbl);
            if (rc != BEAM_OK) {
                return rc;
            }
            if (lbl.tag != BEAM_TAG_U || lbl.val < 1 ||
                (uint32_t)lbl.val > lbl_count) {
                return BEAM_ERR_BAD_LABEL;
            }
            uint32_t idx = (uint32_t)lbl.val;
            if (label_seen[idx]) {
                return BEAM_ERR_BAD_LABEL;
            }
            label_seen[idx] = 1U;
            mod->label_off[idx] = (uint32_t)pos;
            continue;
        }
        if (op == BEAM_OP_INT_CODE_END) {
            saw_end = 1;
            break;
        }
        if (op == BEAM_OP_FUNC_INFO) {
            beam_operand_t m_op, f_op, a_op;
            int rc = beam_decode_operand(mod->code, mod->code_len, &pos, &m_op);
            if (rc != BEAM_OK) return rc;
            rc = beam_decode_operand(mod->code, mod->code_len, &pos, &f_op);
            if (rc != BEAM_OK) return rc;
            rc = beam_decode_operand(mod->code, mod->code_len, &pos, &a_op);
            if (rc != BEAM_OK) return rc;
            if (m_op.tag != BEAM_TAG_A || m_op.val < 1 ||
                f_op.tag != BEAM_TAG_A || f_op.val < 1 ||
                a_op.tag != BEAM_TAG_U || a_op.val < 0 || a_op.val > (int64_t)BEAM_NUM_X_REGS) {
                return BEAM_ERR_BAD_OPERAND;
            }
            if (mod->func_count >= BEAM_MAX_FUNCS) {
                return BEAM_ERR_OVERFLOW;
            }
            beam_func_entry_t *fe = &mod->funcs[mod->func_count++];
            fe->start_off = ins_off;
            fe->mod_atom = (uint32_t)m_op.val;
            fe->fun_atom = (uint32_t)f_op.val;
            fe->arity = (uint32_t)a_op.val;
            continue;
        }
        int32_t pending_fun_idx = -1;
        for (int a = 0; a < arity; a++) {
            beam_operand_t operand;
            int rc = beam_decode_operand(mod->code, mod->code_len, &pos, &operand);
            if (rc != BEAM_OK) {
                return rc;
            }
            if (op == BEAM_OP_MAKE_FUN3 && a == 0) {
                if (operand.tag != BEAM_TAG_U || operand.val < 0 ||
                    operand.val >= (int64_t)BEAM_MAX_FUNS) {
                    return BEAM_ERR_BAD_OPERAND;
                }
                pending_fun_idx = (int32_t)operand.val;
                if (pending_fun_idx > max_fun_idx) {
                    max_fun_idx = pending_fun_idx;
                }
            } else if (op == BEAM_OP_MAKE_FUN3 && a == 2) {
                if (operand.tag != BEAM_TAG_Z || operand.z_subtag != BEAM_Z_LIST ||
                    operand.val < 0 || operand.val > (int64_t)BEAM_FUN_MAX_FREE) {
                    return BEAM_ERR_BAD_OPERAND;
                }
                if (pending_fun_idx >= 0) {
                    if (fun_env_count[pending_fun_idx] >= 0 &&
                        fun_env_count[pending_fun_idx] != (int8_t)operand.val) {
                        return BEAM_ERR_BAD_OPERAND;
                    }
                    fun_env_count[pending_fun_idx] = (int8_t)operand.val;
                }
                rc = skip_ext_list(mod->code, mod->code_len, &pos, operand.val,
                                   &max_lit_idx, 0, 0, lbl_count);
                if (rc != BEAM_OK) {
                    return rc;
                }
            } else if (op == BEAM_OP_BS_MATCH && a == 2) {
                if (operand.tag != BEAM_TAG_Z || operand.z_subtag != BEAM_Z_LIST) {
                    return BEAM_ERR_BAD_OPERAND;
                }
                rc = skip_bs_match_list(mod->code, mod->code_len, &pos,
                                        operand.val, &max_lit_idx);
                if (rc != BEAM_OK) {
                    return rc;
                }
            } else if (op == BEAM_OP_INIT_YREGS && a == 0) {
                if (operand.tag != BEAM_TAG_Z || operand.z_subtag != BEAM_Z_LIST) {
                    return BEAM_ERR_BAD_OPERAND;
                }
                rc = skip_init_yregs_list(mod->code, mod->code_len, &pos, operand.val);
                if (rc != BEAM_OK) {
                    return rc;
                }
            } else if (op == BEAM_OP_BS_CREATE_BIN && a == 0) {
                if (operand.tag == BEAM_TAG_F) {
                    if (operand.val < 0 || (uint32_t)operand.val > lbl_count) {
                        return BEAM_ERR_BAD_LABEL;
                    }
                } else if (operand.tag == BEAM_TAG_A) {
                    if (operand.val < 1) {
                        return BEAM_ERR_BAD_OPERAND;
                    }
                } else {
                    return BEAM_ERR_BAD_OPERAND;
                }
            } else if (op == BEAM_OP_BS_CREATE_BIN && a == 5) {
                if (operand.tag != BEAM_TAG_Z || operand.z_subtag != BEAM_Z_LIST) {
                    return BEAM_ERR_BAD_OPERAND;
                }
                rc = skip_bs_create_list(mod->code, mod->code_len, &pos,
                                         operand.val, &max_lit_idx);
                if (rc != BEAM_OK) {
                    return rc;
                }
            } else if (op == BEAM_OP_PUT_MAP_ASSOC && a == 0) {
                if (operand.tag != BEAM_TAG_F || operand.val < 0 ||
                    (uint32_t)operand.val > lbl_count) {
                    return BEAM_ERR_BAD_LABEL;
                }
            } else if (op == BEAM_OP_PUT_MAP_ASSOC && a == 2) {
                if (operand.tag != BEAM_TAG_X && operand.tag != BEAM_TAG_Y) {
                    return BEAM_ERR_BAD_OPERAND;
                }
            } else if (op == BEAM_OP_PUT_MAP_ASSOC && a == 3) {
                if (operand.tag != BEAM_TAG_U || operand.val < 0 ||
                    operand.val > (int64_t)BEAM_NUM_X_REGS) {
                    return BEAM_ERR_BAD_OPERAND;
                }
            } else if (op == BEAM_OP_PUT_MAP_ASSOC && a == 4) {
                if (operand.tag != BEAM_TAG_Z || operand.z_subtag != BEAM_Z_LIST ||
                    operand.val < 0 || (operand.val & 1) != 0 ||
                    (uint64_t)operand.val > (BEAM_MAP_MAX_PAIRS * 2ULL)) {
                    return BEAM_ERR_BAD_OPERAND;
                }
                rc = skip_ext_list(mod->code, mod->code_len, &pos, operand.val,
                                   &max_lit_idx, 0, 0, lbl_count);
                if (rc != BEAM_OK) {
                    return rc;
                }
            } else if (op == BEAM_OP_PUT_MAP_EXACT && a == 0) {
                if (operand.tag != BEAM_TAG_F || operand.val < 0 ||
                    (uint32_t)operand.val > lbl_count) {
                    return BEAM_ERR_BAD_LABEL;
                }
            } else if (op == BEAM_OP_PUT_MAP_EXACT && a == 1) {
                if (!is_valid_map_operand(&operand, &max_lit_idx)) {
                    return BEAM_ERR_BAD_OPERAND;
                }
            } else if (op == BEAM_OP_PUT_MAP_EXACT && a == 2) {
                if ((operand.tag != BEAM_TAG_X || operand.val < 0 ||
                     operand.val >= (int64_t)BEAM_NUM_X_REGS) &&
                    (operand.tag != BEAM_TAG_Y || operand.val < 0 ||
                     operand.val >= (int64_t)BEAM_PROC_STACK_WORDS)) {
                    return BEAM_ERR_BAD_OPERAND;
                }
            } else if (op == BEAM_OP_PUT_MAP_EXACT && a == 3) {
                if (operand.tag != BEAM_TAG_U || operand.val < 0 ||
                    operand.val > (int64_t)BEAM_NUM_X_REGS) {
                    return BEAM_ERR_BAD_OPERAND;
                }
            } else if (op == BEAM_OP_PUT_MAP_EXACT && a == 4) {
                if (operand.tag != BEAM_TAG_Z || operand.z_subtag != BEAM_Z_LIST) {
                    return BEAM_ERR_BAD_OPERAND;
                }
                rc = skip_map_kv_list(mod->code, mod->code_len, &pos,
                                      operand.val, &max_lit_idx);
                if (rc != BEAM_OK) {
                    return rc;
                }
            } else if (op == BEAM_OP_HAS_MAP_FIELDS && a == 0) {
                if (operand.tag != BEAM_TAG_F || operand.val < 1 ||
                    (uint32_t)operand.val > lbl_count) {
                    return BEAM_ERR_BAD_LABEL;
                }
            } else if (op == BEAM_OP_HAS_MAP_FIELDS && a == 1) {
                if (!is_valid_map_operand(&operand, &max_lit_idx)) {
                    return BEAM_ERR_BAD_OPERAND;
                }
            } else if (op == BEAM_OP_HAS_MAP_FIELDS && a == 2) {
                if (operand.tag != BEAM_TAG_Z || operand.z_subtag != BEAM_Z_LIST) {
                    return BEAM_ERR_BAD_OPERAND;
                }
                rc = skip_map_keys_list(mod->code, mod->code_len, &pos,
                                        operand.val, &max_lit_idx);
                if (rc != BEAM_OK) {
                    return rc;
                }
            } else if (op == BEAM_OP_GET_MAP_ELEMENTS && a == 0) {
                if (operand.tag != BEAM_TAG_F || operand.val < 0 ||
                    (uint32_t)operand.val > lbl_count) {
                    return BEAM_ERR_BAD_LABEL;
                }
            } else if (op == BEAM_OP_GET_MAP_ELEMENTS && a == 2) {
                if (operand.tag != BEAM_TAG_Z || operand.z_subtag != BEAM_Z_LIST) {
                    return BEAM_ERR_BAD_OPERAND;
                }
                rc = skip_map_get_list(mod->code, mod->code_len, &pos,
                                       operand.val, &max_lit_idx);
                if (rc != BEAM_OK) {
                    return rc;
                }
            } else if (op == BEAM_OP_PUT_TUPLE2 && a == 1) {
                if (operand.tag != BEAM_TAG_Z || operand.z_subtag != BEAM_Z_LIST) {
                    return BEAM_ERR_BAD_OPERAND;
                }
                rc = skip_ext_list(mod->code, mod->code_len, &pos, operand.val,
                                   &max_lit_idx, 0, 0, lbl_count);
                if (rc != BEAM_OK) {
                    return rc;
                }
            } else if ((op == BEAM_OP_SELECT_VAL || op == BEAM_OP_SELECT_TUPLE_ARITY) && a == 1) {
                if (operand.tag != BEAM_TAG_F || operand.val < 1 ||
                    (uint32_t)operand.val > lbl_count) {
                    return BEAM_ERR_BAD_LABEL;
                }
            } else if ((op == BEAM_OP_SELECT_VAL || op == BEAM_OP_SELECT_TUPLE_ARITY) && a == 2) {
                if (operand.tag != BEAM_TAG_Z || operand.z_subtag != BEAM_Z_LIST) {
                    return BEAM_ERR_BAD_OPERAND;
                }
                rc = skip_ext_list(mod->code, mod->code_len, &pos, operand.val,
                                   &max_lit_idx, 1,
                                   (op == BEAM_OP_SELECT_TUPLE_ARITY), lbl_count);
                if (rc != BEAM_OK) {
                    return rc;
                }
            } else if (operand.tag == BEAM_TAG_Z && operand.z_subtag == BEAM_Z_LIST) {
                return BEAM_ERR_BAD_OPERAND;
            } else if (operand.tag == BEAM_TAG_Z && operand.z_subtag == BEAM_Z_LITERAL) {
                if (operand.val < 0 || operand.val >= (int64_t)BEAM_MAX_LITERALS) {
                    return BEAM_ERR_BAD_OPERAND;
                }
                if ((int32_t)operand.val > max_lit_idx) {
                    max_lit_idx = (int32_t)operand.val;
                }
            }
        }
    }

    if (!saw_end) {
        return BEAM_ERR_BAD_CODE;
    }
    *out_max_lit_idx = max_lit_idx;
    *out_max_fun_idx = max_fun_idx;
    return BEAM_OK;
}

int beam_iff_parse(const uint8_t *data, size_t len, beam_module_t *mod) {
    if (data == NULL || mod == NULL) {
        return BEAM_ERR_BAD_ARG;
    }
    beam_zero(mod, sizeof(*mod));

    /* Minimum IFF container: "FOR1" + u32 size + "BEAM" (12 bytes). */
    if (len < 12U) {
        return BEAM_ERR_TRUNCATED;
    }
    if (!id_eq(data, "FOR1") || !id_eq(data + 8U, "BEAM")) {
        return BEAM_ERR_BAD_HEADER;
    }
    uint32_t form_size = read_be32(data + 4U);
    if (form_size < 4U) {
        return BEAM_ERR_BAD_HEADER;
    }
    if ((size_t)form_size > len - 8U) {
        return BEAM_ERR_TRUNCATED;
    }
    if ((size_t)form_size != len - 8U) {
        return BEAM_ERR_BAD_HEADER;
    }

    size_t pos = 12U;
    size_t end = 8U + (size_t)form_size;
    int saw_atom = 0;
    int saw_code = 0;
    int saw_impt = 0;
    int saw_expt = 0;
    int saw_litt = 0;
    int saw_funt = 0;
    int32_t max_lit_idx = -1;
    int32_t max_fun_idx = -1;
    uint8_t label_seen[BEAM_MAX_LABELS + 1U];
    int8_t fun_env_count[BEAM_MAX_FUNS];
    beam_zero(label_seen, sizeof(label_seen));
    for (uint32_t i = 0; i < BEAM_MAX_FUNS; i++) {
        fun_env_count[i] = -1;
    }

    while (pos < end) {
        if (end - pos < 8U) {
            return BEAM_ERR_TRUNCATED;
        }
        const uint8_t *cid = data + pos;
        uint32_t clen = read_be32(data + pos + 4U);
        pos += 8U;
        if ((size_t)clen > end - pos) {
            return BEAM_ERR_TRUNCATED;
        }
        const uint8_t *cdata = data + pos;
        int rc = BEAM_OK;

        if (id_eq(cid, "AtU8")) {
            if (saw_atom) {
                return BEAM_ERR_BAD_CHUNK;
            }
            rc = parse_atom_chunk(cdata, clen, 1, mod);
            saw_atom = 1;
        } else if (id_eq(cid, "Atom")) {
            if (saw_atom) {
                return BEAM_ERR_BAD_CHUNK;
            }
            rc = parse_atom_chunk(cdata, clen, 0, mod);
            saw_atom = 1;
        } else if (id_eq(cid, "Code")) {
            if (saw_code) {
                return BEAM_ERR_BAD_CHUNK;
            }
            rc = parse_code_chunk(cdata, clen, mod, label_seen, &max_lit_idx,
                                  fun_env_count, &max_fun_idx);
            saw_code = 1;
        } else if (id_eq(cid, "StrT")) {
            mod->strt = cdata;
            mod->strt_len = clen;
        } else if (id_eq(cid, "ImpT")) {
            if (saw_impt) {
                return BEAM_ERR_BAD_CHUNK;
            }
            rc = parse_impt_chunk(cdata, clen, mod);
            saw_impt = 1;
        } else if (id_eq(cid, "ExpT")) {
            if (saw_expt) {
                return BEAM_ERR_BAD_CHUNK;
            }
            rc = parse_expt_chunk(cdata, clen, mod);
            saw_expt = 1;
        } else if (id_eq(cid, "FunT")) {
            if (saw_funt) {
                return BEAM_ERR_BAD_CHUNK;
            }
            rc = parse_funt_chunk(cdata, clen, mod);
            saw_funt = 1;
        } else if (id_eq(cid, "LitT")) {
            if (saw_litt) {
                return BEAM_ERR_BAD_CHUNK;
            }
            rc = parse_litt_chunk(cdata, clen, mod);
            saw_litt = 1;
        } else {
            /* Standard IFF allows unknown informational chunks (LocT, Attr, etc.). */
            rc = BEAM_OK;
        }

        if (rc != BEAM_OK) {
            return rc;
        }

        pos += clen;
        /* 4-byte chunk padding. */
        size_t pad = (4U - (clen & 3U)) & 3U;
        if (pad > end - pos) {
            return BEAM_ERR_TRUNCATED;
        }
        pos += pad;
    }

    if (!saw_atom || !saw_code || !saw_impt || !saw_expt) {
        return BEAM_ERR_BAD_CHUNK;
    }
    if (mod->atom_count == 0U) {
        return BEAM_ERR_BAD_CHUNK;
    }

    /* Cross-validate import atom indices. */
    for (uint32_t i = 0; i < mod->import_count; i++) {
        if (mod->imports[i].mod_atom < 1U || mod->imports[i].mod_atom > mod->atom_count ||
            mod->imports[i].fun_atom < 1U || mod->imports[i].fun_atom > mod->atom_count) {
            return BEAM_ERR_BAD_CHUNK;
        }
    }

    /* Cross-validate export atom indices & target labels. */
    for (uint32_t i = 0; i < mod->export_count; i++) {
        if (mod->exports[i].fun_atom < 1U || mod->exports[i].fun_atom > mod->atom_count) {
            return BEAM_ERR_BAD_CHUNK;
        }
        uint32_t lbl = mod->exports[i].label;
        if (lbl < 1U || lbl > mod->label_count || !label_seen[lbl]) {
            return BEAM_ERR_BAD_LABEL;
        }
    }

    /* Cross-validate func_info atom indices. */
    for (uint32_t i = 0; i < mod->func_count; i++) {
        if (mod->funcs[i].mod_atom < 1U || mod->funcs[i].mod_atom > mod->atom_count ||
            mod->funcs[i].fun_atom < 1U || mod->funcs[i].fun_atom > mod->atom_count) {
            return BEAM_ERR_BAD_CHUNK;
        }
    }

    /* Cross-validate FunT entries & make_fun3 references. */
    for (uint32_t i = 0; i < mod->lambda_count; i++) {
        if (mod->lambdas[i].atom_idx < 1U || mod->lambdas[i].atom_idx > mod->atom_count) {
            return BEAM_ERR_BAD_CHUNK;
        }
        uint32_t lbl = mod->lambdas[i].label;
        if (lbl < 1U || lbl > mod->label_count || !label_seen[lbl]) {
            return BEAM_ERR_BAD_LABEL;
        }
    }
    if (max_fun_idx >= 0 && (!saw_funt || (uint32_t)max_fun_idx >= mod->lambda_count)) {
        return BEAM_ERR_BAD_OPERAND;
    }
    for (uint32_t i = 0; i < mod->lambda_count; i++) {
        if (fun_env_count[i] >= 0 && (uint32_t)fun_env_count[i] != mod->lambdas[i].num_free) {
            return BEAM_ERR_BAD_OPERAND;
        }
    }

    /* Cross-validate literal indices referenced by z=4 operands. */
    if (max_lit_idx >= 0 && (!saw_litt || (uint32_t)max_lit_idx >= mod->lit_count)) {
        return BEAM_ERR_BAD_OPERAND;
    }

    mod->raw = data;
    mod->raw_len = len;
    mod->loaded = 1;
    return BEAM_OK;
}

int beam_module_find_atom(const beam_module_t *mod, const char *name, uint32_t *out_idx) {
    if (mod == NULL || name == NULL || out_idx == NULL || !mod->loaded) {
        return BEAM_ERR_BAD_ARG;
    }
    size_t nlen = beam_cstr_len(name);
    for (uint32_t i = 0; i < mod->atom_count; i++) {
        if (beam_bytes_eq(mod->atoms[i].text, mod->atoms[i].len, name, nlen)) {
            *out_idx = i + 1U;
            return BEAM_OK;
        }
    }
    return BEAM_ERR_NO_FUNC;
}

int beam_module_find_export(const beam_module_t *mod, const char *fun_name,
                            uint32_t arity, uint32_t *out_label) {
    if (mod == NULL || fun_name == NULL || out_label == NULL || !mod->loaded) {
        return BEAM_ERR_BAD_ARG;
    }
    uint32_t fan_idx = 0;
    int rc = beam_module_find_atom(mod, fun_name, &fan_idx);
    if (rc != BEAM_OK) {
        return rc;
    }
    for (uint32_t i = 0; i < mod->export_count; i++) {
        if (mod->exports[i].fun_atom == fan_idx && mod->exports[i].arity == arity) {
            *out_label = mod->exports[i].label;
            return BEAM_OK;
        }
    }
    return BEAM_ERR_NO_FUNC;
}
