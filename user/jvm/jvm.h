/* Capability-scoped freestanding JVM for rbt-os ring-3 sandboxes.
 *
 * Zero POSIX emulation, zero ambient filesystem/network/process authority,
 * zero libc dependency in core parser and VM.
 */
#ifndef RBT_JVM_H
#define RBT_JVM_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* Hard resource bounds (zero unbounded allocations). */
#define JVM_MAX_CLASS_SIZE      262144U
#define JVM_MAX_CP_COUNT        4096U
#define JVM_MAX_INTERFACES      64U
#define JVM_MAX_FIELDS          256U
#define JVM_MAX_METHODS         256U
#define JVM_MAX_EXC_TABLE       128U
#define JVM_MAX_CLASSES         96U
#define JVM_MAX_STACK_DEPTH     64U
#define JVM_MAX_LOCALS          64U
#define JVM_MAX_FRAMES          64U
#define JVM_MAX_OBJECTS         1024U
#define JVM_MAX_FREE_BLOCKS     1024U
#define JVM_PAYLOAD_ALIGN       8U
#define JVM_MAX_STATIC_FIELDS   64U
#define JVM_MAX_NAME_LEN        128U
#define JVM_SB_INIT_CAP         64U
#define JVM_MAX_STRINGBUILDER_CAP 4096U
#define JVM_DEFAULT_MAX_STEPS   1000000U

/* Status / error codes. */
typedef enum jvm_status {
    JVM_OK = 0,
    JVM_ERR_INVALID_ARG = -1,
    JVM_ERR_MAGIC = -2,
    JVM_ERR_VERSION = -3,
    JVM_ERR_TRUNCATED = -4,
    JVM_ERR_OVERFLOW = -5,
    JVM_ERR_BAD_CP_TAG = -6,
    JVM_ERR_BAD_CP_INDEX = -7,
    JVM_ERR_BAD_CLASS = -8,
    JVM_ERR_BAD_DESC = -9,
    JVM_ERR_OOM = -10,
    JVM_ERR_LIMIT = -11,
    JVM_ERR_NOT_FOUND = -12,
    JVM_ERR_UNSUPPORTED_OP = -13,
    JVM_ERR_STACK_OVERFLOW = -14,
    JVM_ERR_STACK_UNDERFLOW = -15,
    JVM_ERR_FRAME_OVERFLOW = -16,
    JVM_ERR_VERIFY = -17,
    JVM_ERR_UNCAUGHT_EX = -18,
    JVM_ERR_STEP_LIMIT = -19,
    JVM_ERR_ACCESS_DENIED = -20
} jvm_status_t;

/* Constant pool tags (JVMS §4.4). */
#define JVM_CP_EMPTY                0U
#define JVM_CP_UTF8                 1U
#define JVM_CP_INTEGER              3U
#define JVM_CP_FLOAT                4U
#define JVM_CP_LONG                 5U
#define JVM_CP_DOUBLE               6U
#define JVM_CP_CLASS                7U
#define JVM_CP_STRING               8U
#define JVM_CP_FIELDREF             9U
#define JVM_CP_METHODREF            10U
#define JVM_CP_INTERFACE_METHODREF  11U
#define JVM_CP_NAME_AND_TYPE        12U

/* Access flags (JVMS §4.1, §4.5, §4.6). */
#define JVM_ACC_PUBLIC      0x0001U
#define JVM_ACC_PRIVATE     0x0002U
#define JVM_ACC_PROTECTED   0x0004U
#define JVM_ACC_STATIC      0x0008U
#define JVM_ACC_FINAL       0x0010U
#define JVM_ACC_NATIVE      0x0100U
#define JVM_ACC_INTERFACE   0x0200U
#define JVM_ACC_ABSTRACT    0x0400U

/* newarray atype codes (JVMS §6.5 newarray). */
#define JVM_T_BOOLEAN       4U
#define JVM_T_CHAR          5U
#define JVM_T_BYTE          8U
#define JVM_T_SHORT         9U
#define JVM_T_INT           10U
#define JVM_T_LONG          11U

/* Caller-supplied bump arena (no hidden malloc). */
typedef struct jvm_arena {
    uint8_t *base;
    size_t cap;
    size_t used;
} jvm_arena_t;

void jvm_arena_init(jvm_arena_t *arena, void *buf, size_t cap);
void *jvm_arena_alloc(jvm_arena_t *arena, size_t size, size_t align);

/* Constant pool entry. Utf8 slices point directly into the immutable class buffer. */
typedef struct jvm_cp_entry {
    uint8_t tag;
    union {
        struct {
            const uint8_t *bytes;
            uint16_t len;
        } utf8;
        int32_t i32;
        int64_t i64;
        uint16_t index1; /* Class.name_index, String.string_index */
        struct {
            uint16_t first;  /* class_index or name_index */
            uint16_t second; /* name_and_type_index or descriptor_index */
        } pair;
    } u;
} jvm_cp_entry_t;

typedef struct jvm_field {
    uint16_t access_flags;
    uint16_t name_index;
    uint16_t desc_index;
    uint16_t slot;       /* instance field slot or static field slot */
    uint8_t is_static;
    uint8_t is_long;
} jvm_field_t;

typedef struct jvm_exc_entry {
    uint16_t start_pc;
    uint16_t end_pc;
    uint16_t handler_pc;
    uint16_t catch_type; /* 0 = catch-all */
} jvm_exc_entry_t;

typedef struct jvm_method {
    uint16_t access_flags;
    uint16_t name_index;
    uint16_t desc_index;
    uint8_t has_code;
    uint16_t max_stack;
    uint16_t max_locals;
    const uint8_t *code;
    uint32_t code_len;
    uint16_t exc_count;
    jvm_exc_entry_t *exc_table;
} jvm_method_t;

typedef struct jvm_class {
    const uint8_t *raw;
    size_t raw_len;
    uint16_t minor_version;
    uint16_t major_version;
    uint16_t cp_count;
    jvm_cp_entry_t *cp;
    uint16_t access_flags;
    uint16_t this_class;
    uint16_t super_class;
    uint16_t interfaces_count;
    uint16_t *interfaces;
    uint16_t fields_count;
    uint16_t instance_field_count;
    uint16_t static_field_count;
    jvm_field_t *fields;
    uint16_t methods_count;
    jvm_method_t *methods;
} jvm_class_t;

/* Runtime values. Object references are 1-based handles (0 == null). */
typedef enum jvm_val_kind {
    JVM_VAL_EMPTY = 0,
    JVM_VAL_INT = 1,
    JVM_VAL_LONG = 2,
    JVM_VAL_REF = 3,
    JVM_VAL_TOP = 4   /* second local slot of a category-2 long */
} jvm_val_kind_t;

typedef struct jvm_val {
    uint8_t kind;
    union {
        int32_t i;
        int64_t l;
        uint32_t ref;
    } v;
} jvm_val_t;

typedef enum jvm_obj_kind {
    JVM_OBJ_FREE = 0,
    JVM_OBJ_INSTANCE = 1,
    JVM_OBJ_INT_ARRAY = 2,
    JVM_OBJ_BYTE_ARRAY = 3,
    JVM_OBJ_STRING = 4,
    JVM_OBJ_REF_ARRAY = 5,
    JVM_OBJ_CLASS = 6,
    JVM_OBJ_STRINGBUILDER = 7,
    JVM_OBJ_CHAR_ARRAY = 8,
    JVM_OBJ_SHORT_ARRAY = 9,
    JVM_OBJ_LONG_ARRAY = 10,
    JVM_OBJ_BOXED = 11
} jvm_obj_kind_t;

typedef struct jvm_obj {
    uint8_t kind;
    uint8_t marked;
    uint8_t elem_atype; /* JVM_T_* for JVM_OBJ_BYTE_ARRAY and JVM_OBJ_BOXED */
    const jvm_class_t *cls;
    char builtin_class[JVM_MAX_NAME_LEN]; /* class name, or element type name for REF_ARRAY */
    uint32_t count; /* field count, array length, or string byte length */
    size_t payload_offset; /* byte offset in vm->arena (0 if payload_size == 0) */
    size_t payload_size;   /* allocated size in bytes (rounded to JVM_PAYLOAD_ALIGN) */
    union {
        jvm_val_t *fields;
        int32_t *ints;
        uint8_t *bytes;
        uint16_t *chars;
        int16_t *shorts;
        int64_t *longs;
        uint32_t *refs;
        int64_t boxed_val;
    } data;
} jvm_obj_t;

/* Bounded free-list block for variable-sized arena payload reclamation. */
typedef struct jvm_free_block {
    size_t offset;
    size_t size;
} jvm_free_block_t;

typedef struct jvm_frame {
    const jvm_class_t *cls;
    const jvm_method_t *method;
    uint32_t pc;
    uint32_t fault_pc;
    uint32_t sp;
    uint32_t max_stack;
    uint32_t max_locals;
    jvm_val_t locals[JVM_MAX_LOCALS];
    jvm_val_t stack[JVM_MAX_STACK_DEPTH];
} jvm_frame_t;

/* Capability-scoped Packages/1 .class reader callback (zero ambient paths).
 * Return 0 on success with (*out_bytes, *out_len) set to immutable .class bytes,
 * JVM_ERR_ACCESS_DENIED if the capability is revoked/invalid, or non-zero
 * (e.g. -1 / JVM_ERR_NOT_FOUND) if the 128-bit content hash is unknown.
 */
typedef int (*jvm_pkg_read_fn)(
    void *ctx,
    uint64_t pkg_cap,
    uint64_t hash_hi,
    uint64_t hash_lo,
    const uint8_t **out_bytes,
    size_t *out_len);

/* PAL-compatible Packages/1 asset-reader adapter for jvm_load_class_from_cap.
 * Wraps explicit open/read/close capability callbacks with bounded chunked
 * reads, EOF/overflow validation, and guaranteed handle close on every exit path.
 * Zero ambient paths, zero hidden malloc.
 */
typedef struct jvm_pkg_asset_adapter {
    void *io_ctx;
    uint8_t *buf;
    size_t buf_cap;
    size_t chunk_size; /* 0 defaults to total asset size (bounded to INT64_MAX) */
    int (*get_errno)(void *io_ctx);
    int64_t (*open_asset)(
        void *io_ctx,
        uint64_t pkg_cap,
        uint64_t hash_hi,
        uint64_t hash_lo,
        uint64_t *out_size);
    int64_t (*read_asset)(
        void *io_ctx,
        int64_t asset_handle,
        uint64_t offset,
        void *dst,
        size_t len);
    int (*close_asset)(void *io_ctx, int64_t asset_handle);
    int last_err;       /* captured errno from failed open/read (0 on success) */
    int close_err;      /* captured errno if close_asset returned non-zero */
    uint64_t last_size; /* declared asset size from last successful open_asset */
} jvm_pkg_asset_adapter_t;

/* jvm_pkg_read_fn implementation taking a `jvm_pkg_asset_adapter_t *` as ctx. */
int jvm_pkg_read_via_asset_api(
    void *ctx,
    uint64_t pkg_cap,
    uint64_t hash_hi,
    uint64_t hash_lo,
    const uint8_t **out_bytes,
    size_t *out_len);

/* Capability-scoped VfsScope & Log rights & bounds (matching rbt_pal.h & pal_probe.fs ABI). */
#define JVM_VFS_RIGHT_READ        (1U << 0)
#define JVM_VFS_RIGHT_WRITE       (1U << 1)
#define JVM_VFS_NAME_MAX          56U
#define JVM_VFS_MAX_LIST_ENTRIES  32U
#define JVM_VFS_MAX_PATH_LEN      256U
#define JVM_VFS_MAX_IO_LEN        65536U
#define JVM_LOG_MAX_LEN           256U

/* PAL-compatible positive errno codes returned by vfs_last_err / pkg callbacks. */
#define JVM_PAL_OK                0
#define JVM_PAL_EPERM             1
#define JVM_PAL_ENOENT            2
#define JVM_PAL_ENOMEM            12
#define JVM_PAL_EACCES            13
#define JVM_PAL_EINVAL            22
#define JVM_PAL_ENOSYS            38
#define JVM_PAL_EREVOKED          130

typedef struct jvm_vfs_stat {
    uint32_t is_dir;
    uint32_t reserved;
    int64_t  size;
} jvm_vfs_stat_t;

typedef struct jvm_vfs_dirent {
    uint32_t is_dir;
    uint32_t name_len;
    int64_t  size;
    char     name[64];
} jvm_vfs_dirent_t;

/* Explicit capability callbacks for rbt.cap.* natives.
 * If allow_* is 0 or the callback is NULL, calls throw SecurityException.
 */
typedef struct jvm_caps {
    void *ctx;
    uint64_t pkg_cap;
    uint64_t log_cap;
    uint64_t vfs_cap;
    uint8_t allow_clock;
    uint8_t allow_random;
    uint8_t allow_pkg;
    uint8_t allow_log;
    uint8_t allow_vfs;
    int (*clock_now_ns)(void *ctx, uint64_t *out_ns);
    int (*get_random)(void *ctx, uint8_t *buf, size_t len);
    int64_t (*pkg_open_asset)(
        void *ctx,
        uint64_t pkg_cap,
        uint64_t hash_hi,
        uint64_t hash_lo,
        uint64_t *out_size);
    int64_t (*pkg_read_asset)(
        void *ctx,
        int64_t asset_handle,
        uint64_t offset,
        void *dst,
        size_t len);
    int (*pkg_close_asset)(void *ctx, int64_t asset_handle);
    jvm_pkg_read_fn pkg_read_class;
    int64_t (*write_log)(
        void *ctx,
        uint64_t log_cap,
        const void *buf,
        size_t len);
    int (*vfs_last_err)(void *ctx);
    int64_t (*vfs_open)(
        void *ctx,
        uint64_t vfs_cap,
        const char *rel_path,
        size_t path_len,
        uint32_t open_rights);
    int64_t (*vfs_read)(
        void *ctx,
        uint64_t vfs_cap,
        int64_t fd,
        uint64_t offset,
        void *dst,
        size_t len);
    int64_t (*vfs_write)(
        void *ctx,
        uint64_t vfs_cap,
        int64_t fd,
        uint64_t offset,
        const void *src,
        size_t len);
    int (*vfs_stat)(
        void *ctx,
        uint64_t vfs_cap,
        const char *rel_path,
        size_t path_len,
        jvm_vfs_stat_t *out_stat);
    int (*vfs_mkdir)(
        void *ctx,
        uint64_t vfs_cap,
        const char *rel_path,
        size_t path_len);
    int64_t (*vfs_list)(
        void *ctx,
        uint64_t vfs_cap,
        const char *rel_path,
        size_t path_len,
        jvm_vfs_dirent_t *out_entries,
        size_t max_entries,
        uint64_t *out_total);
    int (*vfs_rename)(
        void *ctx,
        uint64_t vfs_cap,
        const char *old_rel_path,
        size_t old_path_len,
        const char *new_rel_path,
        size_t new_path_len);
    int (*vfs_truncate)(
        void *ctx,
        uint64_t vfs_cap,
        int64_t fd,
        uint64_t new_size);
    int (*vfs_close)(
        void *ctx,
        uint64_t vfs_cap,
        int64_t fd);
    int (*vfs_unlink)(
        void *ctx,
        uint64_t vfs_cap,
        const char *rel_path,
        size_t path_len);
    int (*vfs_revoke)(
        void *ctx,
        uint64_t vfs_cap);
} jvm_caps_t;

typedef struct jvm_static_store {
    const jvm_class_t *cls;
    jvm_val_t values[JVM_MAX_STATIC_FIELDS];
} jvm_static_store_t;

typedef struct jvm_vm {
    jvm_arena_t arena;
    jvm_caps_t caps;
    uint32_t class_count;
    const jvm_class_t *classes[JVM_MAX_CLASSES];
    jvm_static_store_t statics[JVM_MAX_CLASSES];
    jvm_obj_t objs[JVM_MAX_OBJECTS]; /* slot i maps to handle i+1; handle 0 is null */
    uint32_t objs_used;
    jvm_free_block_t free_list[JVM_MAX_FREE_BLOCKS]; /* sorted by offset, coalesced */
    uint32_t free_count;
    uint64_t bytes_allocated;
    uint64_t bytes_reclaimed;
    uint32_t gc_runs;
    uint32_t frame_count;
    jvm_frame_t frames[JVM_MAX_FRAMES];
    uint32_t max_steps;
    uint32_t steps_executed;
    uint32_t pending_ex;
    char last_exception[JVM_MAX_NAME_LEN];
    uint64_t last_asset_size;
    jvm_vfs_dirent_t vfs_list_buf[JVM_VFS_MAX_LIST_ENTRIES];
} jvm_vm_t;

/* Freestanding-safe byte/string helpers (used by parser, VM, and tests). */
void *jvm_memcpy(void *dst, const void *src, size_t n);
void *jvm_memset(void *dst, int c, size_t n);
int jvm_memcmp(const void *a, const void *b, size_t n);
size_t jvm_strlen(const char *s);
int jvm_slice_eq_cstr(const uint8_t *s, size_t len, const char *cstr);
int jvm_slice_eq(const uint8_t *a, size_t alen, const uint8_t *b, size_t blen);
int jvm_slice_starts_with(const uint8_t *s, size_t len, const char *prefix);
void jvm_copy_slice_cstr(char *dst, size_t dst_cap, const uint8_t *src, size_t src_len);

/* Class parser API. */
jvm_status_t jvm_class_parse(
    jvm_arena_t *arena,
    const uint8_t *data,
    size_t len,
    jvm_class_t *out);

int jvm_cp_utf8(
    const jvm_class_t *cls,
    uint16_t index,
    const uint8_t **out_bytes,
    uint16_t *out_len);

int jvm_cp_class_name(
    const jvm_class_t *cls,
    uint16_t class_index,
    const uint8_t **out_bytes,
    uint16_t *out_len);

const jvm_method_t *jvm_find_method(
    const jvm_class_t *cls,
    const uint8_t *name,
    size_t name_len,
    const uint8_t *desc,
    size_t desc_len);

const jvm_field_t *jvm_find_field(
    const jvm_class_t *cls,
    const uint8_t *name,
    size_t name_len,
    const uint8_t *desc,
    size_t desc_len);

/* Return-type codes for descriptor parsing. */
#define JVM_RET_VOID    0
#define JVM_RET_INT     1
#define JVM_RET_LONG    2
#define JVM_RET_REF     3

int jvm_validate_field_desc(const uint8_t *desc, uint16_t len);

int jvm_parse_method_desc(
    const uint8_t *desc,
    size_t desc_len,
    uint32_t *out_arg_slots,
    uint32_t *out_arg_count,
    int *out_ret_kind);

/* Ambient authority denial policy. */
int jvm_is_denied_ambient_class(const uint8_t *name, size_t len);

/* VM lifecycle & execution API. */
jvm_status_t jvm_vm_init(jvm_vm_t *vm, void *arena_buf, size_t arena_cap, const jvm_caps_t *caps);
jvm_status_t jvm_vm_add_class(jvm_vm_t *vm, const jvm_class_t *cls);
/* Load, validate, and register a .class file via an explicit Packages/1
 * capability handle and 128-bit content hash (zero ambient filesystem paths).
 * Class bytes and metadata are copied into vm->arena; on failure, arena usage
 * is rolled back. If out_cls is non-NULL, it receives a copy of the parsed class.
 * If read_fn is NULL, falls back to vm->caps.pkg_read_class (with vm->caps.ctx
 * when read_ctx is NULL).
 */
jvm_status_t jvm_load_class_from_cap(
    jvm_vm_t *vm,
    uint64_t pkg_cap,
    uint64_t hash_hi,
    uint64_t hash_lo,
    jvm_pkg_read_fn read_fn,
    void *read_ctx,
    jvm_class_t *out_cls);
const jvm_class_t *jvm_vm_find_class(const jvm_vm_t *vm, const uint8_t *name, size_t name_len);
const jvm_class_t *jvm_vm_find_class_cstr(const jvm_vm_t *vm, const char *name);

/* Run a static method by class/method/descriptor names. */
jvm_status_t jvm_vm_invoke_static(
    jvm_vm_t *vm,
    const char *class_name,
    const char *method_name,
    const char *desc,
    const jvm_val_t *args,
    uint32_t arg_count,
    jvm_val_t *out_ret);

/* Mark-sweep unreachable object slots. Returns number of reclaimed slots. */
uint32_t jvm_vm_gc(jvm_vm_t *vm);

#ifdef __cplusplus
}
#endif

#endif /* RBT_JVM_H */
