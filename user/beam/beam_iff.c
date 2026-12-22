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

    case BEAM_OP_LABEL:
    case BEAM_OP_DEALLOCATE:
    case BEAM_OP_LOOP_REC_END:
    case BEAM_OP_WAIT:
    case BEAM_OP_JUMP:
    case BEAM_OP_BADMATCH:
    case BEAM_OP_CASE_END:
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
    case BEAM_OP_IS_BINARY:
    case BEAM_OP_IS_LIST:
    case BEAM_OP_IS_NONEMPTY_LIST:
    case BEAM_OP_IS_TUPLE:
    case BEAM_OP_MOVE:
    case BEAM_OP_PUT_TUPLE2:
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
        return 3;

    case BEAM_OP_BIF1:
        return 4;

    case BEAM_OP_BIF2:
    case BEAM_OP_GC_BIF1:
        return 5;

    case BEAM_OP_GC_BIF2:
        return 6;

    case BEAM_OP_GC_BIF3:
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

    default:
        return BEAM_ERR_UNSUPPORTED;
    }
}

static int parse_litt_chunk(const uint8_t *data, size_t len, beam_module_t *mod) {
    if (len < 4U) {
        return BEAM_ERR_TRUNCATED;
    }
    uint32_t uncomp_size = read_be32(data);
    if (uncomp_size != 0U) {
        if (uncomp_size > BEAM_MAX_LITT_INFLATE_BYTES) {
            /* Exceeds freestanding LitT inflate cap. */
            return BEAM_ERR_OVERFLOW;
        }
        /* Compressed zlib LitT is unsupported in freestanding W2. */
        return BEAM_ERR_UNSUPPORTED;
    }
    if (len < 8U) {
        return BEAM_ERR_TRUNCATED;
    }
    uint32_t count = read_be32(data + 4U);
    if (count > BEAM_MAX_LITERALS) {
        return BEAM_ERR_OVERFLOW;
    }
    size_t pos = 8U;
    mod->lit_data = data;
    mod->lit_data_len = len;
    for (uint32_t i = 0; i < count; i++) {
        if (len - pos < 4U) {
            return BEAM_ERR_TRUNCATED;
        }
        uint32_t item_len = read_be32(data + pos);
        pos += 4U;
        if (item_len == 0U || item_len > BEAM_MAX_LIT_BYTES) {
            return BEAM_ERR_BAD_CHUNK;
        }
        if (len - pos < item_len) {
            return BEAM_ERR_TRUNCATED;
        }
        /* Validate standard OTP ETF header (131) and bounded payload. */
        const uint8_t *item = data + pos;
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
    mod->lit_count = count;
    return BEAM_OK;
}

static int parse_code_chunk(const uint8_t *data, size_t len, beam_module_t *mod,
                            uint8_t label_seen[BEAM_MAX_LABELS + 1U],
                            int32_t *out_max_lit_idx) {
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
        for (int a = 0; a < arity; a++) {
            beam_operand_t operand;
            int rc = beam_decode_operand(mod->code, mod->code_len, &pos, &operand);
            if (rc != BEAM_OK) {
                return rc;
            }
            if (op == BEAM_OP_PUT_TUPLE2 && a == 1) {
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
    int32_t max_lit_idx = -1;
    uint8_t label_seen[BEAM_MAX_LABELS + 1U];
    beam_zero(label_seen, sizeof(label_seen));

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
            rc = parse_code_chunk(cdata, clen, mod, label_seen, &max_lit_idx);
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
