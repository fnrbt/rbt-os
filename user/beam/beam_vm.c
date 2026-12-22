/* Freestanding capability-scoped cooperative BEAM actor VM for rbt-os.
 *
 * Key invariants:
 * - Zero libc dependency, zero POSIX/Linux syscalls, zero ambient authority.
 * - Isolated per-process arenas allocated via alloc_pages/free_pages callbacks.
 *   Every boxed term stores a word offset inside its owning buffer, never a raw
 *   pointer — cross-process heap pointers cannot exist by construction.
 * - Cooperative reduction-counted scheduler with selective receive, links,
 *   monitors, trap_exit, and iterative exit-signal propagation.
 * - Capability-only `rbt_cap` BIFs; all ambient BIFs (os:cmd, file:open, etc.)
 *   and unknown external calls fail closed with exit reason `cap_denied`.
 */
#include "beam.h"

_Static_assert(offsetof(beam_proc_t, heap) +
                   BEAM_PROC_HEAP_WORDS * sizeof(beam_term_t) <= BEAM_PROC_ARENA_BYTES,
               "beam_proc_t header + initial heap must fit inside BEAM_PROC_ARENA_BYTES");

#define BEAM_CP_SENTINEL     0xFFFFFFFFU
#define BEAM_HOF_MOD_ID      0xFFFFFFFEU
#define BEAM_HOF_MAP_STEP     1U
#define BEAM_HOF_FILTER_STEP  2U
#define BEAM_HOF_FOLDL_STEP   3U
#define BEAM_HOF_FOLDR_STEP   4U
#define BEAM_HOF_ANY_STEP     5U
#define BEAM_HOF_ALL_STEP     6U
#define BEAM_HOF_FOREACH_STEP     7U
#define BEAM_HOF_MAPS_FOLD_STEP      8U
#define BEAM_HOF_MAPS_MAP_STEP       9U
#define BEAM_HOF_MAPS_FILTER_STEP    10U
#define BEAM_HOF_FLATMAP_STEP        11U
#define BEAM_HOF_PARTITION_STEP      12U
#define BEAM_HOF_MAPS_FOREACH_STEP   13U
#define BEAM_HOF_MAPS_FILTERMAP_STEP 14U
#define BEAM_HOF_TAKEWHILE_STEP      15U
#define BEAM_HOF_DROPWHILE_STEP           16U
#define BEAM_HOF_MAPS_MERGE_WITH_STEP     17U
#define BEAM_HOF_MAPS_INTERSECT_WITH_STEP 18U
#define BEAM_HOF_FRAME_WORDS               5U

static inline uint32_t proc_heap_cap_for_pages(uint32_t pages) {
    if (pages <= BEAM_PROC_ARENA_PAGES) {
        return BEAM_PROC_HEAP_WORDS;
    }
    uint32_t extra_pages = pages - BEAM_PROC_ARENA_PAGES;
    uint32_t logical = BEAM_PROC_HEAP_WORDS + extra_pages * BEAM_EXTRA_WORDS_PER_PAGE;
    size_t bytes = (size_t)pages * BEAM_PAGE_SIZE;
    size_t hdr = offsetof(beam_proc_t, heap);
    uint32_t physical = (bytes > hdr) ? (uint32_t)((bytes - hdr) / sizeof(beam_term_t)) : 0U;
    uint32_t cap = (logical < physical) ? logical : physical;
    if (cap > BEAM_MAX_PROC_HEAP_WORDS) {
        cap = BEAM_MAX_PROC_HEAP_WORDS;
    }
    return cap;
}

/* ========================================================================= */
/* Buffer-based term helpers (strictly offset-addressed, bounds-checked)     */
/* ========================================================================= */

static int term_eq(const beam_term_t *heap_a, uint32_t len_a, beam_term_t a,
                   const beam_term_t *heap_b, uint32_t len_b, beam_term_t b,
                   uint32_t depth) {
    if (depth > BEAM_COPY_MAX_DEPTH) {
        return 0;
    }
    uint64_t ta = beam_term_tag(a);
    uint64_t tb = beam_term_tag(b);
    if (ta != tb) {
        return 0;
    }
    if (ta <= BEAM_TT_REF) {
        return a == b;
    }
    uint32_t oa = beam_boxed_off(a);
    uint32_t ob = beam_boxed_off(b);
    if (heap_a == NULL || heap_b == NULL || oa >= len_a || ob >= len_b) {
        return 0;
    }
    if (ta == BEAM_TT_TUPLE) {
        uint64_t ha = heap_a[oa];
        uint64_t hb = heap_b[ob];
        if (ha != hb) {
            return 0;
        }
        if (beam_is_fun_hdr(ha)) {
            uint32_t nfree = (uint32_t)(ha & 0xFFFFFFFFULL);
            if (nfree > BEAM_FUN_MAX_FREE ||
                3U + nfree > len_a - oa || 3U + nfree > len_b - ob) {
                return 0;
            }
            if (heap_a[oa + 1U] != heap_b[ob + 1U] ||
                heap_a[oa + 2U] != heap_b[ob + 2U]) {
                return 0;
            }
            for (uint32_t i = 0; i < nfree; i++) {
                if (!term_eq(heap_a, len_a, heap_a[oa + 3U + i],
                             heap_b, len_b, heap_b[ob + 3U + i], depth + 1U)) {
                    return 0;
                }
            }
            return 1;
        }
        if (beam_is_ms_hdr(ha)) {
            if (4U > len_a - oa || 4U > len_b - ob) {
                return 0;
            }
            return heap_a[oa + 2U] == heap_b[ob + 2U] &&
                   heap_a[oa + 3U] == heap_b[ob + 3U] &&
                   term_eq(heap_a, len_a, heap_a[oa + 1U],
                           heap_b, len_b, heap_b[ob + 1U], depth + 1U);
        }
        if (beam_is_map_hdr(ha)) {
            uint32_t cnt = (uint32_t)(ha & 0xFFFFFFFFULL);
            if (cnt > BEAM_MAP_MAX_PAIRS ||
                1U + 2U * cnt > len_a - oa || 1U + 2U * cnt > len_b - ob) {
                return 0;
            }
            for (uint32_t i = 0; i < cnt; i++) {
                beam_term_t ka = heap_a[oa + 1U + 2U * i];
                beam_term_t va = heap_a[oa + 2U + 2U * i];
                int found = 0;
                for (uint32_t j = 0; j < cnt; j++) {
                    if (term_eq(heap_a, len_a, ka,
                                heap_b, len_b, heap_b[ob + 1U + 2U * j],
                                depth + 1U)) {
                        if (!term_eq(heap_a, len_a, va,
                                     heap_b, len_b, heap_b[ob + 2U + 2U * j],
                                     depth + 1U)) {
                            return 0;
                        }
                        found = 1;
                        break;
                    }
                }
                if (!found) {
                    return 0;
                }
            }
            return 1;
        }
        uint64_t ar = ha;
        if (ar > len_a - oa - 1U || ar > len_b - ob - 1U) {
            return 0;
        }
        for (uint64_t i = 0; i < ar; i++) {
            if (!term_eq(heap_a, len_a, heap_a[oa + 1U + i],
                         heap_b, len_b, heap_b[ob + 1U + i], depth + 1U)) {
                return 0;
            }
        }
        return 1;
    }
    if (ta == BEAM_TT_LIST) {
        if (len_a - oa < 2U || len_b - ob < 2U) {
            return 0;
        }
        return term_eq(heap_a, len_a, heap_a[oa], heap_b, len_b, heap_b[ob], depth + 1U) &&
               term_eq(heap_a, len_a, heap_a[oa + 1U], heap_b, len_b, heap_b[ob + 1U], depth + 1U);
    }
    if (ta == BEAM_TT_BIN) {
        uint64_t blen = heap_a[oa];
        if (blen != heap_b[ob]) {
            return 0;
        }
        uint64_t words = (blen + 7ULL) / 8ULL;
        if (words > len_a - oa - 1U || words > len_b - ob - 1U) {
            return 0;
        }
        const uint8_t *ba = (const uint8_t *)(heap_a + oa + 1U);
        const uint8_t *bb = (const uint8_t *)(heap_b + ob + 1U);
        for (uint64_t i = 0; i < blen; i++) {
            if (ba[i] != bb[i]) {
                return 0;
            }
        }
        return 1;
    }
    return 0;
}

static int term_copy(const beam_term_t *src, uint32_t src_len, beam_term_t t,
                     beam_term_t *dst, uint32_t dst_cap, uint32_t *dst_top,
                     beam_term_t *out, uint32_t depth) {
    if (depth > BEAM_COPY_MAX_DEPTH) {
        return BEAM_ERR_OVERFLOW;
    }
    uint64_t tag = beam_term_tag(t);
    if (tag <= BEAM_TT_REF) {
        *out = t;
        return BEAM_OK;
    }
    if (src == NULL || dst == NULL || dst_top == NULL) {
        return BEAM_ERR_BAD_ARG;
    }
    uint32_t off = beam_boxed_off(t);
    if (off >= src_len) {
        return BEAM_ERR_OVERFLOW;
    }

    if (tag == BEAM_TT_TUPLE) {
        uint64_t hdr = src[off];
        if (beam_is_fun_hdr(hdr)) {
            uint32_t nfree = (uint32_t)(hdr & 0xFFFFFFFFULL);
            if (nfree > BEAM_FUN_MAX_FREE || 3U + nfree > src_len - off) {
                return BEAM_ERR_OVERFLOW;
            }
            if (dst_cap - *dst_top < 3U + nfree) {
                return BEAM_ERR_HEAP_FULL;
            }
            uint32_t d_off = *dst_top;
            *dst_top += 3U + nfree;
            dst[d_off] = hdr;
            dst[d_off + 1U] = src[off + 1U];
            dst[d_off + 2U] = src[off + 2U];
            for (uint32_t i = 0; i < nfree; i++) {
                beam_term_t elem = BEAM_TERM_NIL;
                int rc = term_copy(src, src_len, src[off + 3U + i],
                                   dst, dst_cap, dst_top, &elem, depth + 1U);
                if (rc != BEAM_OK) {
                    return rc;
                }
                dst[d_off + 3U + i] = elem;
            }
            *out = beam_make_boxed(BEAM_TT_TUPLE, d_off);
            return BEAM_OK;
        }
        if (beam_is_ms_hdr(hdr)) {
            if (4U > src_len - off) {
                return BEAM_ERR_OVERFLOW;
            }
            if (dst_cap - *dst_top < 4U) {
                return BEAM_ERR_HEAP_FULL;
            }
            uint32_t d_off = *dst_top;
            *dst_top += 4U;
            dst[d_off] = hdr;
            dst[d_off + 2U] = src[off + 2U];
            dst[d_off + 3U] = src[off + 3U];
            beam_term_t bin_copy = BEAM_TERM_NIL;
            int rc = term_copy(src, src_len, src[off + 1U],
                               dst, dst_cap, dst_top, &bin_copy, depth + 1U);
            if (rc != BEAM_OK) {
                return rc;
            }
            dst[d_off + 1U] = bin_copy;
            *out = beam_make_boxed(BEAM_TT_TUPLE, d_off);
            return BEAM_OK;
        }
        if (beam_is_map_hdr(hdr)) {
            uint32_t cnt = (uint32_t)(hdr & 0xFFFFFFFFULL);
            if (cnt > BEAM_MAP_MAX_PAIRS || 1U + 2U * cnt > src_len - off) {
                return BEAM_ERR_OVERFLOW;
            }
            uint32_t need = 1U + 2U * cnt;
            if (dst_cap - *dst_top < need) {
                return BEAM_ERR_HEAP_FULL;
            }
            uint32_t d_off = *dst_top;
            *dst_top += need;
            dst[d_off] = hdr;
            for (uint32_t i = 0; i < 2U * cnt; i++) {
                beam_term_t elem = BEAM_TERM_NIL;
                int rc = term_copy(src, src_len, src[off + 1U + i],
                                   dst, dst_cap, dst_top, &elem, depth + 1U);
                if (rc != BEAM_OK) {
                    return rc;
                }
                dst[d_off + 1U + i] = elem;
            }
            *out = beam_make_boxed(BEAM_TT_TUPLE, d_off);
            return BEAM_OK;
        }
        uint64_t ar = hdr;
        if (ar > src_len - off - 1U) {
            return BEAM_ERR_OVERFLOW;
        }
        if (dst_cap - *dst_top < ar + 1U) {
            return BEAM_ERR_HEAP_FULL;
        }
        uint32_t d_off = *dst_top;
        *dst_top += (uint32_t)(ar + 1U);
        dst[d_off] = ar;
        for (uint64_t i = 0; i < ar; i++) {
            beam_term_t elem = BEAM_TERM_NIL;
            int rc = term_copy(src, src_len, src[off + 1U + i],
                               dst, dst_cap, dst_top, &elem, depth + 1U);
            if (rc != BEAM_OK) {
                return rc;
            }
            dst[d_off + 1U + i] = elem;
        }
        *out = beam_make_boxed(BEAM_TT_TUPLE, d_off);
        return BEAM_OK;
    }

    if (tag == BEAM_TT_LIST) {
        if (src_len - off < 2U) {
            return BEAM_ERR_OVERFLOW;
        }
        if (dst_cap - *dst_top < 2U) {
            return BEAM_ERR_HEAP_FULL;
        }
        uint32_t d_off = *dst_top;
        *dst_top += 2U;
        beam_term_t hd = BEAM_TERM_NIL;
        beam_term_t tl = BEAM_TERM_NIL;
        int rc = term_copy(src, src_len, src[off], dst, dst_cap, dst_top, &hd, depth + 1U);
        if (rc != BEAM_OK) {
            return rc;
        }
        rc = term_copy(src, src_len, src[off + 1U], dst, dst_cap, dst_top, &tl, depth + 1U);
        if (rc != BEAM_OK) {
            return rc;
        }
        dst[d_off] = hd;
        dst[d_off + 1U] = tl;
        *out = beam_make_boxed(BEAM_TT_LIST, d_off);
        return BEAM_OK;
    }

    if (tag == BEAM_TT_BIN) {
        uint64_t blen = src[off];
        uint64_t words = (blen + 7ULL) / 8ULL;
        if (words > src_len - off - 1U) {
            return BEAM_ERR_OVERFLOW;
        }
        if (dst_cap - *dst_top < words + 1U) {
            return BEAM_ERR_HEAP_FULL;
        }
        uint32_t d_off = *dst_top;
        *dst_top += (uint32_t)(words + 1U);
        dst[d_off] = blen;
        for (uint64_t i = 0; i < words; i++) {
            dst[d_off + 1U + i] = src[off + 1U + i];
        }
        *out = beam_make_boxed(BEAM_TT_BIN, d_off);
        return BEAM_OK;
    }

    return BEAM_ERR_BAD_OPERAND;
}

static int buf_alloc_tuple(beam_term_t *heap, uint32_t cap, uint32_t *top,
                           uint32_t arity, const beam_term_t *elems,
                           beam_term_t *out) {
    if (cap - *top < arity + 1U) {
        return BEAM_ERR_HEAP_FULL;
    }
    uint32_t off = *top;
    heap[off] = (uint64_t)arity;
    for (uint32_t i = 0; i < arity; i++) {
        heap[off + 1U + i] = elems[i];
    }
    *top += arity + 1U;
    *out = beam_make_boxed(BEAM_TT_TUPLE, off);
    return BEAM_OK;
}

static int buf_alloc_cons(beam_term_t *heap, uint32_t cap, uint32_t *top,
                          beam_term_t hd, beam_term_t tl, beam_term_t *out) {
    if (cap - *top < 2U) {
        return BEAM_ERR_HEAP_FULL;
    }
    uint32_t off = *top;
    heap[off] = hd;
    heap[off + 1U] = tl;
    *top += 2U;
    *out = beam_make_boxed(BEAM_TT_LIST, off);
    return BEAM_OK;
}

static int buf_alloc_bin(beam_term_t *heap, uint32_t cap, uint32_t *top,
                         const uint8_t *bytes, uint32_t blen, beam_term_t *out) {
    uint32_t words = (blen + 7U) / 8U;
    if (cap - *top < words + 1U) {
        return BEAM_ERR_HEAP_FULL;
    }
    uint32_t off = *top;
    heap[off] = (uint64_t)blen;
    for (uint32_t i = 0; i < words; i++) {
        heap[off + 1U + i] = 0ULL;
    }
    if (blen > 0U && bytes != NULL) {
        beam_copy(heap + off + 1U, bytes, blen);
    }
    *top += words + 1U;
    *out = beam_make_boxed(BEAM_TT_BIN, off);
    return BEAM_OK;
}

static int buf_alloc_map(beam_term_t *heap, uint32_t cap, uint32_t *top,
                         uint32_t count, const beam_term_t *keys,
                         const beam_term_t *vals, beam_term_t *out) {
    if (count > BEAM_MAP_MAX_PAIRS) {
        return BEAM_ERR_OVERFLOW;
    }
    uint32_t need = 1U + 2U * count;
    if (cap - *top < need) {
        return BEAM_ERR_HEAP_FULL;
    }
    uint32_t off = *top;
    heap[off] = BEAM_HDR_MAP_MAGIC | (uint64_t)count;
    for (uint32_t i = 0; i < count; i++) {
        heap[off + 1U + 2U * i] = keys[i];
        heap[off + 2U + 2U * i] = vals[i];
    }
    *top += need;
    *out = beam_make_boxed(BEAM_TT_TUPLE, off);
    return BEAM_OK;
}

static int term_is_map(const beam_term_t *heap, uint32_t heap_len, beam_term_t t,
                       uint32_t *out_off, uint32_t *out_count) {
    if (beam_term_tag(t) != BEAM_TT_TUPLE || heap == NULL) {
        return 0;
    }
    uint32_t off = beam_boxed_off(t);
    if (off >= heap_len || !beam_is_map_hdr(heap[off])) {
        return 0;
    }
    uint32_t count = (uint32_t)(heap[off] & 0xFFFFFFFFULL);
    if (count > BEAM_MAP_MAX_PAIRS || 1U + 2U * count > heap_len - off) {
        return 0;
    }
    if (out_off != NULL) {
        *out_off = off;
    }
    if (out_count != NULL) {
        *out_count = count;
    }
    return 1;
}

int beam_buf_tuple_arity(const beam_term_t *buf, uint32_t buf_words,
                         beam_term_t t, uint32_t *out_arity) {
    if (beam_term_tag(t) != BEAM_TT_TUPLE || buf == NULL || out_arity == NULL) {
        return BEAM_ERR_BAD_ARG;
    }
    uint32_t off = beam_boxed_off(t);
    if (off >= buf_words) {
        return BEAM_ERR_OVERFLOW;
    }
    if (beam_is_special_hdr(buf[off])) {
        return BEAM_ERR_BAD_ARG;
    }
    *out_arity = (uint32_t)buf[off];
    return BEAM_OK;
}

int beam_buf_tuple_elem(const beam_term_t *buf, uint32_t buf_words,
                        beam_term_t t, uint32_t idx, beam_term_t *out_elem) {
    uint32_t ar = 0;
    int rc = beam_buf_tuple_arity(buf, buf_words, t, &ar);
    if (rc != BEAM_OK) {
        return rc;
    }
    if (idx >= ar || out_elem == NULL) {
        return BEAM_ERR_BAD_ARG;
    }
    uint32_t off = beam_boxed_off(t);
    if (buf_words - off - 1U <= idx) {
        return BEAM_ERR_OVERFLOW;
    }
    *out_elem = buf[off + 1U + idx];
    return BEAM_OK;
}

int beam_buf_list_hd(const beam_term_t *buf, uint32_t buf_words,
                     beam_term_t t, beam_term_t *out_hd) {
    if (beam_term_tag(t) != BEAM_TT_LIST || buf == NULL || out_hd == NULL) {
        return BEAM_ERR_BAD_ARG;
    }
    uint32_t off = beam_boxed_off(t);
    if (off >= buf_words || buf_words - off < 2U) {
        return BEAM_ERR_OVERFLOW;
    }
    *out_hd = buf[off];
    return BEAM_OK;
}

int beam_buf_list_tl(const beam_term_t *buf, uint32_t buf_words,
                     beam_term_t t, beam_term_t *out_tl) {
    if (beam_term_tag(t) != BEAM_TT_LIST || buf == NULL || out_tl == NULL) {
        return BEAM_ERR_BAD_ARG;
    }
    uint32_t off = beam_boxed_off(t);
    if (off >= buf_words || buf_words - off < 2U) {
        return BEAM_ERR_OVERFLOW;
    }
    *out_tl = buf[off + 1U];
    return BEAM_OK;
}

int beam_buf_bin_bytes(const beam_term_t *buf, uint32_t buf_words,
                       beam_term_t t, const uint8_t **out_bytes, uint32_t *out_len) {
    if (beam_term_tag(t) != BEAM_TT_BIN || buf == NULL ||
        out_bytes == NULL || out_len == NULL) {
        return BEAM_ERR_BAD_ARG;
    }
    uint32_t off = beam_boxed_off(t);
    if (off >= buf_words) {
        return BEAM_ERR_OVERFLOW;
    }
    uint32_t blen = (uint32_t)buf[off];
    uint32_t words = (blen + 7U) / 8U;
    if (words > buf_words - off - 1U) {
        return BEAM_ERR_OVERFLOW;
    }
    *out_bytes = (const uint8_t *)(buf + off + 1U);
    *out_len = blen;
    return BEAM_OK;
}

int beam_buf_map_size(const beam_term_t *buf, uint32_t buf_words,
                      beam_term_t t, uint32_t *out_size) {
    uint32_t off = 0U, cnt = 0U;
    if (out_size == NULL || !term_is_map(buf, buf_words, t, &off, &cnt)) {
        return BEAM_ERR_BAD_ARG;
    }
    *out_size = cnt;
    return BEAM_OK;
}

int beam_buf_map_get(const beam_term_t *buf, uint32_t buf_words,
                     beam_term_t map, beam_term_t key, beam_term_t *out_val) {
    uint32_t off = 0U, cnt = 0U;
    if (out_val == NULL || !term_is_map(buf, buf_words, map, &off, &cnt)) {
        return BEAM_ERR_BAD_ARG;
    }
    for (uint32_t i = 0; i < cnt; i++) {
        if (term_eq(buf, buf_words, buf[off + 1U + 2U * i],
                    buf, buf_words, key, 0U)) {
            *out_val = buf[off + 2U + 2U * i];
            return BEAM_OK;
        }
    }
    return BEAM_ERR_NO_FUNC;
}

/* ========================================================================= */
/* Atom table & module management                                            */
/* ========================================================================= */

int beam_vm_intern_atom(beam_vm_t *vm, const char *name, size_t len, uint32_t *out_id) {
    if (vm == NULL || name == NULL || out_id == NULL) {
        return BEAM_ERR_BAD_ARG;
    }
    if (len > BEAM_MAX_ATOM_LEN) {
        return BEAM_ERR_OVERFLOW;
    }
    for (uint32_t i = 0; i < vm->atom_count; i++) {
        if (beam_bytes_eq(vm->atoms[i].text, vm->atoms[i].len, name, len)) {
            *out_id = i + 1U;
            return BEAM_OK;
        }
    }
    if (vm->atom_count >= BEAM_MAX_ATOMS) {
        return BEAM_ERR_OVERFLOW;
    }
    uint32_t idx = vm->atom_count++;
    vm->atoms[idx].len = (uint8_t)len;
    beam_copy(vm->atoms[idx].text, name, len);
    vm->atoms[idx].text[len] = '\0';
    *out_id = idx + 1U;
    return BEAM_OK;
}

static uint32_t must_intern(beam_vm_t *vm, const char *s) {
    uint32_t id = 0;
    (void)beam_vm_intern_atom(vm, s, beam_cstr_len(s), &id);
    return id;
}

const char *beam_vm_atom_name(const beam_vm_t *vm, uint32_t atom_id, uint8_t *out_len) {
    if (vm == NULL || atom_id == 0U || atom_id > vm->atom_count) {
        return NULL;
    }
    if (out_len != NULL) {
        *out_len = vm->atoms[atom_id - 1U].len;
    }
    return vm->atoms[atom_id - 1U].text;
}

/* ========================================================================= */
/* Bounded, iterative OTP term comparator (zero C recursion)                 */
/* Order: number < atom < ref < fun < port < pid < tuple < map < nil < list  */
/*        < bitstring                                                        */
/* ========================================================================= */

#define BEAM_CMP_MAX_DEPTH      BEAM_COPY_MAX_DEPTH
#define BEAM_CMP_MAX_WORK       48U
#define BEAM_CMP_MAX_MAP_DEPTH  BEAM_COPY_MAX_DEPTH
#define BEAM_CMP_MAX_STEPS      65536U

enum {
    BEAM_RANK_NUMBER = 0,
    BEAM_RANK_ATOM   = 1,
    BEAM_RANK_REF    = 2,
    BEAM_RANK_FUN    = 3,
    BEAM_RANK_PORT   = 4,
    BEAM_RANK_PID    = 5,
    BEAM_RANK_TUPLE  = 6,
    BEAM_RANK_MAP    = 7,
    BEAM_RANK_NIL    = 8,
    BEAM_RANK_LIST   = 9,
    BEAM_RANK_BIN    = 10
};

enum {
    CMP_WORK_PAIR    = 0,
    CMP_WORK_TUPLE   = 1,
    CMP_WORK_FUN_ENV = 2
};

typedef struct cmp_work {
    uint8_t kind;
    uint8_t depth;
    uint8_t ha_id;
    uint8_t hb_id;
    uint32_t idx;
    uint32_t count;
    uint64_t a;
    uint64_t b;
} cmp_work_t;

typedef struct cmp_map_frame {
    uint32_t oa;
    uint32_t ob;
    uint8_t ha_id;
    uint8_t hb_id;
    uint8_t cnt;
    uint8_t phase; /* 0=sort A keys, 1=sort B keys, 2=cmp keys, 3=cmp vals */
    uint8_t i;
    uint8_t j;
    uint8_t depth;
    uint8_t base_wsp;
    uint8_t order_a[BEAM_MAP_MAX_PAIRS];
    uint8_t order_b[BEAM_MAP_MAX_PAIRS];
} cmp_map_frame_t;

static int term_cmp_rank(const beam_term_t *heap, uint32_t len, beam_term_t t,
                         int *out_rank) {
    switch (beam_term_tag(t)) {
    case BEAM_TT_INT:
        *out_rank = BEAM_RANK_NUMBER;
        return BEAM_OK;
    case BEAM_TT_ATOM:
        *out_rank = BEAM_RANK_ATOM;
        return BEAM_OK;
    case BEAM_TT_REF:
        *out_rank = BEAM_RANK_REF;
        return BEAM_OK;
    case BEAM_TT_PID:
        *out_rank = BEAM_RANK_PID;
        return BEAM_OK;
    case BEAM_TT_NIL:
        *out_rank = BEAM_RANK_NIL;
        return BEAM_OK;
    case BEAM_TT_TUPLE: {
        uint32_t off = beam_boxed_off(t);
        if (heap == NULL || off >= len) {
            return BEAM_ERR_OVERFLOW;
        }
        uint64_t hdr = heap[off];
        if (beam_is_fun_hdr(hdr)) {
            *out_rank = BEAM_RANK_FUN;
            return BEAM_OK;
        }
        if (beam_is_map_hdr(hdr)) {
            *out_rank = BEAM_RANK_MAP;
            return BEAM_OK;
        }
        if (beam_is_ms_hdr(hdr)) {
            return BEAM_ERR_BAD_ARG;
        }
        *out_rank = BEAM_RANK_TUPLE;
        return BEAM_OK;
    }
    case BEAM_TT_LIST: {
        uint32_t off = beam_boxed_off(t);
        if (heap == NULL || off >= len || len - off < 2U) {
            return BEAM_ERR_OVERFLOW;
        }
        *out_rank = BEAM_RANK_LIST;
        return BEAM_OK;
    }
    case BEAM_TT_BIN: {
        uint32_t off = beam_boxed_off(t);
        if (heap == NULL || off >= len) {
            return BEAM_ERR_OVERFLOW;
        }
        *out_rank = BEAM_RANK_BIN;
        return BEAM_OK;
    }
    default:
        return BEAM_ERR_BAD_ARG;
    }
}

static inline int cmp_u64(uint64_t a, uint64_t b) {
    return (a < b) ? -1 : ((a > b) ? 1 : 0);
}

static inline int cmp_i64(int64_t a, int64_t b) {
    return (a < b) ? -1 : ((a > b) ? 1 : 0);
}

static inline int cmp_bytes_lex(const uint8_t *a, uint64_t la,
                                const uint8_t *b, uint64_t lb) {
    uint64_t n = (la < lb) ? la : lb;
    for (uint64_t i = 0U; i < n; i++) {
        if (a[i] != b[i]) {
            return (a[i] < b[i]) ? -1 : 1;
        }
    }
    return cmp_u64(la, lb);
}

int beam_term_cmp(const beam_vm_t *vm,
                  const beam_term_t *heap_a, uint32_t len_a, beam_term_t a,
                  const beam_term_t *heap_b, uint32_t len_b, beam_term_t b,
                  int *out_cmp) {
    if (vm == NULL || out_cmp == NULL) {
        return BEAM_ERR_BAD_ARG;
    }
    const beam_term_t *heaps[2] = { heap_a, heap_b };
    uint32_t lens[2] = { len_a, len_b };

    cmp_work_t work_stack[BEAM_CMP_MAX_WORK];
    cmp_map_frame_t map_stack[BEAM_CMP_MAX_MAP_DEPTH];
    uint32_t wsp = 0U;
    uint32_t map_sp = 0U;
    uint32_t steps = 0U;

    uint64_t cur_a = a;
    uint64_t cur_b = b;
    uint8_t cur_ha = 0U;
    uint8_t cur_hb = 1U;
    uint8_t cur_depth = 0U;

    for (;;) {
        if (++steps > BEAM_CMP_MAX_STEPS) {
            return BEAM_ERR_OVERFLOW;
        }

        int rank_a = 0, rank_b = 0;
        int rc = term_cmp_rank(heaps[cur_ha], lens[cur_ha], cur_a, &rank_a);
        if (rc != BEAM_OK) {
            return rc;
        }
        rc = term_cmp_rank(heaps[cur_hb], lens[cur_hb], cur_b, &rank_b);
        if (rc != BEAM_OK) {
            return rc;
        }

        int decided = 0;
        int res = 0;
        if (rank_a != rank_b) {
            res = (rank_a < rank_b) ? -1 : 1;
            decided = 1;
        } else {
            switch (rank_a) {
            case BEAM_RANK_NUMBER:
                res = cmp_i64(beam_get_int(cur_a), beam_get_int(cur_b));
                decided = 1;
                break;

            case BEAM_RANK_ATOM: {
                uint8_t la = 0U, lb = 0U;
                const char *na = beam_vm_atom_name(vm, beam_get_atom(cur_a), &la);
                const char *nb = beam_vm_atom_name(vm, beam_get_atom(cur_b), &lb);
                if (na == NULL || nb == NULL) {
                    return BEAM_ERR_BAD_ARG;
                }
                if (beam_get_atom(cur_a) == beam_get_atom(cur_b)) {
                    res = 0;
                } else {
                    res = cmp_bytes_lex((const uint8_t *)na, (uint64_t)la,
                                        (const uint8_t *)nb, (uint64_t)lb);
                }
                decided = 1;
                break;
            }

            case BEAM_RANK_REF:
                res = cmp_u64(beam_get_ref(cur_a), beam_get_ref(cur_b));
                decided = 1;
                break;

            case BEAM_RANK_PID: {
                uint64_t pa = ((uint64_t)beam_pid_gen(cur_a) << 16) |
                              (uint64_t)beam_pid_slot(cur_a);
                uint64_t pb = ((uint64_t)beam_pid_gen(cur_b) << 16) |
                              (uint64_t)beam_pid_slot(cur_b);
                res = cmp_u64(pa, pb);
                decided = 1;
                break;
            }

            case BEAM_RANK_NIL:
                res = 0;
                decided = 1;
                break;

            case BEAM_RANK_BIN: {
                uint32_t oa = beam_boxed_off(cur_a);
                uint32_t ob = beam_boxed_off(cur_b);
                uint64_t blen_a = heaps[cur_ha][oa];
                uint64_t blen_b = heaps[cur_hb][ob];
                if (blen_a > (uint64_t)(lens[cur_ha] - oa - 1U) * 8ULL ||
                    blen_b > (uint64_t)(lens[cur_hb] - ob - 1U) * 8ULL) {
                    return BEAM_ERR_OVERFLOW;
                }
                res = cmp_bytes_lex((const uint8_t *)(heaps[cur_ha] + oa + 1U), blen_a,
                                    (const uint8_t *)(heaps[cur_hb] + ob + 1U), blen_b);
                decided = 1;
                break;
            }

            case BEAM_RANK_LIST: {
                uint32_t oa = beam_boxed_off(cur_a);
                uint32_t ob = beam_boxed_off(cur_b);
                if (cur_depth >= BEAM_CMP_MAX_DEPTH || wsp >= BEAM_CMP_MAX_WORK) {
                    return BEAM_ERR_OVERFLOW;
                }
                cmp_work_t *w = &work_stack[wsp++];
                w->kind = CMP_WORK_PAIR;
                w->depth = cur_depth; /* tail chasing does not consume depth */
                w->ha_id = cur_ha;
                w->hb_id = cur_hb;
                w->idx = 0U;
                w->count = 0U;
                w->a = heaps[cur_ha][oa + 1U];
                w->b = heaps[cur_hb][ob + 1U];
                cur_a = heaps[cur_ha][oa];
                cur_b = heaps[cur_hb][ob];
                cur_depth = (uint8_t)(cur_depth + 1U);
                continue;
            }

            case BEAM_RANK_TUPLE: {
                uint32_t oa = beam_boxed_off(cur_a);
                uint32_t ob = beam_boxed_off(cur_b);
                uint64_t ar_a = heaps[cur_ha][oa];
                uint64_t ar_b = heaps[cur_hb][ob];
                if (ar_a > (uint64_t)(lens[cur_ha] - oa - 1U) ||
                    ar_b > (uint64_t)(lens[cur_hb] - ob - 1U)) {
                    return BEAM_ERR_OVERFLOW;
                }
                if (ar_a != ar_b) {
                    res = (ar_a < ar_b) ? -1 : 1;
                    decided = 1;
                    break;
                }
                if (ar_a == 0ULL) {
                    res = 0;
                    decided = 1;
                    break;
                }
                if (cur_depth >= BEAM_CMP_MAX_DEPTH) {
                    return BEAM_ERR_OVERFLOW;
                }
                uint8_t next_d = (uint8_t)(cur_depth + 1U);
                if (ar_a > 1ULL) {
                    if (wsp >= BEAM_CMP_MAX_WORK) {
                        return BEAM_ERR_OVERFLOW;
                    }
                    cmp_work_t *w = &work_stack[wsp++];
                    w->kind = CMP_WORK_TUPLE;
                    w->depth = next_d;
                    w->ha_id = cur_ha;
                    w->hb_id = cur_hb;
                    w->idx = 1U;
                    w->count = (uint32_t)ar_a;
                    w->a = oa;
                    w->b = ob;
                }
                cur_a = heaps[cur_ha][oa + 1U];
                cur_b = heaps[cur_hb][ob + 1U];
                cur_depth = next_d;
                continue;
            }

            case BEAM_RANK_FUN: {
                uint32_t oa = beam_boxed_off(cur_a);
                uint32_t ob = beam_boxed_off(cur_b);
                uint32_t nfree_a = (uint32_t)(heaps[cur_ha][oa] & 0xFFFFFFFFULL);
                uint32_t nfree_b = (uint32_t)(heaps[cur_hb][ob] & 0xFFFFFFFFULL);
                if (nfree_a > BEAM_FUN_MAX_FREE || 3U + nfree_a > lens[cur_ha] - oa ||
                    nfree_b > BEAM_FUN_MAX_FREE || 3U + nfree_b > lens[cur_hb] - ob) {
                    return BEAM_ERR_OVERFLOW;
                }
                uint64_t w1_a = heaps[cur_ha][oa + 1U];
                uint64_t w1_b = heaps[cur_hb][ob + 1U];
                uint64_t w2_a = heaps[cur_ha][oa + 2U];
                uint64_t w2_b = heaps[cur_hb][ob + 2U];
                int c = cmp_u64(w2_a >> 32, w2_b >> 32); /* arity */
                if (c == 0) {
                    c = cmp_u64(w1_a >> 32, w1_b >> 32); /* mod_idx */
                }
                if (c == 0) {
                    c = cmp_u64(w1_a & 0xFFFFFFFFULL, w1_b & 0xFFFFFFFFULL); /* fun_idx */
                }
                if (c == 0) {
                    c = cmp_u64(w2_a & 0xFFFFFFFFULL, w2_b & 0xFFFFFFFFULL); /* label */
                }
                if (c == 0) {
                    c = cmp_u64(nfree_a, nfree_b);
                }
                if (c != 0) {
                    res = c;
                    decided = 1;
                    break;
                }
                if (nfree_a == 0U) {
                    res = 0;
                    decided = 1;
                    break;
                }
                if (cur_depth >= BEAM_CMP_MAX_DEPTH) {
                    return BEAM_ERR_OVERFLOW;
                }
                uint8_t next_d = (uint8_t)(cur_depth + 1U);
                if (nfree_a > 1U) {
                    if (wsp >= BEAM_CMP_MAX_WORK) {
                        return BEAM_ERR_OVERFLOW;
                    }
                    cmp_work_t *w = &work_stack[wsp++];
                    w->kind = CMP_WORK_FUN_ENV;
                    w->depth = next_d;
                    w->ha_id = cur_ha;
                    w->hb_id = cur_hb;
                    w->idx = 1U;
                    w->count = nfree_a;
                    w->a = oa;
                    w->b = ob;
                }
                cur_a = heaps[cur_ha][oa + 3U];
                cur_b = heaps[cur_hb][ob + 3U];
                cur_depth = next_d;
                continue;
            }

            case BEAM_RANK_MAP: {
                uint32_t oa = beam_boxed_off(cur_a);
                uint32_t ob = beam_boxed_off(cur_b);
                uint32_t cnt_a = (uint32_t)(heaps[cur_ha][oa] & 0xFFFFFFFFULL);
                uint32_t cnt_b = (uint32_t)(heaps[cur_hb][ob] & 0xFFFFFFFFULL);
                if (cnt_a > BEAM_MAP_MAX_PAIRS || 1U + 2U * cnt_a > lens[cur_ha] - oa ||
                    cnt_b > BEAM_MAP_MAX_PAIRS || 1U + 2U * cnt_b > lens[cur_hb] - ob) {
                    return BEAM_ERR_OVERFLOW;
                }
                if (cnt_a != cnt_b) {
                    res = (cnt_a < cnt_b) ? -1 : 1;
                    decided = 1;
                    break;
                }
                if (cnt_a == 0U) {
                    res = 0;
                    decided = 1;
                    break;
                }
                if (cur_depth >= BEAM_CMP_MAX_DEPTH) {
                    return BEAM_ERR_OVERFLOW;
                }
                uint8_t next_d = (uint8_t)(cur_depth + 1U);
                if (cnt_a == 1U) {
                    if (wsp >= BEAM_CMP_MAX_WORK) {
                        return BEAM_ERR_OVERFLOW;
                    }
                    cmp_work_t *w = &work_stack[wsp++];
                    w->kind = CMP_WORK_PAIR;
                    w->depth = next_d;
                    w->ha_id = cur_ha;
                    w->hb_id = cur_hb;
                    w->idx = 0U;
                    w->count = 0U;
                    w->a = heaps[cur_ha][oa + 2U]; /* value A */
                    w->b = heaps[cur_hb][ob + 2U]; /* value B */
                    cur_a = heaps[cur_ha][oa + 1U]; /* key A */
                    cur_b = heaps[cur_hb][ob + 1U]; /* key B */
                    cur_depth = next_d;
                    continue;
                }
                if (map_sp >= BEAM_CMP_MAX_MAP_DEPTH) {
                    return BEAM_ERR_OVERFLOW;
                }
                cmp_map_frame_t *mf = &map_stack[map_sp++];
                mf->oa = oa;
                mf->ob = ob;
                mf->ha_id = cur_ha;
                mf->hb_id = cur_hb;
                mf->cnt = (uint8_t)cnt_a;
                mf->phase = 0U;
                mf->i = 1U;
                mf->j = 1U;
                mf->depth = cur_depth;
                mf->base_wsp = (uint8_t)wsp;
                for (uint32_t k = 0U; k < cnt_a; k++) {
                    mf->order_a[k] = (uint8_t)k;
                    mf->order_b[k] = (uint8_t)k;
                }
                cur_a = heaps[mf->ha_id][mf->oa + 1U + 2U * mf->order_a[0]];
                cur_b = heaps[mf->ha_id][mf->oa + 1U + 2U * mf->order_a[1]];
                cur_hb = mf->ha_id;
                cur_depth = next_d;
                continue;
            }

            default:
                return BEAM_ERR_BAD_ARG;
            }
        }

        while (decided) {
            if (++steps > BEAM_CMP_MAX_STEPS) {
                return BEAM_ERR_OVERFLOW;
            }
            uint32_t floor_wsp = (map_sp > 0U)
                                     ? (uint32_t)map_stack[map_sp - 1U].base_wsp
                                     : 0U;
            if (res == 0 && wsp > floor_wsp) {
                cmp_work_t *w = &work_stack[--wsp];
                if (w->kind == CMP_WORK_PAIR) {
                    cur_a = w->a;
                    cur_b = w->b;
                    cur_ha = w->ha_id;
                    cur_hb = w->hb_id;
                    cur_depth = w->depth;
                    decided = 0;
                    break;
                }
                uint32_t oa = (uint32_t)w->a;
                uint32_t ob = (uint32_t)w->b;
                uint32_t idx = w->idx;
                uint32_t cnt = w->count;
                uint8_t ha = w->ha_id;
                uint8_t hb = w->hb_id;
                uint8_t d = w->depth;
                uint32_t base_off = (w->kind == CMP_WORK_TUPLE) ? 1U : 3U;
                if (idx + 1U < cnt) {
                    w->idx = idx + 1U;
                    wsp++;
                }
                cur_a = heaps[ha][oa + base_off + idx];
                cur_b = heaps[hb][ob + base_off + idx];
                cur_ha = ha;
                cur_hb = hb;
                cur_depth = d;
                decided = 0;
                break;
            }

            wsp = floor_wsp;
            if (map_sp == 0U) {
                *out_cmp = res;
                return BEAM_OK;
            }

            cmp_map_frame_t *mf = &map_stack[map_sp - 1U];
            if (mf->phase == 0U || mf->phase == 1U) {
                uint8_t *ord = (mf->phase == 0U) ? mf->order_a : mf->order_b;
                if (res > 0) {
                    uint8_t tmp = ord[mf->j - 1U];
                    ord[mf->j - 1U] = ord[mf->j];
                    ord[mf->j] = tmp;
                    mf->j--;
                    if (mf->j == 0U) {
                        mf->i++;
                        mf->j = mf->i;
                    }
                } else {
                    mf->i++;
                    mf->j = mf->i;
                }
                if (mf->i >= mf->cnt) {
                    mf->phase++;
                    if (mf->phase == 1U) {
                        mf->i = 1U;
                        mf->j = 1U;
                    } else {
                        mf->i = 0U;
                    }
                }
                if (mf->phase == 0U || mf->phase == 1U) {
                    ord = (mf->phase == 0U) ? mf->order_a : mf->order_b;
                    uint8_t hid = (mf->phase == 0U) ? mf->ha_id : mf->hb_id;
                    uint32_t moff = (mf->phase == 0U) ? mf->oa : mf->ob;
                    cur_a = heaps[hid][moff + 1U + 2U * ord[mf->j - 1U]];
                    cur_b = heaps[hid][moff + 1U + 2U * ord[mf->j]];
                    cur_ha = hid;
                    cur_hb = hid;
                    cur_depth = (uint8_t)(mf->depth + 1U);
                    decided = 0;
                    break;
                }
                cur_a = heaps[mf->ha_id][mf->oa + 1U + 2U * mf->order_a[0]];
                cur_b = heaps[mf->hb_id][mf->ob + 1U + 2U * mf->order_b[0]];
                cur_ha = mf->ha_id;
                cur_hb = mf->hb_id;
                cur_depth = (uint8_t)(mf->depth + 1U);
                decided = 0;
                break;
            }

            if (res != 0) {
                map_sp--;
                continue;
            }
            mf->i++;
            if (mf->i >= mf->cnt) {
                if (mf->phase == 2U) {
                    mf->phase = 3U;
                    mf->i = 0U;
                } else {
                    map_sp--;
                    res = 0;
                    continue;
                }
            }
            uint32_t stride_off = (mf->phase == 2U) ? 1U : 2U;
            cur_a = heaps[mf->ha_id][mf->oa + stride_off + 2U * mf->order_a[mf->i]];
            cur_b = heaps[mf->hb_id][mf->ob + stride_off + 2U * mf->order_b[mf->i]];
            cur_ha = mf->ha_id;
            cur_hb = mf->hb_id;
            cur_depth = (uint8_t)(mf->depth + 1U);
            decided = 0;
            break;
        }
    }
}

void beam_vm_init(beam_vm_t *vm, beam_alloc_ops_t alloc, beam_cap_ops_t caps) {
    beam_zero(vm, sizeof(*vm));
    vm->alloc = alloc;
    vm->caps = caps;
    vm->next_ref = 1ULL;
    vm->next_vfs_handle = 1ULL;

    vm->a_ok = must_intern(vm, "ok");
    vm->a_error = must_intern(vm, "error");
    vm->a_true = must_intern(vm, "true");
    vm->a_false = must_intern(vm, "false");
    vm->a_normal = must_intern(vm, "normal");
    vm->a_kill = must_intern(vm, "kill");
    vm->a_killed = must_intern(vm, "killed");
    vm->a_noproc = must_intern(vm, "noproc");
    vm->a_badarg = must_intern(vm, "badarg");
    vm->a_badarith = must_intern(vm, "badarith");
    vm->a_badarity = must_intern(vm, "badarity");
    vm->a_badfun = must_intern(vm, "badfun");
    vm->a_badkey = must_intern(vm, "badkey");
    vm->a_badmap = must_intern(vm, "badmap");
    vm->a_badmatch = must_intern(vm, "badmatch");
    vm->a_if_clause = must_intern(vm, "if_clause");
    vm->a_case_clause = must_intern(vm, "case_clause");
    vm->a_undefined = must_intern(vm, "undefined");
    vm->a_undef = must_intern(vm, "undef");
    vm->a_function_clause = must_intern(vm, "function_clause");
    vm->a_cap_denied = must_intern(vm, "cap_denied");
    vm->a_heap_limit = must_intern(vm, "heap_limit");
    vm->a_system_limit = must_intern(vm, "system_limit");
    vm->a_all = must_intern(vm, "all");
    vm->a_no_fail = must_intern(vm, "no_fail");
    vm->a_resume = must_intern(vm, "resume");
    vm->a_EXIT = must_intern(vm, "EXIT");
    vm->a_DOWN = must_intern(vm, "DOWN");
    vm->a_process = must_intern(vm, "process");
    vm->a_trap_exit = must_intern(vm, "trap_exit");
    vm->a_erlang = must_intern(vm, "erlang");
    vm->a_maps = must_intern(vm, "maps");
    vm->a_lists = must_intern(vm, "lists");
    vm->a_get = must_intern(vm, "get");
    vm->a_find = must_intern(vm, "find");
    vm->a_is_key = must_intern(vm, "is_key");
    vm->a_put = must_intern(vm, "put");
    vm->a_update = must_intern(vm, "update");
    vm->a_remove = must_intern(vm, "remove");
    vm->a_keys = must_intern(vm, "keys");
    vm->a_values = must_intern(vm, "values");
    vm->a_merge = must_intern(vm, "merge");
    vm->a_merge_with = must_intern(vm, "merge_with");
    vm->a_intersect = must_intern(vm, "intersect");
    vm->a_intersect_with = must_intern(vm, "intersect_with");
    vm->a_to_list = must_intern(vm, "to_list");
    vm->a_from_list = must_intern(vm, "from_list");
    vm->a_from_keys = must_intern(vm, "from_keys");
    vm->a_take = must_intern(vm, "take");
    vm->a_value = must_intern(vm, "value");
    vm->a_with = must_intern(vm, "with");
    vm->a_without = must_intern(vm, "without");
    vm->a_reverse = must_intern(vm, "reverse");
    vm->a_member = must_intern(vm, "member");
    vm->a_keyfind = must_intern(vm, "keyfind");
    vm->a_keymember = must_intern(vm, "keymember");
    vm->a_keyreplace = must_intern(vm, "keyreplace");
    vm->a_keydelete = must_intern(vm, "keydelete");
    vm->a_keytake = must_intern(vm, "keytake");
    vm->a_keystore = must_intern(vm, "keystore");
    vm->a_append = must_intern(vm, "append");
    vm->a_flatten = must_intern(vm, "flatten");
    vm->a_flatmap = must_intern(vm, "flatmap");
    vm->a_partition = must_intern(vm, "partition");
    vm->a_zip = must_intern(vm, "zip");
    vm->a_unzip = must_intern(vm, "unzip");
    vm->a_takewhile = must_intern(vm, "takewhile");
    vm->a_dropwhile = must_intern(vm, "dropwhile");
    vm->a_split = must_intern(vm, "split");
    vm->a_seq = must_intern(vm, "seq");
    vm->a_last = must_intern(vm, "last");
    vm->a_nthtail = must_intern(vm, "nthtail");
    vm->a_nth = must_intern(vm, "nth");
    vm->a_sum = must_intern(vm, "sum");
    vm->a_duplicate = must_intern(vm, "duplicate");
    vm->a_sublist = must_intern(vm, "sublist");
    vm->a_droplast = must_intern(vm, "droplast");
    vm->a_sort = must_intern(vm, "sort");
    vm->a_usort = must_intern(vm, "usort");
    vm->a_keysort = must_intern(vm, "keysort");
    vm->a_ukeysort = must_intern(vm, "ukeysort");
    vm->a_keymerge = must_intern(vm, "keymerge");
    vm->a_ukeymerge = must_intern(vm, "ukeymerge");
    vm->a_flush = must_intern(vm, "flush");
    vm->a_info = must_intern(vm, "info");
    vm->a_filtermap = must_intern(vm, "filtermap");
    vm->a_map = must_intern(vm, "map");
    vm->a_filter = must_intern(vm, "filter");
    vm->a_fold = must_intern(vm, "fold");
    vm->a_foldl = must_intern(vm, "foldl");
    vm->a_foldr = must_intern(vm, "foldr");
    vm->a_any = must_intern(vm, "any");
    vm->a_foreach = must_intern(vm, "foreach");
    vm->a_length = must_intern(vm, "length");
    vm->a_size = must_intern(vm, "size");
    vm->a_rbt_cap = must_intern(vm, "rbt_cap");
    vm->a_clock_ns = must_intern(vm, "clock_ns");
    vm->a_random = must_intern(vm, "random");
    vm->a_pkg_open = must_intern(vm, "pkg_open");
    vm->a_pkg_open_bin = must_intern(vm, "pkg_open_bin");
    vm->a_pkg_read = must_intern(vm, "pkg_read");
    vm->a_pkg_close = must_intern(vm, "pkg_close");
    vm->a_log = must_intern(vm, "log");
    vm->a_eacces = must_intern(vm, "eacces");
    vm->a_enoent = must_intern(vm, "enoent");
    vm->a_einval = must_intern(vm, "einval");
    vm->a_enosys = must_intern(vm, "enosys");
    vm->a_enomem = must_intern(vm, "enomem");
    vm->a_eagain = must_intern(vm, "eagain");
    vm->a_revoked = must_intern(vm, "revoked");
    vm->a_too_large = must_intern(vm, "too_large");
    vm->a_rbt_vfs = must_intern(vm, "rbt_vfs");
    vm->a_open = must_intern(vm, "open");
    vm->a_read = must_intern(vm, "read");
    vm->a_write = must_intern(vm, "write");
    vm->a_stat = must_intern(vm, "stat");
    vm->a_close = must_intern(vm, "close");
    vm->a_unlink = must_intern(vm, "unlink");
    vm->a_mkdir = must_intern(vm, "mkdir");
    vm->a_list = must_intern(vm, "list");
    vm->a_revoke = must_intern(vm, "revoke");
    vm->a_rename = must_intern(vm, "rename");
    vm->a_truncate = must_intern(vm, "truncate");
    vm->a_file = must_intern(vm, "file");
    vm->a_dir = must_intern(vm, "dir");
    vm->a_eperm = must_intern(vm, "eperm");
    vm->a_ebadf = must_intern(vm, "ebadf");
    vm->max_proc_pages = BEAM_MAX_PROC_PAGES;
}

int beam_vm_set_max_proc_pages(beam_vm_t *vm, uint32_t max_pages) {
    if (vm == NULL || max_pages < BEAM_PROC_ARENA_PAGES ||
        max_pages > BEAM_MAX_PROC_PAGES) {
        return BEAM_ERR_BAD_ARG;
    }
    vm->max_proc_pages = max_pages;
    return BEAM_OK;
}

static void free_proc_slot(beam_vm_t *vm, uint32_t slot) {
    if (slot < BEAM_MAX_PROCS && vm->procs[slot] != NULL) {
        beam_proc_t *p = vm->procs[slot];
        size_t bytes = (size_t)p->arena_pages * BEAM_PAGE_SIZE;
        vm->procs[slot] = NULL;
        if (vm->alloc.free_pages != NULL && bytes > 0U) {
            vm->alloc.free_pages(vm->alloc.ctx, p, bytes);
        }
    }
}

static int grow_proc_arena(beam_vm_t *vm, beam_proc_t **proc_io, uint32_t need) {
    beam_proc_t *old_p = *proc_io;
    if (old_p == NULL || vm->alloc.alloc_pages == NULL || vm->alloc.free_pages == NULL) {
        return BEAM_ERR_HEAP_FULL;
    }
    uint32_t max_pages = vm->max_proc_pages;
    if (max_pages < BEAM_PROC_ARENA_PAGES) {
        max_pages = BEAM_PROC_ARENA_PAGES;
    }
    if (max_pages > BEAM_MAX_PROC_PAGES) {
        max_pages = BEAM_MAX_PROC_PAGES;
    }
    if (old_p->heap_top > BEAM_MAX_PROC_HEAP_WORDS ||
        need > BEAM_MAX_PROC_HEAP_WORDS - old_p->heap_top) {
        return BEAM_ERR_HEAP_FULL;
    }
    uint32_t min_words = old_p->heap_top + need;
    if (old_p->arena_pages >= max_pages) {
        return BEAM_ERR_HEAP_FULL;
    }
    uint32_t target = old_p->arena_pages;
    while (target < max_pages) {
        uint32_t next = (target == BEAM_PROC_ARENA_PAGES)
                        ? (BEAM_PROC_ARENA_PAGES + 1U)
                        : (target + (target - BEAM_PROC_ARENA_PAGES));
        if (next <= target) {
            next = target + 1U;
        }
        if (next > max_pages) {
            next = max_pages;
        }
        target = next;
        if (proc_heap_cap_for_pages(target) >= min_words) {
            break;
        }
    }
    uint32_t new_cap = proc_heap_cap_for_pages(target);
    if (new_cap < min_words) {
        return BEAM_ERR_HEAP_FULL;
    }

    size_t new_bytes = (size_t)target * BEAM_PAGE_SIZE;
    beam_proc_t *new_p = (beam_proc_t *)vm->alloc.alloc_pages(vm->alloc.ctx, new_bytes);
    if (new_p == NULL) {
        return BEAM_ERR_HEAP_FULL;
    }
    size_t hdr_bytes = offsetof(beam_proc_t, heap);
    size_t live_heap_bytes = (size_t)old_p->heap_top * sizeof(beam_term_t);
    beam_copy(new_p, old_p, hdr_bytes + live_heap_bytes);
    if (new_bytes > hdr_bytes + live_heap_bytes) {
        beam_zero((uint8_t *)new_p + hdr_bytes + live_heap_bytes,
                  new_bytes - (hdr_bytes + live_heap_bytes));
    }
    new_p->arena_pages = target;
    new_p->heap_cap = new_cap;

    size_t old_bytes = (size_t)old_p->arena_pages * BEAM_PAGE_SIZE;
    vm->procs[old_p->slot] = new_p;
    vm->alloc.free_pages(vm->alloc.ctx, old_p, old_bytes);
    *proc_io = new_p;

    vm->stats.heap_growths++;
    if ((uint64_t)target > vm->stats.heap_peak_pages) {
        vm->stats.heap_peak_pages = (uint64_t)target;
    }
    return BEAM_OK;
}

static void shrink_proc_arena_to_base(beam_vm_t *vm, beam_proc_t **proc_io) {
    beam_proc_t *old_p = *proc_io;
    if (old_p == NULL || old_p->arena_pages <= BEAM_PROC_ARENA_PAGES ||
        vm->alloc.alloc_pages == NULL || vm->alloc.free_pages == NULL) {
        return;
    }
    size_t base_bytes = BEAM_PROC_ARENA_BYTES;
    beam_proc_t *new_p = (beam_proc_t *)vm->alloc.alloc_pages(vm->alloc.ctx, base_bytes);
    if (new_p == NULL) {
        return;
    }
    size_t hdr_bytes = offsetof(beam_proc_t, heap);
    beam_copy(new_p, old_p, hdr_bytes);
    beam_zero((uint8_t *)new_p + hdr_bytes, base_bytes - hdr_bytes);
    new_p->arena_pages = BEAM_PROC_ARENA_PAGES;
    new_p->heap_cap = BEAM_PROC_HEAP_WORDS;
    new_p->heap_top = 0U;

    size_t old_bytes = (size_t)old_p->arena_pages * BEAM_PAGE_SIZE;
    vm->procs[old_p->slot] = new_p;
    vm->alloc.free_pages(vm->alloc.ctx, old_p, old_bytes);
    *proc_io = new_p;
    vm->stats.heap_shrinks++;
}

void beam_vm_reset(beam_vm_t *vm) {
    if (vm == NULL) {
        return;
    }
    for (uint32_t i = 0; i < BEAM_MAX_PROCS; i++) {
        free_proc_slot(vm, i);
    }
    for (uint32_t i = 0; i < BEAM_VFS_MAX_OPEN_FDS; i++) {
        if (vm->vfs_fds[i].used && vm->caps.vfs_close != NULL) {
            (void)vm->caps.vfs_close(vm->caps.ctx, vm->vfs_fds[i].vfs_cap,
                                     vm->vfs_fds[i].pal_fd);
        }
        beam_zero(&vm->vfs_fds[i], sizeof(vm->vfs_fds[i]));
    }
    beam_zero(vm->links, sizeof(vm->links));
    beam_zero(vm->monitors, sizeof(vm->monitors));
    vm->sched_cursor = 0U;
}

/* ========================================================================= */
/* ETF literal decoding (populates module's isolated lit_heap at load time)  */
/* ========================================================================= */

static inline uint16_t vm_read_be16(const uint8_t *p) {
    return (uint16_t)(((uint16_t)p[0] << 8) | (uint16_t)p[1]);
}

static inline uint32_t vm_read_be32(const uint8_t *p) {
    return ((uint32_t)p[0] << 24) |
           ((uint32_t)p[1] << 16) |
           ((uint32_t)p[2] << 8)  |
           ((uint32_t)p[3]);
}

static int etf_decode_term(beam_vm_t *vm, const uint8_t *buf, size_t len, size_t *pos,
                           beam_term_t *heap, uint32_t heap_cap, uint32_t *heap_top,
                           beam_term_t *out, uint32_t depth) {
    if (depth > BEAM_COPY_MAX_DEPTH) {
        return BEAM_ERR_OVERFLOW;
    }
    if (*pos >= len) {
        return BEAM_ERR_TRUNCATED;
    }
    uint8_t tag = buf[(*pos)++];
    switch (tag) {
    case 97U: /* SMALL_INTEGER_EXT */
        if (len - *pos < 1U) return BEAM_ERR_TRUNCATED;
        *out = beam_make_int((int64_t)buf[(*pos)++]);
        return BEAM_OK;

    case 98U: /* INTEGER_EXT */ {
        if (len - *pos < 4U) return BEAM_ERR_TRUNCATED;
        int32_t v = (int32_t)vm_read_be32(buf + *pos);
        *pos += 4U;
        *out = beam_make_int((int64_t)v);
        return BEAM_OK;
    }

    case 100U: /* ATOM_EXT */
    case 118U: /* ATOM_UTF8_EXT */ {
        if (len - *pos < 2U) return BEAM_ERR_TRUNCATED;
        uint16_t alen = vm_read_be16(buf + *pos);
        *pos += 2U;
        if (alen > BEAM_MAX_ATOM_LEN || len - *pos < alen) return BEAM_ERR_BAD_CHUNK;
        uint32_t gid = 0;
        int rc = beam_vm_intern_atom(vm, (const char *)(buf + *pos), alen, &gid);
        if (rc != BEAM_OK) return rc;
        *pos += alen;
        *out = beam_make_atom(gid);
        return BEAM_OK;
    }

    case 115U: /* SMALL_ATOM_EXT */
    case 119U: /* SMALL_ATOM_UTF8_EXT */ {
        if (len - *pos < 1U) return BEAM_ERR_TRUNCATED;
        uint8_t alen = buf[(*pos)++];
        if (alen > BEAM_MAX_ATOM_LEN || len - *pos < alen) return BEAM_ERR_BAD_CHUNK;
        uint32_t gid = 0;
        int rc = beam_vm_intern_atom(vm, (const char *)(buf + *pos), alen, &gid);
        if (rc != BEAM_OK) return rc;
        *pos += alen;
        *out = beam_make_atom(gid);
        return BEAM_OK;
    }

    case 104U: /* SMALL_TUPLE_EXT */
    case 105U: /* LARGE_TUPLE_EXT */ {
        uint32_t ar = 0;
        if (tag == 104U) {
            if (len - *pos < 1U) return BEAM_ERR_TRUNCATED;
            ar = buf[(*pos)++];
        } else {
            if (len - *pos < 4U) return BEAM_ERR_TRUNCATED;
            ar = vm_read_be32(buf + *pos);
            *pos += 4U;
        }
        if (ar + 1U > heap_cap - *heap_top) {
            return BEAM_ERR_OVERFLOW;
        }
        uint32_t off = *heap_top;
        *heap_top += ar + 1U;
        heap[off] = (uint64_t)ar;
        for (uint32_t i = 0; i < ar; i++) {
            beam_term_t elem = BEAM_TERM_NIL;
            int rc = etf_decode_term(vm, buf, len, pos, heap, heap_cap, heap_top,
                                     &elem, depth + 1U);
            if (rc != BEAM_OK) return rc;
            heap[off + 1U + i] = elem;
        }
        *out = beam_make_boxed(BEAM_TT_TUPLE, off);
        return BEAM_OK;
    }

    case 106U: /* NIL_EXT */
        *out = BEAM_TERM_NIL;
        return BEAM_OK;

    case 107U: /* STRING_EXT */ {
        if (len - *pos < 2U) return BEAM_ERR_TRUNCATED;
        uint16_t slen = vm_read_be16(buf + *pos);
        *pos += 2U;
        if (len - *pos < slen) return BEAM_ERR_TRUNCATED;
        beam_term_t cur = BEAM_TERM_NIL;
        for (int32_t i = (int32_t)slen - 1; i >= 0; i--) {
            beam_term_t cell = BEAM_TERM_NIL;
            int rc = buf_alloc_cons(heap, heap_cap, heap_top,
                                    beam_make_int((int64_t)buf[*pos + (size_t)i]), cur, &cell);
            if (rc != BEAM_OK) return rc;
            cur = cell;
        }
        *pos += slen;
        *out = cur;
        return BEAM_OK;
    }

    case 108U: /* LIST_EXT */ {
        if (len - *pos < 4U) return BEAM_ERR_TRUNCATED;
        uint32_t llen = vm_read_be32(buf + *pos);
        *pos += 4U;
        if (llen > (heap_cap - *heap_top) / 2U) {
            return BEAM_ERR_OVERFLOW;
        }
        beam_term_t first = BEAM_TERM_NIL;
        uint32_t prev_off = 0U;
        for (uint32_t i = 0; i < llen; i++) {
            if (heap_cap - *heap_top < 2U) return BEAM_ERR_OVERFLOW;
            uint32_t cell_off = *heap_top;
            *heap_top += 2U;
            beam_term_t hd = BEAM_TERM_NIL;
            int rc = etf_decode_term(vm, buf, len, pos, heap, heap_cap, heap_top,
                                     &hd, depth + 1U);
            if (rc != BEAM_OK) return rc;
            heap[cell_off] = hd;
            heap[cell_off + 1U] = BEAM_TERM_NIL;
            beam_term_t cell = beam_make_boxed(BEAM_TT_LIST, cell_off);
            if (i == 0U) {
                first = cell;
            } else {
                heap[prev_off + 1U] = cell;
            }
            prev_off = cell_off;
        }
        beam_term_t tail = BEAM_TERM_NIL;
        int rc = etf_decode_term(vm, buf, len, pos, heap, heap_cap, heap_top,
                                 &tail, depth + 1U);
        if (rc != BEAM_OK) return rc;
        if (llen == 0U) {
            *out = tail;
        } else {
            heap[prev_off + 1U] = tail;
            *out = first;
        }
        return BEAM_OK;
    }

    case 109U: /* BINARY_EXT */ {
        if (len - *pos < 4U) return BEAM_ERR_TRUNCATED;
        uint32_t blen = vm_read_be32(buf + *pos);
        *pos += 4U;
        if (blen > BEAM_MAX_LIT_BYTES || len - *pos < blen) return BEAM_ERR_BAD_CHUNK;
        int rc = buf_alloc_bin(heap, heap_cap, heap_top, buf + *pos, blen, out);
        if (rc != BEAM_OK) return rc;
        *pos += blen;
        return BEAM_OK;
    }

    case 110U: /* SMALL_BIG_EXT */ {
        if (len - *pos < 2U) return BEAM_ERR_TRUNCATED;
        uint8_t n = buf[(*pos)++];
        uint8_t sign = buf[(*pos)++];
        if (sign > 1U || n > 8U || len - *pos < n) return BEAM_ERR_BAD_CHUNK;
        uint64_t mag = 0;
        for (uint8_t i = 0; i < n; i++) {
            mag |= ((uint64_t)buf[*pos + i]) << (i * 8U);
        }
        *pos += n;
        int64_t val = 0;
        if (sign == 0U) {
            if (mag > ((1ULL << 60) - 1ULL)) return BEAM_ERR_OVERFLOW;
            val = (int64_t)mag;
        } else {
            if (mag > (1ULL << 60)) return BEAM_ERR_OVERFLOW;
            val = -(int64_t)mag;
        }
        *out = beam_make_int(val);
        return BEAM_OK;
    }

    case 116U: /* MAP_EXT */ {
        if (len - *pos < 4U) return BEAM_ERR_TRUNCATED;
        uint32_t ar = vm_read_be32(buf + *pos);
        *pos += 4U;
        if (ar > BEAM_MAP_MAX_PAIRS) return BEAM_ERR_OVERFLOW;
        beam_term_t keys[BEAM_MAP_MAX_PAIRS];
        beam_term_t vals[BEAM_MAP_MAX_PAIRS];
        uint32_t out_cnt = 0U;
        for (uint32_t i = 0; i < ar; i++) {
            beam_term_t k = BEAM_TERM_NIL;
            beam_term_t v = BEAM_TERM_NIL;
            int rc = etf_decode_term(vm, buf, len, pos, heap, heap_cap, heap_top,
                                     &k, depth + 1U);
            if (rc != BEAM_OK) return rc;
            rc = etf_decode_term(vm, buf, len, pos, heap, heap_cap, heap_top,
                                 &v, depth + 1U);
            if (rc != BEAM_OK) return rc;
            int replaced = 0;
            for (uint32_t j = 0; j < out_cnt; j++) {
                if (term_eq(heap, *heap_top, keys[j], heap, *heap_top, k, 0U)) {
                    vals[j] = v;
                    replaced = 1;
                    break;
                }
            }
            if (!replaced) {
                keys[out_cnt] = k;
                vals[out_cnt] = v;
                out_cnt++;
            }
        }
        return buf_alloc_map(heap, heap_cap, heap_top, out_cnt, keys, vals, out);
    }

    default:
        return BEAM_ERR_UNSUPPORTED;
    }
}

int beam_vm_load_module(beam_vm_t *vm, const uint8_t *data, size_t len, uint32_t *out_mod_idx) {
    if (vm == NULL || data == NULL || out_mod_idx == NULL) {
        return BEAM_ERR_BAD_ARG;
    }
    if (vm->module_count >= BEAM_MAX_MODULES) {
        return BEAM_ERR_OVERFLOW;
    }
    beam_module_t *mod = &vm->modules[vm->module_count];
    int rc = beam_iff_parse(data, len, mod);
    if (rc != BEAM_OK) {
        beam_zero(mod, sizeof(*mod));
        return rc;
    }
    mod->global_atoms[0] = 0U;
    for (uint32_t i = 0; i < mod->atom_count; i++) {
        uint32_t gid = 0;
        rc = beam_vm_intern_atom(vm, mod->atoms[i].text, mod->atoms[i].len, &gid);
        if (rc != BEAM_OK) {
            beam_zero(mod, sizeof(*mod));
            return rc;
        }
        mod->global_atoms[i + 1U] = gid;
    }
    /* Decode optional uncompressed LitT entries into module's literal heap. */
    mod->lit_heap_used = 0U;
    for (uint32_t i = 0; i < mod->lit_count; i++) {
        const uint8_t *item = mod->lit_data + mod->lit_off[i];
        uint32_t item_len = mod->lit_len[i];
        if (item_len < 2U || item[0] != 131U) {
            beam_zero(mod, sizeof(*mod));
            return BEAM_ERR_BAD_CHUNK;
        }
        uint32_t before = mod->lit_heap_used;
        size_t epos = 1U;
        beam_term_t root = BEAM_TERM_NIL;
        rc = etf_decode_term(vm, item, item_len, &epos,
                             mod->lit_heap, BEAM_MAX_LIT_WORDS, &mod->lit_heap_used,
                             &root, 0U);
        if (rc != BEAM_OK || epos != item_len) {
            beam_zero(mod, sizeof(*mod));
            return (rc != BEAM_OK) ? rc : BEAM_ERR_BAD_CHUNK;
        }
        mod->lit_roots[i] = root;
        mod->lit_word_size[i] = mod->lit_heap_used - before;
    }
    *out_mod_idx = vm->module_count++;
    return BEAM_OK;
}

int beam_vm_find_module(const beam_vm_t *vm, const char *mod_name, uint32_t *out_mod_idx) {
    if (vm == NULL || mod_name == NULL || out_mod_idx == NULL) {
        return BEAM_ERR_BAD_ARG;
    }
    size_t nlen = beam_cstr_len(mod_name);
    for (uint32_t i = 0; i < vm->module_count; i++) {
        const beam_module_t *m = &vm->modules[i];
        if (m->loaded && m->atom_count >= 1U &&
            beam_bytes_eq(m->atoms[0].text, m->atoms[0].len, mod_name, nlen)) {
            *out_mod_idx = i;
            return BEAM_OK;
        }
    }
    return BEAM_ERR_NO_MODULE;
}

static int find_module_by_atom(const beam_vm_t *vm, uint32_t mod_atom, uint32_t *out_idx) {
    for (uint32_t i = 0; i < vm->module_count; i++) {
        if (vm->modules[i].loaded && vm->modules[i].global_atoms[1] == mod_atom) {
            *out_idx = i;
            return BEAM_OK;
        }
    }
    return BEAM_ERR_NO_MODULE;
}

static int find_export_by_atom(const beam_module_t *mod, uint32_t mod_global_fun_atom,
                               uint32_t arity, uint32_t *out_label) {
    for (uint32_t i = 0; i < mod->export_count; i++) {
        if (mod->global_atoms[mod->exports[i].fun_atom] == mod_global_fun_atom &&
            mod->exports[i].arity == arity) {
            *out_label = mod->exports[i].label;
            return BEAM_OK;
        }
    }
    return BEAM_ERR_NO_FUNC;
}

/* ========================================================================= */
/* Process lookup, mailbox, links, monitors, exit propagation                */
/* ========================================================================= */

static beam_proc_t *lookup_live_proc(beam_vm_t *vm, uint32_t slot, uint32_t gen) {
    if (slot >= BEAM_MAX_PROCS) {
        return NULL;
    }
    beam_proc_t *p = vm->procs[slot];
    if (p == NULL || p->gen != gen) {
        return NULL;
    }
    if (p->state != BEAM_PROC_RUNNABLE && p->state != BEAM_PROC_WAITING) {
        return NULL;
    }
    return p;
}

static beam_proc_t *lookup_live_pid(beam_vm_t *vm, beam_term_t pid_term) {
    if (beam_term_tag(pid_term) != BEAM_TT_PID) {
        return NULL;
    }
    return lookup_live_proc(vm, beam_pid_slot(pid_term), beam_pid_gen(pid_term));
}

static int enqueue_msg(beam_vm_t *vm, beam_proc_t *dst,
                       beam_term_t root, const beam_term_t *src_heap, uint32_t src_len) {
    if (dst == NULL || (dst->state != BEAM_PROC_RUNNABLE && dst->state != BEAM_PROC_WAITING)) {
        return BEAM_ERR_NO_FUNC;
    }
    int8_t free_idx = -1;
    for (uint32_t i = 0; i < BEAM_MAILBOX_SLOTS; i++) {
        if (!dst->mb_slots[i].used) {
            free_idx = (int8_t)i;
            break;
        }
    }
    if (free_idx < 0) {
        return BEAM_ERR_MAILBOX_FULL;
    }
    beam_mb_slot_t *s = &dst->mb_slots[free_idx];
    uint32_t top = 0;
    beam_term_t copied = BEAM_TERM_NIL;
    int rc = term_copy(src_heap, src_len, root, s->data, BEAM_MSG_MAX_WORDS, &top, &copied, 0U);
    if (rc != BEAM_OK) {
        return rc;
    }
    s->used = 1;
    s->words_used = (uint8_t)top;
    s->root = copied;
    s->prev = dst->mb_tail;
    s->next = -1;
    if (dst->mb_tail >= 0) {
        dst->mb_slots[dst->mb_tail].next = free_idx;
    } else {
        dst->mb_head = free_idx;
    }
    dst->mb_tail = free_idx;
    dst->mb_count++;

    if (dst->mb_save < 0) {
        dst->mb_save = free_idx;
    }
    if (dst->state == BEAM_PROC_WAITING) {
        dst->state = BEAM_PROC_RUNNABLE;
        const beam_module_t *mod = &vm->modules[dst->mod_idx];
        dst->pc = mod->label_off[dst->wait_label];
    }
    vm->stats.messages_sent++;
    return BEAM_OK;
}

static void add_link(beam_vm_t *vm, uint32_t a_slot, uint32_t a_gen,
                     uint32_t b_slot, uint32_t b_gen) {
    if (a_slot == b_slot && a_gen == b_gen) {
        return;
    }
    for (uint32_t i = 0; i < BEAM_MAX_LINKS; i++) {
        beam_link_t *l = &vm->links[i];
        if (!l->used) {
            continue;
        }
        int same = (l->a_slot == a_slot && l->a_gen == a_gen &&
                    l->b_slot == b_slot && l->b_gen == b_gen);
        int rev = (l->a_slot == b_slot && l->a_gen == b_gen &&
                   l->b_slot == a_slot && l->b_gen == a_gen);
        if (same || rev) {
            return;
        }
    }
    for (uint32_t i = 0; i < BEAM_MAX_LINKS; i++) {
        if (!vm->links[i].used) {
            vm->links[i].used = 1U;
            vm->links[i].a_slot = a_slot;
            vm->links[i].a_gen = a_gen;
            vm->links[i].b_slot = b_slot;
            vm->links[i].b_gen = b_gen;
            return;
        }
    }
}

/* ========================================================================= */
/* Stack CP bitmap, per-process copying GC, and MFA stack-trace capture      */
/* ========================================================================= */

static inline void stack_cp_set(beam_proc_t *proc, uint32_t idx) {
    if (idx < BEAM_PROC_STACK_WORDS) {
        proc->stack_is_cp[idx / 64U] |= (1ULL << (idx % 64U));
    }
}

static inline void stack_cp_clear(beam_proc_t *proc, uint32_t idx) {
    if (idx < BEAM_PROC_STACK_WORDS) {
        proc->stack_is_cp[idx / 64U] &= ~(1ULL << (idx % 64U));
    }
}

static inline int stack_cp_get(const beam_proc_t *proc, uint32_t idx) {
    if (idx >= BEAM_PROC_STACK_WORDS) {
        return 0;
    }
    return ((proc->stack_is_cp[idx / 64U] >> (idx % 64U)) & 1ULL) != 0ULL;
}

static int gc_evacuate_term(beam_vm_t *vm, const beam_proc_t *proc, uint32_t old_top,
                            beam_term_t t, uint32_t *to_top, uint32_t *wq_tail,
                            beam_term_t *out) {
    uint64_t tag = beam_term_tag(t);
    if (tag <= BEAM_TT_REF) {
        *out = t;
        return BEAM_OK;
    }
    uint32_t off = beam_boxed_off(t);
    if (off >= old_top) {
        return BEAM_ERR_OVERFLOW;
    }
    if (vm->gc_fwd[off] >= 0) {
        *out = beam_make_boxed(tag, (uint32_t)vm->gc_fwd[off]);
        return BEAM_OK;
    }
    if (tag == BEAM_TT_TUPLE) {
        uint64_t hdr = proc->heap[off];
        if (beam_is_fun_hdr(hdr)) {
            uint32_t nfree = (uint32_t)(hdr & 0xFFFFFFFFULL);
            if (nfree > BEAM_FUN_MAX_FREE || 3U + nfree > old_top - off) {
                return BEAM_ERR_OVERFLOW;
            }
            uint32_t need = 3U + nfree;
            if (proc->heap_cap - *to_top < need || *wq_tail >= proc->heap_cap) {
                return BEAM_ERR_HEAP_FULL;
            }
            uint32_t d_off = *to_top;
            *to_top += need;
            for (uint32_t i = 0; i < need; i++) {
                vm->gc_to[d_off + i] = proc->heap[off + i];
            }
            vm->gc_fwd[off] = (int16_t)d_off;
            vm->gc_wq_off[*wq_tail] = (uint16_t)d_off;
            vm->gc_wq_tag[*wq_tail] = (uint8_t)BEAM_TT_TUPLE;
            (*wq_tail)++;
            *out = beam_make_boxed(BEAM_TT_TUPLE, d_off);
            return BEAM_OK;
        }
        if (beam_is_ms_hdr(hdr)) {
            if (4U > old_top - off) {
                return BEAM_ERR_OVERFLOW;
            }
            if (proc->heap_cap - *to_top < 4U || *wq_tail >= proc->heap_cap) {
                return BEAM_ERR_HEAP_FULL;
            }
            uint32_t d_off = *to_top;
            *to_top += 4U;
            for (uint32_t i = 0; i < 4U; i++) {
                vm->gc_to[d_off + i] = proc->heap[off + i];
            }
            vm->gc_fwd[off] = (int16_t)d_off;
            vm->gc_wq_off[*wq_tail] = (uint16_t)d_off;
            vm->gc_wq_tag[*wq_tail] = (uint8_t)BEAM_TT_TUPLE;
            (*wq_tail)++;
            *out = beam_make_boxed(BEAM_TT_TUPLE, d_off);
            return BEAM_OK;
        }
        if (beam_is_map_hdr(hdr)) {
            uint32_t cnt = (uint32_t)(hdr & 0xFFFFFFFFULL);
            if (cnt > BEAM_MAP_MAX_PAIRS || 1U + 2U * cnt > old_top - off) {
                return BEAM_ERR_OVERFLOW;
            }
            uint32_t need = 1U + 2U * cnt;
            if (proc->heap_cap - *to_top < need || *wq_tail >= proc->heap_cap) {
                return BEAM_ERR_HEAP_FULL;
            }
            uint32_t d_off = *to_top;
            *to_top += need;
            for (uint32_t i = 0; i < need; i++) {
                vm->gc_to[d_off + i] = proc->heap[off + i];
            }
            vm->gc_fwd[off] = (int16_t)d_off;
            vm->gc_wq_off[*wq_tail] = (uint16_t)d_off;
            vm->gc_wq_tag[*wq_tail] = (uint8_t)BEAM_TT_TUPLE;
            (*wq_tail)++;
            *out = beam_make_boxed(BEAM_TT_TUPLE, d_off);
            return BEAM_OK;
        }
        uint64_t ar = hdr;
        if (ar > old_top - off - 1U) {
            return BEAM_ERR_OVERFLOW;
        }
        uint32_t need = (uint32_t)(ar + 1U);
        if (proc->heap_cap - *to_top < need || *wq_tail >= proc->heap_cap) {
            return BEAM_ERR_HEAP_FULL;
        }
        uint32_t d_off = *to_top;
        *to_top += need;
        vm->gc_to[d_off] = ar;
        for (uint64_t i = 0; i < ar; i++) {
            vm->gc_to[d_off + 1U + i] = proc->heap[off + 1U + i];
        }
        vm->gc_fwd[off] = (int16_t)d_off;
        vm->gc_wq_off[*wq_tail] = (uint16_t)d_off;
        vm->gc_wq_tag[*wq_tail] = (uint8_t)BEAM_TT_TUPLE;
        (*wq_tail)++;
        *out = beam_make_boxed(BEAM_TT_TUPLE, d_off);
        return BEAM_OK;
    }
    if (tag == BEAM_TT_LIST) {
        if (old_top - off < 2U) {
            return BEAM_ERR_OVERFLOW;
        }
        if (proc->heap_cap - *to_top < 2U || *wq_tail >= proc->heap_cap) {
            return BEAM_ERR_HEAP_FULL;
        }
        uint32_t d_off = *to_top;
        *to_top += 2U;
        vm->gc_to[d_off] = proc->heap[off];
        vm->gc_to[d_off + 1U] = proc->heap[off + 1U];
        vm->gc_fwd[off] = (int16_t)d_off;
        vm->gc_wq_off[*wq_tail] = (uint16_t)d_off;
        vm->gc_wq_tag[*wq_tail] = (uint8_t)BEAM_TT_LIST;
        (*wq_tail)++;
        *out = beam_make_boxed(BEAM_TT_LIST, d_off);
        return BEAM_OK;
    }
    if (tag == BEAM_TT_BIN) {
        uint64_t blen = proc->heap[off];
        uint64_t words = (blen + 7ULL) / 8ULL;
        if (words > old_top - off - 1U) {
            return BEAM_ERR_OVERFLOW;
        }
        uint32_t need = (uint32_t)(words + 1U);
        if (proc->heap_cap - *to_top < need) {
            return BEAM_ERR_HEAP_FULL;
        }
        uint32_t d_off = *to_top;
        *to_top += need;
        vm->gc_to[d_off] = blen;
        for (uint64_t i = 0; i < words; i++) {
            vm->gc_to[d_off + 1U + i] = proc->heap[off + 1U + i];
        }
        vm->gc_fwd[off] = (int16_t)d_off;
        *out = beam_make_boxed(BEAM_TT_BIN, d_off);
        return BEAM_OK;
    }
    return BEAM_ERR_BAD_OPERAND;
}

/* Bounded stop-the-copy GC strictly scoped to a single process's private heap.
 * Zero cross-process pointer tracing; zero C recursion; preserves DAG sharing.
 */
static int gc_collect_proc(beam_vm_t *vm, beam_proc_t *proc, uint32_t live_x) {
    uint32_t old_top = proc->heap_top;
    if (old_top > BEAM_MAX_PROC_HEAP_WORDS || proc->heap_cap > BEAM_MAX_PROC_HEAP_WORDS) {
        return BEAM_ERR_OVERFLOW;
    }
    if (live_x > BEAM_NUM_X_REGS) {
        live_x = BEAM_NUM_X_REGS;
    }
    for (uint32_t i = live_x; i < BEAM_NUM_X_REGS; i++) {
        proc->x[i] = BEAM_TERM_NIL;
    }
    if (old_top == 0U) {
        return BEAM_OK;
    }
    for (uint32_t i = 0; i < old_top; i++) {
        vm->gc_fwd[i] = -1;
    }

    uint32_t to_top = 0U;
    uint32_t wq_head = 0U;
    uint32_t wq_tail = 0U;

    /* Root set 1: live X registers. */
    for (uint32_t i = 0; i < live_x; i++) {
        beam_term_t moved = BEAM_TERM_NIL;
        int rc = gc_evacuate_term(vm, proc, old_top, proc->x[i], &to_top, &wq_tail, &moved);
        if (rc != BEAM_OK) {
            return rc;
        }
        proc->x[i] = moved;
    }

    /* Root set 2: live Y stack slots (strictly skipping saved CP slots). */
    for (uint32_t i = 0; i < proc->stack_top; i++) {
        if (stack_cp_get(proc, i)) {
            continue;
        }
        beam_term_t moved = BEAM_TERM_NIL;
        int rc = gc_evacuate_term(vm, proc, old_top, proc->stack[i], &to_top, &wq_tail, &moved);
        if (rc != BEAM_OK) {
            return rc;
        }
        proc->stack[i] = moved;
    }

    /* Iterative Cheney scan over evacuated tuples & cons cells. */
    while (wq_head < wq_tail) {
        uint32_t d_off = vm->gc_wq_off[wq_head];
        uint8_t tag = vm->gc_wq_tag[wq_head];
        wq_head++;
        if (tag == BEAM_TT_TUPLE) {
            uint64_t hdr = vm->gc_to[d_off];
            if (beam_is_fun_hdr(hdr)) {
                uint32_t nfree = (uint32_t)(hdr & 0xFFFFFFFFULL);
                for (uint32_t j = 0; j < nfree; j++) {
                    beam_term_t moved = BEAM_TERM_NIL;
                    int rc = gc_evacuate_term(vm, proc, old_top, vm->gc_to[d_off + 3U + j],
                                              &to_top, &wq_tail, &moved);
                    if (rc != BEAM_OK) {
                        return rc;
                    }
                    vm->gc_to[d_off + 3U + j] = moved;
                }
            } else if (beam_is_ms_hdr(hdr)) {
                beam_term_t moved = BEAM_TERM_NIL;
                int rc = gc_evacuate_term(vm, proc, old_top, vm->gc_to[d_off + 1U],
                                          &to_top, &wq_tail, &moved);
                if (rc != BEAM_OK) {
                    return rc;
                }
                vm->gc_to[d_off + 1U] = moved;
            } else if (beam_is_map_hdr(hdr)) {
                uint32_t cnt = (uint32_t)(hdr & 0xFFFFFFFFULL);
                for (uint32_t j = 0; j < 2U * cnt; j++) {
                    beam_term_t moved = BEAM_TERM_NIL;
                    int rc = gc_evacuate_term(vm, proc, old_top, vm->gc_to[d_off + 1U + j],
                                              &to_top, &wq_tail, &moved);
                    if (rc != BEAM_OK) {
                        return rc;
                    }
                    vm->gc_to[d_off + 1U + j] = moved;
                }
            } else {
                uint64_t ar = hdr;
                for (uint64_t j = 0; j < ar; j++) {
                    beam_term_t moved = BEAM_TERM_NIL;
                    int rc = gc_evacuate_term(vm, proc, old_top, vm->gc_to[d_off + 1U + j],
                                              &to_top, &wq_tail, &moved);
                    if (rc != BEAM_OK) {
                        return rc;
                    }
                    vm->gc_to[d_off + 1U + j] = moved;
                }
            }
        } else if (tag == BEAM_TT_LIST) {
            beam_term_t hd = BEAM_TERM_NIL;
            beam_term_t tl = BEAM_TERM_NIL;
            int rc = gc_evacuate_term(vm, proc, old_top, vm->gc_to[d_off],
                                      &to_top, &wq_tail, &hd);
            if (rc != BEAM_OK) {
                return rc;
            }
            rc = gc_evacuate_term(vm, proc, old_top, vm->gc_to[d_off + 1U],
                                  &to_top, &wq_tail, &tl);
            if (rc != BEAM_OK) {
                return rc;
            }
            vm->gc_to[d_off] = hd;
            vm->gc_to[d_off + 1U] = tl;
        }
    }

    /* Copy compacted live objects back into the process's private heap & wipe tail. */
    for (uint32_t i = 0; i < to_top; i++) {
        proc->heap[i] = vm->gc_to[i];
    }
    for (uint32_t i = to_top; i < old_top; i++) {
        proc->heap[i] = 0ULL;
    }
    proc->heap_top = to_top;
    vm->stats.gc_runs++;
    if (old_top > to_top) {
        vm->stats.gc_words_reclaimed += (uint64_t)(old_top - to_top);
    }
    return BEAM_OK;
}

typedef struct trace_mfa {
    uint32_t mod_atom;
    uint32_t fun_atom;
    uint32_t arity;
} trace_mfa_t;

static int lookup_mfa(const beam_vm_t *vm, uint32_t mod_idx, uint32_t pc, trace_mfa_t *out) {
    if (mod_idx == BEAM_HOF_MOD_ID) {
        if (pc == BEAM_HOF_MAP_STEP) {
            out->mod_atom = vm->a_lists;
            out->fun_atom = vm->a_map;
            out->arity = 2U;
            return 1;
        }
        if (pc == BEAM_HOF_FILTER_STEP) {
            out->mod_atom = vm->a_lists;
            out->fun_atom = vm->a_filter;
            out->arity = 2U;
            return 1;
        }
        if (pc == BEAM_HOF_FOLDL_STEP) {
            out->mod_atom = vm->a_lists;
            out->fun_atom = vm->a_foldl;
            out->arity = 3U;
            return 1;
        }
        if (pc == BEAM_HOF_FOLDR_STEP) {
            out->mod_atom = vm->a_lists;
            out->fun_atom = vm->a_foldr;
            out->arity = 3U;
            return 1;
        }
        if (pc == BEAM_HOF_ANY_STEP) {
            out->mod_atom = vm->a_lists;
            out->fun_atom = vm->a_any;
            out->arity = 2U;
            return 1;
        }
        if (pc == BEAM_HOF_ALL_STEP) {
            out->mod_atom = vm->a_lists;
            out->fun_atom = vm->a_all;
            out->arity = 2U;
            return 1;
        }
        if (pc == BEAM_HOF_FOREACH_STEP) {
            out->mod_atom = vm->a_lists;
            out->fun_atom = vm->a_foreach;
            out->arity = 2U;
            return 1;
        }
        if (pc == BEAM_HOF_MAPS_FOLD_STEP) {
            out->mod_atom = vm->a_maps;
            out->fun_atom = vm->a_fold;
            out->arity = 3U;
            return 1;
        }
        if (pc == BEAM_HOF_MAPS_MAP_STEP) {
            out->mod_atom = vm->a_maps;
            out->fun_atom = vm->a_map;
            out->arity = 2U;
            return 1;
        }
        if (pc == BEAM_HOF_MAPS_FILTER_STEP) {
            out->mod_atom = vm->a_maps;
            out->fun_atom = vm->a_filter;
            out->arity = 2U;
            return 1;
        }
        if (pc == BEAM_HOF_FLATMAP_STEP) {
            out->mod_atom = vm->a_lists;
            out->fun_atom = vm->a_flatmap;
            out->arity = 2U;
            return 1;
        }
        if (pc == BEAM_HOF_PARTITION_STEP) {
            out->mod_atom = vm->a_lists;
            out->fun_atom = vm->a_partition;
            out->arity = 2U;
            return 1;
        }
        if (pc == BEAM_HOF_MAPS_FOREACH_STEP) {
            out->mod_atom = vm->a_maps;
            out->fun_atom = vm->a_foreach;
            out->arity = 2U;
            return 1;
        }
        if (pc == BEAM_HOF_MAPS_FILTERMAP_STEP) {
            out->mod_atom = vm->a_maps;
            out->fun_atom = vm->a_filtermap;
            out->arity = 2U;
            return 1;
        }
        if (pc == BEAM_HOF_TAKEWHILE_STEP) {
            out->mod_atom = vm->a_lists;
            out->fun_atom = vm->a_takewhile;
            out->arity = 2U;
            return 1;
        }
        if (pc == BEAM_HOF_DROPWHILE_STEP) {
            out->mod_atom = vm->a_lists;
            out->fun_atom = vm->a_dropwhile;
            out->arity = 2U;
            return 1;
        }
        if (pc == BEAM_HOF_MAPS_MERGE_WITH_STEP) {
            out->mod_atom = vm->a_maps;
            out->fun_atom = vm->a_merge_with;
            out->arity = 3U;
            return 1;
        }
        if (pc == BEAM_HOF_MAPS_INTERSECT_WITH_STEP) {
            out->mod_atom = vm->a_maps;
            out->fun_atom = vm->a_intersect_with;
            out->arity = 3U;
            return 1;
        }
        return 0;
    }
    if (mod_idx >= vm->module_count || !vm->modules[mod_idx].loaded) {
        return 0;
    }
    const beam_module_t *mod = &vm->modules[mod_idx];
    const beam_func_entry_t *best = NULL;
    for (uint32_t i = 0; i < mod->func_count; i++) {
        if (mod->funcs[i].start_off <= pc) {
            if (best == NULL || mod->funcs[i].start_off >= best->start_off) {
                best = &mod->funcs[i];
            }
        }
    }
    if (best == NULL) {
        return 0;
    }
    out->mod_atom = mod->global_atoms[best->mod_atom];
    out->fun_atom = mod->global_atoms[best->fun_atom];
    out->arity = best->arity;
    return 1;
}

static int build_crash_reason_term(const beam_vm_t *vm, const beam_proc_t *proc,
                                   uint32_t reason_atom, int has_detail,
                                   beam_term_t detail_term,
                                   const beam_term_t *detail_heap, uint32_t detail_len,
                                   const trace_mfa_t *top_override,
                                   beam_term_t out_buf[BEAM_MSG_MAX_WORDS],
                                   uint32_t *out_words, beam_term_t *out_reason) {
    trace_mfa_t frames[BEAM_MAX_TRACE_DEPTH];
    uint32_t nframes = 0U;

    /* Frame 0: crashing function (explicit func_info operands if provided). */
    if (top_override != NULL) {
        frames[nframes++] = *top_override;
    } else if (lookup_mfa(vm, proc->mod_idx, proc->pc, &frames[nframes])) {
        nframes++;
    }

    /* Frame 1: immediate caller from cp_mod/cp_pc. */
    if (nframes < BEAM_MAX_TRACE_DEPTH && proc->cp_pc != BEAM_CP_SENTINEL) {
        trace_mfa_t caller;
        if (lookup_mfa(vm, proc->cp_mod, proc->cp_pc, &caller)) {
            if (nframes == 0U ||
                frames[nframes - 1U].mod_atom != caller.mod_atom ||
                frames[nframes - 1U].fun_atom != caller.fun_atom ||
                frames[nframes - 1U].arity != caller.arity) {
                frames[nframes++] = caller;
            }
        }
    }

    /* Frames 2+: walk saved CP slots downward on stack[]. */
    for (int32_t i = (int32_t)proc->stack_top - 1;
         i >= 0 && nframes < BEAM_MAX_TRACE_DEPTH; i--) {
        if (!stack_cp_get(proc, (uint32_t)i)) {
            continue;
        }
        uint64_t saved = proc->stack[(uint32_t)i];
        uint32_t c_mod = (uint32_t)(saved >> 32);
        uint32_t c_pc = (uint32_t)(saved & 0xFFFFFFFFULL);
        if (c_pc == BEAM_CP_SENTINEL) {
            break;
        }
        trace_mfa_t caller;
        if (lookup_mfa(vm, c_mod, c_pc, &caller)) {
            if (nframes == 0U ||
                frames[nframes - 1U].mod_atom != caller.mod_atom ||
                frames[nframes - 1U].fun_atom != caller.fun_atom ||
                frames[nframes - 1U].arity != caller.arity) {
                frames[nframes++] = caller;
            }
        }
    }

    /* Reserve 6 words so outer {'DOWN', Ref, process, Pid, Reason} always fits. */
    uint32_t cap = BEAM_MSG_MAX_WORDS - 6U;
    uint32_t top = 0U;
    beam_term_t reason_term = beam_make_atom(reason_atom);

    if (has_detail) {
        /* Reserve 3 words for outer pair, 3 words for {Tag, Detail}, and
         * 6 words for frame 0 (when present) so the top MFA is never dropped. */
        uint32_t reserve = 6U + ((nframes > 0U) ? 6U : 0U);
        uint32_t detail_cap = (cap > reserve) ? (cap - reserve) : 0U;
        beam_term_t copied_detail = detail_term;
        int ok_detail = 1;
        if (beam_term_tag(detail_term) > BEAM_TT_REF) {
            if (detail_heap == NULL || detail_len == 0U ||
                term_copy(detail_heap, detail_len, detail_term,
                          out_buf, detail_cap, &top, &copied_detail, 0U) != BEAM_OK) {
                ok_detail = 0;
                top = 0U;
            }
        }
        if (ok_detail) {
            beam_term_t rpair[2] = { beam_make_atom(reason_atom), copied_detail };
            if (buf_alloc_tuple(out_buf, cap, &top, 2U, rpair, &reason_term) != BEAM_OK) {
                reason_term = beam_make_atom(reason_atom);
                top = 0U;
            }
        }
    }

    /* Keep innermost frames (starting at frame 0) within remaining buffer budget. */
    uint32_t fit_frames = nframes;
    while (fit_frames > 0U && top + 3U + fit_frames * 6U > cap) {
        fit_frames--;
    }
    beam_term_t stack_list = BEAM_TERM_NIL;
    for (int32_t i = (int32_t)fit_frames - 1; i >= 0; i--) {
        beam_term_t mfa_elems[3] = {
            beam_make_atom(frames[i].mod_atom),
            beam_make_atom(frames[i].fun_atom),
            beam_make_int((int64_t)frames[i].arity)
        };
        beam_term_t mfa_tup = BEAM_TERM_NIL;
        if (buf_alloc_tuple(out_buf, cap, &top, 3U, mfa_elems, &mfa_tup) != BEAM_OK) {
            break;
        }
        beam_term_t cell = BEAM_TERM_NIL;
        if (buf_alloc_cons(out_buf, cap, &top, mfa_tup, stack_list, &cell) != BEAM_OK) {
            break;
        }
        stack_list = cell;
    }

    beam_term_t pair[2] = { reason_term, stack_list };
    if (buf_alloc_tuple(out_buf, cap, &top, 2U, pair, out_reason) != BEAM_OK) {
        *out_reason = beam_make_atom(reason_atom);
        *out_words = 0U;
        return BEAM_OK;
    }
    *out_words = top;
    return BEAM_OK;
}

static void send_down_msg(beam_vm_t *vm, beam_proc_t *watcher, uint64_t ref_id,
                          beam_term_t target_pid, beam_term_t reason,
                          const beam_term_t *reason_heap, uint32_t reason_words) {
    beam_term_t tmp[BEAM_MSG_MAX_WORDS];
    uint32_t top = 0;
    beam_term_t copied_reason = reason;
    if (beam_term_tag(reason) > BEAM_TT_REF && reason_heap != NULL && reason_words > 0U) {
        if (term_copy(reason_heap, reason_words, reason,
                      tmp, BEAM_MSG_MAX_WORDS, &top, &copied_reason, 0U) != BEAM_OK) {
            copied_reason = beam_make_atom(vm->a_error);
            top = 0U;
        }
    }
    beam_term_t elems[5] = {
        beam_make_atom(vm->a_DOWN),
        beam_make_ref(ref_id),
        beam_make_atom(vm->a_process),
        target_pid,
        copied_reason
    };
    beam_term_t msg = BEAM_TERM_NIL;
    if (buf_alloc_tuple(tmp, BEAM_MSG_MAX_WORDS, &top, 5U, elems, &msg) == BEAM_OK) {
        if (enqueue_msg(vm, watcher, msg, tmp, top) == BEAM_OK) {
            vm->stats.down_messages++;
        }
    }
}

static void send_exit_msg(beam_vm_t *vm, beam_proc_t *target,
                          beam_term_t from_pid, beam_term_t reason,
                          const beam_term_t *reason_heap, uint32_t reason_words) {
    beam_term_t tmp[BEAM_MSG_MAX_WORDS];
    uint32_t top = 0;
    beam_term_t copied_reason = reason;
    if (beam_term_tag(reason) > BEAM_TT_REF && reason_heap != NULL && reason_words > 0U) {
        if (term_copy(reason_heap, reason_words, reason,
                      tmp, BEAM_MSG_MAX_WORDS, &top, &copied_reason, 0U) != BEAM_OK) {
            copied_reason = beam_make_atom(vm->a_error);
            top = 0U;
        }
    }
    beam_term_t elems[3] = {
        beam_make_atom(vm->a_EXIT),
        from_pid,
        copied_reason
    };
    beam_term_t msg = BEAM_TERM_NIL;
    if (buf_alloc_tuple(tmp, BEAM_MSG_MAX_WORDS, &top, 3U, elems, &msg) == BEAM_OK) {
        if (enqueue_msg(vm, target, msg, tmp, top) == BEAM_OK) {
            vm->stats.exit_signals++;
        }
    }
}

static void add_monitor(beam_vm_t *vm, beam_proc_t *watcher,
                        beam_term_t target_pid, uint64_t *out_ref) {
    uint64_t ref_id = vm->next_ref++;
    *out_ref = ref_id;

    beam_proc_t *target = lookup_live_pid(vm, target_pid);
    if (target == NULL) {
        send_down_msg(vm, watcher, ref_id, target_pid,
                      beam_make_atom(vm->a_noproc), NULL, 0U);
        return;
    }
    for (uint32_t i = 0; i < BEAM_MAX_MONITORS; i++) {
        if (!vm->monitors[i].used) {
            vm->monitors[i].used = 1U;
            vm->monitors[i].ref_id = ref_id;
            vm->monitors[i].watcher_slot = watcher->slot;
            vm->monitors[i].watcher_gen = watcher->gen;
            vm->monitors[i].target_slot = target->slot;
            vm->monitors[i].target_gen = target->gen;
            return;
        }
    }
}

/* Remove the first matching {'DOWN', Ref, process, _, _} message from proc's mailbox.
 * Keeps mb_head, mb_tail, mb_save, and mb_count consistent. Returns 1 if flushed. */
static int demonitor_flush_down(const beam_vm_t *vm, beam_proc_t *proc,
                                beam_term_t ref_term) {
    beam_term_t down_atom = beam_make_atom(vm->a_DOWN);
    beam_term_t proc_atom = beam_make_atom(vm->a_process);
    int8_t idx = proc->mb_head;
    uint32_t steps = 0U;
    while (idx >= 0 && idx < (int8_t)BEAM_MAILBOX_SLOTS && steps < BEAM_MAILBOX_SLOTS) {
        steps++;
        beam_mb_slot_t *s = &proc->mb_slots[idx];
        int8_t next = s->next;
        if (s->used) {
            uint32_t ar = 0U;
            if (beam_buf_tuple_arity(s->data, s->words_used, s->root, &ar) == BEAM_OK &&
                ar == 5U) {
                beam_term_t e0 = BEAM_TERM_NIL, e1 = BEAM_TERM_NIL, e2 = BEAM_TERM_NIL;
                if (beam_buf_tuple_elem(s->data, s->words_used, s->root, 0U, &e0) == BEAM_OK &&
                    beam_buf_tuple_elem(s->data, s->words_used, s->root, 1U, &e1) == BEAM_OK &&
                    beam_buf_tuple_elem(s->data, s->words_used, s->root, 2U, &e2) == BEAM_OK &&
                    e0 == down_atom && e1 == ref_term && e2 == proc_atom) {
                    if (proc->mb_save == idx) {
                        proc->mb_save = s->next;
                    }
                    if (s->prev >= 0) {
                        proc->mb_slots[s->prev].next = s->next;
                    } else {
                        proc->mb_head = s->next;
                    }
                    if (s->next >= 0) {
                        proc->mb_slots[s->next].prev = s->prev;
                    } else {
                        proc->mb_tail = s->prev;
                    }
                    s->used = 0U;
                    s->words_used = 0U;
                    s->prev = -1;
                    s->next = -1;
                    if (proc->mb_count > 0U) {
                        proc->mb_count--;
                    }
                    return 1;
                }
            }
        }
        idx = next;
    }
    return 0;
}

static void save_exit_reason(beam_proc_t *proc, beam_term_t reason,
                             const beam_term_t *reason_heap, uint32_t reason_words) {
    if (beam_term_tag(reason) > BEAM_TT_REF && reason_heap != NULL && reason_words > 0U) {
        uint32_t rtop = 0U;
        beam_term_t rcopy = BEAM_TERM_NIL;
        if (term_copy(reason_heap, reason_words, reason,
                      proc->exit_reason_buf, BEAM_MSG_MAX_WORDS, &rtop, &rcopy, 0U) == BEAM_OK) {
            proc->exit_reason = rcopy;
            proc->exit_reason_words = rtop;
            return;
        }
    }
    proc->exit_reason = reason;
    proc->exit_reason_words = 0U;
}

static void terminate_proc_reason(beam_vm_t *vm, beam_proc_t *proc, beam_term_t reason,
                                  const beam_term_t *reason_heap, uint32_t reason_words,
                                  beam_term_t result_term, int has_result,
                                  uint32_t root_slot, uint32_t root_gen) {
    typedef struct exit_evt {
        uint32_t slot;
        uint32_t gen;
        beam_term_t reason;
    } exit_evt_t;

    exit_evt_t q[BEAM_MAX_PROCS];
    uint32_t qh = 0, qt = 0;

    if (proc->state == BEAM_PROC_EXITED) {
        return;
    }
    /* Snapshot boxed exit reason into a local buffer so freeing proc never dangles it. */
    beam_term_t local_reason_buf[BEAM_MSG_MAX_WORDS];
    uint32_t local_reason_words = 0U;
    beam_term_t local_reason = reason;
    if (beam_term_tag(reason) > BEAM_TT_REF && reason_heap != NULL && reason_words > 0U) {
        if (term_copy(reason_heap, reason_words, reason,
                      local_reason_buf, BEAM_MSG_MAX_WORDS,
                      &local_reason_words, &local_reason, 0U) != BEAM_OK) {
            local_reason = beam_make_atom(vm->a_error);
            local_reason_words = 0U;
        }
    }

    proc->state = BEAM_PROC_EXITED;
    save_exit_reason(proc, local_reason, local_reason_buf, local_reason_words);
    if (has_result) {
        uint32_t top = 0;
        beam_term_t copied = BEAM_TERM_NIL;
        if (term_copy(proc->heap, proc->heap_top, result_term,
                      proc->result_buf, BEAM_MSG_MAX_WORDS, &top, &copied, 0U) == BEAM_OK) {
            proc->result_term = copied;
            proc->result_words = top;
        } else {
            proc->result_term = BEAM_TERM_NIL;
            proc->result_words = 0U;
        }
    } else {
        proc->result_term = BEAM_TERM_NIL;
        proc->result_words = 0U;
    }
    q[qt].slot = proc->slot;
    q[qt].gen = proc->gen;
    q[qt].reason = local_reason;
    qt++;

    beam_term_t normal = beam_make_atom(vm->a_normal);

    while (qh < qt) {
        exit_evt_t ev = q[qh++];
        beam_term_t dead_pid = beam_make_pid(ev.slot, ev.gen);

        /* Notify & remove links. */
        for (uint32_t i = 0; i < BEAM_MAX_LINKS; i++) {
            beam_link_t *l = &vm->links[i];
            if (!l->used) {
                continue;
            }
            uint32_t p_slot = 0, p_gen = 0;
            if (l->a_slot == ev.slot && l->a_gen == ev.gen) {
                p_slot = l->b_slot;
                p_gen = l->b_gen;
            } else if (l->b_slot == ev.slot && l->b_gen == ev.gen) {
                p_slot = l->a_slot;
                p_gen = l->a_gen;
            } else {
                continue;
            }
            l->used = 0U;
            beam_proc_t *peer = lookup_live_proc(vm, p_slot, p_gen);
            if (peer == NULL) {
                continue;
            }
            if (peer->trap_exit) {
                send_exit_msg(vm, peer, dead_pid, ev.reason,
                              local_reason_buf, local_reason_words);
            } else if (ev.reason != normal) {
                peer->state = BEAM_PROC_EXITED;
                save_exit_reason(peer, ev.reason, local_reason_buf, local_reason_words);
                peer->result_term = BEAM_TERM_NIL;
                peer->result_words = 0U;
                vm->stats.exit_signals++;
                if (qt < BEAM_MAX_PROCS) {
                    q[qt].slot = p_slot;
                    q[qt].gen = p_gen;
                    q[qt].reason = ev.reason;
                    qt++;
                }
            }
        }

        /* Notify & remove monitors targeting dead process. */
        for (uint32_t i = 0; i < BEAM_MAX_MONITORS; i++) {
            beam_monitor_t *m = &vm->monitors[i];
            if (!m->used) {
                continue;
            }
            if (m->watcher_slot == ev.slot && m->watcher_gen == ev.gen) {
                m->used = 0U;
                continue;
            }
            if (m->target_slot == ev.slot && m->target_gen == ev.gen) {
                uint64_t ref_id = m->ref_id;
                uint32_t w_slot = m->watcher_slot;
                uint32_t w_gen = m->watcher_gen;
                m->used = 0U;
                beam_proc_t *watcher = lookup_live_proc(vm, w_slot, w_gen);
                if (watcher != NULL) {
                    send_down_msg(vm, watcher, ref_id, dead_pid, ev.reason,
                                  local_reason_buf, local_reason_words);
                }
            }
        }

        /* Reclaim non-root exited process arena immediately for respawn loops.
         * Shrink an exited root process back to base 3 pages while preserving
         * exit_reason_buf / result_buf for beam_vm_run / beam_vm_copy_exit_reason. */
        if (!(ev.slot == root_slot && ev.gen == root_gen)) {
            free_proc_slot(vm, ev.slot);
        } else if (vm->procs[ev.slot] != NULL &&
                   vm->procs[ev.slot]->gen == ev.gen &&
                   vm->procs[ev.slot]->arena_pages > BEAM_PROC_ARENA_PAGES) {
            beam_proc_t *rp = vm->procs[ev.slot];
            shrink_proc_arena_to_base(vm, &rp);
        }
    }
}

static void terminate_proc(beam_vm_t *vm, beam_proc_t *proc, beam_term_t reason,
                           beam_term_t result_term, int has_result,
                           uint32_t root_slot, uint32_t root_gen) {
    terminate_proc_reason(vm, proc, reason, proc->heap, proc->heap_top,
                          result_term, has_result, root_slot, root_gen);
}

static void terminate_proc_crash_detail(beam_vm_t *vm, beam_proc_t *proc,
                                        uint32_t reason_atom, int has_detail,
                                        beam_term_t detail_term,
                                        const beam_term_t *detail_heap,
                                        uint32_t detail_len,
                                        const trace_mfa_t *top_override,
                                        uint32_t root_slot, uint32_t root_gen) {
    beam_term_t rbuf[BEAM_MSG_MAX_WORDS];
    uint32_t rwords = 0U;
    beam_term_t reason = beam_make_atom(reason_atom);
    (void)build_crash_reason_term(vm, proc, reason_atom, has_detail, detail_term,
                                  detail_heap, detail_len, top_override,
                                  rbuf, &rwords, &reason);
    terminate_proc_reason(vm, proc, reason, rbuf, rwords,
                          BEAM_TERM_NIL, 0, root_slot, root_gen);
}

static void terminate_proc_crash(beam_vm_t *vm, beam_proc_t *proc, uint32_t reason_atom,
                                 const trace_mfa_t *top_override,
                                 uint32_t root_slot, uint32_t root_gen) {
    terminate_proc_crash_detail(vm, proc, reason_atom, 0, BEAM_TERM_NIL, NULL, 0U,
                                top_override, root_slot, root_gen);
}

static void finish_bif_exit(beam_vm_t *vm, beam_proc_t *proc,
                            beam_term_t reason, int is_crash,
                            int has_detail, beam_term_t detail,
                            uint32_t root_slot, uint32_t root_gen) {
    if (is_crash && beam_term_tag(reason) == BEAM_TT_ATOM) {
        terminate_proc_crash_detail(vm, proc, beam_get_atom(reason),
                                    has_detail, detail,
                                    proc->heap, proc->heap_top,
                                    NULL, root_slot, root_gen);
    } else {
        terminate_proc(vm, proc, reason, BEAM_TERM_NIL, 0, root_slot, root_gen);
    }
}

/* ========================================================================= */
/* Spawn                                                                     */
/* ========================================================================= */

static int spawn_internal(beam_vm_t *vm, uint32_t mod_idx, uint32_t start_label,
                          uint32_t arity, const beam_term_t *args,
                          const beam_term_t *src_heap, uint32_t src_heap_len,
                          beam_proc_t **out_proc) {
    if (mod_idx >= vm->module_count || !vm->modules[mod_idx].loaded) {
        return BEAM_ERR_NO_MODULE;
    }
    const beam_module_t *mod = &vm->modules[mod_idx];
    if (start_label < 1U || start_label > mod->label_count || arity > BEAM_NUM_X_REGS) {
        return BEAM_ERR_BAD_LABEL;
    }
    uint32_t slot = BEAM_MAX_PROCS;
    for (uint32_t i = 0; i < BEAM_MAX_PROCS; i++) {
        if (vm->procs[i] == NULL) {
            slot = i;
            break;
        }
    }
    if (slot == BEAM_MAX_PROCS) {
        return BEAM_ERR_MAX_PROCS;
    }
    if (vm->alloc.alloc_pages == NULL) {
        return BEAM_ERR_NO_MEM;
    }
    beam_proc_t *p = (beam_proc_t *)vm->alloc.alloc_pages(vm->alloc.ctx, BEAM_PROC_ARENA_BYTES);
    if (p == NULL) {
        return BEAM_ERR_NO_MEM;
    }
    beam_zero(p, BEAM_PROC_ARENA_BYTES);
    uint32_t gen = ++vm->proc_gen[slot];
    if (gen == 0U) {
        gen = ++vm->proc_gen[slot];
    }
    p->slot = slot;
    p->gen = gen;
    p->state = BEAM_PROC_RUNNABLE;
    p->mod_idx = mod_idx;
    p->pc = mod->label_off[start_label];
    p->cp_mod = mod_idx;
    p->cp_pc = BEAM_CP_SENTINEL;
    p->arena_pages = BEAM_PROC_ARENA_PAGES;
    p->heap_cap = BEAM_PROC_HEAP_WORDS;
    p->mb_head = -1;
    p->mb_tail = -1;
    p->mb_save = -1;
    for (uint32_t i = 0; i < BEAM_NUM_X_REGS; i++) {
        p->x[i] = BEAM_TERM_NIL;
    }

    for (uint32_t i = 0; i < arity; i++) {
        beam_term_t copied = BEAM_TERM_NIL;
        int rc = term_copy(src_heap, src_heap_len, args[i],
                           p->heap, p->heap_cap, &p->heap_top, &copied, 0U);
        if (rc != BEAM_OK) {
            vm->alloc.free_pages(vm->alloc.ctx, p, BEAM_PROC_ARENA_BYTES);
            return rc;
        }
        p->x[i] = copied;
    }

    vm->procs[slot] = p;
    vm->stats.spawns++;
    if ((uint64_t)p->arena_pages > vm->stats.heap_peak_pages) {
        vm->stats.heap_peak_pages = (uint64_t)p->arena_pages;
    }
    *out_proc = p;
    return BEAM_OK;
}

int beam_vm_spawn(beam_vm_t *vm, uint32_t mod_idx, const char *fun_name,
                  uint32_t arity, const beam_term_t *args, const beam_term_t *src_heap,
                  uint32_t src_heap_len, beam_term_t *out_pid) {
    if (vm == NULL || fun_name == NULL || out_pid == NULL || mod_idx >= vm->module_count) {
        return BEAM_ERR_BAD_ARG;
    }
    uint32_t lbl = 0;
    int rc = beam_module_find_export(&vm->modules[mod_idx], fun_name, arity, &lbl);
    if (rc != BEAM_OK) {
        return rc;
    }
    beam_proc_t *p = NULL;
    rc = spawn_internal(vm, mod_idx, lbl, arity, args, src_heap, src_heap_len, &p);
    if (rc != BEAM_OK) {
        return rc;
    }
    *out_pid = beam_make_pid(p->slot, p->gen);
    return BEAM_OK;
}

/* ========================================================================= */
/* Operand read/write helpers                                                */
/* ========================================================================= */

static uint32_t lit_op_words(const beam_module_t *mod, const beam_operand_t *op) {
    if (op->tag == BEAM_TAG_Z && op->z_subtag == BEAM_Z_LITERAL &&
        op->val >= 0 && (uint32_t)op->val < mod->lit_count) {
        return mod->lit_word_size[(uint32_t)op->val];
    }
    return 0U;
}

static int read_op_view(const beam_module_t *mod, const beam_proc_t *proc,
                        const beam_operand_t *op, beam_term_t *out,
                        const beam_term_t **out_heap, uint32_t *out_heap_len) {
    if (op->tag == BEAM_TAG_Z && op->z_subtag == BEAM_Z_LITERAL) {
        if (op->val < 0 || (uint32_t)op->val >= mod->lit_count) {
            return BEAM_ERR_BAD_OPERAND;
        }
        *out = mod->lit_roots[(uint32_t)op->val];
        *out_heap = mod->lit_heap;
        *out_heap_len = mod->lit_heap_used;
        return BEAM_OK;
    }
    *out_heap = proc->heap;
    *out_heap_len = proc->heap_top;
    switch (op->tag) {
    case BEAM_TAG_I:
    case BEAM_TAG_U:
        *out = beam_make_int(op->val);
        return BEAM_OK;
    case BEAM_TAG_A:
        if (op->val == 0) {
            *out = BEAM_TERM_NIL;
            return BEAM_OK;
        }
        if (op->val < 0 || (uint32_t)op->val > mod->atom_count) {
            return BEAM_ERR_BAD_OPERAND;
        }
        *out = beam_make_atom(mod->global_atoms[(uint32_t)op->val]);
        return BEAM_OK;
    case BEAM_TAG_X:
        if (op->val < 0 || (uint32_t)op->val >= BEAM_NUM_X_REGS) {
            return BEAM_ERR_BAD_OPERAND;
        }
        *out = proc->x[(uint32_t)op->val];
        return BEAM_OK;
    case BEAM_TAG_Y:
        if (op->val < 0 || (uint32_t)op->val >= proc->stack_top) {
            return BEAM_ERR_BAD_OPERAND;
        }
        *out = proc->stack[proc->stack_top - 1U - (uint32_t)op->val];
        return BEAM_OK;
    default:
        return BEAM_ERR_BAD_OPERAND;
    }
}

static int read_op_val(const beam_vm_t *vm, const beam_module_t *mod,
                       beam_proc_t *proc, const beam_operand_t *op,
                       beam_term_t *out) {
    (void)vm;
    if (op->tag == BEAM_TAG_Z && op->z_subtag == BEAM_Z_LITERAL) {
        if (op->val < 0 || (uint32_t)op->val >= mod->lit_count) {
            return BEAM_ERR_BAD_OPERAND;
        }
        uint32_t idx = (uint32_t)op->val;
        return term_copy(mod->lit_heap, mod->lit_heap_used, mod->lit_roots[idx],
                         proc->heap, proc->heap_cap, &proc->heap_top, out, 0U);
    }
    const beam_term_t *unused_h = NULL;
    uint32_t unused_len = 0U;
    return read_op_view(mod, proc, op, out, &unused_h, &unused_len);
}

static int write_op_reg(beam_proc_t *proc, const beam_operand_t *op, beam_term_t val) {
    if (op->tag == BEAM_TAG_X) {
        if (op->val < 0 || (uint32_t)op->val >= BEAM_NUM_X_REGS) {
            return BEAM_ERR_BAD_OPERAND;
        }
        proc->x[(uint32_t)op->val] = val;
        return BEAM_OK;
    }
    if (op->tag == BEAM_TAG_Y) {
        if (op->val < 0 || (uint32_t)op->val >= proc->stack_top) {
            return BEAM_ERR_BAD_OPERAND;
        }
        proc->stack[proc->stack_top - 1U - (uint32_t)op->val] = val;
        return BEAM_OK;
    }
    return BEAM_ERR_BAD_OPERAND;
}

static inline int fetch_op(const beam_module_t *mod, size_t *pos, beam_operand_t *out) {
    return beam_decode_operand(mod->code, mod->code_len, pos, out);
}

static inline int jump_label(const beam_module_t *mod, beam_proc_t *proc, int64_t lbl) {
    if (lbl < 1 || (uint32_t)lbl > mod->label_count ||
        mod->label_off[(uint32_t)lbl] == 0U) {
        return BEAM_ERR_BAD_LABEL;
    }
    proc->pc = mod->label_off[(uint32_t)lbl];
    return BEAM_OK;
}

/* ========================================================================= */
/* BIF & capability-scoped external call dispatch                            */
/* ========================================================================= */

typedef enum bif_status {
    BIF_DONE = 0,
    BIF_TAIL_JUMP = 1,
    BIF_FAIL_EXIT = 2
} bif_status_t;

static int unpack_list_args(const beam_proc_t *proc, beam_term_t list_term,
                            beam_term_t *out_args, uint32_t max_args, uint32_t *out_count) {
    uint32_t n = 0;
    beam_term_t cur = list_term;
    while (cur != BEAM_TERM_NIL) {
        if (beam_term_tag(cur) != BEAM_TT_LIST || n >= max_args) {
            return BEAM_ERR_BAD_ARG;
        }
        uint32_t off = beam_boxed_off(cur);
        if (proc->heap_top - off < 2U) {
            return BEAM_ERR_OVERFLOW;
        }
        out_args[n++] = proc->heap[off];
        cur = proc->heap[off + 1U];
    }
    *out_count = n;
    return BEAM_OK;
}

static inline int ensure_heap_space(beam_vm_t *vm, beam_proc_t **proc_io,
                                    uint32_t need, uint32_t live_x) {
    beam_proc_t *proc = *proc_io;
    if (proc->heap_cap - proc->heap_top >= need) {
        return BEAM_OK;
    }
    int rc = gc_collect_proc(vm, proc, live_x);
    if (rc != BEAM_OK) {
        return rc;
    }
    if (proc->heap_cap - proc->heap_top >= need) {
        return BEAM_OK;
    }
    return grow_proc_arena(vm, proc_io, need);
}

static uint32_t cap_err_atom(const beam_vm_t *vm, int rc) {
    if (rc == -BEAM_CAP_ERR_PERM || rc == -BEAM_CAP_ERR_ACCES) {
        return vm->a_eacces;
    }
    if (rc == -BEAM_CAP_ERR_NOENT) {
        return vm->a_enoent;
    }
    if (rc == -BEAM_CAP_ERR_AGAIN) {
        return vm->a_eagain;
    }
    if (rc == -BEAM_CAP_ERR_NOMEM) {
        return vm->a_enomem;
    }
    if (rc == -BEAM_CAP_ERR_INVAL) {
        return vm->a_einval;
    }
    if (rc == -BEAM_CAP_ERR_NOSYS) {
        return vm->a_enosys;
    }
    if (rc == -BEAM_CAP_ERR_REVOKED) {
        return vm->a_revoked;
    }
    return vm->a_cap_denied;
}

static int cap_err_is_denial(int rc) {
    return rc == -BEAM_CAP_ERR_PERM ||
           rc == -BEAM_CAP_ERR_ACCES ||
           rc == -BEAM_CAP_ERR_REVOKED ||
           rc == -BEAM_CAP_ERR_NOSYS ||
           rc == -1;
}

static bif_status_t cap_make_error(beam_vm_t *vm, beam_proc_t **proc_io,
                                   uint32_t reason_atom, uint32_t live_x,
                                   beam_term_t *out_res,
                                   beam_term_t *out_exit_reason,
                                   int *out_is_crash) {
    beam_term_t elems[2] = {
        beam_make_atom(vm->a_error),
        beam_make_atom(reason_atom)
    };
    int hrc = ensure_heap_space(vm, proc_io, 3U, live_x);
    beam_proc_t *proc = *proc_io;
    if (hrc == BEAM_ERR_HEAP_FULL) {
        vm->stats.heap_limit_kills++;
        *out_exit_reason = beam_make_atom(vm->a_heap_limit);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    if (hrc != BEAM_OK ||
        buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                        2U, elems, out_res) != BEAM_OK) {
        *out_exit_reason = beam_make_atom(vm->a_badarg);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    return BIF_DONE;
}

static int is_printable_log_byte(uint8_t b) {
    return (b >= 0x20U && b <= 0x7EU) || b == 0x09U || b == 0x0AU || b == 0x0DU;
}

/* Flatten binary or printable iodata into dst[0..max_len].
 * Returns:
 *   0  on success (*out_len written)
 *   1  if total length exceeds max_len (too_large)
 *   2  if a byte is non-printable / out of 0..255 (einval)
 *  -1  if term is not valid iodata (badarg)
 */
static int flatten_log_iodata(const beam_term_t *heap, uint32_t heap_len,
                              beam_term_t t, uint8_t *dst, size_t max_len,
                              size_t *out_len, uint32_t depth) {
    if (depth > BEAM_COPY_MAX_DEPTH) {
        return -1;
    }
    uint64_t tag = beam_term_tag(t);
    if (tag == BEAM_TT_NIL) {
        return 0;
    }
    if (tag == BEAM_TT_BIN) {
        const uint8_t *bytes = NULL;
        uint32_t blen = 0U;
        if (beam_buf_bin_bytes(heap, heap_len, t, &bytes, &blen) != BEAM_OK) {
            return -1;
        }
        if ((size_t)blen > max_len - *out_len) {
            return 1;
        }
        for (uint32_t i = 0; i < blen; i++) {
            if (!is_printable_log_byte(bytes[i])) {
                return 2;
            }
            dst[(*out_len)++] = bytes[i];
        }
        return 0;
    }
    if (tag != BEAM_TT_LIST) {
        return -1;
    }
    beam_term_t cur = t;
    uint32_t steps = 0U;
    while (beam_term_tag(cur) == BEAM_TT_LIST) {
        if (++steps > max_len + 1U) {
            return 1;
        }
        beam_term_t hd = BEAM_TERM_NIL, tl = BEAM_TERM_NIL;
        if (beam_buf_list_hd(heap, heap_len, cur, &hd) != BEAM_OK ||
            beam_buf_list_tl(heap, heap_len, cur, &tl) != BEAM_OK) {
            return -1;
        }
        uint64_t htag = beam_term_tag(hd);
        if (htag == BEAM_TT_INT) {
            int64_t ch = beam_get_int(hd);
            if (ch < 0 || ch > 255 || !is_printable_log_byte((uint8_t)ch)) {
                return 2;
            }
            if (*out_len >= max_len) {
                return 1;
            }
            dst[(*out_len)++] = (uint8_t)ch;
        } else if (htag == BEAM_TT_BIN || htag == BEAM_TT_LIST || htag == BEAM_TT_NIL) {
            int rc = flatten_log_iodata(heap, heap_len, hd, dst, max_len, out_len, depth + 1U);
            if (rc != 0) {
                return rc;
            }
        } else {
            return -1;
        }
        cur = tl;
    }
    if (beam_term_tag(cur) == BEAM_TT_NIL) {
        return 0;
    }
    if (beam_term_tag(cur) == BEAM_TT_BIN) {
        return flatten_log_iodata(heap, heap_len, cur, dst, max_len, out_len, depth + 1U);
    }
    return -1;
}

static uint32_t vfs_err_atom(const beam_vm_t *vm, int rc) {
    if (rc == -BEAM_CAP_ERR_PERM || rc == -BEAM_CAP_ERR_ACCES) {
        return vm->a_eperm;
    }
    if (rc == -BEAM_CAP_ERR_NOENT) {
        return vm->a_enoent;
    }
    if (rc == -BEAM_CAP_ERR_BADF) {
        return vm->a_ebadf;
    }
    if (rc == -BEAM_CAP_ERR_NOMEM) {
        return vm->a_enomem;
    }
    if (rc == -BEAM_CAP_ERR_AGAIN) {
        return vm->a_eagain;
    }
    if (rc == -BEAM_CAP_ERR_INVAL) {
        return vm->a_einval;
    }
    if (rc == -BEAM_CAP_ERR_NOSYS) {
        return vm->a_enosys;
    }
    if (rc == -BEAM_CAP_ERR_REVOKED) {
        return vm->a_revoked;
    }
    return vm->a_eperm;
}

/* Flatten arbitrary binary or byte-list iodata (0x00..0xFF) into dst[0..max_len].
 * Returns 0 on success, 1 if length exceeds max_len (enomem/too_large), -1 on badarg.
 */
static int flatten_vfs_iodata(const beam_term_t *heap, uint32_t heap_len,
                              beam_term_t t, uint8_t *dst, size_t max_len,
                              size_t *out_len, uint32_t depth) {
    if (depth > BEAM_COPY_MAX_DEPTH) {
        return -1;
    }
    uint64_t tag = beam_term_tag(t);
    if (tag == BEAM_TT_NIL) {
        return 0;
    }
    if (tag == BEAM_TT_BIN) {
        const uint8_t *bytes = NULL;
        uint32_t blen = 0U;
        if (beam_buf_bin_bytes(heap, heap_len, t, &bytes, &blen) != BEAM_OK) {
            return -1;
        }
        if ((size_t)blen > max_len - *out_len) {
            return 1;
        }
        if (blen > 0U && bytes != NULL) {
            beam_copy(dst + *out_len, bytes, blen);
            *out_len += blen;
        }
        return 0;
    }
    if (tag != BEAM_TT_LIST) {
        return -1;
    }
    beam_term_t cur = t;
    uint32_t steps = 0U;
    while (beam_term_tag(cur) == BEAM_TT_LIST) {
        if (++steps > max_len + 1U) {
            return 1;
        }
        beam_term_t hd = BEAM_TERM_NIL, tl = BEAM_TERM_NIL;
        if (beam_buf_list_hd(heap, heap_len, cur, &hd) != BEAM_OK ||
            beam_buf_list_tl(heap, heap_len, cur, &tl) != BEAM_OK) {
            return -1;
        }
        uint64_t htag = beam_term_tag(hd);
        if (htag == BEAM_TT_INT) {
            int64_t ch = beam_get_int(hd);
            if (ch < 0 || ch > 255) {
                return -1;
            }
            if (*out_len >= max_len) {
                return 1;
            }
            dst[(*out_len)++] = (uint8_t)ch;
        } else if (htag == BEAM_TT_BIN || htag == BEAM_TT_LIST || htag == BEAM_TT_NIL) {
            int rc = flatten_vfs_iodata(heap, heap_len, hd, dst, max_len, out_len, depth + 1U);
            if (rc != 0) {
                return rc;
            }
        } else {
            return -1;
        }
        cur = tl;
    }
    if (beam_term_tag(cur) == BEAM_TT_NIL) {
        return 0;
    }
    if (beam_term_tag(cur) == BEAM_TT_BIN) {
        return flatten_vfs_iodata(heap, heap_len, cur, dst, max_len, out_len, depth + 1U);
    }
    return -1;
}

static int vfs_find_free_slot(const beam_vm_t *vm) {
    for (uint32_t i = 0; i < BEAM_VFS_MAX_OPEN_FDS; i++) {
        if (!vm->vfs_fds[i].used) {
            return (int)i;
        }
    }
    return -1;
}

static int vfs_find_fd_slot(const beam_vm_t *vm, uint64_t handle_id) {
    if (handle_id == 0ULL) {
        return -1;
    }
    for (uint32_t i = 0; i < BEAM_VFS_MAX_OPEN_FDS; i++) {
        if (vm->vfs_fds[i].used && vm->vfs_fds[i].handle_id == handle_id) {
            return (int)i;
        }
    }
    return -1;
}

static bif_status_t cap_make_ok_tuple(beam_vm_t *vm, beam_proc_t **proc_io,
                                      beam_term_t val, uint32_t live_x,
                                      beam_term_t *out_res,
                                      beam_term_t *out_exit_reason,
                                      int *out_is_crash) {
    beam_term_t elems[2] = {
        beam_make_atom(vm->a_ok),
        val
    };
    int hrc = ensure_heap_space(vm, proc_io, 3U, live_x);
    beam_proc_t *proc = *proc_io;
    if (hrc == BEAM_ERR_HEAP_FULL) {
        vm->stats.heap_limit_kills++;
        *out_exit_reason = beam_make_atom(vm->a_heap_limit);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    if (hrc != BEAM_OK ||
        buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                        2U, elems, out_res) != BEAM_OK) {
        *out_exit_reason = beam_make_atom(vm->a_badarg);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    return BIF_DONE;
}

static bif_status_t bif_ensure_heap_saving_args(beam_vm_t *vm, beam_proc_t **proc_io,
                                                 const beam_term_t *args, uint32_t argc,
                                                 beam_term_t *saved_args, uint32_t need,
                                                 uint32_t live_x, int *out_did_gc,
                                                 beam_term_t *out_exit_reason,
                                                 int *out_is_crash) {
    beam_proc_t *proc = *proc_io;
    if (out_did_gc != NULL) {
        *out_did_gc = 0;
    }
    if (proc->heap_cap - proc->heap_top >= need) {
        return BIF_DONE;
    }
    int args_are_x = (args == proc->x);
    int hrc = BEAM_OK;
    if (args_are_x) {
        hrc = ensure_heap_space(vm, proc_io, need, BEAM_NUM_X_REGS);
        proc = *proc_io;
        if (hrc == BEAM_OK) {
            for (uint32_t i = 0; i < argc; i++) {
                saved_args[i] = proc->x[i];
            }
        }
    } else {
        if (proc->stack_top + argc > BEAM_PROC_STACK_WORDS) {
            vm->stats.heap_limit_kills++;
            *out_exit_reason = beam_make_atom(vm->a_heap_limit);
            *out_is_crash = 1;
            return BIF_FAIL_EXIT;
        }
        uint32_t base = proc->stack_top;
        for (uint32_t i = 0; i < argc; i++) {
            proc->stack[base + i] = saved_args[i];
            stack_cp_clear(proc, base + i);
        }
        proc->stack_top = base + argc;
        hrc = ensure_heap_space(vm, proc_io, need, live_x);
        proc = *proc_io;
        for (uint32_t i = 0; i < argc; i++) {
            saved_args[i] = proc->stack[base + i];
            proc->stack[base + i] = BEAM_TERM_NIL;
        }
        proc->stack_top = base;
    }
    if (hrc == BEAM_ERR_HEAP_FULL) {
        vm->stats.heap_limit_kills++;
        *out_exit_reason = beam_make_atom(vm->a_heap_limit);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    if (hrc != BEAM_OK) {
        *out_exit_reason = beam_make_atom(vm->a_badarg);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    if (out_did_gc != NULL) {
        *out_did_gc = 1;
    }
    return BIF_DONE;
}

static int map_find_key_idx(const beam_term_t *heap, uint32_t heap_len,
                            uint32_t off, uint32_t cnt, beam_term_t key) {
    for (uint32_t j = 0; j < cnt; j++) {
        if (term_eq(heap, heap_len, heap[off + 1U + 2U * j],
                    heap, heap_len, key, 0U)) {
            return (int)j;
        }
    }
    return -1;
}

static int map_merge_collect(const beam_term_t *heap, uint32_t heap_len,
                             uint32_t off1, uint32_t cnt1,
                             uint32_t off2, uint32_t cnt2,
                             beam_term_t *merged_k, beam_term_t *merged_v,
                             uint32_t *out_cnt) {
    uint32_t n = 0U;
    for (uint32_t j = 0; j < cnt1; j++) {
        beam_term_t k = heap[off1 + 1U + 2U * j];
        beam_term_t v = heap[off1 + 2U + 2U * j];
        int existing = -1;
        for (uint32_t m = 0; m < n; m++) {
            if (term_eq(heap, heap_len, merged_k[m], heap, heap_len, k, 0U)) {
                existing = (int)m;
                break;
            }
        }
        if (existing >= 0) {
            merged_v[(uint32_t)existing] = v;
        } else {
            if (n >= BEAM_MAP_MAX_PAIRS) {
                return BEAM_ERR_OVERFLOW;
            }
            merged_k[n] = k;
            merged_v[n] = v;
            n++;
        }
    }
    for (uint32_t j = 0; j < cnt2; j++) {
        beam_term_t k = heap[off2 + 1U + 2U * j];
        beam_term_t v = heap[off2 + 2U + 2U * j];
        int existing = -1;
        for (uint32_t m = 0; m < n; m++) {
            if (term_eq(heap, heap_len, merged_k[m], heap, heap_len, k, 0U)) {
                existing = (int)m;
                break;
            }
        }
        if (existing >= 0) {
            merged_v[(uint32_t)existing] = v;
        } else {
            if (n >= BEAM_MAP_MAX_PAIRS) {
                return BEAM_ERR_OVERFLOW;
            }
            merged_k[n] = k;
            merged_v[n] = v;
            n++;
        }
    }
    *out_cnt = n;
    return BEAM_OK;
}

static int map_intersect_collect(const beam_term_t *heap, uint32_t heap_len,
                                 uint32_t off1, uint32_t cnt1,
                                 uint32_t off2, uint32_t cnt2,
                                 beam_term_t *out_k, beam_term_t *out_v,
                                 uint32_t *out_cnt) {
    uint32_t n = 0U;
    for (uint32_t j = 0U; j < cnt1; j++) {
        beam_term_t k = heap[off1 + 1U + 2U * j];
        int idx2 = map_find_key_idx(heap, heap_len, off2, cnt2, k);
        if (idx2 < 0) {
            continue;
        }
        beam_term_t v2 = heap[off2 + 2U + 2U * (uint32_t)idx2];
        int existing = -1;
        for (uint32_t m = 0U; m < n; m++) {
            if (term_eq(heap, heap_len, out_k[m], heap, heap_len, k, 0U)) {
                existing = (int)m;
                break;
            }
        }
        if (existing >= 0) {
            out_v[(uint32_t)existing] = v2;
        } else {
            if (n >= BEAM_MAP_MAX_PAIRS) {
                return BEAM_ERR_OVERFLOW;
            }
            out_k[n] = k;
            out_v[n] = v2;
            n++;
        }
    }
    *out_cnt = n;
    return BEAM_OK;
}

/* Partition keys of two maps for maps:merge_with/3 or maps:intersect_with/3.
 * Returns BEAM_OK or BEAM_ERR_OVERFLOW (merge_with exceeding BEAM_MAP_MAX_PAIRS). */
static int map_combine_plan(const beam_term_t *heap, uint32_t heap_len,
                            uint32_t off1, uint32_t cnt1,
                            uint32_t off2, uint32_t cnt2,
                            int is_merge,
                            beam_term_t *conf_k, beam_term_t *conf_v1, beam_term_t *conf_v2,
                            uint32_t *out_conf_cnt,
                            beam_term_t *fixed_k, beam_term_t *fixed_v,
                            uint32_t *out_fixed_cnt) {
    uint32_t nc = 0U;
    uint32_t nf = 0U;
    for (uint32_t j = 0U; j < cnt1; j++) {
        beam_term_t k = heap[off1 + 1U + 2U * j];
        beam_term_t v1 = heap[off1 + 2U + 2U * j];
        int idx2 = map_find_key_idx(heap, heap_len, off2, cnt2, k);
        if (idx2 >= 0) {
            beam_term_t v2 = heap[off2 + 2U + 2U * (uint32_t)idx2];
            int dup = 0;
            for (uint32_t m = 0U; m < nc; m++) {
                if (term_eq(heap, heap_len, conf_k[m], heap, heap_len, k, 0U)) {
                    conf_v1[m] = v1;
                    conf_v2[m] = v2;
                    dup = 1;
                    break;
                }
            }
            if (!dup) {
                if (nc >= BEAM_MAP_MAX_PAIRS) {
                    return BEAM_ERR_OVERFLOW;
                }
                conf_k[nc] = k;
                conf_v1[nc] = v1;
                conf_v2[nc] = v2;
                nc++;
            }
        } else if (is_merge) {
            int dup = 0;
            for (uint32_t m = 0U; m < nf; m++) {
                if (term_eq(heap, heap_len, fixed_k[m], heap, heap_len, k, 0U)) {
                    fixed_v[m] = v1;
                    dup = 1;
                    break;
                }
            }
            if (!dup) {
                if (nf >= BEAM_MAP_MAX_PAIRS) {
                    return BEAM_ERR_OVERFLOW;
                }
                fixed_k[nf] = k;
                fixed_v[nf] = v1;
                nf++;
            }
        }
    }
    if (is_merge) {
        for (uint32_t j = 0U; j < cnt2; j++) {
            beam_term_t k = heap[off2 + 1U + 2U * j];
            if (map_find_key_idx(heap, heap_len, off1, cnt1, k) >= 0) {
                continue;
            }
            beam_term_t v2 = heap[off2 + 2U + 2U * j];
            int dup = 0;
            for (uint32_t m = 0U; m < nf; m++) {
                if (term_eq(heap, heap_len, fixed_k[m], heap, heap_len, k, 0U)) {
                    fixed_v[m] = v2;
                    dup = 1;
                    break;
                }
            }
            if (!dup) {
                if (nf >= BEAM_MAP_MAX_PAIRS) {
                    return BEAM_ERR_OVERFLOW;
                }
                fixed_k[nf] = k;
                fixed_v[nf] = v2;
                nf++;
            }
        }
        if (nc + nf > BEAM_MAP_MAX_PAIRS) {
            return BEAM_ERR_OVERFLOW;
        }
    }
    *out_conf_cnt = nc;
    *out_fixed_cnt = nf;
    return BEAM_OK;
}

/* Validate proper list of {K, V} 2-tuples and collect distinct pairs (last key wins).
 * Returns BEAM_OK, BEAM_ERR_BAD_ARG (non-list/improper/non-2-tuple), or
 * BEAM_ERR_OVERFLOW (valid proper list exceeding BEAM_MAP_MAX_PAIRS unique keys). */
static int map_from_list_collect(const beam_term_t *heap, uint32_t heap_len,
                                 beam_term_t list,
                                 beam_term_t *out_k, beam_term_t *out_v,
                                 uint32_t *out_cnt) {
    uint32_t n = 0U;
    int overflow = 0;
    uint32_t steps = 0U;
    uint32_t max_steps = (heap_len / 2U) + 1U;
    beam_term_t cur = list;
    while (cur != BEAM_TERM_NIL) {
        if (beam_term_tag(cur) != BEAM_TT_LIST || steps++ >= max_steps) {
            return BEAM_ERR_BAD_ARG;
        }
        beam_term_t hd = BEAM_TERM_NIL;
        beam_term_t tl = BEAM_TERM_NIL;
        if (beam_buf_list_hd(heap, heap_len, cur, &hd) != BEAM_OK ||
            beam_buf_list_tl(heap, heap_len, cur, &tl) != BEAM_OK) {
            return BEAM_ERR_BAD_ARG;
        }
        uint32_t ar = 0U;
        if (beam_buf_tuple_arity(heap, heap_len, hd, &ar) != BEAM_OK || ar != 2U) {
            return BEAM_ERR_BAD_ARG;
        }
        beam_term_t k = BEAM_TERM_NIL;
        beam_term_t v = BEAM_TERM_NIL;
        if (beam_buf_tuple_elem(heap, heap_len, hd, 0U, &k) != BEAM_OK ||
            beam_buf_tuple_elem(heap, heap_len, hd, 1U, &v) != BEAM_OK) {
            return BEAM_ERR_BAD_ARG;
        }
        if (!overflow) {
            int existing = -1;
            for (uint32_t m = 0U; m < n; m++) {
                if (term_eq(heap, heap_len, out_k[m], heap, heap_len, k, 0U)) {
                    existing = (int)m;
                    break;
                }
            }
            if (existing >= 0) {
                out_v[(uint32_t)existing] = v;
            } else if (n >= BEAM_MAP_MAX_PAIRS) {
                overflow = 1;
            } else {
                out_k[n] = k;
                out_v[n] = v;
                n++;
            }
        }
        cur = tl;
    }
    if (overflow) {
        return BEAM_ERR_OVERFLOW;
    }
    *out_cnt = n;
    return BEAM_OK;
}

/* Validate proper list of keys and collect distinct keys paired with `val`
 * (first-seen insertion order, matching maps:from_list/1 and buf_alloc_map).
 * Returns BEAM_OK, BEAM_ERR_BAD_ARG (non-list/improper/cycle), or
 * BEAM_ERR_OVERFLOW (valid proper list exceeding BEAM_MAP_MAX_PAIRS unique keys). */
static int map_from_keys_collect(const beam_term_t *heap, uint32_t heap_len,
                                 beam_term_t list, beam_term_t val,
                                 beam_term_t *out_k, beam_term_t *out_v,
                                 uint32_t *out_cnt) {
    uint32_t n = 0U;
    int overflow = 0;
    uint32_t steps = 0U;
    uint32_t max_steps = (heap_len / 2U) + 1U;
    beam_term_t cur = list;
    while (cur != BEAM_TERM_NIL) {
        if (beam_term_tag(cur) != BEAM_TT_LIST || steps++ >= max_steps) {
            return BEAM_ERR_BAD_ARG;
        }
        beam_term_t hd = BEAM_TERM_NIL;
        beam_term_t tl = BEAM_TERM_NIL;
        if (beam_buf_list_hd(heap, heap_len, cur, &hd) != BEAM_OK ||
            beam_buf_list_tl(heap, heap_len, cur, &tl) != BEAM_OK) {
            return BEAM_ERR_BAD_ARG;
        }
        if (!overflow) {
            int exists = 0;
            for (uint32_t m = 0U; m < n; m++) {
                if (term_eq(heap, heap_len, out_k[m], heap, heap_len, hd, 0U)) {
                    exists = 1;
                    break;
                }
            }
            if (!exists) {
                if (n >= BEAM_MAP_MAX_PAIRS) {
                    overflow = 1;
                } else {
                    out_k[n] = hd;
                    out_v[n] = val;
                    n++;
                }
            }
        }
        cur = tl;
    }
    if (overflow) {
        return BEAM_ERR_OVERFLOW;
    }
    *out_cnt = n;
    return BEAM_OK;
}

/* Validate proper list of keys and mark matching map pair indices in matched[].
 * Returns BEAM_OK or BEAM_ERR_BAD_ARG (non-list/improper/cycle). */
static int map_filter_keys_collect(const beam_term_t *heap, uint32_t heap_len,
                                   uint32_t map_off, uint32_t map_cnt,
                                   beam_term_t keys_list,
                                   uint8_t *matched, uint32_t *out_matched_cnt) {
    for (uint32_t j = 0U; j < map_cnt; j++) {
        matched[j] = 0U;
    }
    uint32_t mcnt = 0U;
    uint32_t steps = 0U;
    uint32_t max_steps = (heap_len / 2U) + 1U;
    beam_term_t cur = keys_list;
    while (cur != BEAM_TERM_NIL) {
        if (beam_term_tag(cur) != BEAM_TT_LIST || steps++ >= max_steps) {
            return BEAM_ERR_BAD_ARG;
        }
        beam_term_t hd = BEAM_TERM_NIL;
        beam_term_t tl = BEAM_TERM_NIL;
        if (beam_buf_list_hd(heap, heap_len, cur, &hd) != BEAM_OK ||
            beam_buf_list_tl(heap, heap_len, cur, &tl) != BEAM_OK) {
            return BEAM_ERR_BAD_ARG;
        }
        int idx = map_find_key_idx(heap, heap_len, map_off, map_cnt, hd);
        if (idx >= 0 && !matched[(uint32_t)idx]) {
            matched[(uint32_t)idx] = 1U;
            mcnt++;
        }
        cur = tl;
    }
    *out_matched_cnt = mcnt;
    return BEAM_OK;
}

static int lists_parse_keypos(beam_term_t pos_term, uint64_t *out_upos) {
    if (beam_term_tag(pos_term) != BEAM_TT_INT) {
        return BEAM_ERR_BAD_ARG;
    }
    int64_t pos = beam_get_int(pos_term);
    if (pos < 1) {
        return BEAM_ERR_BAD_ARG;
    }
    *out_upos = (uint64_t)pos;
    return BEAM_OK;
}

static int lists_key_search(const beam_term_t *heap, uint32_t heap_len,
                            beam_term_t key, uint64_t upos, beam_term_t list,
                            int *out_found, beam_term_t *out_tuple) {
    uint32_t steps = 0U;
    uint32_t max_steps = (heap_len / 2U) + 1U;
    beam_term_t cur = list;
    while (cur != BEAM_TERM_NIL) {
        if (beam_term_tag(cur) != BEAM_TT_LIST || steps++ >= max_steps) {
            return BEAM_ERR_BAD_ARG;
        }
        beam_term_t hd = BEAM_TERM_NIL;
        beam_term_t tl = BEAM_TERM_NIL;
        if (beam_buf_list_hd(heap, heap_len, cur, &hd) != BEAM_OK ||
            beam_buf_list_tl(heap, heap_len, cur, &tl) != BEAM_OK) {
            return BEAM_ERR_BAD_ARG;
        }
        uint32_t ar = 0U;
        if (beam_buf_tuple_arity(heap, heap_len, hd, &ar) == BEAM_OK &&
            upos <= (uint64_t)ar) {
            beam_term_t elem = BEAM_TERM_NIL;
            if (beam_buf_tuple_elem(heap, heap_len, hd,
                                    (uint32_t)(upos - 1U), &elem) == BEAM_OK &&
                term_eq(heap, heap_len, elem, heap, heap_len, key, 0U)) {
                *out_found = 1;
                if (out_tuple != NULL) {
                    *out_tuple = hd;
                }
                return BEAM_OK;
            }
        }
        cur = tl;
    }
    *out_found = 0;
    return BEAM_OK;
}

/* Validate entire proper list of terms and record index of first tuple matching key at upos.
 * Non-tuple elements and tuples with arity < upos are skipped (OTP behavior). */
static int lists_keyscan(const beam_term_t *heap, uint32_t heap_len,
                         beam_term_t key, uint64_t upos, beam_term_t list,
                         uint32_t *out_len, int *out_found, uint32_t *out_match_idx) {
    uint32_t len = 0U;
    uint32_t max_steps = (heap_len / 2U) + 1U;
    int found = 0;
    uint32_t match_idx = 0U;
    beam_term_t cur = list;
    while (cur != BEAM_TERM_NIL) {
        if (beam_term_tag(cur) != BEAM_TT_LIST || len >= max_steps) {
            return BEAM_ERR_BAD_ARG;
        }
        beam_term_t hd = BEAM_TERM_NIL;
        beam_term_t tl = BEAM_TERM_NIL;
        if (beam_buf_list_hd(heap, heap_len, cur, &hd) != BEAM_OK ||
            beam_buf_list_tl(heap, heap_len, cur, &tl) != BEAM_OK) {
            return BEAM_ERR_BAD_ARG;
        }
        if (!found) {
            uint32_t ar = 0U;
            if (beam_buf_tuple_arity(heap, heap_len, hd, &ar) == BEAM_OK &&
                upos <= (uint64_t)ar) {
                beam_term_t elem = BEAM_TERM_NIL;
                if (beam_buf_tuple_elem(heap, heap_len, hd,
                                        (uint32_t)(upos - 1U), &elem) == BEAM_OK &&
                    term_eq(heap, heap_len, elem, heap, heap_len, key, 0U)) {
                    found = 1;
                    match_idx = len;
                }
            }
        }
        cur = tl;
        len++;
    }
    *out_len = len;
    *out_found = found;
    *out_match_idx = match_idx;
    return BEAM_OK;
}

typedef struct {
    beam_term_t cur;
    uint32_t depth;
    uint32_t spine_steps;
} beam_flat_frame_t;

/* Iterative explicit-stack flatten pass (zero host recursion, zero GC scratch aliasing).
 * When out_base == UINT32_MAX, validates and counts flattened leaf elements into *out_len.
 * Otherwise writes contiguous cons cells at heap[out_base .. out_base + 2*(*out_len) - 1]. */
static int lists_flatten_pass(beam_term_t *heap, uint32_t heap_read_len,
                              beam_term_t root, uint32_t out_base,
                              uint32_t max_out, uint32_t *out_len) {
    if (root == BEAM_TERM_NIL) {
        *out_len = 0U;
        return BEAM_OK;
    }
    if (beam_term_tag(root) != BEAM_TT_LIST) {
        return BEAM_ERR_BAD_ARG;
    }
    uint32_t max_spine = (heap_read_len / 2U) + 1U;
    uint32_t max_visits = BEAM_MAX_PROC_HEAP_WORDS * 4U;
    beam_flat_frame_t stk[BEAM_COPY_MAX_DEPTH + 1U];
    uint32_t sp = 0U;
    stk[sp].cur = root;
    stk[sp].depth = 0U;
    stk[sp].spine_steps = 0U;
    sp++;

    uint32_t count = 0U;
    uint32_t visits = 0U;
    while (sp > 0U) {
        beam_flat_frame_t fr = stk[--sp];
        beam_term_t cur = fr.cur;
        uint32_t depth = fr.depth;
        uint32_t spine_steps = fr.spine_steps;
        while (cur != BEAM_TERM_NIL) {
            if (beam_term_tag(cur) != BEAM_TT_LIST ||
                depth > BEAM_COPY_MAX_DEPTH ||
                spine_steps >= max_spine ||
                visits >= max_visits) {
                return BEAM_ERR_BAD_ARG;
            }
            beam_term_t hd = BEAM_TERM_NIL;
            beam_term_t tl = BEAM_TERM_NIL;
            if (beam_buf_list_hd(heap, heap_read_len, cur, &hd) != BEAM_OK ||
                beam_buf_list_tl(heap, heap_read_len, cur, &tl) != BEAM_OK) {
                return BEAM_ERR_BAD_ARG;
            }
            visits++;
            spine_steps++;
            if (hd == BEAM_TERM_NIL) {
                cur = tl;
                continue;
            }
            if (beam_term_tag(hd) == BEAM_TT_LIST) {
                if (depth + 1U > BEAM_COPY_MAX_DEPTH ||
                    sp >= BEAM_COPY_MAX_DEPTH + 1U) {
                    return BEAM_ERR_BAD_ARG;
                }
                if (tl != BEAM_TERM_NIL) {
                    if (beam_term_tag(tl) != BEAM_TT_LIST || spine_steps >= max_spine) {
                        return BEAM_ERR_BAD_ARG;
                    }
                    stk[sp].cur = tl;
                    stk[sp].depth = depth;
                    stk[sp].spine_steps = spine_steps;
                    sp++;
                }
                cur = hd;
                depth++;
                spine_steps = 0U;
                continue;
            }
            if (count >= max_out) {
                return (out_base == UINT32_MAX) ? BEAM_ERR_HEAP_FULL : BEAM_ERR_BAD_ARG;
            }
            if (out_base != UINT32_MAX) {
                heap[out_base + 2U * count] = hd;
                heap[out_base + 2U * count + 1U] =
                    (count + 1U < max_out)
                        ? beam_make_boxed(BEAM_TT_LIST, out_base + 2U * (count + 1U))
                        : BEAM_TERM_NIL;
            }
            count++;
            cur = tl;
        }
    }
    *out_len = count;
    return BEAM_OK;
}

static int term_is_fun(const beam_term_t *heap, uint32_t heap_len, beam_term_t t,
                       uint32_t *out_off, uint32_t *out_nfree);

static int lists_validate_proper(const beam_term_t *heap, uint32_t heap_len,
                                 beam_term_t list_term, uint32_t *out_len) {
    uint32_t len = 0U;
    uint32_t max_steps = (heap_len / 2U) + 1U;
    beam_term_t cur = list_term;
    while (cur != BEAM_TERM_NIL) {
        if (beam_term_tag(cur) != BEAM_TT_LIST || len >= max_steps) {
            return BEAM_ERR_BAD_ARG;
        }
        beam_term_t tl = BEAM_TERM_NIL;
        if (beam_buf_list_tl(heap, heap_len, cur, &tl) != BEAM_OK) {
            return BEAM_ERR_BAD_ARG;
        }
        cur = tl;
        len++;
    }
    if (out_len != NULL) {
        *out_len = len;
    }
    return BEAM_OK;
}

/* Extract comparison key: full term when keypos == 0, else 1-based tuple elem. */
static int lists_extract_key(const beam_term_t *heap, uint32_t heap_len,
                             beam_term_t elem, uint64_t keypos,
                             beam_term_t *out_key) {
    if (keypos == 0U) {
        *out_key = elem;
        return BEAM_OK;
    }
    uint32_t ar = 0U;
    if (beam_buf_tuple_arity(heap, heap_len, elem, &ar) != BEAM_OK ||
        keypos > (uint64_t)ar) {
        return BEAM_ERR_BAD_ARG;
    }
    return beam_buf_tuple_elem(heap, heap_len, elem,
                               (uint32_t)(keypos - 1U), out_key);
}

/* Iterative bottom-up stable mergesort (+ optional adjacent deduplication for
 * lists:usort/1, or 1-based tuple key extraction when keypos >= 1 for
 * lists:keysort/2) using caller-supplied scratch buffer of at least 2*len words.
 * Zero C recursion; fails closed if beam_term_cmp detects a cycle/corruption. */
static int lists_sort_run(const beam_vm_t *vm, const beam_term_t *heap,
                          uint32_t heap_len, beam_term_t list_term,
                          uint32_t len, int unique, uint64_t keypos,
                          beam_term_t *scratch, uint32_t *out_len) {
    beam_term_t *elems = scratch;
    beam_term_t *tmp = scratch + len;
    beam_term_t cur = list_term;
    for (uint32_t i = 0U; i < len; i++) {
        beam_term_t hd = BEAM_TERM_NIL, tl = BEAM_TERM_NIL;
        int rc = beam_buf_list_hd(heap, heap_len, cur, &hd);
        if (rc != BEAM_OK) {
            return rc;
        }
        rc = beam_buf_list_tl(heap, heap_len, cur, &tl);
        if (rc != BEAM_OK) {
            return rc;
        }
        if (keypos != 0U) {
            beam_term_t unused_key = BEAM_TERM_NIL;
            rc = lists_extract_key(heap, heap_len, hd, keypos, &unused_key);
            if (rc != BEAM_OK) {
                return rc;
            }
        }
        elems[i] = hd;
        cur = tl;
    }

    beam_term_t *src = elems;
    beam_term_t *dst = tmp;
    for (uint32_t width = 1U; width < len; width *= 2U) {
        for (uint32_t lo = 0U; lo < len; lo += 2U * width) {
            uint32_t mid = (lo + width < len) ? (lo + width) : len;
            uint32_t hi = (lo + 2U * width < len) ? (lo + 2U * width) : len;
            if (mid >= hi) {
                for (uint32_t k = lo; k < mid; k++) {
                    dst[k] = src[k];
                }
                continue;
            }
            uint32_t i = lo;
            uint32_t j = mid;
            uint32_t k = lo;
            while (i < mid && j < hi) {
                beam_term_t ka = src[i];
                beam_term_t kb = src[j];
                if (keypos != 0U) {
                    int krc = lists_extract_key(heap, heap_len, src[i], keypos, &ka);
                    if (krc != BEAM_OK) {
                        return krc;
                    }
                    krc = lists_extract_key(heap, heap_len, src[j], keypos, &kb);
                    if (krc != BEAM_OK) {
                        return krc;
                    }
                }
                int c = 0;
                int rc = beam_term_cmp(vm, heap, heap_len, ka,
                                       heap, heap_len, kb, &c);
                if (rc != BEAM_OK) {
                    return rc;
                }
                if (c <= 0) {
                    dst[k++] = src[i++];
                } else {
                    dst[k++] = src[j++];
                }
            }
            while (i < mid) {
                dst[k++] = src[i++];
            }
            while (j < hi) {
                dst[k++] = src[j++];
            }
        }
        beam_term_t *swap = src;
        src = dst;
        dst = swap;
    }
    if (src != elems) {
        for (uint32_t i = 0U; i < len; i++) {
            elems[i] = src[i];
        }
    }

    uint32_t n = len;
    if (unique) {
        n = 1U;
        for (uint32_t i = 1U; i < len; i++) {
            beam_term_t ka = elems[n - 1U];
            beam_term_t kb = elems[i];
            if (keypos != 0U) {
                int krc = lists_extract_key(heap, heap_len, elems[n - 1U], keypos, &ka);
                if (krc != BEAM_OK) {
                    return krc;
                }
                krc = lists_extract_key(heap, heap_len, elems[i], keypos, &kb);
                if (krc != BEAM_OK) {
                    return krc;
                }
            }
            int c = 0;
            int rc = beam_term_cmp(vm, heap, heap_len, ka,
                                   heap, heap_len, kb, &c);
            if (rc != BEAM_OK) {
                return rc;
            }
            if (c != 0) {
                elems[n++] = elems[i];
            }
        }
    }
    *out_len = n;
    return BEAM_OK;
}

/* Overflow-safe element count for lists:seq(First, Last, Inc).
 * Uses purely unsigned differences so signed 61-bit extremes never trigger UB. */
static int lists_seq_count(int64_t first, int64_t last, int64_t inc,
                           uint64_t *out_count) {
    if (inc > 0) {
        uint64_t step = (uint64_t)inc;
        if (last >= first) {
            uint64_t span = (uint64_t)last - (uint64_t)first;
            *out_count = (span / step) + 1ULL;
            return BEAM_OK;
        }
        uint64_t neg_span = (uint64_t)first - (uint64_t)last;
        if (neg_span <= step) {
            *out_count = 0ULL;
            return BEAM_OK;
        }
        return BEAM_ERR_BAD_ARG;
    }
    if (inc < 0) {
        uint64_t step = (uint64_t)(-(inc + 1)) + 1ULL;
        if (first >= last) {
            uint64_t span = (uint64_t)first - (uint64_t)last;
            *out_count = (span / step) + 1ULL;
            return BEAM_OK;
        }
        uint64_t neg_span = (uint64_t)last - (uint64_t)first;
        if (neg_span <= step) {
            *out_count = 0ULL;
            return BEAM_OK;
        }
        return BEAM_ERR_BAD_ARG;
    }
    if (first == last) {
        *out_count = 1ULL;
        return BEAM_OK;
    }
    return BEAM_ERR_BAD_ARG;
}

/* Reverses a strictly private, freshly allocated cons spine in-place (zero
 * allocation, zero host recursion, bounds-checked, cycle-bounded). */
static int lists_reverse_private_spine(beam_term_t *heap, uint32_t heap_top,
                                       beam_term_t head, beam_term_t *out) {
    beam_term_t prev = BEAM_TERM_NIL;
    beam_term_t cur = head;
    uint32_t steps = 0U;
    uint32_t max_steps = (heap_top / 2U) + 1U;
    while (cur != BEAM_TERM_NIL) {
        if (beam_term_tag(cur) != BEAM_TT_LIST || steps++ >= max_steps) {
            return BEAM_ERR_CORRUPT;
        }
        uint32_t off = beam_boxed_off(cur);
        if (off >= heap_top || heap_top - off < 2U) {
            return BEAM_ERR_CORRUPT;
        }
        beam_term_t next = heap[off + 1U];
        heap[off + 1U] = prev;
        prev = cur;
        cur = next;
    }
    *out = prev;
    return BEAM_OK;
}

static int hof_validate_fun(const beam_vm_t *vm, const beam_proc_t *proc,
                            beam_term_t fun_term, uint32_t fun_arity) {
    uint32_t off = 0U, nfree = 0U;
    if (!term_is_fun(proc->heap, proc->heap_top, fun_term, &off, &nfree)) {
        return BEAM_ERR_BAD_ARG;
    }
    uint64_t w1 = proc->heap[off + 1U];
    uint64_t w2 = proc->heap[off + 2U];
    uint32_t f_mod = (uint32_t)(w1 >> 32);
    uint32_t f_arity = (uint32_t)(w2 >> 32);
    uint32_t f_lbl = (uint32_t)(w2 & 0xFFFFFFFFULL);
    if (f_arity != fun_arity ||
        f_mod >= vm->module_count || !vm->modules[f_mod].loaded ||
        fun_arity + nfree > BEAM_NUM_X_REGS ||
        f_lbl < 1U || f_lbl > vm->modules[f_mod].label_count ||
        vm->modules[f_mod].label_off[f_lbl] == 0U) {
        return BEAM_ERR_BAD_ARG;
    }
    return BEAM_OK;
}

/* Iterative stable merge of two sorted tuple lists by element keypos
 * (lists:keymerge/3 and lists:ukeymerge/3). Shares the leftover non-empty tail
 * directly like OTP and fails closed on non-tuple/short-tuple or cmp error. */
static int lists_keymerge_run(const beam_vm_t *vm, const beam_term_t *heap,
                              uint32_t heap_len, beam_term_t l1, beam_term_t l2,
                              uint64_t keypos, int unique,
                              beam_term_t *out_elems, uint32_t out_cap,
                              uint32_t *out_len, beam_term_t *out_rem_tail) {
    beam_term_t cur1 = l1;
    beam_term_t cur2 = l2;
    uint32_t n = 0U;
    while (cur1 != BEAM_TERM_NIL && cur2 != BEAM_TERM_NIL) {
        beam_term_t hd1 = BEAM_TERM_NIL, tl1 = BEAM_TERM_NIL;
        beam_term_t hd2 = BEAM_TERM_NIL, tl2 = BEAM_TERM_NIL;
        beam_term_t k1 = BEAM_TERM_NIL, k2 = BEAM_TERM_NIL;
        if (beam_buf_list_hd(heap, heap_len, cur1, &hd1) != BEAM_OK ||
            beam_buf_list_tl(heap, heap_len, cur1, &tl1) != BEAM_OK ||
            beam_buf_list_hd(heap, heap_len, cur2, &hd2) != BEAM_OK ||
            beam_buf_list_tl(heap, heap_len, cur2, &tl2) != BEAM_OK ||
            lists_extract_key(heap, heap_len, hd1, keypos, &k1) != BEAM_OK ||
            lists_extract_key(heap, heap_len, hd2, keypos, &k2) != BEAM_OK) {
            return BEAM_ERR_BAD_ARG;
        }
        int c = 0;
        int crc = beam_term_cmp(vm, heap, heap_len, k1, heap, heap_len, k2, &c);
        if (crc != BEAM_OK) {
            return crc;
        }
        if (n >= out_cap) {
            return BEAM_ERR_HEAP_FULL;
        }
        if (c <= 0) {
            out_elems[n++] = hd1;
            cur1 = tl1;
            if (unique && c == 0) {
                cur2 = tl2;
            }
        } else {
            out_elems[n++] = hd2;
            cur2 = tl2;
        }
    }
    *out_len = n;
    *out_rem_tail = (cur1 != BEAM_TERM_NIL) ? cur1 : cur2;
    return BEAM_OK;
}

static int hof_pair_unpack(const beam_term_t *heap, uint32_t heap_top,
                           beam_term_t pair, beam_term_t *out_k,
                           beam_term_t *out_v) {
    if (beam_term_tag(pair) != BEAM_TT_TUPLE || heap == NULL) {
        return BEAM_ERR_CORRUPT;
    }
    uint32_t off = beam_boxed_off(pair);
    if (off >= heap_top || heap_top - off < 3U) {
        return BEAM_ERR_CORRUPT;
    }
    if (beam_is_map_hdr(heap[off]) || heap[off] != 2ULL) {
        return BEAM_ERR_CORRUPT;
    }
    *out_k = heap[off + 1U];
    *out_v = heap[off + 2U];
    return BEAM_OK;
}

static int hof_triple_unpack(const beam_term_t *heap, uint32_t heap_top,
                             beam_term_t triple, beam_term_t *out_a,
                             beam_term_t *out_b, beam_term_t *out_c) {
    if (beam_term_tag(triple) != BEAM_TT_TUPLE || heap == NULL) {
        return BEAM_ERR_CORRUPT;
    }
    uint32_t off = beam_boxed_off(triple);
    if (off >= heap_top || heap_top - off < 4U) {
        return BEAM_ERR_CORRUPT;
    }
    if (beam_is_map_hdr(heap[off]) || heap[off] != 3ULL) {
        return BEAM_ERR_CORRUPT;
    }
    *out_a = heap[off + 1U];
    *out_b = heap[off + 2U];
    *out_c = heap[off + 3U];
    return BEAM_OK;
}

static int hof_prepare_call_args(const beam_vm_t *vm, beam_proc_t *proc,
                                 beam_term_t closure, uint32_t expected_arity,
                                 const beam_term_t *call_args) {
    uint32_t off = 0U, nfree = 0U;
    if (!term_is_fun(proc->heap, proc->heap_top, closure, &off, &nfree)) {
        return BEAM_ERR_BAD_ARG;
    }
    uint64_t w1 = proc->heap[off + 1U];
    uint64_t w2 = proc->heap[off + 2U];
    uint32_t f_mod = (uint32_t)(w1 >> 32);
    uint32_t f_arity = (uint32_t)(w2 >> 32);
    uint32_t f_lbl = (uint32_t)(w2 & 0xFFFFFFFFULL);
    if (f_arity != expected_arity) {
        return BEAM_ERR_BAD_ARG;
    }
    if (f_mod >= vm->module_count || !vm->modules[f_mod].loaded ||
        expected_arity + nfree > BEAM_NUM_X_REGS) {
        return BEAM_ERR_BAD_OPERAND;
    }
    const beam_module_t *tmod = &vm->modules[f_mod];
    if (f_lbl < 1U || f_lbl > tmod->label_count || tmod->label_off[f_lbl] == 0U) {
        return BEAM_ERR_BAD_LABEL;
    }
    for (uint32_t i = 0U; i < expected_arity; i++) {
        proc->x[i] = call_args[i];
    }
    for (uint32_t i = 0U; i < nfree; i++) {
        proc->x[expected_arity + i] = proc->heap[off + 3U + i];
    }
    for (uint32_t i = expected_arity + nfree; i < BEAM_NUM_X_REGS; i++) {
        proc->x[i] = BEAM_TERM_NIL;
    }
    proc->mod_idx = f_mod;
    proc->pc = tmod->label_off[f_lbl];
    return BEAM_OK;
}

static int hof_prepare_call(const beam_vm_t *vm, beam_proc_t *proc,
                            beam_term_t closure, uint32_t expected_arity,
                            beam_term_t arg0, int has_arg1, beam_term_t arg1) {
    beam_term_t call_args[2] = { arg0, has_arg1 ? arg1 : BEAM_TERM_NIL };
    return hof_prepare_call_args(vm, proc, closure, expected_arity, call_args);
}

/* Push a GC-traced 5-word trampoline frame on proc->stack[] for iterative
 * lists:{map/2,filter/2,flatmap/2,partition/2,takewhile/2,dropwhile/2,foldl/3,foldr/3,any/2,all/2,foreach/2}
 * closure dispatch. Zero host C recursion; every closure step and trampoline
 * return accounts reductions fairly.
 *
 * Frame layout at base = proc->stack_top - BEAM_HOF_FRAME_WORDS:
 *   base + 0: saved_cp   (stack_is_cp = 1)
 *   base + 1: fun        (closure term, GC-traced)
 *   base + 2: rem        (remaining input list, GC-traced)
 *   base + 3: acc        (reversed output; {SatRev, NonSatRev} for partition; NIL otherwise)
 *   base + 4: cur        (current head for filter/partition/takewhile; current cons for dropwhile; NIL otherwise)
 */
static bif_status_t lists_hof_enter(beam_vm_t *vm, beam_proc_t **proc_io,
                                    const beam_term_t *args, uint32_t argc,
                                    uint32_t hof_step, uint32_t fun_arity,
                                    beam_term_t fun_term, beam_term_t list_term,
                                    beam_term_t init_acc, uint32_t live_x,
                                    int allow_tail_call,
                                    beam_term_t *out_res,
                                    beam_term_t *out_exit_reason,
                                    int *out_is_crash) {
    beam_proc_t *proc = *proc_io;
    if (!allow_tail_call) {
        *out_exit_reason = beam_make_atom(vm->a_badarg);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    if (hof_validate_fun(vm, proc, fun_term, fun_arity) != BEAM_OK) {
        *out_exit_reason = beam_make_atom(vm->a_badarg);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    uint32_t list_len = 0U;
    if (lists_validate_proper(proc->heap, proc->heap_top, list_term, &list_len) != BEAM_OK) {
        *out_exit_reason = beam_make_atom(vm->a_badarg);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    beam_term_t cur = list_term;
    int is_fold = (hof_step == BEAM_HOF_FOLDL_STEP || hof_step == BEAM_HOF_FOLDR_STEP);
    if (list_term == BEAM_TERM_NIL) {
        if (is_fold) {
            *out_res = init_acc;
        } else if (hof_step == BEAM_HOF_ANY_STEP) {
            *out_res = beam_make_atom(vm->a_false);
        } else if (hof_step == BEAM_HOF_ALL_STEP) {
            *out_res = beam_make_atom(vm->a_true);
        } else if (hof_step == BEAM_HOF_FOREACH_STEP) {
            *out_res = beam_make_atom(vm->a_ok);
        } else if (hof_step == BEAM_HOF_PARTITION_STEP) {
            /* Order matches lists:partition(Pred, List) i.e. args[0..1]. */
            beam_term_t saved[2] = { fun_term, list_term };
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, argc, saved, 3U, live_x, NULL,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            beam_term_t pair[2] = { BEAM_TERM_NIL, BEAM_TERM_NIL };
            if (buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                                2U, pair, out_res) != BEAM_OK) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
        } else {
            *out_res = BEAM_TERM_NIL;
        }
        return BIF_DONE;
    }
    if (proc->stack_top > BEAM_PROC_STACK_WORDS - BEAM_HOF_FRAME_WORDS) {
        *out_exit_reason = beam_make_atom(vm->a_system_limit);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    if (hof_step == BEAM_HOF_FOLDR_STEP) {
        if (list_len > UINT32_MAX / 2U) {
            vm->stats.heap_limit_kills++;
            *out_exit_reason = beam_make_atom(vm->a_heap_limit);
            *out_is_crash = 1;
            return BIF_FAIL_EXIT;
        }
        uint32_t need = 2U * list_len;
        /* Order matches lists:foldr(Fun, Acc, List) i.e. args[0..2]. */
        beam_term_t saved[3] = { fun_term, init_acc, list_term };
        bif_status_t hst = bif_ensure_heap_saving_args(
            vm, proc_io, args, argc, saved, need, live_x, NULL,
            out_exit_reason, out_is_crash);
        if (hst != BIF_DONE) {
            return hst;
        }
        proc = *proc_io;
        fun_term = saved[0];
        init_acc = saved[1];
        list_term = saved[2];

        beam_term_t rev_list = BEAM_TERM_NIL;
        cur = list_term;
        uint32_t steps = 0U;
        while (cur != BEAM_TERM_NIL) {
            if (beam_term_tag(cur) != BEAM_TT_LIST || steps >= list_len) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t c_hd = BEAM_TERM_NIL;
            beam_term_t c_tl = BEAM_TERM_NIL;
            if (beam_buf_list_hd(proc->heap, proc->heap_top, cur, &c_hd) != BEAM_OK ||
                beam_buf_list_tl(proc->heap, proc->heap_top, cur, &c_tl) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t next_rev = BEAM_TERM_NIL;
            if (buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                               c_hd, rev_list, &next_rev) != BEAM_OK) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            rev_list = next_rev;
            cur = c_tl;
            steps++;
        }
        list_term = rev_list;
    }
    beam_term_t hd = BEAM_TERM_NIL;
    beam_term_t tl = BEAM_TERM_NIL;
    if (beam_buf_list_hd(proc->heap, proc->heap_top, list_term, &hd) != BEAM_OK ||
        beam_buf_list_tl(proc->heap, proc->heap_top, list_term, &tl) != BEAM_OK) {
        *out_exit_reason = beam_make_atom(vm->a_badarg);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    if (proc->stack_top > BEAM_PROC_STACK_WORDS - BEAM_HOF_FRAME_WORDS) {
        *out_exit_reason = beam_make_atom(vm->a_system_limit);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    uint32_t base = proc->stack_top;
    uint32_t saved_mod = proc->cp_mod;
    uint32_t saved_pc = proc->cp_pc;
    proc->stack[base + 0U] = ((uint64_t)saved_mod << 32) | (uint64_t)saved_pc;
    stack_cp_set(proc, base + 0U);
    proc->stack[base + 1U] = fun_term;
    stack_cp_clear(proc, base + 1U);
    proc->stack[base + 2U] = tl;
    stack_cp_clear(proc, base + 2U);
    proc->stack[base + 3U] = BEAM_TERM_NIL;
    stack_cp_clear(proc, base + 3U);
    proc->stack[base + 4U] =
        (hof_step == BEAM_HOF_DROPWHILE_STEP)
            ? list_term
            : ((hof_step == BEAM_HOF_FILTER_STEP ||
                hof_step == BEAM_HOF_PARTITION_STEP ||
                hof_step == BEAM_HOF_TAKEWHILE_STEP)
                   ? hd : BEAM_TERM_NIL);
    stack_cp_clear(proc, base + 4U);
    proc->stack_top = base + BEAM_HOF_FRAME_WORDS;

    proc->cp_mod = BEAM_HOF_MOD_ID;
    proc->cp_pc = hof_step;
    if (hof_prepare_call(vm, proc, fun_term, fun_arity, hd,
                         is_fold, init_acc) != BEAM_OK) {
        proc->cp_mod = saved_mod;
        proc->cp_pc = saved_pc;
        for (uint32_t i = base; i < proc->stack_top; i++) {
            proc->stack[i] = BEAM_TERM_NIL;
            stack_cp_clear(proc, i);
        }
        proc->stack_top = base;
        *out_exit_reason = beam_make_atom(vm->a_badarg);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    return BIF_TAIL_JUMP;
}

/* Push a GC-traced 5-word trampoline frame on proc->stack[] for iterative
 * maps:{fold/3,map/2,filter/2,foreach/2,filtermap/2} closure dispatch over an
 * immutable map snapshot list of {K, V} 2-tuples. Zero host C recursion;
 * GC/growth-safe.
 *
 * Frame layout at base = proc->stack_top - BEAM_HOF_FRAME_WORDS:
 *   base + 0: saved_cp   (stack_is_cp = 1)
 *   base + 1: fun        (closure term, GC-traced)
 *   base + 2: rem        (remaining {K, V} snapshot list, GC-traced)
 *   base + 3: acc        (reversed {K, V} output list for map/filter/filtermap; NIL for fold/foreach)
 *   base + 4: cur_pair   (current {K, V} tuple for map/filter/filtermap; NIL for fold/foreach)
 */
static bif_status_t maps_hof_enter(beam_vm_t *vm, beam_proc_t **proc_io,
                                   const beam_term_t *args, uint32_t argc,
                                   uint32_t hof_step, uint32_t fun_arity,
                                   beam_term_t fun_term, beam_term_t map_term,
                                   beam_term_t init_acc, uint32_t live_x,
                                   int allow_tail_call,
                                   beam_term_t *out_res,
                                   beam_term_t *out_exit_reason,
                                   int *out_is_crash,
                                   int *out_has_detail,
                                   beam_term_t *out_detail) {
    beam_proc_t *proc = *proc_io;
    if (!allow_tail_call) {
        *out_exit_reason = beam_make_atom(vm->a_badarg);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    if (hof_validate_fun(vm, proc, fun_term, fun_arity) != BEAM_OK) {
        *out_exit_reason = beam_make_atom(vm->a_badarg);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    uint32_t off = 0U, cnt = 0U;
    if (!term_is_map(proc->heap, proc->heap_top, map_term, &off, &cnt)) {
        *out_exit_reason = beam_make_atom(vm->a_badmap);
        *out_is_crash = 1;
        *out_has_detail = 1;
        *out_detail = map_term;
        return BIF_FAIL_EXIT;
    }
    int is_fold = (hof_step == BEAM_HOF_MAPS_FOLD_STEP);
    int is_foreach = (hof_step == BEAM_HOF_MAPS_FOREACH_STEP);
    if (cnt == 0U) {
        *out_res = is_fold ? init_acc : (is_foreach ? beam_make_atom(vm->a_ok) : map_term);
        return BIF_DONE;
    }
    if (proc->stack_top > BEAM_PROC_STACK_WORDS - BEAM_HOF_FRAME_WORDS) {
        *out_exit_reason = beam_make_atom(vm->a_system_limit);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    /* Each snapshot entry is a 2-tuple (3 words) + cons cell (2 words) = 5 words. */
    uint32_t need = 5U * cnt;
    /* Order matches args[0..argc-1]:
     *   maps:fold(Fun, Init, Map) -> saved[0..2]
     *   maps:map/filter(Fun, Map) -> saved[0..1] */
    beam_term_t saved[3] = {
        fun_term,
        is_fold ? init_acc : map_term,
        is_fold ? map_term : BEAM_TERM_NIL
    };
    bif_status_t hst = bif_ensure_heap_saving_args(
        vm, proc_io, args, argc, saved, need, live_x, NULL,
        out_exit_reason, out_is_crash);
    if (hst != BIF_DONE) {
        return hst;
    }
    proc = *proc_io;
    fun_term = saved[0];
    if (is_fold) {
        init_acc = saved[1];
        map_term = saved[2];
    } else {
        map_term = saved[1];
    }
    if (!term_is_map(proc->heap, proc->heap_top, map_term, &off, &cnt)) {
        *out_exit_reason = beam_make_atom(vm->a_badmap);
        *out_is_crash = 1;
        *out_has_detail = 1;
        *out_detail = map_term;
        return BIF_FAIL_EXIT;
    }
    if (cnt == 0U) {
        *out_res = is_fold ? init_acc : (is_foreach ? beam_make_atom(vm->a_ok) : map_term);
        return BIF_DONE;
    }
    /* Build immutable snapshot list in map order (iterate backwards). */
    beam_term_t snap = BEAM_TERM_NIL;
    for (uint32_t i = cnt; i > 0U; i--) {
        uint32_t j = i - 1U;
        beam_term_t kv[2] = {
            proc->heap[off + 1U + 2U * j],
            proc->heap[off + 2U + 2U * j]
        };
        beam_term_t pair = BEAM_TERM_NIL;
        beam_term_t next_snap = BEAM_TERM_NIL;
        if (buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                            2U, kv, &pair) != BEAM_OK ||
            buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                           pair, snap, &next_snap) != BEAM_OK) {
            vm->stats.heap_limit_kills++;
            *out_exit_reason = beam_make_atom(vm->a_heap_limit);
            *out_is_crash = 1;
            return BIF_FAIL_EXIT;
        }
        snap = next_snap;
    }
    beam_term_t first_pair = BEAM_TERM_NIL;
    beam_term_t rem = BEAM_TERM_NIL;
    beam_term_t k0 = BEAM_TERM_NIL;
    beam_term_t v0 = BEAM_TERM_NIL;
    if (beam_buf_list_hd(proc->heap, proc->heap_top, snap, &first_pair) != BEAM_OK ||
        beam_buf_list_tl(proc->heap, proc->heap_top, snap, &rem) != BEAM_OK ||
        hof_pair_unpack(proc->heap, proc->heap_top, first_pair, &k0, &v0) != BEAM_OK) {
        *out_exit_reason = beam_make_atom(vm->a_badarg);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    if (proc->stack_top > BEAM_PROC_STACK_WORDS - BEAM_HOF_FRAME_WORDS) {
        *out_exit_reason = beam_make_atom(vm->a_system_limit);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    uint32_t base = proc->stack_top;
    uint32_t saved_mod = proc->cp_mod;
    uint32_t saved_pc = proc->cp_pc;
    proc->stack[base + 0U] = ((uint64_t)saved_mod << 32) | (uint64_t)saved_pc;
    stack_cp_set(proc, base + 0U);
    proc->stack[base + 1U] = fun_term;
    stack_cp_clear(proc, base + 1U);
    proc->stack[base + 2U] = rem;
    stack_cp_clear(proc, base + 2U);
    proc->stack[base + 3U] = BEAM_TERM_NIL;
    stack_cp_clear(proc, base + 3U);
    proc->stack[base + 4U] = (is_fold || is_foreach) ? BEAM_TERM_NIL : first_pair;
    stack_cp_clear(proc, base + 4U);
    proc->stack_top = base + BEAM_HOF_FRAME_WORDS;

    proc->cp_mod = BEAM_HOF_MOD_ID;
    proc->cp_pc = hof_step;
    beam_term_t call_args[3] = { k0, v0, is_fold ? init_acc : BEAM_TERM_NIL };
    if (hof_prepare_call_args(vm, proc, fun_term, fun_arity, call_args) != BEAM_OK) {
        proc->cp_mod = saved_mod;
        proc->cp_pc = saved_pc;
        for (uint32_t i = base; i < proc->stack_top; i++) {
            proc->stack[i] = BEAM_TERM_NIL;
            stack_cp_clear(proc, i);
        }
        proc->stack_top = base;
        *out_exit_reason = beam_make_atom(vm->a_badarg);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    return BIF_TAIL_JUMP;
}

/* Push a GC-traced 5-word trampoline frame on proc->stack[] for iterative
 * maps:{merge_with/3,intersect_with/3} closure dispatch over common keys.
 *
 * Frame layout at base = proc->stack_top - BEAM_HOF_FRAME_WORDS:
 *   base + 0: saved_cp   (stack_is_cp = 1)
 *   base + 1: fun        (Combiner/3 closure term, GC-traced)
 *   base + 2: rem        (remaining {K, V1, V2} conflict snapshot list)
 *   base + 3: acc        (reversed {K, V} output list; seeded with fixed pairs for merge_with)
 *   base + 4: cur_key    (current conflict key K)
 */
static bif_status_t maps_combine_hof_enter(beam_vm_t *vm, beam_proc_t **proc_io,
                                           const beam_term_t *args,
                                           uint32_t hof_step,
                                           uint32_t live_x,
                                           int allow_tail_call,
                                           beam_term_t *out_res,
                                           beam_term_t *out_exit_reason,
                                           int *out_is_crash,
                                           int *out_has_detail,
                                           beam_term_t *out_detail) {
    beam_proc_t *proc = *proc_io;
    int is_merge = (hof_step == BEAM_HOF_MAPS_MERGE_WITH_STEP);
    if (!allow_tail_call) {
        *out_exit_reason = beam_make_atom(vm->a_badarg);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    if (hof_validate_fun(vm, proc, args[0], 3U) != BEAM_OK) {
        *out_exit_reason = beam_make_atom(vm->a_badarg);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    beam_term_t saved[3] = { args[0], args[1], args[2] };
    uint32_t off1 = 0U, cnt1 = 0U, off2 = 0U, cnt2 = 0U;
    if (!term_is_map(proc->heap, proc->heap_top, saved[1], &off1, &cnt1)) {
        *out_exit_reason = beam_make_atom(vm->a_badmap);
        *out_is_crash = 1;
        *out_has_detail = 1;
        *out_detail = saved[1];
        return BIF_FAIL_EXIT;
    }
    if (!term_is_map(proc->heap, proc->heap_top, saved[2], &off2, &cnt2)) {
        *out_exit_reason = beam_make_atom(vm->a_badmap);
        *out_is_crash = 1;
        *out_has_detail = 1;
        *out_detail = saved[2];
        return BIF_FAIL_EXIT;
    }
    if (is_merge) {
        if (cnt2 == 0U) {
            *out_res = saved[1];
            return BIF_DONE;
        }
        if (cnt1 == 0U) {
            *out_res = saved[2];
            return BIF_DONE;
        }
    } else {
        if (cnt1 == 0U) {
            *out_res = saved[1];
            return BIF_DONE;
        }
        if (cnt2 == 0U) {
            *out_res = saved[2];
            return BIF_DONE;
        }
    }

    beam_term_t conf_k[BEAM_MAP_MAX_PAIRS];
    beam_term_t conf_v1[BEAM_MAP_MAX_PAIRS];
    beam_term_t conf_v2[BEAM_MAP_MAX_PAIRS];
    beam_term_t fixed_k[BEAM_MAP_MAX_PAIRS];
    beam_term_t fixed_v[BEAM_MAP_MAX_PAIRS];
    uint32_t conf_cnt = 0U;
    uint32_t fixed_cnt = 0U;
    if (map_combine_plan(proc->heap, proc->heap_top, off1, cnt1, off2, cnt2,
                         is_merge, conf_k, conf_v1, conf_v2, &conf_cnt,
                         fixed_k, fixed_v, &fixed_cnt) != BEAM_OK) {
        *out_exit_reason = beam_make_atom(vm->a_system_limit);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }

    /* Fast path: no overlapping keys, so combiner is never called. */
    if (conf_cnt == 0U) {
        uint32_t need = 1U + 2U * fixed_cnt;
        int did_gc = 0;
        bif_status_t hst = bif_ensure_heap_saving_args(
            vm, proc_io, args, 3U, saved, need, live_x, &did_gc,
            out_exit_reason, out_is_crash);
        if (hst != BIF_DONE) {
            return hst;
        }
        proc = *proc_io;
        if (did_gc) {
            if (!term_is_map(proc->heap, proc->heap_top, saved[1], &off1, &cnt1)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = saved[1];
                return BIF_FAIL_EXIT;
            }
            if (!term_is_map(proc->heap, proc->heap_top, saved[2], &off2, &cnt2)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = saved[2];
                return BIF_FAIL_EXIT;
            }
            if (map_combine_plan(proc->heap, proc->heap_top, off1, cnt1, off2, cnt2,
                                 is_merge, conf_k, conf_v1, conf_v2, &conf_cnt,
                                 fixed_k, fixed_v, &fixed_cnt) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_system_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
        }
        if (buf_alloc_map(proc->heap, proc->heap_cap, &proc->heap_top,
                          fixed_cnt, fixed_k, fixed_v, out_res) != BEAM_OK) {
            vm->stats.heap_limit_kills++;
            *out_exit_reason = beam_make_atom(vm->a_heap_limit);
            *out_is_crash = 1;
            return BIF_FAIL_EXIT;
        }
        return BIF_DONE;
    }

    if (proc->stack_top > BEAM_PROC_STACK_WORDS - BEAM_HOF_FRAME_WORDS) {
        *out_exit_reason = beam_make_atom(vm->a_system_limit);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    /* Each conflict entry: 3-tuple (4 words) + cons (2 words) = 6 words.
     * Each fixed entry: 2-tuple (3 words) + cons (2 words) = 5 words. */
    uint32_t need = 6U * conf_cnt + 5U * fixed_cnt;
    int did_gc = 0;
    bif_status_t hst = bif_ensure_heap_saving_args(
        vm, proc_io, args, 3U, saved, need, live_x, &did_gc,
        out_exit_reason, out_is_crash);
    if (hst != BIF_DONE) {
        return hst;
    }
    proc = *proc_io;
    if (did_gc) {
        if (!term_is_map(proc->heap, proc->heap_top, saved[1], &off1, &cnt1)) {
            *out_exit_reason = beam_make_atom(vm->a_badmap);
            *out_is_crash = 1;
            *out_has_detail = 1;
            *out_detail = saved[1];
            return BIF_FAIL_EXIT;
        }
        if (!term_is_map(proc->heap, proc->heap_top, saved[2], &off2, &cnt2)) {
            *out_exit_reason = beam_make_atom(vm->a_badmap);
            *out_is_crash = 1;
            *out_has_detail = 1;
            *out_detail = saved[2];
            return BIF_FAIL_EXIT;
        }
        if (map_combine_plan(proc->heap, proc->heap_top, off1, cnt1, off2, cnt2,
                             is_merge, conf_k, conf_v1, conf_v2, &conf_cnt,
                             fixed_k, fixed_v, &fixed_cnt) != BEAM_OK) {
            *out_exit_reason = beam_make_atom(vm->a_system_limit);
            *out_is_crash = 1;
            return BIF_FAIL_EXIT;
        }
    }
    beam_term_t fun_term = saved[0];

    /* Build fixed {K, V} reversed list (forward loop -> Map1 then Map2 after final reverse). */
    beam_term_t fixed_acc = BEAM_TERM_NIL;
    for (uint32_t i = 0U; i < fixed_cnt; i++) {
        beam_term_t kv[2] = { fixed_k[i], fixed_v[i] };
        beam_term_t pair = BEAM_TERM_NIL;
        beam_term_t next_acc = BEAM_TERM_NIL;
        if (buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                            2U, kv, &pair) != BEAM_OK ||
            buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                           pair, fixed_acc, &next_acc) != BEAM_OK) {
            vm->stats.heap_limit_kills++;
            *out_exit_reason = beam_make_atom(vm->a_heap_limit);
            *out_is_crash = 1;
            return BIF_FAIL_EXIT;
        }
        fixed_acc = next_acc;
    }

    /* Build conflict {K, V1, V2} list in Map1 order (backward loop). */
    beam_term_t snap = BEAM_TERM_NIL;
    for (uint32_t i = conf_cnt; i > 0U; i--) {
        uint32_t j = i - 1U;
        beam_term_t kvv[3] = { conf_k[j], conf_v1[j], conf_v2[j] };
        beam_term_t triple = BEAM_TERM_NIL;
        beam_term_t next_snap = BEAM_TERM_NIL;
        if (buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                            3U, kvv, &triple) != BEAM_OK ||
            buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                           triple, snap, &next_snap) != BEAM_OK) {
            vm->stats.heap_limit_kills++;
            *out_exit_reason = beam_make_atom(vm->a_heap_limit);
            *out_is_crash = 1;
            return BIF_FAIL_EXIT;
        }
        snap = next_snap;
    }

    beam_term_t first_triple = BEAM_TERM_NIL;
    beam_term_t rem = BEAM_TERM_NIL;
    beam_term_t k0 = BEAM_TERM_NIL, v1_0 = BEAM_TERM_NIL, v2_0 = BEAM_TERM_NIL;
    if (beam_buf_list_hd(proc->heap, proc->heap_top, snap, &first_triple) != BEAM_OK ||
        beam_buf_list_tl(proc->heap, proc->heap_top, snap, &rem) != BEAM_OK ||
        hof_triple_unpack(proc->heap, proc->heap_top, first_triple, &k0, &v1_0, &v2_0) != BEAM_OK) {
        *out_exit_reason = beam_make_atom(vm->a_badarg);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    if (proc->stack_top > BEAM_PROC_STACK_WORDS - BEAM_HOF_FRAME_WORDS) {
        *out_exit_reason = beam_make_atom(vm->a_system_limit);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    uint32_t base = proc->stack_top;
    uint32_t saved_mod = proc->cp_mod;
    uint32_t saved_pc = proc->cp_pc;
    proc->stack[base + 0U] = ((uint64_t)saved_mod << 32) | (uint64_t)saved_pc;
    stack_cp_set(proc, base + 0U);
    proc->stack[base + 1U] = fun_term;
    stack_cp_clear(proc, base + 1U);
    proc->stack[base + 2U] = rem;
    stack_cp_clear(proc, base + 2U);
    proc->stack[base + 3U] = fixed_acc;
    stack_cp_clear(proc, base + 3U);
    proc->stack[base + 4U] = k0;
    stack_cp_clear(proc, base + 4U);
    proc->stack_top = base + BEAM_HOF_FRAME_WORDS;

    proc->cp_mod = BEAM_HOF_MOD_ID;
    proc->cp_pc = hof_step;
    beam_term_t call_args[3] = { k0, v1_0, v2_0 };
    if (hof_prepare_call_args(vm, proc, fun_term, 3U, call_args) != BEAM_OK) {
        proc->cp_mod = saved_mod;
        proc->cp_pc = saved_pc;
        for (uint32_t i = base; i < proc->stack_top; i++) {
            proc->stack[i] = BEAM_TERM_NIL;
            stack_cp_clear(proc, i);
        }
        proc->stack_top = base;
        *out_exit_reason = beam_make_atom(vm->a_badarg);
        *out_is_crash = 1;
        return BIF_FAIL_EXIT;
    }
    return BIF_TAIL_JUMP;
}

static bif_status_t dispatch_bif(beam_vm_t *vm, beam_proc_t **proc_io,
                                 uint32_t mod_atom, uint32_t fun_atom, uint32_t arity,
                                 const beam_term_t *args, beam_term_t *out_res,
                                 beam_term_t *out_exit_reason,
                                 int *out_is_crash, int *out_has_detail,
                                 beam_term_t *out_detail, uint32_t live_x,
                                 int allow_tail_call,
                                 uint32_t root_slot, uint32_t root_gen) {
    beam_proc_t *proc = *proc_io;
    *out_is_crash = 0;
    *out_has_detail = 0;
    *out_detail = BEAM_TERM_NIL;
    /* --------------------------------------------------------------------- */
    /* Capability-only `rbt_cap` module (explicit host grants, zero ambient) */
    /* --------------------------------------------------------------------- */
    if (mod_atom == vm->a_rbt_cap) {
        if (fun_atom == vm->a_clock_ns && arity == 0U) {
            if (vm->caps.clock_now_ns == NULL) {
                vm->stats.cap_denials++;
                *out_exit_reason = beam_make_atom(vm->a_cap_denied);
                return BIF_FAIL_EXIT;
            }
            uint64_t ns = 0;
            if (vm->caps.clock_now_ns(vm->caps.ctx, &ns) != 0) {
                vm->stats.cap_denials++;
                *out_exit_reason = beam_make_atom(vm->a_cap_denied);
                return BIF_FAIL_EXIT;
            }
            vm->stats.cap_clock_calls++;
            /* Mask to positive 60-bit small integer range. */
            *out_res = beam_make_int((int64_t)(ns & 0x0FFFFFFFFFFFFFFFULL));
            return BIF_DONE;
        }
        if (fun_atom == vm->a_random && arity == 1U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t n = beam_get_int(args[0]);
            if (n < 0 || n > 64) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (vm->caps.get_random == NULL) {
                vm->stats.cap_denials++;
                *out_exit_reason = beam_make_atom(vm->a_cap_denied);
                return BIF_FAIL_EXIT;
            }
            uint8_t buf[64];
            beam_zero(buf, sizeof(buf));
            if (vm->caps.get_random(vm->caps.ctx, buf, (size_t)n) != 0) {
                vm->stats.cap_denials++;
                *out_exit_reason = beam_make_atom(vm->a_cap_denied);
                return BIF_FAIL_EXIT;
            }
            vm->stats.cap_random_calls++;
            uint32_t need = (uint32_t)(((uint32_t)n + 7U) / 8U + 1U);
            int hrc = ensure_heap_space(vm, proc_io, need, live_x);
            proc = *proc_io;
            if (hrc == BEAM_ERR_HEAP_FULL) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (hrc != BEAM_OK ||
                buf_alloc_bin(proc->heap, proc->heap_cap, &proc->heap_top,
                              buf, (uint32_t)n, out_res) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if (fun_atom == vm->a_pkg_open && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT ||
                beam_term_tag(args[1]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (vm->caps.pkg_open_asset == NULL) {
                vm->stats.cap_denials++;
                *out_exit_reason = beam_make_atom(vm->a_cap_denied);
                return BIF_FAIL_EXIT;
            }
            uint64_t hi = (uint64_t)beam_get_int(args[0]);
            uint64_t lo = (uint64_t)beam_get_int(args[1]);
            int64_t handle = 0;
            uint64_t size = 0;
            if (vm->caps.pkg_open_asset(vm->caps.ctx, hi, lo, &handle, &size) != 0 ||
                handle <= 0) {
                vm->stats.cap_denials++;
                *out_exit_reason = beam_make_atom(vm->a_cap_denied);
                return BIF_FAIL_EXIT;
            }
            vm->stats.cap_pkg_calls++;
            beam_term_t elems[3] = {
                beam_make_atom(vm->a_ok),
                beam_make_int(handle),
                beam_make_int((int64_t)(size & 0x0FFFFFFFFFFFFFFFULL))
            };
            int hrc = ensure_heap_space(vm, proc_io, 4U, live_x);
            proc = *proc_io;
            if (hrc == BEAM_ERR_HEAP_FULL) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (hrc != BEAM_OK ||
                buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                                3U, elems, out_res) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if (fun_atom == vm->a_pkg_open_bin && arity == 1U) {
            const uint8_t *bytes = NULL;
            uint32_t blen = 0U;
            if (beam_buf_bin_bytes(proc->heap, proc->heap_top, args[0], &bytes, &blen) != BEAM_OK ||
                blen != 16U) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (vm->caps.pkg_open_asset == NULL) {
                vm->stats.cap_denials++;
                *out_exit_reason = beam_make_atom(vm->a_cap_denied);
                return BIF_FAIL_EXIT;
            }
            uint64_t hi = ((uint64_t)bytes[0] << 56) | ((uint64_t)bytes[1] << 48) |
                          ((uint64_t)bytes[2] << 40) | ((uint64_t)bytes[3] << 32) |
                          ((uint64_t)bytes[4] << 24) | ((uint64_t)bytes[5] << 16) |
                          ((uint64_t)bytes[6] << 8)  | ((uint64_t)bytes[7]);
            uint64_t lo = ((uint64_t)bytes[8] << 56) | ((uint64_t)bytes[9] << 48) |
                          ((uint64_t)bytes[10] << 40) | ((uint64_t)bytes[11] << 32) |
                          ((uint64_t)bytes[12] << 24) | ((uint64_t)bytes[13] << 16) |
                          ((uint64_t)bytes[14] << 8)  | ((uint64_t)bytes[15]);
            int64_t handle = 0;
            uint64_t size = 0;
            if (vm->caps.pkg_open_asset(vm->caps.ctx, hi, lo, &handle, &size) != 0 ||
                handle <= 0) {
                vm->stats.cap_denials++;
                *out_exit_reason = beam_make_atom(vm->a_cap_denied);
                return BIF_FAIL_EXIT;
            }
            vm->stats.cap_pkg_bin_calls++;
            beam_term_t elems[3] = {
                beam_make_atom(vm->a_ok),
                beam_make_int(handle),
                beam_make_int((int64_t)(size & 0x0FFFFFFFFFFFFFFFULL))
            };
            int hrc = ensure_heap_space(vm, proc_io, 4U, live_x);
            proc = *proc_io;
            if (hrc == BEAM_ERR_HEAP_FULL) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (hrc != BEAM_OK ||
                buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                                3U, elems, out_res) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if (fun_atom == vm->a_pkg_read && arity == 3U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT ||
                beam_term_tag(args[1]) != BEAM_TT_INT ||
                beam_term_tag(args[2]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t handle = beam_get_int(args[0]);
            int64_t offset = beam_get_int(args[1]);
            int64_t max_len = beam_get_int(args[2]);
            if (handle <= 0 || offset < 0 || max_len < 0 ||
                max_len > (int64_t)BEAM_CAP_READ_MAX_BYTES) {
                return cap_make_error(vm, proc_io, vm->a_einval, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (vm->caps.pkg_read_asset == NULL) {
                vm->stats.cap_denials++;
                return cap_make_error(vm, proc_io, vm->a_cap_denied, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            uint8_t tmp[BEAM_CAP_READ_MAX_BYTES];
            beam_zero(tmp, sizeof(tmp));
            int64_t nread = 0;
            int rrc = vm->caps.pkg_read_asset(vm->caps.ctx, handle, (uint64_t)offset,
                                              tmp, (size_t)max_len, &nread);
            if (rrc != 0) {
                if (cap_err_is_denial(rrc)) {
                    vm->stats.cap_denials++;
                }
                return cap_make_error(vm, proc_io, cap_err_atom(vm, rrc), live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (nread < 0 || nread > max_len) {
                return cap_make_error(vm, proc_io, vm->a_einval, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            vm->stats.cap_pkg_read_calls++;
            uint32_t need = (uint32_t)(((uint32_t)nread + 7U) / 8U + 1U);
            int hrc = ensure_heap_space(vm, proc_io, need, live_x);
            proc = *proc_io;
            if (hrc == BEAM_ERR_HEAP_FULL) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (hrc != BEAM_OK ||
                buf_alloc_bin(proc->heap, proc->heap_cap, &proc->heap_top,
                              tmp, (uint32_t)nread, out_res) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if (fun_atom == vm->a_pkg_close && arity == 1U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t handle = beam_get_int(args[0]);
            if (handle <= 0) {
                return cap_make_error(vm, proc_io, vm->a_einval, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (vm->caps.pkg_close_asset == NULL) {
                vm->stats.cap_denials++;
                return cap_make_error(vm, proc_io, vm->a_cap_denied, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            int crc = vm->caps.pkg_close_asset(vm->caps.ctx, handle);
            if (crc != 0) {
                if (cap_err_is_denial(crc)) {
                    vm->stats.cap_denials++;
                }
                return cap_make_error(vm, proc_io, cap_err_atom(vm, crc), live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            vm->stats.cap_pkg_close_calls++;
            *out_res = beam_make_atom(vm->a_ok);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_log && arity == 1U) {
            uint8_t msg[BEAM_CAP_LOG_MAX_BYTES];
            size_t msg_len = 0U;
            int frc = flatten_log_iodata(proc->heap, proc->heap_top, args[0],
                                         msg, BEAM_CAP_LOG_MAX_BYTES, &msg_len, 0U);
            if (frc < 0) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (frc == 1) {
                return cap_make_error(vm, proc_io, vm->a_too_large, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (frc == 2) {
                return cap_make_error(vm, proc_io, vm->a_einval, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (vm->caps.write_log == NULL) {
                vm->stats.cap_denials++;
                return cap_make_error(vm, proc_io, vm->a_cap_denied, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            int64_t written = 0;
            int wrc = vm->caps.write_log(vm->caps.ctx, msg, msg_len, &written);
            if (wrc != 0) {
                if (cap_err_is_denial(wrc)) {
                    vm->stats.cap_denials++;
                }
                return cap_make_error(vm, proc_io, cap_err_atom(vm, wrc), live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (written < 0 || (size_t)written != msg_len) {
                return cap_make_error(vm, proc_io, vm->a_einval, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            vm->stats.cap_log_calls++;
            *out_res = beam_make_atom(vm->a_ok);
            return BIF_DONE;
        }
        /* Unknown rbt_cap function -> fail closed. */
        vm->stats.cap_denials++;
        *out_exit_reason = beam_make_atom(vm->a_cap_denied);
        return BIF_FAIL_EXIT;
    }

    /* --------------------------------------------------------------------- */
    /* Capability-only `rbt_vfs` module (VfsScope 0x1014..0x101E)            */
    /* --------------------------------------------------------------------- */
    if (mod_atom == vm->a_rbt_vfs) {
        if (fun_atom == vm->a_open && arity == 3U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT ||
                beam_term_tag(args[2]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t cap_i = beam_get_int(args[0]);
            int64_t rights_i = beam_get_int(args[2]);
            uint8_t path[BEAM_VFS_MAX_PATH_BYTES];
            size_t path_len = 0U;
            int prc = flatten_vfs_iodata(proc->heap, proc->heap_top, args[1],
                                         path, BEAM_VFS_MAX_PATH_BYTES, &path_len, 0U);
            if (prc < 0) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (prc == 1) {
                return cap_make_error(vm, proc_io, vm->a_einval, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (cap_i <= 0) {
                vm->stats.cap_denials++;
                return cap_make_error(vm, proc_io, vm->a_eperm, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (rights_i <= 0 ||
                ((uint64_t)rights_i & ~(uint64_t)(BEAM_VFS_RIGHT_READ | BEAM_VFS_RIGHT_WRITE)) != 0ULL) {
                return cap_make_error(vm, proc_io, vm->a_einval, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (vm->caps.vfs_open == NULL) {
                vm->stats.cap_denials++;
                return cap_make_error(vm, proc_io, vm->a_eperm, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            int slot = vfs_find_free_slot(vm);
            if (slot < 0) {
                return cap_make_error(vm, proc_io, vm->a_enomem, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            int64_t pal_fd = 0;
            int orc = vm->caps.vfs_open(vm->caps.ctx, (uint64_t)cap_i,
                                        (const char *)path, path_len,
                                        (uint32_t)rights_i, &pal_fd);
            if (orc != 0 || pal_fd <= 0) {
                if (orc == 0) {
                    orc = -BEAM_CAP_ERR_INVAL;
                }
                if (cap_err_is_denial(orc)) {
                    vm->stats.cap_denials++;
                }
                return cap_make_error(vm, proc_io, vfs_err_atom(vm, orc), live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            uint64_t handle_id = vm->next_vfs_handle++;
            if (vm->next_vfs_handle == 0ULL ||
                vm->next_vfs_handle > 0x0FFFFFFFFFFFFFFFULL) {
                vm->next_vfs_handle = 1ULL;
            }
            vm->vfs_fds[slot].used = 1U;
            vm->vfs_fds[slot].rights = (uint32_t)rights_i;
            vm->vfs_fds[slot].handle_id = handle_id;
            vm->vfs_fds[slot].vfs_cap = (uint64_t)cap_i;
            vm->vfs_fds[slot].pal_fd = pal_fd;
            vm->vfs_fds[slot].offset = 0ULL;
            vm->stats.vfs_open_calls++;
            return cap_make_ok_tuple(vm, proc_io, beam_make_int((int64_t)handle_id),
                                     live_x, out_res, out_exit_reason, out_is_crash);
        }
        if (fun_atom == vm->a_read && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT ||
                beam_term_tag(args[1]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t h_i = beam_get_int(args[0]);
            int64_t max_len = beam_get_int(args[1]);
            int slot = (h_i > 0) ? vfs_find_fd_slot(vm, (uint64_t)h_i) : -1;
            if (slot < 0) {
                return cap_make_error(vm, proc_io, vm->a_ebadf, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (max_len < 0 || max_len > (int64_t)BEAM_VFS_MAX_READ_BYTES) {
                return cap_make_error(vm, proc_io, vm->a_einval, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (vm->caps.vfs_read == NULL) {
                vm->stats.cap_denials++;
                return cap_make_error(vm, proc_io, vm->a_eperm, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            uint8_t tmp[BEAM_VFS_MAX_READ_BYTES];
            beam_zero(tmp, sizeof(tmp));
            int64_t nread = 0;
            int rrc = vm->caps.vfs_read(vm->caps.ctx, vm->vfs_fds[slot].vfs_cap,
                                        vm->vfs_fds[slot].pal_fd,
                                        vm->vfs_fds[slot].offset,
                                        tmp, (size_t)max_len, &nread);
            if (rrc != 0) {
                if (cap_err_is_denial(rrc)) {
                    vm->stats.cap_denials++;
                }
                return cap_make_error(vm, proc_io, vfs_err_atom(vm, rrc), live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (nread < 0 || nread > max_len) {
                return cap_make_error(vm, proc_io, vm->a_einval, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            vm->vfs_fds[slot].offset += (uint64_t)nread;
            vm->stats.vfs_read_calls++;
            uint32_t bin_words = (uint32_t)(((uint32_t)nread + 7U) / 8U + 1U);
            int hrc = ensure_heap_space(vm, proc_io, bin_words + 3U, live_x);
            proc = *proc_io;
            if (hrc == BEAM_ERR_HEAP_FULL) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t bin_term = BEAM_TERM_NIL;
            if (hrc != BEAM_OK ||
                buf_alloc_bin(proc->heap, proc->heap_cap, &proc->heap_top,
                              tmp, (uint32_t)nread, &bin_term) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t elems[2] = { beam_make_atom(vm->a_ok), bin_term };
            if (buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                                2U, elems, out_res) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if (fun_atom == vm->a_write && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t h_i = beam_get_int(args[0]);
            uint8_t data[BEAM_VFS_MAX_WRITE_BYTES];
            size_t data_len = 0U;
            int drc = flatten_vfs_iodata(proc->heap, proc->heap_top, args[1],
                                         data, BEAM_VFS_MAX_WRITE_BYTES, &data_len, 0U);
            if (drc < 0) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (drc == 1) {
                return cap_make_error(vm, proc_io, vm->a_enomem, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            int slot = (h_i > 0) ? vfs_find_fd_slot(vm, (uint64_t)h_i) : -1;
            if (slot < 0) {
                return cap_make_error(vm, proc_io, vm->a_ebadf, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (vm->caps.vfs_write == NULL) {
                vm->stats.cap_denials++;
                return cap_make_error(vm, proc_io, vm->a_eperm, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            int64_t written = 0;
            int wrc = vm->caps.vfs_write(vm->caps.ctx, vm->vfs_fds[slot].vfs_cap,
                                         vm->vfs_fds[slot].pal_fd,
                                         vm->vfs_fds[slot].offset,
                                         data, data_len, &written);
            if (wrc != 0) {
                if (cap_err_is_denial(wrc)) {
                    vm->stats.cap_denials++;
                }
                return cap_make_error(vm, proc_io, vfs_err_atom(vm, wrc), live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (written < 0 || (size_t)written > data_len) {
                return cap_make_error(vm, proc_io, vm->a_einval, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            vm->vfs_fds[slot].offset += (uint64_t)written;
            vm->stats.vfs_write_calls++;
            return cap_make_ok_tuple(vm, proc_io, beam_make_int(written),
                                     live_x, out_res, out_exit_reason, out_is_crash);
        }
        if (fun_atom == vm->a_stat && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t cap_i = beam_get_int(args[0]);
            uint8_t path[BEAM_VFS_MAX_PATH_BYTES];
            size_t path_len = 0U;
            int prc = flatten_vfs_iodata(proc->heap, proc->heap_top, args[1],
                                         path, BEAM_VFS_MAX_PATH_BYTES, &path_len, 0U);
            if (prc < 0) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (prc == 1) {
                return cap_make_error(vm, proc_io, vm->a_einval, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (cap_i <= 0 || vm->caps.vfs_stat == NULL) {
                vm->stats.cap_denials++;
                return cap_make_error(vm, proc_io, vm->a_eperm, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            beam_vfs_stat_t st;
            beam_zero(&st, sizeof(st));
            int src = vm->caps.vfs_stat(vm->caps.ctx, (uint64_t)cap_i,
                                        (const char *)path, path_len, &st);
            if (src != 0) {
                if (cap_err_is_denial(src)) {
                    vm->stats.cap_denials++;
                }
                return cap_make_error(vm, proc_io, vfs_err_atom(vm, src), live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            vm->stats.vfs_stat_calls++;
            int hrc = ensure_heap_space(vm, proc_io, 6U, live_x);
            proc = *proc_io;
            if (hrc == BEAM_ERR_HEAP_FULL) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t inner[2] = {
                beam_make_atom(st.is_dir ? vm->a_dir : vm->a_file),
                beam_make_int(st.size & 0x0FFFFFFFFFFFFFFFULL)
            };
            beam_term_t inner_t = BEAM_TERM_NIL;
            if (hrc != BEAM_OK ||
                buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                                2U, inner, &inner_t) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t outer[2] = { beam_make_atom(vm->a_ok), inner_t };
            if (buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                                2U, outer, out_res) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if (fun_atom == vm->a_close && arity == 1U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t h_i = beam_get_int(args[0]);
            int slot = (h_i > 0) ? vfs_find_fd_slot(vm, (uint64_t)h_i) : -1;
            if (slot < 0) {
                return cap_make_error(vm, proc_io, vm->a_ebadf, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (vm->caps.vfs_close == NULL) {
                vm->stats.cap_denials++;
                return cap_make_error(vm, proc_io, vm->a_eperm, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            uint64_t cap = vm->vfs_fds[slot].vfs_cap;
            int64_t pal_fd = vm->vfs_fds[slot].pal_fd;
            int crc = vm->caps.vfs_close(vm->caps.ctx, cap, pal_fd);
            if (crc != 0) {
                if (cap_err_is_denial(crc)) {
                    vm->stats.cap_denials++;
                }
                if (crc == -BEAM_CAP_ERR_REVOKED) {
                    beam_zero(&vm->vfs_fds[slot], sizeof(vm->vfs_fds[slot]));
                }
                return cap_make_error(vm, proc_io, vfs_err_atom(vm, crc), live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            beam_zero(&vm->vfs_fds[slot], sizeof(vm->vfs_fds[slot]));
            vm->stats.vfs_close_calls++;
            *out_res = beam_make_atom(vm->a_ok);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_unlink && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t cap_i = beam_get_int(args[0]);
            uint8_t path[BEAM_VFS_MAX_PATH_BYTES];
            size_t path_len = 0U;
            int prc = flatten_vfs_iodata(proc->heap, proc->heap_top, args[1],
                                         path, BEAM_VFS_MAX_PATH_BYTES, &path_len, 0U);
            if (prc < 0) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (prc == 1) {
                return cap_make_error(vm, proc_io, vm->a_einval, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (cap_i <= 0 || vm->caps.vfs_unlink == NULL) {
                vm->stats.cap_denials++;
                return cap_make_error(vm, proc_io, vm->a_eperm, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            int urc = vm->caps.vfs_unlink(vm->caps.ctx, (uint64_t)cap_i,
                                          (const char *)path, path_len);
            if (urc != 0) {
                if (cap_err_is_denial(urc)) {
                    vm->stats.cap_denials++;
                }
                return cap_make_error(vm, proc_io, vfs_err_atom(vm, urc), live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            vm->stats.vfs_unlink_calls++;
            *out_res = beam_make_atom(vm->a_ok);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_mkdir && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t cap_i = beam_get_int(args[0]);
            uint8_t path[BEAM_VFS_MAX_PATH_BYTES];
            size_t path_len = 0U;
            int prc = flatten_vfs_iodata(proc->heap, proc->heap_top, args[1],
                                         path, BEAM_VFS_MAX_PATH_BYTES, &path_len, 0U);
            if (prc < 0) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (prc == 1) {
                return cap_make_error(vm, proc_io, vm->a_einval, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (cap_i <= 0 || vm->caps.vfs_mkdir == NULL) {
                vm->stats.cap_denials++;
                return cap_make_error(vm, proc_io, vm->a_eperm, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            int mrc = vm->caps.vfs_mkdir(vm->caps.ctx, (uint64_t)cap_i,
                                         (const char *)path, path_len);
            if (mrc != 0) {
                if (cap_err_is_denial(mrc)) {
                    vm->stats.cap_denials++;
                }
                return cap_make_error(vm, proc_io, vfs_err_atom(vm, mrc), live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            vm->stats.vfs_mkdir_calls++;
            *out_res = beam_make_atom(vm->a_ok);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_list && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t cap_i = beam_get_int(args[0]);
            uint8_t path[BEAM_VFS_MAX_PATH_BYTES];
            size_t path_len = 0U;
            int prc = flatten_vfs_iodata(proc->heap, proc->heap_top, args[1],
                                         path, BEAM_VFS_MAX_PATH_BYTES, &path_len, 0U);
            if (prc < 0) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (prc == 1) {
                return cap_make_error(vm, proc_io, vm->a_einval, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (cap_i <= 0 || vm->caps.vfs_list == NULL) {
                vm->stats.cap_denials++;
                return cap_make_error(vm, proc_io, vm->a_eperm, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            beam_zero(vm->vfs_list_scratch, sizeof(vm->vfs_list_scratch));
            uint64_t count = 0ULL;
            uint64_t total = 0ULL;
            int lrc = vm->caps.vfs_list(vm->caps.ctx, (uint64_t)cap_i,
                                        (const char *)path, path_len,
                                        vm->vfs_list_scratch, BEAM_VFS_MAX_LIST_ENTRIES,
                                        &count, &total);
            if (lrc != 0) {
                if (cap_err_is_denial(lrc)) {
                    vm->stats.cap_denials++;
                }
                return cap_make_error(vm, proc_io, vfs_err_atom(vm, lrc), live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (count > BEAM_VFS_MAX_LIST_ENTRIES) {
                count = BEAM_VFS_MAX_LIST_ENTRIES;
            }
            vm->stats.vfs_list_calls++;
            uint32_t need = 3U;
            for (uint64_t i = 0ULL; i < count; i++) {
                uint32_t nlen = vm->vfs_list_scratch[i].name_len;
                if (nlen > BEAM_VFS_NAME_MAX) {
                    nlen = BEAM_VFS_NAME_MAX;
                }
                need += ((nlen + 7U) / 8U) + 1U + 4U + 2U;
            }
            int hrc = ensure_heap_space(vm, proc_io, need, live_x);
            proc = *proc_io;
            if (hrc == BEAM_ERR_HEAP_FULL) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (hrc != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t list_acc = BEAM_TERM_NIL;
            for (uint64_t i = count; i > 0ULL; i--) {
                const beam_vfs_dirent_t *de = &vm->vfs_list_scratch[i - 1ULL];
                uint32_t nlen = de->name_len;
                if (nlen > BEAM_VFS_NAME_MAX) {
                    nlen = BEAM_VFS_NAME_MAX;
                }
                beam_term_t name_bin = BEAM_TERM_NIL;
                if (buf_alloc_bin(proc->heap, proc->heap_cap, &proc->heap_top,
                                  (const uint8_t *)de->name, nlen, &name_bin) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                beam_term_t entry_elems[3] = {
                    name_bin,
                    beam_make_atom(de->is_dir ? vm->a_dir : vm->a_file),
                    beam_make_int(de->size & 0x0FFFFFFFFFFFFFFFULL)
                };
                beam_term_t entry_t = BEAM_TERM_NIL;
                if (buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                                    3U, entry_elems, &entry_t) != BEAM_OK ||
                    buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                                   entry_t, list_acc, &list_acc) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
            }
            beam_term_t outer[2] = { beam_make_atom(vm->a_ok), list_acc };
            if (buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                                2U, outer, out_res) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if (fun_atom == vm->a_revoke && arity == 1U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t cap_i = beam_get_int(args[0]);
            if (cap_i <= 0 || vm->caps.vfs_revoke == NULL) {
                vm->stats.cap_denials++;
                return cap_make_error(vm, proc_io, vm->a_eperm, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            int rrc = vm->caps.vfs_revoke(vm->caps.ctx, (uint64_t)cap_i);
            if (rrc != 0) {
                if (cap_err_is_denial(rrc)) {
                    vm->stats.cap_denials++;
                }
                return cap_make_error(vm, proc_io, vfs_err_atom(vm, rrc), live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            vm->stats.vfs_revoke_calls++;
            *out_res = beam_make_atom(vm->a_ok);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_rename && arity == 3U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t cap_i = beam_get_int(args[0]);
            uint8_t old_path[BEAM_VFS_MAX_PATH_BYTES];
            uint8_t new_path[BEAM_VFS_MAX_PATH_BYTES];
            size_t old_len = 0U, new_len = 0U;
            int orc = flatten_vfs_iodata(proc->heap, proc->heap_top, args[1],
                                         old_path, BEAM_VFS_MAX_PATH_BYTES, &old_len, 0U);
            int nrc = flatten_vfs_iodata(proc->heap, proc->heap_top, args[2],
                                         new_path, BEAM_VFS_MAX_PATH_BYTES, &new_len, 0U);
            if (orc < 0 || nrc < 0) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (orc == 1 || nrc == 1) {
                return cap_make_error(vm, proc_io, vm->a_einval, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (cap_i <= 0 || vm->caps.vfs_rename == NULL) {
                vm->stats.cap_denials++;
                return cap_make_error(vm, proc_io, vm->a_eperm, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            int rrc = vm->caps.vfs_rename(vm->caps.ctx, (uint64_t)cap_i,
                                          (const char *)old_path, old_len,
                                          (const char *)new_path, new_len);
            if (rrc != 0) {
                if (cap_err_is_denial(rrc)) {
                    vm->stats.cap_denials++;
                }
                return cap_make_error(vm, proc_io, vfs_err_atom(vm, rrc), live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            vm->stats.vfs_rename_calls++;
            *out_res = beam_make_atom(vm->a_ok);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_truncate && arity == 3U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT ||
                beam_term_tag(args[1]) != BEAM_TT_INT ||
                beam_term_tag(args[2]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t cap_i = beam_get_int(args[0]);
            int64_t h_i = beam_get_int(args[1]);
            int64_t new_size = beam_get_int(args[2]);
            if (cap_i <= 0) {
                vm->stats.cap_denials++;
                return cap_make_error(vm, proc_io, vm->a_eperm, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            int slot = (h_i > 0) ? vfs_find_fd_slot(vm, (uint64_t)h_i) : -1;
            if (slot < 0) {
                return cap_make_error(vm, proc_io, vm->a_ebadf, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if ((uint64_t)cap_i != vm->vfs_fds[slot].vfs_cap) {
                vm->stats.cap_denials++;
                return cap_make_error(vm, proc_io, vm->a_eperm, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (new_size < 0) {
                return cap_make_error(vm, proc_io, vm->a_einval, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (vm->caps.vfs_truncate == NULL) {
                vm->stats.cap_denials++;
                return cap_make_error(vm, proc_io, vm->a_eperm, live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            int trc = vm->caps.vfs_truncate(vm->caps.ctx, (uint64_t)cap_i,
                                            vm->vfs_fds[slot].pal_fd, (uint64_t)new_size);
            if (trc != 0) {
                if (cap_err_is_denial(trc)) {
                    vm->stats.cap_denials++;
                }
                return cap_make_error(vm, proc_io, vfs_err_atom(vm, trc), live_x,
                                      out_res, out_exit_reason, out_is_crash);
            }
            if (vm->vfs_fds[slot].offset > (uint64_t)new_size) {
                vm->vfs_fds[slot].offset = (uint64_t)new_size;
            }
            vm->stats.vfs_truncate_calls++;
            *out_res = beam_make_atom(vm->a_ok);
            return BIF_DONE;
        }
        /* Unknown rbt_vfs function -> fail closed. */
        vm->stats.cap_denials++;
        *out_exit_reason = beam_make_atom(vm->a_cap_denied);
        return BIF_FAIL_EXIT;
    }

    /* --------------------------------------------------------------------- */
    /* Allowlisted `erlang` BIFs                                             */
    /* --------------------------------------------------------------------- */
    if (mod_atom == vm->a_erlang) {
        uint8_t flen = 0;
        const char *fname = beam_vm_atom_name(vm, fun_atom, &flen);
        if (fname == NULL) {
            vm->stats.cap_denials++;
            *out_exit_reason = beam_make_atom(vm->a_cap_denied);
            return BIF_FAIL_EXIT;
        }

        if (beam_bytes_eq(fname, flen, "self", 4U) && arity == 0U) {
            *out_res = beam_make_pid(proc->slot, proc->gen);
            return BIF_DONE;
        }
        if (beam_bytes_eq(fname, flen, "make_ref", 8U) && arity == 0U) {
            if (vm->next_ref == 0ULL || (vm->next_ref >> 61) != 0ULL) {
                *out_exit_reason = beam_make_atom(vm->a_system_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint64_t ref_id = vm->next_ref++;
            *out_res = beam_make_ref(ref_id);
            return BIF_DONE;
        }
        if (beam_bytes_eq(fname, flen, "+", 1U) && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT || beam_term_tag(args[1]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarith);
                return BIF_FAIL_EXIT;
            }
            *out_res = beam_make_int(beam_get_int(args[0]) + beam_get_int(args[1]));
            return BIF_DONE;
        }
        if (beam_bytes_eq(fname, flen, "-", 1U) && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT || beam_term_tag(args[1]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarith);
                return BIF_FAIL_EXIT;
            }
            *out_res = beam_make_int(beam_get_int(args[0]) - beam_get_int(args[1]));
            return BIF_DONE;
        }
        if (beam_bytes_eq(fname, flen, "-", 1U) && arity == 1U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarith);
                return BIF_FAIL_EXIT;
            }
            *out_res = beam_make_int(-beam_get_int(args[0]));
            return BIF_DONE;
        }
        if (beam_bytes_eq(fname, flen, "*", 1U) && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT || beam_term_tag(args[1]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarith);
                return BIF_FAIL_EXIT;
            }
            *out_res = beam_make_int(beam_get_int(args[0]) * beam_get_int(args[1]));
            return BIF_DONE;
        }
        if (beam_bytes_eq(fname, flen, "div", 3U) && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT || beam_term_tag(args[1]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarith);
                return BIF_FAIL_EXIT;
            }
            int64_t b = beam_get_int(args[1]);
            if (b == 0) {
                *out_exit_reason = beam_make_atom(vm->a_badarith);
                return BIF_FAIL_EXIT;
            }
            *out_res = beam_make_int(beam_get_int(args[0]) / b);
            return BIF_DONE;
        }
        if (beam_bytes_eq(fname, flen, "rem", 3U) && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT || beam_term_tag(args[1]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarith);
                return BIF_FAIL_EXIT;
            }
            int64_t b = beam_get_int(args[1]);
            if (b == 0) {
                *out_exit_reason = beam_make_atom(vm->a_badarith);
                return BIF_FAIL_EXIT;
            }
            *out_res = beam_make_int(beam_get_int(args[0]) % b);
            return BIF_DONE;
        }
        if ((beam_bytes_eq(fname, flen, "=:=", 3U) || beam_bytes_eq(fname, flen, "==", 2U)) &&
            arity == 2U) {
            int eq = term_eq(proc->heap, proc->heap_top, args[0],
                             proc->heap, proc->heap_top, args[1], 0U);
            *out_res = beam_make_atom(eq ? vm->a_true : vm->a_false);
            return BIF_DONE;
        }
        if ((beam_bytes_eq(fname, flen, "=/=", 3U) || beam_bytes_eq(fname, flen, "/=", 2U)) &&
            arity == 2U) {
            int eq = term_eq(proc->heap, proc->heap_top, args[0],
                             proc->heap, proc->heap_top, args[1], 0U);
            *out_res = beam_make_atom(eq ? vm->a_false : vm->a_true);
            return BIF_DONE;
        }
        if ((beam_bytes_eq(fname, flen, "<", 1U) ||
             beam_bytes_eq(fname, flen, ">", 1U) ||
             beam_bytes_eq(fname, flen, "=<", 2U) ||
             beam_bytes_eq(fname, flen, ">=", 2U)) && arity == 2U) {
            int c = 0;
            if (beam_term_tag(args[0]) == BEAM_TT_INT &&
                beam_term_tag(args[1]) == BEAM_TT_INT) {
                int64_t ia = beam_get_int(args[0]);
                int64_t ib = beam_get_int(args[1]);
                c = (ia < ib) ? -1 : ((ia > ib) ? 1 : 0);
            } else {
                int crc = beam_term_cmp(vm, proc->heap, proc->heap_top, args[0],
                                        proc->heap, proc->heap_top, args[1], &c);
                if (crc != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
            }
            int ok = 0;
            if (fname[0] == '<') {
                ok = (c < 0);
            } else if (fname[0] == '=') {
                ok = (c <= 0);
            } else if (flen == 1U) {
                ok = (c > 0);
            } else {
                ok = (c >= 0);
            }
            *out_res = beam_make_atom(ok ? vm->a_true : vm->a_false);
            return BIF_DONE;
        }
        if ((beam_bytes_eq(fname, flen, "spawn", 5U) ||
             beam_bytes_eq(fname, flen, "spawn_link", 10U) ||
             beam_bytes_eq(fname, flen, "spawn_monitor", 13U)) && arity == 3U) {
            if (beam_term_tag(args[0]) != BEAM_TT_ATOM ||
                beam_term_tag(args[1]) != BEAM_TT_ATOM) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                return BIF_FAIL_EXIT;
            }
            uint32_t tmod_idx = 0;
            if (find_module_by_atom(vm, beam_get_atom(args[0]), &tmod_idx) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_undef);
                return BIF_FAIL_EXIT;
            }
            beam_term_t argv[BEAM_NUM_X_REGS];
            uint32_t argc = 0;
            if (unpack_list_args(proc, args[2], argv, BEAM_NUM_X_REGS, &argc) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                return BIF_FAIL_EXIT;
            }
            uint32_t tlbl = 0;
            if (find_export_by_atom(&vm->modules[tmod_idx], beam_get_atom(args[1]),
                                    argc, &tlbl) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_undef);
                return BIF_FAIL_EXIT;
            }
            beam_proc_t *child = NULL;
            if (spawn_internal(vm, tmod_idx, tlbl, argc, argv,
                               proc->heap, proc->heap_top, &child) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                return BIF_FAIL_EXIT;
            }
            beam_term_t cpid = beam_make_pid(child->slot, child->gen);
            if (beam_bytes_eq(fname, flen, "spawn_link", 10U)) {
                add_link(vm, proc->slot, proc->gen, child->slot, child->gen);
                *out_res = cpid;
                return BIF_DONE;
            }
            if (beam_bytes_eq(fname, flen, "spawn_monitor", 13U)) {
                uint64_t ref_id = 0;
                add_monitor(vm, proc, cpid, &ref_id);
                beam_term_t elems[2] = { cpid, beam_make_ref(ref_id) };
                int hrc = ensure_heap_space(vm, proc_io, 3U, live_x);
                proc = *proc_io;
                if (hrc == BEAM_ERR_HEAP_FULL) {
                    vm->stats.heap_limit_kills++;
                    *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                if (hrc != BEAM_OK ||
                    buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                                    2U, elems, out_res) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                return BIF_DONE;
            }
            *out_res = cpid;
            return BIF_DONE;
        }
        if (beam_bytes_eq(fname, flen, "link", 4U) && arity == 1U) {
            if (beam_term_tag(args[0]) != BEAM_TT_PID) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                return BIF_FAIL_EXIT;
            }
            beam_proc_t *target = lookup_live_pid(vm, args[0]);
            if (target == NULL) {
                if (proc->trap_exit) {
                    send_exit_msg(vm, proc, args[0], beam_make_atom(vm->a_noproc), NULL, 0U);
                } else {
                    *out_exit_reason = beam_make_atom(vm->a_noproc);
                    return BIF_FAIL_EXIT;
                }
            } else {
                add_link(vm, proc->slot, proc->gen, target->slot, target->gen);
            }
            *out_res = beam_make_atom(vm->a_true);
            return BIF_DONE;
        }
        if (beam_bytes_eq(fname, flen, "monitor", 7U) && arity == 2U) {
            if (args[0] != beam_make_atom(vm->a_process) ||
                beam_term_tag(args[1]) != BEAM_TT_PID) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                return BIF_FAIL_EXIT;
            }
            uint64_t ref_id = 0;
            add_monitor(vm, proc, args[1], &ref_id);
            *out_res = beam_make_ref(ref_id);
            return BIF_DONE;
        }
        if (beam_bytes_eq(fname, flen, "demonitor", 9U) && (arity == 1U || arity == 2U)) {
            if (beam_term_tag(args[0]) != BEAM_TT_REF) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int opt_flush = 0;
            int opt_info = 0;
            if (arity == 2U) {
                beam_term_t cur = args[1];
                uint32_t steps = 0U;
                uint32_t max_steps = (proc->heap_top / 2U) + 1U;
                beam_term_t flush_atom = beam_make_atom(vm->a_flush);
                beam_term_t info_atom = beam_make_atom(vm->a_info);
                while (cur != BEAM_TERM_NIL) {
                    if (beam_term_tag(cur) != BEAM_TT_LIST || steps++ >= max_steps) {
                        *out_exit_reason = beam_make_atom(vm->a_badarg);
                        *out_is_crash = 1;
                        return BIF_FAIL_EXIT;
                    }
                    beam_term_t hd = BEAM_TERM_NIL, tl = BEAM_TERM_NIL;
                    if (beam_buf_list_hd(proc->heap, proc->heap_top, cur, &hd) != BEAM_OK ||
                        beam_buf_list_tl(proc->heap, proc->heap_top, cur, &tl) != BEAM_OK) {
                        *out_exit_reason = beam_make_atom(vm->a_badarg);
                        *out_is_crash = 1;
                        return BIF_FAIL_EXIT;
                    }
                    if (hd == flush_atom) {
                        opt_flush = 1;
                    } else if (hd == info_atom) {
                        opt_info = 1;
                    } else {
                        *out_exit_reason = beam_make_atom(vm->a_badarg);
                        *out_is_crash = 1;
                        return BIF_FAIL_EXIT;
                    }
                    cur = tl;
                }
            }
            uint64_t ref_id = beam_get_ref(args[0]);
            int existed = 0;
            for (uint32_t i = 0U; i < BEAM_MAX_MONITORS; i++) {
                beam_monitor_t *m = &vm->monitors[i];
                if (m->used &&
                    m->ref_id == ref_id &&
                    m->watcher_slot == proc->slot &&
                    m->watcher_gen == proc->gen) {
                    m->used = 0U;
                    m->ref_id = 0ULL;
                    m->watcher_slot = 0U;
                    m->watcher_gen = 0U;
                    m->target_slot = 0U;
                    m->target_gen = 0U;
                    existed = 1;
                    break;
                }
            }
            if (opt_flush && !existed) {
                (void)demonitor_flush_down(vm, proc, args[0]);
            }
            *out_res = beam_make_atom((!opt_info || existed) ? vm->a_true : vm->a_false);
            return BIF_DONE;
        }
        if (beam_bytes_eq(fname, flen, "exit", 4U) && arity == 1U) {
            *out_exit_reason = args[0];
            return BIF_FAIL_EXIT;
        }
        if (beam_bytes_eq(fname, flen, "exit", 4U) && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_PID) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                return BIF_FAIL_EXIT;
            }
            if (beam_pid_slot(args[0]) == proc->slot &&
                beam_pid_gen(args[0]) == proc->gen) {
                *out_exit_reason = args[1];
                return BIF_FAIL_EXIT;
            }
            beam_proc_t *target = lookup_live_pid(vm, args[0]);
            if (target != NULL) {
                beam_term_t from = beam_make_pid(proc->slot, proc->gen);
                if (args[1] == beam_make_atom(vm->a_kill)) {
                    terminate_proc(vm, target, beam_make_atom(vm->a_killed),
                                   BEAM_TERM_NIL, 0, root_slot, root_gen);
                } else if (target->trap_exit) {
                    send_exit_msg(vm, target, from, args[1], proc->heap, proc->heap_top);
                } else if (args[1] != beam_make_atom(vm->a_normal)) {
                    terminate_proc(vm, target, args[1],
                                   BEAM_TERM_NIL, 0, root_slot, root_gen);
                }
            }
            *out_res = beam_make_atom(vm->a_true);
            return BIF_DONE;
        }
        if (beam_bytes_eq(fname, flen, "process_flag", 12U) && arity == 2U) {
            if (args[0] == beam_make_atom(vm->a_trap_exit) &&
                (args[1] == beam_make_atom(vm->a_true) ||
                 args[1] == beam_make_atom(vm->a_false))) {
                uint8_t prev = proc->trap_exit;
                proc->trap_exit = (args[1] == beam_make_atom(vm->a_true)) ? 1U : 0U;
                *out_res = beam_make_atom(prev ? vm->a_true : vm->a_false);
                return BIF_DONE;
            }
            *out_exit_reason = beam_make_atom(vm->a_badarg);
            return BIF_FAIL_EXIT;
        }
        if (beam_bytes_eq(fname, flen, "error", 5U) && arity == 1U) {
            *out_exit_reason = args[0];
            *out_is_crash = (beam_term_tag(args[0]) == BEAM_TT_ATOM) ? 1 : 0;
            return BIF_FAIL_EXIT;
        }
        if (beam_bytes_eq(fname, flen, "byte_size", 9U) && arity == 1U) {
            if (beam_term_tag(args[0]) != BEAM_TT_BIN) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                return BIF_FAIL_EXIT;
            }
            uint32_t off = beam_boxed_off(args[0]);
            if (off >= proc->heap_top) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                return BIF_FAIL_EXIT;
            }
            *out_res = beam_make_int((int64_t)proc->heap[off]);
            return BIF_DONE;
        }
        if (beam_bytes_eq(fname, flen, "tuple_size", 10U) && arity == 1U) {
            uint32_t ar = 0;
            if (beam_buf_tuple_arity(proc->heap, proc->heap_top, args[0], &ar) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                return BIF_FAIL_EXIT;
            }
            *out_res = beam_make_int((int64_t)ar);
            return BIF_DONE;
        }
        if (beam_bytes_eq(fname, flen, "is_map", 6U) && arity == 1U) {
            *out_res = beam_make_atom(
                term_is_map(proc->heap, proc->heap_top, args[0], NULL, NULL)
                    ? vm->a_true : vm->a_false);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_length && arity == 1U) {
            uint32_t len = 0U;
            if (lists_validate_proper(proc->heap, proc->heap_top, args[0], &len) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            *out_res = beam_make_int((int64_t)len);
            return BIF_DONE;
        }
        if (beam_bytes_eq(fname, flen, "map_size", 8U) && arity == 1U) {
            uint32_t sz = 0U;
            if (beam_buf_map_size(proc->heap, proc->heap_top, args[0], &sz) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            *out_res = beam_make_int((int64_t)sz);
            return BIF_DONE;
        }
        if (beam_bytes_eq(fname, flen, "element", 7U) && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                return BIF_FAIL_EXIT;
            }
            int64_t idx = beam_get_int(args[0]);
            if (idx < 1 || beam_buf_tuple_elem(proc->heap, proc->heap_top,
                                               args[1], (uint32_t)(idx - 1), out_res) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if (beam_bytes_eq(fname, flen, "send", 4U) && arity == 2U) {
            beam_proc_t *dst = lookup_live_pid(vm, args[0]);
            if (dst != NULL) {
                int rc = enqueue_msg(vm, dst, args[1], proc->heap, proc->heap_top);
                if (rc != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    return BIF_FAIL_EXIT;
                }
            }
            *out_res = args[1];
            return BIF_DONE;
        }
        /* Any unknown erlang:* function (open_port, halt, load_nif, ...) -> DENIED. */
        vm->stats.cap_denials++;
        *out_exit_reason = beam_make_atom(vm->a_cap_denied);
        return BIF_FAIL_EXIT;
    }

    /* --------------------------------------------------------------------- */
    /* Minimal `maps` BIFs (badmap/badkey semantics matching OTP).           */
    /* --------------------------------------------------------------------- */
    if (mod_atom == vm->a_maps) {
        if (fun_atom == vm->a_size && arity == 1U) {
            uint32_t off = 0U, cnt = 0U;
            if (!term_is_map(proc->heap, proc->heap_top, args[0], &off, &cnt)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = args[0];
                return BIF_FAIL_EXIT;
            }
            *out_res = beam_make_int((int64_t)cnt);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_is_key && arity == 2U) {
            uint32_t off = 0U, cnt = 0U;
            if (!term_is_map(proc->heap, proc->heap_top, args[1], &off, &cnt)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = args[1];
                return BIF_FAIL_EXIT;
            }
            int found = 0;
            for (uint32_t j = 0; j < cnt; j++) {
                if (term_eq(proc->heap, proc->heap_top, proc->heap[off + 1U + 2U * j],
                            proc->heap, proc->heap_top, args[0], 0U)) {
                    found = 1;
                    break;
                }
            }
            *out_res = beam_make_atom(found ? vm->a_true : vm->a_false);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_get && arity == 2U) {
            uint32_t off = 0U, cnt = 0U;
            if (!term_is_map(proc->heap, proc->heap_top, args[1], &off, &cnt)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = args[1];
                return BIF_FAIL_EXIT;
            }
            for (uint32_t j = 0; j < cnt; j++) {
                if (term_eq(proc->heap, proc->heap_top, proc->heap[off + 1U + 2U * j],
                            proc->heap, proc->heap_top, args[0], 0U)) {
                    *out_res = proc->heap[off + 2U + 2U * j];
                    return BIF_DONE;
                }
            }
            *out_exit_reason = beam_make_atom(vm->a_badkey);
            *out_is_crash = 1;
            *out_has_detail = 1;
            *out_detail = args[0];
            return BIF_FAIL_EXIT;
        }
        if (fun_atom == vm->a_put && arity == 3U) {
            beam_term_t key = args[0];
            beam_term_t val = args[1];
            beam_term_t map = args[2];
            uint32_t off = 0U, cnt = 0U;
            if (!term_is_map(proc->heap, proc->heap_top, map, &off, &cnt)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = map;
                return BIF_FAIL_EXIT;
            }
            int found_idx = -1;
            for (uint32_t j = 0; j < cnt; j++) {
                if (term_eq(proc->heap, proc->heap_top, proc->heap[off + 1U + 2U * j],
                            proc->heap, proc->heap_top, key, 0U)) {
                    found_idx = (int)j;
                    break;
                }
            }
            uint32_t out_cnt = (found_idx >= 0) ? cnt : (cnt + 1U);
            if (out_cnt > BEAM_MAP_MAX_PAIRS) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t need = 1U + 2U * out_cnt;
            if (proc->heap_cap - proc->heap_top < need) {
                int args_are_x = (args == proc->x);
                int hrc = BEAM_OK;
                if (args_are_x) {
                    hrc = ensure_heap_space(vm, proc_io, need, BEAM_NUM_X_REGS);
                    proc = *proc_io;
                    key = proc->x[0];
                    val = proc->x[1];
                    map = proc->x[2];
                } else {
                    if (proc->stack_top + 3U > BEAM_PROC_STACK_WORDS) {
                        vm->stats.heap_limit_kills++;
                        *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                        *out_is_crash = 1;
                        return BIF_FAIL_EXIT;
                    }
                    uint32_t base = proc->stack_top;
                    proc->stack[base + 0U] = key;
                    proc->stack[base + 1U] = val;
                    proc->stack[base + 2U] = map;
                    stack_cp_clear(proc, base + 0U);
                    stack_cp_clear(proc, base + 1U);
                    stack_cp_clear(proc, base + 2U);
                    proc->stack_top = base + 3U;
                    hrc = ensure_heap_space(vm, proc_io, need, live_x);
                    proc = *proc_io;
                    key = proc->stack[base + 0U];
                    val = proc->stack[base + 1U];
                    map = proc->stack[base + 2U];
                    proc->stack[base + 0U] = BEAM_TERM_NIL;
                    proc->stack[base + 1U] = BEAM_TERM_NIL;
                    proc->stack[base + 2U] = BEAM_TERM_NIL;
                    proc->stack_top = base;
                }
                if (hrc == BEAM_ERR_HEAP_FULL) {
                    vm->stats.heap_limit_kills++;
                    *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                if (hrc != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                if (!term_is_map(proc->heap, proc->heap_top, map, &off, &cnt)) {
                    *out_exit_reason = beam_make_atom(vm->a_badmap);
                    *out_is_crash = 1;
                    *out_has_detail = 1;
                    *out_detail = map;
                    return BIF_FAIL_EXIT;
                }
                found_idx = -1;
                for (uint32_t j = 0; j < cnt; j++) {
                    if (term_eq(proc->heap, proc->heap_top, proc->heap[off + 1U + 2U * j],
                                proc->heap, proc->heap_top, key, 0U)) {
                        found_idx = (int)j;
                        break;
                    }
                }
                out_cnt = (found_idx >= 0) ? cnt : (cnt + 1U);
                if (out_cnt > BEAM_MAP_MAX_PAIRS) {
                    vm->stats.heap_limit_kills++;
                    *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
            }
            beam_term_t merged_k[BEAM_MAP_MAX_PAIRS];
            beam_term_t merged_v[BEAM_MAP_MAX_PAIRS];
            for (uint32_t j = 0; j < cnt; j++) {
                merged_k[j] = proc->heap[off + 1U + 2U * j];
                merged_v[j] = proc->heap[off + 2U + 2U * j];
            }
            if (found_idx >= 0) {
                merged_v[(uint32_t)found_idx] = val;
            } else {
                merged_k[cnt] = key;
                merged_v[cnt] = val;
            }
            if (buf_alloc_map(proc->heap, proc->heap_cap, &proc->heap_top,
                              out_cnt, merged_k, merged_v, out_res) != BEAM_OK) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if (fun_atom == vm->a_find && arity == 2U) {
            beam_term_t saved[2] = { args[0], args[1] };
            uint32_t off = 0U, cnt = 0U;
            if (!term_is_map(proc->heap, proc->heap_top, saved[1], &off, &cnt)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = saved[1];
                return BIF_FAIL_EXIT;
            }
            int found_idx = map_find_key_idx(proc->heap, proc->heap_top, off, cnt, saved[0]);
            if (found_idx < 0) {
                *out_res = beam_make_atom(vm->a_error);
                return BIF_DONE;
            }
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 2U, saved, 3U, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            if (did_gc) {
                if (!term_is_map(proc->heap, proc->heap_top, saved[1], &off, &cnt)) {
                    *out_exit_reason = beam_make_atom(vm->a_badmap);
                    *out_is_crash = 1;
                    *out_has_detail = 1;
                    *out_detail = saved[1];
                    return BIF_FAIL_EXIT;
                }
                found_idx = map_find_key_idx(proc->heap, proc->heap_top, off, cnt, saved[0]);
                if (found_idx < 0) {
                    *out_res = beam_make_atom(vm->a_error);
                    return BIF_DONE;
                }
            }
            beam_term_t elems[2] = {
                beam_make_atom(vm->a_ok),
                proc->heap[off + 2U + 2U * (uint32_t)found_idx]
            };
            if (buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                                2U, elems, out_res) != BEAM_OK) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if (fun_atom == vm->a_remove && arity == 2U) {
            beam_term_t saved[2] = { args[0], args[1] };
            uint32_t off = 0U, cnt = 0U;
            if (!term_is_map(proc->heap, proc->heap_top, saved[1], &off, &cnt)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = saved[1];
                return BIF_FAIL_EXIT;
            }
            int found_idx = map_find_key_idx(proc->heap, proc->heap_top, off, cnt, saved[0]);
            if (found_idx < 0) {
                *out_res = saved[1];
                return BIF_DONE;
            }
            uint32_t out_cnt = cnt - 1U;
            uint32_t need = 1U + 2U * out_cnt;
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 2U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            if (did_gc) {
                if (!term_is_map(proc->heap, proc->heap_top, saved[1], &off, &cnt)) {
                    *out_exit_reason = beam_make_atom(vm->a_badmap);
                    *out_is_crash = 1;
                    *out_has_detail = 1;
                    *out_detail = saved[1];
                    return BIF_FAIL_EXIT;
                }
                found_idx = map_find_key_idx(proc->heap, proc->heap_top, off, cnt, saved[0]);
                if (found_idx < 0) {
                    *out_res = saved[1];
                    return BIF_DONE;
                }
                out_cnt = cnt - 1U;
            }
            beam_term_t out_k[BEAM_MAP_MAX_PAIRS];
            beam_term_t out_v[BEAM_MAP_MAX_PAIRS];
            uint32_t w = 0U;
            for (uint32_t j = 0; j < cnt; j++) {
                if ((int)j == found_idx) {
                    continue;
                }
                out_k[w] = proc->heap[off + 1U + 2U * j];
                out_v[w] = proc->heap[off + 2U + 2U * j];
                w++;
            }
            if (buf_alloc_map(proc->heap, proc->heap_cap, &proc->heap_top,
                              out_cnt, out_k, out_v, out_res) != BEAM_OK) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if ((fun_atom == vm->a_keys || fun_atom == vm->a_values) && arity == 1U) {
            int want_vals = (fun_atom == vm->a_values);
            beam_term_t saved[1] = { args[0] };
            uint32_t off = 0U, cnt = 0U;
            if (!term_is_map(proc->heap, proc->heap_top, saved[0], &off, &cnt)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = saved[0];
                return BIF_FAIL_EXIT;
            }
            if (cnt == 0U) {
                *out_res = BEAM_TERM_NIL;
                return BIF_DONE;
            }
            uint32_t need = 2U * cnt;
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 1U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            if (did_gc && !term_is_map(proc->heap, proc->heap_top, saved[0], &off, &cnt)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = saved[0];
                return BIF_FAIL_EXIT;
            }
            beam_term_t list = BEAM_TERM_NIL;
            for (uint32_t j = cnt; j > 0U; j--) {
                uint32_t idx = j - 1U;
                beam_term_t elem = proc->heap[off + (want_vals ? 2U : 1U) + 2U * idx];
                if (buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                                   elem, list, &list) != BEAM_OK) {
                    vm->stats.heap_limit_kills++;
                    *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
            }
            *out_res = list;
            return BIF_DONE;
        }
        if (fun_atom == vm->a_merge && arity == 2U) {
            beam_term_t saved[2] = { args[0], args[1] };
            uint32_t off1 = 0U, cnt1 = 0U, off2 = 0U, cnt2 = 0U;
            if (!term_is_map(proc->heap, proc->heap_top, saved[0], &off1, &cnt1)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = saved[0];
                return BIF_FAIL_EXIT;
            }
            if (!term_is_map(proc->heap, proc->heap_top, saved[1], &off2, &cnt2)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = saved[1];
                return BIF_FAIL_EXIT;
            }
            if (cnt2 == 0U) {
                *out_res = saved[0];
                return BIF_DONE;
            }
            if (cnt1 == 0U) {
                *out_res = saved[1];
                return BIF_DONE;
            }
            beam_term_t merged_k[BEAM_MAP_MAX_PAIRS];
            beam_term_t merged_v[BEAM_MAP_MAX_PAIRS];
            uint32_t out_cnt = 0U;
            if (map_merge_collect(proc->heap, proc->heap_top, off1, cnt1, off2, cnt2,
                                  merged_k, merged_v, &out_cnt) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_system_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t need = 1U + 2U * out_cnt;
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 2U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            if (did_gc) {
                if (!term_is_map(proc->heap, proc->heap_top, saved[0], &off1, &cnt1)) {
                    *out_exit_reason = beam_make_atom(vm->a_badmap);
                    *out_is_crash = 1;
                    *out_has_detail = 1;
                    *out_detail = saved[0];
                    return BIF_FAIL_EXIT;
                }
                if (!term_is_map(proc->heap, proc->heap_top, saved[1], &off2, &cnt2)) {
                    *out_exit_reason = beam_make_atom(vm->a_badmap);
                    *out_is_crash = 1;
                    *out_has_detail = 1;
                    *out_detail = saved[1];
                    return BIF_FAIL_EXIT;
                }
                if (map_merge_collect(proc->heap, proc->heap_top, off1, cnt1, off2, cnt2,
                                      merged_k, merged_v, &out_cnt) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_system_limit);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
            }
            if (buf_alloc_map(proc->heap, proc->heap_cap, &proc->heap_top,
                              out_cnt, merged_k, merged_v, out_res) != BEAM_OK) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if (fun_atom == vm->a_get && arity == 3U) {
            uint32_t off = 0U, cnt = 0U;
            if (!term_is_map(proc->heap, proc->heap_top, args[1], &off, &cnt)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = args[1];
                return BIF_FAIL_EXIT;
            }
            int found_idx = map_find_key_idx(proc->heap, proc->heap_top, off, cnt, args[0]);
            if (found_idx >= 0) {
                *out_res = proc->heap[off + 2U + 2U * (uint32_t)found_idx];
            } else {
                *out_res = args[2];
            }
            return BIF_DONE;
        }
        if (fun_atom == vm->a_to_list && arity == 1U) {
            beam_term_t saved[1] = { args[0] };
            uint32_t off = 0U, cnt = 0U;
            if (!term_is_map(proc->heap, proc->heap_top, saved[0], &off, &cnt)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = saved[0];
                return BIF_FAIL_EXIT;
            }
            if (cnt == 0U) {
                *out_res = BEAM_TERM_NIL;
                return BIF_DONE;
            }
            uint32_t need = 5U * cnt; /* {K, V} (3 words) + cons cell (2 words) per pair */
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 1U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            if (did_gc && !term_is_map(proc->heap, proc->heap_top, saved[0], &off, &cnt)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = saved[0];
                return BIF_FAIL_EXIT;
            }
            beam_term_t list = BEAM_TERM_NIL;
            for (uint32_t j = cnt; j > 0U; j--) {
                uint32_t idx = j - 1U;
                beam_term_t kv[2] = {
                    proc->heap[off + 1U + 2U * idx],
                    proc->heap[off + 2U + 2U * idx]
                };
                beam_term_t tup = BEAM_TERM_NIL;
                if (buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                                    2U, kv, &tup) != BEAM_OK ||
                    buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                                   tup, list, &list) != BEAM_OK) {
                    vm->stats.heap_limit_kills++;
                    *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
            }
            *out_res = list;
            return BIF_DONE;
        }
        if (fun_atom == vm->a_from_list && arity == 1U) {
            beam_term_t saved[1] = { args[0] };
            beam_term_t merged_k[BEAM_MAP_MAX_PAIRS];
            beam_term_t merged_v[BEAM_MAP_MAX_PAIRS];
            uint32_t out_cnt = 0U;
            int crc = map_from_list_collect(proc->heap, proc->heap_top, saved[0],
                                            merged_k, merged_v, &out_cnt);
            if (crc == BEAM_ERR_BAD_ARG) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (crc != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_system_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t need = 1U + 2U * out_cnt;
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 1U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            if (did_gc) {
                crc = map_from_list_collect(proc->heap, proc->heap_top, saved[0],
                                            merged_k, merged_v, &out_cnt);
                if (crc == BEAM_ERR_BAD_ARG) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                if (crc != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_system_limit);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
            }
            if (buf_alloc_map(proc->heap, proc->heap_cap, &proc->heap_top,
                              out_cnt, merged_k, merged_v, out_res) != BEAM_OK) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if (fun_atom == vm->a_from_keys && arity == 2U) {
            beam_term_t saved[2] = { args[0], args[1] };
            beam_term_t merged_k[BEAM_MAP_MAX_PAIRS];
            beam_term_t merged_v[BEAM_MAP_MAX_PAIRS];
            uint32_t out_cnt = 0U;
            int crc = map_from_keys_collect(proc->heap, proc->heap_top,
                                            saved[0], saved[1],
                                            merged_k, merged_v, &out_cnt);
            if (crc == BEAM_ERR_BAD_ARG) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (crc != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_system_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t need = 1U + 2U * out_cnt;
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 2U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            if (did_gc) {
                crc = map_from_keys_collect(proc->heap, proc->heap_top,
                                            saved[0], saved[1],
                                            merged_k, merged_v, &out_cnt);
                if (crc == BEAM_ERR_BAD_ARG) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                if (crc != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_system_limit);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
            }
            if (buf_alloc_map(proc->heap, proc->heap_cap, &proc->heap_top,
                              out_cnt, merged_k, merged_v, out_res) != BEAM_OK) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if (fun_atom == vm->a_take && arity == 2U) {
            beam_term_t saved[2] = { args[0], args[1] };
            uint32_t off = 0U, cnt = 0U;
            if (!term_is_map(proc->heap, proc->heap_top, saved[1], &off, &cnt)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = saved[1];
                return BIF_FAIL_EXIT;
            }
            int found_idx = map_find_key_idx(proc->heap, proc->heap_top, off, cnt, saved[0]);
            if (found_idx < 0) {
                *out_res = beam_make_atom(vm->a_error);
                return BIF_DONE;
            }
            uint32_t out_cnt = cnt - 1U;
            uint32_t need = 4U + 2U * out_cnt; /* {V, M2} (3 words) + map (1 + 2*out_cnt) */
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 2U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            if (did_gc) {
                if (!term_is_map(proc->heap, proc->heap_top, saved[1], &off, &cnt)) {
                    *out_exit_reason = beam_make_atom(vm->a_badmap);
                    *out_is_crash = 1;
                    *out_has_detail = 1;
                    *out_detail = saved[1];
                    return BIF_FAIL_EXIT;
                }
                found_idx = map_find_key_idx(proc->heap, proc->heap_top, off, cnt, saved[0]);
                if (found_idx < 0) {
                    *out_res = beam_make_atom(vm->a_error);
                    return BIF_DONE;
                }
                out_cnt = cnt - 1U;
            }
            beam_term_t taken_val = proc->heap[off + 2U + 2U * (uint32_t)found_idx];
            beam_term_t out_k[BEAM_MAP_MAX_PAIRS];
            beam_term_t out_v[BEAM_MAP_MAX_PAIRS];
            uint32_t w = 0U;
            for (uint32_t j = 0U; j < cnt; j++) {
                if ((int)j == found_idx) {
                    continue;
                }
                out_k[w] = proc->heap[off + 1U + 2U * j];
                out_v[w] = proc->heap[off + 2U + 2U * j];
                w++;
            }
            beam_term_t new_map = BEAM_TERM_NIL;
            if (buf_alloc_map(proc->heap, proc->heap_cap, &proc->heap_top,
                              out_cnt, out_k, out_v, &new_map) != BEAM_OK) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t elems[2] = { taken_val, new_map };
            if (buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                                2U, elems, out_res) != BEAM_OK) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if (fun_atom == vm->a_update && arity == 3U) {
            beam_term_t saved[3] = { args[0], args[1], args[2] };
            uint32_t off = 0U, cnt = 0U;
            if (!term_is_map(proc->heap, proc->heap_top, saved[2], &off, &cnt)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = saved[2];
                return BIF_FAIL_EXIT;
            }
            int found_idx = map_find_key_idx(proc->heap, proc->heap_top, off, cnt, saved[0]);
            if (found_idx < 0) {
                *out_exit_reason = beam_make_atom(vm->a_badkey);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = saved[0];
                return BIF_FAIL_EXIT;
            }
            uint32_t need = 1U + 2U * cnt;
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 3U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            if (did_gc) {
                if (!term_is_map(proc->heap, proc->heap_top, saved[2], &off, &cnt)) {
                    *out_exit_reason = beam_make_atom(vm->a_badmap);
                    *out_is_crash = 1;
                    *out_has_detail = 1;
                    *out_detail = saved[2];
                    return BIF_FAIL_EXIT;
                }
                found_idx = map_find_key_idx(proc->heap, proc->heap_top, off, cnt, saved[0]);
                if (found_idx < 0) {
                    *out_exit_reason = beam_make_atom(vm->a_badkey);
                    *out_is_crash = 1;
                    *out_has_detail = 1;
                    *out_detail = saved[0];
                    return BIF_FAIL_EXIT;
                }
            }
            beam_term_t out_k[BEAM_MAP_MAX_PAIRS];
            beam_term_t out_v[BEAM_MAP_MAX_PAIRS];
            for (uint32_t j = 0U; j < cnt; j++) {
                out_k[j] = proc->heap[off + 1U + 2U * j];
                out_v[j] = proc->heap[off + 2U + 2U * j];
            }
            out_v[(uint32_t)found_idx] = saved[1];
            if (buf_alloc_map(proc->heap, proc->heap_cap, &proc->heap_top,
                              cnt, out_k, out_v, out_res) != BEAM_OK) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if ((fun_atom == vm->a_with || fun_atom == vm->a_without) && arity == 2U) {
            int is_with = (fun_atom == vm->a_with);
            beam_term_t saved[2] = { args[0], args[1] };
            uint32_t off = 0U, cnt = 0U;
            if (!term_is_map(proc->heap, proc->heap_top, saved[1], &off, &cnt)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = saved[1];
                return BIF_FAIL_EXIT;
            }
            uint8_t matched[BEAM_MAP_MAX_PAIRS];
            uint32_t matched_cnt = 0U;
            if (map_filter_keys_collect(proc->heap, proc->heap_top, off, cnt,
                                        saved[0], matched, &matched_cnt) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t out_cnt = is_with ? matched_cnt : (cnt - matched_cnt);
            if (out_cnt == cnt) {
                *out_res = saved[1];
                return BIF_DONE;
            }
            uint32_t need = 1U + 2U * out_cnt;
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 2U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            if (did_gc) {
                if (!term_is_map(proc->heap, proc->heap_top, saved[1], &off, &cnt)) {
                    *out_exit_reason = beam_make_atom(vm->a_badmap);
                    *out_is_crash = 1;
                    *out_has_detail = 1;
                    *out_detail = saved[1];
                    return BIF_FAIL_EXIT;
                }
                if (map_filter_keys_collect(proc->heap, proc->heap_top, off, cnt,
                                            saved[0], matched, &matched_cnt) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                out_cnt = is_with ? matched_cnt : (cnt - matched_cnt);
                if (out_cnt == cnt) {
                    *out_res = saved[1];
                    return BIF_DONE;
                }
            }
            beam_term_t out_k[BEAM_MAP_MAX_PAIRS];
            beam_term_t out_v[BEAM_MAP_MAX_PAIRS];
            uint32_t w = 0U;
            for (uint32_t j = 0U; j < cnt; j++) {
                int keep = is_with ? (matched[j] != 0U) : (matched[j] == 0U);
                if (!keep) {
                    continue;
                }
                out_k[w] = proc->heap[off + 1U + 2U * j];
                out_v[w] = proc->heap[off + 2U + 2U * j];
                w++;
            }
            if (buf_alloc_map(proc->heap, proc->heap_cap, &proc->heap_top,
                              out_cnt, out_k, out_v, out_res) != BEAM_OK) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if (fun_atom == vm->a_fold && arity == 3U) {
            return maps_hof_enter(vm, proc_io, args, arity, BEAM_HOF_MAPS_FOLD_STEP, 3U,
                                  args[0], args[2], args[1], live_x,
                                  allow_tail_call, out_res,
                                  out_exit_reason, out_is_crash,
                                  out_has_detail, out_detail);
        }
        if (fun_atom == vm->a_map && arity == 2U) {
            return maps_hof_enter(vm, proc_io, args, arity, BEAM_HOF_MAPS_MAP_STEP, 2U,
                                  args[0], args[1], BEAM_TERM_NIL, live_x,
                                  allow_tail_call, out_res,
                                  out_exit_reason, out_is_crash,
                                  out_has_detail, out_detail);
        }
        if (fun_atom == vm->a_filter && arity == 2U) {
            return maps_hof_enter(vm, proc_io, args, arity, BEAM_HOF_MAPS_FILTER_STEP, 2U,
                                  args[0], args[1], BEAM_TERM_NIL, live_x,
                                  allow_tail_call, out_res,
                                  out_exit_reason, out_is_crash,
                                  out_has_detail, out_detail);
        }
        if (fun_atom == vm->a_foreach && arity == 2U) {
            return maps_hof_enter(vm, proc_io, args, arity, BEAM_HOF_MAPS_FOREACH_STEP, 2U,
                                  args[0], args[1], BEAM_TERM_NIL, live_x,
                                  allow_tail_call, out_res,
                                  out_exit_reason, out_is_crash,
                                  out_has_detail, out_detail);
        }
        if (fun_atom == vm->a_intersect && arity == 2U) {
            beam_term_t saved[2] = { args[0], args[1] };
            uint32_t off1 = 0U, cnt1 = 0U, off2 = 0U, cnt2 = 0U;
            if (!term_is_map(proc->heap, proc->heap_top, saved[0], &off1, &cnt1)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = saved[0];
                return BIF_FAIL_EXIT;
            }
            if (!term_is_map(proc->heap, proc->heap_top, saved[1], &off2, &cnt2)) {
                *out_exit_reason = beam_make_atom(vm->a_badmap);
                *out_is_crash = 1;
                *out_has_detail = 1;
                *out_detail = saved[1];
                return BIF_FAIL_EXIT;
            }
            if (cnt1 == 0U) {
                *out_res = saved[0];
                return BIF_DONE;
            }
            if (cnt2 == 0U) {
                *out_res = saved[1];
                return BIF_DONE;
            }
            beam_term_t out_k[BEAM_MAP_MAX_PAIRS];
            beam_term_t out_v[BEAM_MAP_MAX_PAIRS];
            uint32_t out_cnt = 0U;
            if (map_intersect_collect(proc->heap, proc->heap_top, off1, cnt1, off2, cnt2,
                                      out_k, out_v, &out_cnt) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_system_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t need = 1U + 2U * out_cnt;
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 2U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            if (did_gc) {
                if (!term_is_map(proc->heap, proc->heap_top, saved[0], &off1, &cnt1)) {
                    *out_exit_reason = beam_make_atom(vm->a_badmap);
                    *out_is_crash = 1;
                    *out_has_detail = 1;
                    *out_detail = saved[0];
                    return BIF_FAIL_EXIT;
                }
                if (!term_is_map(proc->heap, proc->heap_top, saved[1], &off2, &cnt2)) {
                    *out_exit_reason = beam_make_atom(vm->a_badmap);
                    *out_is_crash = 1;
                    *out_has_detail = 1;
                    *out_detail = saved[1];
                    return BIF_FAIL_EXIT;
                }
                if (map_intersect_collect(proc->heap, proc->heap_top, off1, cnt1, off2, cnt2,
                                          out_k, out_v, &out_cnt) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_system_limit);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
            }
            if (buf_alloc_map(proc->heap, proc->heap_cap, &proc->heap_top,
                              out_cnt, out_k, out_v, out_res) != BEAM_OK) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            return BIF_DONE;
        }
        if (fun_atom == vm->a_merge_with && arity == 3U) {
            return maps_combine_hof_enter(vm, proc_io, args,
                                          BEAM_HOF_MAPS_MERGE_WITH_STEP,
                                          live_x, allow_tail_call, out_res,
                                          out_exit_reason, out_is_crash,
                                          out_has_detail, out_detail);
        }
        if (fun_atom == vm->a_intersect_with && arity == 3U) {
            return maps_combine_hof_enter(vm, proc_io, args,
                                          BEAM_HOF_MAPS_INTERSECT_WITH_STEP,
                                          live_x, allow_tail_call, out_res,
                                          out_exit_reason, out_is_crash,
                                          out_has_detail, out_detail);
        }
        if (fun_atom == vm->a_filtermap && arity == 2U) {
            return maps_hof_enter(vm, proc_io, args, arity, BEAM_HOF_MAPS_FILTERMAP_STEP, 2U,
                                  args[0], args[1], BEAM_TERM_NIL, live_x,
                                  allow_tail_call, out_res,
                                  out_exit_reason, out_is_crash,
                                  out_has_detail, out_detail);
        }
        /* Unknown maps:* function -> fail closed with cap_denied. */
        vm->stats.cap_denials++;
        *out_exit_reason = beam_make_atom(vm->a_cap_denied);
        return BIF_FAIL_EXIT;
    }

    if (mod_atom == vm->a_lists) {
        if (fun_atom == vm->a_reverse && (arity == 1U || arity == 2U)) {
            beam_term_t saved[2] = {
                args[0],
                (arity == 2U) ? args[1] : BEAM_TERM_NIL
            };
            uint32_t len = 0U;
            uint32_t max_steps = (proc->heap_top / 2U) + 1U;
            beam_term_t cur = saved[0];
            while (cur != BEAM_TERM_NIL) {
                if (beam_term_tag(cur) != BEAM_TT_LIST || len >= max_steps) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                beam_term_t tl = BEAM_TERM_NIL;
                if (beam_buf_list_tl(proc->heap, proc->heap_top, cur, &tl) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                cur = tl;
                len++;
            }
            if (len == 0U) {
                *out_res = saved[1];
                return BIF_DONE;
            }
            uint32_t need = 2U * len;
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, arity, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            (void)did_gc;
            beam_term_t acc = saved[1];
            cur = saved[0];
            uint32_t steps = 0U;
            while (cur != BEAM_TERM_NIL) {
                if (beam_term_tag(cur) != BEAM_TT_LIST || steps >= len) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                beam_term_t hd = BEAM_TERM_NIL;
                beam_term_t tl = BEAM_TERM_NIL;
                if (beam_buf_list_hd(proc->heap, proc->heap_top, cur, &hd) != BEAM_OK ||
                    beam_buf_list_tl(proc->heap, proc->heap_top, cur, &tl) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                if (buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                                   hd, acc, &acc) != BEAM_OK) {
                    vm->stats.heap_limit_kills++;
                    *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                cur = tl;
                steps++;
            }
            *out_res = acc;
            return BIF_DONE;
        }
        if (fun_atom == vm->a_member && arity == 2U) {
            uint32_t steps = 0U;
            uint32_t max_steps = (proc->heap_top / 2U) + 1U;
            beam_term_t cur = args[1];
            while (cur != BEAM_TERM_NIL) {
                if (beam_term_tag(cur) != BEAM_TT_LIST || steps++ >= max_steps) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                beam_term_t hd = BEAM_TERM_NIL;
                beam_term_t tl = BEAM_TERM_NIL;
                if (beam_buf_list_hd(proc->heap, proc->heap_top, cur, &hd) != BEAM_OK ||
                    beam_buf_list_tl(proc->heap, proc->heap_top, cur, &tl) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                if (term_eq(proc->heap, proc->heap_top, hd,
                            proc->heap, proc->heap_top, args[0], 0U)) {
                    *out_res = beam_make_atom(vm->a_true);
                    return BIF_DONE;
                }
                cur = tl;
            }
            *out_res = beam_make_atom(vm->a_false);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_keyfind && arity == 3U) {
            uint64_t upos = 0U;
            if (lists_parse_keypos(args[1], &upos) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int found = 0;
            beam_term_t matched = BEAM_TERM_NIL;
            if (lists_key_search(proc->heap, proc->heap_top, args[0], upos,
                                 args[2], &found, &matched) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            *out_res = found ? matched : beam_make_atom(vm->a_false);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_keymember && arity == 3U) {
            uint64_t upos = 0U;
            if (lists_parse_keypos(args[1], &upos) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int found = 0;
            if (lists_key_search(proc->heap, proc->heap_top, args[0], upos,
                                 args[2], &found, NULL) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            *out_res = beam_make_atom(found ? vm->a_true : vm->a_false);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_keydelete && arity == 3U) {
            uint64_t upos = 0U;
            if (lists_parse_keypos(args[1], &upos) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t saved[3] = { args[0], args[1], args[2] };
            uint32_t len = 0U;
            int found = 0;
            uint32_t match_idx = 0U;
            if (lists_keyscan(proc->heap, proc->heap_top, saved[0], upos,
                              saved[2], &len, &found, &match_idx) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (!found) {
                *out_res = saved[2];
                return BIF_DONE;
            }
            if (match_idx == 0U) {
                beam_term_t rest_tail = BEAM_TERM_NIL;
                if (beam_buf_list_tl(proc->heap, proc->heap_top, saved[2], &rest_tail) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                *out_res = rest_tail;
                return BIF_DONE;
            }
            if (match_idx > UINT32_MAX / 2U) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t need = 2U * match_idx;
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 3U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            (void)did_gc;
            uint32_t base = proc->heap_top;
            if (base > proc->heap_cap || proc->heap_cap - base < need) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t cur = saved[2];
            for (uint32_t i = 0U; i < match_idx; i++) {
                beam_term_t hd = BEAM_TERM_NIL;
                beam_term_t tl = BEAM_TERM_NIL;
                if (beam_buf_list_hd(proc->heap, base, cur, &hd) != BEAM_OK ||
                    beam_buf_list_tl(proc->heap, base, cur, &tl) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                proc->heap[base + 2U * i] = hd;
                proc->heap[base + 2U * i + 1U] =
                    (i + 1U < match_idx)
                        ? beam_make_boxed(BEAM_TT_LIST, base + 2U * (i + 1U))
                        : BEAM_TERM_NIL;
                cur = tl;
            }
            beam_term_t rest_tail = BEAM_TERM_NIL;
            if (beam_buf_list_tl(proc->heap, base, cur, &rest_tail) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            proc->heap[base + 2U * (match_idx - 1U) + 1U] = rest_tail;
            proc->heap_top = base + need;
            *out_res = beam_make_boxed(BEAM_TT_LIST, base);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_keytake && arity == 3U) {
            uint64_t upos = 0U;
            if (lists_parse_keypos(args[1], &upos) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t saved[3] = { args[0], args[1], args[2] };
            uint32_t len = 0U;
            int found = 0;
            uint32_t match_idx = 0U;
            if (lists_keyscan(proc->heap, proc->heap_top, saved[0], upos,
                              saved[2], &len, &found, &match_idx) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (!found) {
                *out_res = beam_make_atom(vm->a_false);
                return BIF_DONE;
            }
            if (match_idx > (UINT32_MAX - 4U) / 2U) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t need = 4U + 2U * match_idx;
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 3U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            (void)did_gc;
            uint32_t base = proc->heap_top;
            if (base > proc->heap_cap || proc->heap_cap - base < need) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t cur = saved[2];
            for (uint32_t i = 0U; i < match_idx; i++) {
                beam_term_t hd = BEAM_TERM_NIL;
                beam_term_t tl = BEAM_TERM_NIL;
                if (beam_buf_list_hd(proc->heap, base, cur, &hd) != BEAM_OK ||
                    beam_buf_list_tl(proc->heap, base, cur, &tl) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                proc->heap[base + 2U * i] = hd;
                proc->heap[base + 2U * i + 1U] =
                    (i + 1U < match_idx)
                        ? beam_make_boxed(BEAM_TT_LIST, base + 2U * (i + 1U))
                        : BEAM_TERM_NIL;
                cur = tl;
            }
            beam_term_t matched_tuple = BEAM_TERM_NIL;
            beam_term_t rest_tail = BEAM_TERM_NIL;
            if (beam_buf_list_hd(proc->heap, base, cur, &matched_tuple) != BEAM_OK ||
                beam_buf_list_tl(proc->heap, base, cur, &rest_tail) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t rest = rest_tail;
            if (match_idx > 0U) {
                proc->heap[base + 2U * (match_idx - 1U) + 1U] = rest_tail;
                rest = beam_make_boxed(BEAM_TT_LIST, base);
            }
            uint32_t top = base + 2U * match_idx;
            beam_term_t elems[3] = {
                beam_make_atom(vm->a_value),
                matched_tuple,
                rest
            };
            if (buf_alloc_tuple(proc->heap, base + need, &top, 3U, elems, out_res) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            proc->heap_top = top;
            return BIF_DONE;
        }
        if ((fun_atom == vm->a_keyreplace || fun_atom == vm->a_keystore) && arity == 4U) {
            int is_store = (fun_atom == vm->a_keystore);
            uint64_t upos = 0U;
            uint32_t new_ar = 0U;
            if (lists_parse_keypos(args[1], &upos) != BEAM_OK ||
                beam_buf_tuple_arity(proc->heap, proc->heap_top, args[3], &new_ar) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t saved[4] = { args[0], args[1], args[2], args[3] };
            uint32_t len = 0U;
            int found = 0;
            uint32_t match_idx = 0U;
            if (lists_keyscan(proc->heap, proc->heap_top, saved[0], upos,
                              saved[2], &len, &found, &match_idx) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (!is_store && !found) {
                *out_res = saved[2];
                return BIF_DONE;
            }
            uint32_t prefix_len = found ? match_idx : len;
            uint32_t need = 2U * (prefix_len + 1U);
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 4U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            (void)did_gc;
            uint32_t base = proc->heap_top;
            beam_term_t cur = saved[2];
            for (uint32_t i = 0U; i < prefix_len; i++) {
                beam_term_t hd = BEAM_TERM_NIL;
                beam_term_t tl = BEAM_TERM_NIL;
                if (beam_buf_list_hd(proc->heap, base, cur, &hd) != BEAM_OK ||
                    beam_buf_list_tl(proc->heap, base, cur, &tl) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                proc->heap[base + 2U * i] = hd;
                proc->heap[base + 2U * i + 1U] =
                    beam_make_boxed(BEAM_TT_LIST, base + 2U * (i + 1U));
                cur = tl;
            }
            beam_term_t rest_tail = BEAM_TERM_NIL;
            if (found) {
                if (beam_buf_list_tl(proc->heap, base, cur, &rest_tail) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
            }
            proc->heap[base + 2U * prefix_len] = saved[3];
            proc->heap[base + 2U * prefix_len + 1U] = rest_tail;
            proc->heap_top = base + need;
            *out_res = beam_make_boxed(BEAM_TT_LIST, base);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_append && arity == 2U) {
            beam_term_t saved[2] = { args[0], args[1] };
            uint32_t len = 0U;
            uint32_t max_steps = (proc->heap_top / 2U) + 1U;
            beam_term_t cur = saved[0];
            while (cur != BEAM_TERM_NIL) {
                if (beam_term_tag(cur) != BEAM_TT_LIST || len >= max_steps) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                beam_term_t tl = BEAM_TERM_NIL;
                if (beam_buf_list_tl(proc->heap, proc->heap_top, cur, &tl) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                cur = tl;
                len++;
            }
            if (len == 0U) {
                *out_res = saved[1];
                return BIF_DONE;
            }
            uint32_t need = 2U * len;
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 2U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            (void)did_gc;
            uint32_t base = proc->heap_top;
            cur = saved[0];
            for (uint32_t i = 0U; i < len; i++) {
                beam_term_t hd = BEAM_TERM_NIL;
                beam_term_t tl = BEAM_TERM_NIL;
                if (beam_buf_list_hd(proc->heap, base, cur, &hd) != BEAM_OK ||
                    beam_buf_list_tl(proc->heap, base, cur, &tl) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                proc->heap[base + 2U * i] = hd;
                proc->heap[base + 2U * i + 1U] =
                    (i + 1U < len)
                        ? beam_make_boxed(BEAM_TT_LIST, base + 2U * (i + 1U))
                        : saved[1];
                cur = tl;
            }
            proc->heap_top = base + need;
            *out_res = beam_make_boxed(BEAM_TT_LIST, base);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_flatten && arity == 1U) {
            beam_term_t saved[1] = { args[0] };
            uint32_t out_len = 0U;
            int frc = lists_flatten_pass(proc->heap, proc->heap_top, saved[0],
                                         UINT32_MAX, BEAM_MAX_PROC_HEAP_WORDS / 2U,
                                         &out_len);
            if (frc == BEAM_ERR_HEAP_FULL) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (frc != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (out_len == 0U) {
                *out_res = BEAM_TERM_NIL;
                return BIF_DONE;
            }
            uint32_t need = 2U * out_len;
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 1U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            (void)did_gc;
            uint32_t base = proc->heap_top;
            uint32_t written = 0U;
            frc = lists_flatten_pass(proc->heap, base, saved[0],
                                     base, out_len, &written);
            if (frc != BEAM_OK || written != out_len) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            proc->heap_top = base + need;
            *out_res = beam_make_boxed(BEAM_TT_LIST, base);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_map && arity == 2U) {
            return lists_hof_enter(vm, proc_io, args, arity, BEAM_HOF_MAP_STEP, 1U,
                                   args[0], args[1], BEAM_TERM_NIL, live_x,
                                   allow_tail_call, out_res,
                                   out_exit_reason, out_is_crash);
        }
        if (fun_atom == vm->a_filter && arity == 2U) {
            return lists_hof_enter(vm, proc_io, args, arity, BEAM_HOF_FILTER_STEP, 1U,
                                   args[0], args[1], BEAM_TERM_NIL, live_x,
                                   allow_tail_call, out_res,
                                   out_exit_reason, out_is_crash);
        }
        if (fun_atom == vm->a_foldl && arity == 3U) {
            return lists_hof_enter(vm, proc_io, args, arity, BEAM_HOF_FOLDL_STEP, 2U,
                                   args[0], args[2], args[1], live_x,
                                   allow_tail_call, out_res,
                                   out_exit_reason, out_is_crash);
        }
        if (fun_atom == vm->a_foldr && arity == 3U) {
            return lists_hof_enter(vm, proc_io, args, arity, BEAM_HOF_FOLDR_STEP, 2U,
                                   args[0], args[2], args[1], live_x,
                                   allow_tail_call, out_res,
                                   out_exit_reason, out_is_crash);
        }
        if (fun_atom == vm->a_any && arity == 2U) {
            return lists_hof_enter(vm, proc_io, args, arity, BEAM_HOF_ANY_STEP, 1U,
                                   args[0], args[1], BEAM_TERM_NIL, live_x,
                                   allow_tail_call, out_res,
                                   out_exit_reason, out_is_crash);
        }
        if (fun_atom == vm->a_all && arity == 2U) {
            return lists_hof_enter(vm, proc_io, args, arity, BEAM_HOF_ALL_STEP, 1U,
                                   args[0], args[1], BEAM_TERM_NIL, live_x,
                                   allow_tail_call, out_res,
                                   out_exit_reason, out_is_crash);
        }
        if (fun_atom == vm->a_foreach && arity == 2U) {
            return lists_hof_enter(vm, proc_io, args, arity, BEAM_HOF_FOREACH_STEP, 1U,
                                   args[0], args[1], BEAM_TERM_NIL, live_x,
                                   allow_tail_call, out_res,
                                   out_exit_reason, out_is_crash);
        }
        if (fun_atom == vm->a_flatmap && arity == 2U) {
            return lists_hof_enter(vm, proc_io, args, arity, BEAM_HOF_FLATMAP_STEP, 1U,
                                   args[0], args[1], BEAM_TERM_NIL, live_x,
                                   allow_tail_call, out_res,
                                   out_exit_reason, out_is_crash);
        }
        if (fun_atom == vm->a_partition && arity == 2U) {
            return lists_hof_enter(vm, proc_io, args, arity, BEAM_HOF_PARTITION_STEP, 1U,
                                   args[0], args[1], BEAM_TERM_NIL, live_x,
                                   allow_tail_call, out_res,
                                   out_exit_reason, out_is_crash);
        }
        if (fun_atom == vm->a_takewhile && arity == 2U) {
            return lists_hof_enter(vm, proc_io, args, arity, BEAM_HOF_TAKEWHILE_STEP, 1U,
                                   args[0], args[1], BEAM_TERM_NIL, live_x,
                                   allow_tail_call, out_res,
                                   out_exit_reason, out_is_crash);
        }
        if (fun_atom == vm->a_dropwhile && arity == 2U) {
            return lists_hof_enter(vm, proc_io, args, arity, BEAM_HOF_DROPWHILE_STEP, 1U,
                                   args[0], args[1], BEAM_TERM_NIL, live_x,
                                   allow_tail_call, out_res,
                                   out_exit_reason, out_is_crash);
        }
        if (fun_atom == vm->a_zip && arity == 2U) {
            beam_term_t saved[2] = { args[0], args[1] };
            uint32_t len1 = 0U, len2 = 0U;
            if (lists_validate_proper(proc->heap, proc->heap_top, saved[0], &len1) != BEAM_OK ||
                lists_validate_proper(proc->heap, proc->heap_top, saved[1], &len2) != BEAM_OK ||
                len1 != len2) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (len1 == 0U) {
                *out_res = BEAM_TERM_NIL;
                return BIF_DONE;
            }
            if (len1 > UINT32_MAX / 5U) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t need = 5U * len1;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 2U, saved, need, live_x, NULL,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            uint32_t base = proc->heap_top;
            if (base > proc->heap_cap || proc->heap_cap - base < need) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t cur1 = saved[0];
            beam_term_t cur2 = saved[1];
            for (uint32_t i = 0U; i < len1; i++) {
                beam_term_t h1 = BEAM_TERM_NIL, t1 = BEAM_TERM_NIL;
                beam_term_t h2 = BEAM_TERM_NIL, t2 = BEAM_TERM_NIL;
                if (beam_buf_list_hd(proc->heap, base, cur1, &h1) != BEAM_OK ||
                    beam_buf_list_tl(proc->heap, base, cur1, &t1) != BEAM_OK ||
                    beam_buf_list_hd(proc->heap, base, cur2, &h2) != BEAM_OK ||
                    beam_buf_list_tl(proc->heap, base, cur2, &t2) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                uint32_t tup_off = base + 5U * i;
                uint32_t cons_off = tup_off + 3U;
                proc->heap[tup_off + 0U] = 2ULL;
                proc->heap[tup_off + 1U] = h1;
                proc->heap[tup_off + 2U] = h2;
                proc->heap[cons_off + 0U] = beam_make_boxed(BEAM_TT_TUPLE, tup_off);
                proc->heap[cons_off + 1U] =
                    (i + 1U < len1)
                        ? beam_make_boxed(BEAM_TT_LIST, base + 5U * (i + 1U) + 3U)
                        : BEAM_TERM_NIL;
                cur1 = t1;
                cur2 = t2;
            }
            proc->heap_top = base + need;
            *out_res = beam_make_boxed(BEAM_TT_LIST, base + 3U);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_unzip && arity == 1U) {
            beam_term_t saved[1] = { args[0] };
            uint32_t len = 0U;
            uint32_t max_steps = (proc->heap_top / 2U) + 1U;
            beam_term_t cur = saved[0];
            while (cur != BEAM_TERM_NIL) {
                if (beam_term_tag(cur) != BEAM_TT_LIST || len >= max_steps) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                beam_term_t hd = BEAM_TERM_NIL, tl = BEAM_TERM_NIL;
                beam_term_t a = BEAM_TERM_NIL, b = BEAM_TERM_NIL;
                if (beam_buf_list_hd(proc->heap, proc->heap_top, cur, &hd) != BEAM_OK ||
                    beam_buf_list_tl(proc->heap, proc->heap_top, cur, &tl) != BEAM_OK ||
                    hof_pair_unpack(proc->heap, proc->heap_top, hd, &a, &b) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                cur = tl;
                len++;
            }
            if (len > (UINT32_MAX - 3U) / 4U) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t need = 3U + 4U * len;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 1U, saved, need, live_x, NULL,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            uint32_t base = proc->heap_top;
            if (base > proc->heap_cap || proc->heap_cap - base < need) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t list_a_base = base;
            uint32_t list_b_base = base + 2U * len;
            uint32_t tup_base = base + 4U * len;
            cur = saved[0];
            for (uint32_t i = 0U; i < len; i++) {
                beam_term_t hd = BEAM_TERM_NIL, tl = BEAM_TERM_NIL;
                beam_term_t a = BEAM_TERM_NIL, b = BEAM_TERM_NIL;
                if (beam_buf_list_hd(proc->heap, base, cur, &hd) != BEAM_OK ||
                    beam_buf_list_tl(proc->heap, base, cur, &tl) != BEAM_OK ||
                    hof_pair_unpack(proc->heap, base, hd, &a, &b) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                proc->heap[list_a_base + 2U * i] = a;
                proc->heap[list_a_base + 2U * i + 1U] =
                    (i + 1U < len)
                        ? beam_make_boxed(BEAM_TT_LIST, list_a_base + 2U * (i + 1U))
                        : BEAM_TERM_NIL;
                proc->heap[list_b_base + 2U * i] = b;
                proc->heap[list_b_base + 2U * i + 1U] =
                    (i + 1U < len)
                        ? beam_make_boxed(BEAM_TT_LIST, list_b_base + 2U * (i + 1U))
                        : BEAM_TERM_NIL;
                cur = tl;
            }
            proc->heap[tup_base + 0U] = 2ULL;
            proc->heap[tup_base + 1U] =
                (len > 0U) ? beam_make_boxed(BEAM_TT_LIST, list_a_base) : BEAM_TERM_NIL;
            proc->heap[tup_base + 2U] =
                (len > 0U) ? beam_make_boxed(BEAM_TT_LIST, list_b_base) : BEAM_TERM_NIL;
            proc->heap_top = base + need;
            *out_res = beam_make_boxed(BEAM_TT_TUPLE, tup_base);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_split && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t n = beam_get_int(args[0]);
            if (n < 0) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t saved[2] = { args[0], args[1] };
            uint32_t len = 0U;
            if (lists_validate_proper(proc->heap, proc->heap_top, saved[1], &len) != BEAM_OK ||
                (uint64_t)n > (uint64_t)len) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t k = (uint32_t)n;
            if (k > (UINT32_MAX - 3U) / 2U) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t need = 3U + 2U * k;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 2U, saved, need, live_x, NULL,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            uint32_t base = proc->heap_top;
            if (base > proc->heap_cap || proc->heap_cap - base < need) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t cur = saved[1];
            for (uint32_t i = 0U; i < k; i++) {
                beam_term_t hd = BEAM_TERM_NIL, tl = BEAM_TERM_NIL;
                if (beam_buf_list_hd(proc->heap, base, cur, &hd) != BEAM_OK ||
                    beam_buf_list_tl(proc->heap, base, cur, &tl) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                proc->heap[base + 2U * i] = hd;
                proc->heap[base + 2U * i + 1U] =
                    (i + 1U < k)
                        ? beam_make_boxed(BEAM_TT_LIST, base + 2U * (i + 1U))
                        : BEAM_TERM_NIL;
                cur = tl;
            }
            uint32_t tup_base = base + 2U * k;
            proc->heap[tup_base + 0U] = 2ULL;
            proc->heap[tup_base + 1U] =
                (k > 0U) ? beam_make_boxed(BEAM_TT_LIST, base) : BEAM_TERM_NIL;
            proc->heap[tup_base + 2U] = cur;
            proc->heap_top = base + need;
            *out_res = beam_make_boxed(BEAM_TT_TUPLE, tup_base);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_seq && (arity == 2U || arity == 3U)) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT ||
                beam_term_tag(args[1]) != BEAM_TT_INT ||
                (arity == 3U && beam_term_tag(args[2]) != BEAM_TT_INT)) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t first = beam_get_int(args[0]);
            int64_t last = beam_get_int(args[1]);
            int64_t inc = (arity == 3U) ? beam_get_int(args[2]) : 1LL;
            uint64_t count = 0ULL;
            if (lists_seq_count(first, last, inc, &count) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (count == 0ULL) {
                *out_res = BEAM_TERM_NIL;
                return BIF_DONE;
            }
            if (count > (uint64_t)(UINT32_MAX / 2U)) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t len = (uint32_t)count;
            uint32_t need = 2U * len;
            beam_term_t saved[3] = {
                args[0],
                args[1],
                (arity == 3U) ? args[2] : beam_make_int(1)
            };
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, arity, saved, need, live_x, NULL,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            uint32_t base = proc->heap_top;
            if (base > proc->heap_cap || proc->heap_cap - base < need) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t cur = first;
            for (uint32_t i = 0U; i < len; i++) {
                proc->heap[base + 2U * i] = beam_make_int(cur);
                proc->heap[base + 2U * i + 1U] =
                    (i + 1U < len)
                        ? beam_make_boxed(BEAM_TT_LIST, base + 2U * (i + 1U))
                        : BEAM_TERM_NIL;
                if (i + 1U < len) {
                    cur = (int64_t)((uint64_t)cur + (uint64_t)inc);
                }
            }
            proc->heap_top = base + need;
            *out_res = beam_make_boxed(BEAM_TT_LIST, base);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_last && arity == 1U) {
            beam_term_t cur = args[0];
            if (beam_term_tag(cur) != BEAM_TT_LIST) {
                *out_exit_reason = beam_make_atom(vm->a_function_clause);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t steps = 0U;
            uint32_t max_steps = (proc->heap_top / 2U) + 1U;
            beam_term_t hd = BEAM_TERM_NIL;
            beam_term_t tl = BEAM_TERM_NIL;
            for (;;) {
                if (beam_term_tag(cur) != BEAM_TT_LIST || steps >= max_steps) {
                    *out_exit_reason = beam_make_atom(vm->a_function_clause);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                if (beam_buf_list_hd(proc->heap, proc->heap_top, cur, &hd) != BEAM_OK ||
                    beam_buf_list_tl(proc->heap, proc->heap_top, cur, &tl) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_function_clause);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                if (tl == BEAM_TERM_NIL) {
                    *out_res = hd;
                    return BIF_DONE;
                }
                cur = tl;
                steps++;
            }
        }
        if (fun_atom == vm->a_nthtail && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_function_clause);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t n = beam_get_int(args[0]);
            if (n < 0) {
                *out_exit_reason = beam_make_atom(vm->a_function_clause);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t cur = args[1];
            if (n == 0) {
                if (cur == BEAM_TERM_NIL || beam_term_tag(cur) == BEAM_TT_LIST) {
                    *out_res = cur;
                    return BIF_DONE;
                }
                *out_exit_reason = beam_make_atom(vm->a_function_clause);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t steps = 0U;
            uint32_t max_steps = (proc->heap_top / 2U) + 1U;
            while (n > 0) {
                if (beam_term_tag(cur) != BEAM_TT_LIST || steps >= max_steps) {
                    *out_exit_reason = beam_make_atom(vm->a_function_clause);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                beam_term_t tl = BEAM_TERM_NIL;
                if (beam_buf_list_tl(proc->heap, proc->heap_top, cur, &tl) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_function_clause);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                cur = tl;
                n--;
                steps++;
            }
            *out_res = cur;
            return BIF_DONE;
        }
        if (fun_atom == vm->a_nth && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_function_clause);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t n = beam_get_int(args[0]);
            if (n < 1) {
                *out_exit_reason = beam_make_atom(vm->a_function_clause);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t cur = args[1];
            uint32_t steps = 0U;
            uint32_t max_steps = (proc->heap_top / 2U) + 1U;
            for (;;) {
                if (beam_term_tag(cur) != BEAM_TT_LIST || steps >= max_steps) {
                    *out_exit_reason = beam_make_atom(vm->a_function_clause);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                if (n == 1) {
                    beam_term_t hd = BEAM_TERM_NIL;
                    if (beam_buf_list_hd(proc->heap, proc->heap_top, cur, &hd) != BEAM_OK) {
                        *out_exit_reason = beam_make_atom(vm->a_function_clause);
                        *out_is_crash = 1;
                        return BIF_FAIL_EXIT;
                    }
                    *out_res = hd;
                    return BIF_DONE;
                }
                beam_term_t tl = BEAM_TERM_NIL;
                if (beam_buf_list_tl(proc->heap, proc->heap_top, cur, &tl) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_function_clause);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                cur = tl;
                n--;
                steps++;
            }
        }
        if (fun_atom == vm->a_sum && arity == 1U) {
            uint32_t len = 0U;
            if (lists_validate_proper(proc->heap, proc->heap_top, args[0], &len) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            /* Unsigned accumulation matches beam_vm.c's 61-bit signed wrap
             * semantics with zero signed overflow UB. */
            uint64_t acc = 0ULL;
            beam_term_t cur = args[0];
            for (uint32_t i = 0U; i < len; i++) {
                beam_term_t hd = BEAM_TERM_NIL, tl = BEAM_TERM_NIL;
                if (beam_buf_list_hd(proc->heap, proc->heap_top, cur, &hd) != BEAM_OK ||
                    beam_buf_list_tl(proc->heap, proc->heap_top, cur, &tl) != BEAM_OK ||
                    beam_term_tag(hd) != BEAM_TT_INT) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                acc += (uint64_t)beam_get_int(hd);
                cur = tl;
            }
            *out_res = (acc << 3) | BEAM_TT_INT;
            return BIF_DONE;
        }
        if (fun_atom == vm->a_duplicate && arity == 2U) {
            if (beam_term_tag(args[0]) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_function_clause);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t n = beam_get_int(args[0]);
            if (n < 0) {
                *out_exit_reason = beam_make_atom(vm->a_function_clause);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (n == 0) {
                *out_res = BEAM_TERM_NIL;
                return BIF_DONE;
            }
            if ((uint64_t)n > (uint64_t)(UINT32_MAX / 2U)) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t len = (uint32_t)n;
            uint32_t need = 2U * len;
            beam_term_t saved[2] = { args[0], args[1] };
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 2U, saved, need, live_x, NULL,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            uint32_t base = proc->heap_top;
            if (base > proc->heap_cap || proc->heap_cap - base < need) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t elem = saved[1];
            for (uint32_t i = 0U; i < len; i++) {
                proc->heap[base + 2U * i] = elem;
                proc->heap[base + 2U * i + 1U] =
                    (i + 1U < len)
                        ? beam_make_boxed(BEAM_TT_LIST, base + 2U * (i + 1U))
                        : BEAM_TERM_NIL;
            }
            proc->heap_top = base + need;
            *out_res = beam_make_boxed(BEAM_TT_LIST, base);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_sublist && (arity == 2U || arity == 3U)) {
            /* Exact OTP stdlib/src/lists.erl clauses (cycle-bounded):
             *   sublist(List, L) when is_integer(L), is_list(List) -> sublist_2(List, L).
             *   sublist_2([H|T], L) when L > 0 -> [H|sublist_2(T, L-1)];
             *   sublist_2(_, 0) -> [];
             *   sublist_2(List, L) when is_list(List), L > 0 -> [].
             *   sublist(List, 1, L) when is_list(List), is_integer(L), L >= 0 -> sublist(List, L);
             *   sublist([], S, _L) when is_integer(S), S >= 2 -> [];
             *   sublist([_|T], S, L) when is_integer(S), S >= 2 -> sublist(T, S-1, L). */
            beam_term_t saved[3] = {
                args[0],
                args[1],
                (arity == 3U) ? args[2] : BEAM_TERM_NIL
            };
            int64_t start = 1LL;
            beam_term_t len_term = args[1];
            beam_term_t cur = args[0];
            uint32_t steps = 0U;
            uint32_t max_steps = (proc->heap_top / 2U) + 1U;
            if (arity == 3U) {
                if (beam_term_tag(args[1]) != BEAM_TT_INT) {
                    *out_exit_reason = beam_make_atom(vm->a_function_clause);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                start = beam_get_int(args[1]);
                if (start < 1) {
                    *out_exit_reason = beam_make_atom(vm->a_function_clause);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                len_term = args[2];
                int64_t rem = start;
                while (rem > 1) {
                    if (cur == BEAM_TERM_NIL) {
                        *out_res = BEAM_TERM_NIL;
                        return BIF_DONE;
                    }
                    if (beam_term_tag(cur) != BEAM_TT_LIST || steps >= max_steps) {
                        *out_exit_reason = beam_make_atom(vm->a_function_clause);
                        *out_is_crash = 1;
                        return BIF_FAIL_EXIT;
                    }
                    beam_term_t tl = BEAM_TERM_NIL;
                    if (beam_buf_list_tl(proc->heap, proc->heap_top, cur, &tl) != BEAM_OK) {
                        *out_exit_reason = beam_make_atom(vm->a_function_clause);
                        *out_is_crash = 1;
                        return BIF_FAIL_EXIT;
                    }
                    cur = tl;
                    rem--;
                    steps++;
                }
            }
            if (beam_term_tag(len_term) != BEAM_TT_INT) {
                *out_exit_reason = beam_make_atom(vm->a_function_clause);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            int64_t req_len = beam_get_int(len_term);
            if (req_len < 0) {
                *out_exit_reason = beam_make_atom(vm->a_function_clause);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (cur != BEAM_TERM_NIL && beam_term_tag(cur) != BEAM_TT_LIST) {
                *out_exit_reason = beam_make_atom(vm->a_function_clause);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t actual = 0U;
            beam_term_t scan = cur;
            while ((uint64_t)actual < (uint64_t)req_len && scan != BEAM_TERM_NIL) {
                if (beam_term_tag(scan) != BEAM_TT_LIST || steps >= max_steps) {
                    *out_exit_reason = beam_make_atom(vm->a_function_clause);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                beam_term_t tl = BEAM_TERM_NIL;
                if (beam_buf_list_tl(proc->heap, proc->heap_top, scan, &tl) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_function_clause);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                scan = tl;
                actual++;
                steps++;
            }
            if (actual == 0U) {
                *out_res = BEAM_TERM_NIL;
                return BIF_DONE;
            }
            if (actual > UINT32_MAX / 2U) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t need = 2U * actual;
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, arity, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            uint32_t base = proc->heap_top;
            if (base > proc->heap_cap || proc->heap_cap - base < need) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (did_gc) {
                cur = saved[0];
                int64_t rem = start;
                while (rem > 1) {
                    beam_term_t tl = BEAM_TERM_NIL;
                    if (beam_buf_list_tl(proc->heap, base, cur, &tl) != BEAM_OK) {
                        *out_exit_reason = beam_make_atom(vm->a_function_clause);
                        *out_is_crash = 1;
                        return BIF_FAIL_EXIT;
                    }
                    cur = tl;
                    rem--;
                }
            }
            for (uint32_t i = 0U; i < actual; i++) {
                beam_term_t hd = BEAM_TERM_NIL, tl = BEAM_TERM_NIL;
                if (beam_buf_list_hd(proc->heap, base, cur, &hd) != BEAM_OK ||
                    beam_buf_list_tl(proc->heap, base, cur, &tl) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_function_clause);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                proc->heap[base + 2U * i] = hd;
                proc->heap[base + 2U * i + 1U] =
                    (i + 1U < actual)
                        ? beam_make_boxed(BEAM_TT_LIST, base + 2U * (i + 1U))
                        : BEAM_TERM_NIL;
                cur = tl;
            }
            proc->heap_top = base + need;
            *out_res = beam_make_boxed(BEAM_TT_LIST, base);
            return BIF_DONE;
        }
        if (fun_atom == vm->a_droplast && arity == 1U) {
            beam_term_t saved[1] = { args[0] };
            uint32_t len = 0U;
            if (lists_validate_proper(proc->heap, proc->heap_top, saved[0], &len) != BEAM_OK ||
                len == 0U) {
                *out_exit_reason = beam_make_atom(vm->a_function_clause);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (len == 1U) {
                *out_res = BEAM_TERM_NIL;
                return BIF_DONE;
            }
            uint32_t out_len = len - 1U;
            if (out_len > UINT32_MAX / 2U) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t need = 2U * out_len;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 1U, saved, need, live_x, NULL,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            uint32_t base = proc->heap_top;
            if (base > proc->heap_cap || proc->heap_cap - base < need) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t cur = saved[0];
            for (uint32_t i = 0U; i < out_len; i++) {
                beam_term_t hd = BEAM_TERM_NIL, tl = BEAM_TERM_NIL;
                if (beam_buf_list_hd(proc->heap, base, cur, &hd) != BEAM_OK ||
                    beam_buf_list_tl(proc->heap, base, cur, &tl) != BEAM_OK) {
                    *out_exit_reason = beam_make_atom(vm->a_function_clause);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
                proc->heap[base + 2U * i] = hd;
                proc->heap[base + 2U * i + 1U] =
                    (i + 1U < out_len)
                        ? beam_make_boxed(BEAM_TT_LIST, base + 2U * (i + 1U))
                        : BEAM_TERM_NIL;
                cur = tl;
            }
            proc->heap_top = base + need;
            *out_res = beam_make_boxed(BEAM_TT_LIST, base);
            return BIF_DONE;
        }
        if ((fun_atom == vm->a_sort || fun_atom == vm->a_usort) && arity == 1U) {
            int unique = (fun_atom == vm->a_usort);
            beam_term_t saved[1] = { args[0] };
            uint32_t len = 0U;
            if (lists_validate_proper(proc->heap, proc->heap_top, saved[0], &len) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (len <= 1U) {
                *out_res = (len == 0U) ? BEAM_TERM_NIL : saved[0];
                return BIF_DONE;
            }
            if (len > BEAM_MAX_PROC_HEAP_WORDS / 2U) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t out_len = 0U;
            if (lists_sort_run(vm, proc->heap, proc->heap_top, saved[0],
                               len, unique, 0U, vm->gc_to, &out_len) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t need = 2U * out_len;
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 1U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            uint32_t base = proc->heap_top;
            if (base > proc->heap_cap || proc->heap_cap - base < need) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (did_gc) {
                uint32_t re_out_len = 0U;
                if (lists_sort_run(vm, proc->heap, base, saved[0],
                                   len, unique, 0U, vm->gc_to, &re_out_len) != BEAM_OK ||
                    re_out_len != out_len) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
            }
            for (uint32_t i = 0U; i < out_len; i++) {
                proc->heap[base + 2U * i] = vm->gc_to[i];
                proc->heap[base + 2U * i + 1U] =
                    (i + 1U < out_len)
                        ? beam_make_boxed(BEAM_TT_LIST, base + 2U * (i + 1U))
                        : BEAM_TERM_NIL;
            }
            proc->heap_top = base + need;
            *out_res = beam_make_boxed(BEAM_TT_LIST, base);
            return BIF_DONE;
        }
        if ((fun_atom == vm->a_keysort || fun_atom == vm->a_ukeysort) && arity == 2U) {
            int unique = (fun_atom == vm->a_ukeysort);
            uint64_t upos = 0U;
            if (lists_parse_keypos(args[0], &upos) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t saved[2] = { args[0], args[1] };
            uint32_t len = 0U;
            if (lists_validate_proper(proc->heap, proc->heap_top, saved[1], &len) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (len <= 1U) {
                *out_res = (len == 0U) ? BEAM_TERM_NIL : saved[1];
                return BIF_DONE;
            }
            if (len > BEAM_MAX_PROC_HEAP_WORDS / 2U) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t out_len = 0U;
            if (lists_sort_run(vm, proc->heap, proc->heap_top, saved[1],
                               len, unique, upos, vm->gc_to, &out_len) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t need = 2U * out_len;
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 2U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            uint32_t base = proc->heap_top;
            if (base > proc->heap_cap || proc->heap_cap - base < need) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (did_gc) {
                uint32_t re_out_len = 0U;
                if (lists_sort_run(vm, proc->heap, base, saved[1],
                                   len, unique, upos, vm->gc_to, &re_out_len) != BEAM_OK ||
                    re_out_len != out_len) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
            }
            for (uint32_t i = 0U; i < out_len; i++) {
                proc->heap[base + 2U * i] = vm->gc_to[i];
                proc->heap[base + 2U * i + 1U] =
                    (i + 1U < out_len)
                        ? beam_make_boxed(BEAM_TT_LIST, base + 2U * (i + 1U))
                        : BEAM_TERM_NIL;
            }
            proc->heap_top = base + need;
            *out_res = beam_make_boxed(BEAM_TT_LIST, base);
            return BIF_DONE;
        }
        if ((fun_atom == vm->a_keymerge || fun_atom == vm->a_ukeymerge) && arity == 3U) {
            int unique = (fun_atom == vm->a_ukeymerge);
            uint64_t upos = 0U;
            if (lists_parse_keypos(args[0], &upos) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            beam_term_t saved[3] = { args[0], args[1], args[2] };
            uint32_t len1 = 0U, len2 = 0U;
            if (lists_validate_proper(proc->heap, proc->heap_top, saved[1], &len1) != BEAM_OK ||
                lists_validate_proper(proc->heap, proc->heap_top, saved[2], &len2) != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (len1 == 0U) {
                *out_res = saved[2];
                return BIF_DONE;
            }
            if (len2 == 0U) {
                *out_res = saved[1];
                return BIF_DONE;
            }
            uint32_t prefix_len = 0U;
            beam_term_t rem_tail = BEAM_TERM_NIL;
            int mrc = lists_keymerge_run(vm, proc->heap, proc->heap_top,
                                         saved[1], saved[2], upos, unique,
                                         vm->gc_to, BEAM_MAX_PROC_HEAP_WORDS / 2U,
                                         &prefix_len, &rem_tail);
            if (mrc == BEAM_ERR_HEAP_FULL) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (mrc != BEAM_OK) {
                *out_exit_reason = beam_make_atom(vm->a_badarg);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            uint32_t need = 2U * prefix_len;
            int did_gc = 0;
            bif_status_t hst = bif_ensure_heap_saving_args(
                vm, proc_io, args, 3U, saved, need, live_x, &did_gc,
                out_exit_reason, out_is_crash);
            if (hst != BIF_DONE) {
                return hst;
            }
            proc = *proc_io;
            uint32_t base = proc->heap_top;
            if (base > proc->heap_cap || proc->heap_cap - base < need) {
                vm->stats.heap_limit_kills++;
                *out_exit_reason = beam_make_atom(vm->a_heap_limit);
                *out_is_crash = 1;
                return BIF_FAIL_EXIT;
            }
            if (did_gc) {
                uint32_t re_prefix_len = 0U;
                if (lists_keymerge_run(vm, proc->heap, base,
                                       saved[1], saved[2], upos, unique,
                                       vm->gc_to, BEAM_MAX_PROC_HEAP_WORDS / 2U,
                                       &re_prefix_len, &rem_tail) != BEAM_OK ||
                    re_prefix_len != prefix_len) {
                    *out_exit_reason = beam_make_atom(vm->a_badarg);
                    *out_is_crash = 1;
                    return BIF_FAIL_EXIT;
                }
            }
            for (uint32_t i = 0U; i < prefix_len; i++) {
                proc->heap[base + 2U * i] = vm->gc_to[i];
                proc->heap[base + 2U * i + 1U] =
                    (i + 1U < prefix_len)
                        ? beam_make_boxed(BEAM_TT_LIST, base + 2U * (i + 1U))
                        : rem_tail;
            }
            proc->heap_top = base + need;
            *out_res = beam_make_boxed(BEAM_TT_LIST, base);
            return BIF_DONE;
        }
        /* Unknown lists:* function -> fail closed with cap_denied. */
        vm->stats.cap_denials++;
        *out_exit_reason = beam_make_atom(vm->a_cap_denied);
        return BIF_FAIL_EXIT;
    }

    /* --------------------------------------------------------------------- */
    /* Otherwise: check if calling a loaded user module export.              */
    /* --------------------------------------------------------------------- */
    uint32_t tmod_idx = 0;
    if (find_module_by_atom(vm, mod_atom, &tmod_idx) == BEAM_OK) {
        uint32_t tlbl = 0;
        if (find_export_by_atom(&vm->modules[tmod_idx], fun_atom, arity, &tlbl) == BEAM_OK) {
            proc->mod_idx = tmod_idx;
            proc->pc = vm->modules[tmod_idx].label_off[tlbl];
            return BIF_TAIL_JUMP;
        }
    }

    /* Strictly deny all ambient modules (os:cmd, file:open, gen_tcp:connect, etc.). */
    vm->stats.cap_denials++;
    *out_exit_reason = beam_make_atom(vm->a_cap_denied);
    return BIF_FAIL_EXIT;
}

static int buf_alloc_fun(beam_term_t *heap, uint32_t cap, uint32_t *top,
                         uint32_t mod_idx, uint32_t fun_idx,
                         uint32_t arity, uint32_t label,
                         const beam_term_t *env, uint32_t num_free,
                         beam_term_t *out) {
    if (num_free > BEAM_FUN_MAX_FREE) {
        return BEAM_ERR_OVERFLOW;
    }
    uint32_t need = 3U + num_free;
    if (cap - *top < need) {
        return BEAM_ERR_HEAP_FULL;
    }
    uint32_t off = *top;
    heap[off] = BEAM_HDR_FUN_MAGIC | (uint64_t)num_free;
    heap[off + 1U] = ((uint64_t)mod_idx << 32) | (uint64_t)fun_idx;
    heap[off + 2U] = ((uint64_t)arity << 32) | (uint64_t)label;
    for (uint32_t i = 0; i < num_free; i++) {
        heap[off + 3U + i] = env[i];
    }
    *top += need;
    *out = beam_make_boxed(BEAM_TT_TUPLE, off);
    return BEAM_OK;
}

static int buf_alloc_ms(beam_term_t *heap, uint32_t cap, uint32_t *top,
                        beam_term_t src_bin, uint64_t bit_pos,
                        beam_term_t *out) {
    if (cap - *top < 4U) {
        return BEAM_ERR_HEAP_FULL;
    }
    uint32_t off = *top;
    heap[off] = BEAM_HDR_MS_MAGIC;
    heap[off + 1U] = src_bin;
    heap[off + 2U] = bit_pos;
    heap[off + 3U] = bit_pos;
    *top += 4U;
    *out = beam_make_boxed(BEAM_TT_TUPLE, off);
    return BEAM_OK;
}

static int term_is_fun(const beam_term_t *heap, uint32_t heap_len, beam_term_t t,
                       uint32_t *out_off, uint32_t *out_nfree) {
    if (beam_term_tag(t) != BEAM_TT_TUPLE || heap == NULL) {
        return 0;
    }
    uint32_t off = beam_boxed_off(t);
    if (off >= heap_len || !beam_is_fun_hdr(heap[off])) {
        return 0;
    }
    uint32_t nfree = (uint32_t)(heap[off] & 0xFFFFFFFFULL);
    if (nfree > BEAM_FUN_MAX_FREE || 3U + nfree > heap_len - off) {
        return 0;
    }
    if (out_off != NULL) *out_off = off;
    if (out_nfree != NULL) *out_nfree = nfree;
    return 1;
}

static int term_is_ms(const beam_term_t *heap, uint32_t heap_len, beam_term_t t,
                      uint32_t *out_off) {
    if (beam_term_tag(t) != BEAM_TT_TUPLE || heap == NULL) {
        return 0;
    }
    uint32_t off = beam_boxed_off(t);
    if (off >= heap_len || 4U > heap_len - off || !beam_is_ms_hdr(heap[off])) {
        return 0;
    }
    if (out_off != NULL) *out_off = off;
    return 1;
}

/* Extract up to 60 bits from a binary at bit_pos (big- or little-endian, signed/unsigned). */
static int bs_extract_int(const uint8_t *bytes, uint32_t blen,
                          uint64_t bit_pos, uint64_t total_bits,
                          uint32_t flags, int64_t *out_val) {
    uint64_t total_bin_bits = (uint64_t)blen * 8ULL;
    if (bit_pos > total_bin_bits || total_bits > total_bin_bits - bit_pos) {
        return BEAM_ERR_TRUNCATED;
    }
    if (total_bits > 60ULL) {
        return BEAM_ERR_OVERFLOW;
    }
    if (total_bits == 0ULL) {
        *out_val = 0;
        return BEAM_OK;
    }
    uint64_t raw = 0ULL;
    if ((flags & BEAM_BSF_LITTLE) != 0U) {
        uint64_t full_bytes = total_bits / 8ULL;
        uint64_t rem_bits = total_bits % 8ULL;
        for (uint64_t i = 0; i < full_bytes; i++) {
            uint64_t bp = bit_pos + i * 8ULL;
            uint64_t bv = 0ULL;
            for (uint64_t j = 0; j < 8ULL; j++) {
                uint64_t bpi = bp + j;
                bv = (bv << 1) | (uint64_t)((bytes[bpi >> 3] >> (7U - (bpi & 7U))) & 1U);
            }
            raw |= bv << (i * 8ULL);
        }
        if (rem_bits > 0ULL) {
            uint64_t bp = bit_pos + full_bytes * 8ULL;
            uint64_t bv = 0ULL;
            for (uint64_t j = 0; j < rem_bits; j++) {
                uint64_t bpi = bp + j;
                bv = (bv << 1) | (uint64_t)((bytes[bpi >> 3] >> (7U - (bpi & 7U))) & 1U);
            }
            raw |= bv << (full_bytes * 8ULL);
        }
    } else {
        for (uint64_t i = 0; i < total_bits; i++) {
            uint64_t bp = bit_pos + i;
            uint8_t bit = (uint8_t)((bytes[bp >> 3] >> (7U - (bp & 7U))) & 1U);
            raw = (raw << 1) | (uint64_t)bit;
        }
    }
    if ((flags & BEAM_BSF_SIGNED) != 0U) {
        uint64_t sign_bit = 1ULL << (total_bits - 1U);
        if ((raw & sign_bit) != 0ULL) {
            uint64_t mask = (sign_bit << 1) - 1ULL;
            *out_val = (int64_t)(raw | ~mask);
            return BEAM_OK;
        }
    }
    *out_val = (int64_t)raw;
    return BEAM_OK;
}

/* Resolve a match context register operand to its backing binary view. */
static int bs_resolve_ctx(const beam_module_t *mod, const beam_proc_t *proc,
                          const beam_operand_t *ctx_op,
                          uint32_t *out_ctx_off, const uint8_t **out_bytes,
                          uint32_t *out_blen, uint64_t *out_bit_pos) {
    beam_term_t ctx_term = BEAM_TERM_NIL;
    const beam_term_t *h = NULL;
    uint32_t hlen = 0U;
    int rc = read_op_view(mod, proc, ctx_op, &ctx_term, &h, &hlen);
    if (rc != BEAM_OK || h != proc->heap) {
        return BEAM_ERR_BAD_ARG;
    }
    uint32_t ctx_off = 0U;
    if (!term_is_ms(proc->heap, proc->heap_top, ctx_term, &ctx_off)) {
        return BEAM_ERR_BAD_ARG;
    }
    beam_term_t bin_term = proc->heap[ctx_off + 1U];
    const uint8_t *bytes = NULL;
    uint32_t blen = 0U;
    rc = beam_buf_bin_bytes(proc->heap, proc->heap_top, bin_term, &bytes, &blen);
    if (rc != BEAM_OK) {
        return rc;
    }
    *out_ctx_off = ctx_off;
    *out_bytes = bytes;
    *out_blen = blen;
    *out_bit_pos = proc->heap[ctx_off + 2U];
    return BEAM_OK;
}

static int bs_fail_or_crash(beam_vm_t *vm, const beam_module_t *mod, beam_proc_t *proc,
                            int64_t fail_lbl, uint32_t root_slot, uint32_t root_gen) {
    if (fail_lbl != 0) {
        return jump_label(mod, proc, fail_lbl);
    }
    terminate_proc_crash(vm, proc, vm->a_badmatch, NULL, root_slot, root_gen);
    return BEAM_OK;
}

static void bs_write_int_bits(uint8_t *dst, uint64_t bit_pos,
                              uint64_t total_bits, uint32_t flags, uint64_t val) {
    if (total_bits == 0ULL) {
        return;
    }
    if ((flags & BEAM_BSF_LITTLE) != 0U) {
        uint64_t full_bytes = total_bits / 8ULL;
        uint64_t rem_bits = total_bits % 8ULL;
        for (uint64_t i = 0; i < full_bytes; i++) {
            uint8_t bv = (uint8_t)((val >> (i * 8ULL)) & 0xFFULL);
            uint64_t bp = bit_pos + i * 8ULL;
            for (uint64_t j = 0; j < 8ULL; j++) {
                if (((bv >> (7U - j)) & 1U) != 0U) {
                    uint64_t bpi = bp + j;
                    dst[bpi >> 3] |= (uint8_t)(1U << (7U - (bpi & 7U)));
                }
            }
        }
        if (rem_bits > 0ULL) {
            uint8_t rv = (uint8_t)(val >> (full_bytes * 8ULL));
            uint64_t bp = bit_pos + full_bytes * 8ULL;
            for (uint64_t j = 0; j < rem_bits; j++) {
                if (((rv >> (rem_bits - 1ULL - j)) & 1U) != 0U) {
                    uint64_t bpi = bp + j;
                    dst[bpi >> 3] |= (uint8_t)(1U << (7U - (bpi & 7U)));
                }
            }
        }
    } else {
        for (uint64_t i = 0; i < total_bits; i++) {
            uint64_t bp = bit_pos + i;
            if (((val >> (total_bits - 1ULL - i)) & 1ULL) != 0ULL) {
                dst[bp >> 3] |= (uint8_t)(1U << (7U - (bp & 7U)));
            }
        }
    }
}

static void bs_write_bytes(uint8_t *dst, uint64_t bit_pos,
                           const uint8_t *src, uint32_t len) {
    if (len == 0U) {
        return;
    }
    if ((bit_pos & 7ULL) == 0ULL) {
        beam_copy(dst + (bit_pos >> 3), src, len);
        return;
    }
    uint64_t shift = bit_pos & 7ULL;
    size_t boff = (size_t)(bit_pos >> 3);
    for (uint32_t i = 0; i < len; i++) {
        dst[boff + i] |= (uint8_t)(src[i] >> shift);
        dst[boff + i + 1U] |= (uint8_t)(src[i] << (8U - shift));
    }
}

static int utf8_encode_cp(int64_t cp, uint8_t out[4], uint32_t *out_len) {
    if (cp < 0 || cp > 0x10FFFF || (cp >= 0xD800 && cp <= 0xDFFF)) {
        return BEAM_ERR_BAD_ARG;
    }
    if (cp <= 0x7F) {
        out[0] = (uint8_t)cp;
        *out_len = 1U;
    } else if (cp <= 0x7FF) {
        out[0] = (uint8_t)(0xC0U | ((uint32_t)cp >> 6));
        out[1] = (uint8_t)(0x80U | ((uint32_t)cp & 0x3FU));
        *out_len = 2U;
    } else if (cp <= 0xFFFF) {
        out[0] = (uint8_t)(0xE0U | ((uint32_t)cp >> 12));
        out[1] = (uint8_t)(0x80U | (((uint32_t)cp >> 6) & 0x3FU));
        out[2] = (uint8_t)(0x80U | ((uint32_t)cp & 0x3FU));
        *out_len = 3U;
    } else {
        out[0] = (uint8_t)(0xF0U | ((uint32_t)cp >> 18));
        out[1] = (uint8_t)(0x80U | (((uint32_t)cp >> 12) & 0x3FU));
        out[2] = (uint8_t)(0x80U | (((uint32_t)cp >> 6) & 0x3FU));
        out[3] = (uint8_t)(0x80U | ((uint32_t)cp & 0x3FU));
        *out_len = 4U;
    }
    return BEAM_OK;
}

static int bs_fail_or_crash_reason(beam_vm_t *vm, const beam_module_t *mod,
                                   beam_proc_t *proc, int64_t fail_lbl,
                                   uint32_t reason_atom,
                                   uint32_t root_slot, uint32_t root_gen) {
    if (fail_lbl != 0) {
        return jump_label(mod, proc, fail_lbl);
    }
    terminate_proc_crash(vm, proc, reason_atom, NULL, root_slot, root_gen);
    return BEAM_OK;
}

static int handle_heap_full(beam_vm_t *vm, beam_proc_t *proc,
                            uint32_t root_slot, uint32_t root_gen) {
    vm->stats.heap_limit_kills++;
    terminate_proc_crash(vm, proc, vm->a_heap_limit, NULL, root_slot, root_gen);
    return BEAM_OK;
}

static int bs_start_match_exec(beam_vm_t *vm, const beam_module_t *mod, beam_proc_t **proc_io,
                               const beam_operand_t *fail_op,
                               const beam_operand_t *bin_op,
                               uint32_t live_x,
                               const beam_operand_t *dst_op,
                               uint32_t next_pc,
                               uint32_t root_slot, uint32_t root_gen) {
    beam_proc_t *proc = *proc_io;
    int64_t fail_lbl = 0;
    if (fail_op->tag == BEAM_TAG_F) {
        fail_lbl = fail_op->val;
    } else if (fail_op->tag == BEAM_TAG_A && fail_op->val >= 1 &&
               (uint32_t)fail_op->val <= mod->atom_count) {
        uint32_t ga = mod->global_atoms[(uint32_t)fail_op->val];
        if (ga != vm->a_no_fail && ga != vm->a_resume) {
            return BEAM_ERR_BAD_OPERAND;
        }
        fail_lbl = 0;
    } else {
        return BEAM_ERR_BAD_OPERAND;
    }

    uint32_t lit_need = lit_op_words(mod, bin_op);
    int rc = ensure_heap_space(vm, proc_io, 4U + lit_need, live_x);
    proc = *proc_io;
    if (rc == BEAM_ERR_HEAP_FULL) {
        return handle_heap_full(vm, proc, root_slot, root_gen);
    }
    if (rc != BEAM_OK) {
        return rc;
    }
    beam_term_t src_val = BEAM_TERM_NIL;
    rc = read_op_val(vm, mod, proc, bin_op, &src_val);
    if (rc != BEAM_OK) {
        return rc;
    }
    beam_term_t backing_bin = BEAM_TERM_NIL;
    uint64_t start_bit = 0ULL;
    uint32_t ms_off = 0U;
    if (beam_term_tag(src_val) == BEAM_TT_BIN) {
        backing_bin = src_val;
        start_bit = 0ULL;
    } else if (term_is_ms(proc->heap, proc->heap_top, src_val, &ms_off)) {
        backing_bin = proc->heap[ms_off + 1U];
        start_bit = proc->heap[ms_off + 2U];
    } else {
        return bs_fail_or_crash(vm, mod, proc, fail_lbl, root_slot, root_gen);
    }
    beam_term_t ms = BEAM_TERM_NIL;
    rc = buf_alloc_ms(proc->heap, proc->heap_cap, &proc->heap_top,
                      backing_bin, start_bit, &ms);
    if (rc != BEAM_OK) {
        return rc;
    }
    rc = write_op_reg(proc, dst_op, ms);
    if (rc != BEAM_OK) {
        return rc;
    }
    proc->pc = next_pc;
    return BEAM_OK;
}

static int invoke_fun_term(beam_vm_t *vm, beam_proc_t *proc,
                           beam_term_t closure, uint32_t arity,
                           uint32_t ret_pc,
                           uint32_t root_slot, uint32_t root_gen) {
    uint32_t off = 0U, nfree = 0U;
    if (!term_is_fun(proc->heap, proc->heap_top, closure, &off, &nfree)) {
        terminate_proc_crash(vm, proc, vm->a_badfun, NULL, root_slot, root_gen);
        return BEAM_OK;
    }
    uint64_t w1 = proc->heap[off + 1U];
    uint64_t w2 = proc->heap[off + 2U];
    uint32_t f_mod = (uint32_t)(w1 >> 32);
    uint32_t f_arity = (uint32_t)(w2 >> 32);
    uint32_t f_lbl = (uint32_t)(w2 & 0xFFFFFFFFULL);
    if (f_arity != arity) {
        terminate_proc_crash(vm, proc, vm->a_badarity, NULL, root_slot, root_gen);
        return BEAM_OK;
    }
    if (f_mod >= vm->module_count || !vm->modules[f_mod].loaded ||
        arity + nfree > BEAM_NUM_X_REGS) {
        return BEAM_ERR_BAD_OPERAND;
    }
    const beam_module_t *tmod = &vm->modules[f_mod];
    if (f_lbl < 1U || f_lbl > tmod->label_count || tmod->label_off[f_lbl] == 0U) {
        return BEAM_ERR_BAD_LABEL;
    }
    for (uint32_t i = 0; i < nfree; i++) {
        proc->x[arity + i] = proc->heap[off + 3U + i];
    }
    proc->cp_mod = proc->mod_idx;
    proc->cp_pc = ret_pc;
    proc->mod_idx = f_mod;
    proc->pc = tmod->label_off[f_lbl];
    return BEAM_OK;
}

/* ========================================================================= */
/* Single-instruction execution engine                                       */
/* ========================================================================= */

static void hof_pop_and_return(beam_vm_t *vm, beam_proc_t *proc, uint32_t base,
                               beam_term_t result, uint32_t root_slot, uint32_t root_gen) {
    uint64_t saved = proc->stack[base + 0U];
    for (uint32_t i = base; i < proc->stack_top; i++) {
        proc->stack[i] = BEAM_TERM_NIL;
        stack_cp_clear(proc, i);
    }
    proc->stack_top = base;
    proc->cp_mod = (uint32_t)(saved >> 32);
    proc->cp_pc = (uint32_t)(saved & 0xFFFFFFFFULL);
    proc->x[0] = result;
    if (proc->cp_pc == BEAM_CP_SENTINEL) {
        terminate_proc(vm, proc, beam_make_atom(vm->a_normal),
                       proc->x[0], 1, root_slot, root_gen);
        return;
    }
    proc->mod_idx = proc->cp_mod;
    proc->pc = proc->cp_pc;
}

static int step_hof_trampoline(beam_vm_t *vm, beam_proc_t **proc_io,
                               uint32_t root_slot, uint32_t root_gen) {
    beam_proc_t *proc = *proc_io;
    uint32_t hof_step = proc->pc;
    trace_mfa_t top_mfa = { 0U, 0U, 0U };
    if (!lookup_mfa(vm, BEAM_HOF_MOD_ID, hof_step, &top_mfa)) {
        return BEAM_ERR_BAD_OPERAND;
    }
    if (proc->stack_top < BEAM_HOF_FRAME_WORDS) {
        return BEAM_ERR_STACK_FULL;
    }
    uint32_t base = proc->stack_top - BEAM_HOF_FRAME_WORDS;
    if (!stack_cp_get(proc, base + 0U)) {
        return BEAM_ERR_CORRUPT;
    }

    int is_fold = (hof_step == BEAM_HOF_FOLDL_STEP || hof_step == BEAM_HOF_FOLDR_STEP);
    int is_maps_fold = (hof_step == BEAM_HOF_MAPS_FOLD_STEP);
    int is_maps_foreach = (hof_step == BEAM_HOF_MAPS_FOREACH_STEP);
    int is_maps_combine = (hof_step == BEAM_HOF_MAPS_MERGE_WITH_STEP ||
                           hof_step == BEAM_HOF_MAPS_INTERSECT_WITH_STEP);
    int is_maps_hof = (hof_step == BEAM_HOF_MAPS_FOLD_STEP ||
                       hof_step == BEAM_HOF_MAPS_MAP_STEP ||
                       hof_step == BEAM_HOF_MAPS_FILTER_STEP ||
                       hof_step == BEAM_HOF_MAPS_FOREACH_STEP ||
                       hof_step == BEAM_HOF_MAPS_FILTERMAP_STEP ||
                       is_maps_combine);
    beam_term_t ret_val = proc->x[0];
    beam_term_t new_acc = BEAM_TERM_NIL;
    if (hof_step == BEAM_HOF_MAP_STEP) {
        int rc = ensure_heap_space(vm, proc_io, 2U, 1U);
        proc = *proc_io;
        if (rc == BEAM_ERR_HEAP_FULL) {
            return handle_heap_full(vm, proc, root_slot, root_gen);
        }
        if (rc != BEAM_OK) {
            return rc;
        }
        ret_val = proc->x[0];
        beam_term_t old_acc = proc->stack[base + 3U];
        rc = buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                            ret_val, old_acc, &new_acc);
        if (rc != BEAM_OK) {
            return handle_heap_full(vm, proc, root_slot, root_gen);
        }
        proc->stack[base + 3U] = new_acc;
    } else if (hof_step == BEAM_HOF_FILTER_STEP) {
        if (ret_val == beam_make_atom(vm->a_true)) {
            int rc = ensure_heap_space(vm, proc_io, 2U, 1U);
            proc = *proc_io;
            if (rc == BEAM_ERR_HEAP_FULL) {
                return handle_heap_full(vm, proc, root_slot, root_gen);
            }
            if (rc != BEAM_OK) {
                return rc;
            }
            beam_term_t cur_hd = proc->stack[base + 4U];
            beam_term_t old_acc = proc->stack[base + 3U];
            rc = buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                                cur_hd, old_acc, &new_acc);
            if (rc != BEAM_OK) {
                return handle_heap_full(vm, proc, root_slot, root_gen);
            }
            proc->stack[base + 3U] = new_acc;
        } else if (ret_val == beam_make_atom(vm->a_false)) {
            new_acc = proc->stack[base + 3U];
        } else {
            terminate_proc_crash_detail(vm, proc, vm->a_case_clause,
                                        1, ret_val, proc->heap, proc->heap_top,
                                        &top_mfa, root_slot, root_gen);
            return BEAM_OK;
        }
    } else if (hof_step == BEAM_HOF_TAKEWHILE_STEP) {
        if (ret_val == beam_make_atom(vm->a_true)) {
            int rc = ensure_heap_space(vm, proc_io, 2U, 1U);
            proc = *proc_io;
            if (rc == BEAM_ERR_HEAP_FULL) {
                return handle_heap_full(vm, proc, root_slot, root_gen);
            }
            if (rc != BEAM_OK) {
                return rc;
            }
            beam_term_t cur_hd = proc->stack[base + 4U];
            beam_term_t old_acc = proc->stack[base + 3U];
            rc = buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                                cur_hd, old_acc, &new_acc);
            if (rc != BEAM_OK) {
                return handle_heap_full(vm, proc, root_slot, root_gen);
            }
            proc->stack[base + 3U] = new_acc;
        } else if (ret_val == beam_make_atom(vm->a_false)) {
            beam_term_t result = BEAM_TERM_NIL;
            int rc = lists_reverse_private_spine(proc->heap, proc->heap_top,
                                                 proc->stack[base + 3U], &result);
            if (rc != BEAM_OK) {
                return rc;
            }
            hof_pop_and_return(vm, proc, base, result, root_slot, root_gen);
            return BEAM_OK;
        } else {
            terminate_proc_crash_detail(vm, proc, vm->a_case_clause,
                                        1, ret_val, proc->heap, proc->heap_top,
                                        &top_mfa, root_slot, root_gen);
            return BEAM_OK;
        }
    } else if (hof_step == BEAM_HOF_DROPWHILE_STEP) {
        if (ret_val == beam_make_atom(vm->a_false)) {
            hof_pop_and_return(vm, proc, base, proc->stack[base + 4U],
                               root_slot, root_gen);
            return BEAM_OK;
        } else if (ret_val != beam_make_atom(vm->a_true)) {
            terminate_proc_crash_detail(vm, proc, vm->a_case_clause,
                                        1, ret_val, proc->heap, proc->heap_top,
                                        &top_mfa, root_slot, root_gen);
            return BEAM_OK;
        }
    } else if (hof_step == BEAM_HOF_ANY_STEP) {
        if (ret_val == beam_make_atom(vm->a_true)) {
            hof_pop_and_return(vm, proc, base, beam_make_atom(vm->a_true),
                               root_slot, root_gen);
            return BEAM_OK;
        } else if (ret_val != beam_make_atom(vm->a_false)) {
            terminate_proc_crash_detail(vm, proc, vm->a_case_clause,
                                        1, ret_val, proc->heap, proc->heap_top,
                                        &top_mfa, root_slot, root_gen);
            return BEAM_OK;
        }
    } else if (hof_step == BEAM_HOF_ALL_STEP) {
        if (ret_val == beam_make_atom(vm->a_false)) {
            hof_pop_and_return(vm, proc, base, beam_make_atom(vm->a_false),
                               root_slot, root_gen);
            return BEAM_OK;
        } else if (ret_val != beam_make_atom(vm->a_true)) {
            terminate_proc_crash_detail(vm, proc, vm->a_case_clause,
                                        1, ret_val, proc->heap, proc->heap_top,
                                        &top_mfa, root_slot, root_gen);
            return BEAM_OK;
        }
    } else if (hof_step == BEAM_HOF_FOREACH_STEP || hof_step == BEAM_HOF_MAPS_FOREACH_STEP) {
        /* Discard closure return value; side effects already ran in order. */
    } else if (hof_step == BEAM_HOF_FLATMAP_STEP) {
        uint32_t sub_len = 0U;
        if (lists_validate_proper(proc->heap, proc->heap_top, ret_val, &sub_len) != BEAM_OK) {
            terminate_proc_crash(vm, proc, vm->a_badarg, &top_mfa, root_slot, root_gen);
            return BEAM_OK;
        }
        if (sub_len == 0U) {
            new_acc = proc->stack[base + 3U];
        } else {
            if (sub_len > UINT32_MAX / 2U) {
                return handle_heap_full(vm, proc, root_slot, root_gen);
            }
            uint32_t need = 2U * sub_len;
            int rc = ensure_heap_space(vm, proc_io, need, 1U);
            proc = *proc_io;
            if (rc == BEAM_ERR_HEAP_FULL) {
                return handle_heap_full(vm, proc, root_slot, root_gen);
            }
            if (rc != BEAM_OK) {
                return rc;
            }
            ret_val = proc->x[0];
            new_acc = proc->stack[base + 3U];
            beam_term_t cur = ret_val;
            for (uint32_t i = 0U; i < sub_len; i++) {
                beam_term_t c_hd = BEAM_TERM_NIL;
                beam_term_t c_tl = BEAM_TERM_NIL;
                if (beam_buf_list_hd(proc->heap, proc->heap_top, cur, &c_hd) != BEAM_OK ||
                    beam_buf_list_tl(proc->heap, proc->heap_top, cur, &c_tl) != BEAM_OK) {
                    return BEAM_ERR_CORRUPT;
                }
                beam_term_t next_acc = BEAM_TERM_NIL;
                rc = buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                                    c_hd, new_acc, &next_acc);
                if (rc != BEAM_OK) {
                    return handle_heap_full(vm, proc, root_slot, root_gen);
                }
                new_acc = next_acc;
                cur = c_tl;
            }
            proc->stack[base + 3U] = new_acc;
        }
    } else if (hof_step == BEAM_HOF_PARTITION_STEP) {
        int keep = -1;
        if (ret_val == beam_make_atom(vm->a_true)) {
            keep = 1;
        } else if (ret_val == beam_make_atom(vm->a_false)) {
            keep = 0;
        } else {
            terminate_proc_crash_detail(vm, proc, vm->a_case_clause,
                                        1, ret_val, proc->heap, proc->heap_top,
                                        &top_mfa, root_slot, root_gen);
            return BEAM_OK;
        }
        /* 2 words for cons cell + 3 words for {SatRev, NonSatRev} tuple = 5 words. */
        int rc = ensure_heap_space(vm, proc_io, 5U, 1U);
        proc = *proc_io;
        if (rc == BEAM_ERR_HEAP_FULL) {
            return handle_heap_full(vm, proc, root_slot, root_gen);
        }
        if (rc != BEAM_OK) {
            return rc;
        }
        beam_term_t cur_hd = proc->stack[base + 4U];
        beam_term_t old_acc = proc->stack[base + 3U];
        beam_term_t sat_rev = BEAM_TERM_NIL;
        beam_term_t nonsat_rev = BEAM_TERM_NIL;
        if (old_acc != BEAM_TERM_NIL) {
            if (hof_pair_unpack(proc->heap, proc->heap_top, old_acc,
                                &sat_rev, &nonsat_rev) != BEAM_OK) {
                return BEAM_ERR_CORRUPT;
            }
        }
        beam_term_t next_cons = BEAM_TERM_NIL;
        if (keep) {
            rc = buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                                cur_hd, sat_rev, &next_cons);
            sat_rev = next_cons;
        } else {
            rc = buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                                cur_hd, nonsat_rev, &next_cons);
            nonsat_rev = next_cons;
        }
        if (rc == BEAM_OK) {
            beam_term_t pair[2] = { sat_rev, nonsat_rev };
            rc = buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                                 2U, pair, &new_acc);
        }
        if (rc != BEAM_OK) {
            return handle_heap_full(vm, proc, root_slot, root_gen);
        }
        proc->stack[base + 3U] = new_acc;
    } else if (hof_step == BEAM_HOF_MAPS_MAP_STEP) {
        /* 3 words for {K, NewV} tuple + 2 words for cons cell = 5 words. */
        int rc = ensure_heap_space(vm, proc_io, 5U, 1U);
        proc = *proc_io;
        if (rc == BEAM_ERR_HEAP_FULL) {
            return handle_heap_full(vm, proc, root_slot, root_gen);
        }
        if (rc != BEAM_OK) {
            return rc;
        }
        ret_val = proc->x[0];
        beam_term_t cur_pair = proc->stack[base + 4U];
        beam_term_t cur_k = BEAM_TERM_NIL, cur_v = BEAM_TERM_NIL;
        if (hof_pair_unpack(proc->heap, proc->heap_top, cur_pair, &cur_k, &cur_v) != BEAM_OK) {
            return BEAM_ERR_CORRUPT;
        }
        beam_term_t kv[2] = { cur_k, ret_val };
        beam_term_t new_pair = BEAM_TERM_NIL;
        beam_term_t old_acc = proc->stack[base + 3U];
        rc = buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                             2U, kv, &new_pair);
        if (rc == BEAM_OK) {
            rc = buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                                new_pair, old_acc, &new_acc);
        }
        if (rc != BEAM_OK) {
            return handle_heap_full(vm, proc, root_slot, root_gen);
        }
        proc->stack[base + 3U] = new_acc;
    } else if (is_maps_combine) {
        /* 3 words for {K, CombinedV} tuple + 2 words for cons cell = 5 words. */
        int rc = ensure_heap_space(vm, proc_io, 5U, 1U);
        proc = *proc_io;
        if (rc == BEAM_ERR_HEAP_FULL) {
            return handle_heap_full(vm, proc, root_slot, root_gen);
        }
        if (rc != BEAM_OK) {
            return rc;
        }
        ret_val = proc->x[0];
        beam_term_t cur_k = proc->stack[base + 4U];
        beam_term_t kv[2] = { cur_k, ret_val };
        beam_term_t new_pair = BEAM_TERM_NIL;
        beam_term_t old_acc = proc->stack[base + 3U];
        rc = buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                             2U, kv, &new_pair);
        if (rc == BEAM_OK) {
            rc = buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                                new_pair, old_acc, &new_acc);
        }
        if (rc != BEAM_OK) {
            return handle_heap_full(vm, proc, root_slot, root_gen);
        }
        proc->stack[base + 3U] = new_acc;
    } else if (hof_step == BEAM_HOF_MAPS_FILTER_STEP) {
        if (ret_val == beam_make_atom(vm->a_true)) {
            int rc = ensure_heap_space(vm, proc_io, 2U, 1U);
            proc = *proc_io;
            if (rc == BEAM_ERR_HEAP_FULL) {
                return handle_heap_full(vm, proc, root_slot, root_gen);
            }
            if (rc != BEAM_OK) {
                return rc;
            }
            beam_term_t cur_pair = proc->stack[base + 4U];
            beam_term_t old_acc = proc->stack[base + 3U];
            rc = buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                                cur_pair, old_acc, &new_acc);
            if (rc != BEAM_OK) {
                return handle_heap_full(vm, proc, root_slot, root_gen);
            }
            proc->stack[base + 3U] = new_acc;
        } else if (ret_val == beam_make_atom(vm->a_false)) {
            new_acc = proc->stack[base + 3U];
        } else {
            terminate_proc_crash_detail(vm, proc, vm->a_case_clause,
                                        1, ret_val, proc->heap, proc->heap_top,
                                        &top_mfa, root_slot, root_gen);
            return BEAM_OK;
        }
    } else if (hof_step == BEAM_HOF_MAPS_FILTERMAP_STEP) {
        beam_term_t tag_term = BEAM_TERM_NIL;
        beam_term_t mapped_val = BEAM_TERM_NIL;
        if (ret_val == beam_make_atom(vm->a_true)) {
            int rc = ensure_heap_space(vm, proc_io, 2U, 1U);
            proc = *proc_io;
            if (rc == BEAM_ERR_HEAP_FULL) {
                return handle_heap_full(vm, proc, root_slot, root_gen);
            }
            if (rc != BEAM_OK) {
                return rc;
            }
            beam_term_t cur_pair = proc->stack[base + 4U];
            beam_term_t old_acc = proc->stack[base + 3U];
            rc = buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                                cur_pair, old_acc, &new_acc);
            if (rc != BEAM_OK) {
                return handle_heap_full(vm, proc, root_slot, root_gen);
            }
            proc->stack[base + 3U] = new_acc;
        } else if (ret_val == beam_make_atom(vm->a_false)) {
            new_acc = proc->stack[base + 3U];
        } else if (hof_pair_unpack(proc->heap, proc->heap_top, ret_val,
                                   &tag_term, &mapped_val) == BEAM_OK &&
                   tag_term == beam_make_atom(vm->a_true)) {
            /* 3 words for {K, NewV} tuple + 2 words for cons cell = 5 words. */
            int rc = ensure_heap_space(vm, proc_io, 5U, 1U);
            proc = *proc_io;
            if (rc == BEAM_ERR_HEAP_FULL) {
                return handle_heap_full(vm, proc, root_slot, root_gen);
            }
            if (rc != BEAM_OK) {
                return rc;
            }
            ret_val = proc->x[0];
            if (hof_pair_unpack(proc->heap, proc->heap_top, ret_val,
                                &tag_term, &mapped_val) != BEAM_OK) {
                return BEAM_ERR_CORRUPT;
            }
            beam_term_t cur_pair = proc->stack[base + 4U];
            beam_term_t cur_k = BEAM_TERM_NIL, cur_v = BEAM_TERM_NIL;
            if (hof_pair_unpack(proc->heap, proc->heap_top, cur_pair,
                                &cur_k, &cur_v) != BEAM_OK) {
                return BEAM_ERR_CORRUPT;
            }
            beam_term_t kv[2] = { cur_k, mapped_val };
            beam_term_t new_pair = BEAM_TERM_NIL;
            beam_term_t old_acc = proc->stack[base + 3U];
            rc = buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                                 2U, kv, &new_pair);
            if (rc == BEAM_OK) {
                rc = buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top,
                                    new_pair, old_acc, &new_acc);
            }
            if (rc != BEAM_OK) {
                return handle_heap_full(vm, proc, root_slot, root_gen);
            }
            proc->stack[base + 3U] = new_acc;
        } else {
            terminate_proc_crash_detail(vm, proc, vm->a_case_clause,
                                        1, ret_val, proc->heap, proc->heap_top,
                                        &top_mfa, root_slot, root_gen);
            return BEAM_OK;
        }
    } else {
        /* BEAM_HOF_FOLDL_STEP / BEAM_HOF_FOLDR_STEP / BEAM_HOF_MAPS_FOLD_STEP */
        new_acc = ret_val;
    }

    beam_term_t fun_term = proc->stack[base + 1U];
    beam_term_t rem = proc->stack[base + 2U];

    if (rem == BEAM_TERM_NIL) {
        beam_term_t result = new_acc;
        if (hof_step == BEAM_HOF_MAP_STEP || hof_step == BEAM_HOF_FILTER_STEP ||
            hof_step == BEAM_HOF_FLATMAP_STEP || hof_step == BEAM_HOF_TAKEWHILE_STEP) {
            int rc = lists_reverse_private_spine(proc->heap, proc->heap_top,
                                                 new_acc, &result);
            if (rc != BEAM_OK) {
                return rc;
            }
        } else if (hof_step == BEAM_HOF_PARTITION_STEP) {
            int rc = ensure_heap_space(vm, proc_io, 3U, 0U);
            proc = *proc_io;
            if (rc == BEAM_ERR_HEAP_FULL) {
                return handle_heap_full(vm, proc, root_slot, root_gen);
            }
            if (rc != BEAM_OK) {
                return rc;
            }
            new_acc = proc->stack[base + 3U];
            beam_term_t sat_rev = BEAM_TERM_NIL;
            beam_term_t nonsat_rev = BEAM_TERM_NIL;
            if (new_acc != BEAM_TERM_NIL) {
                if (hof_pair_unpack(proc->heap, proc->heap_top, new_acc,
                                    &sat_rev, &nonsat_rev) != BEAM_OK) {
                    return BEAM_ERR_CORRUPT;
                }
            }
            beam_term_t sat = BEAM_TERM_NIL;
            beam_term_t nonsat = BEAM_TERM_NIL;
            rc = lists_reverse_private_spine(proc->heap, proc->heap_top, sat_rev, &sat);
            if (rc == BEAM_OK) {
                rc = lists_reverse_private_spine(proc->heap, proc->heap_top, nonsat_rev, &nonsat);
            }
            if (rc != BEAM_OK) {
                return rc;
            }
            beam_term_t pair[2] = { sat, nonsat };
            rc = buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                                 2U, pair, &result);
            if (rc != BEAM_OK) {
                return handle_heap_full(vm, proc, root_slot, root_gen);
            }
        } else if (hof_step == BEAM_HOF_MAPS_MAP_STEP ||
                   hof_step == BEAM_HOF_MAPS_FILTER_STEP ||
                   hof_step == BEAM_HOF_MAPS_FILTERMAP_STEP ||
                   is_maps_combine) {
            uint32_t out_cnt = 0U;
            beam_term_t cur = new_acc;
            while (cur != BEAM_TERM_NIL) {
                if (out_cnt >= BEAM_MAP_MAX_PAIRS) {
                    return BEAM_ERR_CORRUPT;
                }
                beam_term_t tl = BEAM_TERM_NIL;
                if (beam_buf_list_tl(proc->heap, proc->heap_top, cur, &tl) != BEAM_OK) {
                    return BEAM_ERR_CORRUPT;
                }
                cur = tl;
                out_cnt++;
            }
            uint32_t map_need = 1U + 2U * out_cnt;
            int rc = ensure_heap_space(vm, proc_io, map_need, 0U);
            proc = *proc_io;
            if (rc == BEAM_ERR_HEAP_FULL) {
                return handle_heap_full(vm, proc, root_slot, root_gen);
            }
            if (rc != BEAM_OK) {
                return rc;
            }
            new_acc = proc->stack[base + 3U];
            beam_term_t out_k[BEAM_MAP_MAX_PAIRS];
            beam_term_t out_v[BEAM_MAP_MAX_PAIRS];
            cur = new_acc;
            for (uint32_t i = 0U; i < out_cnt; i++) {
                beam_term_t pair = BEAM_TERM_NIL;
                beam_term_t tl = BEAM_TERM_NIL;
                if (beam_buf_list_hd(proc->heap, proc->heap_top, cur, &pair) != BEAM_OK ||
                    beam_buf_list_tl(proc->heap, proc->heap_top, cur, &tl) != BEAM_OK ||
                    hof_pair_unpack(proc->heap, proc->heap_top, pair,
                                    &out_k[out_cnt - 1U - i],
                                    &out_v[out_cnt - 1U - i]) != BEAM_OK) {
                    return BEAM_ERR_CORRUPT;
                }
                cur = tl;
            }
            rc = buf_alloc_map(proc->heap, proc->heap_cap, &proc->heap_top,
                               out_cnt, out_k, out_v, &result);
            if (rc != BEAM_OK) {
                return handle_heap_full(vm, proc, root_slot, root_gen);
            }
        } else if (hof_step == BEAM_HOF_ANY_STEP || hof_step == BEAM_HOF_DROPWHILE_STEP) {
            result = (hof_step == BEAM_HOF_ANY_STEP)
                         ? beam_make_atom(vm->a_false)
                         : BEAM_TERM_NIL;
        } else if (hof_step == BEAM_HOF_ALL_STEP) {
            result = beam_make_atom(vm->a_true);
        } else if (hof_step == BEAM_HOF_FOREACH_STEP || hof_step == BEAM_HOF_MAPS_FOREACH_STEP) {
            result = beam_make_atom(vm->a_ok);
        }
        hof_pop_and_return(vm, proc, base, result, root_slot, root_gen);
        return BEAM_OK;
    }

    beam_term_t next_hd = BEAM_TERM_NIL;
    beam_term_t next_tl = BEAM_TERM_NIL;
    if (beam_buf_list_hd(proc->heap, proc->heap_top, rem, &next_hd) != BEAM_OK ||
        beam_buf_list_tl(proc->heap, proc->heap_top, rem, &next_tl) != BEAM_OK) {
        terminate_proc_crash(vm, proc, vm->a_badarg, &top_mfa, root_slot, root_gen);
        return BEAM_OK;
    }
    if (is_maps_combine) {
        beam_term_t next_k = BEAM_TERM_NIL;
        beam_term_t next_v1 = BEAM_TERM_NIL;
        beam_term_t next_v2 = BEAM_TERM_NIL;
        if (hof_triple_unpack(proc->heap, proc->heap_top, next_hd,
                              &next_k, &next_v1, &next_v2) != BEAM_OK) {
            terminate_proc_crash(vm, proc, vm->a_badarg, &top_mfa, root_slot, root_gen);
            return BEAM_OK;
        }
        proc->stack[base + 2U] = next_tl;
        proc->stack[base + 4U] = next_k;
        proc->cp_mod = BEAM_HOF_MOD_ID;
        proc->cp_pc = hof_step;
        beam_term_t call_args[3] = { next_k, next_v1, next_v2 };
        return hof_prepare_call_args(vm, proc, fun_term, 3U, call_args);
    }
    if (is_maps_hof) {
        beam_term_t next_k = BEAM_TERM_NIL;
        beam_term_t next_v = BEAM_TERM_NIL;
        if (hof_pair_unpack(proc->heap, proc->heap_top, next_hd, &next_k, &next_v) != BEAM_OK) {
            terminate_proc_crash(vm, proc, vm->a_badarg, &top_mfa, root_slot, root_gen);
            return BEAM_OK;
        }
        proc->stack[base + 2U] = next_tl;
        proc->stack[base + 4U] = (is_maps_fold || is_maps_foreach) ? BEAM_TERM_NIL : next_hd;
        proc->cp_mod = BEAM_HOF_MOD_ID;
        proc->cp_pc = hof_step;
        beam_term_t call_args[3] = { next_k, next_v, is_maps_fold ? new_acc : BEAM_TERM_NIL };
        return hof_prepare_call_args(vm, proc, fun_term, is_maps_fold ? 3U : 2U, call_args);
    }
    proc->stack[base + 2U] = next_tl;
    proc->stack[base + 4U] =
        (hof_step == BEAM_HOF_DROPWHILE_STEP)
            ? rem
            : ((hof_step == BEAM_HOF_FILTER_STEP ||
                hof_step == BEAM_HOF_PARTITION_STEP ||
                hof_step == BEAM_HOF_TAKEWHILE_STEP)
                   ? next_hd : BEAM_TERM_NIL);
    proc->cp_mod = BEAM_HOF_MOD_ID;
    proc->cp_pc = hof_step;
    uint32_t fun_arity = is_fold ? 2U : 1U;
    return hof_prepare_call(vm, proc, fun_term, fun_arity, next_hd,
                            is_fold, new_acc);
}

static int step_proc(beam_vm_t *vm, beam_proc_t **proc_io, uint32_t root_slot, uint32_t root_gen) {
    beam_proc_t *proc = *proc_io;
    if (proc->mod_idx == BEAM_HOF_MOD_ID) {
        vm->stats.steps++;
        proc->reductions--;
        return step_hof_trampoline(vm, proc_io, root_slot, root_gen);
    }
    if (proc->mod_idx >= vm->module_count) {
        terminate_proc(vm, proc, beam_make_atom(vm->a_undef), BEAM_TERM_NIL, 0, root_slot, root_gen);
        return BEAM_OK;
    }
    const beam_module_t *mod = &vm->modules[proc->mod_idx];
    if (proc->pc >= mod->code_len) {
        terminate_proc(vm, proc, beam_make_atom(vm->a_undef), BEAM_TERM_NIL, 0, root_slot, root_gen);
        return BEAM_OK;
    }

    size_t pos = proc->pc;
    uint8_t op = mod->code[pos++];
    vm->stats.steps++;
    proc->reductions--;

    switch (op) {
    case BEAM_OP_LABEL: {
        beam_operand_t lbl;
        int rc = fetch_op(mod, &pos, &lbl);
        if (rc != BEAM_OK) {
            return rc;
        }
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_FUNC_INFO: {
        /* Entering func_info at runtime signals function_clause with exact MFA trace. */
        beam_operand_t m_op, f_op, a_op;
        trace_mfa_t top_mfa;
        const trace_mfa_t *override = NULL;
        if (fetch_op(mod, &pos, &m_op) == BEAM_OK &&
            fetch_op(mod, &pos, &f_op) == BEAM_OK &&
            fetch_op(mod, &pos, &a_op) == BEAM_OK &&
            m_op.tag == BEAM_TAG_A && m_op.val >= 1 && (uint32_t)m_op.val <= mod->atom_count &&
            f_op.tag == BEAM_TAG_A && f_op.val >= 1 && (uint32_t)f_op.val <= mod->atom_count &&
            a_op.tag == BEAM_TAG_U && a_op.val >= 0) {
            top_mfa.mod_atom = mod->global_atoms[(uint32_t)m_op.val];
            top_mfa.fun_atom = mod->global_atoms[(uint32_t)f_op.val];
            top_mfa.arity = (uint32_t)a_op.val;
            override = &top_mfa;
        }
        terminate_proc_crash(vm, proc, vm->a_function_clause, override, root_slot, root_gen);
        return BEAM_OK;
    }

    case BEAM_OP_INT_CODE_END: {
        terminate_proc(vm, proc, beam_make_atom(vm->a_normal),
                       proc->x[0], 1, root_slot, root_gen);
        return BEAM_OK;
    }

    case BEAM_OP_CALL: {
        beam_operand_t ar, lbl;
        int rc = fetch_op(mod, &pos, &ar);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &lbl);
        if (rc != BEAM_OK) return rc;
        proc->cp_mod = proc->mod_idx;
        proc->cp_pc = (uint32_t)pos;
        return jump_label(mod, proc, lbl.val);
    }

    case BEAM_OP_CALL_ONLY: {
        beam_operand_t ar, lbl;
        int rc = fetch_op(mod, &pos, &ar);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &lbl);
        if (rc != BEAM_OK) return rc;
        return jump_label(mod, proc, lbl.val);
    }

    case BEAM_OP_CALL_LAST: {
        beam_operand_t ar, lbl, dealloc;
        int rc = fetch_op(mod, &pos, &ar);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &lbl);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dealloc);
        if (rc != BEAM_OK) return rc;
        if (dealloc.val < 0 || proc->stack_top < (uint32_t)dealloc.val + 1U) {
            return BEAM_ERR_STACK_FULL;
        }
        uint32_t new_top = proc->stack_top - (uint32_t)dealloc.val - 1U;
        uint64_t saved = proc->stack[new_top];
        for (uint32_t i = new_top; i < proc->stack_top; i++) {
            proc->stack[i] = BEAM_TERM_NIL;
            stack_cp_clear(proc, i);
        }
        proc->stack_top = new_top;
        proc->cp_mod = (uint32_t)(saved >> 32);
        proc->cp_pc = (uint32_t)(saved & 0xFFFFFFFFULL);
        return jump_label(mod, proc, lbl.val);
    }

    case BEAM_OP_CALL_EXT:
    case BEAM_OP_CALL_EXT_ONLY:
    case BEAM_OP_CALL_EXT_LAST: {
        beam_operand_t ar, dest, dealloc;
        int rc = fetch_op(mod, &pos, &ar);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dest);
        if (rc != BEAM_OK) return rc;
        if (op == BEAM_OP_CALL_EXT_LAST) {
            rc = fetch_op(mod, &pos, &dealloc);
            if (rc != BEAM_OK) return rc;
            if (dealloc.val < 0 || proc->stack_top < (uint32_t)dealloc.val + 1U) {
                return BEAM_ERR_STACK_FULL;
            }
            uint32_t new_top = proc->stack_top - (uint32_t)dealloc.val - 1U;
            uint64_t saved = proc->stack[new_top];
            for (uint32_t i = new_top; i < proc->stack_top; i++) {
                proc->stack[i] = BEAM_TERM_NIL;
                stack_cp_clear(proc, i);
            }
            proc->stack_top = new_top;
            proc->cp_mod = (uint32_t)(saved >> 32);
            proc->cp_pc = (uint32_t)(saved & 0xFFFFFFFFULL);
        }
        if (dest.val < 0 || (uint32_t)dest.val >= mod->import_count) {
            return BEAM_ERR_BAD_OPERAND;
        }
        const beam_import_t *imp = &mod->imports[(uint32_t)dest.val];
        uint32_t m_atom = mod->global_atoms[imp->mod_atom];
        uint32_t f_atom = mod->global_atoms[imp->fun_atom];

        if (op == BEAM_OP_CALL_EXT) {
            proc->cp_mod = proc->mod_idx;
            proc->cp_pc = (uint32_t)pos;
        }

        uint32_t self_slot = proc->slot;
        beam_term_t res = BEAM_TERM_NIL;
        beam_term_t reason = BEAM_TERM_NIL;
        int is_crash = 0, has_detail = 0;
        beam_term_t detail = BEAM_TERM_NIL;
        bif_status_t st = dispatch_bif(vm, proc_io, m_atom, f_atom, imp->arity,
                                       proc->x, &res, &reason, &is_crash,
                                       &has_detail, &detail,
                                       BEAM_NUM_X_REGS, 1, root_slot, root_gen);
        proc = *proc_io;
        if (vm->procs[self_slot] != proc || proc->state != BEAM_PROC_RUNNABLE) {
            return BEAM_OK;
        }
        if (st == BIF_FAIL_EXIT) {
            finish_bif_exit(vm, proc, reason, is_crash, has_detail, detail,
                            root_slot, root_gen);
            return BEAM_OK;
        }
        if (st == BIF_TAIL_JUMP) {
            return BEAM_OK;
        }
        proc->x[0] = res;
        if (op == BEAM_OP_CALL_EXT) {
            proc->pc = (uint32_t)pos;
        } else {
            if (proc->cp_pc == BEAM_CP_SENTINEL) {
                terminate_proc(vm, proc, beam_make_atom(vm->a_normal),
                               proc->x[0], 1, root_slot, root_gen);
            } else {
                proc->mod_idx = proc->cp_mod;
                proc->pc = proc->cp_pc;
            }
        }
        return BEAM_OK;
    }

    case BEAM_OP_BIF0: {
        beam_operand_t bif, dst;
        int rc = fetch_op(mod, &pos, &bif);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst);
        if (rc != BEAM_OK) return rc;
        if (bif.val < 0 || (uint32_t)bif.val >= mod->import_count) {
            return BEAM_ERR_BAD_OPERAND;
        }
        const beam_import_t *imp = &mod->imports[(uint32_t)bif.val];
        beam_term_t res = BEAM_TERM_NIL, reason = BEAM_TERM_NIL;
        int is_crash = 0, has_detail = 0;
        beam_term_t detail = BEAM_TERM_NIL;
        bif_status_t st = dispatch_bif(vm, proc_io, mod->global_atoms[imp->mod_atom],
                                       mod->global_atoms[imp->fun_atom], 0U,
                                       NULL, &res, &reason, &is_crash,
                                       &has_detail, &detail,
                                       BEAM_NUM_X_REGS, 0, root_slot, root_gen);
        proc = *proc_io;
        if (st != BIF_DONE) {
            finish_bif_exit(vm, proc, reason, is_crash, has_detail, detail,
                            root_slot, root_gen);
            return BEAM_OK;
        }
        rc = write_op_reg(proc, &dst, res);
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_BIF1:
    case BEAM_OP_GC_BIF1: {
        beam_operand_t fail, live, bif, a1, dst;
        int rc = fetch_op(mod, &pos, &fail);
        if (rc != BEAM_OK) return rc;
        if (op == BEAM_OP_GC_BIF1) {
            rc = fetch_op(mod, &pos, &live);
            if (rc != BEAM_OK) return rc;
        }
        rc = fetch_op(mod, &pos, &bif);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &a1);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst);
        if (rc != BEAM_OK) return rc;
        if (bif.val < 0 || (uint32_t)bif.val >= mod->import_count) {
            return BEAM_ERR_BAD_OPERAND;
        }
        uint32_t live_x = (op == BEAM_OP_GC_BIF1 && live.val >= 0)
                          ? (uint32_t)live.val : BEAM_NUM_X_REGS;
        uint32_t lit_need = lit_op_words(mod, &a1);
        if (lit_need > 0U) {
            rc = ensure_heap_space(vm, proc_io, lit_need, live_x);
            proc = *proc_io;
            if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
            if (rc != BEAM_OK) return rc;
        }
        beam_term_t args[1];
        rc = read_op_val(vm, mod, proc, &a1, &args[0]);
        if (rc != BEAM_OK) return rc;
        const beam_import_t *imp = &mod->imports[(uint32_t)bif.val];
        beam_term_t res = BEAM_TERM_NIL, reason = BEAM_TERM_NIL;
        int is_crash = 0, has_detail = 0;
        beam_term_t detail = BEAM_TERM_NIL;
        bif_status_t st = dispatch_bif(vm, proc_io, mod->global_atoms[imp->mod_atom],
                                       mod->global_atoms[imp->fun_atom], 1U,
                                       args, &res, &reason, &is_crash,
                                       &has_detail, &detail,
                                       live_x, 0, root_slot, root_gen);
        proc = *proc_io;
        if (st != BIF_DONE) {
            if (fail.val != 0 && reason != beam_make_atom(vm->a_cap_denied)) {
                return jump_label(mod, proc, fail.val);
            }
            finish_bif_exit(vm, proc, reason, is_crash, has_detail, detail,
                            root_slot, root_gen);
            return BEAM_OK;
        }
        rc = write_op_reg(proc, &dst, res);
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_BIF2:
    case BEAM_OP_GC_BIF2: {
        beam_operand_t fail, live, bif, a1, a2, dst;
        int rc = fetch_op(mod, &pos, &fail);
        if (rc != BEAM_OK) return rc;
        if (op == BEAM_OP_GC_BIF2) {
            rc = fetch_op(mod, &pos, &live);
            if (rc != BEAM_OK) return rc;
        }
        rc = fetch_op(mod, &pos, &bif);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &a1);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &a2);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst);
        if (rc != BEAM_OK) return rc;
        if (bif.val < 0 || (uint32_t)bif.val >= mod->import_count) {
            return BEAM_ERR_BAD_OPERAND;
        }
        uint32_t live_x = (op == BEAM_OP_GC_BIF2 && live.val >= 0)
                          ? (uint32_t)live.val : BEAM_NUM_X_REGS;
        uint32_t lit_need = lit_op_words(mod, &a1) + lit_op_words(mod, &a2);
        if (lit_need > 0U) {
            rc = ensure_heap_space(vm, proc_io, lit_need, live_x);
            proc = *proc_io;
            if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
            if (rc != BEAM_OK) return rc;
        }
        beam_term_t args[2];
        rc = read_op_val(vm, mod, proc, &a1, &args[0]);
        if (rc != BEAM_OK) return rc;
        rc = read_op_val(vm, mod, proc, &a2, &args[1]);
        if (rc != BEAM_OK) return rc;
        uint32_t self_slot = proc->slot;
        const beam_import_t *imp = &mod->imports[(uint32_t)bif.val];
        beam_term_t res = BEAM_TERM_NIL, reason = BEAM_TERM_NIL;
        int is_crash = 0, has_detail = 0;
        beam_term_t detail = BEAM_TERM_NIL;
        bif_status_t st = dispatch_bif(vm, proc_io, mod->global_atoms[imp->mod_atom],
                                       mod->global_atoms[imp->fun_atom], 2U,
                                       args, &res, &reason, &is_crash,
                                       &has_detail, &detail,
                                       live_x, 0, root_slot, root_gen);
        proc = *proc_io;
        if (vm->procs[self_slot] != proc || proc->state != BEAM_PROC_RUNNABLE) {
            return BEAM_OK;
        }
        if (st != BIF_DONE) {
            if (fail.val != 0 && reason != beam_make_atom(vm->a_cap_denied)) {
                return jump_label(mod, proc, fail.val);
            }
            finish_bif_exit(vm, proc, reason, is_crash, has_detail, detail,
                            root_slot, root_gen);
            return BEAM_OK;
        }
        rc = write_op_reg(proc, &dst, res);
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_GC_BIF3: {
        beam_operand_t fail, live, bif, a1, a2, a3, dst;
        int rc = fetch_op(mod, &pos, &fail);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &live);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &bif);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &a1);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &a2);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &a3);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst);
        if (rc != BEAM_OK) return rc;
        if (bif.val < 0 || (uint32_t)bif.val >= mod->import_count) {
            return BEAM_ERR_BAD_OPERAND;
        }
        uint32_t live_x = (live.val >= 0) ? (uint32_t)live.val : BEAM_NUM_X_REGS;
        uint32_t lit_need = lit_op_words(mod, &a1) + lit_op_words(mod, &a2) + lit_op_words(mod, &a3);
        if (lit_need > 0U) {
            rc = ensure_heap_space(vm, proc_io, lit_need, live_x);
            proc = *proc_io;
            if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
            if (rc != BEAM_OK) return rc;
        }
        beam_term_t args[3];
        rc = read_op_val(vm, mod, proc, &a1, &args[0]);
        if (rc != BEAM_OK) return rc;
        rc = read_op_val(vm, mod, proc, &a2, &args[1]);
        if (rc != BEAM_OK) return rc;
        rc = read_op_val(vm, mod, proc, &a3, &args[2]);
        if (rc != BEAM_OK) return rc;
        const beam_import_t *imp = &mod->imports[(uint32_t)bif.val];
        beam_term_t res = BEAM_TERM_NIL, reason = BEAM_TERM_NIL;
        int is_crash = 0, has_detail = 0;
        beam_term_t detail = BEAM_TERM_NIL;
        bif_status_t st = dispatch_bif(vm, proc_io, mod->global_atoms[imp->mod_atom],
                                       mod->global_atoms[imp->fun_atom], 3U,
                                       args, &res, &reason, &is_crash,
                                       &has_detail, &detail,
                                       live_x, 0, root_slot, root_gen);
        proc = *proc_io;
        if (st != BIF_DONE) {
            if (fail.val != 0 && reason != beam_make_atom(vm->a_cap_denied)) {
                return jump_label(mod, proc, fail.val);
            }
            finish_bif_exit(vm, proc, reason, is_crash, has_detail, detail,
                            root_slot, root_gen);
            return BEAM_OK;
        }
        rc = write_op_reg(proc, &dst, res);
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_ALLOCATE:
    case BEAM_OP_ALLOCATE_HEAP: {
        beam_operand_t need, heap_need, live;
        int rc = fetch_op(mod, &pos, &need);
        if (rc != BEAM_OK) return rc;
        if (op == BEAM_OP_ALLOCATE_HEAP) {
            rc = fetch_op(mod, &pos, &heap_need);
            if (rc != BEAM_OK) return rc;
        }
        rc = fetch_op(mod, &pos, &live);
        if (rc != BEAM_OK) return rc;
        if (need.val < 0 || (uint32_t)need.val + 1U > BEAM_PROC_STACK_WORDS - proc->stack_top) {
            return BEAM_ERR_STACK_FULL;
        }
        if (op == BEAM_OP_ALLOCATE_HEAP) {
            if (heap_need.val < 0) {
                return BEAM_ERR_BAD_OPERAND;
            }
            uint32_t live_x = (live.val >= 0) ? (uint32_t)live.val : BEAM_NUM_X_REGS;
            rc = ensure_heap_space(vm, proc_io, (uint32_t)heap_need.val, live_x);
            proc = *proc_io;
            if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
            if (rc != BEAM_OK) return rc;
        }
        proc->stack[proc->stack_top] = ((uint64_t)proc->cp_mod << 32) | (uint64_t)proc->cp_pc;
        stack_cp_set(proc, proc->stack_top);
        for (int64_t i = 0; i < need.val; i++) {
            uint32_t idx = proc->stack_top + 1U + (uint32_t)i;
            proc->stack[idx] = BEAM_TERM_NIL;
            stack_cp_clear(proc, idx);
        }
        proc->stack_top += (uint32_t)need.val + 1U;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_TEST_HEAP: {
        beam_operand_t need, live;
        int rc = fetch_op(mod, &pos, &need);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &live);
        if (rc != BEAM_OK) return rc;
        if (need.val < 0) {
            return BEAM_ERR_BAD_OPERAND;
        }
        uint32_t live_x = (live.val >= 0) ? (uint32_t)live.val : BEAM_NUM_X_REGS;
        rc = ensure_heap_space(vm, proc_io, (uint32_t)need.val, live_x);
        proc = *proc_io;
        if (rc == BEAM_ERR_HEAP_FULL) {
            return handle_heap_full(vm, proc, root_slot, root_gen);
        }
        if (rc != BEAM_OK) {
            return rc;
        }
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_DEALLOCATE: {
        beam_operand_t n;
        int rc = fetch_op(mod, &pos, &n);
        if (rc != BEAM_OK) return rc;
        if (n.val < 0 || proc->stack_top < (uint32_t)n.val + 1U) {
            return BEAM_ERR_STACK_FULL;
        }
        uint32_t new_top = proc->stack_top - (uint32_t)n.val - 1U;
        uint64_t saved = proc->stack[new_top];
        for (uint32_t i = new_top; i < proc->stack_top; i++) {
            proc->stack[i] = BEAM_TERM_NIL;
            stack_cp_clear(proc, i);
        }
        proc->stack_top = new_top;
        proc->cp_mod = (uint32_t)(saved >> 32);
        proc->cp_pc = (uint32_t)(saved & 0xFFFFFFFFULL);
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_TRIM: {
        beam_operand_t n_op, rem_op;
        int rc = fetch_op(mod, &pos, &n_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &rem_op);
        if (rc != BEAM_OK) return rc;
        if (n_op.tag != BEAM_TAG_U || rem_op.tag != BEAM_TAG_U ||
            n_op.val < 0 || rem_op.val < 0) {
            return BEAM_ERR_BAD_OPERAND;
        }
        uint64_t n = (uint64_t)n_op.val;
        uint64_t rem = (uint64_t)rem_op.val;
        if (n >= (uint64_t)proc->stack_top ||
            rem > (uint64_t)proc->stack_top - 1ULL - n) {
            return BEAM_ERR_STACK_FULL;
        }
        uint32_t n32 = (uint32_t)n;
        uint32_t new_top = proc->stack_top - n32;
        for (uint32_t i = new_top; i < proc->stack_top; i++) {
            if (stack_cp_get(proc, i)) {
                return BEAM_ERR_STACK_FULL;
            }
        }
        for (uint32_t i = new_top; i < proc->stack_top; i++) {
            proc->stack[i] = BEAM_TERM_NIL;
            stack_cp_clear(proc, i);
        }
        proc->stack_top = new_top;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_INIT_YREGS: {
        beam_operand_t list_hdr;
        int rc = fetch_op(mod, &pos, &list_hdr);
        if (rc != BEAM_OK) return rc;
        if (list_hdr.tag != BEAM_TAG_Z || list_hdr.z_subtag != BEAM_Z_LIST ||
            list_hdr.val < 0 || (uint64_t)list_hdr.val > BEAM_PROC_STACK_WORDS) {
            return BEAM_ERR_BAD_OPERAND;
        }
        for (int64_t i = 0; i < list_hdr.val; i++) {
            beam_operand_t y_op;
            rc = fetch_op(mod, &pos, &y_op);
            if (rc != BEAM_OK) return rc;
            if (y_op.tag != BEAM_TAG_Y || y_op.val < 0 ||
                (uint32_t)y_op.val >= proc->stack_top) {
                return BEAM_ERR_BAD_OPERAND;
            }
            uint32_t slot = proc->stack_top - 1U - (uint32_t)y_op.val;
            if (stack_cp_get(proc, slot)) {
                return BEAM_ERR_STACK_FULL;
            }
            proc->stack[slot] = BEAM_TERM_NIL;
        }
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_RETURN: {
        if (proc->cp_pc == BEAM_CP_SENTINEL) {
            terminate_proc(vm, proc, beam_make_atom(vm->a_normal),
                           proc->x[0], 1, root_slot, root_gen);
            return BEAM_OK;
        }
        proc->mod_idx = proc->cp_mod;
        proc->pc = proc->cp_pc;
        return BEAM_OK;
    }

    case BEAM_OP_SEND: {
        beam_term_t dst_pid = proc->x[0];
        beam_term_t msg = proc->x[1];
        beam_proc_t *dst = lookup_live_pid(vm, dst_pid);
        if (dst != NULL) {
            int rc = enqueue_msg(vm, dst, msg, proc->heap, proc->heap_top);
            if (rc != BEAM_OK) {
                return rc;
            }
        }
        proc->x[0] = msg;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_LOOP_REC: {
        beam_operand_t fail, dst;
        int rc = fetch_op(mod, &pos, &fail);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst);
        if (rc != BEAM_OK) return rc;
        if (proc->mb_save < 0) {
            return jump_label(mod, proc, fail.val);
        }
        const beam_mb_slot_t *s = &proc->mb_slots[proc->mb_save];
        if (s->words_used > 0U) {
            rc = ensure_heap_space(vm, proc_io, s->words_used, BEAM_NUM_X_REGS);
            proc = *proc_io;
            if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
            if (rc != BEAM_OK) return rc;
            /* Re-resolve mailbox slot after potential arena growth. */
            s = &proc->mb_slots[proc->mb_save];
        }
        beam_term_t copied = BEAM_TERM_NIL;
        rc = term_copy(s->data, s->words_used, s->root,
                       proc->heap, proc->heap_cap, &proc->heap_top, &copied, 0U);
        if (rc != BEAM_OK) {
            return rc;
        }
        rc = write_op_reg(proc, &dst, copied);
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_LOOP_REC_END: {
        beam_operand_t lbl;
        int rc = fetch_op(mod, &pos, &lbl);
        if (rc != BEAM_OK) return rc;
        if (proc->mb_save >= 0) {
            proc->mb_save = proc->mb_slots[proc->mb_save].next;
        }
        return jump_label(mod, proc, lbl.val);
    }

    case BEAM_OP_REMOVE_MESSAGE: {
        if (proc->mb_save >= 0) {
            int8_t idx = proc->mb_save;
            beam_mb_slot_t *s = &proc->mb_slots[idx];
            if (s->prev >= 0) {
                proc->mb_slots[s->prev].next = s->next;
            } else {
                proc->mb_head = s->next;
            }
            if (s->next >= 0) {
                proc->mb_slots[s->next].prev = s->prev;
            } else {
                proc->mb_tail = s->prev;
            }
            s->used = 0;
            s->prev = -1;
            s->next = -1;
            if (proc->mb_count > 0U) {
                proc->mb_count--;
            }
            vm->stats.messages_received++;
        }
        proc->mb_save = proc->mb_head;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_WAIT: {
        beam_operand_t lbl;
        int rc = fetch_op(mod, &pos, &lbl);
        if (rc != BEAM_OK) return rc;
        if (lbl.val < 1 || (uint32_t)lbl.val > mod->label_count) {
            return BEAM_ERR_BAD_LABEL;
        }
        proc->wait_label = (uint32_t)lbl.val;
        proc->state = BEAM_PROC_WAITING;
        proc->reductions = 0U;
        return BEAM_OK;
    }

    case BEAM_OP_WAIT_TIMEOUT: {
        beam_operand_t lbl, tmo;
        int rc = fetch_op(mod, &pos, &lbl);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &tmo);
        if (rc != BEAM_OK) return rc;
        beam_term_t tv = BEAM_TERM_NIL;
        rc = read_op_val(vm, mod, proc, &tmo, &tv);
        if (rc != BEAM_OK) return rc;
        if (beam_term_tag(tv) == BEAM_TT_INT && beam_get_int(tv) == 0) {
            proc->pc = (uint32_t)pos;
            return BEAM_OK;
        }
        if (lbl.val < 1 || (uint32_t)lbl.val > mod->label_count) {
            return BEAM_ERR_BAD_LABEL;
        }
        proc->wait_label = (uint32_t)lbl.val;
        proc->state = BEAM_PROC_WAITING;
        proc->reductions = 0U;
        return BEAM_OK;
    }

    case BEAM_OP_TIMEOUT: {
        proc->mb_save = proc->mb_head;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_JUMP: {
        beam_operand_t lbl;
        int rc = fetch_op(mod, &pos, &lbl);
        if (rc != BEAM_OK) return rc;
        return jump_label(mod, proc, lbl.val);
    }

    case BEAM_OP_MOVE: {
        beam_operand_t src, dst;
        int rc = fetch_op(mod, &pos, &src);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst);
        if (rc != BEAM_OK) return rc;
        uint32_t lit_need = lit_op_words(mod, &src);
        if (lit_need > 0U) {
            rc = ensure_heap_space(vm, proc_io, lit_need, BEAM_NUM_X_REGS);
            proc = *proc_io;
            if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
            if (rc != BEAM_OK) return rc;
        }
        beam_term_t v = BEAM_TERM_NIL;
        rc = read_op_val(vm, mod, proc, &src, &v);
        if (rc != BEAM_OK) return rc;
        rc = write_op_reg(proc, &dst, v);
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_IS_EQ_EXACT:
    case BEAM_OP_IS_EQ:
    case BEAM_OP_IS_NE_EXACT:
    case BEAM_OP_IS_NE: {
        beam_operand_t fail, a1, a2;
        int rc = fetch_op(mod, &pos, &fail);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &a1);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &a2);
        if (rc != BEAM_OK) return rc;
        beam_term_t v1 = BEAM_TERM_NIL, v2 = BEAM_TERM_NIL;
        const beam_term_t *h1 = NULL, *h2 = NULL;
        uint32_t l1 = 0U, l2 = 0U;
        rc = read_op_view(mod, proc, &a1, &v1, &h1, &l1);
        if (rc != BEAM_OK) return rc;
        rc = read_op_view(mod, proc, &a2, &v2, &h2, &l2);
        if (rc != BEAM_OK) return rc;
        int eq = term_eq(h1, l1, v1, h2, l2, v2, 0U);
        int ok = (op == BEAM_OP_IS_EQ_EXACT || op == BEAM_OP_IS_EQ) ? eq : !eq;
        if (!ok) {
            return jump_label(mod, proc, fail.val);
        }
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_IS_LT:
    case BEAM_OP_IS_GE: {
        beam_operand_t fail, a1, a2;
        int rc = fetch_op(mod, &pos, &fail);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &a1);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &a2);
        if (rc != BEAM_OK) return rc;
        beam_term_t v1 = BEAM_TERM_NIL, v2 = BEAM_TERM_NIL;
        const beam_term_t *h1 = NULL, *h2 = NULL;
        uint32_t l1 = 0U, l2 = 0U;
        rc = read_op_view(mod, proc, &a1, &v1, &h1, &l1);
        if (rc != BEAM_OK) return rc;
        rc = read_op_view(mod, proc, &a2, &v2, &h2, &l2);
        if (rc != BEAM_OK) return rc;
        int c = 0;
        if (beam_term_tag(v1) == BEAM_TT_INT && beam_term_tag(v2) == BEAM_TT_INT) {
            int64_t i1 = beam_get_int(v1), i2 = beam_get_int(v2);
            c = (i1 < i2) ? -1 : ((i1 > i2) ? 1 : 0);
        } else {
            int crc = beam_term_cmp(vm, h1, l1, v1, h2, l2, v2, &c);
            if (crc != BEAM_OK) {
                terminate_proc_crash(vm, proc, vm->a_badarg, NULL,
                                     root_slot, root_gen);
                return BEAM_OK;
            }
        }
        int ok = (op == BEAM_OP_IS_LT) ? (c < 0) : (c >= 0);
        if (!ok) {
            return jump_label(mod, proc, fail.val);
        }
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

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
    case BEAM_OP_IS_MAP: {
        beam_operand_t fail, arg;
        int rc = fetch_op(mod, &pos, &fail);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &arg);
        if (rc != BEAM_OK) return rc;
        beam_term_t v = BEAM_TERM_NIL;
        const beam_term_t *vh = NULL;
        uint32_t vlen = 0U;
        rc = read_op_view(mod, proc, &arg, &v, &vh, &vlen);
        if (rc != BEAM_OK) return rc;
        uint64_t t = beam_term_tag(v);
        int ok = 0;
        if (op == BEAM_OP_IS_INTEGER) ok = (t == BEAM_TT_INT);
        else if (op == BEAM_OP_IS_ATOM) ok = (t == BEAM_TT_ATOM);
        else if (op == BEAM_OP_IS_PID) ok = (t == BEAM_TT_PID);
        else if (op == BEAM_OP_IS_REFERENCE) ok = (t == BEAM_TT_REF);
        else if (op == BEAM_OP_IS_NIL) ok = (t == BEAM_TT_NIL);
        else if (op == BEAM_OP_IS_FUNCTION) ok = term_is_fun(vh, vlen, v, NULL, NULL);
        else if (op == BEAM_OP_IS_BINARY) ok = (t == BEAM_TT_BIN);
        else if (op == BEAM_OP_IS_LIST) ok = (t == BEAM_TT_NIL || t == BEAM_TT_LIST);
        else if (op == BEAM_OP_IS_NONEMPTY_LIST) ok = (t == BEAM_TT_LIST);
        else if (op == BEAM_OP_IS_TUPLE) {
            uint32_t dummy_ar = 0U;
            ok = (beam_buf_tuple_arity(vh, vlen, v, &dummy_ar) == BEAM_OK);
        }
        else if (op == BEAM_OP_IS_MAP) {
            ok = term_is_map(vh, vlen, v, NULL, NULL);
        }
        if (!ok) {
            return jump_label(mod, proc, fail.val);
        }
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_IS_FUNCTION2: {
        beam_operand_t fail, arg, ar_op;
        int rc = fetch_op(mod, &pos, &fail);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &arg);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &ar_op);
        if (rc != BEAM_OK) return rc;
        beam_term_t v = BEAM_TERM_NIL, ar_val = BEAM_TERM_NIL;
        const beam_term_t *vh = NULL, *ah = NULL;
        uint32_t vlen = 0U, alen = 0U;
        rc = read_op_view(mod, proc, &arg, &v, &vh, &vlen);
        if (rc != BEAM_OK) return rc;
        rc = read_op_view(mod, proc, &ar_op, &ar_val, &ah, &alen);
        if (rc != BEAM_OK) return rc;
        uint32_t off = 0U, nfree = 0U;
        int ok = 0;
        if (beam_term_tag(ar_val) == BEAM_TT_INT && beam_get_int(ar_val) >= 0 &&
            term_is_fun(vh, vlen, v, &off, &nfree)) {
            uint32_t f_arity = (uint32_t)(vh[off + 2U] >> 32);
            ok = ((int64_t)f_arity == beam_get_int(ar_val));
        }
        if (!ok) {
            return jump_label(mod, proc, fail.val);
        }
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_TEST_ARITY: {
        beam_operand_t fail, arg, arity;
        int rc = fetch_op(mod, &pos, &fail);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &arg);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &arity);
        if (rc != BEAM_OK) return rc;
        beam_term_t v = BEAM_TERM_NIL;
        rc = read_op_val(vm, mod, proc, &arg, &v);
        if (rc != BEAM_OK) return rc;
        uint32_t got = 0;
        if (beam_buf_tuple_arity(proc->heap, proc->heap_top, v, &got) != BEAM_OK ||
            (int64_t)got != arity.val) {
            return jump_label(mod, proc, fail.val);
        }
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_SELECT_VAL: {
        beam_operand_t src_op, fail_op, list_hdr;
        int rc = fetch_op(mod, &pos, &src_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &fail_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &list_hdr);
        if (rc != BEAM_OK) return rc;
        if (list_hdr.tag != BEAM_TAG_Z || list_hdr.z_subtag != BEAM_Z_LIST ||
            list_hdr.val < 0 || (list_hdr.val & 1) != 0 ||
            list_hdr.val > (int64_t)(BEAM_SELECT_MAX_PAIRS * 2U)) {
            return BEAM_ERR_BAD_OPERAND;
        }
        beam_term_t src_val = BEAM_TERM_NIL;
        const beam_term_t *src_h = NULL;
        uint32_t src_len = 0U;
        rc = read_op_view(mod, proc, &src_op, &src_val, &src_h, &src_len);
        if (rc != BEAM_OK) return rc;
        int64_t pairs = list_hdr.val / 2;
        for (int64_t i = 0; i < pairs; i++) {
            beam_operand_t key_op, lbl_op;
            rc = fetch_op(mod, &pos, &key_op);
            if (rc != BEAM_OK) return rc;
            rc = fetch_op(mod, &pos, &lbl_op);
            if (rc != BEAM_OK) return rc;
            beam_term_t key_val = BEAM_TERM_NIL;
            const beam_term_t *key_h = NULL;
            uint32_t key_len = 0U;
            rc = read_op_view(mod, proc, &key_op, &key_val, &key_h, &key_len);
            if (rc != BEAM_OK) return rc;
            if (term_eq(src_h, src_len, src_val, key_h, key_len, key_val, 0U)) {
                return jump_label(mod, proc, lbl_op.val);
            }
        }
        return jump_label(mod, proc, fail_op.val);
    }

    case BEAM_OP_SELECT_TUPLE_ARITY: {
        beam_operand_t src_op, fail_op, list_hdr;
        int rc = fetch_op(mod, &pos, &src_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &fail_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &list_hdr);
        if (rc != BEAM_OK) return rc;
        if (list_hdr.tag != BEAM_TAG_Z || list_hdr.z_subtag != BEAM_Z_LIST ||
            list_hdr.val < 0 || (list_hdr.val & 1) != 0 ||
            list_hdr.val > (int64_t)(BEAM_SELECT_MAX_PAIRS * 2U)) {
            return BEAM_ERR_BAD_OPERAND;
        }
        beam_term_t src_val = BEAM_TERM_NIL;
        const beam_term_t *src_h = NULL;
        uint32_t src_len = 0U;
        rc = read_op_view(mod, proc, &src_op, &src_val, &src_h, &src_len);
        if (rc != BEAM_OK) return rc;
        uint32_t got_arity = 0U;
        if (beam_buf_tuple_arity(src_h, src_len, src_val, &got_arity) != BEAM_OK) {
            return jump_label(mod, proc, fail_op.val);
        }
        int64_t pairs = list_hdr.val / 2;
        for (int64_t i = 0; i < pairs; i++) {
            beam_operand_t ar_op, lbl_op;
            rc = fetch_op(mod, &pos, &ar_op);
            if (rc != BEAM_OK) return rc;
            rc = fetch_op(mod, &pos, &lbl_op);
            if (rc != BEAM_OK) return rc;
            if (ar_op.tag == BEAM_TAG_U && (uint32_t)ar_op.val == got_arity) {
                return jump_label(mod, proc, lbl_op.val);
            }
        }
        return jump_label(mod, proc, fail_op.val);
    }

    case BEAM_OP_GET_TUPLE_ELEMENT: {
        beam_operand_t src, idx, dst;
        int rc = fetch_op(mod, &pos, &src);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &idx);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst);
        if (rc != BEAM_OK) return rc;
        beam_term_t tup = BEAM_TERM_NIL, elem = BEAM_TERM_NIL;
        rc = read_op_val(vm, mod, proc, &src, &tup);
        if (rc != BEAM_OK) return rc;
        if (idx.val < 0) return BEAM_ERR_BAD_OPERAND;
        rc = beam_buf_tuple_elem(proc->heap, proc->heap_top, tup, (uint32_t)idx.val, &elem);
        if (rc != BEAM_OK) return rc;
        rc = write_op_reg(proc, &dst, elem);
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_PUT_TUPLE2: {
        beam_operand_t dst, list_hdr;
        int rc = fetch_op(mod, &pos, &dst);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &list_hdr);
        if (rc != BEAM_OK) return rc;
        if (list_hdr.tag != BEAM_TAG_Z || list_hdr.z_subtag != BEAM_Z_LIST ||
            list_hdr.val < 0 || list_hdr.val > 16) {
            return BEAM_ERR_BAD_OPERAND;
        }
        uint32_t ar = (uint32_t)list_hdr.val;
        beam_operand_t eops[16];
        uint32_t need = ar + 1U;
        for (uint32_t i = 0; i < ar; i++) {
            rc = fetch_op(mod, &pos, &eops[i]);
            if (rc != BEAM_OK) return rc;
            need += lit_op_words(mod, &eops[i]);
        }
        rc = ensure_heap_space(vm, proc_io, need, BEAM_NUM_X_REGS);
        proc = *proc_io;
        if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
        if (rc != BEAM_OK) return rc;
        beam_term_t elems[16];
        for (uint32_t i = 0; i < ar; i++) {
            rc = read_op_val(vm, mod, proc, &eops[i], &elems[i]);
            if (rc != BEAM_OK) return rc;
        }
        beam_term_t tup = BEAM_TERM_NIL;
        rc = buf_alloc_tuple(proc->heap, proc->heap_cap, &proc->heap_top,
                             ar, elems, &tup);
        if (rc != BEAM_OK) return rc;
        rc = write_op_reg(proc, &dst, tup);
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_PUT_MAP_ASSOC: {
        beam_operand_t fail, src_op, dst_op, live_op, list_hdr;
        int rc = fetch_op(mod, &pos, &fail);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &src_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &live_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &list_hdr);
        if (rc != BEAM_OK) return rc;
        if (list_hdr.tag != BEAM_TAG_Z || list_hdr.z_subtag != BEAM_Z_LIST ||
            list_hdr.val < 0 || (list_hdr.val & 1) != 0 ||
            (uint64_t)list_hdr.val > (BEAM_MAP_MAX_PAIRS * 2ULL)) {
            return BEAM_ERR_BAD_OPERAND;
        }
        uint32_t npairs = (uint32_t)(list_hdr.val / 2);
        beam_operand_t kops[BEAM_MAP_MAX_PAIRS];
        beam_operand_t vops[BEAM_MAP_MAX_PAIRS];
        uint32_t lit_need = lit_op_words(mod, &src_op);
        for (uint32_t i = 0; i < npairs; i++) {
            rc = fetch_op(mod, &pos, &kops[i]);
            if (rc != BEAM_OK) return rc;
            rc = fetch_op(mod, &pos, &vops[i]);
            if (rc != BEAM_OK) return rc;
            lit_need += lit_op_words(mod, &kops[i]) + lit_op_words(mod, &vops[i]);
        }
        /* Validate source is a map before triggering GC/arena growth. */
        beam_term_t src_view = BEAM_TERM_NIL;
        const beam_term_t *svh = NULL;
        uint32_t svlen = 0U, src_off = 0U, src_cnt = 0U;
        rc = read_op_view(mod, proc, &src_op, &src_view, &svh, &svlen);
        if (rc != BEAM_OK) return rc;
        if (!term_is_map(svh, svlen, src_view, &src_off, &src_cnt)) {
            if (fail.val != 0) {
                return jump_label(mod, proc, fail.val);
            }
            terminate_proc_crash(vm, proc, vm->a_badmap, NULL, root_slot, root_gen);
            return BEAM_OK;
        }
        uint32_t live_x = (live_op.val >= 0 && (uint32_t)live_op.val <= BEAM_NUM_X_REGS)
                          ? (uint32_t)live_op.val : BEAM_NUM_X_REGS;
        uint32_t max_pairs = (src_cnt + npairs <= BEAM_MAP_MAX_PAIRS)
                             ? (src_cnt + npairs) : BEAM_MAP_MAX_PAIRS;
        uint32_t need = 1U + 2U * max_pairs + lit_need;
        rc = ensure_heap_space(vm, proc_io, need, live_x);
        proc = *proc_io;
        if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
        if (rc != BEAM_OK) return rc;

        beam_term_t src_val = BEAM_TERM_NIL;
        rc = read_op_val(vm, mod, proc, &src_op, &src_val);
        if (rc != BEAM_OK) return rc;
        if (!term_is_map(proc->heap, proc->heap_top, src_val, &src_off, &src_cnt)) {
            if (fail.val != 0) {
                return jump_label(mod, proc, fail.val);
            }
            terminate_proc_crash(vm, proc, vm->a_badmap, NULL, root_slot, root_gen);
            return BEAM_OK;
        }

        beam_term_t merged_k[BEAM_MAP_MAX_PAIRS];
        beam_term_t merged_v[BEAM_MAP_MAX_PAIRS];
        uint32_t out_cnt = 0U;
        for (uint32_t i = 0; i < src_cnt; i++) {
            merged_k[out_cnt] = proc->heap[src_off + 1U + 2U * i];
            merged_v[out_cnt] = proc->heap[src_off + 2U + 2U * i];
            out_cnt++;
        }
        for (uint32_t i = 0; i < npairs; i++) {
            beam_term_t k = BEAM_TERM_NIL, v = BEAM_TERM_NIL;
            rc = read_op_val(vm, mod, proc, &kops[i], &k);
            if (rc != BEAM_OK) return rc;
            rc = read_op_val(vm, mod, proc, &vops[i], &v);
            if (rc != BEAM_OK) return rc;
            int replaced = 0;
            for (uint32_t j = 0; j < out_cnt; j++) {
                if (term_eq(proc->heap, proc->heap_top, merged_k[j],
                            proc->heap, proc->heap_top, k, 0U)) {
                    merged_v[j] = v;
                    replaced = 1;
                    break;
                }
            }
            if (!replaced) {
                if (out_cnt >= BEAM_MAP_MAX_PAIRS) {
                    if (fail.val != 0) {
                        return jump_label(mod, proc, fail.val);
                    }
                    return handle_heap_full(vm, proc, root_slot, root_gen);
                }
                merged_k[out_cnt] = k;
                merged_v[out_cnt] = v;
                out_cnt++;
            }
        }
        beam_term_t map_term = BEAM_TERM_NIL;
        rc = buf_alloc_map(proc->heap, proc->heap_cap, &proc->heap_top,
                           out_cnt, merged_k, merged_v, &map_term);
        if (rc != BEAM_OK) return rc;
        rc = write_op_reg(proc, &dst_op, map_term);
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_PUT_MAP_EXACT: {
        beam_operand_t fail, src_op, dst_op, live_op, list_hdr;
        int rc = fetch_op(mod, &pos, &fail);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &src_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &live_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &list_hdr);
        if (rc != BEAM_OK) return rc;
        if (list_hdr.tag != BEAM_TAG_Z || list_hdr.z_subtag != BEAM_Z_LIST ||
            list_hdr.val < 0 || (list_hdr.val & 1) != 0 ||
            (uint64_t)list_hdr.val > (BEAM_MAP_MAX_PAIRS * 2ULL)) {
            return BEAM_ERR_BAD_OPERAND;
        }
        uint32_t npairs = (uint32_t)(list_hdr.val / 2);
        beam_operand_t kops[BEAM_MAP_MAX_PAIRS];
        beam_operand_t vops[BEAM_MAP_MAX_PAIRS];
        uint32_t lit_need = lit_op_words(mod, &src_op);
        for (uint32_t i = 0; i < npairs; i++) {
            rc = fetch_op(mod, &pos, &kops[i]);
            if (rc != BEAM_OK) return rc;
            rc = fetch_op(mod, &pos, &vops[i]);
            if (rc != BEAM_OK) return rc;
            lit_need += lit_op_words(mod, &kops[i]) + lit_op_words(mod, &vops[i]);
        }
        /* Validate source is a map and every key already exists before GC/growth. */
        beam_term_t src_view = BEAM_TERM_NIL;
        const beam_term_t *svh = NULL;
        uint32_t svlen = 0U, src_off = 0U, src_cnt = 0U;
        rc = read_op_view(mod, proc, &src_op, &src_view, &svh, &svlen);
        if (rc != BEAM_OK) return rc;
        if (!term_is_map(svh, svlen, src_view, &src_off, &src_cnt)) {
            if (fail.val != 0) {
                return jump_label(mod, proc, fail.val);
            }
            terminate_proc_crash_detail(vm, proc, vm->a_badmap, 1, src_view,
                                        svh, svlen, NULL, root_slot, root_gen);
            return BEAM_OK;
        }
        for (uint32_t i = 0; i < npairs; i++) {
            beam_term_t k = BEAM_TERM_NIL;
            const beam_term_t *kh = NULL;
            uint32_t klen = 0U;
            rc = read_op_view(mod, proc, &kops[i], &k, &kh, &klen);
            if (rc != BEAM_OK) return rc;
            int found = 0;
            for (uint32_t j = 0; j < src_cnt; j++) {
                if (term_eq(svh, svlen, svh[src_off + 1U + 2U * j], kh, klen, k, 0U)) {
                    found = 1;
                    break;
                }
            }
            if (!found) {
                if (fail.val != 0) {
                    return jump_label(mod, proc, fail.val);
                }
                terminate_proc_crash_detail(vm, proc, vm->a_badkey, 1, k,
                                            kh, klen, NULL, root_slot, root_gen);
                return BEAM_OK;
            }
        }
        uint32_t live_x = (live_op.val >= 0 && (uint32_t)live_op.val <= BEAM_NUM_X_REGS)
                          ? (uint32_t)live_op.val : BEAM_NUM_X_REGS;
        uint32_t need = 1U + 2U * src_cnt + lit_need;
        rc = ensure_heap_space(vm, proc_io, need, live_x);
        proc = *proc_io;
        if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
        if (rc != BEAM_OK) return rc;

        beam_term_t src_val = BEAM_TERM_NIL;
        rc = read_op_val(vm, mod, proc, &src_op, &src_val);
        if (rc != BEAM_OK) return rc;
        if (!term_is_map(proc->heap, proc->heap_top, src_val, &src_off, &src_cnt)) {
            if (fail.val != 0) {
                return jump_label(mod, proc, fail.val);
            }
            terminate_proc_crash_detail(vm, proc, vm->a_badmap, 1, src_val,
                                        proc->heap, proc->heap_top, NULL,
                                        root_slot, root_gen);
            return BEAM_OK;
        }
        beam_term_t merged_k[BEAM_MAP_MAX_PAIRS];
        beam_term_t merged_v[BEAM_MAP_MAX_PAIRS];
        for (uint32_t i = 0; i < src_cnt; i++) {
            merged_k[i] = proc->heap[src_off + 1U + 2U * i];
            merged_v[i] = proc->heap[src_off + 2U + 2U * i];
        }
        for (uint32_t i = 0; i < npairs; i++) {
            beam_term_t k = BEAM_TERM_NIL, v = BEAM_TERM_NIL;
            rc = read_op_val(vm, mod, proc, &kops[i], &k);
            if (rc != BEAM_OK) return rc;
            rc = read_op_val(vm, mod, proc, &vops[i], &v);
            if (rc != BEAM_OK) return rc;
            int replaced = 0;
            for (uint32_t j = 0; j < src_cnt; j++) {
                if (term_eq(proc->heap, proc->heap_top, merged_k[j],
                            proc->heap, proc->heap_top, k, 0U)) {
                    merged_v[j] = v;
                    replaced = 1;
                    break;
                }
            }
            if (!replaced) {
                if (fail.val != 0) {
                    return jump_label(mod, proc, fail.val);
                }
                terminate_proc_crash_detail(vm, proc, vm->a_badkey, 1, k,
                                            proc->heap, proc->heap_top, NULL,
                                            root_slot, root_gen);
                return BEAM_OK;
            }
        }
        beam_term_t map_term = BEAM_TERM_NIL;
        rc = buf_alloc_map(proc->heap, proc->heap_cap, &proc->heap_top,
                           src_cnt, merged_k, merged_v, &map_term);
        if (rc != BEAM_OK) return rc;
        rc = write_op_reg(proc, &dst_op, map_term);
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_HAS_MAP_FIELDS: {
        beam_operand_t fail, src_op, list_hdr;
        int rc = fetch_op(mod, &pos, &fail);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &src_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &list_hdr);
        if (rc != BEAM_OK) return rc;
        if (list_hdr.tag != BEAM_TAG_Z || list_hdr.z_subtag != BEAM_Z_LIST ||
            list_hdr.val < 1 || (uint64_t)list_hdr.val > BEAM_MAP_MAX_PAIRS) {
            return BEAM_ERR_BAD_OPERAND;
        }
        uint32_t nkeys = (uint32_t)list_hdr.val;
        beam_operand_t kops[BEAM_MAP_MAX_PAIRS];
        for (uint32_t i = 0; i < nkeys; i++) {
            rc = fetch_op(mod, &pos, &kops[i]);
            if (rc != BEAM_OK) return rc;
        }
        beam_term_t src_val = BEAM_TERM_NIL;
        const beam_term_t *svh = NULL;
        uint32_t svlen = 0U, src_off = 0U, src_cnt = 0U;
        rc = read_op_view(mod, proc, &src_op, &src_val, &svh, &svlen);
        if (rc != BEAM_OK) return rc;
        if (!term_is_map(svh, svlen, src_val, &src_off, &src_cnt)) {
            if (fail.val != 0) {
                return jump_label(mod, proc, fail.val);
            }
            terminate_proc_crash_detail(vm, proc, vm->a_badmap, 1, src_val,
                                        svh, svlen, NULL, root_slot, root_gen);
            return BEAM_OK;
        }
        for (uint32_t i = 0; i < nkeys; i++) {
            beam_term_t k = BEAM_TERM_NIL;
            const beam_term_t *kh = NULL;
            uint32_t klen = 0U;
            rc = read_op_view(mod, proc, &kops[i], &k, &kh, &klen);
            if (rc != BEAM_OK) return rc;
            int hit = 0;
            for (uint32_t j = 0; j < src_cnt; j++) {
                if (term_eq(svh, svlen, svh[src_off + 1U + 2U * j], kh, klen, k, 0U)) {
                    hit = 1;
                    break;
                }
            }
            if (!hit) {
                if (fail.val != 0) {
                    return jump_label(mod, proc, fail.val);
                }
                terminate_proc_crash_detail(vm, proc, vm->a_badkey, 1, k,
                                            kh, klen, NULL, root_slot, root_gen);
                return BEAM_OK;
            }
        }
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_GET_MAP_ELEMENTS: {
        beam_operand_t fail, src_op, list_hdr;
        int rc = fetch_op(mod, &pos, &fail);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &src_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &list_hdr);
        if (rc != BEAM_OK) return rc;
        if (list_hdr.tag != BEAM_TAG_Z || list_hdr.z_subtag != BEAM_Z_LIST ||
            list_hdr.val < 0 || (list_hdr.val & 1) != 0 ||
            (uint64_t)list_hdr.val > (BEAM_MAP_MAX_PAIRS * 2ULL)) {
            return BEAM_ERR_BAD_OPERAND;
        }
        uint32_t npairs = (uint32_t)(list_hdr.val / 2);
        beam_operand_t kops[BEAM_MAP_MAX_PAIRS];
        beam_operand_t dops[BEAM_MAP_MAX_PAIRS];
        for (uint32_t i = 0; i < npairs; i++) {
            rc = fetch_op(mod, &pos, &kops[i]);
            if (rc != BEAM_OK) return rc;
            rc = fetch_op(mod, &pos, &dops[i]);
            if (rc != BEAM_OK) return rc;
        }
        beam_term_t src_val = BEAM_TERM_NIL;
        const beam_term_t *svh = NULL;
        uint32_t svlen = 0U, src_off = 0U, src_cnt = 0U;
        rc = read_op_view(mod, proc, &src_op, &src_val, &svh, &svlen);
        if (rc != BEAM_OK) return rc;
        if (!term_is_map(svh, svlen, src_val, &src_off, &src_cnt)) {
            if (fail.val != 0) {
                return jump_label(mod, proc, fail.val);
            }
            terminate_proc_crash(vm, proc, vm->a_badmap, NULL, root_slot, root_gen);
            return BEAM_OK;
        }
        /* Resolve all keys into a temporary buffer before writing any Dst,
         * so a missing key leaves every destination register untouched.
         */
        beam_term_t found_vals[BEAM_MAP_MAX_PAIRS];
        uint32_t lit_copy_need = 0U;
        for (uint32_t i = 0; i < npairs; i++) {
            beam_term_t k = BEAM_TERM_NIL;
            const beam_term_t *kh = NULL;
            uint32_t klen = 0U;
            rc = read_op_view(mod, proc, &kops[i], &k, &kh, &klen);
            if (rc != BEAM_OK) return rc;
            int hit = 0;
            for (uint32_t j = 0; j < src_cnt; j++) {
                if (term_eq(svh, svlen, svh[src_off + 1U + 2U * j], kh, klen, k, 0U)) {
                    found_vals[i] = svh[src_off + 2U + 2U * j];
                    hit = 1;
                    break;
                }
            }
            if (!hit) {
                if (fail.val != 0) {
                    return jump_label(mod, proc, fail.val);
                }
                terminate_proc_crash(vm, proc, vm->a_badmatch, NULL, root_slot, root_gen);
                return BEAM_OK;
            }
            if (svh != proc->heap) {
                uint32_t sub_words = 0U;
                if (beam_term_tag(found_vals[i]) > BEAM_TT_REF) {
                    /* Conservative upper bound using literal's total word size. */
                    sub_words = lit_op_words(mod, &src_op);
                }
                lit_copy_need += sub_words;
            }
        }
        if (svh != proc->heap) {
            if (lit_copy_need > 0U) {
                rc = ensure_heap_space(vm, proc_io, lit_copy_need, BEAM_NUM_X_REGS);
                proc = *proc_io;
                if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
                if (rc != BEAM_OK) return rc;
            }
            for (uint32_t i = 0; i < npairs; i++) {
                beam_term_t copied = BEAM_TERM_NIL;
                rc = term_copy(svh, svlen, found_vals[i],
                               proc->heap, proc->heap_cap, &proc->heap_top,
                               &copied, 0U);
                if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
                if (rc != BEAM_OK) return rc;
                found_vals[i] = copied;
            }
        }
        for (uint32_t i = 0; i < npairs; i++) {
            rc = write_op_reg(proc, &dops[i], found_vals[i]);
            if (rc != BEAM_OK) return rc;
        }
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_PUT_LIST: {
        beam_operand_t hd_op, tl_op, dst;
        int rc = fetch_op(mod, &pos, &hd_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &tl_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst);
        if (rc != BEAM_OK) return rc;
        uint32_t need = 2U + lit_op_words(mod, &hd_op) + lit_op_words(mod, &tl_op);
        rc = ensure_heap_space(vm, proc_io, need, BEAM_NUM_X_REGS);
        proc = *proc_io;
        if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
        if (rc != BEAM_OK) return rc;
        beam_term_t hd = BEAM_TERM_NIL, tl = BEAM_TERM_NIL, cell = BEAM_TERM_NIL;
        rc = read_op_val(vm, mod, proc, &hd_op, &hd);
        if (rc != BEAM_OK) return rc;
        rc = read_op_val(vm, mod, proc, &tl_op, &tl);
        if (rc != BEAM_OK) return rc;
        rc = buf_alloc_cons(proc->heap, proc->heap_cap, &proc->heap_top, hd, tl, &cell);
        if (rc != BEAM_OK) return rc;
        rc = write_op_reg(proc, &dst, cell);
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_GET_LIST: {
        beam_operand_t src, hd_op, tl_op;
        int rc = fetch_op(mod, &pos, &src);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &hd_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &tl_op);
        if (rc != BEAM_OK) return rc;
        uint32_t lit_need = lit_op_words(mod, &src);
        if (lit_need > 0U) {
            rc = ensure_heap_space(vm, proc_io, lit_need, BEAM_NUM_X_REGS);
            proc = *proc_io;
            if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
            if (rc != BEAM_OK) return rc;
        }
        beam_term_t list_t = BEAM_TERM_NIL;
        rc = read_op_val(vm, mod, proc, &src, &list_t);
        if (rc != BEAM_OK) return rc;
        if (beam_term_tag(list_t) != BEAM_TT_LIST) {
            return BEAM_ERR_BAD_OPERAND;
        }
        uint32_t off = beam_boxed_off(list_t);
        if (proc->heap_top - off < 2U) {
            return BEAM_ERR_OVERFLOW;
        }
        rc = write_op_reg(proc, &hd_op, proc->heap[off]);
        if (rc != BEAM_OK) return rc;
        rc = write_op_reg(proc, &tl_op, proc->heap[off + 1U]);
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_GET_HD:
    case BEAM_OP_GET_TL: {
        beam_operand_t src, dst;
        int rc = fetch_op(mod, &pos, &src);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst);
        if (rc != BEAM_OK) return rc;
        uint32_t lit_need = lit_op_words(mod, &src);
        if (lit_need > 0U) {
            rc = ensure_heap_space(vm, proc_io, lit_need, BEAM_NUM_X_REGS);
            proc = *proc_io;
            if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
            if (rc != BEAM_OK) return rc;
        }
        beam_term_t list_t = BEAM_TERM_NIL;
        rc = read_op_val(vm, mod, proc, &src, &list_t);
        if (rc != BEAM_OK) return rc;
        if (beam_term_tag(list_t) != BEAM_TT_LIST) {
            return BEAM_ERR_BAD_OPERAND;
        }
        uint32_t off = beam_boxed_off(list_t);
        if (off >= proc->heap_top || proc->heap_top - off < 2U) {
            return BEAM_ERR_OVERFLOW;
        }
        beam_term_t out_val = (op == BEAM_OP_GET_HD) ? proc->heap[off] : proc->heap[off + 1U];
        rc = write_op_reg(proc, &dst, out_val);
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_SWAP: {
        beam_operand_t r1, r2;
        int rc = fetch_op(mod, &pos, &r1);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &r2);
        if (rc != BEAM_OK) return rc;
        beam_term_t v1 = BEAM_TERM_NIL, v2 = BEAM_TERM_NIL;
        rc = read_op_val(vm, mod, proc, &r1, &v1);
        if (rc != BEAM_OK) return rc;
        rc = read_op_val(vm, mod, proc, &r2, &v2);
        if (rc != BEAM_OK) return rc;
        rc = write_op_reg(proc, &r1, v2);
        if (rc != BEAM_OK) return rc;
        rc = write_op_reg(proc, &r2, v1);
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_MAKE_FUN3: {
        beam_operand_t idx_op, dst_op, list_hdr;
        int rc = fetch_op(mod, &pos, &idx_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &list_hdr);
        if (rc != BEAM_OK) return rc;
        if (idx_op.tag != BEAM_TAG_U || idx_op.val < 0 ||
            (uint32_t)idx_op.val >= mod->lambda_count) {
            return BEAM_ERR_BAD_OPERAND;
        }
        const beam_fun_entry_t *fe = &mod->lambdas[(uint32_t)idx_op.val];
        if (list_hdr.tag != BEAM_TAG_Z || list_hdr.z_subtag != BEAM_Z_LIST ||
            list_hdr.val < 0 || (uint32_t)list_hdr.val != fe->num_free ||
            fe->num_free > BEAM_FUN_MAX_FREE) {
            return BEAM_ERR_BAD_OPERAND;
        }
        beam_operand_t env_ops[BEAM_FUN_MAX_FREE];
        uint32_t need = 3U + fe->num_free;
        for (uint32_t i = 0; i < fe->num_free; i++) {
            rc = fetch_op(mod, &pos, &env_ops[i]);
            if (rc != BEAM_OK) return rc;
            need += lit_op_words(mod, &env_ops[i]);
        }
        rc = ensure_heap_space(vm, proc_io, need, BEAM_NUM_X_REGS);
        proc = *proc_io;
        if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
        if (rc != BEAM_OK) return rc;
        beam_term_t env_vals[BEAM_FUN_MAX_FREE];
        for (uint32_t i = 0; i < fe->num_free; i++) {
            rc = read_op_val(vm, mod, proc, &env_ops[i], &env_vals[i]);
            if (rc != BEAM_OK) return rc;
        }
        beam_term_t fun_term = BEAM_TERM_NIL;
        rc = buf_alloc_fun(proc->heap, proc->heap_cap, &proc->heap_top,
                           proc->mod_idx, (uint32_t)idx_op.val,
                           fe->arity, fe->label, env_vals, fe->num_free,
                           &fun_term);
        if (rc != BEAM_OK) return rc;
        rc = write_op_reg(proc, &dst_op, fun_term);
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_CALL_FUN: {
        beam_operand_t ar_op;
        int rc = fetch_op(mod, &pos, &ar_op);
        if (rc != BEAM_OK) return rc;
        if (ar_op.tag != BEAM_TAG_U || ar_op.val < 0 ||
            (uint32_t)ar_op.val >= BEAM_NUM_X_REGS) {
            return BEAM_ERR_BAD_OPERAND;
        }
        uint32_t arity = (uint32_t)ar_op.val;
        beam_term_t closure = proc->x[arity];
        return invoke_fun_term(vm, proc, closure, arity, (uint32_t)pos,
                               root_slot, root_gen);
    }

    case BEAM_OP_CALL_FUN2: {
        beam_operand_t tag_op, ar_op, fun_op;
        int rc = fetch_op(mod, &pos, &tag_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &ar_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &fun_op);
        if (rc != BEAM_OK) return rc;
        if (ar_op.tag != BEAM_TAG_U || ar_op.val < 0 ||
            (uint32_t)ar_op.val >= BEAM_NUM_X_REGS) {
            return BEAM_ERR_BAD_OPERAND;
        }
        beam_term_t closure = BEAM_TERM_NIL;
        rc = read_op_val(vm, mod, proc, &fun_op, &closure);
        if (rc != BEAM_OK) return rc;
        return invoke_fun_term(vm, proc, closure, (uint32_t)ar_op.val,
                               (uint32_t)pos, root_slot, root_gen);
    }

    case BEAM_OP_BS_START_MATCH2: {
        beam_operand_t fail_op, bin_op, live_op, slots_op, dst_op;
        int rc = fetch_op(mod, &pos, &fail_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &bin_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &live_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &slots_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst_op);
        if (rc != BEAM_OK) return rc;
        uint32_t live_x = (live_op.val >= 0) ? (uint32_t)live_op.val : BEAM_NUM_X_REGS;
        return bs_start_match_exec(vm, mod, proc_io, &fail_op, &bin_op, live_x,
                                   &dst_op, (uint32_t)pos, root_slot, root_gen);
    }

    case BEAM_OP_BS_START_MATCH3: {
        beam_operand_t fail_op, bin_op, live_op, dst_op;
        int rc = fetch_op(mod, &pos, &fail_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &bin_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &live_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst_op);
        if (rc != BEAM_OK) return rc;
        uint32_t live_x = (live_op.val >= 0) ? (uint32_t)live_op.val : BEAM_NUM_X_REGS;
        return bs_start_match_exec(vm, mod, proc_io, &fail_op, &bin_op, live_x,
                                   &dst_op, (uint32_t)pos, root_slot, root_gen);
    }

    case BEAM_OP_BS_START_MATCH4: {
        beam_operand_t fail_op, live_op, src_op, dst_op;
        int rc = fetch_op(mod, &pos, &fail_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &live_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &src_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst_op);
        if (rc != BEAM_OK) return rc;
        uint32_t live_x = (live_op.val >= 0) ? (uint32_t)live_op.val : BEAM_NUM_X_REGS;
        return bs_start_match_exec(vm, mod, proc_io, &fail_op, &src_op, live_x,
                                   &dst_op, (uint32_t)pos, root_slot, root_gen);
    }

    case BEAM_OP_BS_GET_INTEGER2: {
        beam_operand_t fail_op, ctx_op, live_op, size_op, unit_op, flags_op, dst_op;
        int rc = fetch_op(mod, &pos, &fail_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &ctx_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &live_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &size_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &unit_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &flags_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst_op);
        if (rc != BEAM_OK) return rc;
        (void)live_op;

        beam_term_t sz_val = BEAM_TERM_NIL;
        rc = read_op_val(vm, mod, proc, &size_op, &sz_val);
        if (rc != BEAM_OK || beam_term_tag(sz_val) != BEAM_TT_INT ||
            unit_op.val < 0 || flags_op.val < 0) {
            return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
        }
        int64_t sz = beam_get_int(sz_val);
        if (sz < 0 || (uint64_t)sz > 64ULL || (uint64_t)unit_op.val > 64ULL) {
            return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
        }
        uint64_t total_bits = (uint64_t)sz * (uint64_t)unit_op.val;

        uint32_t ctx_off = 0U, blen = 0U;
        const uint8_t *bytes = NULL;
        uint64_t bit_pos = 0ULL;
        rc = bs_resolve_ctx(mod, proc, &ctx_op, &ctx_off, &bytes, &blen, &bit_pos);
        if (rc != BEAM_OK) {
            return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
        }
        int64_t extracted = 0;
        rc = bs_extract_int(bytes, blen, bit_pos, total_bits,
                            (uint32_t)flags_op.val, &extracted);
        if (rc == BEAM_ERR_TRUNCATED) {
            return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
        }
        if (rc != BEAM_OK) {
            return rc;
        }
        proc->heap[ctx_off + 2U] = bit_pos + total_bits;
        rc = write_op_reg(proc, &dst_op, beam_make_int(extracted));
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_BS_GET_BINARY2: {
        beam_operand_t fail_op, ctx_op, live_op, size_op, unit_op, flags_op, dst_op;
        int rc = fetch_op(mod, &pos, &fail_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &ctx_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &live_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &size_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &unit_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &flags_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst_op);
        if (rc != BEAM_OK) return rc;
        (void)flags_op;

        uint32_t live_x = (live_op.val >= 0) ? (uint32_t)live_op.val : BEAM_NUM_X_REGS;
        uint32_t ctx_off = 0U, blen = 0U;
        const uint8_t *bytes = NULL;
        uint64_t bit_pos = 0ULL;
        rc = bs_resolve_ctx(mod, proc, &ctx_op, &ctx_off, &bytes, &blen, &bit_pos);
        if (rc != BEAM_OK || unit_op.val <= 0) {
            return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
        }
        uint64_t total_bin_bits = (uint64_t)blen * 8ULL;
        uint64_t rem_bits = (bit_pos <= total_bin_bits) ? (total_bin_bits - bit_pos) : 0ULL;
        uint64_t take_bits = 0ULL;
        beam_term_t sz_val = BEAM_TERM_NIL;
        const beam_term_t *sz_h = NULL;
        uint32_t sz_l = 0U;
        rc = read_op_view(mod, proc, &size_op, &sz_val, &sz_h, &sz_l);
        if (rc != BEAM_OK) return rc;

        if (sz_val == beam_make_atom(vm->a_all)) {
            if ((rem_bits % (uint64_t)unit_op.val) != 0ULL) {
                return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
            }
            take_bits = rem_bits;
        } else if (beam_term_tag(sz_val) == BEAM_TT_INT && beam_get_int(sz_val) >= 0) {
            uint64_t sz = (uint64_t)beam_get_int(sz_val);
            if (sz > total_bin_bits / (uint64_t)unit_op.val) {
                return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
            }
            take_bits = sz * (uint64_t)unit_op.val;
            if (take_bits > rem_bits) {
                return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
            }
        } else {
            return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
        }

        if ((bit_pos & 7ULL) != 0ULL || (take_bits & 7ULL) != 0ULL) {
            return BEAM_ERR_UNSUPPORTED;
        }
        uint32_t sub_bytes = (uint32_t)(take_bits >> 3);
        uint32_t need = (sub_bytes + 7U) / 8U + 1U;
        rc = ensure_heap_space(vm, proc_io, need, live_x);
        proc = *proc_io;
        if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
        if (rc != BEAM_OK) return rc;
        /* Re-resolve context & source binary after potential GC/growth compaction. */
        rc = bs_resolve_ctx(mod, proc, &ctx_op, &ctx_off, &bytes, &blen, &bit_pos);
        if (rc != BEAM_OK) return rc;
        beam_term_t sub_bin = BEAM_TERM_NIL;
        rc = buf_alloc_bin(proc->heap, proc->heap_cap, &proc->heap_top,
                           bytes + (bit_pos >> 3), sub_bytes, &sub_bin);
        if (rc != BEAM_OK) return rc;
        proc->heap[ctx_off + 2U] = bit_pos + take_bits;
        rc = write_op_reg(proc, &dst_op, sub_bin);
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_BS_SKIP_BITS2: {
        beam_operand_t fail_op, ctx_op, size_op, unit_op, flags_op;
        int rc = fetch_op(mod, &pos, &fail_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &ctx_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &size_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &unit_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &flags_op);
        if (rc != BEAM_OK) return rc;
        (void)flags_op;

        uint32_t ctx_off = 0U, blen = 0U;
        const uint8_t *bytes = NULL;
        uint64_t bit_pos = 0ULL;
        rc = bs_resolve_ctx(mod, proc, &ctx_op, &ctx_off, &bytes, &blen, &bit_pos);
        beam_term_t sz_val = BEAM_TERM_NIL;
        if (rc != BEAM_OK || read_op_val(vm, mod, proc, &size_op, &sz_val) != BEAM_OK ||
            beam_term_tag(sz_val) != BEAM_TT_INT || beam_get_int(sz_val) < 0 ||
            unit_op.val < 0) {
            return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
        }
        uint64_t total_bin_bits = (uint64_t)blen * 8ULL;
        uint64_t sz = (uint64_t)beam_get_int(sz_val);
        uint64_t unit = (uint64_t)unit_op.val;
        if (unit > 0ULL && sz > total_bin_bits / unit) {
            return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
        }
        uint64_t skip = sz * unit;
        if (bit_pos > total_bin_bits || skip > total_bin_bits - bit_pos) {
            return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
        }
        proc->heap[ctx_off + 2U] = bit_pos + skip;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_BS_TEST_TAIL2: {
        beam_operand_t fail_op, ctx_op, bits_op;
        int rc = fetch_op(mod, &pos, &fail_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &ctx_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &bits_op);
        if (rc != BEAM_OK) return rc;

        uint32_t ctx_off = 0U, blen = 0U;
        const uint8_t *bytes = NULL;
        uint64_t bit_pos = 0ULL;
        rc = bs_resolve_ctx(mod, proc, &ctx_op, &ctx_off, &bytes, &blen, &bit_pos);
        if (rc != BEAM_OK || bits_op.val < 0) {
            return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
        }
        uint64_t total_bin_bits = (uint64_t)blen * 8ULL;
        uint64_t rem = (bit_pos <= total_bin_bits) ? (total_bin_bits - bit_pos) : 0ULL;
        if (rem != (uint64_t)bits_op.val) {
            return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
        }
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_BS_CREATE_BIN: {
        /* OTP 25+ bs_create_bin Fail Alloc Live Unit Dst {list, [Type, Seg, Unit, Flags, Src, Size, ...]} */
        beam_operand_t fail_op, alloc_op, live_op, unit_op, dst_op, list_hdr;
        int rc = fetch_op(mod, &pos, &fail_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &alloc_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &live_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &unit_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &dst_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &list_hdr);
        if (rc != BEAM_OK) return rc;

        int64_t fail_lbl = 0;
        if (fail_op.tag == BEAM_TAG_F) {
            fail_lbl = fail_op.val;
        } else if (fail_op.tag == BEAM_TAG_A && fail_op.val >= 1 &&
                   (uint32_t)fail_op.val <= mod->atom_count) {
            uint32_t ga = mod->global_atoms[(uint32_t)fail_op.val];
            if (ga != vm->a_no_fail && ga != vm->a_resume) {
                return BEAM_ERR_BAD_OPERAND;
            }
            fail_lbl = 0;
        } else {
            return BEAM_ERR_BAD_OPERAND;
        }
        if (alloc_op.tag != BEAM_TAG_U || alloc_op.val < 0 ||
            unit_op.tag != BEAM_TAG_U || unit_op.val < 0) {
            return BEAM_ERR_BAD_OPERAND;
        }
        if (list_hdr.tag != BEAM_TAG_Z || list_hdr.z_subtag != BEAM_Z_LIST ||
            list_hdr.val < 0 || (list_hdr.val % 6) != 0 ||
            (uint64_t)list_hdr.val > BEAM_BS_CREATE_MAX_WORDS) {
            return BEAM_ERR_BAD_OPERAND;
        }

        uint32_t live_x = (live_op.val >= 0 && live_op.val <= (int64_t)BEAM_NUM_X_REGS)
                          ? (uint32_t)live_op.val : BEAM_NUM_X_REGS;
        uint32_t nwords = (uint32_t)list_hdr.val;
        uint32_t nsegs = nwords / 6U;
        beam_operand_t ops[BEAM_BS_CREATE_MAX_WORDS];
        for (uint32_t i = 0; i < nwords; i++) {
            rc = fetch_op(mod, &pos, &ops[i]);
            if (rc != BEAM_OK) return rc;
        }

        /* Pass 1: validate every segment and compute exact total bit length
         * with strict overflow bounds BEFORE allocating on the process heap. */
        uint64_t total_bits = 0ULL;
        uint64_t max_bits = (uint64_t)BEAM_BS_CREATE_MAX_BYTES * 8ULL;
        for (uint32_t s = 0; s < nsegs; s++) {
            const beam_operand_t *type_op = &ops[s * 6U + 0U];
            const beam_operand_t *seg_unit_op = &ops[s * 6U + 2U];
            const beam_operand_t *flags_op = &ops[s * 6U + 3U];
            const beam_operand_t *src_op = &ops[s * 6U + 4U];
            const beam_operand_t *size_op = &ops[s * 6U + 5U];

            if (type_op->tag != BEAM_TAG_A || type_op->val < 1 ||
                (uint32_t)type_op->val > mod->atom_count ||
                seg_unit_op->val < 0 || flags_op->val < 0) {
                return BEAM_ERR_BAD_OPERAND;
            }
            const beam_atom_entry_t *ta = &mod->atoms[(uint32_t)type_op->val - 1U];
            beam_term_t src_val = BEAM_TERM_NIL;
            const beam_term_t *src_h = NULL;
            uint32_t src_len = 0U;
            rc = read_op_view(mod, proc, src_op, &src_val, &src_h, &src_len);
            if (rc != BEAM_OK) return rc;

            uint64_t seg_bits = 0ULL;
            if (beam_bytes_eq(ta->text, ta->len, "integer", 7U)) {
                if (beam_term_tag(src_val) != BEAM_TT_INT) {
                    return bs_fail_or_crash_reason(vm, mod, proc, fail_lbl,
                                                   vm->a_badarg, root_slot, root_gen);
                }
                beam_term_t sz_val = BEAM_TERM_NIL;
                const beam_term_t *sz_h = NULL;
                uint32_t sz_len = 0U;
                rc = read_op_view(mod, proc, size_op, &sz_val, &sz_h, &sz_len);
                if (rc != BEAM_OK || beam_term_tag(sz_val) != BEAM_TT_INT) {
                    return bs_fail_or_crash_reason(vm, mod, proc, fail_lbl,
                                                   vm->a_badarg, root_slot, root_gen);
                }
                int64_t sz = beam_get_int(sz_val);
                uint64_t su = (uint64_t)seg_unit_op->val;
                if (sz < 0 || (uint64_t)sz > 64ULL || su > 64ULL) {
                    return bs_fail_or_crash_reason(vm, mod, proc, fail_lbl,
                                                   vm->a_badarg, root_slot, root_gen);
                }
                seg_bits = (uint64_t)sz * su;
                if (seg_bits > 60ULL) {
                    return bs_fail_or_crash_reason(vm, mod, proc, fail_lbl,
                                                   vm->a_badarg, root_slot, root_gen);
                }
            } else if (beam_bytes_eq(ta->text, ta->len, "binary", 6U) ||
                       beam_bytes_eq(ta->text, ta->len, "append", 6U) ||
                       beam_bytes_eq(ta->text, ta->len, "private_append", 14U)) {
                const uint8_t *bbytes = NULL;
                uint32_t blen = 0U;
                if (beam_buf_bin_bytes(src_h, src_len, src_val, &bbytes, &blen) != BEAM_OK) {
                    return bs_fail_or_crash_reason(vm, mod, proc, fail_lbl,
                                                   vm->a_badarg, root_slot, root_gen);
                }
                (void)bbytes;
                uint64_t avail_bits = (uint64_t)blen * 8ULL;
                beam_term_t sz_val = BEAM_TERM_NIL;
                const beam_term_t *sz_h = NULL;
                uint32_t sz_len = 0U;
                rc = read_op_view(mod, proc, size_op, &sz_val, &sz_h, &sz_len);
                if (rc != BEAM_OK) return rc;
                if (sz_val == beam_make_atom(vm->a_all) ||
                    sz_val == beam_make_atom(vm->a_undefined)) {
                    seg_bits = avail_bits;
                } else if (beam_term_tag(sz_val) == BEAM_TT_INT && beam_get_int(sz_val) >= 0) {
                    uint64_t su = (uint64_t)seg_unit_op->val;
                    uint64_t sz = (uint64_t)beam_get_int(sz_val);
                    if (su == 0ULL || sz > max_bits / su) {
                        return bs_fail_or_crash_reason(vm, mod, proc, fail_lbl,
                                                       vm->a_badarg, root_slot, root_gen);
                    }
                    seg_bits = sz * su;
                    if (seg_bits > avail_bits || (seg_bits & 7ULL) != 0ULL) {
                        return bs_fail_or_crash_reason(vm, mod, proc, fail_lbl,
                                                       vm->a_badarg, root_slot, root_gen);
                    }
                } else {
                    return bs_fail_or_crash_reason(vm, mod, proc, fail_lbl,
                                                   vm->a_badarg, root_slot, root_gen);
                }
            } else if (beam_bytes_eq(ta->text, ta->len, "utf8", 4U)) {
                if (beam_term_tag(src_val) != BEAM_TT_INT) {
                    return bs_fail_or_crash_reason(vm, mod, proc, fail_lbl,
                                                   vm->a_badarg, root_slot, root_gen);
                }
                uint8_t u8buf[4];
                uint32_t u8len = 0U;
                if (utf8_encode_cp(beam_get_int(src_val), u8buf, &u8len) != BEAM_OK) {
                    return bs_fail_or_crash_reason(vm, mod, proc, fail_lbl,
                                                   vm->a_badarg, root_slot, root_gen);
                }
                seg_bits = (uint64_t)u8len * 8ULL;
            } else {
                return BEAM_ERR_UNSUPPORTED;
            }

            if (seg_bits > max_bits - total_bits) {
                return bs_fail_or_crash_reason(vm, mod, proc, fail_lbl,
                                               vm->a_badarg, root_slot, root_gen);
            }
            total_bits += seg_bits;
        }

        if (unit_op.val > 0 && (total_bits % (uint64_t)unit_op.val) != 0ULL) {
            return bs_fail_or_crash_reason(vm, mod, proc, fail_lbl,
                                           vm->a_badarg, root_slot, root_gen);
        }
        if ((total_bits & 7ULL) != 0ULL) {
            return BEAM_ERR_UNSUPPORTED;
        }

        uint32_t total_bytes = (uint32_t)(total_bits >> 3);
        uint32_t payload_words = (total_bytes + 7U) / 8U;
        uint32_t need = payload_words + 1U;
        rc = ensure_heap_space(vm, proc_io, need, live_x);
        proc = *proc_io;
        if (rc == BEAM_ERR_HEAP_FULL) {
            return handle_heap_full(vm, proc, root_slot, root_gen);
        }
        if (rc != BEAM_OK) {
            return rc;
        }

        /* Allocate and zero-initialize payload words directly at heap_top.
         * Pass 2 re-reads every source operand via read_op_view so GC or arena
         * growth cannot leave stale pointers or offsets. */
        uint32_t d_off = proc->heap_top;
        proc->heap[d_off] = (uint64_t)total_bytes;
        for (uint32_t i = 0; i < payload_words; i++) {
            proc->heap[d_off + 1U + i] = 0ULL;
        }
        uint8_t *dst_bytes = (uint8_t *)(proc->heap + d_off + 1U);

        uint64_t bit_pos = 0ULL;
        for (uint32_t s = 0; s < nsegs; s++) {
            const beam_operand_t *type_op = &ops[s * 6U + 0U];
            const beam_operand_t *seg_unit_op = &ops[s * 6U + 2U];
            const beam_operand_t *flags_op = &ops[s * 6U + 3U];
            const beam_operand_t *src_op = &ops[s * 6U + 4U];
            const beam_operand_t *size_op = &ops[s * 6U + 5U];
            const beam_atom_entry_t *ta = &mod->atoms[(uint32_t)type_op->val - 1U];

            beam_term_t src_val = BEAM_TERM_NIL;
            const beam_term_t *src_h = NULL;
            uint32_t src_len = 0U;
            rc = read_op_view(mod, proc, src_op, &src_val, &src_h, &src_len);
            if (rc != BEAM_OK) return rc;

            if (beam_bytes_eq(ta->text, ta->len, "integer", 7U)) {
                beam_term_t sz_val = BEAM_TERM_NIL;
                const beam_term_t *sz_h = NULL;
                uint32_t sz_len = 0U;
                rc = read_op_view(mod, proc, size_op, &sz_val, &sz_h, &sz_len);
                if (rc != BEAM_OK) return rc;
                uint64_t seg_bits = (uint64_t)beam_get_int(sz_val) * (uint64_t)seg_unit_op->val;
                uint64_t raw = (uint64_t)beam_get_int(src_val);
                bs_write_int_bits(dst_bytes, bit_pos, seg_bits, (uint32_t)flags_op->val, raw);
                bit_pos += seg_bits;
            } else if (beam_bytes_eq(ta->text, ta->len, "binary", 6U) ||
                       beam_bytes_eq(ta->text, ta->len, "append", 6U) ||
                       beam_bytes_eq(ta->text, ta->len, "private_append", 14U)) {
                const uint8_t *bbytes = NULL;
                uint32_t blen = 0U;
                rc = beam_buf_bin_bytes(src_h, src_len, src_val, &bbytes, &blen);
                if (rc != BEAM_OK) return rc;
                uint32_t copy_len = blen;
                beam_term_t sz_val = BEAM_TERM_NIL;
                const beam_term_t *sz_h = NULL;
                uint32_t sz_len = 0U;
                rc = read_op_view(mod, proc, size_op, &sz_val, &sz_h, &sz_len);
                if (rc != BEAM_OK) return rc;
                if (sz_val != beam_make_atom(vm->a_all) &&
                    sz_val != beam_make_atom(vm->a_undefined)) {
                    uint64_t seg_bits = (uint64_t)beam_get_int(sz_val) * (uint64_t)seg_unit_op->val;
                    copy_len = (uint32_t)(seg_bits >> 3);
                }
                bs_write_bytes(dst_bytes, bit_pos, bbytes, copy_len);
                bit_pos += (uint64_t)copy_len * 8ULL;
            } else if (beam_bytes_eq(ta->text, ta->len, "utf8", 4U)) {
                uint8_t u8buf[4];
                uint32_t u8len = 0U;
                rc = utf8_encode_cp(beam_get_int(src_val), u8buf, &u8len);
                if (rc != BEAM_OK) return rc;
                bs_write_bytes(dst_bytes, bit_pos, u8buf, u8len);
                bit_pos += (uint64_t)u8len * 8ULL;
            }
        }

        proc->heap_top += need;
        rc = write_op_reg(proc, &dst_op, beam_make_boxed(BEAM_TT_BIN, d_off));
        if (rc != BEAM_OK) return rc;
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_BS_MATCH: {
        beam_operand_t fail_op, ctx_op, list_hdr;
        int rc = fetch_op(mod, &pos, &fail_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &ctx_op);
        if (rc != BEAM_OK) return rc;
        rc = fetch_op(mod, &pos, &list_hdr);
        if (rc != BEAM_OK) return rc;
        if (list_hdr.tag != BEAM_TAG_Z || list_hdr.z_subtag != BEAM_Z_LIST ||
            list_hdr.val < 0 || list_hdr.val > (int64_t)BEAM_BS_MATCH_MAX_WORDS) {
            return BEAM_ERR_BAD_OPERAND;
        }
        beam_operand_t cmds[BEAM_BS_MATCH_MAX_WORDS];
        uint32_t nwords = (uint32_t)list_hdr.val;
        for (uint32_t i = 0; i < nwords; i++) {
            rc = fetch_op(mod, &pos, &cmds[i]);
            if (rc != BEAM_OK) return rc;
        }

        uint32_t ctx_off = 0U, blen = 0U;
        const uint8_t *bytes = NULL;
        uint64_t orig_bit_pos = 0ULL;
        rc = bs_resolve_ctx(mod, proc, &ctx_op, &ctx_off, &bytes, &blen, &orig_bit_pos);
        if (rc != BEAM_OK) {
            return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
        }

        uint32_t ci = 0U;
        while (ci < nwords) {
            if (cmds[ci].tag != BEAM_TAG_A || cmds[ci].val < 1 ||
                (uint32_t)cmds[ci].val > mod->atom_count) {
                return BEAM_ERR_BAD_OPERAND;
            }
            const beam_atom_entry_t *ca = &mod->atoms[(uint32_t)cmds[ci].val - 1U];
            ci++;

            uint64_t bit_pos = 0ULL;
            rc = bs_resolve_ctx(mod, proc, &ctx_op, &ctx_off, &bytes, &blen, &bit_pos);
            if (rc != BEAM_OK) {
                return rc;
            }
            uint64_t total_bin_bits = (uint64_t)blen * 8ULL;
            uint64_t rem_bits = (bit_pos <= total_bin_bits) ? (total_bin_bits - bit_pos) : 0ULL;

            if (beam_bytes_eq(ca->text, ca->len, "ensure_at_least", 15U)) {
                if (nwords - ci < 2U) return BEAM_ERR_BAD_OPERAND;
                if (cmds[ci].val < 0 || cmds[ci + 1U].val < 0) return BEAM_ERR_BAD_OPERAND;
                uint64_t stride = (uint64_t)cmds[ci].val;
                uint64_t unit = (uint64_t)cmds[ci + 1U].val;
                ci += 2U;
                if (rem_bits < stride || (unit > 1ULL && (rem_bits % unit) != 0ULL)) {
                    proc->heap[ctx_off + 2U] = orig_bit_pos;
                    return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
                }
            } else if (beam_bytes_eq(ca->text, ca->len, "ensure_exactly", 14U)) {
                if (nwords - ci < 1U) return BEAM_ERR_BAD_OPERAND;
                if (cmds[ci].val < 0) return BEAM_ERR_BAD_OPERAND;
                uint64_t stride = (uint64_t)cmds[ci].val;
                ci += 1U;
                if (rem_bits != stride) {
                    proc->heap[ctx_off + 2U] = orig_bit_pos;
                    return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
                }
            } else if (beam_bytes_eq(ca->text, ca->len, "skip", 4U)) {
                if (nwords - ci < 1U) return BEAM_ERR_BAD_OPERAND;
                if (cmds[ci].val < 0) return BEAM_ERR_BAD_OPERAND;
                uint64_t stride = (uint64_t)cmds[ci].val;
                ci += 1U;
                if (stride > rem_bits) {
                    proc->heap[ctx_off + 2U] = orig_bit_pos;
                    return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
                }
                proc->heap[ctx_off + 2U] = bit_pos + stride;
            } else if (beam_bytes_eq(ca->text, ca->len, "integer", 7U)) {
                if (nwords - ci < 5U) return BEAM_ERR_BAD_OPERAND;
                /* Live, Flags, Size, Unit, Dst */
                if (cmds[ci + 1U].val < 0 || cmds[ci + 2U].val < 0 || cmds[ci + 3U].val < 0) {
                    return BEAM_ERR_BAD_OPERAND;
                }
                uint32_t flags = (uint32_t)cmds[ci + 1U].val;
                uint64_t sz = (uint64_t)cmds[ci + 2U].val;
                uint64_t unit = (uint64_t)cmds[ci + 3U].val;
                const beam_operand_t *dst_op = &cmds[ci + 4U];
                ci += 5U;
                if (sz > 64ULL || unit > 64ULL) {
                    proc->heap[ctx_off + 2U] = orig_bit_pos;
                    return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
                }
                uint64_t total_bits = sz * unit;
                int64_t extracted = 0;
                rc = bs_extract_int(bytes, blen, bit_pos, total_bits, flags, &extracted);
                if (rc == BEAM_ERR_TRUNCATED) {
                    proc->heap[ctx_off + 2U] = orig_bit_pos;
                    return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
                }
                if (rc != BEAM_OK) return rc;
                proc->heap[ctx_off + 2U] = bit_pos + total_bits;
                rc = write_op_reg(proc, dst_op, beam_make_int(extracted));
                if (rc != BEAM_OK) return rc;
            } else if (beam_bytes_eq(ca->text, ca->len, "binary", 6U)) {
                if (nwords - ci < 5U) return BEAM_ERR_BAD_OPERAND;
                /* Live, Flags, Size, Unit, Dst */
                if (cmds[ci + 2U].val < 0 || cmds[ci + 3U].val < 0) {
                    return BEAM_ERR_BAD_OPERAND;
                }
                uint32_t live_x = (cmds[ci].val >= 0) ? (uint32_t)cmds[ci].val : BEAM_NUM_X_REGS;
                uint64_t sz = (uint64_t)cmds[ci + 2U].val;
                uint64_t unit = (uint64_t)cmds[ci + 3U].val;
                const beam_operand_t *dst_op = &cmds[ci + 4U];
                ci += 5U;
                if (unit == 0ULL || sz > total_bin_bits / unit) {
                    proc->heap[ctx_off + 2U] = orig_bit_pos;
                    return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
                }
                uint64_t take_bits = sz * unit;
                if (take_bits > rem_bits) {
                    proc->heap[ctx_off + 2U] = orig_bit_pos;
                    return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
                }
                if ((bit_pos & 7ULL) != 0ULL || (take_bits & 7ULL) != 0ULL) {
                    return BEAM_ERR_UNSUPPORTED;
                }
                uint32_t sub_bytes = (uint32_t)(take_bits >> 3);
                rc = ensure_heap_space(vm, proc_io, (sub_bytes + 7U) / 8U + 1U, live_x);
                proc = *proc_io;
                if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
                if (rc != BEAM_OK) return rc;
                rc = bs_resolve_ctx(mod, proc, &ctx_op, &ctx_off, &bytes, &blen, &bit_pos);
                if (rc != BEAM_OK) return rc;
                beam_term_t sub_bin = BEAM_TERM_NIL;
                rc = buf_alloc_bin(proc->heap, proc->heap_cap, &proc->heap_top,
                                   bytes + (bit_pos >> 3), sub_bytes, &sub_bin);
                if (rc != BEAM_OK) return rc;
                proc->heap[ctx_off + 2U] = bit_pos + take_bits;
                rc = write_op_reg(proc, dst_op, sub_bin);
                if (rc != BEAM_OK) return rc;
            } else if (beam_bytes_eq(ca->text, ca->len, "get_tail", 8U)) {
                if (nwords - ci < 3U) return BEAM_ERR_BAD_OPERAND;
                /* Live, Unit, Dst */
                if (cmds[ci + 1U].val <= 0) {
                    return BEAM_ERR_BAD_OPERAND;
                }
                uint32_t live_x = (cmds[ci].val >= 0) ? (uint32_t)cmds[ci].val : BEAM_NUM_X_REGS;
                uint64_t unit = (uint64_t)cmds[ci + 1U].val;
                const beam_operand_t *dst_op = &cmds[ci + 2U];
                ci += 3U;
                if ((rem_bits % unit) != 0ULL) {
                    proc->heap[ctx_off + 2U] = orig_bit_pos;
                    return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
                }
                if ((bit_pos & 7ULL) != 0ULL || (rem_bits & 7ULL) != 0ULL) {
                    return BEAM_ERR_UNSUPPORTED;
                }
                uint32_t sub_bytes = (uint32_t)(rem_bits >> 3);
                rc = ensure_heap_space(vm, proc_io, (sub_bytes + 7U) / 8U + 1U, live_x);
                proc = *proc_io;
                if (rc == BEAM_ERR_HEAP_FULL) return handle_heap_full(vm, proc, root_slot, root_gen);
                if (rc != BEAM_OK) return rc;
                rc = bs_resolve_ctx(mod, proc, &ctx_op, &ctx_off, &bytes, &blen, &bit_pos);
                if (rc != BEAM_OK) return rc;
                beam_term_t sub_bin = BEAM_TERM_NIL;
                rc = buf_alloc_bin(proc->heap, proc->heap_cap, &proc->heap_top,
                                   bytes + (bit_pos >> 3), sub_bytes, &sub_bin);
                if (rc != BEAM_OK) return rc;
                proc->heap[ctx_off + 2U] = bit_pos + rem_bits;
                rc = write_op_reg(proc, dst_op, sub_bin);
                if (rc != BEAM_OK) return rc;
            } else if (beam_bytes_eq(ca->text, ca->len, "=:=", 3U)) {
                if (nwords - ci < 3U) return BEAM_ERR_BAD_OPERAND;
                /* Live, Size, Value */
                if (cmds[ci + 1U].val < 0) return BEAM_ERR_BAD_OPERAND;
                uint64_t sz = (uint64_t)cmds[ci + 1U].val;
                const beam_operand_t *val_op = &cmds[ci + 2U];
                ci += 3U;
                if (val_op->tag != BEAM_TAG_U && val_op->tag != BEAM_TAG_I) {
                    return BEAM_ERR_BAD_OPERAND;
                }
                int64_t got = 0;
                rc = bs_extract_int(bytes, blen, bit_pos, sz, 0U, &got);
                if (rc == BEAM_ERR_TRUNCATED || got != val_op->val) {
                    proc->heap[ctx_off + 2U] = orig_bit_pos;
                    return bs_fail_or_crash(vm, mod, proc, fail_op.val, root_slot, root_gen);
                }
                if (rc != BEAM_OK) return rc;
                proc->heap[ctx_off + 2U] = bit_pos + sz;
            } else {
                return BEAM_ERR_UNSUPPORTED;
            }
        }
        proc->pc = (uint32_t)pos;
        return BEAM_OK;
    }

    case BEAM_OP_BADMATCH:
        terminate_proc_crash(vm, proc, vm->a_badmatch, NULL, root_slot, root_gen);
        return BEAM_OK;

    case BEAM_OP_IF_END:
        terminate_proc_crash(vm, proc, vm->a_if_clause, NULL, root_slot, root_gen);
        return BEAM_OK;

    case BEAM_OP_CASE_END:
        terminate_proc_crash(vm, proc, vm->a_case_clause, NULL, root_slot, root_gen);
        return BEAM_OK;

    default:
        return BEAM_ERR_UNSUPPORTED;
    }
}

/* ========================================================================= */
/* Cooperative round-robin reduction-counted scheduler                       */
/* ========================================================================= */

int beam_vm_run(beam_vm_t *vm, uint32_t max_steps, beam_term_t root_pid,
                beam_term_t *out_reason, beam_term_t *out_result,
                beam_term_t *out_buf, uint32_t out_buf_words) {
    if (vm == NULL || beam_term_tag(root_pid) != BEAM_TT_PID) {
        return BEAM_ERR_BAD_ARG;
    }
    uint32_t root_slot = beam_pid_slot(root_pid);
    uint32_t root_gen = beam_pid_gen(root_pid);
    if (root_slot >= BEAM_MAX_PROCS || vm->procs[root_slot] == NULL ||
        vm->procs[root_slot]->gen != root_gen) {
        return BEAM_ERR_NO_FUNC;
    }

    uint32_t steps_left = (max_steps == 0U) ? BEAM_DEFAULT_MAX_STEPS : max_steps;

    for (;;) {
        beam_proc_t *root = vm->procs[root_slot];
        if (root != NULL && root->gen == root_gen && root->state == BEAM_PROC_EXITED) {
            if (out_reason != NULL) {
                *out_reason = root->exit_reason;
            }
            if (out_result != NULL) {
                if (out_buf != NULL && out_buf_words > 0U && root->result_words > 0U) {
                    uint32_t top = 0;
                    beam_term_t copied = BEAM_TERM_NIL;
                    if (term_copy(root->result_buf, root->result_words, root->result_term,
                                  out_buf, out_buf_words, &top, &copied, 0U) == BEAM_OK) {
                        *out_result = copied;
                    } else {
                        *out_result = root->result_term;
                    }
                } else {
                    *out_result = root->result_term;
                }
            }
            return BEAM_OK;
        }

        /* Find next runnable process round-robin. */
        beam_proc_t *picked = NULL;
        for (uint32_t i = 0; i < BEAM_MAX_PROCS; i++) {
            uint32_t idx = (vm->sched_cursor + i) % BEAM_MAX_PROCS;
            beam_proc_t *p = vm->procs[idx];
            if (p != NULL && p->state == BEAM_PROC_RUNNABLE) {
                picked = p;
                vm->sched_cursor = (idx + 1U) % BEAM_MAX_PROCS;
                break;
            }
        }
        if (picked == NULL) {
            return BEAM_ERR_DEADLOCK;
        }

        uint32_t picked_slot = picked->slot;
        uint32_t picked_gen = picked->gen;
        picked->reductions = BEAM_DEFAULT_REDUCTIONS;
        while (picked->reductions > 0U) {
            if (steps_left == 0U) {
                return BEAM_ERR_REDUCTION_LIMIT;
            }
            steps_left--;
            int rc = step_proc(vm, &picked, root_slot, root_gen);
            if (rc != BEAM_OK) {
                return rc;
            }
            /* Note: terminate_proc may have freed a non-root slot, or dynamic
             * arena growth may have relocated `picked` to a larger allocation. */
            beam_proc_t *cur = vm->procs[picked_slot];
            if (cur == NULL || cur->gen != picked_gen || cur->state != BEAM_PROC_RUNNABLE) {
                break;
            }
            picked = cur;
        }
        vm->stats.yields++;
    }
}

int beam_vm_copy_exit_reason(const beam_vm_t *vm, beam_term_t pid,
                             beam_term_t *out_reason, beam_term_t *out_buf,
                             uint32_t out_buf_words) {
    if (vm == NULL || out_reason == NULL || beam_term_tag(pid) != BEAM_TT_PID) {
        return BEAM_ERR_BAD_ARG;
    }
    uint32_t slot = beam_pid_slot(pid);
    uint32_t gen = beam_pid_gen(pid);
    if (slot >= BEAM_MAX_PROCS || vm->procs[slot] == NULL || vm->procs[slot]->gen != gen) {
        return BEAM_ERR_NO_FUNC;
    }
    const beam_proc_t *p = vm->procs[slot];
    if (p->state != BEAM_PROC_EXITED) {
        return BEAM_ERR_BAD_ARG;
    }
    if (beam_term_tag(p->exit_reason) > BEAM_TT_REF &&
        out_buf != NULL && out_buf_words > 0U && p->exit_reason_words > 0U) {
        uint32_t top = 0U;
        beam_term_t copied = BEAM_TERM_NIL;
        int rc = term_copy(p->exit_reason_buf, p->exit_reason_words, p->exit_reason,
                           out_buf, out_buf_words, &top, &copied, 0U);
        if (rc != BEAM_OK) {
            return rc;
        }
        *out_reason = copied;
        return BEAM_OK;
    }
    *out_reason = p->exit_reason;
    return BEAM_OK;
}
