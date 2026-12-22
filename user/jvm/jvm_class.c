/* Strict JVM 0xCAFEBABE .class parser (zero libc, zero heap-malloc).
 *
 * Enforces:
 *   - Magic (0xCAFEBABE) and major version bounds (45..69)
 *   - Class size, constant-pool count, field/method/exception table caps
 *   - Overflow-safe big-endian cursor reads
 *   - Two-slot Long/Double constant pool semantics
 *   - Second-pass reference validation across all constant pool entries
 *   - Exact end-of-file check (rejects trailing garbage)
 */
#include "jvm.h"

/* Freestanding-safe utility helpers. */
void *jvm_memcpy(void *dst, const void *src, size_t n) {
    uint8_t *d = (uint8_t *)dst;
    const uint8_t *s = (const uint8_t *)src;
    for (size_t i = 0; i < n; i++) {
        d[i] = s[i];
    }
    return dst;
}

void *jvm_memset(void *dst, int c, size_t n) {
    uint8_t *d = (uint8_t *)dst;
    uint8_t v = (uint8_t)c;
    for (size_t i = 0; i < n; i++) {
        d[i] = v;
    }
    return dst;
}

int jvm_memcmp(const void *a, const void *b, size_t n) {
    const uint8_t *pa = (const uint8_t *)a;
    const uint8_t *pb = (const uint8_t *)b;
    for (size_t i = 0; i < n; i++) {
        if (pa[i] != pb[i]) {
            return (int)pa[i] - (int)pb[i];
        }
    }
    return 0;
}

size_t jvm_strlen(const char *s) {
    size_t n = 0;
    while (s != NULL && s[n] != '\0') {
        n++;
    }
    return n;
}

int jvm_slice_eq(const uint8_t *a, size_t alen, const uint8_t *b, size_t blen) {
    if (alen != blen) {
        return 0;
    }
    return alen == 0 || jvm_memcmp(a, b, alen) == 0;
}

int jvm_slice_eq_cstr(const uint8_t *s, size_t len, const char *cstr) {
    size_t clen = jvm_strlen(cstr);
    return jvm_slice_eq(s, len, (const uint8_t *)cstr, clen);
}

int jvm_slice_starts_with(const uint8_t *s, size_t len, const char *prefix) {
    size_t plen = jvm_strlen(prefix);
    if (len < plen) {
        return 0;
    }
    return jvm_memcmp(s, prefix, plen) == 0;
}

void jvm_copy_slice_cstr(char *dst, size_t dst_cap, const uint8_t *src, size_t src_len) {
    if (dst == NULL || dst_cap == 0) {
        return;
    }
    size_t n = src_len;
    if (n >= dst_cap) {
        n = dst_cap - 1U;
    }
    if (n > 0 && src != NULL) {
        jvm_memcpy(dst, src, n);
    }
    dst[n] = '\0';
}

/* Overflow-safe bump arena. */
void jvm_arena_init(jvm_arena_t *arena, void *buf, size_t cap) {
    arena->base = (uint8_t *)buf;
    arena->cap = (buf != NULL) ? cap : 0U;
    arena->used = 0U;
}

void *jvm_arena_alloc(jvm_arena_t *arena, size_t size, size_t align) {
    if (arena == NULL || arena->base == NULL) {
        return NULL;
    }
    if (align == 0U) {
        align = 1U;
    }
    /* align must be power of two. */
    if ((align & (align - 1U)) != 0U) {
        return NULL;
    }
    size_t rem = arena->used & (align - 1U);
    size_t pad = (rem == 0U) ? 0U : (align - rem);
    if (pad > arena->cap - arena->used) {
        return NULL;
    }
    size_t start = arena->used + pad;
    if (size > arena->cap - start) {
        return NULL;
    }
    void *ptr = arena->base + start;
    arena->used = start + size;
    if (size > 0U) {
        jvm_memset(ptr, 0, size);
    }
    return ptr;
}

/* Overflow-safe big-endian cursor. */
typedef struct class_cursor {
    const uint8_t *data;
    size_t len;
    size_t pos;
} class_cursor_t;

static int rd_u1(class_cursor_t *c, uint8_t *out) {
    if (c->len - c->pos < 1U) {
        return JVM_ERR_TRUNCATED;
    }
    *out = c->data[c->pos++];
    return JVM_OK;
}

static int rd_u2(class_cursor_t *c, uint16_t *out) {
    if (c->len - c->pos < 2U) {
        return JVM_ERR_TRUNCATED;
    }
    uint16_t v = (uint16_t)(((uint16_t)c->data[c->pos] << 8) |
                            (uint16_t)c->data[c->pos + 1U]);
    c->pos += 2U;
    *out = v;
    return JVM_OK;
}

static int rd_u4(class_cursor_t *c, uint32_t *out) {
    if (c->len - c->pos < 4U) {
        return JVM_ERR_TRUNCATED;
    }
    uint32_t v = ((uint32_t)c->data[c->pos] << 24) |
                 ((uint32_t)c->data[c->pos + 1U] << 16) |
                 ((uint32_t)c->data[c->pos + 2U] << 8) |
                 (uint32_t)c->data[c->pos + 3U];
    c->pos += 4U;
    *out = v;
    return JVM_OK;
}

static int rd_slice(class_cursor_t *c, size_t n, const uint8_t **out) {
    if (n > c->len - c->pos) {
        return JVM_ERR_TRUNCATED;
    }
    *out = c->data + c->pos;
    c->pos += n;
    return JVM_OK;
}

static int validate_mutf8(const uint8_t *bytes, uint16_t len) {
    uint16_t i = 0;
    while (i < len) {
        uint8_t b0 = bytes[i];
        if (b0 == 0x00U || b0 >= 0xF0U) {
            return JVM_ERR_BAD_CLASS;
        }
        if ((b0 & 0x80U) == 0U) {
            i += 1U;
        } else if ((b0 & 0xE0U) == 0xC0U) {
            if ((uint32_t)(len - i) < 2U) {
                return JVM_ERR_BAD_CLASS;
            }
            if ((bytes[i + 1U] & 0xC0U) != 0x80U) {
                return JVM_ERR_BAD_CLASS;
            }
            i += 2U;
        } else if ((b0 & 0xF0U) == 0xE0U) {
            if ((uint32_t)(len - i) < 3U) {
                return JVM_ERR_BAD_CLASS;
            }
            if ((bytes[i + 1U] & 0xC0U) != 0x80U ||
                (bytes[i + 2U] & 0xC0U) != 0x80U) {
                return JVM_ERR_BAD_CLASS;
            }
            i += 3U;
        } else {
            return JVM_ERR_BAD_CLASS;
        }
    }
    return JVM_OK;
}

static int cp_has_tag(const jvm_class_t *cls, uint16_t idx, uint8_t tag) {
    if (idx == 0U || idx >= cls->cp_count) {
        return 0;
    }
    return cls->cp[idx].tag == tag;
}

static int is_long_or_double_desc(const uint8_t *desc, uint16_t len) {
    return len == 1U && (desc[0] == 'J' || desc[0] == 'D');
}

int jvm_validate_field_desc(const uint8_t *desc, uint16_t len) {
    if (desc == NULL || len == 0U) {
        return 0;
    }
    size_t i = 0;
    while (i < len && desc[i] == '[') {
        i++;
    }
    if (i >= len || i > 255U) {
        return 0;
    }
    switch (desc[i]) {
    case 'B':
    case 'C':
    case 'D':
    case 'F':
    case 'I':
    case 'J':
    case 'S':
    case 'Z':
        return (i + 1U) == len;
    case 'L': {
        size_t start = i + 1U;
        size_t semi = start;
        while (semi < len && desc[semi] != ';') {
            semi++;
        }
        return (semi > start) && (semi + 1U == len);
    }
    default:
        return 0;
    }
}

int jvm_parse_method_desc(
    const uint8_t *desc,
    size_t desc_len,
    uint32_t *out_arg_slots,
    uint32_t *out_arg_count,
    int *out_ret_kind)
{
    if (desc == NULL || desc_len < 3U || desc[0] != '(') {
        return JVM_ERR_BAD_DESC;
    }
    size_t i = 1U;
    uint32_t slots = 0U;
    uint32_t count = 0U;
    while (i < desc_len && desc[i] != ')') {
        size_t dims = 0U;
        while (i < desc_len && desc[i] == '[') {
            dims++;
            i++;
        }
        if (i >= desc_len) {
            return JVM_ERR_BAD_DESC;
        }
        if (dims > 0U) {
            if (desc[i] == 'L') {
                size_t start = ++i;
                while (i < desc_len && desc[i] != ';') {
                    i++;
                }
                if (i == start || i >= desc_len) {
                    return JVM_ERR_BAD_DESC;
                }
                i++;
            } else if (desc[i] == 'B' || desc[i] == 'C' || desc[i] == 'D' ||
                       desc[i] == 'F' || desc[i] == 'I' || desc[i] == 'J' ||
                       desc[i] == 'S' || desc[i] == 'Z') {
                i++;
            } else {
                return JVM_ERR_BAD_DESC;
            }
            if (slots > JVM_MAX_LOCALS - 1U) {
                return JVM_ERR_OVERFLOW;
            }
            slots += 1U;
            count += 1U;
        } else {
            switch (desc[i]) {
            case 'B':
            case 'C':
            case 'F':
            case 'I':
            case 'S':
            case 'Z':
                i++;
                if (slots > JVM_MAX_LOCALS - 1U) {
                    return JVM_ERR_OVERFLOW;
                }
                slots += 1U;
                count += 1U;
                break;
            case 'J':
            case 'D':
                i++;
                if (slots > JVM_MAX_LOCALS - 2U) {
                    return JVM_ERR_OVERFLOW;
                }
                slots += 2U;
                count += 1U;
                break;
            case 'L': {
                size_t start = ++i;
                while (i < desc_len && desc[i] != ';') {
                    i++;
                }
                if (i == start || i >= desc_len) {
                    return JVM_ERR_BAD_DESC;
                }
                i++;
                if (slots > JVM_MAX_LOCALS - 1U) {
                    return JVM_ERR_OVERFLOW;
                }
                slots += 1U;
                count += 1U;
                break;
            }
            default:
                return JVM_ERR_BAD_DESC;
            }
        }
    }
    if (i >= desc_len || desc[i] != ')') {
        return JVM_ERR_BAD_DESC;
    }
    i++;
    if (i >= desc_len) {
        return JVM_ERR_BAD_DESC;
    }
    int ret_kind = JVM_RET_VOID;
    if (desc[i] == 'V') {
        if (i + 1U != desc_len) {
            return JVM_ERR_BAD_DESC;
        }
        ret_kind = JVM_RET_VOID;
    } else {
        if (!jvm_validate_field_desc(desc + i, (uint16_t)(desc_len - i))) {
            return JVM_ERR_BAD_DESC;
        }
        if (desc[i] == 'J') {
            ret_kind = JVM_RET_LONG;
        } else if (desc[i] == 'L' || desc[i] == '[') {
            ret_kind = JVM_RET_REF;
        } else {
            ret_kind = JVM_RET_INT;
        }
    }
    if (out_arg_slots != NULL) {
        *out_arg_slots = slots;
    }
    if (out_arg_count != NULL) {
        *out_arg_count = count;
    }
    if (out_ret_kind != NULL) {
        *out_ret_kind = ret_kind;
    }
    return JVM_OK;
}

static int parse_code_attribute(
    jvm_arena_t *arena,
    const jvm_class_t *cls,
    const uint8_t *attr_bytes,
    uint32_t attr_len,
    jvm_method_t *m)
{
    class_cursor_t c = { attr_bytes, attr_len, 0U };
    uint16_t max_stack = 0, max_locals = 0;
    uint32_t code_len = 0;
    const uint8_t *code_ptr = NULL;
    uint16_t exc_count = 0;
    uint16_t sub_attrs = 0;
    int rc;

    if ((rc = rd_u2(&c, &max_stack)) != JVM_OK ||
        (rc = rd_u2(&c, &max_locals)) != JVM_OK ||
        (rc = rd_u4(&c, &code_len)) != JVM_OK) {
        return rc;
    }
    if (max_stack > JVM_MAX_STACK_DEPTH || max_locals > JVM_MAX_LOCALS) {
        return JVM_ERR_LIMIT;
    }
    if (code_len == 0U || code_len > 65535U) {
        return JVM_ERR_BAD_CLASS;
    }
    if ((rc = rd_slice(&c, code_len, &code_ptr)) != JVM_OK) {
        return rc;
    }
    if ((rc = rd_u2(&c, &exc_count)) != JVM_OK) {
        return rc;
    }
    if (exc_count > JVM_MAX_EXC_TABLE) {
        return JVM_ERR_LIMIT;
    }
    jvm_exc_entry_t *exc_table = NULL;
    if (exc_count > 0U) {
        size_t bytes = (size_t)exc_count * sizeof(jvm_exc_entry_t);
        exc_table = (jvm_exc_entry_t *)jvm_arena_alloc(
            arena, bytes, _Alignof(jvm_exc_entry_t));
        if (exc_table == NULL) {
            return JVM_ERR_OOM;
        }
        for (uint16_t i = 0; i < exc_count; i++) {
            uint16_t start_pc = 0, end_pc = 0, handler_pc = 0, catch_type = 0;
            if ((rc = rd_u2(&c, &start_pc)) != JVM_OK ||
                (rc = rd_u2(&c, &end_pc)) != JVM_OK ||
                (rc = rd_u2(&c, &handler_pc)) != JVM_OK ||
                (rc = rd_u2(&c, &catch_type)) != JVM_OK) {
                return rc;
            }
            if (start_pc >= end_pc || end_pc > code_len || handler_pc >= code_len) {
                return JVM_ERR_BAD_CLASS;
            }
            if (catch_type != 0U && !cp_has_tag(cls, catch_type, JVM_CP_CLASS)) {
                return JVM_ERR_BAD_CP_INDEX;
            }
            exc_table[i].start_pc = start_pc;
            exc_table[i].end_pc = end_pc;
            exc_table[i].handler_pc = handler_pc;
            exc_table[i].catch_type = catch_type;
        }
    }
    if ((rc = rd_u2(&c, &sub_attrs)) != JVM_OK) {
        return rc;
    }
    for (uint16_t i = 0; i < sub_attrs; i++) {
        uint16_t name_idx = 0;
        uint32_t sub_len = 0;
        const uint8_t *skip = NULL;
        if ((rc = rd_u2(&c, &name_idx)) != JVM_OK ||
            (rc = rd_u4(&c, &sub_len)) != JVM_OK) {
            return rc;
        }
        if (!cp_has_tag(cls, name_idx, JVM_CP_UTF8)) {
            return JVM_ERR_BAD_CP_INDEX;
        }
        if ((rc = rd_slice(&c, sub_len, &skip)) != JVM_OK) {
            return rc;
        }
    }
    if (c.pos != c.len) {
        return JVM_ERR_BAD_CLASS;
    }
    m->has_code = 1U;
    m->max_stack = max_stack;
    m->max_locals = max_locals;
    m->code = code_ptr;
    m->code_len = code_len;
    m->exc_count = exc_count;
    m->exc_table = exc_table;
    return JVM_OK;
}

jvm_status_t jvm_class_parse(
    jvm_arena_t *arena,
    const uint8_t *data,
    size_t len,
    jvm_class_t *out)
{
    if (arena == NULL || data == NULL || out == NULL) {
        return JVM_ERR_INVALID_ARG;
    }
    jvm_memset(out, 0, sizeof(*out));
    if (len > JVM_MAX_CLASS_SIZE) {
        return JVM_ERR_LIMIT;
    }
    if (len < 10U) {
        return JVM_ERR_TRUNCATED;
    }

    class_cursor_t c = { data, len, 0U };
    uint32_t magic = 0;
    int rc;

    if ((rc = rd_u4(&c, &magic)) != JVM_OK) {
        return (jvm_status_t)rc;
    }
    if (magic != 0xCAFEBABEU) {
        return JVM_ERR_MAGIC;
    }
    if ((rc = rd_u2(&c, &out->minor_version)) != JVM_OK ||
        (rc = rd_u2(&c, &out->major_version)) != JVM_OK ||
        (rc = rd_u2(&c, &out->cp_count)) != JVM_OK) {
        return (jvm_status_t)rc;
    }
    if (out->major_version < 45U || out->major_version > 69U) {
        return JVM_ERR_VERSION;
    }
    if (out->cp_count == 0U || out->cp_count > JVM_MAX_CP_COUNT) {
        return (out->cp_count == 0U) ? JVM_ERR_BAD_CLASS : JVM_ERR_LIMIT;
    }

    out->cp = (jvm_cp_entry_t *)jvm_arena_alloc(
        arena,
        (size_t)out->cp_count * sizeof(jvm_cp_entry_t),
        _Alignof(jvm_cp_entry_t));
    if (out->cp == NULL) {
        return JVM_ERR_OOM;
    }

    /* Constant pool pass 1: parse entries. */
    for (uint16_t i = 1U; i < out->cp_count; i++) {
        uint8_t tag = 0;
        if ((rc = rd_u1(&c, &tag)) != JVM_OK) {
            return (jvm_status_t)rc;
        }
        jvm_cp_entry_t *e = &out->cp[i];
        e->tag = tag;
        switch (tag) {
        case JVM_CP_UTF8: {
            uint16_t ulen = 0;
            const uint8_t *ubytes = NULL;
            if ((rc = rd_u2(&c, &ulen)) != JVM_OK ||
                (rc = rd_slice(&c, ulen, &ubytes)) != JVM_OK) {
                return (jvm_status_t)rc;
            }
            if ((rc = validate_mutf8(ubytes, ulen)) != JVM_OK) {
                return (jvm_status_t)rc;
            }
            e->u.utf8.bytes = ubytes;
            e->u.utf8.len = ulen;
            break;
        }
        case JVM_CP_INTEGER:
        case JVM_CP_FLOAT: {
            uint32_t v = 0;
            if ((rc = rd_u4(&c, &v)) != JVM_OK) {
                return (jvm_status_t)rc;
            }
            e->u.i32 = (int32_t)v;
            break;
        }
        case JVM_CP_LONG:
        case JVM_CP_DOUBLE: {
            uint32_t hi = 0, lo = 0;
            if ((rc = rd_u4(&c, &hi)) != JVM_OK ||
                (rc = rd_u4(&c, &lo)) != JVM_OK) {
                return (jvm_status_t)rc;
            }
            if ((uint32_t)i + 1U >= (uint32_t)out->cp_count) {
                return JVM_ERR_BAD_CP_INDEX;
            }
            e->u.i64 = (int64_t)(((uint64_t)hi << 32) | (uint64_t)lo);
            i++;
            out->cp[i].tag = JVM_CP_EMPTY;
            break;
        }
        case JVM_CP_CLASS:
        case JVM_CP_STRING: {
            uint16_t idx = 0;
            if ((rc = rd_u2(&c, &idx)) != JVM_OK) {
                return (jvm_status_t)rc;
            }
            e->u.index1 = idx;
            break;
        }
        case JVM_CP_FIELDREF:
        case JVM_CP_METHODREF:
        case JVM_CP_INTERFACE_METHODREF:
        case JVM_CP_NAME_AND_TYPE: {
            uint16_t a = 0, b = 0;
            if ((rc = rd_u2(&c, &a)) != JVM_OK ||
                (rc = rd_u2(&c, &b)) != JVM_OK) {
                return (jvm_status_t)rc;
            }
            e->u.pair.first = a;
            e->u.pair.second = b;
            break;
        }
        default:
            return JVM_ERR_BAD_CP_TAG;
        }
    }

    /* Constant pool pass 2: validate all symbolic indices. */
    for (uint16_t i = 1U; i < out->cp_count; i++) {
        const jvm_cp_entry_t *e = &out->cp[i];
        switch (e->tag) {
        case JVM_CP_CLASS:
        case JVM_CP_STRING:
            if (!cp_has_tag(out, e->u.index1, JVM_CP_UTF8)) {
                return JVM_ERR_BAD_CP_INDEX;
            }
            break;
        case JVM_CP_NAME_AND_TYPE:
            if (!cp_has_tag(out, e->u.pair.first, JVM_CP_UTF8) ||
                !cp_has_tag(out, e->u.pair.second, JVM_CP_UTF8)) {
                return JVM_ERR_BAD_CP_INDEX;
            }
            break;
        case JVM_CP_FIELDREF:
        case JVM_CP_METHODREF:
        case JVM_CP_INTERFACE_METHODREF:
            if (!cp_has_tag(out, e->u.pair.first, JVM_CP_CLASS) ||
                !cp_has_tag(out, e->u.pair.second, JVM_CP_NAME_AND_TYPE)) {
                return JVM_ERR_BAD_CP_INDEX;
            }
            if (e->tag == JVM_CP_INTERFACE_METHODREF) {
                const uint8_t *cname = NULL, *mname = NULL, *mdesc = NULL;
                uint16_t clen = 0, mlen = 0, dlen = 0;
                const jvm_cp_entry_t *nat = &out->cp[e->u.pair.second];
                if (!jvm_cp_class_name(out, e->u.pair.first, &cname, &clen) ||
                    clen == 0U || cname[0] == '[') {
                    return JVM_ERR_BAD_CLASS;
                }
                if (!jvm_cp_utf8(out, nat->u.pair.first, &mname, &mlen) ||
                    !jvm_cp_utf8(out, nat->u.pair.second, &mdesc, &dlen) ||
                    mlen == 0U) {
                    return JVM_ERR_BAD_CLASS;
                }
                if (jvm_slice_eq_cstr(mname, mlen, "<init>") ||
                    jvm_slice_eq_cstr(mname, mlen, "<clinit>")) {
                    return JVM_ERR_BAD_CLASS;
                }
                if ((rc = jvm_parse_method_desc(mdesc, dlen, NULL, NULL, NULL)) != JVM_OK) {
                    return (jvm_status_t)rc;
                }
            }
            break;
        default:
            break;
        }
    }

    if ((rc = rd_u2(&c, &out->access_flags)) != JVM_OK ||
        (rc = rd_u2(&c, &out->this_class)) != JVM_OK ||
        (rc = rd_u2(&c, &out->super_class)) != JVM_OK ||
        (rc = rd_u2(&c, &out->interfaces_count)) != JVM_OK) {
        return (jvm_status_t)rc;
    }
    if (!cp_has_tag(out, out->this_class, JVM_CP_CLASS)) {
        return JVM_ERR_BAD_CP_INDEX;
    }
    const uint8_t *this_name = NULL;
    uint16_t this_name_len = 0;
    if (!jvm_cp_class_name(out, out->this_class, &this_name, &this_name_len) ||
        this_name_len == 0U) {
        return JVM_ERR_BAD_CLASS;
    }
    if ((out->access_flags & JVM_ACC_INTERFACE) != 0U) {
        if ((out->access_flags & JVM_ACC_ABSTRACT) == 0U ||
            (out->access_flags & JVM_ACC_FINAL) != 0U) {
            return JVM_ERR_BAD_CLASS;
        }
    }
    if (out->super_class != 0U) {
        if (!cp_has_tag(out, out->super_class, JVM_CP_CLASS)) {
            return JVM_ERR_BAD_CP_INDEX;
        }
        const uint8_t *super_name = NULL;
        uint16_t super_name_len = 0;
        if (!jvm_cp_class_name(out, out->super_class, &super_name, &super_name_len) ||
            super_name_len == 0U || super_name[0] == '[') {
            return JVM_ERR_BAD_CLASS;
        }
    }
    if (out->interfaces_count > JVM_MAX_INTERFACES) {
        return JVM_ERR_LIMIT;
    }
    if (out->interfaces_count > 0U) {
        out->interfaces = (uint16_t *)jvm_arena_alloc(
            arena,
            (size_t)out->interfaces_count * sizeof(uint16_t),
            _Alignof(uint16_t));
        if (out->interfaces == NULL) {
            return JVM_ERR_OOM;
        }
        for (uint16_t i = 0; i < out->interfaces_count; i++) {
            uint16_t iface = 0;
            if ((rc = rd_u2(&c, &iface)) != JVM_OK) {
                return (jvm_status_t)rc;
            }
            if (!cp_has_tag(out, iface, JVM_CP_CLASS)) {
                return JVM_ERR_BAD_CP_INDEX;
            }
            if (iface == out->this_class) {
                return JVM_ERR_BAD_CLASS;
            }
            const uint8_t *iname = NULL;
            uint16_t ilen = 0;
            if (!jvm_cp_class_name(out, iface, &iname, &ilen) ||
                ilen == 0U || iname[0] == '[') {
                return JVM_ERR_BAD_CLASS;
            }
            if (jvm_slice_eq(iname, ilen, this_name, this_name_len)) {
                return JVM_ERR_BAD_CLASS;
            }
            for (uint16_t j = 0; j < i; j++) {
                const uint8_t *pname = NULL;
                uint16_t plen = 0;
                if (out->interfaces[j] == iface ||
                    (jvm_cp_class_name(out, out->interfaces[j], &pname, &plen) &&
                     jvm_slice_eq(pname, plen, iname, ilen))) {
                    return JVM_ERR_BAD_CLASS;
                }
            }
            out->interfaces[i] = iface;
        }
    }

    /* Fields. */
    if ((rc = rd_u2(&c, &out->fields_count)) != JVM_OK) {
        return (jvm_status_t)rc;
    }
    if (out->fields_count > JVM_MAX_FIELDS) {
        return JVM_ERR_LIMIT;
    }
    if (out->fields_count > 0U) {
        out->fields = (jvm_field_t *)jvm_arena_alloc(
            arena,
            (size_t)out->fields_count * sizeof(jvm_field_t),
            _Alignof(jvm_field_t));
        if (out->fields == NULL) {
            return JVM_ERR_OOM;
        }
        for (uint16_t i = 0; i < out->fields_count; i++) {
            jvm_field_t *f = &out->fields[i];
            uint16_t attr_count = 0;
            const uint8_t *desc = NULL;
            uint16_t desc_len = 0;
            if ((rc = rd_u2(&c, &f->access_flags)) != JVM_OK ||
                (rc = rd_u2(&c, &f->name_index)) != JVM_OK ||
                (rc = rd_u2(&c, &f->desc_index)) != JVM_OK ||
                (rc = rd_u2(&c, &attr_count)) != JVM_OK) {
                return (jvm_status_t)rc;
            }
            if (!cp_has_tag(out, f->name_index, JVM_CP_UTF8) ||
                !cp_has_tag(out, f->desc_index, JVM_CP_UTF8)) {
                return JVM_ERR_BAD_CP_INDEX;
            }
            desc = out->cp[f->desc_index].u.utf8.bytes;
            desc_len = out->cp[f->desc_index].u.utf8.len;
            if (!jvm_validate_field_desc(desc, desc_len)) {
                return JVM_ERR_BAD_DESC;
            }
            f->is_static = (uint8_t)((f->access_flags & JVM_ACC_STATIC) != 0U);
            f->is_long = (uint8_t)is_long_or_double_desc(desc, desc_len);
            if (f->is_static) {
                if (out->static_field_count >= JVM_MAX_STATIC_FIELDS) {
                    return JVM_ERR_LIMIT;
                }
                f->slot = out->static_field_count++;
            } else {
                f->slot = out->instance_field_count++;
            }
            for (uint16_t a = 0; a < attr_count; a++) {
                uint16_t aname = 0;
                uint32_t alen = 0;
                const uint8_t *skip = NULL;
                if ((rc = rd_u2(&c, &aname)) != JVM_OK ||
                    (rc = rd_u4(&c, &alen)) != JVM_OK) {
                    return (jvm_status_t)rc;
                }
                if (!cp_has_tag(out, aname, JVM_CP_UTF8)) {
                    return JVM_ERR_BAD_CP_INDEX;
                }
                if ((rc = rd_slice(&c, alen, &skip)) != JVM_OK) {
                    return (jvm_status_t)rc;
                }
            }
        }
    }

    /* Methods. */
    if ((rc = rd_u2(&c, &out->methods_count)) != JVM_OK) {
        return (jvm_status_t)rc;
    }
    if (out->methods_count > JVM_MAX_METHODS) {
        return JVM_ERR_LIMIT;
    }
    if (out->methods_count > 0U) {
        out->methods = (jvm_method_t *)jvm_arena_alloc(
            arena,
            (size_t)out->methods_count * sizeof(jvm_method_t),
            _Alignof(jvm_method_t));
        if (out->methods == NULL) {
            return JVM_ERR_OOM;
        }
        for (uint16_t i = 0; i < out->methods_count; i++) {
            jvm_method_t *m = &out->methods[i];
            uint16_t attr_count = 0;
            if ((rc = rd_u2(&c, &m->access_flags)) != JVM_OK ||
                (rc = rd_u2(&c, &m->name_index)) != JVM_OK ||
                (rc = rd_u2(&c, &m->desc_index)) != JVM_OK ||
                (rc = rd_u2(&c, &attr_count)) != JVM_OK) {
                return (jvm_status_t)rc;
            }
            if (!cp_has_tag(out, m->name_index, JVM_CP_UTF8) ||
                !cp_has_tag(out, m->desc_index, JVM_CP_UTF8)) {
                return JVM_ERR_BAD_CP_INDEX;
            }
            if ((rc = jvm_parse_method_desc(
                     out->cp[m->desc_index].u.utf8.bytes,
                     out->cp[m->desc_index].u.utf8.len,
                     NULL,
                     NULL,
                     NULL)) != JVM_OK) {
                return (jvm_status_t)rc;
            }
            for (uint16_t a = 0; a < attr_count; a++) {
                uint16_t aname = 0;
                uint32_t alen = 0;
                const uint8_t *abytes = NULL;
                if ((rc = rd_u2(&c, &aname)) != JVM_OK ||
                    (rc = rd_u4(&c, &alen)) != JVM_OK) {
                    return (jvm_status_t)rc;
                }
                if (!cp_has_tag(out, aname, JVM_CP_UTF8)) {
                    return JVM_ERR_BAD_CP_INDEX;
                }
                if ((rc = rd_slice(&c, alen, &abytes)) != JVM_OK) {
                    return (jvm_status_t)rc;
                }
                if (jvm_slice_eq_cstr(
                        out->cp[aname].u.utf8.bytes,
                        out->cp[aname].u.utf8.len,
                        "Code")) {
                    if (m->has_code) {
                        return JVM_ERR_BAD_CLASS;
                    }
                    if ((rc = parse_code_attribute(arena, out, abytes, alen, m)) != JVM_OK) {
                        return (jvm_status_t)rc;
                    }
                }
            }
        }
    }

    /* Class attributes. */
    uint16_t cattrs = 0;
    if ((rc = rd_u2(&c, &cattrs)) != JVM_OK) {
        return (jvm_status_t)rc;
    }
    for (uint16_t a = 0; a < cattrs; a++) {
        uint16_t aname = 0;
        uint32_t alen = 0;
        const uint8_t *skip = NULL;
        if ((rc = rd_u2(&c, &aname)) != JVM_OK ||
            (rc = rd_u4(&c, &alen)) != JVM_OK) {
            return (jvm_status_t)rc;
        }
        if (!cp_has_tag(out, aname, JVM_CP_UTF8)) {
            return JVM_ERR_BAD_CP_INDEX;
        }
        if ((rc = rd_slice(&c, alen, &skip)) != JVM_OK) {
            return (jvm_status_t)rc;
        }
    }

    if (c.pos != c.len) {
        return JVM_ERR_BAD_CLASS;
    }
    out->raw = data;
    out->raw_len = len;
    return JVM_OK;
}

int jvm_cp_utf8(
    const jvm_class_t *cls,
    uint16_t index,
    const uint8_t **out_bytes,
    uint16_t *out_len)
{
    if (cls == NULL || !cp_has_tag(cls, index, JVM_CP_UTF8)) {
        return 0;
    }
    if (out_bytes != NULL) {
        *out_bytes = cls->cp[index].u.utf8.bytes;
    }
    if (out_len != NULL) {
        *out_len = cls->cp[index].u.utf8.len;
    }
    return 1;
}

int jvm_cp_class_name(
    const jvm_class_t *cls,
    uint16_t class_index,
    const uint8_t **out_bytes,
    uint16_t *out_len)
{
    if (cls == NULL || !cp_has_tag(cls, class_index, JVM_CP_CLASS)) {
        return 0;
    }
    return jvm_cp_utf8(cls, cls->cp[class_index].u.index1, out_bytes, out_len);
}

const jvm_method_t *jvm_find_method(
    const jvm_class_t *cls,
    const uint8_t *name,
    size_t name_len,
    const uint8_t *desc,
    size_t desc_len)
{
    if (cls == NULL) {
        return NULL;
    }
    for (uint16_t i = 0; i < cls->methods_count; i++) {
        const jvm_method_t *m = &cls->methods[i];
        const uint8_t *mn = cls->cp[m->name_index].u.utf8.bytes;
        uint16_t mn_len = cls->cp[m->name_index].u.utf8.len;
        const uint8_t *md = cls->cp[m->desc_index].u.utf8.bytes;
        uint16_t md_len = cls->cp[m->desc_index].u.utf8.len;
        if (jvm_slice_eq(mn, mn_len, name, name_len) &&
            jvm_slice_eq(md, md_len, desc, desc_len)) {
            return m;
        }
    }
    return NULL;
}

const jvm_field_t *jvm_find_field(
    const jvm_class_t *cls,
    const uint8_t *name,
    size_t name_len,
    const uint8_t *desc,
    size_t desc_len)
{
    if (cls == NULL) {
        return NULL;
    }
    for (uint16_t i = 0; i < cls->fields_count; i++) {
        const jvm_field_t *f = &cls->fields[i];
        const uint8_t *fn = cls->cp[f->name_index].u.utf8.bytes;
        uint16_t fn_len = cls->cp[f->name_index].u.utf8.len;
        const uint8_t *fd = cls->cp[f->desc_index].u.utf8.bytes;
        uint16_t fd_len = cls->cp[f->desc_index].u.utf8.len;
        if (jvm_slice_eq(fn, fn_len, name, name_len) &&
            jvm_slice_eq(fd, fd_len, desc, desc_len)) {
            return f;
        }
    }
    return NULL;
}
