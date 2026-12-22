/* Capability-scoped freestanding BEAM bytecode VM for rbt-os ring-3 sandboxes.
 *
 * Design rules:
 * - Zero POSIX / Linux syscall emulation, zero libc dependency when built with
 *   BEAM_FREESTANDING.
 * - Real standard BEAM IFF container parser (FOR1/BEAM, AtU8/Atom, Code, StrT,
 *   ImpT, ExpT, optional uncompressed LitT).
 * - Isolated per-process arenas: every boxed term (tuple, list, binary) stores
 *   a word offset within the owning process's heap array — never a raw cross-
 *   process pointer.
 * - Explicit capability-only BIFs (rbt_cap:clock_ns/0, rbt_cap:random/1,
 *   rbt_cap:pkg_open/2, rbt_cap:pkg_open_bin/1, rbt_cap:pkg_read/3,
 *   rbt_cap:pkg_close/1, rbt_cap:log/1). All ambient BIFs (os:cmd,
 *   file:open, gen_tcp:connect, etc.) and unknown imports fail closed with
 *   exit reason `cap_denied`.
 */
#ifndef RBT_BEAM_H
#define RBT_BEAM_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* ========================================================================= */
/* Error codes                                                               */
/* ========================================================================= */

typedef enum beam_err {
    BEAM_OK = 0,
    BEAM_ERR_BAD_ARG = -1,
    BEAM_ERR_TRUNCATED = -2,
    BEAM_ERR_BAD_HEADER = -3,
    BEAM_ERR_BAD_CHUNK = -4,
    BEAM_ERR_BAD_CODE = -5,
    BEAM_ERR_BAD_OPERAND = -6,
    BEAM_ERR_OVERFLOW = -7,
    BEAM_ERR_UNSUPPORTED = -8,
    BEAM_ERR_NO_MEM = -9,
    BEAM_ERR_NO_MODULE = -10,
    BEAM_ERR_NO_FUNC = -11,
    BEAM_ERR_MAX_PROCS = -12,
    BEAM_ERR_MAILBOX_FULL = -13,
    BEAM_ERR_HEAP_FULL = -14,
    BEAM_ERR_STACK_FULL = -15,
    BEAM_ERR_REDUCTION_LIMIT = -16,
    BEAM_ERR_DEADLOCK = -17,
    BEAM_ERR_PROC_CRASHED = -18,
    BEAM_ERR_CAP_DENIED = -19,
    BEAM_ERR_BAD_LABEL = -20,
    BEAM_ERR_CORRUPT = -21
} beam_err_t;

/* ========================================================================= */
/* Tunable static bounds (compact for freestanding UmSandbox budgets)        */
/* ========================================================================= */

#define BEAM_PAGE_SIZE              4096U
#define BEAM_PROC_ARENA_PAGES       3U
#define BEAM_MAX_PROC_PAGES         6U
#define BEAM_PROC_ARENA_BYTES       (BEAM_PAGE_SIZE * BEAM_PROC_ARENA_PAGES)
#define BEAM_EXTRA_WORDS_PER_PAGE   (BEAM_PAGE_SIZE / 8U)

#define BEAM_MAX_MODULES        8U
#define BEAM_MAX_ATOMS          256U
#define BEAM_MAX_ATOM_LEN       31U
#define BEAM_MAX_LABELS         256U
#define BEAM_MAX_IMPORTS        64U
#define BEAM_MAX_EXPORTS        64U
#define BEAM_MAX_LITERALS           32U
#define BEAM_MAX_LIT_WORDS          128U
#define BEAM_MAX_LIT_BYTES          1024U
#define BEAM_MAX_LITT_INFLATE_BYTES 8192U
#define BEAM_MAX_FUNCS              64U
#define BEAM_MAX_FUNS               32U
#define BEAM_FUN_MAX_FREE           16U
#define BEAM_BS_MATCH_MAX_WORDS     64U
#define BEAM_BS_CREATE_MAX_SEGS     16U
#define BEAM_BS_CREATE_MAX_WORDS    (BEAM_BS_CREATE_MAX_SEGS * 6U)
#define BEAM_BS_CREATE_MAX_BYTES    8192U
#define BEAM_SELECT_MAX_PAIRS       32U
#define BEAM_MAP_MAX_PAIRS          32U
#define BEAM_CAP_READ_MAX_BYTES     256U
#define BEAM_CAP_LOG_MAX_BYTES      256U
#define BEAM_VFS_MAX_OPEN_FDS       16U
#define BEAM_VFS_MAX_PATH_BYTES     128U
#define BEAM_VFS_MAX_READ_BYTES     256U
#define BEAM_VFS_MAX_WRITE_BYTES    256U
#define BEAM_VFS_MAX_LIST_ENTRIES   32U
#define BEAM_VFS_NAME_MAX           56U
#define BEAM_VFS_RIGHT_READ         1U
#define BEAM_VFS_RIGHT_WRITE        2U
#define BEAM_MAX_TRACE_DEPTH        3U

#define BEAM_MAX_PROCS          16U
#define BEAM_MAX_LINKS          64U
#define BEAM_MAX_MONITORS       64U

#define BEAM_PROC_HEAP_WORDS        512U
#define BEAM_MAX_PROC_HEAP_WORDS    (BEAM_PROC_HEAP_WORDS + \
                                     (BEAM_MAX_PROC_PAGES - BEAM_PROC_ARENA_PAGES) * \
                                     BEAM_EXTRA_WORDS_PER_PAGE)
#define BEAM_PROC_STACK_WORDS   128U
#define BEAM_STACK_CP_WORDS     (BEAM_PROC_STACK_WORDS / 64U)
#define BEAM_NUM_X_REGS         16U
#define BEAM_MAILBOX_SLOTS      16U
#define BEAM_MSG_MAX_WORDS      32U
#define BEAM_COPY_MAX_DEPTH     16U

#define BEAM_DEFAULT_REDUCTIONS 64U
#define BEAM_DEFAULT_MAX_STEPS  200000U

/* ========================================================================= */
/* Standard OTP BEAM opcodes (lib/compiler/src/genop.tab)                    */
/* ========================================================================= */

#define BEAM_OP_LABEL               1U
#define BEAM_OP_FUNC_INFO           2U
#define BEAM_OP_INT_CODE_END        3U
#define BEAM_OP_CALL                4U
#define BEAM_OP_CALL_LAST           5U
#define BEAM_OP_CALL_ONLY           6U
#define BEAM_OP_CALL_EXT            7U
#define BEAM_OP_CALL_EXT_LAST       8U
#define BEAM_OP_BIF0                9U
#define BEAM_OP_BIF1                10U
#define BEAM_OP_BIF2                11U
#define BEAM_OP_ALLOCATE            12U
#define BEAM_OP_ALLOCATE_HEAP       13U
#define BEAM_OP_TEST_HEAP           16U
#define BEAM_OP_DEALLOCATE          18U
#define BEAM_OP_RETURN              19U
#define BEAM_OP_SEND                20U
#define BEAM_OP_REMOVE_MESSAGE      21U
#define BEAM_OP_TIMEOUT             22U
#define BEAM_OP_LOOP_REC            23U
#define BEAM_OP_LOOP_REC_END        24U
#define BEAM_OP_WAIT                25U
#define BEAM_OP_WAIT_TIMEOUT        26U
#define BEAM_OP_IS_LT               39U
#define BEAM_OP_IS_GE               40U
#define BEAM_OP_IS_EQ               41U
#define BEAM_OP_IS_NE               42U
#define BEAM_OP_IS_EQ_EXACT         43U
#define BEAM_OP_IS_NE_EXACT         44U
#define BEAM_OP_IS_INTEGER          45U
#define BEAM_OP_IS_ATOM             48U
#define BEAM_OP_IS_PID              49U
#define BEAM_OP_IS_REFERENCE        50U
#define BEAM_OP_IS_NIL              52U
#define BEAM_OP_IS_FUNCTION         53U
#define BEAM_OP_IS_BINARY           54U
#define BEAM_OP_IS_LIST             55U
#define BEAM_OP_IS_NONEMPTY_LIST    56U
#define BEAM_OP_IS_TUPLE            57U
#define BEAM_OP_TEST_ARITY          58U
#define BEAM_OP_SELECT_VAL          59U
#define BEAM_OP_SELECT_TUPLE_ARITY  60U
#define BEAM_OP_JUMP                61U
#define BEAM_OP_MOVE                64U
#define BEAM_OP_GET_LIST            65U
#define BEAM_OP_GET_TUPLE_ELEMENT   66U
#define BEAM_OP_PUT_LIST            69U
#define BEAM_OP_CALL_FUN            75U
#define BEAM_OP_CALL_EXT_ONLY       78U
#define BEAM_OP_BADMATCH            103U
#define BEAM_OP_IF_END              104U
#define BEAM_OP_CASE_END            105U
#define BEAM_OP_BS_START_MATCH2     116U
#define BEAM_OP_BS_GET_INTEGER2     117U
#define BEAM_OP_BS_GET_BINARY2      119U
#define BEAM_OP_BS_SKIP_BITS2       120U
#define BEAM_OP_BS_TEST_TAIL2       121U
#define BEAM_OP_GC_BIF1             124U
#define BEAM_OP_GC_BIF2             125U
#define BEAM_OP_TRIM                136U
#define BEAM_OP_GC_BIF3             152U
#define BEAM_OP_IS_FUNCTION2        153U
#define BEAM_OP_PUT_MAP_ASSOC       154U
#define BEAM_OP_PUT_MAP_EXACT       155U
#define BEAM_OP_IS_MAP              156U
#define BEAM_OP_GET_MAP_ELEMENTS    157U
#define BEAM_OP_HAS_MAP_FIELDS      158U
#define BEAM_OP_GET_HD              162U
#define BEAM_OP_GET_TL              163U
#define BEAM_OP_PUT_TUPLE2          164U
#define BEAM_OP_BS_START_MATCH3     166U
#define BEAM_OP_SWAP                169U
#define BEAM_OP_BS_START_MATCH4     170U
#define BEAM_OP_MAKE_FUN3           171U
#define BEAM_OP_INIT_YREGS          172U
#define BEAM_OP_CALL_FUN2           178U
#define BEAM_OP_BS_CREATE_BIN       179U
#define BEAM_OP_BS_MATCH            182U

/* Bit-syntax field flags (OTP erl_bits.h). */
#define BEAM_BSF_ALIGNED            0x01U
#define BEAM_BSF_LITTLE             0x02U
#define BEAM_BSF_SIGNED             0x04U
#define BEAM_BSF_EXACT              0x08U
#define BEAM_BSF_NATIVE             0x10U

/* Internal boxed heap header magic values for closures, match contexts, and maps.
 * Stored inside word 0 of BEAM_TT_TUPLE-tagged heap allocations so 61-bit signed
 * integers remain completely intact and Cheney GC traces all captured terms.
 */
#define BEAM_HDR_MAGIC_MASK         0xFFFFFFFF00000000ULL
#define BEAM_HDR_FUN_MAGIC          0xBEEF000100000000ULL
#define BEAM_HDR_MS_MAGIC           0xBEEF000200000000ULL
#define BEAM_HDR_MAP_MAGIC          0xBEEF000300000000ULL

static inline int beam_is_fun_hdr(uint64_t hdr) {
    return (hdr & BEAM_HDR_MAGIC_MASK) == BEAM_HDR_FUN_MAGIC;
}

static inline int beam_is_ms_hdr(uint64_t hdr) {
    return (hdr & BEAM_HDR_MAGIC_MASK) == BEAM_HDR_MS_MAGIC;
}

static inline int beam_is_map_hdr(uint64_t hdr) {
    return (hdr & BEAM_HDR_MAGIC_MASK) == BEAM_HDR_MAP_MAGIC;
}

static inline int beam_is_special_hdr(uint64_t hdr) {
    return beam_is_fun_hdr(hdr) || beam_is_ms_hdr(hdr) || beam_is_map_hdr(hdr);
}

/* Compact-term operand tags (low 3 bits). */
#define BEAM_TAG_U      0U
#define BEAM_TAG_I      1U
#define BEAM_TAG_A      2U
#define BEAM_TAG_X      3U
#define BEAM_TAG_Y      4U
#define BEAM_TAG_F      5U
#define BEAM_TAG_H      6U
#define BEAM_TAG_Z      7U

/* Extended subtags when tag == BEAM_TAG_Z (high nibble). */
#define BEAM_Z_LIST     1U
#define BEAM_Z_FLOATREG 2U
#define BEAM_Z_ALLOC    3U
#define BEAM_Z_LITERAL  4U

/* ========================================================================= */
/* Runtime tagged terms (zero raw pointers inside terms!)                    */
/* ========================================================================= */

typedef uint64_t beam_term_t;

#define BEAM_TT_INT     0ULL    /* signed 61-bit small integer */
#define BEAM_TT_ATOM    1ULL    /* global VM atom ID (uint32_t) */
#define BEAM_TT_NIL     2ULL    /* [] */
#define BEAM_TT_PID     3ULL    /* pid slot | (gen << 16) */
#define BEAM_TT_REF     4ULL    /* unique reference id */
#define BEAM_TT_TUPLE   5ULL    /* word offset into owning heap/msg buffer */
#define BEAM_TT_LIST    6ULL    /* word offset into owning heap/msg buffer */
#define BEAM_TT_BIN     7ULL    /* word offset into owning heap/msg buffer */
#define BEAM_TT_MASK    7ULL

#define BEAM_TERM_NIL   BEAM_TT_NIL
#define BEAM_TERM_NONE  0xFFFFFFFFFFFFFFF8ULL

static inline uint64_t beam_term_tag(beam_term_t t) {
    return t & BEAM_TT_MASK;
}

static inline beam_term_t beam_make_int(int64_t v) {
    return ((uint64_t)v << 3) | BEAM_TT_INT;
}

static inline int64_t beam_get_int(beam_term_t t) {
    return ((int64_t)t) >> 3;
}

static inline beam_term_t beam_make_atom(uint32_t atom_id) {
    return ((uint64_t)atom_id << 3) | BEAM_TT_ATOM;
}

static inline uint32_t beam_get_atom(beam_term_t t) {
    return (uint32_t)(t >> 3);
}

static inline beam_term_t beam_make_pid(uint32_t slot, uint32_t gen) {
    uint64_t id = ((uint64_t)gen << 16) | (uint64_t)(slot & 0xFFFFU);
    return (id << 3) | BEAM_TT_PID;
}

static inline uint32_t beam_pid_slot(beam_term_t t) {
    return (uint32_t)((t >> 3) & 0xFFFFU);
}

static inline uint32_t beam_pid_gen(beam_term_t t) {
    return (uint32_t)((t >> 19) & 0xFFFFFFFFULL);
}

static inline beam_term_t beam_make_ref(uint64_t ref_id) {
    return (ref_id << 3) | BEAM_TT_REF;
}

static inline uint64_t beam_get_ref(beam_term_t t) {
    return t >> 3;
}

static inline beam_term_t beam_make_boxed(uint64_t tag, uint32_t word_off) {
    return ((uint64_t)word_off << 3) | (tag & BEAM_TT_MASK);
}

static inline uint32_t beam_boxed_off(beam_term_t t) {
    return (uint32_t)(t >> 3);
}

/* ========================================================================= */
/* Decoded bytecode operand                                                  */
/* ========================================================================= */

typedef struct beam_operand {
    uint8_t tag;        /* BEAM_TAG_* */
    uint8_t z_subtag;   /* BEAM_Z_* when tag == BEAM_TAG_Z */
    int64_t val;        /* decoded value (atom idx, reg idx, label, int, lit idx) */
} beam_operand_t;

/* ========================================================================= */
/* Parsed BEAM IFF module representation                                     */
/* ========================================================================= */

typedef struct beam_atom_entry {
    uint8_t len;
    char text[BEAM_MAX_ATOM_LEN + 1U];
} beam_atom_entry_t;

typedef struct beam_import {
    uint32_t mod_atom;   /* 1-based module local atom index */
    uint32_t fun_atom;   /* 1-based module local atom index */
    uint32_t arity;
} beam_import_t;

typedef struct beam_export {
    uint32_t fun_atom;   /* 1-based module local atom index */
    uint32_t arity;
    uint32_t label;
} beam_export_t;

typedef struct beam_func_entry {
    uint32_t start_off;  /* byte offset of func_info instruction in code */
    uint32_t mod_atom;   /* 1-based module local atom index */
    uint32_t fun_atom;   /* 1-based module local atom index */
    uint32_t arity;
} beam_func_entry_t;

typedef struct beam_fun_entry {
    uint32_t atom_idx;   /* 1-based module local atom index */
    uint32_t arity;      /* explicit argument arity (excludes free vars) */
    uint32_t label;      /* target entry label in Code chunk */
    uint32_t index;      /* module-local fun index */
    uint32_t num_free;   /* number of captured environment terms */
    uint32_t old_uniq;   /* legacy uniqueness hash */
} beam_fun_entry_t;

typedef struct beam_module {
    int loaded;
    const uint8_t *raw;
    size_t raw_len;

    /* Atom table (1-based indexing: atoms[0] corresponds to BEAM atom 1). */
    uint32_t atom_count;
    beam_atom_entry_t atoms[BEAM_MAX_ATOMS];
    int atoms_utf8; /* 1 for AtU8, 0 for Atom */

    /* Mapping from module-local 1-based atom index -> global VM atom ID. */
    uint32_t global_atoms[BEAM_MAX_ATOMS + 1U];

    /* Code chunk view (points inside raw[...]). */
    const uint8_t *code;
    size_t code_len;
    uint32_t code_sub_size;
    uint32_t instruction_set;
    uint32_t opcode_max;
    uint32_t label_count;
    uint32_t function_count;
    uint32_t label_off[BEAM_MAX_LABELS + 1U]; /* 1-based label -> byte offset in code */

    /* StrT chunk view (points inside raw[...]). */
    const uint8_t *strt;
    size_t strt_len;

    /* ImpT / ExpT chunks. */
    uint32_t import_count;
    beam_import_t imports[BEAM_MAX_IMPORTS];
    uint32_t export_count;
    beam_export_t exports[BEAM_MAX_EXPORTS];

    /* Indexed func_info table for MFA stack-trace capture. */
    uint32_t func_count;
    beam_func_entry_t funcs[BEAM_MAX_FUNCS];

    /* Optional FunT lambda table (for make_fun3 / call_fun / call_fun2). */
    uint32_t lambda_count;
    beam_fun_entry_t lambdas[BEAM_MAX_FUNS];

    /* Optional LitT table (uncompressed or RFC 1950/1951 inflated) + literal heap. */
    uint32_t lit_count;
    uint32_t lit_off[BEAM_MAX_LITERALS]; /* byte offset inside lit_data */
    uint32_t lit_len[BEAM_MAX_LITERALS];
    const uint8_t *lit_data;
    size_t lit_data_len;
    uint8_t lit_inflated[BEAM_MAX_LITT_INFLATE_BYTES];
    beam_term_t lit_roots[BEAM_MAX_LITERALS];
    uint32_t lit_word_size[BEAM_MAX_LITERALS];
    beam_term_t lit_heap[BEAM_MAX_LIT_WORDS];
    uint32_t lit_heap_used;
} beam_module_t;

/* ========================================================================= */
/* Process state (entirely self-contained inside a 2-page isolated arena)    */
/* ========================================================================= */

typedef enum beam_proc_state {
    BEAM_PROC_FREE = 0,
    BEAM_PROC_RUNNABLE = 1,
    BEAM_PROC_WAITING = 2,
    BEAM_PROC_EXITED = 3
} beam_proc_state_t;

typedef struct beam_mb_slot {
    int8_t used;
    int8_t prev;
    int8_t next;
    uint8_t words_used;
    beam_term_t root;
    beam_term_t data[BEAM_MSG_MAX_WORDS];
} beam_mb_slot_t;

typedef struct beam_proc {
    uint32_t slot;
    uint32_t gen;
    beam_proc_state_t state;
    uint32_t mod_idx;
    uint32_t pc;
    uint32_t cp_mod;
    uint32_t cp_pc;
    uint32_t heap_top;
    uint32_t heap_cap;
    uint32_t arena_pages;
    uint32_t stack_top; /* grows upward from 0; Y[i] is stack[stack_top - 1 - i] */
    uint32_t reductions;
    uint32_t wait_label;
    uint8_t trap_exit;
    uint8_t pad[3];

    /* Saved exit info when state == BEAM_PROC_EXITED. */
    beam_term_t exit_reason;
    beam_term_t exit_reason_buf[BEAM_MSG_MAX_WORDS];
    uint32_t exit_reason_words;
    beam_term_t result_term;
    beam_term_t result_buf[BEAM_MSG_MAX_WORDS];
    uint32_t result_words;

    /* Bitmap distinguishing saved CP slots from live Y registers on stack[]. */
    uint64_t stack_is_cp[BEAM_STACK_CP_WORDS];

    /* Intrusive doubly-linked mailbox queue + selective-receive save cursor. */
    int8_t mb_head;
    int8_t mb_tail;
    int8_t mb_save;
    uint8_t mb_count;
    beam_mb_slot_t mb_slots[BEAM_MAILBOX_SLOTS];

    /* Registers, isolated stack, and isolated term heap (flexible trailing array
     * spanning the process's contiguous arena_pages allocation, all offset-addressed). */
    beam_term_t x[BEAM_NUM_X_REGS];
    beam_term_t stack[BEAM_PROC_STACK_WORDS];
    beam_term_t heap[];
} beam_proc_t;

typedef struct beam_link {
    uint8_t used;
    uint32_t a_slot;
    uint32_t a_gen;
    uint32_t b_slot;
    uint32_t b_gen;
} beam_link_t;

typedef struct beam_monitor {
    uint8_t used;
    uint64_t ref_id;
    uint32_t watcher_slot;
    uint32_t watcher_gen;
    uint32_t target_slot;
    uint32_t target_gen;
} beam_monitor_t;

/* ========================================================================= */
/* Capability & allocator callbacks                                          */
/* ========================================================================= */

/* Positive PAL-compatible error numbers negated on capability callback failure. */
#define BEAM_CAP_ERR_PERM           1
#define BEAM_CAP_ERR_NOENT          2
#define BEAM_CAP_ERR_BADF           9
#define BEAM_CAP_ERR_AGAIN          11
#define BEAM_CAP_ERR_NOMEM          12
#define BEAM_CAP_ERR_ACCES          13
#define BEAM_CAP_ERR_INVAL          22
#define BEAM_CAP_ERR_NOSYS          38
#define BEAM_CAP_ERR_REVOKED        130

/* Capability-scoped VfsScope ABI structs (mirroring rbt_pal_vfs_*). */
typedef struct beam_vfs_stat {
    uint32_t is_dir;
    uint32_t reserved;
    int64_t  size;
} beam_vfs_stat_t;

typedef struct beam_vfs_dirent {
    uint32_t is_dir;
    uint32_t name_len;
    int64_t  size;
    char     name[64];
} beam_vfs_dirent_t;

/* VM-tracked open VfsScope handle (stores cap+pal_fd+offset, zero raw pointers). */
typedef struct beam_vfs_fd {
    uint8_t  used;
    uint8_t  pad[3];
    uint32_t rights;
    uint64_t handle_id;
    uint64_t vfs_cap;
    int64_t  pal_fd;
    uint64_t offset;
} beam_vfs_fd_t;

typedef struct beam_cap_ops {
    void *ctx;
    int (*clock_now_ns)(void *ctx, uint64_t *out_ns);
    int (*get_random)(void *ctx, void *buf, size_t len);
    int (*pkg_open_asset)(void *ctx, uint64_t hash_hi, uint64_t hash_lo,
                          int64_t *out_handle, uint64_t *out_size);
    /* Return 0 on success (bytes read in *out_read), or negative -BEAM_CAP_ERR_*. */
    int (*pkg_read_asset)(void *ctx, int64_t handle, uint64_t offset,
                          void *dst, size_t len, int64_t *out_read);
    /* Return 0 on success, or negative -BEAM_CAP_ERR_*. */
    int (*pkg_close_asset)(void *ctx, int64_t handle);
    /* Return 0 on success (bytes written in *out_written), or negative -BEAM_CAP_ERR_*. */
    int (*write_log)(void *ctx, const void *buf, size_t len, int64_t *out_written);
    /* Capability-scoped VfsScope callbacks (0x1014..0x101E, zero ambient paths).
     * Each returns 0 on success, or negative -BEAM_CAP_ERR_*.
     */
    int (*vfs_open)(void *ctx, uint64_t vfs_cap, const char *rel_path, size_t path_len,
                    uint32_t open_rights, int64_t *out_fd);
    int (*vfs_read)(void *ctx, uint64_t vfs_cap, int64_t fd, uint64_t offset,
                    void *dst, size_t len, int64_t *out_read);
    int (*vfs_write)(void *ctx, uint64_t vfs_cap, int64_t fd, uint64_t offset,
                     const void *src, size_t len, int64_t *out_written);
    int (*vfs_stat)(void *ctx, uint64_t vfs_cap, const char *rel_path, size_t path_len,
                    beam_vfs_stat_t *out_stat);
    int (*vfs_close)(void *ctx, uint64_t vfs_cap, int64_t fd);
    int (*vfs_unlink)(void *ctx, uint64_t vfs_cap, const char *rel_path, size_t path_len);
    int (*vfs_mkdir)(void *ctx, uint64_t vfs_cap, const char *rel_path, size_t path_len);
    int (*vfs_list)(void *ctx, uint64_t vfs_cap, const char *rel_path, size_t path_len,
                    beam_vfs_dirent_t *out_entries, size_t max_entries,
                    uint64_t *out_count, uint64_t *out_total);
    int (*vfs_revoke)(void *ctx, uint64_t vfs_cap);
    int (*vfs_rename)(void *ctx, uint64_t vfs_cap,
                      const char *old_rel_path, size_t old_path_len,
                      const char *new_rel_path, size_t new_path_len);
    int (*vfs_truncate)(void *ctx, uint64_t vfs_cap, int64_t fd, uint64_t new_size);
} beam_cap_ops_t;

typedef struct beam_alloc_ops {
    void *ctx;
    void *(*alloc_pages)(void *ctx, size_t bytes);
    void (*free_pages)(void *ctx, void *ptr, size_t bytes);
} beam_alloc_ops_t;

/* ========================================================================= */
/* VM stats & top-level state                                                */
/* ========================================================================= */

typedef struct beam_stats {
    uint64_t steps;
    uint64_t yields;
    uint64_t spawns;
    uint64_t messages_sent;
    uint64_t messages_received;
    uint64_t exit_signals;
    uint64_t down_messages;
    uint64_t cap_clock_calls;
    uint64_t cap_random_calls;
    uint64_t cap_pkg_calls;
    uint64_t cap_pkg_bin_calls;
    uint64_t cap_pkg_read_calls;
    uint64_t cap_pkg_close_calls;
    uint64_t cap_log_calls;
    uint64_t cap_denials;
    uint64_t vfs_open_calls;
    uint64_t vfs_read_calls;
    uint64_t vfs_write_calls;
    uint64_t vfs_stat_calls;
    uint64_t vfs_close_calls;
    uint64_t vfs_unlink_calls;
    uint64_t vfs_mkdir_calls;
    uint64_t vfs_list_calls;
    uint64_t vfs_revoke_calls;
    uint64_t vfs_rename_calls;
    uint64_t vfs_truncate_calls;
    uint64_t gc_runs;
    uint64_t gc_words_reclaimed;
    uint64_t heap_growths;
    uint64_t heap_shrinks;
    uint64_t heap_peak_pages;
    uint64_t heap_limit_kills;
} beam_stats_t;

typedef struct beam_vm {
    beam_alloc_ops_t alloc;
    beam_cap_ops_t caps;

    /* Global interned atom table (1-based IDs). */
    uint32_t atom_count;
    beam_atom_entry_t atoms[BEAM_MAX_ATOMS];

    /* Well-known atom IDs. */
    uint32_t a_ok;
    uint32_t a_error;
    uint32_t a_true;
    uint32_t a_false;
    uint32_t a_normal;
    uint32_t a_kill;
    uint32_t a_killed;
    uint32_t a_noproc;
    uint32_t a_badarg;
    uint32_t a_badarith;
    uint32_t a_badarity;
    uint32_t a_badfun;
    uint32_t a_badkey;
    uint32_t a_badmap;
    uint32_t a_badmatch;
    uint32_t a_if_clause;
    uint32_t a_case_clause;
    uint32_t a_undefined;
    uint32_t a_undef;
    uint32_t a_function_clause;
    uint32_t a_cap_denied;
    uint32_t a_heap_limit;
    uint32_t a_system_limit;
    uint32_t a_all;
    uint32_t a_no_fail;
    uint32_t a_resume;
    uint32_t a_EXIT;
    uint32_t a_DOWN;
    uint32_t a_process;
    uint32_t a_trap_exit;
    uint32_t a_erlang;
    uint32_t a_maps;
    uint32_t a_lists;
    uint32_t a_get;
    uint32_t a_find;
    uint32_t a_is_key;
    uint32_t a_put;
    uint32_t a_update;
    uint32_t a_remove;
    uint32_t a_keys;
    uint32_t a_values;
    uint32_t a_merge;
    uint32_t a_merge_with;
    uint32_t a_intersect;
    uint32_t a_intersect_with;
    uint32_t a_to_list;
    uint32_t a_from_list;
    uint32_t a_from_keys;
    uint32_t a_take;
    uint32_t a_value;
    uint32_t a_with;
    uint32_t a_without;
    uint32_t a_reverse;
    uint32_t a_member;
    uint32_t a_keyfind;
    uint32_t a_keymember;
    uint32_t a_keyreplace;
    uint32_t a_keydelete;
    uint32_t a_keytake;
    uint32_t a_keystore;
    uint32_t a_append;
    uint32_t a_flatten;
    uint32_t a_flatmap;
    uint32_t a_partition;
    uint32_t a_zip;
    uint32_t a_unzip;
    uint32_t a_takewhile;
    uint32_t a_dropwhile;
    uint32_t a_split;
    uint32_t a_seq;
    uint32_t a_last;
    uint32_t a_nthtail;
    uint32_t a_nth;
    uint32_t a_sum;
    uint32_t a_duplicate;
    uint32_t a_sublist;
    uint32_t a_droplast;
    uint32_t a_sort;
    uint32_t a_usort;
    uint32_t a_keysort;
    uint32_t a_ukeysort;
    uint32_t a_keymerge;
    uint32_t a_ukeymerge;
    uint32_t a_flush;
    uint32_t a_info;
    uint32_t a_filtermap;
    uint32_t a_map;
    uint32_t a_filter;
    uint32_t a_fold;
    uint32_t a_foldl;
    uint32_t a_foldr;
    uint32_t a_any;
    uint32_t a_foreach;
    uint32_t a_length;
    uint32_t a_size;
    uint32_t a_rbt_cap;
    uint32_t a_clock_ns;
    uint32_t a_random;
    uint32_t a_pkg_open;
    uint32_t a_pkg_open_bin;
    uint32_t a_pkg_read;
    uint32_t a_pkg_close;
    uint32_t a_log;
    uint32_t a_eacces;
    uint32_t a_enoent;
    uint32_t a_einval;
    uint32_t a_enosys;
    uint32_t a_enomem;
    uint32_t a_eagain;
    uint32_t a_revoked;
    uint32_t a_too_large;
    uint32_t a_rbt_vfs;
    uint32_t a_open;
    uint32_t a_read;
    uint32_t a_write;
    uint32_t a_stat;
    uint32_t a_close;
    uint32_t a_unlink;
    uint32_t a_mkdir;
    uint32_t a_list;
    uint32_t a_revoke;
    uint32_t a_rename;
    uint32_t a_truncate;
    uint32_t a_file;
    uint32_t a_dir;
    uint32_t a_eperm;
    uint32_t a_ebadf;

    /* Loaded modules. */
    uint32_t module_count;
    beam_module_t modules[BEAM_MAX_MODULES];

    /* Processes: each pointer owns an isolated [3..max_proc_pages] page arena. */
    uint32_t max_proc_pages;
    beam_proc_t *procs[BEAM_MAX_PROCS];
    uint32_t proc_gen[BEAM_MAX_PROCS];
    uint32_t sched_cursor;
    uint64_t next_ref;

    /* Link and monitor tables (store slot+gen only, zero heap pointers!). */
    beam_link_t links[BEAM_MAX_LINKS];
    beam_monitor_t monitors[BEAM_MAX_MONITORS];

    /* Bounded capability-scoped VfsScope open descriptor table + list scratch. */
    uint64_t next_vfs_handle;
    beam_vfs_fd_t vfs_fds[BEAM_VFS_MAX_OPEN_FDS];
    beam_vfs_dirent_t vfs_list_scratch[BEAM_VFS_MAX_LIST_ENTRIES];

    /* Single-threaded stop-the-copy GC scratch space (never persists across calls). */
    beam_term_t gc_to[BEAM_MAX_PROC_HEAP_WORDS];
    int16_t gc_fwd[BEAM_MAX_PROC_HEAP_WORDS];
    uint16_t gc_wq_off[BEAM_MAX_PROC_HEAP_WORDS];
    uint8_t gc_wq_tag[BEAM_MAX_PROC_HEAP_WORDS];

    beam_stats_t stats;
} beam_vm_t;

/* ========================================================================= */
/* Minimal freestanding-safe memory helpers                                  */
/* ========================================================================= */

static inline void beam_zero(void *dst, size_t n) {
    uint8_t *p = (uint8_t *)dst;
    for (size_t i = 0; i < n; i++) {
        p[i] = 0U;
    }
}

static inline void beam_copy(void *dst, const void *src, size_t n) {
    uint8_t *d = (uint8_t *)dst;
    const uint8_t *s = (const uint8_t *)src;
    for (size_t i = 0; i < n; i++) {
        d[i] = s[i];
    }
}

static inline size_t beam_cstr_len(const char *s) {
    size_t n = 0;
    while (s[n] != '\0') {
        n++;
    }
    return n;
}

static inline int beam_bytes_eq(const char *a, size_t alen, const char *b, size_t blen) {
    if (alen != blen) {
        return 0;
    }
    for (size_t i = 0; i < alen; i++) {
        if (a[i] != b[i]) {
            return 0;
        }
    }
    return 1;
}

/* ========================================================================= */
/* Public API                                                                */
/* ========================================================================= */

/* IFF parser & compact-term decoder (beam_iff.c). */
int beam_decode_operand(const uint8_t *buf, size_t len, size_t *pos, beam_operand_t *out);
int beam_iff_parse(const uint8_t *data, size_t len, beam_module_t *mod);
int beam_module_find_export(const beam_module_t *mod, const char *fun_name,
                            uint32_t arity, uint32_t *out_label);
int beam_module_find_atom(const beam_module_t *mod, const char *name, uint32_t *out_idx);

/* VM lifecycle & execution (beam_vm.c). */
void beam_vm_init(beam_vm_t *vm, beam_alloc_ops_t alloc, beam_cap_ops_t caps);
int beam_vm_set_max_proc_pages(beam_vm_t *vm, uint32_t max_pages);
void beam_vm_reset(beam_vm_t *vm);
int beam_vm_intern_atom(beam_vm_t *vm, const char *name, size_t len, uint32_t *out_id);
const char *beam_vm_atom_name(const beam_vm_t *vm, uint32_t atom_id, uint8_t *out_len);
int beam_vm_load_module(beam_vm_t *vm, const uint8_t *data, size_t len, uint32_t *out_mod_idx);
int beam_vm_find_module(const beam_vm_t *vm, const char *mod_name, uint32_t *out_mod_idx);
int beam_vm_spawn(beam_vm_t *vm, uint32_t mod_idx, const char *fun_name,
                  uint32_t arity, const beam_term_t *args, const beam_term_t *src_heap,
                  uint32_t src_heap_len, beam_term_t *out_pid);
int beam_vm_run(beam_vm_t *vm, uint32_t max_steps, beam_term_t root_pid,
                beam_term_t *out_reason, beam_term_t *out_result,
                beam_term_t *out_buf, uint32_t out_buf_words);
int beam_vm_copy_exit_reason(const beam_vm_t *vm, beam_term_t pid,
                             beam_term_t *out_reason, beam_term_t *out_buf,
                             uint32_t out_buf_words);

/* Helper to inspect a flattened term buffer (e.g. from beam_vm_run). */
int beam_buf_tuple_arity(const beam_term_t *buf, uint32_t buf_words,
                         beam_term_t t, uint32_t *out_arity);
int beam_buf_tuple_elem(const beam_term_t *buf, uint32_t buf_words,
                        beam_term_t t, uint32_t idx, beam_term_t *out_elem);
int beam_buf_list_hd(const beam_term_t *buf, uint32_t buf_words,
                     beam_term_t t, beam_term_t *out_hd);
int beam_buf_list_tl(const beam_term_t *buf, uint32_t buf_words,
                     beam_term_t t, beam_term_t *out_tl);
int beam_buf_bin_bytes(const beam_term_t *buf, uint32_t buf_words,
                       beam_term_t t, const uint8_t **out_bytes, uint32_t *out_len);
int beam_buf_map_size(const beam_term_t *buf, uint32_t buf_words,
                      beam_term_t t, uint32_t *out_size);
int beam_buf_map_get(const beam_term_t *buf, uint32_t buf_words,
                     beam_term_t map, beam_term_t key, beam_term_t *out_val);
int beam_term_cmp(const beam_vm_t *vm,
                  const beam_term_t *heap_a, uint32_t len_a, beam_term_t a,
                  const beam_term_t *heap_b, uint32_t len_b, beam_term_t b,
                  int *out_cmp);

#ifdef __cplusplus
}
#endif

#endif /* RBT_BEAM_H */
