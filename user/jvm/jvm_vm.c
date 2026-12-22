/* Stack-based freestanding JVM bytecode interpreter for rbt-os ring-3.
 *
 * Security model:
 *   - Explicit capability dispatch only (`rbt/cap/Clock`, `rbt/cap/Random`, `rbt/cap/Pkg`, `rbt/cap/Log`, `rbt/cap/Vfs`).
 *   - Zero ambient authority: java.io.*, java.net.*, java.nio.file.*,
 *     java.lang.Runtime, java.lang.ProcessBuilder, java.lang.System,
 *     java.lang.Thread strictly throw java.lang.SecurityException.
 *   - Bounded operand stacks, locals, call frames, step budget, and arena heap
 *     with mark-sweep object-slot reclamation.
 */
#include "jvm.h"

/* Standard JVM opcodes used by this interpreter (JVMS §6.5). */
enum {
    OP_NOP            = 0x00,
    OP_ACONST_NULL    = 0x01,
    OP_ICONST_M1      = 0x02,
    OP_ICONST_0       = 0x03,
    OP_ICONST_1       = 0x04,
    OP_ICONST_2       = 0x05,
    OP_ICONST_3       = 0x06,
    OP_ICONST_4       = 0x07,
    OP_ICONST_5       = 0x08,
    OP_LCONST_0       = 0x09,
    OP_LCONST_1       = 0x0A,
    OP_BIPUSH         = 0x10,
    OP_SIPUSH         = 0x11,
    OP_LDC            = 0x12,
    OP_LDC_W          = 0x13,
    OP_LDC2_W         = 0x14,
    OP_ILOAD          = 0x15,
    OP_LLOAD          = 0x16,
    OP_ALOAD          = 0x19,
    OP_ILOAD_0        = 0x1A,
    OP_ILOAD_1        = 0x1B,
    OP_ILOAD_2        = 0x1C,
    OP_ILOAD_3        = 0x1D,
    OP_LLOAD_0        = 0x1E,
    OP_LLOAD_1        = 0x1F,
    OP_LLOAD_2        = 0x20,
    OP_LLOAD_3        = 0x21,
    OP_ALOAD_0        = 0x2A,
    OP_ALOAD_1        = 0x2B,
    OP_ALOAD_2        = 0x2C,
    OP_ALOAD_3        = 0x2D,
    OP_IALOAD         = 0x2E,
    OP_LALOAD         = 0x2F,
    OP_AALOAD         = 0x32,
    OP_BALOAD         = 0x33,
    OP_CALOAD         = 0x34,
    OP_SALOAD         = 0x35,
    OP_ISTORE         = 0x36,
    OP_LSTORE         = 0x37,
    OP_ASTORE         = 0x3A,
    OP_ISTORE_0       = 0x3B,
    OP_ISTORE_1       = 0x3C,
    OP_ISTORE_2       = 0x3D,
    OP_ISTORE_3       = 0x3E,
    OP_LSTORE_0       = 0x3F,
    OP_LSTORE_1       = 0x40,
    OP_LSTORE_2       = 0x41,
    OP_LSTORE_3       = 0x42,
    OP_ASTORE_0       = 0x4B,
    OP_ASTORE_1       = 0x4C,
    OP_ASTORE_2       = 0x4D,
    OP_ASTORE_3       = 0x4E,
    OP_IASTORE        = 0x4F,
    OP_LASTORE        = 0x50,
    OP_AASTORE        = 0x53,
    OP_BASTORE        = 0x54,
    OP_CASTORE        = 0x55,
    OP_SASTORE        = 0x56,
    OP_POP            = 0x57,
    OP_POP2           = 0x58,
    OP_DUP            = 0x59,
    OP_DUP_X1         = 0x5A,
    OP_DUP_X2         = 0x5B,
    OP_DUP2           = 0x5C,
    OP_SWAP           = 0x5F,
    OP_IADD           = 0x60,
    OP_LADD           = 0x61,
    OP_ISUB           = 0x64,
    OP_LSUB           = 0x65,
    OP_IMUL           = 0x68,
    OP_LMUL           = 0x69,
    OP_IDIV           = 0x6C,
    OP_LDIV           = 0x6D,
    OP_IREM           = 0x70,
    OP_LREM           = 0x71,
    OP_INEG           = 0x74,
    OP_LNEG           = 0x75,
    OP_ISHL           = 0x78,
    OP_LSHL           = 0x79,
    OP_ISHR           = 0x7A,
    OP_LSHR           = 0x7B,
    OP_IUSHR          = 0x7C,
    OP_LUSHR          = 0x7D,
    OP_IAND           = 0x7E,
    OP_LAND           = 0x7F,
    OP_IOR            = 0x80,
    OP_LOR            = 0x81,
    OP_IXOR           = 0x82,
    OP_LXOR           = 0x83,
    OP_IINC           = 0x84,
    OP_I2L            = 0x85,
    OP_L2I            = 0x88,
    OP_I2B            = 0x91,
    OP_I2C            = 0x92,
    OP_I2S            = 0x93,
    OP_LCMP           = 0x94,
    OP_IFEQ           = 0x99,
    OP_IFNE           = 0x9A,
    OP_IFLT           = 0x9B,
    OP_IFGE           = 0x9C,
    OP_IFGT           = 0x9D,
    OP_IFLE           = 0x9E,
    OP_IF_ICMPEQ      = 0x9F,
    OP_IF_ICMPNE      = 0xA0,
    OP_IF_ICMPLT      = 0xA1,
    OP_IF_ICMPGE      = 0xA2,
    OP_IF_ICMPGT      = 0xA3,
    OP_IF_ICMPLE      = 0xA4,
    OP_IF_ACMPEQ      = 0xA5,
    OP_IF_ACMPNE      = 0xA6,
    OP_GOTO           = 0xA7,
    OP_TABLESWITCH    = 0xAA,
    OP_LOOKUPSWITCH   = 0xAB,
    OP_IRETURN        = 0xAC,
    OP_LRETURN        = 0xAD,
    OP_ARETURN        = 0xB0,
    OP_RETURN         = 0xB1,
    OP_GETSTATIC      = 0xB2,
    OP_PUTSTATIC      = 0xB3,
    OP_GETFIELD       = 0xB4,
    OP_PUTFIELD       = 0xB5,
    OP_INVOKEVIRTUAL  = 0xB6,
    OP_INVOKESPECIAL  = 0xB7,
    OP_INVOKESTATIC   = 0xB8,
    OP_INVOKEINTERFACE = 0xB9,
    OP_NEW            = 0xBB,
    OP_NEWARRAY       = 0xBC,
    OP_ANEWARRAY      = 0xBD,
    OP_ARRAYLENGTH    = 0xBE,
    OP_ATHROW         = 0xBF,
    OP_CHECKCAST      = 0xC0,
    OP_INSTANCEOF     = 0xC1,
    OP_WIDE           = 0xC4,
    OP_MULTIANEWARRAY = 0xC5,
    OP_IFNULL         = 0xC6,
    OP_IFNONNULL      = 0xC7
};

/* Explicit ambient authority denial list. */
int jvm_is_denied_ambient_class(const uint8_t *name, size_t len) {
    if (jvm_slice_starts_with(name, len, "java/io/") ||
        jvm_slice_starts_with(name, len, "java/net/") ||
        jvm_slice_starts_with(name, len, "java/nio/file/") ||
        jvm_slice_eq_cstr(name, len, "java/lang/Runtime") ||
        jvm_slice_eq_cstr(name, len, "java/lang/ProcessBuilder") ||
        jvm_slice_eq_cstr(name, len, "java/lang/System") ||
        jvm_slice_eq_cstr(name, len, "java/lang/Thread")) {
        return 1;
    }
    return 0;
}

static int is_denied_ambient_type(const uint8_t *name, size_t len) {
    while (len > 0U && name[0] == '[') {
        name++;
        len--;
    }
    if (len >= 2U && name[0] == 'L' && name[len - 1U] == ';') {
        name++;
        len -= 2U;
    }
    return jvm_is_denied_ambient_class(name, len);
}

static int is_known_builtin_exc_class(const uint8_t *cls, size_t cls_len) {
    return jvm_slice_eq_cstr(cls, cls_len, "java/lang/Throwable") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/Error") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/LinkageError") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/IncompatibleClassChangeError") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/AbstractMethodError") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/OutOfMemoryError") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/Exception") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/RuntimeException") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/SecurityException") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/NullPointerException") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/ArithmeticException") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/IndexOutOfBoundsException") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/ArrayIndexOutOfBoundsException") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/StringIndexOutOfBoundsException") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/NegativeArraySizeException") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/IllegalArgumentException") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/NumberFormatException") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/ClassCastException") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/ArrayStoreException");
}

static int is_known_builtin_class(const uint8_t *cls, size_t cls_len) {
    return jvm_slice_eq_cstr(cls, cls_len, "java/lang/Object") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/CharSequence") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/Comparable") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/String") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/StringBuilder") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/Class") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/Number") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/Boolean") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/Byte") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/Short") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/Character") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/Integer") ||
           jvm_slice_eq_cstr(cls, cls_len, "java/lang/Long") ||
           is_known_builtin_exc_class(cls, cls_len);
}

static int is_builtin_object_or_throwable_init(const uint8_t *cls, size_t cls_len,
                                               const uint8_t *name, size_t name_len) {
    if (!jvm_slice_eq_cstr(name, name_len, "<init>")) {
        return 0;
    }
    return jvm_slice_eq_cstr(cls, cls_len, "java/lang/Object") ||
           is_known_builtin_exc_class(cls, cls_len);
}

static jvm_val_t val_int(int32_t x) {
    jvm_val_t r;
    r.kind = JVM_VAL_INT;
    r.v.i = x;
    return r;
}

static jvm_val_t val_long(int64_t x) {
    jvm_val_t r;
    r.kind = JVM_VAL_LONG;
    r.v.l = x;
    return r;
}

static jvm_val_t val_ref(uint32_t ref) {
    jvm_val_t r;
    r.kind = JVM_VAL_REF;
    r.v.ref = ref;
    return r;
}

jvm_status_t jvm_vm_init(jvm_vm_t *vm, void *arena_buf, size_t arena_cap, const jvm_caps_t *caps) {
    if (vm == NULL || arena_buf == NULL || arena_cap == 0U) {
        return JVM_ERR_INVALID_ARG;
    }
    jvm_memset(vm, 0, sizeof(*vm));
    jvm_arena_init(&vm->arena, arena_buf, arena_cap);
    if (caps != NULL) {
        vm->caps = *caps;
    }
    vm->max_steps = JVM_DEFAULT_MAX_STEPS;
    return JVM_OK;
}

jvm_status_t jvm_vm_add_class(jvm_vm_t *vm, const jvm_class_t *cls) {
    if (vm == NULL || cls == NULL) {
        return JVM_ERR_INVALID_ARG;
    }
    if (vm->class_count >= JVM_MAX_CLASSES) {
        return JVM_ERR_LIMIT;
    }
    const uint8_t *cname = NULL;
    uint16_t cname_len = 0;
    if (!jvm_cp_class_name(cls, cls->this_class, &cname, &cname_len)) {
        return JVM_ERR_BAD_CP_INDEX;
    }
    if (jvm_vm_find_class(vm, cname, cname_len) != NULL) {
        return JVM_ERR_BAD_CLASS;
    }
    uint32_t idx = vm->class_count++;
    vm->classes[idx] = cls;
    vm->statics[idx].cls = cls;
    jvm_memset(vm->statics[idx].values, 0, sizeof(vm->statics[idx].values));
    return JVM_OK;
}

int jvm_pkg_read_via_asset_api(
    void *ctx,
    uint64_t pkg_cap,
    uint64_t hash_hi,
    uint64_t hash_lo,
    const uint8_t **out_bytes,
    size_t *out_len)
{
    if (ctx == NULL || out_bytes == NULL || out_len == NULL) {
        return JVM_ERR_INVALID_ARG;
    }
    *out_bytes = NULL;
    *out_len = 0U;

    jvm_pkg_asset_adapter_t *ad = (jvm_pkg_asset_adapter_t *)ctx;
    ad->last_err = 0;
    ad->close_err = 0;
    ad->last_size = 0U;

    if (ad->buf == NULL || ad->buf_cap == 0U ||
        ad->open_asset == NULL || ad->read_asset == NULL || ad->close_asset == NULL) {
        return JVM_ERR_INVALID_ARG;
    }
    if (pkg_cap == 0ULL) {
        return JVM_ERR_ACCESS_DENIED;
    }

    uint64_t asset_size = 0ULL;
    int64_t handle = ad->open_asset(ad->io_ctx, pkg_cap, hash_hi, hash_lo, &asset_size);
    if (handle <= 0) {
        if (ad->get_errno != NULL) {
            ad->last_err = ad->get_errno(ad->io_ctx);
        } else if (handle < 0) {
            ad->last_err = (int)(-handle);
        } else {
            ad->last_err = -1;
        }
        return JVM_ERR_NOT_FOUND;
    }

    ad->last_size = asset_size;
    int rc = JVM_OK;

    if (asset_size == 0ULL) {
        rc = JVM_ERR_TRUNCATED;
        goto cleanup;
    }
    if (asset_size > (uint64_t)JVM_MAX_CLASS_SIZE ||
        asset_size > (uint64_t)ad->buf_cap ||
        asset_size > (uint64_t)INT64_MAX) {
        rc = JVM_ERR_LIMIT;
        goto cleanup;
    }

    size_t total = (size_t)asset_size;
    size_t chunk_cap = ad->chunk_size;
    if (chunk_cap == 0U || chunk_cap > total) {
        chunk_cap = total;
    }
    if (chunk_cap > (size_t)INT64_MAX) {
        chunk_cap = (size_t)INT64_MAX;
    }

    size_t offset = 0U;
    while (offset < total) {
        size_t rem = total - offset;
        size_t want = (rem < chunk_cap) ? rem : chunk_cap;
        int64_t n = ad->read_asset(
            ad->io_ctx,
            handle,
            (uint64_t)offset,
            ad->buf + offset,
            want);
        if (n < 0) {
            if (ad->get_errno != NULL) {
                ad->last_err = ad->get_errno(ad->io_ctx);
            } else {
                ad->last_err = (int)(-n);
            }
            rc = JVM_ERR_NOT_FOUND;
            goto cleanup;
        }
        if (n == 0) {
            /* Unexpected early EOF before declared asset_size. */
            rc = JVM_ERR_TRUNCATED;
            goto cleanup;
        }
        if ((uint64_t)n > (uint64_t)want) {
            rc = JVM_ERR_OVERFLOW;
            goto cleanup;
        }
        if (offset > SIZE_MAX - (size_t)n) {
            rc = JVM_ERR_OVERFLOW;
            goto cleanup;
        }
        offset += (size_t)n;
    }

    /* Probe EOF at offset == total (must return 0; > 0 indicates size mismatch). */
    uint8_t eof_probe = 0U;
    int64_t eof_n = ad->read_asset(ad->io_ctx, handle, (uint64_t)offset, &eof_probe, 1U);
    if (eof_n < 0) {
        if (ad->get_errno != NULL) {
            ad->last_err = ad->get_errno(ad->io_ctx);
        } else {
            ad->last_err = (int)(-eof_n);
        }
        rc = JVM_ERR_NOT_FOUND;
        goto cleanup;
    }
    if (eof_n > 0) {
        rc = JVM_ERR_OVERFLOW;
        goto cleanup;
    }

    *out_bytes = ad->buf;
    *out_len = total;

cleanup:
    if (ad->close_asset(ad->io_ctx, handle) != 0) {
        if (ad->get_errno != NULL) {
            ad->close_err = ad->get_errno(ad->io_ctx);
        } else {
            ad->close_err = -1;
        }
        if (rc == JVM_OK) {
            *out_bytes = NULL;
            *out_len = 0U;
            rc = JVM_ERR_NOT_FOUND;
        }
    }
    return rc;
}

jvm_status_t jvm_load_class_from_cap(
    jvm_vm_t *vm,
    uint64_t pkg_cap,
    uint64_t hash_hi,
    uint64_t hash_lo,
    jvm_pkg_read_fn read_fn,
    void *read_ctx,
    jvm_class_t *out_cls)
{
    if (vm == NULL) {
        return JVM_ERR_INVALID_ARG;
    }
    if (!vm->caps.allow_pkg || pkg_cap == 0ULL || pkg_cap != vm->caps.pkg_cap) {
        jvm_copy_slice_cstr(vm->last_exception, sizeof(vm->last_exception),
                            (const uint8_t *)"java/lang/SecurityException", 27U);
        return JVM_ERR_ACCESS_DENIED;
    }
    jvm_pkg_read_fn fn = (read_fn != NULL) ? read_fn : vm->caps.pkg_read_class;
    void *ctx = (read_fn != NULL) ? read_ctx : ((read_ctx != NULL) ? read_ctx : vm->caps.ctx);
    if (fn == NULL) {
        jvm_copy_slice_cstr(vm->last_exception, sizeof(vm->last_exception),
                            (const uint8_t *)"java/lang/SecurityException", 27U);
        return JVM_ERR_ACCESS_DENIED;
    }

    const uint8_t *raw = NULL;
    size_t raw_len = 0U;
    int cb_rc = fn(ctx, pkg_cap, hash_hi, hash_lo, &raw, &raw_len);
    if (cb_rc != 0) {
        if (cb_rc == JVM_ERR_ACCESS_DENIED) {
            jvm_copy_slice_cstr(vm->last_exception, sizeof(vm->last_exception),
                                (const uint8_t *)"java/lang/SecurityException", 27U);
            return JVM_ERR_ACCESS_DENIED;
        }
        if (cb_rc == JVM_ERR_INVALID_ARG ||
            cb_rc == JVM_ERR_TRUNCATED ||
            cb_rc == JVM_ERR_OVERFLOW ||
            cb_rc == JVM_ERR_OOM ||
            cb_rc == JVM_ERR_LIMIT ||
            cb_rc == JVM_ERR_UNSUPPORTED_OP) {
            return (jvm_status_t)cb_rc;
        }
        return JVM_ERR_NOT_FOUND;
    }
    if (raw == NULL || raw_len == 0U) {
        return JVM_ERR_TRUNCATED;
    }
    if (raw_len > JVM_MAX_CLASS_SIZE) {
        return JVM_ERR_LIMIT;
    }
    if (vm->class_count >= JVM_MAX_CLASSES) {
        return JVM_ERR_LIMIT;
    }

    /* Copy class bytes and jvm_class_t metadata into vm->arena so loaded classes
     * do not depend on temporary callback buffers or caller stack frames.
     * Note: jvm_arena_alloc bytes are never added to object payload free_list. */
    size_t saved_used = vm->arena.used;
    jvm_class_t *stored = (jvm_class_t *)jvm_arena_alloc(
        &vm->arena, sizeof(jvm_class_t), _Alignof(jvm_class_t));
    if (stored == NULL) {
        vm->arena.used = saved_used;
        return JVM_ERR_OOM;
    }
    uint8_t *copy = (uint8_t *)jvm_arena_alloc(&vm->arena, raw_len, 1U);
    if (copy == NULL) {
        vm->arena.used = saved_used;
        return JVM_ERR_OOM;
    }
    jvm_memcpy(copy, raw, raw_len);

    jvm_status_t rc = jvm_class_parse(&vm->arena, copy, raw_len, stored);
    if (rc != JVM_OK) {
        vm->arena.used = saved_used;
        return rc;
    }
    const uint8_t *cname = NULL;
    uint16_t clen = 0U;
    if (!jvm_cp_class_name(stored, stored->this_class, &cname, &clen)) {
        vm->arena.used = saved_used;
        return JVM_ERR_BAD_CP_INDEX;
    }
    if (jvm_is_denied_ambient_class(cname, clen)) {
        vm->arena.used = saved_used;
        jvm_copy_slice_cstr(vm->last_exception, sizeof(vm->last_exception),
                            (const uint8_t *)"java/lang/SecurityException", 27U);
        return JVM_ERR_ACCESS_DENIED;
    }
    rc = jvm_vm_add_class(vm, stored);
    if (rc != JVM_OK) {
        vm->arena.used = saved_used;
        return rc;
    }
    if (out_cls != NULL) {
        *out_cls = *stored;
    }
    return JVM_OK;
}

const jvm_class_t *jvm_vm_find_class(const jvm_vm_t *vm, const uint8_t *name, size_t name_len) {
    if (vm == NULL || name == NULL) {
        return NULL;
    }
    for (uint32_t i = 0; i < vm->class_count; i++) {
        const jvm_class_t *cls = vm->classes[i];
        const uint8_t *cname = NULL;
        uint16_t clen = 0;
        if (jvm_cp_class_name(cls, cls->this_class, &cname, &clen) &&
            jvm_slice_eq(cname, clen, name, name_len)) {
            return cls;
        }
    }
    return NULL;
}

const jvm_class_t *jvm_vm_find_class_cstr(const jvm_vm_t *vm, const char *name) {
    return jvm_vm_find_class(vm, (const uint8_t *)name, jvm_strlen(name));
}

static jvm_static_store_t *find_static_store(jvm_vm_t *vm, const jvm_class_t *cls) {
    for (uint32_t i = 0; i < vm->class_count; i++) {
        if (vm->statics[i].cls == cls) {
            return &vm->statics[i];
        }
    }
    return NULL;
}

static const jvm_class_t *get_super_class(const jvm_vm_t *vm, const jvm_class_t *cls) {
    if (cls == NULL || cls->super_class == 0U) {
        return NULL;
    }
    const uint8_t *sname = NULL;
    uint16_t slen = 0;
    if (!jvm_cp_class_name(cls, cls->super_class, &sname, &slen)) {
        return NULL;
    }
    return jvm_vm_find_class(vm, sname, slen);
}

/* Compute total instance field count across inheritance hierarchy (bounded depth). */
static uint32_t total_instance_fields(const jvm_vm_t *vm, const jvm_class_t *cls) {
    uint32_t total = 0U;
    uint32_t guard = 0U;
    while (cls != NULL && guard++ < JVM_MAX_CLASSES) {
        total += cls->instance_field_count;
        cls = get_super_class(vm, cls);
    }
    return total;
}

static const jvm_field_t *resolve_instance_field(
    const jvm_vm_t *vm,
    const jvm_class_t *cls,
    const uint8_t *name,
    size_t name_len,
    const uint8_t *desc,
    size_t desc_len,
    uint32_t *out_flat_slot)
{
    uint32_t guard = 0U;
    const jvm_class_t *cur = cls;
    while (cur != NULL && guard++ < JVM_MAX_CLASSES) {
        const jvm_field_t *f = jvm_find_field(cur, name, name_len, desc, desc_len);
        if (f != NULL && !f->is_static) {
            uint32_t base_offset = 0U;
            const jvm_class_t *anc = get_super_class(vm, cur);
            uint32_t aguard = 0U;
            while (anc != NULL && aguard++ < JVM_MAX_CLASSES) {
                base_offset += anc->instance_field_count;
                anc = get_super_class(vm, anc);
            }
            if (out_flat_slot != NULL) {
                *out_flat_slot = base_offset + f->slot;
            }
            return f;
        }
        cur = get_super_class(vm, cur);
    }
    return NULL;
}

static const jvm_field_t *resolve_static_field(
    const jvm_vm_t *vm,
    const jvm_class_t *cls,
    const uint8_t *name,
    size_t name_len,
    const uint8_t *desc,
    size_t desc_len,
    const jvm_class_t **out_owner)
{
    uint32_t guard = 0U;
    const jvm_class_t *cur = cls;
    while (cur != NULL && guard++ < JVM_MAX_CLASSES) {
        const jvm_field_t *f = jvm_find_field(cur, name, name_len, desc, desc_len);
        if (f != NULL && f->is_static) {
            if (out_owner != NULL) {
                *out_owner = cur;
            }
            return f;
        }
        cur = get_super_class(vm, cur);
    }
    return NULL;
}

static const jvm_method_t *resolve_method_chain(
    const jvm_vm_t *vm,
    const jvm_class_t *cls,
    const uint8_t *name,
    size_t name_len,
    const uint8_t *desc,
    size_t desc_len,
    const jvm_class_t **out_owner)
{
    uint32_t guard = 0U;
    const jvm_class_t *cur = cls;
    while (cur != NULL && guard++ < JVM_MAX_CLASSES) {
        const jvm_method_t *m = jvm_find_method(cur, name, name_len, desc, desc_len);
        if (m != NULL) {
            if (out_owner != NULL) {
                *out_owner = cur;
            }
            return m;
        }
        cur = get_super_class(vm, cur);
    }
    return NULL;
}

static const jvm_method_t *resolve_interface_method_hierarchy(
    const jvm_vm_t *vm,
    const jvm_class_t *cls,
    const uint8_t *name,
    size_t name_len,
    const uint8_t *desc,
    size_t desc_len,
    uint32_t depth,
    const jvm_class_t **out_owner)
{
    if (cls == NULL || depth > 16U) {
        return NULL;
    }
    const jvm_method_t *found_abstract = NULL;
    const jvm_class_t *abstract_owner = NULL;

    for (uint16_t i = 0; i < cls->interfaces_count; i++) {
        const uint8_t *iname = NULL;
        uint16_t ilen = 0;
        if (!jvm_cp_class_name(cls, cls->interfaces[i], &iname, &ilen)) {
            continue;
        }
        const jvm_class_t *icls = jvm_vm_find_class(vm, iname, ilen);
        if (icls == NULL) {
            continue;
        }
        const jvm_method_t *m = jvm_find_method(icls, name, name_len, desc, desc_len);
        if (m != NULL) {
            if ((m->access_flags & JVM_ACC_STATIC) == 0U &&
                (m->access_flags & JVM_ACC_ABSTRACT) == 0U &&
                m->has_code) {
                if (out_owner != NULL) {
                    *out_owner = icls;
                }
                return m;
            }
            if (found_abstract == NULL) {
                found_abstract = m;
                abstract_owner = icls;
            }
        }
        const jvm_class_t *sub_owner = NULL;
        const jvm_method_t *sub_m = resolve_interface_method_hierarchy(
            vm, icls, name, name_len, desc, desc_len, depth + 1U, &sub_owner);
        if (sub_m != NULL) {
            if ((sub_m->access_flags & JVM_ACC_STATIC) == 0U &&
                (sub_m->access_flags & JVM_ACC_ABSTRACT) == 0U &&
                sub_m->has_code) {
                if (out_owner != NULL) {
                    *out_owner = sub_owner;
                }
                return sub_m;
            }
            if (found_abstract == NULL) {
                found_abstract = sub_m;
                abstract_owner = sub_owner;
            }
        }
    }

    const jvm_class_t *sup = get_super_class(vm, cls);
    if (sup != NULL) {
        const jvm_class_t *sup_owner = NULL;
        const jvm_method_t *sup_m = resolve_interface_method_hierarchy(
            vm, sup, name, name_len, desc, desc_len, depth + 1U, &sup_owner);
        if (sup_m != NULL) {
            if ((sup_m->access_flags & JVM_ACC_STATIC) == 0U &&
                (sup_m->access_flags & JVM_ACC_ABSTRACT) == 0U &&
                sup_m->has_code) {
                if (out_owner != NULL) {
                    *out_owner = sup_owner;
                }
                return sup_m;
            }
            if (found_abstract == NULL) {
                found_abstract = sup_m;
                abstract_owner = sup_owner;
            }
        }
    }

    if (out_owner != NULL) {
        *out_owner = abstract_owner;
    }
    return found_abstract;
}

static jvm_obj_t *get_obj(jvm_vm_t *vm, uint32_t ref) {
    if (ref == 0U || ref > JVM_MAX_OBJECTS) {
        return NULL;
    }
    jvm_obj_t *obj = &vm->objs[ref - 1U];
    if (obj->kind == JVM_OBJ_FREE) {
        return NULL;
    }
    return obj;
}

static int align_up_payload(size_t raw_size, size_t *out_size) {
    size_t mask = JVM_PAYLOAD_ALIGN - 1U;
    if (raw_size > SIZE_MAX - mask) {
        return 0;
    }
    *out_size = (raw_size + mask) & ~mask;
    return 1;
}

static void collapse_free_tail(jvm_vm_t *vm) {
    while (vm->free_count > 0U) {
        jvm_free_block_t *last = &vm->free_list[vm->free_count - 1U];
        if (last->offset <= vm->arena.used &&
            last->size == vm->arena.used - last->offset) {
            vm->arena.used = last->offset;
            vm->free_count--;
        } else {
            break;
        }
    }
}

/* Reclaim a variable-sized object payload into the address-ordered free-list
 * with bidirectional coalescing and bump-tail rollback. */
static void vm_payload_free(jvm_vm_t *vm, size_t offset, size_t size) {
    if (size == 0U || offset > vm->arena.used || size > vm->arena.used - offset) {
        return;
    }
    vm->bytes_reclaimed += (uint64_t)size;

    /* Fast path: block touches bump frontier. */
    if (offset + size == vm->arena.used) {
        vm->arena.used = offset;
        collapse_free_tail(vm);
        return;
    }

    /* Binary search for insertion position keeping free_list sorted by offset. */
    uint32_t lo = 0U;
    uint32_t hi = vm->free_count;
    while (lo < hi) {
        uint32_t mid = lo + ((hi - lo) / 2U);
        if (vm->free_list[mid].offset < offset) {
            lo = mid + 1U;
        } else {
            hi = mid;
        }
    }
    uint32_t idx = lo;

    int merge_left = (idx > 0U &&
                      vm->free_list[idx - 1U].offset <= offset &&
                      vm->free_list[idx - 1U].size == offset - vm->free_list[idx - 1U].offset);
    int merge_right = (idx < vm->free_count &&
                       offset <= vm->free_list[idx].offset &&
                       size == vm->free_list[idx].offset - offset);

    if (merge_left && merge_right) {
        vm->free_list[idx - 1U].size += size + vm->free_list[idx].size;
        for (uint32_t i = idx; i + 1U < vm->free_count; i++) {
            vm->free_list[i] = vm->free_list[i + 1U];
        }
        vm->free_count--;
    } else if (merge_left) {
        vm->free_list[idx - 1U].size += size;
    } else if (merge_right) {
        vm->free_list[idx].offset = offset;
        vm->free_list[idx].size += size;
    } else if (vm->free_count < JVM_MAX_FREE_BLOCKS) {
        for (uint32_t i = vm->free_count; i > idx; i--) {
            vm->free_list[i] = vm->free_list[i - 1U];
        }
        vm->free_list[idx].offset = offset;
        vm->free_list[idx].size = size;
        vm->free_count++;
    }

    collapse_free_tail(vm);
}

/* First-fit allocation from coalesced free-list, falling back to bump arena. */
static void *vm_payload_alloc(jvm_vm_t *vm, size_t alloc_size, size_t *out_offset) {
    if (alloc_size == 0U || vm->arena.base == NULL) {
        return NULL;
    }
    for (uint32_t i = 0U; i < vm->free_count; i++) {
        jvm_free_block_t *b = &vm->free_list[i];
        if (b->size >= alloc_size) {
            size_t off = b->offset;
            if (b->size == alloc_size) {
                for (uint32_t j = i; j + 1U < vm->free_count; j++) {
                    vm->free_list[j] = vm->free_list[j + 1U];
                }
                vm->free_count--;
            } else {
                b->offset += alloc_size;
                b->size -= alloc_size;
            }
            void *ptr = vm->arena.base + off;
            jvm_memset(ptr, 0, alloc_size);
            *out_offset = off;
            vm->bytes_allocated += (uint64_t)alloc_size;
            return ptr;
        }
    }

    void *ptr = jvm_arena_alloc(&vm->arena, alloc_size, JVM_PAYLOAD_ALIGN);
    if (ptr == NULL) {
        return NULL;
    }
    *out_offset = (size_t)((uint8_t *)ptr - vm->arena.base);
    vm->bytes_allocated += (uint64_t)alloc_size;
    return ptr;
}

/* Allocate an aligned payload, running mark-sweep GC and retrying once on OOM. */
static void *vm_payload_alloc_gc(
    jvm_vm_t *vm,
    size_t raw_size,
    size_t *out_offset,
    size_t *out_alloc_size)
{
    size_t alloc_size = 0U;
    if (!align_up_payload(raw_size, &alloc_size)) {
        return NULL;
    }
    void *ptr = vm_payload_alloc(vm, alloc_size, out_offset);
    if (ptr == NULL) {
        (void)jvm_vm_gc(vm);
        ptr = vm_payload_alloc(vm, alloc_size, out_offset);
    }
    if (ptr != NULL) {
        *out_alloc_size = alloc_size;
    }
    return ptr;
}

static void mark_obj(jvm_vm_t *vm, uint32_t ref, uint32_t depth) {
    if (depth > 64U) {
        return;
    }
    jvm_obj_t *obj = get_obj(vm, ref);
    if (obj == NULL || obj->marked) {
        return;
    }
    obj->marked = 1U;
    if (obj->kind == JVM_OBJ_INSTANCE && obj->data.fields != NULL) {
        for (uint32_t i = 0; i < obj->count; i++) {
            if (obj->data.fields[i].kind == JVM_VAL_REF) {
                mark_obj(vm, obj->data.fields[i].v.ref, depth + 1U);
            }
        }
    } else if (obj->kind == JVM_OBJ_REF_ARRAY && obj->data.refs != NULL) {
        for (uint32_t i = 0; i < obj->count; i++) {
            if (obj->data.refs[i] != 0U) {
                mark_obj(vm, obj->data.refs[i], depth + 1U);
            }
        }
    }
}

uint32_t jvm_vm_gc(jvm_vm_t *vm) {
    if (vm == NULL) {
        return 0U;
    }
    for (uint32_t i = 0; i < JVM_MAX_OBJECTS; i++) {
        vm->objs[i].marked = 0U;
    }
    for (uint32_t f = 0; f < vm->frame_count; f++) {
        const jvm_frame_t *fr = &vm->frames[f];
        for (uint32_t i = 0; i < fr->max_locals; i++) {
            if (fr->locals[i].kind == JVM_VAL_REF) {
                mark_obj(vm, fr->locals[i].v.ref, 0U);
            }
        }
        for (uint32_t i = 0; i < fr->sp; i++) {
            if (fr->stack[i].kind == JVM_VAL_REF) {
                mark_obj(vm, fr->stack[i].v.ref, 0U);
            }
        }
    }
    for (uint32_t c = 0; c < vm->class_count; c++) {
        for (uint32_t i = 0; i < JVM_MAX_STATIC_FIELDS; i++) {
            if (vm->statics[c].values[i].kind == JVM_VAL_REF) {
                mark_obj(vm, vm->statics[c].values[i].v.ref, 0U);
            }
        }
    }
    if (vm->pending_ex != 0U) {
        mark_obj(vm, vm->pending_ex, 0U);
    }
    uint32_t reclaimed = 0U;
    for (uint32_t i = 0; i < JVM_MAX_OBJECTS; i++) {
        if (vm->objs[i].kind != JVM_OBJ_FREE && !vm->objs[i].marked) {
            if (vm->objs[i].payload_size > 0U) {
                vm_payload_free(vm, vm->objs[i].payload_offset, vm->objs[i].payload_size);
            }
            jvm_memset(&vm->objs[i], 0, sizeof(vm->objs[i]));
            if (vm->objs_used > 0U) {
                vm->objs_used--;
            }
            reclaimed++;
        }
    }
    vm->gc_runs++;
    return reclaimed;
}

static uint32_t alloc_obj_slot(jvm_vm_t *vm) {
    for (uint32_t pass = 0; pass < 2U; pass++) {
        for (uint32_t i = 0; i < JVM_MAX_OBJECTS; i++) {
            if (vm->objs[i].kind == JVM_OBJ_FREE) {
                jvm_memset(&vm->objs[i], 0, sizeof(vm->objs[i]));
                vm->objs_used++;
                return i + 1U;
            }
        }
        if (pass == 0U) {
            (void)jvm_vm_gc(vm);
        }
    }
    return 0U;
}

static uint32_t alloc_instance(jvm_vm_t *vm, const jvm_class_t *cls) {
    uint32_t slot_ref = alloc_obj_slot(vm);
    if (slot_ref == 0U) {
        return 0U;
    }
    uint32_t nfields = total_instance_fields(vm, cls);
    jvm_val_t *fields = NULL;
    size_t payload_off = 0U;
    size_t payload_sz = 0U;
    if (nfields > 0U) {
        if (nfields > JVM_MAX_FIELDS * JVM_MAX_CLASSES) {
            vm->objs[slot_ref - 1U].kind = JVM_OBJ_FREE;
            vm->objs_used--;
            return 0U;
        }
        fields = (jvm_val_t *)vm_payload_alloc_gc(
            vm,
            (size_t)nfields * sizeof(jvm_val_t),
            &payload_off,
            &payload_sz);
        if (fields == NULL) {
            vm->objs[slot_ref - 1U].kind = JVM_OBJ_FREE;
            vm->objs_used--;
            return 0U;
        }
    }
    jvm_obj_t *obj = &vm->objs[slot_ref - 1U];
    obj->kind = JVM_OBJ_INSTANCE;
    obj->cls = cls;
    obj->count = nfields;
    obj->payload_offset = payload_off;
    obj->payload_size = payload_sz;
    obj->data.fields = fields;
    return slot_ref;
}

static uint32_t alloc_builtin_exception(jvm_vm_t *vm, const char *cls_name) {
    uint32_t slot_ref = alloc_obj_slot(vm);
    if (slot_ref == 0U) {
        return 0U;
    }
    jvm_obj_t *obj = &vm->objs[slot_ref - 1U];
    obj->kind = JVM_OBJ_INSTANCE;
    obj->cls = NULL;
    jvm_copy_slice_cstr(
        obj->builtin_class,
        sizeof(obj->builtin_class),
        (const uint8_t *)cls_name,
        jvm_strlen(cls_name));
    obj->count = 0U;
    obj->data.fields = NULL;
    return slot_ref;
}

static uint32_t alloc_typed_array(
    jvm_vm_t *vm,
    int32_t count,
    uint8_t kind,
    uint8_t elem_atype,
    size_t elem_size)
{
    if (count < 0 || elem_size == 0U) {
        return 0U;
    }
    uint32_t slot_ref = alloc_obj_slot(vm);
    if (slot_ref == 0U) {
        return 0U;
    }
    void *data = NULL;
    size_t payload_off = 0U;
    size_t payload_sz = 0U;
    if (count > 0) {
        if ((size_t)count > SIZE_MAX / elem_size) {
            vm->objs[slot_ref - 1U].kind = JVM_OBJ_FREE;
            vm->objs_used--;
            return 0U;
        }
        data = vm_payload_alloc_gc(
            vm,
            (size_t)count * elem_size,
            &payload_off,
            &payload_sz);
        if (data == NULL) {
            vm->objs[slot_ref - 1U].kind = JVM_OBJ_FREE;
            vm->objs_used--;
            return 0U;
        }
    }
    jvm_obj_t *obj = &vm->objs[slot_ref - 1U];
    obj->kind = kind;
    obj->elem_atype = elem_atype;
    obj->count = (uint32_t)count;
    obj->payload_offset = payload_off;
    obj->payload_size = payload_sz;
    switch (kind) {
    case JVM_OBJ_INT_ARRAY:   obj->data.ints   = (int32_t *)data;  break;
    case JVM_OBJ_BYTE_ARRAY:  obj->data.bytes  = (uint8_t *)data;  break;
    case JVM_OBJ_CHAR_ARRAY:  obj->data.chars  = (uint16_t *)data; break;
    case JVM_OBJ_SHORT_ARRAY: obj->data.shorts = (int16_t *)data;  break;
    case JVM_OBJ_LONG_ARRAY:  obj->data.longs  = (int64_t *)data;  break;
    default:                  obj->data.bytes  = (uint8_t *)data;  break;
    }
    return slot_ref;
}

static uint32_t alloc_int_array(jvm_vm_t *vm, int32_t count) {
    return alloc_typed_array(vm, count, JVM_OBJ_INT_ARRAY, JVM_T_INT, sizeof(int32_t));
}

static uint32_t alloc_byte_array(jvm_vm_t *vm, int32_t count, uint8_t elem_atype) {
    return alloc_typed_array(vm, count, JVM_OBJ_BYTE_ARRAY, elem_atype, 1U);
}

static uint32_t alloc_char_array(jvm_vm_t *vm, int32_t count) {
    return alloc_typed_array(vm, count, JVM_OBJ_CHAR_ARRAY, JVM_T_CHAR, sizeof(uint16_t));
}

static uint32_t alloc_short_array(jvm_vm_t *vm, int32_t count) {
    return alloc_typed_array(vm, count, JVM_OBJ_SHORT_ARRAY, JVM_T_SHORT, sizeof(int16_t));
}

static uint32_t alloc_long_array(jvm_vm_t *vm, int32_t count) {
    return alloc_typed_array(vm, count, JVM_OBJ_LONG_ARRAY, JVM_T_LONG, sizeof(int64_t));
}

static uint32_t alloc_ref_array(
    jvm_vm_t *vm,
    const uint8_t *elem_name,
    size_t elem_len,
    int32_t count)
{
    if (count < 0) {
        return 0U;
    }
    uint32_t slot_ref = alloc_obj_slot(vm);
    if (slot_ref == 0U) {
        return 0U;
    }
    uint32_t *refs = NULL;
    size_t payload_off = 0U;
    size_t payload_sz = 0U;
    if (count > 0) {
        if ((size_t)count > SIZE_MAX / sizeof(uint32_t)) {
            vm->objs[slot_ref - 1U].kind = JVM_OBJ_FREE;
            vm->objs_used--;
            return 0U;
        }
        refs = (uint32_t *)vm_payload_alloc_gc(
            vm,
            (size_t)count * sizeof(uint32_t),
            &payload_off,
            &payload_sz);
        if (refs == NULL) {
            vm->objs[slot_ref - 1U].kind = JVM_OBJ_FREE;
            vm->objs_used--;
            return 0U;
        }
    }
    jvm_obj_t *obj = &vm->objs[slot_ref - 1U];
    obj->kind = JVM_OBJ_REF_ARRAY;
    jvm_copy_slice_cstr(obj->builtin_class, sizeof(obj->builtin_class), elem_name, elem_len);
    obj->count = (uint32_t)count;
    obj->payload_offset = payload_off;
    obj->payload_size = payload_sz;
    obj->data.refs = refs;
    return slot_ref;
}

static uint32_t alloc_string_uninit(jvm_vm_t *vm, uint32_t len) {
    uint32_t slot_ref = alloc_obj_slot(vm);
    if (slot_ref == 0U) {
        return 0U;
    }
    uint8_t *bytes = NULL;
    size_t payload_off = 0U;
    size_t payload_sz = 0U;
    if (len > 0U) {
        bytes = (uint8_t *)vm_payload_alloc_gc(
            vm,
            (size_t)len,
            &payload_off,
            &payload_sz);
        if (bytes == NULL) {
            vm->objs[slot_ref - 1U].kind = JVM_OBJ_FREE;
            vm->objs_used--;
            return 0U;
        }
    }
    jvm_obj_t *obj = &vm->objs[slot_ref - 1U];
    obj->kind = JVM_OBJ_STRING;
    jvm_copy_slice_cstr(obj->builtin_class, sizeof(obj->builtin_class),
                        (const uint8_t *)"java/lang/String", 16U);
    obj->count = len;
    obj->payload_offset = payload_off;
    obj->payload_size = payload_sz;
    obj->data.bytes = bytes;
    return slot_ref;
}

static uint32_t alloc_string(jvm_vm_t *vm, const uint8_t *utf8, uint32_t len) {
    uint32_t slot_ref = alloc_string_uninit(vm, len);
    if (slot_ref != 0U && len > 0U) {
        jvm_memcpy(vm->objs[slot_ref - 1U].data.bytes, utf8, len);
    }
    return slot_ref;
}

static uint32_t alloc_stringbuilder(jvm_vm_t *vm) {
    uint32_t slot_ref = alloc_obj_slot(vm);
    if (slot_ref == 0U) {
        return 0U;
    }
    jvm_obj_t *obj = &vm->objs[slot_ref - 1U];
    obj->kind = JVM_OBJ_STRINGBUILDER;
    jvm_copy_slice_cstr(obj->builtin_class, sizeof(obj->builtin_class),
                        (const uint8_t *)"java/lang/StringBuilder", 23U);
    obj->count = 0U;
    obj->payload_offset = 0U;
    obj->payload_size = 0U;
    obj->data.bytes = NULL;
    return slot_ref;
}

/* Grow a StringBuilder payload buffer to hold at least `needed` bytes,
 * capped strictly at JVM_MAX_STRINGBUILDER_CAP.
 * Caller must keep sb_ref (and any other referenced objects) live on fr->stack
 * across this call in case GC triggers during allocation.
 */
static jvm_status_t sb_ensure_cap(
    jvm_vm_t *vm,
    uint32_t sb_ref,
    uint32_t needed)
{
    if (needed > JVM_MAX_STRINGBUILDER_CAP) {
        return JVM_ERR_OOM;
    }
    jvm_obj_t *sb = get_obj(vm, sb_ref);
    if (sb == NULL || sb->kind != JVM_OBJ_STRINGBUILDER) {
        return JVM_ERR_VERIFY;
    }
    if ((size_t)needed <= sb->payload_size) {
        return JVM_OK;
    }
    size_t new_cap = (sb->payload_size > 0U) ? sb->payload_size : (size_t)JVM_SB_INIT_CAP;
    while (new_cap < (size_t)needed) {
        if (new_cap >= (size_t)JVM_MAX_STRINGBUILDER_CAP / 2U) {
            new_cap = (size_t)JVM_MAX_STRINGBUILDER_CAP;
            break;
        }
        new_cap *= 2U;
    }
    size_t new_off = 0U;
    size_t new_sz = 0U;
    uint8_t *new_buf = (uint8_t *)vm_payload_alloc_gc(vm, new_cap, &new_off, &new_sz);
    if (new_buf == NULL) {
        return JVM_ERR_OOM;
    }
    sb = get_obj(vm, sb_ref);
    if (sb == NULL || sb->kind != JVM_OBJ_STRINGBUILDER) {
        vm_payload_free(vm, new_off, new_sz);
        return JVM_ERR_VERIFY;
    }
    size_t old_off = sb->payload_offset;
    size_t old_sz = sb->payload_size;
    if (sb->count > 0U && sb->data.bytes != NULL) {
        jvm_memcpy(new_buf, sb->data.bytes, sb->count);
    }
    if (old_sz > 0U) {
        vm_payload_free(vm, old_off, old_sz);
    }
    sb->data.bytes = new_buf;
    sb->payload_offset = new_off;
    sb->payload_size = new_sz;
    return JVM_OK;
}

/* Append bytes (optionally slicing a String/StringBuilder payload from src_off)
 * into a StringBuilder with strict JVM_MAX_STRINGBUILDER_CAP bound.
 * Caller must keep sb_ref (and src_obj_ref if src_is_obj != 0) live on the stack
 * so any GC triggered during buffer growth preserves both payloads.
 * Supports src_obj_ref referencing a String or StringBuilder (including sb_ref == src_obj_ref).
 */
static jvm_status_t sb_append_bytes_at(
    jvm_vm_t *vm,
    uint32_t sb_ref,
    const uint8_t *lit_bytes,
    uint32_t add_len,
    int src_is_obj,
    uint32_t src_obj_ref,
    uint32_t src_off)
{
    if (add_len == 0U) {
        return JVM_OK;
    }
    jvm_obj_t *sb = get_obj(vm, sb_ref);
    if (sb == NULL || sb->kind != JVM_OBJ_STRINGBUILDER) {
        return JVM_ERR_VERIFY;
    }
    if (sb->count > JVM_MAX_STRINGBUILDER_CAP ||
        add_len > JVM_MAX_STRINGBUILDER_CAP - sb->count) {
        return JVM_ERR_OOM;
    }
    uint32_t needed = sb->count + add_len;
    jvm_status_t rc = sb_ensure_cap(vm, sb_ref, needed);
    if (rc != JVM_OK) {
        return rc;
    }
    sb = get_obj(vm, sb_ref);
    if (sb == NULL || sb->kind != JVM_OBJ_STRINGBUILDER || sb->data.bytes == NULL) {
        return JVM_ERR_VERIFY;
    }
    const uint8_t *src = lit_bytes;
    if (src_is_obj) {
        jvm_obj_t *s_obj = get_obj(vm, src_obj_ref);
        if (s_obj == NULL ||
            (s_obj->kind != JVM_OBJ_STRING && s_obj->kind != JVM_OBJ_STRINGBUILDER) ||
            s_obj->data.bytes == NULL ||
            src_off > s_obj->count ||
            add_len > s_obj->count - src_off) {
            return JVM_ERR_VERIFY;
        }
        src = s_obj->data.bytes + src_off;
    }
    /* For self.append(self, start, end), src_off + add_len <= old sb->count, so dst and src are disjoint. */
    jvm_memcpy(sb->data.bytes + sb->count, src, add_len);
    sb->count = needed;
    return JVM_OK;
}

static jvm_status_t sb_append_bytes(
    jvm_vm_t *vm,
    uint32_t sb_ref,
    const uint8_t *lit_bytes,
    uint32_t add_len,
    int src_is_obj,
    uint32_t src_obj_ref)
{
    return sb_append_bytes_at(vm, sb_ref, lit_bytes, add_len, src_is_obj, src_obj_ref, 0U);
}

static uint32_t fmt_i32_dec(int32_t val, uint8_t out[16]) {
    uint8_t tmp[16];
    uint32_t n = 0U;
    uint32_t pos = 0U;
    uint32_t u = (val < 0) ? (0U - (uint32_t)val) : (uint32_t)val;
    if (u == 0U) {
        out[0] = (uint8_t)'0';
        return 1U;
    }
    while (u > 0U && n < 15U) {
        tmp[n++] = (uint8_t)('0' + (u % 10U));
        u /= 10U;
    }
    if (val < 0) {
        out[pos++] = (uint8_t)'-';
    }
    while (n > 0U) {
        out[pos++] = tmp[--n];
    }
    return pos;
}

static uint32_t fmt_i64_dec(int64_t val, uint8_t out[24]) {
    uint8_t tmp[24];
    uint32_t n = 0U;
    uint32_t pos = 0U;
    uint64_t u = (val < 0) ? (0ULL - (uint64_t)val) : (uint64_t)val;
    if (u == 0ULL) {
        out[0] = (uint8_t)'0';
        return 1U;
    }
    while (u > 0ULL && n < 23U) {
        tmp[n++] = (uint8_t)('0' + (uint32_t)(u % 10ULL));
        u /= 10ULL;
    }
    if (val < 0) {
        out[pos++] = (uint8_t)'-';
    }
    while (n > 0U) {
        out[pos++] = tmp[--n];
    }
    return pos;
}

static uint32_t fmt_u32_radix(uint32_t u, uint32_t radix, uint8_t out[32]) {
    uint8_t tmp[32];
    uint32_t n = 0U;
    if (u == 0U) {
        out[0] = (uint8_t)'0';
        return 1U;
    }
    while (u > 0U && n < 32U) {
        uint32_t d = u % radix;
        tmp[n++] = (d < 10U) ? (uint8_t)('0' + d) : (uint8_t)('a' + (d - 10U));
        u /= radix;
    }
    for (uint32_t i = 0U; i < n; i++) {
        out[i] = tmp[n - 1U - i];
    }
    return n;
}

static uint32_t fmt_i32_radix(int32_t val, int32_t radix, uint8_t out[34]) {
    uint32_t r = (radix < 2 || radix > 36) ? 10U : (uint32_t)radix;
    uint32_t pos = 0U;
    uint32_t u = (val < 0) ? (0U - (uint32_t)val) : (uint32_t)val;
    if (val < 0) {
        out[pos++] = (uint8_t)'-';
    }
    return pos + fmt_u32_radix(u, r, out + pos);
}

static uint32_t fmt_u64_radix(uint64_t u, uint32_t radix, uint8_t out[64]) {
    uint8_t tmp[64];
    uint32_t n = 0U;
    if (u == 0ULL) {
        out[0] = (uint8_t)'0';
        return 1U;
    }
    while (u > 0ULL && n < 64U) {
        uint32_t d = (uint32_t)(u % (uint64_t)radix);
        tmp[n++] = (d < 10U) ? (uint8_t)('0' + d) : (uint8_t)('a' + (d - 10U));
        u /= (uint64_t)radix;
    }
    for (uint32_t i = 0U; i < n; i++) {
        out[i] = tmp[n - 1U - i];
    }
    return n;
}

static uint32_t fmt_i64_radix(int64_t val, int32_t radix, uint8_t out[66]) {
    uint32_t r = (radix < 2 || radix > 36) ? 10U : (uint32_t)radix;
    uint32_t pos = 0U;
    uint64_t u = (val < 0) ? (0ULL - (uint64_t)val) : (uint64_t)val;
    if (val < 0) {
        out[pos++] = (uint8_t)'-';
    }
    return pos + fmt_u64_radix(u, r, out + pos);
}

static uint32_t encode_mutf8_char(uint16_t ch, uint8_t out[3]) {
    if (ch == 0U) {
        out[0] = 0xC0U;
        out[1] = 0x80U;
        return 2U;
    }
    if (ch <= 0x007FU) {
        out[0] = (uint8_t)ch;
        return 1U;
    }
    if (ch <= 0x07FFU) {
        out[0] = (uint8_t)(0xC0U | ((ch >> 6) & 0x1FU));
        out[1] = (uint8_t)(0x80U | (ch & 0x3FU));
        return 2U;
    }
    out[0] = (uint8_t)(0xE0U | ((ch >> 12) & 0x0FU));
    out[1] = (uint8_t)(0x80U | ((ch >> 6) & 0x3FU));
    out[2] = (uint8_t)(0x80U | (ch & 0x3FU));
    return 3U;
}

/* Compute exact MUTF-8 byte length for chars[off .. off + cnt - 1]
 * (incl. \u0000 -> 0xC0 0x80). Returns 0 on uint32_t overflow or if
 * the length would exceed max_len (pass UINT32_MAX when unbounded).
 */
static int mutf8_encoded_len_chars(
    const uint16_t *chars,
    uint32_t off,
    uint32_t cnt,
    uint32_t max_len,
    uint32_t *out_len)
{
    uint32_t byte_len = 0U;
    for (uint32_t i = 0U; i < cnt; i++) {
        uint16_t ch = chars[off + i];
        uint32_t clen = (ch >= 0x0001U && ch <= 0x007FU) ? 1U
                      : (ch <= 0x07FFU) ? 2U : 3U;
        if (byte_len > UINT32_MAX - clen) {
            return 0;
        }
        byte_len += clen;
        if (byte_len > max_len) {
            return 0;
        }
    }
    *out_len = byte_len;
    return 1;
}

static int mutf8_encode_chars_into(
    uint8_t *dst,
    uint32_t dst_len,
    const uint16_t *chars,
    uint32_t off,
    uint32_t cnt)
{
    uint32_t pos = 0U;
    for (uint32_t i = 0U; i < cnt; i++) {
        uint8_t enc[3];
        uint32_t clen = encode_mutf8_char(chars[off + i], enc);
        if (clen > dst_len - pos) {
            return 0;
        }
        jvm_memcpy(dst + pos, enc, clen);
        pos += clen;
    }
    return pos == dst_len;
}

static const uint8_t *bool_bytes(int32_t val, uint32_t *out_len) {
    if (val != 0) {
        *out_len = 4U;
        return (const uint8_t *)"true";
    }
    *out_len = 5U;
    return (const uint8_t *)"false";
}

/* Recursively allocate nested child arrays for multianewarray.
 * Caller must keep parent_ref rooted (on fr->stack or via an already-rooted ancestor).
 */
static jvm_status_t fill_multi_array_children(
    jvm_vm_t *vm,
    uint32_t parent_ref,
    const uint8_t *elem_desc,
    size_t elem_len,
    const int32_t *counts,
    uint32_t dims,
    uint32_t level)
{
    jvm_obj_t *parent = get_obj(vm, parent_ref);
    if (parent == NULL || parent->kind != JVM_OBJ_REF_ARRAY) {
        return JVM_ERR_VERIFY;
    }
    uint32_t parent_len = parent->count;
    if (elem_len < 2U || elem_desc[0] != '[') {
        return JVM_ERR_VERIFY;
    }
    const uint8_t *sub_elem = elem_desc + 1U;
    size_t sub_len = elem_len - 1U;
    int32_t child_count = counts[level];
    int sub_is_ref_arr = (sub_elem[0] == '[');
    int sub_is_obj = (sub_len >= 3U && sub_elem[0] == 'L' && sub_elem[sub_len - 1U] == ';');

    for (uint32_t i = 0U; i < parent_len; i++) {
        uint32_t child_ref = 0U;
        if (sub_is_ref_arr || sub_is_obj) {
            const uint8_t *store = sub_is_obj ? (sub_elem + 1U) : sub_elem;
            size_t store_len = sub_is_obj ? (sub_len - 2U) : sub_len;
            if (store_len == 0U || store_len >= JVM_MAX_NAME_LEN) {
                return JVM_ERR_VERIFY;
            }
            child_ref = alloc_ref_array(vm, store, store_len, child_count);
        } else if (sub_len == 1U && sub_elem[0] == 'I') {
            child_ref = alloc_int_array(vm, child_count);
        } else if (sub_len == 1U && (sub_elem[0] == 'B' || sub_elem[0] == 'Z')) {
            child_ref = alloc_byte_array(
                vm, child_count, (sub_elem[0] == 'Z') ? JVM_T_BOOLEAN : JVM_T_BYTE);
        } else if (sub_len == 1U && sub_elem[0] == 'C') {
            child_ref = alloc_char_array(vm, child_count);
        } else if (sub_len == 1U && sub_elem[0] == 'S') {
            child_ref = alloc_short_array(vm, child_count);
        } else if (sub_len == 1U && sub_elem[0] == 'J') {
            child_ref = alloc_long_array(vm, child_count);
        } else {
            return JVM_ERR_UNSUPPORTED_OP;
        }
        if (child_ref == 0U) {
            return JVM_ERR_OOM;
        }
        parent = get_obj(vm, parent_ref);
        if (parent == NULL || parent->kind != JVM_OBJ_REF_ARRAY || i >= parent->count) {
            return JVM_ERR_VERIFY;
        }
        parent->data.refs[i] = child_ref;
        if (level + 1U < dims && child_count > 0) {
            jvm_status_t rc = fill_multi_array_children(
                vm, child_ref, sub_elem, sub_len, counts, dims, level + 1U);
            if (rc != JVM_OK) {
                return rc;
            }
        }
    }
    return JVM_OK;
}

static uint32_t alloc_class_literal(jvm_vm_t *vm, const uint8_t *name, size_t len) {
    uint32_t slot_ref = alloc_obj_slot(vm);
    if (slot_ref == 0U) {
        return 0U;
    }
    jvm_obj_t *obj = &vm->objs[slot_ref - 1U];
    obj->kind = JVM_OBJ_CLASS;
    obj->cls = NULL;
    jvm_copy_slice_cstr(obj->builtin_class, sizeof(obj->builtin_class), name, len);
    obj->count = 0U;
    obj->payload_offset = 0U;
    obj->payload_size = 0U;
    obj->data.bytes = NULL;
    return slot_ref;
}

static int is_numeric_boxed_atype(uint8_t atype) {
    return atype == JVM_T_BYTE ||
           atype == JVM_T_SHORT ||
           atype == JVM_T_INT ||
           atype == JVM_T_LONG;
}

static int boxed_should_cache(uint8_t atype, int64_t val) {
    if (atype == JVM_T_BOOLEAN) {
        return 1;
    }
    if (atype == JVM_T_CHAR) {
        return val >= 0 && val <= 127;
    }
    if (is_numeric_boxed_atype(atype)) {
        return val >= -128 && val <= 127;
    }
    return 0;
}

static const char *boxed_class_name(uint8_t atype) {
    switch (atype) {
    case JVM_T_BOOLEAN: return "java/lang/Boolean";
    case JVM_T_BYTE:    return "java/lang/Byte";
    case JVM_T_SHORT:   return "java/lang/Short";
    case JVM_T_CHAR:    return "java/lang/Character";
    case JVM_T_INT:     return "java/lang/Integer";
    case JVM_T_LONG:    return "java/lang/Long";
    default:            return NULL;
    }
}

static uint32_t alloc_boxed_val(jvm_vm_t *vm, uint8_t atype, int64_t val) {
    const char *cname = boxed_class_name(atype);
    if (cname == NULL) {
        return 0U;
    }
    if (atype == JVM_T_BOOLEAN) {
        val = (val != 0) ? 1 : 0;
    } else if (atype == JVM_T_BYTE) {
        val = (int64_t)(int8_t)(uint8_t)((uint64_t)val & 0xFFULL);
    } else if (atype == JVM_T_SHORT) {
        val = (int64_t)(int16_t)(uint16_t)((uint64_t)val & 0xFFFFULL);
    } else if (atype == JVM_T_CHAR) {
        val = (int64_t)(uint16_t)((uint64_t)val & 0xFFFFULL);
    } else if (atype == JVM_T_INT) {
        val = (int64_t)(int32_t)(uint32_t)((uint64_t)val & 0xFFFFFFFFULL);
    }
    /* Reuse any live cached wrapper so Java SE cache identity holds with zero pinned slots. */
    if (boxed_should_cache(atype, val)) {
        for (uint32_t i = 0; i < JVM_MAX_OBJECTS; i++) {
            const jvm_obj_t *cand = &vm->objs[i];
            if (cand->kind == JVM_OBJ_BOXED &&
                cand->elem_atype == atype &&
                cand->data.boxed_val == val) {
                return i + 1U;
            }
        }
    }
    uint32_t slot_ref = alloc_obj_slot(vm);
    if (slot_ref == 0U) {
        return 0U;
    }
    jvm_obj_t *obj = &vm->objs[slot_ref - 1U];
    obj->kind = JVM_OBJ_BOXED;
    obj->elem_atype = atype;
    obj->cls = NULL;
    jvm_copy_slice_cstr(
        obj->builtin_class,
        sizeof(obj->builtin_class),
        (const uint8_t *)cname,
        jvm_strlen(cname));
    obj->count = 0U;
    obj->payload_offset = 0U;
    obj->payload_size = 0U;
    obj->data.boxed_val = val;
    return slot_ref;
}

static int format_ref_array_desc(const char *elem, char *out_buf, size_t out_cap) {
    size_t elen = jvm_strlen(elem);
    if (elen == 0U) {
        return 0;
    }
    if (elem[0] == '[') {
        if (1U + elen + 1U > out_cap) {
            return 0;
        }
        out_buf[0] = '[';
        jvm_memcpy(out_buf + 1U, elem, elen);
        out_buf[1U + elen] = '\0';
        return 1;
    }
    if (2U + elen + 2U > out_cap) {
        return 0;
    }
    out_buf[0] = '[';
    out_buf[1] = 'L';
    jvm_memcpy(out_buf + 2U, elem, elen);
    out_buf[2U + elen] = ';';
    out_buf[3U + elen] = '\0';
    return 1;
}

static void obj_class_name(
    const jvm_obj_t *obj,
    char *scratch,
    size_t scratch_cap,
    const uint8_t **out_name,
    size_t *out_len)
{
    if (obj->kind == JVM_OBJ_INT_ARRAY) {
        *out_name = (const uint8_t *)"[I";
        *out_len = 2U;
        return;
    }
    if (obj->kind == JVM_OBJ_BYTE_ARRAY) {
        if (obj->elem_atype == JVM_T_BOOLEAN) {
            *out_name = (const uint8_t *)"[Z";
        } else {
            *out_name = (const uint8_t *)"[B";
        }
        *out_len = 2U;
        return;
    }
    if (obj->kind == JVM_OBJ_CHAR_ARRAY) {
        *out_name = (const uint8_t *)"[C";
        *out_len = 2U;
        return;
    }
    if (obj->kind == JVM_OBJ_SHORT_ARRAY) {
        *out_name = (const uint8_t *)"[S";
        *out_len = 2U;
        return;
    }
    if (obj->kind == JVM_OBJ_LONG_ARRAY) {
        *out_name = (const uint8_t *)"[J";
        *out_len = 2U;
        return;
    }
    if (obj->kind == JVM_OBJ_REF_ARRAY) {
        if (format_ref_array_desc(obj->builtin_class, scratch, scratch_cap)) {
            *out_name = (const uint8_t *)scratch;
            *out_len = jvm_strlen(scratch);
            return;
        }
    }
    if (obj->kind == JVM_OBJ_CLASS) {
        *out_name = (const uint8_t *)"java/lang/Class";
        *out_len = 15U;
        return;
    }
    if (obj->cls != NULL) {
        const uint8_t *n = NULL;
        uint16_t l = 0;
        if (jvm_cp_class_name(obj->cls, obj->cls->this_class, &n, &l)) {
            *out_name = n;
            *out_len = l;
            return;
        }
    }
    *out_name = (const uint8_t *)obj->builtin_class;
    *out_len = jvm_strlen(obj->builtin_class);
}

static int builtin_class_is_subtype(
    const uint8_t *sub,
    size_t sub_len,
    const uint8_t *sup,
    size_t sup_len)
{
    if (jvm_slice_eq(sub, sub_len, sup, sup_len)) {
        return 1;
    }
    if (jvm_slice_eq_cstr(sup, sup_len, "java/lang/Object")) {
        return 1;
    }
    if (jvm_slice_eq_cstr(sub, sub_len, "java/lang/String") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/StringBuilder")) {
        return jvm_slice_eq_cstr(sup, sup_len, "java/lang/CharSequence");
    }
    if (jvm_slice_eq_cstr(sub, sub_len, "java/lang/Byte") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/Short") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/Integer") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/Long")) {
        return jvm_slice_eq_cstr(sup, sup_len, "java/lang/Number") ||
               jvm_slice_eq_cstr(sup, sup_len, "java/lang/Comparable");
    }
    if (jvm_slice_eq_cstr(sub, sub_len, "java/lang/Boolean") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/Character")) {
        return jvm_slice_eq_cstr(sup, sup_len, "java/lang/Comparable");
    }
    if (jvm_slice_eq_cstr(sub, sub_len, "java/lang/CharSequence") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/Comparable") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/Class") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/Number") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/Object")) {
        return 0;
    }
    if (jvm_slice_eq_cstr(sup, sup_len, "java/lang/Throwable")) {
        return is_known_builtin_exc_class(sub, sub_len);
    }
    if (jvm_slice_eq_cstr(sub, sub_len, "java/lang/AbstractMethodError")) {
        return jvm_slice_eq_cstr(sup, sup_len, "java/lang/IncompatibleClassChangeError") ||
               jvm_slice_eq_cstr(sup, sup_len, "java/lang/LinkageError") ||
               jvm_slice_eq_cstr(sup, sup_len, "java/lang/Error");
    }
    if (jvm_slice_eq_cstr(sub, sub_len, "java/lang/IncompatibleClassChangeError")) {
        return jvm_slice_eq_cstr(sup, sup_len, "java/lang/LinkageError") ||
               jvm_slice_eq_cstr(sup, sup_len, "java/lang/Error");
    }
    if (jvm_slice_eq_cstr(sub, sub_len, "java/lang/LinkageError") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/OutOfMemoryError")) {
        return jvm_slice_eq_cstr(sup, sup_len, "java/lang/Error");
    }
    if (jvm_slice_eq_cstr(sub, sub_len, "java/lang/Error")) {
        return 0;
    }
    if (jvm_slice_eq_cstr(sup, sup_len, "java/lang/Exception")) {
        return is_known_builtin_exc_class(sub, sub_len);
    }
    if (jvm_slice_eq_cstr(sub, sub_len, "java/lang/ArrayIndexOutOfBoundsException") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/StringIndexOutOfBoundsException")) {
        return jvm_slice_eq_cstr(sup, sup_len, "java/lang/IndexOutOfBoundsException") ||
               jvm_slice_eq_cstr(sup, sup_len, "java/lang/RuntimeException");
    }
    if (jvm_slice_eq_cstr(sub, sub_len, "java/lang/NumberFormatException")) {
        return jvm_slice_eq_cstr(sup, sup_len, "java/lang/IllegalArgumentException") ||
               jvm_slice_eq_cstr(sup, sup_len, "java/lang/RuntimeException");
    }
    if (jvm_slice_eq_cstr(sub, sub_len, "java/lang/NullPointerException") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/ArithmeticException") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/SecurityException") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/NegativeArraySizeException") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/IllegalArgumentException") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/ClassCastException") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/ArrayStoreException") ||
        jvm_slice_eq_cstr(sub, sub_len, "java/lang/IndexOutOfBoundsException")) {
        return jvm_slice_eq_cstr(sup, sup_len, "java/lang/RuntimeException");
    }
    return 0;
}

static int class_name_is_subtype(
    const jvm_vm_t *vm,
    const uint8_t *sub,
    size_t sub_len,
    const uint8_t *sup,
    size_t sup_len,
    uint32_t depth)
{
    if (depth > 16U) {
        return 0;
    }
    if (jvm_slice_eq(sub, sub_len, sup, sup_len)) {
        return 1;
    }
    if (jvm_slice_eq_cstr(sup, sup_len, "java/lang/Object")) {
        return 1;
    }
    if (sub_len > 0U && sub[0] == '[') {
        if (sup_len == 0U || sup[0] != '[') {
            return 0;
        }
        const uint8_t *esub = sub + 1U;
        size_t esub_len = sub_len - 1U;
        const uint8_t *esup = sup + 1U;
        size_t esup_len = sup_len - 1U;
        if (esub_len > 0U && esub[0] == '[' &&
            jvm_slice_eq_cstr(esup, esup_len, "Ljava/lang/Object;")) {
            return 1;
        }
        if (esub_len > 0U && esup_len > 0U && esub[0] == '[' && esup[0] == '[') {
            return class_name_is_subtype(vm, esub, esub_len, esup, esup_len, depth + 1U);
        }
        if (esub_len >= 3U && esub[0] == 'L' && esub[esub_len - 1U] == ';' &&
            esup_len >= 3U && esup[0] == 'L' && esup[esup_len - 1U] == ';') {
            return class_name_is_subtype(
                vm,
                esub + 1U, esub_len - 2U,
                esup + 1U, esup_len - 2U,
                depth + 1U);
        }
        return 0;
    }
    if (sup_len > 0U && sup[0] == '[') {
        return 0;
    }
    const jvm_class_t *sub_cls = jvm_vm_find_class(vm, sub, sub_len);
    if (sub_cls == NULL) {
        return builtin_class_is_subtype(sub, sub_len, sup, sup_len);
    }
    const jvm_class_t *cur = sub_cls;
    uint32_t guard = 0U;
    while (cur != NULL && guard++ < JVM_MAX_CLASSES) {
        const uint8_t *cname = NULL;
        uint16_t clen = 0;
        if (jvm_cp_class_name(cur, cur->this_class, &cname, &clen) &&
            jvm_slice_eq(cname, clen, sup, sup_len)) {
            return 1;
        }
        for (uint16_t i = 0; i < cur->interfaces_count; i++) {
            const uint8_t *iname = NULL;
            uint16_t ilen = 0;
            if (!jvm_cp_class_name(cur, cur->interfaces[i], &iname, &ilen)) {
                continue;
            }
            if (jvm_slice_eq(iname, ilen, sup, sup_len)) {
                return 1;
            }
            if (class_name_is_subtype(vm, iname, ilen, sup, sup_len, depth + 1U)) {
                return 1;
            }
        }
        if (cur->super_class == 0U) {
            break;
        }
        const uint8_t *sname = NULL;
        uint16_t slen = 0;
        if (!jvm_cp_class_name(cur, cur->super_class, &sname, &slen)) {
            break;
        }
        if (jvm_slice_eq(sname, slen, sup, sup_len)) {
            return 1;
        }
        const jvm_class_t *next = jvm_vm_find_class(vm, sname, slen);
        if (next == NULL) {
            return builtin_class_is_subtype(sname, slen, sup, sup_len);
        }
        cur = next;
    }
    return 0;
}

static int obj_is_assignable_to(
    const jvm_vm_t *vm,
    const jvm_obj_t *obj,
    const uint8_t *target_name,
    size_t target_len)
{
    char scratch[JVM_MAX_NAME_LEN + 4U];
    const uint8_t *oname = NULL;
    size_t olen = 0U;
    obj_class_name(obj, scratch, sizeof(scratch), &oname, &olen);
    return class_name_is_subtype(vm, oname, olen, target_name, target_len, 0U);
}

static int exception_matches(
    const jvm_vm_t *vm,
    const jvm_obj_t *ex_obj,
    const jvm_class_t *frame_cls,
    uint16_t catch_type)
{
    if (catch_type == 0U) {
        return 1;
    }
    const uint8_t *catch_name = NULL;
    uint16_t catch_len = 0;
    if (!jvm_cp_class_name(frame_cls, catch_type, &catch_name, &catch_len)) {
        return 0;
    }
    return obj_is_assignable_to(vm, ex_obj, catch_name, catch_len);
}

static int is_valid_anewarray_class_name(const uint8_t *name, size_t len) {
    if (name == NULL || len == 0U || len >= JVM_MAX_NAME_LEN) {
        return 0;
    }
    if (name[0] == '[') {
        size_t dims = 0U;
        while (dims < len && name[dims] == '[') {
            dims++;
        }
        if (dims > 255U) {
            return 0;
        }
        return jvm_validate_field_desc(name, (uint16_t)len);
    }
    if (len == 1U && (name[0] == 'B' || name[0] == 'C' || name[0] == 'D' ||
                      name[0] == 'F' || name[0] == 'I' || name[0] == 'J' ||
                      name[0] == 'S' || name[0] == 'Z' || name[0] == 'V')) {
        return 0;
    }
    for (size_t i = 0; i < len; i++) {
        if (name[i] == ';' || name[i] == '[' || name[i] == '.') {
            return 0;
        }
    }
    return 1;
}

static jvm_status_t unwind_exception(jvm_vm_t *vm, uint32_t ex_ref) {
    jvm_obj_t *ex_obj = get_obj(vm, ex_ref);
    if (ex_obj == NULL) {
        ex_ref = alloc_builtin_exception(vm, "java/lang/NullPointerException");
        ex_obj = get_obj(vm, ex_ref);
        if (ex_obj == NULL) {
            jvm_copy_slice_cstr(vm->last_exception, sizeof(vm->last_exception),
                                (const uint8_t *)"java/lang/OutOfMemoryError", 26U);
            return JVM_ERR_OOM;
        }
    }

    while (vm->frame_count > 0U) {
        jvm_frame_t *fr = &vm->frames[vm->frame_count - 1U];
        uint32_t fpc = fr->fault_pc;
        for (uint16_t i = 0; i < fr->method->exc_count; i++) {
            const jvm_exc_entry_t *e = &fr->method->exc_table[i];
            if (fpc >= e->start_pc && fpc < e->end_pc &&
                exception_matches(vm, ex_obj, fr->cls, e->catch_type)) {
                fr->sp = 0U;
                fr->stack[fr->sp++] = val_ref(ex_ref);
                fr->pc = e->handler_pc;
                vm->pending_ex = 0U;
                vm->last_exception[0] = '\0';
                return JVM_OK;
            }
        }
        vm->frame_count--;
    }

    char scratch[JVM_MAX_NAME_LEN + 4U];
    const uint8_t *ename = NULL;
    size_t elen = 0;
    obj_class_name(ex_obj, scratch, sizeof(scratch), &ename, &elen);
    vm->pending_ex = ex_ref;
    jvm_copy_slice_cstr(vm->last_exception, sizeof(vm->last_exception), ename, elen);
    return JVM_ERR_UNCAUGHT_EX;
}

static jvm_status_t throw_builtin(jvm_vm_t *vm, const char *cls_name) {
    uint32_t ref = alloc_builtin_exception(vm, cls_name);
    if (ref == 0U) {
        jvm_copy_slice_cstr(vm->last_exception, sizeof(vm->last_exception),
                            (const uint8_t *)cls_name, jvm_strlen(cls_name));
        return JVM_ERR_OOM;
    }
    return unwind_exception(vm, ref);
}

static jvm_status_t frame_push(jvm_frame_t *fr, jvm_val_t v) {
    if (fr->sp >= fr->max_stack || fr->sp >= JVM_MAX_STACK_DEPTH) {
        return JVM_ERR_STACK_OVERFLOW;
    }
    fr->stack[fr->sp++] = v;
    return JVM_OK;
}

static jvm_status_t frame_pop(jvm_frame_t *fr, jvm_val_t *out) {
    if (fr->sp == 0U) {
        return JVM_ERR_STACK_UNDERFLOW;
    }
    *out = fr->stack[--fr->sp];
    return JVM_OK;
}

static jvm_status_t fetch_u1(jvm_frame_t *fr, uint8_t *out) {
    if (fr->pc >= fr->method->code_len) {
        return JVM_ERR_VERIFY;
    }
    *out = fr->method->code[fr->pc++];
    return JVM_OK;
}

static jvm_status_t fetch_u2(jvm_frame_t *fr, uint16_t *out) {
    if (fr->method->code_len - fr->pc < 2U) {
        return JVM_ERR_VERIFY;
    }
    uint16_t v = (uint16_t)(((uint16_t)fr->method->code[fr->pc] << 8) |
                            (uint16_t)fr->method->code[fr->pc + 1U]);
    fr->pc += 2U;
    *out = v;
    return JVM_OK;
}

static jvm_status_t fetch_s4(jvm_frame_t *fr, int32_t *out) {
    if (fr->method->code_len - fr->pc < 4U) {
        return JVM_ERR_VERIFY;
    }
    uint32_t v = ((uint32_t)fr->method->code[fr->pc] << 24) |
                 ((uint32_t)fr->method->code[fr->pc + 1U] << 16) |
                 ((uint32_t)fr->method->code[fr->pc + 2U] << 8) |
                 (uint32_t)fr->method->code[fr->pc + 3U];
    fr->pc += 4U;
    *out = (int32_t)v;
    return JVM_OK;
}

static int32_t read_s4_at(const uint8_t *code, uint32_t pos) {
    uint32_t v = ((uint32_t)code[pos] << 24) |
                 ((uint32_t)code[pos + 1U] << 16) |
                 ((uint32_t)code[pos + 2U] << 8) |
                 (uint32_t)code[pos + 3U];
    return (int32_t)v;
}

static jvm_status_t skip_switch_padding(jvm_frame_t *fr) {
    uint32_t pad = (4U - (fr->pc & 3U)) & 3U;
    if (fr->method->code_len - fr->pc < pad) {
        return JVM_ERR_VERIFY;
    }
    for (uint32_t p = 0U; p < pad; p++) {
        if (fr->method->code[fr->pc + p] != 0U) {
            return JVM_ERR_VERIFY;
        }
    }
    fr->pc += pad;
    return JVM_OK;
}

static jvm_status_t branch_rel(jvm_frame_t *fr, int16_t offset) {
    int64_t target = (int64_t)fr->fault_pc + (int64_t)offset;
    if (target < 0 || (uint64_t)target >= (uint64_t)fr->method->code_len) {
        return JVM_ERR_VERIFY;
    }
    fr->pc = (uint32_t)target;
    return JVM_OK;
}

static jvm_status_t branch_rel32(jvm_frame_t *fr, int32_t offset) {
    int64_t target = (int64_t)fr->fault_pc + (int64_t)offset;
    if (target < 0 || (uint64_t)target >= (uint64_t)fr->method->code_len) {
        return JVM_ERR_VERIFY;
    }
    fr->pc = (uint32_t)target;
    return JVM_OK;
}

static int resolve_member_ref(
    const jvm_class_t *cls,
    uint16_t ref_idx,
    uint8_t expected_tag,
    const uint8_t **out_cls,
    uint16_t *out_cls_len,
    const uint8_t **out_name,
    uint16_t *out_name_len,
    const uint8_t **out_desc,
    uint16_t *out_desc_len)
{
    if (ref_idx == 0U || ref_idx >= cls->cp_count) {
        return 0;
    }
    const jvm_cp_entry_t *e = &cls->cp[ref_idx];
    if (e->tag != expected_tag) {
        return 0;
    }
    if (!jvm_cp_class_name(cls, e->u.pair.first, out_cls, out_cls_len)) {
        return 0;
    }
    uint16_t nat_idx = e->u.pair.second;
    if (nat_idx == 0U || nat_idx >= cls->cp_count || cls->cp[nat_idx].tag != JVM_CP_NAME_AND_TYPE) {
        return 0;
    }
    const jvm_cp_entry_t *nat = &cls->cp[nat_idx];
    if (!jvm_cp_utf8(cls, nat->u.pair.first, out_name, out_name_len) ||
        !jvm_cp_utf8(cls, nat->u.pair.second, out_desc, out_desc_len)) {
        return 0;
    }
    return 1;
}

static uint32_t mutf8_utf16_len(const uint8_t *bytes, uint32_t len) {
    uint32_t i = 0U;
    uint32_t chars = 0U;
    while (i < len) {
        uint8_t b0 = bytes[i];
        if ((b0 & 0x80U) == 0U) {
            i += 1U;
        } else if ((b0 & 0xE0U) == 0xC0U && len - i >= 2U) {
            i += 2U;
        } else if ((b0 & 0xF0U) == 0xE0U && len - i >= 3U) {
            i += 3U;
        } else {
            i += 1U;
        }
        chars++;
    }
    return chars;
}

static int mutf8_char_at(const uint8_t *bytes, uint32_t len, uint32_t target, uint16_t *out_ch) {
    uint32_t i = 0U;
    uint32_t idx = 0U;
    while (i < len) {
        uint8_t b0 = bytes[i];
        uint16_t ch = 0U;
        if ((b0 & 0x80U) == 0U) {
            ch = b0;
            i += 1U;
        } else if ((b0 & 0xE0U) == 0xC0U && len - i >= 2U) {
            ch = (uint16_t)((((uint16_t)(b0 & 0x1FU)) << 6) |
                            (uint16_t)(bytes[i + 1U] & 0x3FU));
            i += 2U;
        } else if ((b0 & 0xF0U) == 0xE0U && len - i >= 3U) {
            ch = (uint16_t)((((uint16_t)(b0 & 0x0FU)) << 12) |
                            (((uint16_t)(bytes[i + 1U] & 0x3FU)) << 6) |
                            (uint16_t)(bytes[i + 2U] & 0x3FU));
            i += 3U;
        } else {
            return 0;
        }
        if (idx == target) {
            *out_ch = ch;
            return 1;
        }
        idx++;
    }
    return 0;
}

static int mutf8_substr_bytes(
    const uint8_t *bytes,
    uint32_t len,
    uint32_t begin,
    uint32_t end,
    uint32_t *out_off,
    uint32_t *out_len)
{
    if (begin > end) {
        return 0;
    }
    uint32_t i = 0U;
    uint32_t idx = 0U;
    uint32_t start_off = 0U;
    int got_start = 0;
    while (idx <= end) {
        if (idx == begin && !got_start) {
            start_off = i;
            got_start = 1;
        }
        if (idx == end) {
            *out_off = start_off;
            *out_len = i - start_off;
            return 1;
        }
        if (i >= len) {
            return 0;
        }
        uint8_t b0 = bytes[i];
        if ((b0 & 0x80U) == 0U) {
            i += 1U;
        } else if ((b0 & 0xE0U) == 0xC0U && len - i >= 2U) {
            i += 2U;
        } else if ((b0 & 0xF0U) == 0xE0U && len - i >= 3U) {
            i += 3U;
        } else {
            return 0;
        }
        idx++;
    }
    return 0;
}

static int mutf8_decode_next(
    const uint8_t *bytes,
    uint32_t len,
    uint32_t *pos,
    uint16_t *out_ch)
{
    uint32_t i = *pos;
    if (i >= len) {
        return 0;
    }
    uint8_t b0 = bytes[i];
    if ((b0 & 0x80U) == 0U) {
        *out_ch = b0;
        *pos = i + 1U;
        return 1;
    }
    if ((b0 & 0xE0U) == 0xC0U && len - i >= 2U) {
        *out_ch = (uint16_t)((((uint16_t)(b0 & 0x1FU)) << 6) |
                             (uint16_t)(bytes[i + 1U] & 0x3FU));
        *pos = i + 2U;
        return 1;
    }
    if ((b0 & 0xF0U) == 0xE0U && len - i >= 3U) {
        *out_ch = (uint16_t)((((uint16_t)(b0 & 0x0FU)) << 12) |
                             (((uint16_t)(bytes[i + 1U] & 0x3FU)) << 6) |
                             (uint16_t)(bytes[i + 2U] & 0x3FU));
        *pos = i + 3U;
        return 1;
    }
    return 0;
}

static int32_t mutf8_index_of_char_from(
    const uint8_t *bytes,
    uint32_t len,
    int32_t ch,
    int32_t from_idx)
{
    if (ch < 0 || ch > 0xFFFF) {
        return -1;
    }
    uint32_t start = (from_idx > 0) ? (uint32_t)from_idx : 0U;
    uint16_t target = (uint16_t)ch;
    uint32_t pos = 0U;
    uint32_t idx = 0U;
    uint16_t cur = 0U;
    while (pos < len) {
        if (!mutf8_decode_next(bytes, len, &pos, &cur)) {
            return -1;
        }
        if (idx >= start && cur == target) {
            return (int32_t)idx;
        }
        idx++;
    }
    return -1;
}

static int32_t mutf8_index_of_char(const uint8_t *bytes, uint32_t len, int32_t ch) {
    return mutf8_index_of_char_from(bytes, len, ch, 0);
}

static int32_t mutf8_last_index_of_char_from(
    const uint8_t *bytes,
    uint32_t len,
    int32_t ch,
    int32_t from_idx)
{
    if (ch < 0 || ch > 0xFFFF || from_idx < 0) {
        return -1;
    }
    uint16_t target = (uint16_t)ch;
    uint32_t limit = (uint32_t)from_idx;
    uint32_t pos = 0U;
    uint32_t idx = 0U;
    uint16_t cur = 0U;
    int32_t last = -1;
    while (pos < len && idx <= limit) {
        if (!mutf8_decode_next(bytes, len, &pos, &cur)) {
            return -1;
        }
        if (cur == target) {
            last = (int32_t)idx;
        }
        idx++;
    }
    return last;
}

static int32_t mutf8_last_index_of_char(const uint8_t *bytes, uint32_t len, int32_t ch) {
    return mutf8_last_index_of_char_from(bytes, len, ch, INT32_MAX);
}

static int32_t mutf8_index_of_slice_from(
    const uint8_t *hay,
    uint32_t hay_len,
    const uint8_t *needle,
    uint32_t needle_len,
    int32_t from_idx)
{
    uint32_t start = (from_idx > 0) ? (uint32_t)from_idx : 0U;
    if (needle_len == 0U) {
        uint32_t u16len = mutf8_utf16_len(hay, hay_len);
        return (int32_t)((start < u16len) ? start : u16len);
    }
    if (needle_len > hay_len) {
        return -1;
    }
    uint32_t pos = 0U;
    uint32_t idx = 0U;
    uint16_t cur = 0U;
    while (pos <= hay_len - needle_len) {
        if (idx >= start && jvm_memcmp(hay + pos, needle, needle_len) == 0) {
            return (int32_t)idx;
        }
        if (!mutf8_decode_next(hay, hay_len, &pos, &cur)) {
            return -1;
        }
        idx++;
    }
    return -1;
}

static int32_t mutf8_index_of_slice(
    const uint8_t *hay,
    uint32_t hay_len,
    const uint8_t *needle,
    uint32_t needle_len)
{
    return mutf8_index_of_slice_from(hay, hay_len, needle, needle_len, 0);
}

static int32_t mutf8_last_index_of_slice_from(
    const uint8_t *hay,
    uint32_t hay_len,
    const uint8_t *needle,
    uint32_t needle_len,
    int32_t from_idx)
{
    if (from_idx < 0) {
        return -1;
    }
    uint32_t limit = (uint32_t)from_idx;
    if (needle_len == 0U) {
        uint32_t u16len = mutf8_utf16_len(hay, hay_len);
        return (int32_t)((limit < u16len) ? limit : u16len);
    }
    if (needle_len > hay_len) {
        return -1;
    }
    uint32_t pos = 0U;
    uint32_t idx = 0U;
    uint16_t cur = 0U;
    int32_t last = -1;
    while (pos <= hay_len - needle_len && idx <= limit) {
        if (jvm_memcmp(hay + pos, needle, needle_len) == 0) {
            last = (int32_t)idx;
        }
        if (!mutf8_decode_next(hay, hay_len, &pos, &cur)) {
            return -1;
        }
        idx++;
    }
    return last;
}

static int32_t mutf8_last_index_of_slice(
    const uint8_t *hay,
    uint32_t hay_len,
    const uint8_t *needle,
    uint32_t needle_len)
{
    return mutf8_last_index_of_slice_from(hay, hay_len, needle, needle_len, INT32_MAX);
}

static uint16_t ascii_fold_lower(uint16_t ch) {
    if (ch >= (uint16_t)'A' && ch <= (uint16_t)'Z') {
        return (uint16_t)(ch + 0x20U);
    }
    return ch;
}

static uint16_t ascii_fold_upper(uint16_t ch) {
    if (ch >= (uint16_t)'a' && ch <= (uint16_t)'z') {
        return (uint16_t)(ch - 0x20U);
    }
    return ch;
}

static int mutf8_compare_utf16_ex(
    const uint8_t *a,
    uint32_t a_len,
    const uint8_t *b,
    uint32_t b_len,
    int ignore_case,
    int32_t *out_cmp)
{
    uint32_t pa = 0U;
    uint32_t pb = 0U;
    while (pa < a_len && pb < b_len) {
        uint16_t ca = 0U;
        uint16_t cb = 0U;
        if (!mutf8_decode_next(a, a_len, &pa, &ca) ||
            !mutf8_decode_next(b, b_len, &pb, &cb)) {
            return 0;
        }
        if (ca != cb) {
            if (ignore_case) {
                /* Match Java SE CaseInsensitiveComparator: fold upper then lower. */
                ca = ascii_fold_upper(ca);
                cb = ascii_fold_upper(cb);
                if (ca != cb) {
                    ca = ascii_fold_lower(ca);
                    cb = ascii_fold_lower(cb);
                }
            }
            if (ca != cb) {
                *out_cmp = (int32_t)ca - (int32_t)cb;
                return 1;
            }
        }
    }
    if (pa < a_len) {
        uint32_t rem = 0U;
        uint16_t ch = 0U;
        while (pa < a_len) {
            if (!mutf8_decode_next(a, a_len, &pa, &ch) || rem >= (uint32_t)INT32_MAX) {
                return 0;
            }
            rem++;
        }
        *out_cmp = (int32_t)rem;
        return 1;
    }
    if (pb < b_len) {
        uint32_t rem = 0U;
        uint16_t ch = 0U;
        while (pb < b_len) {
            if (!mutf8_decode_next(b, b_len, &pb, &ch) || rem >= (uint32_t)INT32_MAX) {
                return 0;
            }
            rem++;
        }
        *out_cmp = -(int32_t)rem;
        return 1;
    }
    *out_cmp = 0;
    return 1;
}

static int char_is_digit(uint16_t ch) {
    return (ch >= (uint16_t)'0' && ch <= (uint16_t)'9') ? 1 : 0;
}

static int char_is_upper_case(uint16_t ch) {
    return (ch >= (uint16_t)'A' && ch <= (uint16_t)'Z') ? 1 : 0;
}

static int char_is_lower_case(uint16_t ch) {
    return (ch >= (uint16_t)'a' && ch <= (uint16_t)'z') ? 1 : 0;
}

static int char_is_letter(uint16_t ch) {
    return (char_is_upper_case(ch) || char_is_lower_case(ch)) ? 1 : 0;
}

/* Java SE Character.isWhitespace(char) BMP rules (excludes NBSP 0x00A0, 0x2007, 0x202F). */
static int char_is_whitespace(uint16_t ch) {
    if ((ch >= 0x0009U && ch <= 0x000DU) ||
        (ch >= 0x001CU && ch <= 0x0020U) ||
        ch == 0x1680U ||
        (ch >= 0x2000U && ch <= 0x2006U) ||
        (ch >= 0x2008U && ch <= 0x200AU) ||
        ch == 0x2028U || ch == 0x2029U ||
        ch == 0x205FU || ch == 0x3000U) {
        return 1;
    }
    return 0;
}

static int32_t char_digit(uint16_t ch, int32_t radix) {
    int32_t val;
    if (radix < 2 || radix > 36) {
        return -1;
    }
    if (ch >= (uint16_t)'0' && ch <= (uint16_t)'9') {
        val = (int32_t)(ch - (uint16_t)'0');
    } else if (ch >= (uint16_t)'A' && ch <= (uint16_t)'Z') {
        val = (int32_t)(ch - (uint16_t)'A') + 10;
    } else if (ch >= (uint16_t)'a' && ch <= (uint16_t)'z') {
        val = (int32_t)(ch - (uint16_t)'a') + 10;
    } else {
        return -1;
    }
    return (val < radix) ? val : -1;
}

static uint16_t char_for_digit(int32_t digit, int32_t radix) {
    if (digit < 0 || digit >= radix || radix < 2 || radix > 36) {
        return 0U;
    }
    if (digit < 10) {
        return (uint16_t)((uint32_t)'0' + (uint32_t)digit);
    }
    return (uint16_t)((uint32_t)'a' + (uint32_t)(digit - 10));
}

static int32_t i32_nlz(uint32_t u) {
    if (u == 0U) {
        return 32;
    }
    int32_t n = 1;
    if ((u >> 16) == 0U) { n += 16; u <<= 16; }
    if ((u >> 24) == 0U) { n += 8;  u <<= 8; }
    if ((u >> 28) == 0U) { n += 4;  u <<= 4; }
    if ((u >> 30) == 0U) { n += 2;  u <<= 2; }
    n -= (int32_t)(u >> 31);
    return n;
}

static int32_t i64_nlz(uint64_t u) {
    uint32_t hi = (uint32_t)(u >> 32);
    return (hi != 0U) ? i32_nlz(hi) : (32 + i32_nlz((uint32_t)u));
}

static int32_t i32_bit_count(uint32_t u) {
    u = u - ((u >> 1) & 0x55555555U);
    u = (u & 0x33333333U) + ((u >> 2) & 0x33333333U);
    u = (u + (u >> 4)) & 0x0F0F0F0FU;
    u = u + (u >> 8);
    u = u + (u >> 16);
    return (int32_t)(u & 0x3FU);
}

static uint32_t i32_reverse_bytes(uint32_t u) {
    return ((u & 0x000000FFU) << 24) |
           ((u & 0x0000FF00U) << 8)  |
           ((u & 0x00FF0000U) >> 8)  |
           ((u & 0xFF000000U) >> 24);
}

static int32_t i32_rotl(uint32_t u, int32_t dist) {
    uint32_t s = (uint32_t)dist & 31U;
    return (s == 0U) ? (int32_t)u : (int32_t)((u << s) | (u >> (32U - s)));
}

static int32_t i32_rotr(uint32_t u, int32_t dist) {
    uint32_t s = (uint32_t)dist & 31U;
    return (s == 0U) ? (int32_t)u : (int32_t)((u >> s) | (u << (32U - s)));
}

static int64_t i64_rotl(uint64_t u, int32_t dist) {
    uint32_t s = (uint32_t)dist & 63U;
    return (s == 0U) ? (int64_t)u : (int64_t)((u << s) | (u >> (64U - s)));
}

static int64_t i64_rotr(uint64_t u, int32_t dist) {
    uint32_t s = (uint32_t)dist & 63U;
    return (s == 0U) ? (int64_t)u : (int64_t)((u >> s) | (u << (64U - s)));
}

static int mutf8_equals_ignore_case(
    const uint8_t *a,
    uint32_t a_len,
    const uint8_t *b,
    uint32_t b_len,
    int *out_eq)
{
    uint32_t pa = 0U;
    uint32_t pb = 0U;
    while (pa < a_len && pb < b_len) {
        uint16_t ca = 0U;
        uint16_t cb = 0U;
        if (!mutf8_decode_next(a, a_len, &pa, &ca) ||
            !mutf8_decode_next(b, b_len, &pb, &cb)) {
            return 0;
        }
        if (ascii_fold_lower(ca) != ascii_fold_lower(cb)) {
            *out_eq = 0;
            return 1;
        }
    }
    *out_eq = (pa == a_len && pb == b_len) ? 1 : 0;
    return 1;
}

static int mutf8_region_matches(
    const uint8_t *a,
    uint32_t a_len,
    int32_t toffset,
    const uint8_t *b,
    uint32_t b_len,
    int32_t ooffset,
    int32_t len,
    int ignore_case,
    int *out_match)
{
    if (toffset < 0 || ooffset < 0 || len < 0) {
        *out_match = 0;
        return 1;
    }
    uint32_t a_off = 0U;
    uint32_t a_span = 0U;
    if (!mutf8_substr_bytes(a, a_len, (uint32_t)toffset, (uint32_t)toffset, &a_off, &a_span)) {
        if ((uint32_t)toffset > mutf8_utf16_len(a, a_len)) {
            *out_match = 0;
            return 1;
        }
        return 0;
    }
    uint32_t b_off = 0U;
    uint32_t b_span = 0U;
    if (!mutf8_substr_bytes(b, b_len, (uint32_t)ooffset, (uint32_t)ooffset, &b_off, &b_span)) {
        if ((uint32_t)ooffset > mutf8_utf16_len(b, b_len)) {
            *out_match = 0;
            return 1;
        }
        return 0;
    }
    uint32_t pa = a_off;
    uint32_t pb = b_off;
    uint32_t rem = (uint32_t)len;
    while (rem > 0U) {
        if (pa >= a_len || pb >= b_len) {
            *out_match = 0;
            return 1;
        }
        uint16_t ca = 0U;
        uint16_t cb = 0U;
        if (!mutf8_decode_next(a, a_len, &pa, &ca) ||
            !mutf8_decode_next(b, b_len, &pb, &cb)) {
            return 0;
        }
        if (ignore_case) {
            if (ascii_fold_lower(ca) != ascii_fold_lower(cb)) {
                *out_match = 0;
                return 1;
            }
        } else if (ca != cb) {
            *out_match = 0;
            return 1;
        }
        rem--;
    }
    *out_match = 1;
    return 1;
}

static int mutf8_trim_bounds(
    const uint8_t *bytes,
    uint32_t len,
    uint32_t *out_start,
    uint32_t *out_end)
{
    uint32_t pos = 0U;
    uint32_t start = 0U;
    uint32_t end = 0U;
    int found = 0;
    while (pos < len) {
        uint32_t cur_off = pos;
        uint16_t ch = 0U;
        if (!mutf8_decode_next(bytes, len, &pos, &ch)) {
            return 0;
        }
        if (ch > 0x20U) {
            if (!found) {
                start = cur_off;
                found = 1;
            }
            end = pos;
        }
    }
    if (!found) {
        *out_start = 0U;
        *out_end = 0U;
    } else {
        *out_start = start;
        *out_end = end;
    }
    return 1;
}

static int parse_u32_radix_bounded(
    const uint8_t *bytes,
    uint32_t len,
    uint32_t start,
    int32_t radix,
    uint32_t max_mag,
    uint32_t *out_val)
{
    if (bytes == NULL || start >= len || radix < 2 || radix > 36) {
        return 0;
    }
    uint32_t r = (uint32_t)radix;
    uint32_t multmax = max_mag / r;
    uint32_t result = 0U;
    for (uint32_t i = start; i < len; i++) {
        int32_t d = char_digit((uint16_t)bytes[i], radix);
        if (d < 0) {
            return 0;
        }
        uint32_t digit = (uint32_t)d;
        if (result > multmax) {
            return 0;
        }
        result *= r;
        if (digit > max_mag - result) {
            return 0;
        }
        result += digit;
    }
    *out_val = result;
    return 1;
}

static int parse_i32_radix(const uint8_t *bytes, uint32_t len, int32_t radix, int32_t *out_val) {
    if (bytes == NULL || len == 0U || radix < 2 || radix > 36) {
        return 0;
    }
    uint32_t i = 0U;
    int negative = 0;
    uint8_t first = bytes[0];
    if (first == (uint8_t)'-') {
        negative = 1;
        i = 1U;
    } else if (first == (uint8_t)'+') {
        i = 1U;
    }
    uint32_t max_mag = negative ? 2147483648U : 2147483647U;
    uint32_t result = 0U;
    if (!parse_u32_radix_bounded(bytes, len, i, radix, max_mag, &result)) {
        return 0;
    }
    *out_val = negative ? (int32_t)(0U - result) : (int32_t)result;
    return 1;
}

static int parse_u32_radix(const uint8_t *bytes, uint32_t len, int32_t radix, uint32_t *out_val) {
    if (bytes == NULL || len == 0U || radix < 2 || radix > 36) {
        return 0;
    }
    if (bytes[0] == (uint8_t)'-') {
        return 0;
    }
    uint32_t start = (bytes[0] == (uint8_t)'+') ? 1U : 0U;
    return parse_u32_radix_bounded(bytes, len, start, radix, 0xFFFFFFFFU, out_val);
}

static int parse_u64_radix_bounded(
    const uint8_t *bytes,
    uint32_t len,
    uint32_t start,
    int32_t radix,
    uint64_t max_mag,
    uint64_t *out_val)
{
    if (bytes == NULL || start >= len || radix < 2 || radix > 36) {
        return 0;
    }
    uint64_t r = (uint64_t)(uint32_t)radix;
    uint64_t multmax = max_mag / r;
    uint64_t result = 0ULL;
    for (uint32_t i = start; i < len; i++) {
        int32_t d = char_digit((uint16_t)bytes[i], radix);
        if (d < 0) {
            return 0;
        }
        uint64_t digit = (uint64_t)(uint32_t)d;
        if (result > multmax) {
            return 0;
        }
        result *= r;
        if (digit > max_mag - result) {
            return 0;
        }
        result += digit;
    }
    *out_val = result;
    return 1;
}

static int parse_i64_radix(const uint8_t *bytes, uint32_t len, int32_t radix, int64_t *out_val) {
    if (bytes == NULL || len == 0U || radix < 2 || radix > 36) {
        return 0;
    }
    uint32_t i = 0U;
    int negative = 0;
    uint8_t first = bytes[0];
    if (first == (uint8_t)'-') {
        negative = 1;
        i = 1U;
    } else if (first == (uint8_t)'+') {
        i = 1U;
    }
    uint64_t max_mag = negative ? 9223372036854775808ULL : 9223372036854775807ULL;
    uint64_t result = 0ULL;
    if (!parse_u64_radix_bounded(bytes, len, i, radix, max_mag, &result)) {
        return 0;
    }
    *out_val = negative ? (int64_t)(0ULL - result) : (int64_t)result;
    return 1;
}

static int parse_u64_radix(const uint8_t *bytes, uint32_t len, int32_t radix, uint64_t *out_val) {
    if (bytes == NULL || len == 0U || radix < 2 || radix > 36) {
        return 0;
    }
    if (bytes[0] == (uint8_t)'-') {
        return 0;
    }
    uint32_t start = (bytes[0] == (uint8_t)'+') ? 1U : 0U;
    return parse_u64_radix_bounded(bytes, len, start, radix, 0xFFFFFFFFFFFFFFFFULL, out_val);
}

static jvm_status_t sb_set_length(
    jvm_vm_t *vm,
    uint32_t sb_ref,
    int32_t new_len)
{
    jvm_obj_t *sb = get_obj(vm, sb_ref);
    if (sb == NULL || sb->kind != JVM_OBJ_STRINGBUILDER) {
        return JVM_ERR_VERIFY;
    }
    if (new_len < 0) {
        return JVM_ERR_INVALID_ARG;
    }
    uint32_t cur_len = mutf8_utf16_len(sb->data.bytes, sb->count);
    uint32_t target = (uint32_t)new_len;
    if (target == 0U) {
        sb->count = 0U;
        return JVM_OK;
    }
    if (target <= cur_len) {
        uint32_t off = 0U;
        uint32_t byte_len = 0U;
        if (!mutf8_substr_bytes(sb->data.bytes, sb->count, 0U, target, &off, &byte_len)) {
            return JVM_ERR_VERIFY;
        }
        sb->count = byte_len;
        return JVM_OK;
    }
    uint32_t ext_chars = target - cur_len;
    /* In Modified UTF-8, each '\u0000' occupies 2 bytes (0xC0 0x80). */
    if (sb->count > JVM_MAX_STRINGBUILDER_CAP ||
        ext_chars > (JVM_MAX_STRINGBUILDER_CAP - sb->count) / 2U) {
        return JVM_ERR_OOM;
    }
    uint32_t needed = sb->count + ext_chars * 2U;
    jvm_status_t rc = sb_ensure_cap(vm, sb_ref, needed);
    if (rc != JVM_OK) {
        return rc;
    }
    sb = get_obj(vm, sb_ref);
    if (sb == NULL || sb->kind != JVM_OBJ_STRINGBUILDER || sb->data.bytes == NULL) {
        return JVM_ERR_VERIFY;
    }
    uint32_t pos = sb->count;
    for (uint32_t i = 0U; i < ext_chars; i++) {
        sb->data.bytes[pos++] = 0xC0U;
        sb->data.bytes[pos++] = 0x80U;
    }
    sb->count = pos;
    return JVM_OK;
}

static void reverse_byte_range(uint8_t *buf, uint32_t lo, uint32_t hi) {
    while (lo < hi) {
        hi--;
        uint8_t tmp = buf[lo];
        buf[lo] = buf[hi];
        buf[hi] = tmp;
        lo++;
    }
}

/* Reverse MUTF-8 code units in place with O(1) stack space.
 * Valid UTF-16 high+low surrogate pairs are preserved as indivisible units
 * (matching Java SE StringBuilder.reverse semantics).
 */
static int mutf8_reverse_inplace(uint8_t *bytes, uint32_t len) {
    if (len == 0U) {
        return 1;
    }
    if (bytes == NULL) {
        return 0;
    }
    uint32_t pos = 0U;
    uint16_t ch = 0U;
    while (pos < len) {
        if (!mutf8_decode_next(bytes, len, &pos, &ch)) {
            return 0;
        }
    }
    pos = 0U;
    while (pos < len) {
        uint32_t unit_start = pos;
        (void)mutf8_decode_next(bytes, len, &pos, &ch);
        if (ch >= 0xD800U && ch <= 0xDBFFU && pos < len) {
            uint32_t next_pos = pos;
            uint16_t next_ch = 0U;
            if (mutf8_decode_next(bytes, len, &next_pos, &next_ch) &&
                next_ch >= 0xDC00U && next_ch <= 0xDFFFU) {
                pos = next_pos;
            }
        }
        reverse_byte_range(bytes, unit_start, pos);
    }
    reverse_byte_range(bytes, 0U, len);
    return 1;
}

/* Insert bytes (optionally slicing a String/StringBuilder payload from src_off)
 * into a StringBuilder at UTF-16 code-unit offset `char_off`,
 * capped strictly at JVM_MAX_STRINGBUILDER_CAP.
 * Caller must keep sb_ref (and src_obj_ref if src_is_obj != 0) live on fr->stack
 * across this call in case GC triggers during buffer growth.
 * Aliasing-safe when src_is_obj != 0 && src_obj_ref == sb_ref (including slices
 * that lie before, at/after, or straddle char_off).
 * Returns JVM_ERR_INVALID_ARG if char_off is out of [0, length()],
 * JVM_ERR_OOM if the resulting byte length would exceed JVM_MAX_STRINGBUILDER_CAP.
 */
static jvm_status_t sb_insert_bytes_at(
    jvm_vm_t *vm,
    uint32_t sb_ref,
    int32_t char_off,
    const uint8_t *lit_bytes,
    uint32_t add_len,
    int src_is_obj,
    uint32_t src_obj_ref,
    uint32_t src_off)
{
    jvm_obj_t *sb = get_obj(vm, sb_ref);
    if (sb == NULL || sb->kind != JVM_OBJ_STRINGBUILDER) {
        return JVM_ERR_VERIFY;
    }
    uint32_t cur_len = mutf8_utf16_len(sb->data.bytes, sb->count);
    if (char_off < 0 || (uint32_t)char_off > cur_len) {
        return JVM_ERR_INVALID_ARG;
    }
    if (add_len == 0U) {
        return JVM_OK;
    }
    uint32_t ins_off = 0U;
    uint32_t target = (uint32_t)char_off;
    if (target == 0U) {
        ins_off = 0U;
    } else if (target == cur_len) {
        ins_off = sb->count;
    } else {
        uint32_t dummy_off = 0U;
        if (!mutf8_substr_bytes(sb->data.bytes, sb->count, 0U, target, &dummy_off, &ins_off)) {
            return JVM_ERR_VERIFY;
        }
    }
    if (sb->count > JVM_MAX_STRINGBUILDER_CAP ||
        add_len > JVM_MAX_STRINGBUILDER_CAP - sb->count) {
        return JVM_ERR_OOM;
    }
    uint32_t needed = sb->count + add_len;
    jvm_status_t rc = sb_ensure_cap(vm, sb_ref, needed);
    if (rc != JVM_OK) {
        return rc;
    }
    sb = get_obj(vm, sb_ref);
    if (sb == NULL || sb->kind != JVM_OBJ_STRINGBUILDER || sb->data.bytes == NULL) {
        return JVM_ERR_VERIFY;
    }
    uint32_t old_count = sb->count;
    const uint8_t *src = lit_bytes;
    int self_alias = 0;
    if (src_is_obj) {
        jvm_obj_t *s_obj = get_obj(vm, src_obj_ref);
        if (s_obj == NULL ||
            (s_obj->kind != JVM_OBJ_STRING && s_obj->kind != JVM_OBJ_STRINGBUILDER) ||
            s_obj->data.bytes == NULL ||
            src_off > s_obj->count ||
            add_len > s_obj->count - src_off) {
            return JVM_ERR_VERIFY;
        }
        if (src_obj_ref == sb_ref) {
            self_alias = 1;
        } else {
            src = s_obj->data.bytes + src_off;
        }
    }
    uint32_t tail_len = old_count - ins_off;
    for (uint32_t i = tail_len; i > 0U; i--) {
        sb->data.bytes[ins_off + add_len + i - 1U] =
            sb->data.bytes[ins_off + i - 1U];
    }
    if (self_alias) {
        if (src_off + add_len <= ins_off) {
            /* Entire source slice lies strictly before the insertion point. */
            jvm_memcpy(sb->data.bytes + ins_off, sb->data.bytes + src_off, add_len);
        } else if (src_off >= ins_off) {
            /* Entire source slice was shifted right by add_len. */
            jvm_memcpy(sb->data.bytes + ins_off, sb->data.bytes + src_off + add_len, add_len);
        } else {
            /* Source slice straddles ins_off: prefix stayed put, suffix shifted right by add_len. */
            uint32_t pre_len = ins_off - src_off;
            uint32_t suf_len = add_len - pre_len;
            jvm_memcpy(sb->data.bytes + ins_off, sb->data.bytes + src_off, pre_len);
            jvm_memcpy(sb->data.bytes + ins_off + pre_len, sb->data.bytes + ins_off + add_len, suf_len);
        }
    } else {
        jvm_memcpy(sb->data.bytes + ins_off, src, add_len);
    }
    sb->count = needed;
    return JVM_OK;
}

static jvm_status_t sb_insert_bytes(
    jvm_vm_t *vm,
    uint32_t sb_ref,
    int32_t char_off,
    const uint8_t *lit_bytes,
    uint32_t add_len,
    int src_is_str,
    uint32_t src_str_ref)
{
    return sb_insert_bytes_at(vm, sb_ref, char_off, lit_bytes, add_len, src_is_str, src_str_ref, 0U);
}

/* Append (is_append != 0) or insert (is_append == 0 at UTF-16 offset `char_off`)
 * char_arr[src_off .. src_off + src_cnt - 1] encoded as MUTF-8 into a StringBuilder.
 * Caller must validate arr_ref != 0, arr->kind == JVM_OBJ_CHAR_ARRAY,
 * and [src_off, src_off + src_cnt) within arr->count, and must keep both
 * sb_ref and arr_ref live on fr->stack across this call in case GC triggers.
 * Returns JVM_ERR_INVALID_ARG if !is_append and char_off is out of [0, length()],
 * JVM_ERR_OOM if the resulting byte length would exceed JVM_MAX_STRINGBUILDER_CAP.
 */
static jvm_status_t sb_insert_chars_at(
    jvm_vm_t *vm,
    uint32_t sb_ref,
    int is_append,
    int32_t char_off,
    uint32_t arr_ref,
    uint32_t src_off,
    uint32_t src_cnt)
{
    jvm_obj_t *sb = get_obj(vm, sb_ref);
    jvm_obj_t *arr = get_obj(vm, arr_ref);
    if (sb == NULL || sb->kind != JVM_OBJ_STRINGBUILDER ||
        arr == NULL || arr->kind != JVM_OBJ_CHAR_ARRAY) {
        return JVM_ERR_VERIFY;
    }
    if (src_off > arr->count || src_cnt > arr->count - src_off) {
        return JVM_ERR_VERIFY;
    }
    uint32_t ins_off = sb->count;
    if (!is_append) {
        uint32_t cur_len = mutf8_utf16_len(sb->data.bytes, sb->count);
        if (char_off < 0 || (uint32_t)char_off > cur_len) {
            return JVM_ERR_INVALID_ARG;
        }
        uint32_t target = (uint32_t)char_off;
        if (target == 0U) {
            ins_off = 0U;
        } else if (target == cur_len) {
            ins_off = sb->count;
        } else {
            uint32_t dummy_off = 0U;
            if (!mutf8_substr_bytes(sb->data.bytes, sb->count, 0U, target, &dummy_off, &ins_off)) {
                return JVM_ERR_VERIFY;
            }
        }
    }
    if (src_cnt == 0U) {
        return JVM_OK;
    }
    if (arr->data.chars == NULL) {
        return JVM_ERR_VERIFY;
    }
    if (sb->count >= JVM_MAX_STRINGBUILDER_CAP) {
        return JVM_ERR_OOM;
    }
    uint32_t avail = JVM_MAX_STRINGBUILDER_CAP - sb->count;
    uint32_t add_len = 0U;
    if (!mutf8_encoded_len_chars(arr->data.chars, src_off, src_cnt, avail, &add_len)) {
        return JVM_ERR_OOM;
    }
    uint32_t needed = sb->count + add_len;
    jvm_status_t rc = sb_ensure_cap(vm, sb_ref, needed);
    if (rc != JVM_OK) {
        return rc;
    }
    /* Re-fetch both objects after potential GC inside sb_ensure_cap. */
    sb = get_obj(vm, sb_ref);
    arr = get_obj(vm, arr_ref);
    if (sb == NULL || sb->kind != JVM_OBJ_STRINGBUILDER || sb->data.bytes == NULL ||
        arr == NULL || arr->kind != JVM_OBJ_CHAR_ARRAY || arr->data.chars == NULL ||
        src_off > arr->count || src_cnt > arr->count - src_off) {
        return JVM_ERR_VERIFY;
    }
    uint32_t old_count = sb->count;
    if (ins_off > old_count) {
        return JVM_ERR_VERIFY;
    }
    if (!is_append && ins_off < old_count) {
        uint32_t tail_len = old_count - ins_off;
        for (uint32_t i = tail_len; i > 0U; i--) {
            sb->data.bytes[ins_off + add_len + i - 1U] =
                sb->data.bytes[ins_off + i - 1U];
        }
    }
    if (!mutf8_encode_chars_into(sb->data.bytes + ins_off, add_len,
                                 arr->data.chars, src_off, src_cnt)) {
        return JVM_ERR_VERIFY;
    }
    sb->count = needed;
    return JVM_OK;
}

/* Replace UTF-16 range [start_i, min(end_i, length())) in a StringBuilder with a String,
 * capped strictly at JVM_MAX_STRINGBUILDER_CAP without mutating on failure.
 * Caller must validate str_ref != 0 and keep sb_ref and str_ref live on fr->stack
 * across this call in case GC triggers during buffer growth.
 * Returns JVM_ERR_INVALID_ARG if start_i < 0, start_i > length(), or start_i > end_i,
 * JVM_ERR_OOM if the resulting byte length would exceed JVM_MAX_STRINGBUILDER_CAP.
 */
static jvm_status_t sb_replace_str(
    jvm_vm_t *vm,
    uint32_t sb_ref,
    int32_t start_i,
    int32_t end_i,
    uint32_t str_ref)
{
    jvm_obj_t *sb = get_obj(vm, sb_ref);
    if (sb == NULL || sb->kind != JVM_OBJ_STRINGBUILDER) {
        return JVM_ERR_VERIFY;
    }
    uint32_t cur_len = mutf8_utf16_len(sb->data.bytes, sb->count);
    if (start_i < 0 || (uint32_t)start_i > cur_len || start_i > end_i) {
        return JVM_ERR_INVALID_ARG;
    }
    jvm_obj_t *s_obj = get_obj(vm, str_ref);
    if (s_obj == NULL || s_obj->kind != JVM_OBJ_STRING) {
        return JVM_ERR_VERIFY;
    }
    uint32_t start = (uint32_t)start_i;
    uint32_t end = (uint32_t)end_i;
    if (end > cur_len) {
        end = cur_len;
    }
    uint32_t del_off = 0U;
    uint32_t del_len = 0U;
    if (!mutf8_substr_bytes(sb->data.bytes, sb->count, start, end, &del_off, &del_len)) {
        return JVM_ERR_VERIFY;
    }
    uint32_t add_len = s_obj->count;
    uint32_t base_len = sb->count - del_len;
    if (base_len > JVM_MAX_STRINGBUILDER_CAP ||
        add_len > JVM_MAX_STRINGBUILDER_CAP - base_len) {
        return JVM_ERR_OOM;
    }
    uint32_t needed = base_len + add_len;
    if (needed > sb->count) {
        /* Caller keeps sb_ref and str_ref live on fr->stack across potential GC. */
        jvm_status_t rc = sb_ensure_cap(vm, sb_ref, needed);
        if (rc != JVM_OK) {
            return rc;
        }
        sb = get_obj(vm, sb_ref);
        s_obj = get_obj(vm, str_ref);
        if (sb == NULL || sb->kind != JVM_OBJ_STRINGBUILDER || sb->data.bytes == NULL ||
            s_obj == NULL || s_obj->kind != JVM_OBJ_STRING ||
            (add_len > 0U && s_obj->data.bytes == NULL)) {
            return JVM_ERR_VERIFY;
        }
        uint32_t tail_off = del_off + del_len;
        uint32_t tail_len = sb->count - tail_off;
        for (uint32_t i = tail_len; i > 0U; i--) {
            sb->data.bytes[del_off + add_len + i - 1U] =
                sb->data.bytes[tail_off + i - 1U];
        }
    } else if (needed < sb->count) {
        uint32_t tail_off = del_off + del_len;
        uint32_t tail_len = sb->count - tail_off;
        for (uint32_t i = 0U; i < tail_len; i++) {
            sb->data.bytes[del_off + add_len + i] =
                sb->data.bytes[tail_off + i];
        }
    }
    if (add_len > 0U) {
        if (sb->data.bytes == NULL || s_obj->data.bytes == NULL) {
            return JVM_ERR_VERIFY;
        }
        jvm_memcpy(sb->data.bytes + del_off, s_obj->data.bytes, add_len);
    }
    sb->count = needed;
    return JVM_OK;
}

/* Replace the UTF-16 code unit at char_idx inside a StringBuilder.
 * Handles MUTF-8 byte-length expansion/contraction within JVM_MAX_STRINGBUILDER_CAP.
 * Caller must keep sb_ref live on fr->stack across this call in case GC triggers.
 * Returns JVM_ERR_INVALID_ARG if char_idx is out of [0, length()),
 * JVM_ERR_OOM if expanding would exceed JVM_MAX_STRINGBUILDER_CAP.
 */
static jvm_status_t sb_set_char_at(
    jvm_vm_t *vm,
    uint32_t sb_ref,
    int32_t char_idx,
    uint16_t new_ch)
{
    jvm_obj_t *sb = get_obj(vm, sb_ref);
    if (sb == NULL || sb->kind != JVM_OBJ_STRINGBUILDER) {
        return JVM_ERR_VERIFY;
    }
    uint32_t cur_len = mutf8_utf16_len(sb->data.bytes, sb->count);
    if (char_idx < 0 || (uint32_t)char_idx >= cur_len) {
        return JVM_ERR_INVALID_ARG;
    }
    uint32_t target = (uint32_t)char_idx;
    uint32_t off = 0U;
    uint32_t old_len = 0U;
    if (!mutf8_substr_bytes(sb->data.bytes, sb->count, target, target + 1U, &off, &old_len)) {
        return JVM_ERR_VERIFY;
    }
    uint8_t enc_buf[3];
    uint32_t new_len = encode_mutf8_char(new_ch, enc_buf);
    if (new_len > old_len) {
        uint32_t grow = new_len - old_len;
        if (sb->count > JVM_MAX_STRINGBUILDER_CAP ||
            grow > JVM_MAX_STRINGBUILDER_CAP - sb->count) {
            return JVM_ERR_OOM;
        }
        uint32_t needed = sb->count + grow;
        jvm_status_t rc = sb_ensure_cap(vm, sb_ref, needed);
        if (rc != JVM_OK) {
            return rc;
        }
        sb = get_obj(vm, sb_ref);
        if (sb == NULL || sb->kind != JVM_OBJ_STRINGBUILDER || sb->data.bytes == NULL) {
            return JVM_ERR_VERIFY;
        }
        uint32_t tail_off = off + old_len;
        uint32_t tail_len = sb->count - tail_off;
        for (uint32_t i = tail_len; i > 0U; i--) {
            sb->data.bytes[off + new_len + i - 1U] =
                sb->data.bytes[tail_off + i - 1U];
        }
        sb->count = needed;
    } else if (new_len < old_len) {
        uint32_t tail_off = off + old_len;
        uint32_t tail_len = sb->count - tail_off;
        for (uint32_t i = 0U; i < tail_len; i++) {
            sb->data.bytes[off + new_len + i] =
                sb->data.bytes[tail_off + i];
        }
        sb->count -= (old_len - new_len);
    }
    jvm_memcpy(sb->data.bytes + off, enc_buf, new_len);
    return JVM_OK;
}

/* Shared MUTF-8 substring slicing + GC-root-safe allocation helper.
 * Caller keeps receiver rooted at fr->stack[fr->sp - argc]. Pops argc entries.
 */
static jvm_status_t str_substring_impl(
    jvm_vm_t *vm,
    jvm_frame_t *fr,
    jvm_obj_t *obj,
    uint32_t argc,
    int32_t begin_i,
    int has_end,
    int32_t end_i)
{
    uint32_t self_ref = fr->stack[fr->sp - argc].v.ref;
    uint32_t eff_end = 0U;
    if (!has_end) {
        uint32_t u16len = mutf8_utf16_len(obj->data.bytes, obj->count);
        if (begin_i < 0 || (uint32_t)begin_i > u16len) {
            fr->sp -= argc;
            return throw_builtin(vm, "java/lang/StringIndexOutOfBoundsException");
        }
        if (begin_i == 0 && obj->kind == JVM_OBJ_STRING) {
            fr->sp -= argc;
            return frame_push(fr, val_ref(self_ref));
        }
        eff_end = u16len;
    } else {
        if (begin_i < 0 || end_i < 0 || begin_i > end_i) {
            fr->sp -= argc;
            return throw_builtin(vm, "java/lang/StringIndexOutOfBoundsException");
        }
        eff_end = (uint32_t)end_i;
    }
    uint32_t sub_off = 0U, sub_len = 0U;
    if (!mutf8_substr_bytes(obj->data.bytes, obj->count,
                            (uint32_t)begin_i, eff_end,
                            &sub_off, &sub_len)) {
        fr->sp -= argc;
        return throw_builtin(vm, "java/lang/StringIndexOutOfBoundsException");
    }
    /* Keep receiver live on fr->stack during allocation in case GC runs. */
    uint32_t sref = alloc_string_uninit(vm, sub_len);
    if (sref == 0U) {
        fr->sp -= argc;
        return throw_builtin(vm, "java/lang/OutOfMemoryError");
    }
    if (sub_len > 0U) {
        jvm_obj_t *src = get_obj(vm, self_ref);
        jvm_obj_t *dst = get_obj(vm, sref);
        if (src == NULL || dst == NULL || src->data.bytes == NULL || dst->data.bytes == NULL) {
            fr->sp -= argc;
            return JVM_ERR_VERIFY;
        }
        jvm_memcpy(dst->data.bytes, src->data.bytes + sub_off, sub_len);
    }
    fr->sp -= argc;
    return frame_push(fr, val_ref(sref));
}

/* Dispatch built-in java/lang/String, StringBuilder, and Class virtual helpers.
 * Returns 1 if handled (with *out_rc set), 0 otherwise.
 */
static int32_t boxed_compare_vals(uint8_t atype, int64_t a, int64_t b) {
    if (atype == JVM_T_BOOLEAN) {
        int32_t ba = (a != 0) ? 1 : 0;
        int32_t bb = (b != 0) ? 1 : 0;
        return ba - bb;
    }
    if (atype == JVM_T_BYTE) {
        int32_t ba = (int32_t)(int8_t)(uint8_t)((uint64_t)a & 0xFFULL);
        int32_t bb = (int32_t)(int8_t)(uint8_t)((uint64_t)b & 0xFFULL);
        return ba - bb;
    }
    if (atype == JVM_T_SHORT) {
        int32_t sa = (int32_t)(int16_t)(uint16_t)((uint64_t)a & 0xFFFFULL);
        int32_t sb = (int32_t)(int16_t)(uint16_t)((uint64_t)b & 0xFFFFULL);
        return sa - sb;
    }
    if (atype == JVM_T_CHAR) {
        int32_t ca = (int32_t)(uint16_t)((uint64_t)a & 0xFFFFULL);
        int32_t cb = (int32_t)(uint16_t)((uint64_t)b & 0xFFFFULL);
        return ca - cb;
    }
    if (atype == JVM_T_INT) {
        int32_t ia = (int32_t)(uint32_t)((uint64_t)a & 0xFFFFFFFFULL);
        int32_t ib = (int32_t)(uint32_t)((uint64_t)b & 0xFFFFFFFFULL);
        return (ia < ib) ? -1 : ((ia == ib) ? 0 : 1);
    }
    return (a < b) ? -1 : ((a == b) ? 0 : 1);
}

static int is_boxed_compare_to_self_desc(const char *bc, const uint8_t *md, size_t mdl) {
    size_t bcl = jvm_strlen(bc);
    if (mdl != bcl + 5U) {
        return 0;
    }
    if (md[0] != (uint8_t)'(' || md[1] != (uint8_t)'L' ||
        md[2U + bcl] != (uint8_t)';' || md[3U + bcl] != (uint8_t)')' ||
        md[4U + bcl] != (uint8_t)'I') {
        return 0;
    }
    return jvm_slice_eq_cstr(md + 2U, bcl, bc);
}

static int boxed_dispatch_compare_to(
    jvm_vm_t *vm,
    jvm_frame_t *fr,
    uint8_t atype,
    int64_t val,
    jvm_status_t *out_rc)
{
    jvm_val_t other_v, self_v;
    jvm_status_t rc = frame_pop(fr, &other_v);
    if (rc != JVM_OK || (rc = frame_pop(fr, &self_v)) != JVM_OK) {
        *out_rc = rc;
        return 1;
    }
    if (other_v.kind != JVM_VAL_REF) {
        *out_rc = JVM_ERR_VERIFY;
        return 1;
    }
    if (other_v.v.ref == 0U) {
        *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
        return 1;
    }
    jvm_obj_t *other = get_obj(vm, other_v.v.ref);
    if (other == NULL) {
        *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
        return 1;
    }
    if (other->kind != JVM_OBJ_BOXED || other->elem_atype != atype) {
        *out_rc = throw_builtin(vm, "java/lang/ClassCastException");
        return 1;
    }
    *out_rc = frame_push(fr, val_int(boxed_compare_vals(atype, val, other->data.boxed_val)));
    return 1;
}

static int try_invoke_narrow_parse(
    jvm_vm_t *vm,
    jvm_frame_t *fr,
    const uint8_t *mn,
    size_t mnl,
    const uint8_t *md,
    size_t mdl,
    const char *method_name,
    const char *desc_no_radix,
    const char *desc_radix,
    int32_t min_val,
    int32_t max_val,
    jvm_status_t *out_rc)
{
    if (!jvm_slice_eq_cstr(mn, mnl, method_name)) {
        return 0;
    }
    int has_radix = jvm_slice_eq_cstr(md, mdl, desc_radix);
    if (!has_radix && !jvm_slice_eq_cstr(md, mdl, desc_no_radix)) {
        return 0;
    }
    jvm_val_t radix_v = val_int(10);
    jvm_val_t str_v;
    jvm_status_t rc = JVM_OK;
    if (has_radix) {
        rc = frame_pop(fr, &radix_v);
        if (rc != JVM_OK) { *out_rc = rc; return 1; }
        if (radix_v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
    }
    rc = frame_pop(fr, &str_v);
    if (rc != JVM_OK) { *out_rc = rc; return 1; }
    if (str_v.kind != JVM_VAL_REF) { *out_rc = JVM_ERR_VERIFY; return 1; }
    if (str_v.v.ref == 0U) {
        *out_rc = throw_builtin(vm, "java/lang/NumberFormatException");
        return 1;
    }
    jvm_obj_t *s_obj = get_obj(vm, str_v.v.ref);
    if (s_obj == NULL || s_obj->kind != JVM_OBJ_STRING) {
        *out_rc = JVM_ERR_VERIFY;
        return 1;
    }
    int32_t parsed = 0;
    if (!parse_i32_radix(s_obj->data.bytes, s_obj->count, radix_v.v.i, &parsed) ||
        parsed < min_val || parsed > max_val) {
        *out_rc = throw_builtin(vm, "java/lang/NumberFormatException");
        return 1;
    }
    *out_rc = frame_push(fr, val_int(parsed));
    return 1;
}

static int try_invoke_builtin_virtual(
    jvm_vm_t *vm,
    jvm_frame_t *fr,
    jvm_obj_t *obj,
    const uint8_t *cn,
    size_t cnl,
    const uint8_t *mn,
    size_t mnl,
    const uint8_t *md,
    size_t mdl,
    jvm_status_t *out_rc)
{
    if (obj->kind == JVM_OBJ_STRING &&
        (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") ||
         jvm_slice_eq_cstr(cn, cnl, "java/lang/Object"))) {
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "length") &&
            jvm_slice_eq_cstr(md, mdl, "()I")) {
            jvm_val_t self_v;
            jvm_status_t rc = frame_pop(fr, &self_v);
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            uint32_t u16len = mutf8_utf16_len(obj->data.bytes, obj->count);
            *out_rc = frame_push(fr, val_int((int32_t)u16len));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "isEmpty") &&
            jvm_slice_eq_cstr(md, mdl, "()Z")) {
            jvm_val_t self_v;
            jvm_status_t rc = frame_pop(fr, &self_v);
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            *out_rc = frame_push(fr, val_int((obj->count == 0U) ? 1 : 0));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "concat") &&
            jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;)Ljava/lang/String;")) {
            if (fr->sp < 2U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t arg_v = fr->stack[fr->sp - 1U];
            jvm_val_t self_v = fr->stack[fr->sp - 2U];
            if (arg_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (arg_v.v.ref == 0U) {
                fr->sp -= 2U;
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            jvm_obj_t *arg_obj = get_obj(vm, arg_v.v.ref);
            if (arg_obj == NULL || arg_obj->kind != JVM_OBJ_STRING) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (arg_obj->count == 0U) {
                /* Per Java SE spec, return `this` when argument string is empty. */
                fr->sp -= 1U;
                *out_rc = JVM_OK;
                return 1;
            }
            if (obj->count == 0U) {
                fr->stack[fr->sp - 2U] = arg_v;
                fr->sp -= 1U;
                *out_rc = JVM_OK;
                return 1;
            }
            if (obj->count > UINT32_MAX - arg_obj->count) {
                fr->sp -= 2U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            uint32_t out_len = obj->count + arg_obj->count;
            /* Keep both self_v and arg_v live on fr->stack across allocation (GC-root safe). */
            uint32_t sref = alloc_string_uninit(vm, out_len);
            if (sref == 0U) {
                fr->sp -= 2U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            obj = get_obj(vm, self_v.v.ref);
            arg_obj = get_obj(vm, arg_v.v.ref);
            jvm_obj_t *dst = get_obj(vm, sref);
            if (obj == NULL || obj->kind != JVM_OBJ_STRING ||
                arg_obj == NULL || arg_obj->kind != JVM_OBJ_STRING ||
                dst == NULL || dst->kind != JVM_OBJ_STRING ||
                dst->count != out_len || dst->data.bytes == NULL ||
                obj->count > out_len || arg_obj->count != out_len - obj->count) {
                fr->sp -= 2U;
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_memcpy(dst->data.bytes, obj->data.bytes, obj->count);
            jvm_memcpy(dst->data.bytes + obj->count, arg_obj->data.bytes, arg_obj->count);
            fr->sp -= 2U;
            *out_rc = frame_push(fr, val_ref(sref));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "charAt") &&
            jvm_slice_eq_cstr(md, mdl, "(I)C")) {
            jvm_val_t idx_v, self_v;
            jvm_status_t rc = frame_pop(fr, &idx_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (idx_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint16_t ch = 0U;
            if (idx_v.v.i < 0 ||
                !mutf8_char_at(obj->data.bytes, obj->count, (uint32_t)idx_v.v.i, &ch)) {
                *out_rc = throw_builtin(vm, "java/lang/StringIndexOutOfBoundsException");
                return 1;
            }
            *out_rc = frame_push(fr, val_int((int32_t)ch));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "substring") &&
            jvm_slice_eq_cstr(md, mdl, "(I)Ljava/lang/String;")) {
            if (fr->sp < 2U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t begin_v = fr->stack[fr->sp - 1U];
            if (begin_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            *out_rc = str_substring_impl(vm, fr, obj, 2U, begin_v.v.i, 0, 0);
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "substring") &&
            jvm_slice_eq_cstr(md, mdl, "(II)Ljava/lang/String;")) {
            if (fr->sp < 3U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t end_v = fr->stack[fr->sp - 1U];
            jvm_val_t begin_v = fr->stack[fr->sp - 2U];
            if (begin_v.kind != JVM_VAL_INT || end_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            *out_rc = str_substring_impl(vm, fr, obj, 3U, begin_v.v.i, 1, end_v.v.i);
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "indexOf") &&
            jvm_slice_eq_cstr(md, mdl, "(I)I")) {
            jvm_val_t ch_v, self_v;
            jvm_status_t rc = frame_pop(fr, &ch_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (ch_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            int32_t found = mutf8_index_of_char(obj->data.bytes, obj->count, ch_v.v.i);
            *out_rc = frame_push(fr, val_int(found));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "lastIndexOf") &&
            jvm_slice_eq_cstr(md, mdl, "(I)I")) {
            jvm_val_t ch_v, self_v;
            jvm_status_t rc = frame_pop(fr, &ch_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (ch_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            int32_t found = mutf8_last_index_of_char(obj->data.bytes, obj->count, ch_v.v.i);
            *out_rc = frame_push(fr, val_int(found));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(md, mdl, "(II)I")) {
            int is_idx = jvm_slice_eq_cstr(mn, mnl, "indexOf");
            int is_last = jvm_slice_eq_cstr(mn, mnl, "lastIndexOf");
            if (is_idx || is_last) {
                jvm_val_t from_v, ch_v, self_v;
                jvm_status_t rc = frame_pop(fr, &from_v);
                if (rc != JVM_OK ||
                    (rc = frame_pop(fr, &ch_v)) != JVM_OK ||
                    (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                    *out_rc = rc;
                    return 1;
                }
                if (from_v.kind != JVM_VAL_INT || ch_v.kind != JVM_VAL_INT) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                int32_t found = is_idx
                    ? mutf8_index_of_char_from(obj->data.bytes, obj->count, ch_v.v.i, from_v.v.i)
                    : mutf8_last_index_of_char_from(obj->data.bytes, obj->count, ch_v.v.i, from_v.v.i);
                *out_rc = frame_push(fr, val_int(found));
                return 1;
            }
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;I)I")) {
            int is_idx = jvm_slice_eq_cstr(mn, mnl, "indexOf");
            int is_last = jvm_slice_eq_cstr(mn, mnl, "lastIndexOf");
            if (is_idx || is_last) {
                jvm_val_t from_v, sub_v, self_v;
                jvm_status_t rc = frame_pop(fr, &from_v);
                if (rc != JVM_OK ||
                    (rc = frame_pop(fr, &sub_v)) != JVM_OK ||
                    (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                    *out_rc = rc;
                    return 1;
                }
                if (from_v.kind != JVM_VAL_INT || sub_v.kind != JVM_VAL_REF) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                if (sub_v.v.ref == 0U) {
                    *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                    return 1;
                }
                jvm_obj_t *sub = get_obj(vm, sub_v.v.ref);
                if (sub == NULL || sub->kind != JVM_OBJ_STRING) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                int32_t found = is_idx
                    ? mutf8_index_of_slice_from(
                          obj->data.bytes, obj->count, sub->data.bytes, sub->count, from_v.v.i)
                    : mutf8_last_index_of_slice_from(
                          obj->data.bytes, obj->count, sub->data.bytes, sub->count, from_v.v.i);
                *out_rc = frame_push(fr, val_int(found));
                return 1;
            }
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "contains") &&
            jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/CharSequence;)Z")) {
            jvm_val_t cs_v, self_v;
            jvm_status_t rc = frame_pop(fr, &cs_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (cs_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (cs_v.v.ref == 0U) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            jvm_obj_t *cs = get_obj(vm, cs_v.v.ref);
            if (cs == NULL) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (cs->kind != JVM_OBJ_STRING && cs->kind != JVM_OBJ_STRINGBUILDER) {
                if (obj_is_assignable_to(vm, cs, (const uint8_t *)"java/lang/CharSequence", 22U)) {
                    *out_rc = JVM_ERR_UNSUPPORTED_OP;
                } else {
                    *out_rc = JVM_ERR_VERIFY;
                }
                return 1;
            }
            int32_t found = mutf8_index_of_slice(
                obj->data.bytes, obj->count, cs->data.bytes, cs->count);
            *out_rc = frame_push(fr, val_int(found >= 0 ? 1 : 0));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "lastIndexOf") &&
            jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;)I")) {
            jvm_val_t sub_v, self_v;
            jvm_status_t rc = frame_pop(fr, &sub_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (sub_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (sub_v.v.ref == 0U) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            jvm_obj_t *sub = get_obj(vm, sub_v.v.ref);
            if (sub == NULL || sub->kind != JVM_OBJ_STRING) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            int32_t found = mutf8_last_index_of_slice(
                obj->data.bytes, obj->count, sub->data.bytes, sub->count);
            *out_rc = frame_push(fr, val_int(found));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "indexOf") &&
            jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;)I")) {
            jvm_val_t sub_v, self_v;
            jvm_status_t rc = frame_pop(fr, &sub_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (sub_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (sub_v.v.ref == 0U) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            jvm_obj_t *sub = get_obj(vm, sub_v.v.ref);
            if (sub == NULL || sub->kind != JVM_OBJ_STRING) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            int32_t found = mutf8_index_of_slice(
                obj->data.bytes, obj->count, sub->data.bytes, sub->count);
            *out_rc = frame_push(fr, val_int(found));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "startsWith") &&
            jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;)Z")) {
            jvm_val_t pfx_v, self_v;
            jvm_status_t rc = frame_pop(fr, &pfx_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (pfx_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (pfx_v.v.ref == 0U) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            jvm_obj_t *pfx = get_obj(vm, pfx_v.v.ref);
            if (pfx == NULL || pfx->kind != JVM_OBJ_STRING) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            int match = 0;
            if (pfx->count == 0U) {
                match = 1;
            } else if (pfx->count <= obj->count &&
                       jvm_memcmp(obj->data.bytes, pfx->data.bytes, pfx->count) == 0) {
                match = 1;
            }
            *out_rc = frame_push(fr, val_int(match));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "startsWith") &&
            jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;I)Z")) {
            jvm_val_t toff_v, pfx_v, self_v;
            jvm_status_t rc = frame_pop(fr, &toff_v);
            if (rc != JVM_OK ||
                (rc = frame_pop(fr, &pfx_v)) != JVM_OK ||
                (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (toff_v.kind != JVM_VAL_INT || pfx_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (pfx_v.v.ref == 0U) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            jvm_obj_t *pfx = get_obj(vm, pfx_v.v.ref);
            if (pfx == NULL || pfx->kind != JVM_OBJ_STRING) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint32_t pfx_u16 = mutf8_utf16_len(pfx->data.bytes, pfx->count);
            if (pfx_u16 > (uint32_t)INT32_MAX) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            int match = 0;
            if (!mutf8_region_matches(
                    obj->data.bytes, obj->count, toff_v.v.i,
                    pfx->data.bytes, pfx->count, 0, (int32_t)pfx_u16,
                    0, &match)) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            *out_rc = frame_push(fr, val_int(match));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "regionMatches") &&
            (jvm_slice_eq_cstr(md, mdl, "(ILjava/lang/String;II)Z") ||
             jvm_slice_eq_cstr(md, mdl, "(ZILjava/lang/String;II)Z"))) {
            int has_ic = jvm_slice_eq_cstr(md, mdl, "(ZILjava/lang/String;II)Z");
            jvm_val_t len_v, ooff_v, other_v, toff_v, self_v;
            jvm_val_t ic_v = { 0 };
            jvm_status_t rc = frame_pop(fr, &len_v);
            if (rc != JVM_OK ||
                (rc = frame_pop(fr, &ooff_v)) != JVM_OK ||
                (rc = frame_pop(fr, &other_v)) != JVM_OK ||
                (rc = frame_pop(fr, &toff_v)) != JVM_OK ||
                (has_ic && (rc = frame_pop(fr, &ic_v)) != JVM_OK) ||
                (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (len_v.kind != JVM_VAL_INT ||
                ooff_v.kind != JVM_VAL_INT ||
                other_v.kind != JVM_VAL_REF ||
                toff_v.kind != JVM_VAL_INT ||
                (has_ic && ic_v.kind != JVM_VAL_INT)) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (other_v.v.ref == 0U) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            jvm_obj_t *other = get_obj(vm, other_v.v.ref);
            if (other == NULL || other->kind != JVM_OBJ_STRING) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            int ignore_case = (has_ic && ic_v.v.i != 0) ? 1 : 0;
            int match = 0;
            if (!mutf8_region_matches(
                    obj->data.bytes, obj->count, toff_v.v.i,
                    other->data.bytes, other->count, ooff_v.v.i,
                    len_v.v.i, ignore_case, &match)) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            *out_rc = frame_push(fr, val_int(match));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "endsWith") &&
            jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;)Z")) {
            jvm_val_t sfx_v, self_v;
            jvm_status_t rc = frame_pop(fr, &sfx_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (sfx_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (sfx_v.v.ref == 0U) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            jvm_obj_t *sfx = get_obj(vm, sfx_v.v.ref);
            if (sfx == NULL || sfx->kind != JVM_OBJ_STRING) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            int match = 0;
            if (sfx->count == 0U) {
                match = 1;
            } else if (sfx->count <= obj->count &&
                       jvm_memcmp(obj->data.bytes + (obj->count - sfx->count),
                                  sfx->data.bytes, sfx->count) == 0) {
                match = 1;
            }
            *out_rc = frame_push(fr, val_int(match));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;)I")) {
            int is_cmp = jvm_slice_eq_cstr(mn, mnl, "compareTo");
            int is_cmp_ic = jvm_slice_eq_cstr(mn, mnl, "compareToIgnoreCase");
            if (is_cmp || is_cmp_ic) {
                jvm_val_t other_v, self_v;
                jvm_status_t rc = frame_pop(fr, &other_v);
                if (rc != JVM_OK || (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                    *out_rc = rc;
                    return 1;
                }
                if (other_v.kind != JVM_VAL_REF) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                if (other_v.v.ref == 0U) {
                    *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                    return 1;
                }
                jvm_obj_t *other = get_obj(vm, other_v.v.ref);
                if (other == NULL || other->kind != JVM_OBJ_STRING) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                int32_t cmp = 0;
                if (!mutf8_compare_utf16_ex(
                        obj->data.bytes, obj->count,
                        other->data.bytes, other->count,
                        is_cmp_ic,
                        &cmp)) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                *out_rc = frame_push(fr, val_int(cmp));
                return 1;
            }
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "equalsIgnoreCase") &&
            jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;)Z")) {
            jvm_val_t other_v, self_v;
            jvm_status_t rc = frame_pop(fr, &other_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (other_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (other_v.v.ref == 0U) {
                /* Per Java SE spec, equalsIgnoreCase(null) returns false. */
                *out_rc = frame_push(fr, val_int(0));
                return 1;
            }
            jvm_obj_t *other = get_obj(vm, other_v.v.ref);
            if (other == NULL || other->kind != JVM_OBJ_STRING) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            int eq = 1;
            if (self_v.v.ref != other_v.v.ref &&
                !mutf8_equals_ignore_case(
                    obj->data.bytes, obj->count,
                    other->data.bytes, other->count,
                    &eq)) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            *out_rc = frame_push(fr, val_int(eq));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "trim") &&
            jvm_slice_eq_cstr(md, mdl, "()Ljava/lang/String;")) {
            if (fr->sp < 1U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            uint32_t start_off = 0U;
            uint32_t end_off = 0U;
            if (!mutf8_trim_bounds(obj->data.bytes, obj->count, &start_off, &end_off)) {
                fr->sp -= 1U;
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (start_off == 0U && end_off == obj->count) {
                /* No leading/trailing code units <= 0x20: leave `this` on stack. */
                *out_rc = JVM_OK;
                return 1;
            }
            uint32_t trim_len = end_off - start_off;
            /* Keep receiver live on fr->stack during allocation in case GC runs. */
            uint32_t sref = alloc_string(
                vm,
                (trim_len > 0U) ? (obj->data.bytes + start_off) : NULL,
                trim_len);
            fr->sp -= 1U;
            if (sref == 0U) {
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            *out_rc = frame_push(fr, val_ref(sref));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "replace") &&
            jvm_slice_eq_cstr(md, mdl, "(CC)Ljava/lang/String;")) {
            if (fr->sp < 3U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t new_v = fr->stack[fr->sp - 1U];
            jvm_val_t old_v = fr->stack[fr->sp - 2U];
            jvm_val_t self_v = fr->stack[fr->sp - 3U];
            if (old_v.kind != JVM_VAL_INT || new_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            /* Drop char args; keep receiver rooted on fr->stack across potential GC. */
            fr->sp -= 2U;
            uint16_t old_c = (uint16_t)((uint32_t)old_v.v.i & 0xFFFFU);
            uint16_t new_c = (uint16_t)((uint32_t)new_v.v.i & 0xFFFFU);
            if (old_c == new_c) {
                *out_rc = JVM_OK;
                return 1;
            }
            uint8_t new_enc[3];
            uint32_t new_enc_len = encode_mutf8_char(new_c, new_enc);
            uint32_t pos = 0U;
            uint32_t out_len = 0U;
            int matched = 0;
            while (pos < obj->count) {
                uint32_t cur_off = pos;
                uint16_t ch = 0U;
                if (!mutf8_decode_next(obj->data.bytes, obj->count, &pos, &ch)) {
                    fr->sp -= 1U;
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                uint32_t add_len = (ch == old_c) ? new_enc_len : (pos - cur_off);
                if (ch == old_c) {
                    matched = 1;
                }
                if (add_len > UINT32_MAX - out_len) {
                    fr->sp -= 1U;
                    *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                    return 1;
                }
                out_len += add_len;
            }
            if (!matched) {
                /* No occurrences: leave `this` on top of stack. */
                *out_rc = JVM_OK;
                return 1;
            }
            uint32_t sref = alloc_string_uninit(vm, out_len);
            if (sref == 0U) {
                fr->sp -= 1U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            obj = get_obj(vm, self_v.v.ref);
            jvm_obj_t *dst = get_obj(vm, sref);
            if (obj == NULL || obj->kind != JVM_OBJ_STRING ||
                dst == NULL || dst->kind != JVM_OBJ_STRING || dst->count != out_len) {
                fr->sp -= 1U;
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            pos = 0U;
            uint32_t wpos = 0U;
            while (pos < obj->count) {
                uint32_t cur_off = pos;
                uint16_t ch = 0U;
                if (!mutf8_decode_next(obj->data.bytes, obj->count, &pos, &ch)) {
                    fr->sp -= 1U;
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                if (ch == old_c) {
                    if (new_enc_len > out_len - wpos) {
                        fr->sp -= 1U;
                        *out_rc = JVM_ERR_VERIFY;
                        return 1;
                    }
                    jvm_memcpy(dst->data.bytes + wpos, new_enc, new_enc_len);
                    wpos += new_enc_len;
                } else {
                    uint32_t slen = pos - cur_off;
                    if (slen > out_len - wpos) {
                        fr->sp -= 1U;
                        *out_rc = JVM_ERR_VERIFY;
                        return 1;
                    }
                    jvm_memcpy(dst->data.bytes + wpos, obj->data.bytes + cur_off, slen);
                    wpos += slen;
                }
            }
            fr->sp -= 1U;
            *out_rc = frame_push(fr, val_ref(sref));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "replace") &&
            jvm_slice_eq_cstr(md, mdl,
                "(Ljava/lang/CharSequence;Ljava/lang/CharSequence;)Ljava/lang/String;")) {
            if (fr->sp < 3U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t repl_v = fr->stack[fr->sp - 1U];
            jvm_val_t tgt_v = fr->stack[fr->sp - 2U];
            jvm_val_t self_v = fr->stack[fr->sp - 3U];
            if (tgt_v.kind != JVM_VAL_REF || repl_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (tgt_v.v.ref == 0U) {
                fr->sp -= 3U;
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            jvm_obj_t *tgt = get_obj(vm, tgt_v.v.ref);
            if (tgt == NULL) {
                fr->sp -= 3U;
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (tgt->kind != JVM_OBJ_STRING && tgt->kind != JVM_OBJ_STRINGBUILDER) {
                fr->sp -= 3U;
                *out_rc = obj_is_assignable_to(vm, tgt, (const uint8_t *)"java/lang/CharSequence", 22U)
                    ? JVM_ERR_UNSUPPORTED_OP
                    : JVM_ERR_VERIFY;
                return 1;
            }
            if (repl_v.v.ref == 0U) {
                fr->sp -= 3U;
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            jvm_obj_t *repl = get_obj(vm, repl_v.v.ref);
            if (repl == NULL) {
                fr->sp -= 3U;
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (repl->kind != JVM_OBJ_STRING && repl->kind != JVM_OBJ_STRINGBUILDER) {
                fr->sp -= 3U;
                *out_rc = obj_is_assignable_to(vm, repl, (const uint8_t *)"java/lang/CharSequence", 22U)
                    ? JVM_ERR_UNSUPPORTED_OP
                    : JVM_ERR_VERIFY;
                return 1;
            }
            /* Keep self_v, tgt_v, and repl_v rooted on fr->stack across potential GC. */
            uint32_t out_len = 0U;
            int empty_tgt = (tgt->count == 0U);
            if (empty_tgt) {
                if (repl->count == 0U) {
                    /* "".replace("","") / "abc".replace("","") -> this */
                    fr->sp -= 2U;
                    *out_rc = JVM_OK;
                    return 1;
                }
                uint32_t pos = 0U;
                uint32_t u16_len = 0U;
                while (pos < obj->count) {
                    uint16_t ch = 0U;
                    if (!mutf8_decode_next(obj->data.bytes, obj->count, &pos, &ch)) {
                        fr->sp -= 3U;
                        *out_rc = JVM_ERR_VERIFY;
                        return 1;
                    }
                    u16_len++;
                }
                uint64_t total = (uint64_t)obj->count +
                                 ((uint64_t)u16_len + 1ULL) * (uint64_t)repl->count;
                if (total > (uint64_t)UINT32_MAX) {
                    fr->sp -= 3U;
                    *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                    return 1;
                }
                out_len = (uint32_t)total;
            } else {
                uint32_t pos = 0U;
                uint32_t matches = 0U;
                if (tgt->count <= obj->count) {
                    while (pos <= obj->count - tgt->count) {
                        if (jvm_memcmp(obj->data.bytes + pos, tgt->data.bytes, tgt->count) == 0) {
                            matches++;
                            if (repl->count > UINT32_MAX - out_len) {
                                fr->sp -= 3U;
                                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                                return 1;
                            }
                            out_len += repl->count;
                            pos += tgt->count;
                        } else {
                            if (out_len == UINT32_MAX) {
                                fr->sp -= 3U;
                                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                                return 1;
                            }
                            out_len += 1U;
                            pos += 1U;
                        }
                    }
                }
                if (matches == 0U) {
                    fr->sp -= 2U;
                    *out_rc = JVM_OK;
                    return 1;
                }
                uint32_t rem = obj->count - pos;
                if (rem > UINT32_MAX - out_len) {
                    fr->sp -= 3U;
                    *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                    return 1;
                }
                out_len += rem;
            }
            uint32_t sref = alloc_string_uninit(vm, out_len);
            if (sref == 0U) {
                fr->sp -= 3U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            obj = get_obj(vm, self_v.v.ref);
            tgt = get_obj(vm, tgt_v.v.ref);
            repl = get_obj(vm, repl_v.v.ref);
            jvm_obj_t *dst = get_obj(vm, sref);
            if (obj == NULL || obj->kind != JVM_OBJ_STRING ||
                tgt == NULL || (tgt->kind != JVM_OBJ_STRING && tgt->kind != JVM_OBJ_STRINGBUILDER) ||
                repl == NULL || (repl->kind != JVM_OBJ_STRING && repl->kind != JVM_OBJ_STRINGBUILDER) ||
                dst == NULL || dst->kind != JVM_OBJ_STRING || dst->count != out_len) {
                fr->sp -= 3U;
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint32_t wpos = 0U;
            if (empty_tgt) {
                if (repl->count > out_len - wpos) {
                    fr->sp -= 3U;
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                jvm_memcpy(dst->data.bytes + wpos, repl->data.bytes, repl->count);
                wpos += repl->count;
                uint32_t pos = 0U;
                while (pos < obj->count) {
                    uint32_t cur_off = pos;
                    uint16_t ch = 0U;
                    if (!mutf8_decode_next(obj->data.bytes, obj->count, &pos, &ch)) {
                        fr->sp -= 3U;
                        *out_rc = JVM_ERR_VERIFY;
                        return 1;
                    }
                    uint32_t slen = pos - cur_off;
                    if (slen > out_len - wpos || repl->count > (out_len - wpos) - slen) {
                        fr->sp -= 3U;
                        *out_rc = JVM_ERR_VERIFY;
                        return 1;
                    }
                    jvm_memcpy(dst->data.bytes + wpos, obj->data.bytes + cur_off, slen);
                    wpos += slen;
                    jvm_memcpy(dst->data.bytes + wpos, repl->data.bytes, repl->count);
                    wpos += repl->count;
                }
            } else {
                uint32_t pos = 0U;
                if (tgt->count <= obj->count) {
                    while (pos <= obj->count - tgt->count) {
                        if (jvm_memcmp(obj->data.bytes + pos, tgt->data.bytes, tgt->count) == 0) {
                            if (repl->count > out_len - wpos) {
                                fr->sp -= 3U;
                                *out_rc = JVM_ERR_VERIFY;
                                return 1;
                            }
                            if (repl->count > 0U) {
                                jvm_memcpy(dst->data.bytes + wpos, repl->data.bytes, repl->count);
                                wpos += repl->count;
                            }
                            pos += tgt->count;
                        } else {
                            if (wpos >= out_len) {
                                fr->sp -= 3U;
                                *out_rc = JVM_ERR_VERIFY;
                                return 1;
                            }
                            dst->data.bytes[wpos++] = obj->data.bytes[pos++];
                        }
                    }
                }
                uint32_t rem = obj->count - pos;
                if (rem > out_len - wpos) {
                    fr->sp -= 3U;
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                if (rem > 0U) {
                    jvm_memcpy(dst->data.bytes + wpos, obj->data.bytes + pos, rem);
                    wpos += rem;
                }
            }
            if (wpos != out_len) {
                fr->sp -= 3U;
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            fr->sp -= 3U;
            *out_rc = frame_push(fr, val_ref(sref));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(md, mdl, "()Ljava/lang/String;")) {
            int is_upper = jvm_slice_eq_cstr(mn, mnl, "toUpperCase");
            int is_lower = jvm_slice_eq_cstr(mn, mnl, "toLowerCase");
            if (is_upper || is_lower) {
                if (fr->sp < 1U) {
                    *out_rc = JVM_ERR_STACK_UNDERFLOW;
                    return 1;
                }
                jvm_val_t self_v = fr->stack[fr->sp - 1U];
                uint32_t pos = 0U;
                int changed = 0;
                while (pos < obj->count) {
                    uint16_t ch = 0U;
                    if (!mutf8_decode_next(obj->data.bytes, obj->count, &pos, &ch)) {
                        fr->sp -= 1U;
                        *out_rc = JVM_ERR_VERIFY;
                        return 1;
                    }
                    if ((is_upper && ch >= (uint16_t)'a' && ch <= (uint16_t)'z') ||
                        (is_lower && ch >= (uint16_t)'A' && ch <= (uint16_t)'Z')) {
                        changed = 1;
                    }
                }
                if (!changed) {
                    /* No ASCII case change: leave `this` on top of stack. */
                    *out_rc = JVM_OK;
                    return 1;
                }
                /* Keep receiver rooted on fr->stack during allocation in case GC runs. */
                uint32_t sref = alloc_string_uninit(vm, obj->count);
                if (sref == 0U) {
                    fr->sp -= 1U;
                    *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                    return 1;
                }
                obj = get_obj(vm, self_v.v.ref);
                jvm_obj_t *dst = get_obj(vm, sref);
                if (obj == NULL || obj->kind != JVM_OBJ_STRING ||
                    dst == NULL || dst->kind != JVM_OBJ_STRING || dst->count != obj->count) {
                    fr->sp -= 1U;
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                for (uint32_t i = 0U; i < obj->count; i++) {
                    uint8_t b = obj->data.bytes[i];
                    if (is_upper && b >= (uint8_t)'a' && b <= (uint8_t)'z') {
                        b = (uint8_t)(b - 0x20U);
                    } else if (is_lower && b >= (uint8_t)'A' && b <= (uint8_t)'Z') {
                        b = (uint8_t)(b + 0x20U);
                    }
                    dst->data.bytes[i] = b;
                }
                fr->sp -= 1U;
                *out_rc = frame_push(fr, val_ref(sref));
                return 1;
            }
        }
        if (jvm_slice_eq_cstr(mn, mnl, "equals") &&
            jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/Object;)Z")) {
            jvm_val_t other_v, self_v;
            jvm_status_t rc = frame_pop(fr, &other_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (other_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            int eq = 0;
            if (other_v.v.ref != 0U) {
                jvm_obj_t *other = get_obj(vm, other_v.v.ref);
                if (other != NULL && other->kind == JVM_OBJ_STRING &&
                    jvm_slice_eq(obj->data.bytes, obj->count, other->data.bytes, other->count)) {
                    eq = 1;
                }
            }
            *out_rc = frame_push(fr, val_int(eq));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "contentEquals") &&
            jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/CharSequence;)Z")) {
            jvm_val_t cs_v, self_v;
            jvm_status_t rc = frame_pop(fr, &cs_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (cs_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            int eq = 0;
            if (cs_v.v.ref != 0U) {
                jvm_obj_t *cs = get_obj(vm, cs_v.v.ref);
                if (cs == NULL) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                if (cs->kind != JVM_OBJ_STRING && cs->kind != JVM_OBJ_STRINGBUILDER) {
                    if (obj_is_assignable_to(vm, cs, (const uint8_t *)"java/lang/CharSequence", 22U)) {
                        *out_rc = JVM_ERR_UNSUPPORTED_OP;
                    } else {
                        *out_rc = JVM_ERR_VERIFY;
                    }
                    return 1;
                }
                eq = jvm_slice_eq(obj->data.bytes, obj->count, cs->data.bytes, cs->count) ? 1 : 0;
            }
            *out_rc = frame_push(fr, val_int(eq));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "toCharArray") &&
            jvm_slice_eq_cstr(md, mdl, "()[C")) {
            if (fr->sp < 1U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t self_v = fr->stack[fr->sp - 1U];
            if (self_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint32_t u16len = mutf8_utf16_len(obj->data.bytes, obj->count);
            if (u16len > (uint32_t)INT32_MAX) {
                fr->sp -= 1U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            /* Keep self_v live on fr->stack across potential GC inside alloc_char_array. */
            uint32_t cref = alloc_char_array(vm, (int32_t)u16len);
            if (cref == 0U) {
                fr->sp -= 1U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            if (u16len > 0U) {
                obj = get_obj(vm, self_v.v.ref);
                jvm_obj_t *carr = get_obj(vm, cref);
                if (obj == NULL || obj->kind != JVM_OBJ_STRING || obj->data.bytes == NULL ||
                    carr == NULL || carr->kind != JVM_OBJ_CHAR_ARRAY ||
                    carr->data.chars == NULL || carr->count != u16len) {
                    fr->sp -= 1U;
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                uint32_t bpos = 0U;
                uint32_t cidx = 0U;
                while (bpos < obj->count && cidx < u16len) {
                    uint16_t ch = 0U;
                    if (!mutf8_decode_next(obj->data.bytes, obj->count, &bpos, &ch)) {
                        fr->sp -= 1U;
                        *out_rc = JVM_ERR_VERIFY;
                        return 1;
                    }
                    carr->data.chars[cidx++] = ch;
                }
                if (bpos != obj->count || cidx != u16len) {
                    fr->sp -= 1U;
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
            }
            fr->stack[fr->sp - 1U] = val_ref(cref);
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/String") &&
            jvm_slice_eq_cstr(mn, mnl, "getChars") &&
            jvm_slice_eq_cstr(md, mdl, "(II[CI)V")) {
            if (fr->sp < 5U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t dst_begin_v = fr->stack[fr->sp - 1U];
            jvm_val_t dst_v = fr->stack[fr->sp - 2U];
            jvm_val_t src_end_v = fr->stack[fr->sp - 3U];
            jvm_val_t src_begin_v = fr->stack[fr->sp - 4U];
            if (src_begin_v.kind != JVM_VAL_INT ||
                src_end_v.kind != JVM_VAL_INT ||
                dst_v.kind != JVM_VAL_REF ||
                dst_begin_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint32_t u16len = mutf8_utf16_len(obj->data.bytes, obj->count);
            if (src_begin_v.v.i < 0 ||
                src_begin_v.v.i > src_end_v.v.i ||
                (uint32_t)src_end_v.v.i > u16len) {
                fr->sp -= 5U;
                *out_rc = throw_builtin(vm, "java/lang/StringIndexOutOfBoundsException");
                return 1;
            }
            if (dst_v.v.ref == 0U) {
                fr->sp -= 5U;
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            jvm_obj_t *dst = get_obj(vm, dst_v.v.ref);
            if (dst == NULL || dst->kind != JVM_OBJ_CHAR_ARRAY) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint32_t sbeg = (uint32_t)src_begin_v.v.i;
            uint32_t send = (uint32_t)src_end_v.v.i;
            uint32_t copy_len = send - sbeg;
            if (dst_begin_v.v.i < 0 ||
                (uint32_t)dst_begin_v.v.i > dst->count ||
                copy_len > dst->count - (uint32_t)dst_begin_v.v.i) {
                fr->sp -= 5U;
                *out_rc = throw_builtin(vm, "java/lang/ArrayIndexOutOfBoundsException");
                return 1;
            }
            if (copy_len > 0U) {
                if (obj->data.bytes == NULL || dst->data.chars == NULL) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                uint32_t byte_off = 0U;
                uint32_t byte_len = 0U;
                if (!mutf8_substr_bytes(obj->data.bytes, obj->count,
                                        sbeg, send, &byte_off, &byte_len)) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                uint32_t bpos = byte_off;
                uint32_t bend = byte_off + byte_len;
                uint32_t didx = (uint32_t)dst_begin_v.v.i;
                uint32_t copied = 0U;
                while (bpos < bend && copied < copy_len) {
                    uint16_t ch = 0U;
                    if (!mutf8_decode_next(obj->data.bytes, obj->count, &bpos, &ch)) {
                        *out_rc = JVM_ERR_VERIFY;
                        return 1;
                    }
                    dst->data.chars[didx + copied] = ch;
                    copied++;
                }
                if (bpos != bend || copied != copy_len) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
            }
            fr->sp -= 5U;
            *out_rc = JVM_OK;
            return 1;
        }
    }

    if (obj->kind == JVM_OBJ_STRINGBUILDER &&
        (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") ||
         jvm_slice_eq_cstr(cn, cnl, "java/lang/Object"))) {
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "length") &&
            jvm_slice_eq_cstr(md, mdl, "()I")) {
            jvm_val_t self_v;
            jvm_status_t rc = frame_pop(fr, &self_v);
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            uint32_t u16len = mutf8_utf16_len(obj->data.bytes, obj->count);
            *out_rc = frame_push(fr, val_int((int32_t)u16len));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "capacity") &&
            jvm_slice_eq_cstr(md, mdl, "()I")) {
            jvm_val_t self_v;
            jvm_status_t rc = frame_pop(fr, &self_v);
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            *out_rc = frame_push(fr, val_int((int32_t)obj->payload_size));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "ensureCapacity") &&
            jvm_slice_eq_cstr(md, mdl, "(I)V")) {
            if (fr->sp < 2U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t min_v = fr->stack[fr->sp - 1U];
            jvm_val_t self_v = fr->stack[fr->sp - 2U];
            if (self_v.kind != JVM_VAL_REF || min_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (min_v.v.i <= 0) {
                fr->sp -= 2U;
                *out_rc = JVM_OK;
                return 1;
            }
            uint32_t target = ((uint32_t)min_v.v.i > JVM_MAX_STRINGBUILDER_CAP)
                ? JVM_MAX_STRINGBUILDER_CAP
                : (uint32_t)min_v.v.i;
            if ((size_t)target <= obj->payload_size) {
                fr->sp -= 2U;
                *out_rc = JVM_OK;
                return 1;
            }
            /* Keep self_v live on fr->stack across potential GC inside sb_ensure_cap. */
            jvm_status_t rc = sb_ensure_cap(vm, self_v.v.ref, target);
            fr->sp -= 2U;
            if (rc == JVM_ERR_OOM) {
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            *out_rc = rc;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "trimToSize") &&
            jvm_slice_eq_cstr(md, mdl, "()V")) {
            jvm_val_t self_v;
            jvm_status_t rc = frame_pop(fr, &self_v);
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (self_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (obj->count == 0U) {
                if (obj->payload_size > 0U) {
                    vm_payload_free(vm, obj->payload_offset, obj->payload_size);
                    obj->payload_offset = 0U;
                    obj->payload_size = 0U;
                    obj->data.bytes = NULL;
                }
            } else {
                size_t trimmed_sz = 0U;
                if (align_up_payload((size_t)obj->count, &trimmed_sz) &&
                    trimmed_sz < obj->payload_size) {
                    vm_payload_free(vm,
                                    obj->payload_offset + trimmed_sz,
                                    obj->payload_size - trimmed_sz);
                    obj->payload_size = trimmed_sz;
                }
            }
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "charAt") &&
            jvm_slice_eq_cstr(md, mdl, "(I)C")) {
            jvm_val_t idx_v, self_v;
            jvm_status_t rc = frame_pop(fr, &idx_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (idx_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint16_t ch = 0U;
            if (idx_v.v.i < 0 ||
                !mutf8_char_at(obj->data.bytes, obj->count, (uint32_t)idx_v.v.i, &ch)) {
                *out_rc = throw_builtin(vm, "java/lang/StringIndexOutOfBoundsException");
                return 1;
            }
            *out_rc = frame_push(fr, val_int((int32_t)ch));
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "setCharAt") &&
            jvm_slice_eq_cstr(md, mdl, "(IC)V")) {
            if (fr->sp < 3U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t ch_v = fr->stack[fr->sp - 1U];
            jvm_val_t idx_v = fr->stack[fr->sp - 2U];
            jvm_val_t self_v = fr->stack[fr->sp - 3U];
            if (idx_v.kind != JVM_VAL_INT || ch_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            /* Keep self_v live on fr->stack across potential GC inside sb_set_char_at. */
            jvm_status_t rc = sb_set_char_at(
                vm, self_v.v.ref, idx_v.v.i,
                (uint16_t)((uint32_t)ch_v.v.i & 0xFFFFU));
            fr->sp -= 3U;
            if (rc == JVM_ERR_INVALID_ARG) {
                *out_rc = throw_builtin(vm, "java/lang/StringIndexOutOfBoundsException");
                return 1;
            }
            if (rc == JVM_ERR_OOM) {
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            *out_rc = rc;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "substring") &&
            jvm_slice_eq_cstr(md, mdl, "(I)Ljava/lang/String;")) {
            if (fr->sp < 2U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t begin_v = fr->stack[fr->sp - 1U];
            if (begin_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            *out_rc = str_substring_impl(vm, fr, obj, 2U, begin_v.v.i, 0, 0);
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "substring") &&
            jvm_slice_eq_cstr(md, mdl, "(II)Ljava/lang/String;")) {
            if (fr->sp < 3U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t end_v = fr->stack[fr->sp - 1U];
            jvm_val_t begin_v = fr->stack[fr->sp - 2U];
            if (begin_v.kind != JVM_VAL_INT || end_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            *out_rc = str_substring_impl(vm, fr, obj, 3U, begin_v.v.i, 1, end_v.v.i);
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "append") &&
            (jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;)Ljava/lang/StringBuilder;") ||
             jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;"))) {
            int is_cs = jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/CharSequence;)Ljava/lang/StringBuilder;");
            if (fr->sp < 2U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t arg_v = fr->stack[fr->sp - 1U];
            jvm_val_t self_v = fr->stack[fr->sp - 2U];
            if (arg_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_status_t rc;
            if (arg_v.v.ref == 0U) {
                /* Per Java SE spec, append((String/CharSequence)null) appends "null". */
                rc = sb_append_bytes(vm, self_v.v.ref, (const uint8_t *)"null", 4U, 0, 0U);
            } else {
                jvm_obj_t *cs = get_obj(vm, arg_v.v.ref);
                if (cs == NULL) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                if (is_cs) {
                    if (cs->kind != JVM_OBJ_STRING && cs->kind != JVM_OBJ_STRINGBUILDER) {
                        if (obj_is_assignable_to(vm, cs, (const uint8_t *)"java/lang/CharSequence", 22U)) {
                            *out_rc = JVM_ERR_UNSUPPORTED_OP;
                        } else {
                            *out_rc = JVM_ERR_VERIFY;
                        }
                        return 1;
                    }
                } else if (cs->kind != JVM_OBJ_STRING) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                /* Keep both self_v and arg_v on fr->stack across potential GC (also handles self.append(self)). */
                rc = sb_append_bytes(vm, self_v.v.ref, NULL, cs->count, 1, arg_v.v.ref);
            }
            if (rc == JVM_ERR_OOM) {
                fr->sp -= 2U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            /* Drop argument, leaving `this` (StringBuilder) on top of stack. */
            fr->sp -= 1U;
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "append") &&
            jvm_slice_eq_cstr(md, mdl, "([C)Ljava/lang/StringBuilder;")) {
            if (fr->sp < 2U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t arr_v = fr->stack[fr->sp - 1U];
            jvm_val_t self_v = fr->stack[fr->sp - 2U];
            if (arr_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_status_t rc;
            if (arr_v.v.ref == 0U) {
                /* Per Java SE spec, append((char[])null) appends "null". */
                rc = sb_append_bytes(vm, self_v.v.ref, (const uint8_t *)"null", 4U, 0, 0U);
            } else {
                jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
                if (arr == NULL || arr->kind != JVM_OBJ_CHAR_ARRAY) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                /* Keep self_v and arr_v live on fr->stack across potential GC. */
                rc = sb_insert_chars_at(vm, self_v.v.ref, 1, 0, arr_v.v.ref, 0U, arr->count);
            }
            if (rc == JVM_ERR_OOM) {
                fr->sp -= 2U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            fr->sp -= 1U;
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "append") &&
            jvm_slice_eq_cstr(md, mdl, "([CII)Ljava/lang/StringBuilder;")) {
            if (fr->sp < 4U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t len_v = fr->stack[fr->sp - 1U];
            jvm_val_t off_v = fr->stack[fr->sp - 2U];
            jvm_val_t arr_v = fr->stack[fr->sp - 3U];
            jvm_val_t self_v = fr->stack[fr->sp - 4U];
            if (arr_v.kind != JVM_VAL_REF ||
                off_v.kind != JVM_VAL_INT ||
                len_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (arr_v.v.ref == 0U) {
                fr->sp -= 4U;
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
            if (arr == NULL || arr->kind != JVM_OBJ_CHAR_ARRAY) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (off_v.v.i < 0 || len_v.v.i < 0 ||
                (uint32_t)off_v.v.i > arr->count ||
                (uint32_t)len_v.v.i > arr->count - (uint32_t)off_v.v.i) {
                fr->sp -= 4U;
                *out_rc = throw_builtin(vm, "java/lang/IndexOutOfBoundsException");
                return 1;
            }
            /* Keep self_v and arr_v live on fr->stack across potential GC. */
            jvm_status_t rc = sb_insert_chars_at(
                vm, self_v.v.ref, 1, 0,
                arr_v.v.ref, (uint32_t)off_v.v.i, (uint32_t)len_v.v.i);
            if (rc == JVM_ERR_OOM) {
                fr->sp -= 4U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            fr->sp -= 3U;
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "append") &&
            jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/CharSequence;II)Ljava/lang/StringBuilder;")) {
            if (fr->sp < 4U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t end_v = fr->stack[fr->sp - 1U];
            jvm_val_t start_v = fr->stack[fr->sp - 2U];
            jvm_val_t arg_v = fr->stack[fr->sp - 3U];
            jvm_val_t self_v = fr->stack[fr->sp - 4U];
            if (arg_v.kind != JVM_VAL_REF ||
                start_v.kind != JVM_VAL_INT ||
                end_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_status_t rc = JVM_OK;
            if (arg_v.v.ref == 0U) {
                /* Per Java SE spec, append((CharSequence)null, start, end) slices "null". */
                if (start_v.v.i < 0 || end_v.v.i < 0 ||
                    start_v.v.i > end_v.v.i || end_v.v.i > 4) {
                    fr->sp -= 4U;
                    *out_rc = throw_builtin(vm, "java/lang/IndexOutOfBoundsException");
                    return 1;
                }
                uint32_t slice_len = (uint32_t)(end_v.v.i - start_v.v.i);
                if (slice_len > 0U) {
                    static const uint8_t null_lit[4] = { 'n', 'u', 'l', 'l' };
                    rc = sb_append_bytes_at(
                        vm, self_v.v.ref,
                        null_lit + (uint32_t)start_v.v.i, slice_len,
                        0, 0U, 0U);
                }
            } else {
                jvm_obj_t *cs = get_obj(vm, arg_v.v.ref);
                if (cs == NULL) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                if (cs->kind != JVM_OBJ_STRING && cs->kind != JVM_OBJ_STRINGBUILDER) {
                    if (obj_is_assignable_to(vm, cs, (const uint8_t *)"java/lang/CharSequence", 22U)) {
                        *out_rc = JVM_ERR_UNSUPPORTED_OP;
                    } else {
                        *out_rc = JVM_ERR_VERIFY;
                    }
                    return 1;
                }
                uint32_t cs_u16 = mutf8_utf16_len(cs->data.bytes, cs->count);
                if (start_v.v.i < 0 || end_v.v.i < 0 ||
                    start_v.v.i > end_v.v.i || (uint32_t)end_v.v.i > cs_u16) {
                    fr->sp -= 4U;
                    *out_rc = throw_builtin(vm, "java/lang/IndexOutOfBoundsException");
                    return 1;
                }
                uint32_t src_off = 0U;
                uint32_t src_len = 0U;
                if (!mutf8_substr_bytes(
                        cs->data.bytes, cs->count,
                        (uint32_t)start_v.v.i, (uint32_t)end_v.v.i,
                        &src_off, &src_len)) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                /* Keep self_v and arg_v on fr->stack across potential GC (handles self.append(self, s, e)). */
                if (src_len > 0U) {
                    rc = sb_append_bytes_at(
                        vm, self_v.v.ref, NULL, src_len,
                        1, arg_v.v.ref, src_off);
                }
            }
            if (rc == JVM_ERR_OOM) {
                fr->sp -= 4U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            /* Drop (cs, start, end), leaving `this` (StringBuilder) on top of stack. */
            fr->sp -= 3U;
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "append") &&
            jvm_slice_eq_cstr(md, mdl, "(I)Ljava/lang/StringBuilder;")) {
            if (fr->sp < 2U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t arg_v = fr->stack[fr->sp - 1U];
            jvm_val_t self_v = fr->stack[fr->sp - 2U];
            if (arg_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint8_t num_buf[16];
            uint32_t num_len = fmt_i32_dec(arg_v.v.i, num_buf);
            jvm_status_t rc = sb_append_bytes(vm, self_v.v.ref, num_buf, num_len, 0, 0U);
            if (rc == JVM_ERR_OOM) {
                fr->sp -= 2U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            /* Drop argument, leaving `this` (StringBuilder) on top of stack. */
            fr->sp -= 1U;
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "append") &&
            jvm_slice_eq_cstr(md, mdl, "(J)Ljava/lang/StringBuilder;")) {
            if (fr->sp < 2U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t arg_v = fr->stack[fr->sp - 1U];
            jvm_val_t self_v = fr->stack[fr->sp - 2U];
            if (arg_v.kind != JVM_VAL_LONG) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint8_t num_buf[24];
            uint32_t num_len = fmt_i64_dec(arg_v.v.l, num_buf);
            jvm_status_t rc = sb_append_bytes(vm, self_v.v.ref, num_buf, num_len, 0, 0U);
            if (rc == JVM_ERR_OOM) {
                fr->sp -= 2U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            fr->sp -= 1U;
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "append") &&
            jvm_slice_eq_cstr(md, mdl, "(C)Ljava/lang/StringBuilder;")) {
            if (fr->sp < 2U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t arg_v = fr->stack[fr->sp - 1U];
            jvm_val_t self_v = fr->stack[fr->sp - 2U];
            if (arg_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint8_t enc_buf[3];
            uint32_t enc_len = encode_mutf8_char(
                (uint16_t)((uint32_t)arg_v.v.i & 0xFFFFU), enc_buf);
            jvm_status_t rc = sb_append_bytes(vm, self_v.v.ref, enc_buf, enc_len, 0, 0U);
            if (rc == JVM_ERR_OOM) {
                fr->sp -= 2U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            fr->sp -= 1U;
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "append") &&
            jvm_slice_eq_cstr(md, mdl, "(Z)Ljava/lang/StringBuilder;")) {
            if (fr->sp < 2U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t arg_v = fr->stack[fr->sp - 1U];
            jvm_val_t self_v = fr->stack[fr->sp - 2U];
            if (arg_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint32_t lit_len = 0U;
            const uint8_t *lit = bool_bytes(arg_v.v.i, &lit_len);
            /* Keep self_v live on fr->stack across potential GC inside sb_append_bytes. */
            jvm_status_t rc = sb_append_bytes(vm, self_v.v.ref, lit, lit_len, 0, 0U);
            if (rc == JVM_ERR_OOM) {
                fr->sp -= 2U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            fr->sp -= 1U;
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "delete") &&
            jvm_slice_eq_cstr(md, mdl, "(II)Ljava/lang/StringBuilder;")) {
            if (fr->sp < 3U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t end_v = fr->stack[fr->sp - 1U];
            jvm_val_t start_v = fr->stack[fr->sp - 2U];
            if (start_v.kind != JVM_VAL_INT || end_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint32_t cur_len = mutf8_utf16_len(obj->data.bytes, obj->count);
            if (start_v.v.i < 0 || (uint32_t)start_v.v.i > cur_len ||
                start_v.v.i > end_v.v.i) {
                fr->sp -= 3U;
                *out_rc = throw_builtin(vm, "java/lang/StringIndexOutOfBoundsException");
                return 1;
            }
            uint32_t start = (uint32_t)start_v.v.i;
            uint32_t end = (uint32_t)end_v.v.i;
            if (end > cur_len) {
                end = cur_len;
            }
            if (start < end) {
                uint32_t del_off = 0U;
                uint32_t del_len = 0U;
                if (!mutf8_substr_bytes(obj->data.bytes, obj->count,
                                        start, end, &del_off, &del_len)) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                uint32_t tail_off = del_off + del_len;
                uint32_t tail_len = obj->count - tail_off;
                for (uint32_t i = 0U; i < tail_len; i++) {
                    obj->data.bytes[del_off + i] = obj->data.bytes[tail_off + i];
                }
                obj->count -= del_len;
            }
            /* Drop (start, end), leaving `this` (StringBuilder) on top of stack. */
            fr->sp -= 2U;
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "replace") &&
            jvm_slice_eq_cstr(md, mdl, "(IILjava/lang/String;)Ljava/lang/StringBuilder;")) {
            if (fr->sp < 4U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t str_v = fr->stack[fr->sp - 1U];
            jvm_val_t end_v = fr->stack[fr->sp - 2U];
            jvm_val_t start_v = fr->stack[fr->sp - 3U];
            jvm_val_t self_v = fr->stack[fr->sp - 4U];
            if (start_v.kind != JVM_VAL_INT ||
                end_v.kind != JVM_VAL_INT ||
                str_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint32_t cur_len = mutf8_utf16_len(obj->data.bytes, obj->count);
            if (start_v.v.i < 0 || (uint32_t)start_v.v.i > cur_len ||
                start_v.v.i > end_v.v.i) {
                fr->sp -= 4U;
                *out_rc = throw_builtin(vm, "java/lang/StringIndexOutOfBoundsException");
                return 1;
            }
            if (str_v.v.ref == 0U) {
                fr->sp -= 4U;
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            /* Keep self_v and str_v live on fr->stack across potential GC inside sb_replace_str. */
            jvm_status_t rc = sb_replace_str(
                vm, self_v.v.ref, start_v.v.i, end_v.v.i, str_v.v.ref);
            if (rc == JVM_ERR_INVALID_ARG) {
                fr->sp -= 4U;
                *out_rc = throw_builtin(vm, "java/lang/StringIndexOutOfBoundsException");
                return 1;
            }
            if (rc == JVM_ERR_OOM) {
                fr->sp -= 4U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            /* Drop (start, end, str), leaving `this` (StringBuilder) on top of stack. */
            fr->sp -= 3U;
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "setLength") &&
            jvm_slice_eq_cstr(md, mdl, "(I)V")) {
            if (fr->sp < 2U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t len_v = fr->stack[fr->sp - 1U];
            jvm_val_t self_v = fr->stack[fr->sp - 2U];
            if (len_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            /* Keep self_v on fr->stack across potential GC during buffer growth. */
            jvm_status_t rc = sb_set_length(vm, self_v.v.ref, len_v.v.i);
            fr->sp -= 2U;
            if (rc == JVM_ERR_INVALID_ARG) {
                *out_rc = throw_builtin(vm, "java/lang/StringIndexOutOfBoundsException");
                return 1;
            }
            if (rc == JVM_ERR_OOM) {
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            *out_rc = rc;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "reverse") &&
            jvm_slice_eq_cstr(md, mdl, "()Ljava/lang/StringBuilder;")) {
            if (fr->sp < 1U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            if (!mutf8_reverse_inplace(obj->data.bytes, obj->count)) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            /* Leave `this` (StringBuilder) on top of stack. */
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "insert") &&
            jvm_slice_eq_cstr(md, mdl, "(ILjava/lang/String;)Ljava/lang/StringBuilder;")) {
            if (fr->sp < 3U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t str_v = fr->stack[fr->sp - 1U];
            jvm_val_t off_v = fr->stack[fr->sp - 2U];
            jvm_val_t self_v = fr->stack[fr->sp - 3U];
            if (off_v.kind != JVM_VAL_INT || str_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_status_t rc;
            if (str_v.v.ref == 0U) {
                /* Per Java SE spec, insert(offset, (String)null) inserts "null". */
                rc = sb_insert_bytes(vm, self_v.v.ref, off_v.v.i,
                                     (const uint8_t *)"null", 4U, 0, 0U);
            } else {
                jvm_obj_t *s_obj = get_obj(vm, str_v.v.ref);
                if (s_obj == NULL || s_obj->kind != JVM_OBJ_STRING) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                /* Keep self_v and str_v live on fr->stack across potential GC. */
                rc = sb_insert_bytes(vm, self_v.v.ref, off_v.v.i,
                                     NULL, s_obj->count, 1, str_v.v.ref);
            }
            if (rc == JVM_ERR_INVALID_ARG) {
                fr->sp -= 3U;
                *out_rc = throw_builtin(vm, "java/lang/StringIndexOutOfBoundsException");
                return 1;
            }
            if (rc == JVM_ERR_OOM) {
                fr->sp -= 3U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            /* Drop (offset, str), leaving `this` (StringBuilder) on top of stack. */
            fr->sp -= 2U;
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "insert") &&
            jvm_slice_eq_cstr(md, mdl, "(I[C)Ljava/lang/StringBuilder;")) {
            if (fr->sp < 3U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t arr_v = fr->stack[fr->sp - 1U];
            jvm_val_t off_v = fr->stack[fr->sp - 2U];
            jvm_val_t self_v = fr->stack[fr->sp - 3U];
            if (off_v.kind != JVM_VAL_INT || arr_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_status_t rc;
            if (arr_v.v.ref == 0U) {
                /* Per Java SE spec, insert(offset, (char[])null) inserts "null" (offset checked first). */
                rc = sb_insert_bytes(vm, self_v.v.ref, off_v.v.i,
                                     (const uint8_t *)"null", 4U, 0, 0U);
            } else {
                jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
                if (arr == NULL || arr->kind != JVM_OBJ_CHAR_ARRAY) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                /* Keep self_v and arr_v live on fr->stack across potential GC. */
                rc = sb_insert_chars_at(vm, self_v.v.ref, 0, off_v.v.i,
                                        arr_v.v.ref, 0U, arr->count);
            }
            if (rc == JVM_ERR_INVALID_ARG) {
                fr->sp -= 3U;
                *out_rc = throw_builtin(vm, "java/lang/StringIndexOutOfBoundsException");
                return 1;
            }
            if (rc == JVM_ERR_OOM) {
                fr->sp -= 3U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            fr->sp -= 2U;
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "insert") &&
            jvm_slice_eq_cstr(md, mdl, "(ILjava/lang/CharSequence;II)Ljava/lang/StringBuilder;")) {
            if (fr->sp < 5U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t end_v = fr->stack[fr->sp - 1U];
            jvm_val_t start_v = fr->stack[fr->sp - 2U];
            jvm_val_t cs_v = fr->stack[fr->sp - 3U];
            jvm_val_t off_v = fr->stack[fr->sp - 4U];
            jvm_val_t self_v = fr->stack[fr->sp - 5U];
            if (off_v.kind != JVM_VAL_INT ||
                cs_v.kind != JVM_VAL_REF ||
                start_v.kind != JVM_VAL_INT ||
                end_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint32_t cur_len = mutf8_utf16_len(obj->data.bytes, obj->count);
            if (off_v.v.i < 0 || (uint32_t)off_v.v.i > cur_len) {
                fr->sp -= 5U;
                *out_rc = throw_builtin(vm, "java/lang/IndexOutOfBoundsException");
                return 1;
            }
            jvm_status_t rc = JVM_OK;
            if (cs_v.v.ref == 0U) {
                /* Per Java SE spec, insert(offset, (CharSequence)null, start, end) slices "null". */
                if (start_v.v.i < 0 || end_v.v.i < 0 ||
                    start_v.v.i > end_v.v.i || end_v.v.i > 4) {
                    fr->sp -= 5U;
                    *out_rc = throw_builtin(vm, "java/lang/IndexOutOfBoundsException");
                    return 1;
                }
                uint32_t slice_len = (uint32_t)(end_v.v.i - start_v.v.i);
                if (slice_len > 0U) {
                    static const uint8_t null_lit[4] = { 'n', 'u', 'l', 'l' };
                    rc = sb_insert_bytes_at(
                        vm, self_v.v.ref, off_v.v.i,
                        null_lit + (uint32_t)start_v.v.i, slice_len,
                        0, 0U, 0U);
                }
            } else {
                jvm_obj_t *cs = get_obj(vm, cs_v.v.ref);
                if (cs == NULL) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                if (cs->kind != JVM_OBJ_STRING && cs->kind != JVM_OBJ_STRINGBUILDER) {
                    if (obj_is_assignable_to(vm, cs, (const uint8_t *)"java/lang/CharSequence", 22U)) {
                        *out_rc = JVM_ERR_UNSUPPORTED_OP;
                    } else {
                        *out_rc = JVM_ERR_VERIFY;
                    }
                    return 1;
                }
                uint32_t cs_u16 = mutf8_utf16_len(cs->data.bytes, cs->count);
                if (start_v.v.i < 0 || end_v.v.i < 0 ||
                    start_v.v.i > end_v.v.i || (uint32_t)end_v.v.i > cs_u16) {
                    fr->sp -= 5U;
                    *out_rc = throw_builtin(vm, "java/lang/IndexOutOfBoundsException");
                    return 1;
                }
                uint32_t src_off = 0U;
                uint32_t src_len = 0U;
                if (!mutf8_substr_bytes(
                        cs->data.bytes, cs->count,
                        (uint32_t)start_v.v.i, (uint32_t)end_v.v.i,
                        &src_off, &src_len)) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                /* Keep self_v and cs_v live on fr->stack across potential GC (handles self-aliasing). */
                if (src_len > 0U) {
                    rc = sb_insert_bytes_at(
                        vm, self_v.v.ref, off_v.v.i, NULL, src_len,
                        1, cs_v.v.ref, src_off);
                }
            }
            if (rc == JVM_ERR_INVALID_ARG) {
                fr->sp -= 5U;
                *out_rc = throw_builtin(vm, "java/lang/IndexOutOfBoundsException");
                return 1;
            }
            if (rc == JVM_ERR_OOM) {
                fr->sp -= 5U;
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            /* Drop (offset, cs, start, end), leaving `this` (StringBuilder) on top of stack. */
            fr->sp -= 4U;
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
            jvm_slice_eq_cstr(mn, mnl, "insert")) {
            int is_int = jvm_slice_eq_cstr(md, mdl, "(II)Ljava/lang/StringBuilder;");
            int is_long = jvm_slice_eq_cstr(md, mdl, "(IJ)Ljava/lang/StringBuilder;");
            int is_char = jvm_slice_eq_cstr(md, mdl, "(IC)Ljava/lang/StringBuilder;");
            int is_bool = jvm_slice_eq_cstr(md, mdl, "(IZ)Ljava/lang/StringBuilder;");
            if (is_int || is_long || is_char || is_bool) {
                if (fr->sp < 3U) {
                    *out_rc = JVM_ERR_STACK_UNDERFLOW;
                    return 1;
                }
                jvm_val_t val_v = fr->stack[fr->sp - 1U];
                jvm_val_t off_v = fr->stack[fr->sp - 2U];
                jvm_val_t self_v = fr->stack[fr->sp - 3U];
                if (off_v.kind != JVM_VAL_INT ||
                    (is_long ? (val_v.kind != JVM_VAL_LONG) : (val_v.kind != JVM_VAL_INT))) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                uint8_t fmt_buf[24];
                const uint8_t *ins_ptr = fmt_buf;
                uint32_t ins_len = 0U;
                if (is_int) {
                    ins_len = fmt_i32_dec(val_v.v.i, fmt_buf);
                } else if (is_long) {
                    ins_len = fmt_i64_dec(val_v.v.l, fmt_buf);
                } else if (is_bool) {
                    ins_ptr = bool_bytes(val_v.v.i, &ins_len);
                } else {
                    ins_len = encode_mutf8_char(
                        (uint16_t)((uint32_t)val_v.v.i & 0xFFFFU), fmt_buf);
                }
                /* Keep self_v live on fr->stack across potential GC inside sb_insert_bytes. */
                jvm_status_t rc = sb_insert_bytes(
                    vm, self_v.v.ref, off_v.v.i, ins_ptr, ins_len, 0, 0U);
                if (rc == JVM_ERR_INVALID_ARG) {
                    fr->sp -= 3U;
                    *out_rc = throw_builtin(vm, "java/lang/StringIndexOutOfBoundsException");
                    return 1;
                }
                if (rc == JVM_ERR_OOM) {
                    fr->sp -= 3U;
                    *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                    return 1;
                }
                if (rc != JVM_OK) {
                    *out_rc = rc;
                    return 1;
                }
                /* Drop (offset, val), leaving `this` (StringBuilder) on top of stack. */
                fr->sp -= 2U;
                *out_rc = JVM_OK;
                return 1;
            }
        }
        if (jvm_slice_eq_cstr(mn, mnl, "toString") &&
            jvm_slice_eq_cstr(md, mdl, "()Ljava/lang/String;")) {
            if (fr->sp < 1U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            /* Keep receiver live on fr->stack during allocation in case GC runs. */
            uint32_t sref = alloc_string(vm, obj->data.bytes, obj->count);
            fr->sp -= 1U;
            if (sref == 0U) {
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            *out_rc = frame_push(fr, val_ref(sref));
            return 1;
        }
    }

    if (obj->kind == JVM_OBJ_CLASS &&
        (jvm_slice_eq_cstr(cn, cnl, "java/lang/Class") ||
         jvm_slice_eq_cstr(cn, cnl, "java/lang/Object"))) {
        if (jvm_slice_eq_cstr(cn, cnl, "java/lang/Class") &&
            jvm_slice_eq_cstr(mn, mnl, "getName") &&
            jvm_slice_eq_cstr(md, mdl, "()Ljava/lang/String;")) {
            jvm_val_t self_v;
            jvm_status_t rc = frame_pop(fr, &self_v);
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            uint8_t name_buf[JVM_MAX_NAME_LEN];
            size_t nlen = jvm_strlen(obj->builtin_class);
            if (nlen >= sizeof(name_buf)) {
                nlen = sizeof(name_buf) - 1U;
            }
            for (size_t i = 0; i < nlen; i++) {
                uint8_t ch = (uint8_t)obj->builtin_class[i];
                name_buf[i] = (ch == '/') ? (uint8_t)'.' : ch;
            }
            uint32_t sref = alloc_string(vm, name_buf, (uint16_t)nlen);
            if (sref == 0U) {
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            *out_rc = frame_push(fr, val_ref(sref));
            return 1;
        }
        if (jvm_slice_eq_cstr(mn, mnl, "equals") &&
            jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/Object;)Z")) {
            jvm_val_t other_v, self_v;
            jvm_status_t rc = frame_pop(fr, &other_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (other_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            int eq = 0;
            if (other_v.v.ref != 0U) {
                jvm_obj_t *other = get_obj(vm, other_v.v.ref);
                if (other != NULL && other->kind == JVM_OBJ_CLASS &&
                    jvm_slice_eq(
                        (const uint8_t *)obj->builtin_class, jvm_strlen(obj->builtin_class),
                        (const uint8_t *)other->builtin_class, jvm_strlen(other->builtin_class))) {
                    eq = 1;
                }
            }
            *out_rc = frame_push(fr, val_int(eq));
            return 1;
        }
    }

    if (obj->kind == JVM_OBJ_BOXED) {
        const char *bc = boxed_class_name(obj->elem_atype);
        if (bc == NULL) {
            return 0;
        }
        int is_self = jvm_slice_eq_cstr(cn, cnl, bc);
        int is_obj = !is_self && jvm_slice_eq_cstr(cn, cnl, "java/lang/Object");
        int is_num = !is_self && !is_obj &&
                     is_numeric_boxed_atype(obj->elem_atype) &&
                     jvm_slice_eq_cstr(cn, cnl, "java/lang/Number");
        if (!is_self && !is_obj && !is_num) {
            return 0;
        }
        uint8_t atype = obj->elem_atype;
        int64_t val = obj->data.boxed_val;
        if ((is_self || is_num) && is_numeric_boxed_atype(atype)) {
            if (jvm_slice_eq_cstr(mn, mnl, "byteValue") &&
                jvm_slice_eq_cstr(md, mdl, "()B")) {
                jvm_val_t self_v;
                jvm_status_t rc = frame_pop(fr, &self_v);
                if (rc != JVM_OK) { *out_rc = rc; return 1; }
                int32_t res = (int32_t)(int8_t)(uint8_t)((uint64_t)val & 0xFFULL);
                *out_rc = frame_push(fr, val_int(res));
                return 1;
            }
            if (jvm_slice_eq_cstr(mn, mnl, "shortValue") &&
                jvm_slice_eq_cstr(md, mdl, "()S")) {
                jvm_val_t self_v;
                jvm_status_t rc = frame_pop(fr, &self_v);
                if (rc != JVM_OK) { *out_rc = rc; return 1; }
                int32_t res = (int32_t)(int16_t)(uint16_t)((uint64_t)val & 0xFFFFULL);
                *out_rc = frame_push(fr, val_int(res));
                return 1;
            }
            if (jvm_slice_eq_cstr(mn, mnl, "intValue") &&
                jvm_slice_eq_cstr(md, mdl, "()I")) {
                jvm_val_t self_v;
                jvm_status_t rc = frame_pop(fr, &self_v);
                if (rc != JVM_OK) { *out_rc = rc; return 1; }
                int32_t res = (int32_t)(uint32_t)((uint64_t)val & 0xFFFFFFFFULL);
                *out_rc = frame_push(fr, val_int(res));
                return 1;
            }
            if (jvm_slice_eq_cstr(mn, mnl, "longValue") &&
                jvm_slice_eq_cstr(md, mdl, "()J")) {
                jvm_val_t self_v;
                jvm_status_t rc = frame_pop(fr, &self_v);
                if (rc != JVM_OK) { *out_rc = rc; return 1; }
                *out_rc = frame_push(fr, val_long(val));
                return 1;
            }
        }
        if (is_self && atype == JVM_T_BOOLEAN &&
            jvm_slice_eq_cstr(mn, mnl, "booleanValue") &&
            jvm_slice_eq_cstr(md, mdl, "()Z")) {
            jvm_val_t self_v;
            jvm_status_t rc = frame_pop(fr, &self_v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            *out_rc = frame_push(fr, val_int((val != 0) ? 1 : 0));
            return 1;
        }
        if (is_self && atype == JVM_T_CHAR &&
            jvm_slice_eq_cstr(mn, mnl, "charValue") &&
            jvm_slice_eq_cstr(md, mdl, "()C")) {
            jvm_val_t self_v;
            jvm_status_t rc = frame_pop(fr, &self_v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            *out_rc = frame_push(fr, val_int((int32_t)(uint16_t)((uint64_t)val & 0xFFFFULL)));
            return 1;
        }
        if ((is_self || is_obj) &&
            jvm_slice_eq_cstr(mn, mnl, "equals") &&
            jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/Object;)Z")) {
            jvm_val_t other_v, self_v;
            jvm_status_t rc = frame_pop(fr, &other_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &self_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (other_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            int eq = 0;
            if (other_v.v.ref != 0U) {
                jvm_obj_t *other = get_obj(vm, other_v.v.ref);
                if (other != NULL && other->kind == JVM_OBJ_BOXED &&
                    other->elem_atype == atype &&
                    other->data.boxed_val == val) {
                    eq = 1;
                }
            }
            *out_rc = frame_push(fr, val_int(eq));
            return 1;
        }
        if ((is_self || is_obj) &&
            jvm_slice_eq_cstr(mn, mnl, "hashCode") &&
            jvm_slice_eq_cstr(md, mdl, "()I")) {
            jvm_val_t self_v;
            jvm_status_t rc = frame_pop(fr, &self_v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            int32_t hc;
            if (atype == JVM_T_BOOLEAN) {
                hc = (val != 0) ? 1231 : 1237;
            } else if (atype == JVM_T_LONG) {
                uint64_t u = (uint64_t)val;
                hc = (int32_t)(uint32_t)(u ^ (u >> 32));
            } else {
                hc = (int32_t)(uint32_t)((uint64_t)val & 0xFFFFFFFFULL);
            }
            *out_rc = frame_push(fr, val_int(hc));
            return 1;
        }
        if (is_self && jvm_slice_eq_cstr(mn, mnl, "compareTo") &&
            (is_boxed_compare_to_self_desc(bc, md, mdl) ||
             jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/Object;)I"))) {
            return boxed_dispatch_compare_to(vm, fr, atype, val, out_rc);
        }
        if ((is_self || is_obj) &&
            jvm_slice_eq_cstr(mn, mnl, "toString") &&
            jvm_slice_eq_cstr(md, mdl, "()Ljava/lang/String;")) {
            jvm_val_t self_v;
            jvm_status_t rc = frame_pop(fr, &self_v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            uint8_t buf[24];
            const uint8_t *ptr = buf;
            uint32_t len = 0U;
            if (atype == JVM_T_BOOLEAN) {
                ptr = bool_bytes((val != 0) ? 1 : 0, &len);
            } else if (atype == JVM_T_CHAR) {
                len = encode_mutf8_char((uint16_t)((uint64_t)val & 0xFFFFULL), buf);
            } else if (atype == JVM_T_LONG) {
                len = fmt_i64_dec(val, buf);
            } else {
                len = fmt_i32_dec((int32_t)(uint32_t)((uint64_t)val & 0xFFFFFFFFULL), buf);
            }
            uint32_t sref = alloc_string(vm, ptr, len);
            if (sref == 0U) {
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            *out_rc = frame_push(fr, val_ref(sref));
            return 1;
        }
        return 0;
    }

    return 0;
}

/* Dispatch built-in java/util/Arrays, java/lang/Character, java/lang/Math, java/lang/Integer, java/lang/Long, and java/lang/String static helpers.
 * Returns 1 if handled (with *out_rc set), 0 otherwise.
 */
typedef enum {
    JVM_ARR_COPY_NONE = 0,
    JVM_ARR_COPY_INT,
    JVM_ARR_COPY_BYTE,
    JVM_ARR_COPY_BOOL,
    JVM_ARR_COPY_CHAR,
    JVM_ARR_COPY_SHORT,
    JVM_ARR_COPY_LONG,
    JVM_ARR_COPY_REF
} jvm_arr_copy_kind_t;

static const char *arrays_range_check(uint32_t arr_len, int32_t from_i, int32_t to_i) {
    if (from_i > to_i) {
        return "java/lang/IllegalArgumentException";
    }
    if (from_i < 0 || (uint32_t)to_i > arr_len) {
        return "java/lang/ArrayIndexOutOfBoundsException";
    }
    return NULL;
}

/* Iterative O(n log n) worst-case, O(1)-stack, UB-free max-heapsort &
 * overflow-safe half-open binary search over sorted a[from_u..to_u). */
#define JVM_DEFINE_ARRAY_SORT_BSEARCH(prefix, elem_t)                          \
    static void prefix##_sift_down(elem_t *a, uint32_t root, uint32_t n) {     \
        while (root < n / 2U) {                                                \
            uint32_t child = root * 2U + 1U;                                   \
            if (child + 1U < n && a[child + 1U] > a[child]) {                  \
                child++;                                                       \
            }                                                                  \
            if (a[root] >= a[child]) {                                         \
                break;                                                         \
            }                                                                  \
            elem_t tmp = a[root];                                              \
            a[root] = a[child];                                                \
            a[child] = tmp;                                                    \
            root = child;                                                      \
        }                                                                      \
    }                                                                          \
    static void prefix##_heapsort(elem_t *a, uint32_t n) {                     \
        if (n < 2U) {                                                          \
            return;                                                            \
        }                                                                      \
        uint32_t i = n / 2U;                                                   \
        while (i > 0U) {                                                       \
            i--;                                                               \
            prefix##_sift_down(a, i, n);                                       \
        }                                                                      \
        uint32_t end = n;                                                      \
        while (end > 1U) {                                                     \
            end--;                                                             \
            elem_t tmp = a[0];                                                 \
            a[0] = a[end];                                                     \
            a[end] = tmp;                                                      \
            prefix##_sift_down(a, 0U, end);                                    \
        }                                                                      \
    }                                                                          \
    static int32_t prefix##_binary_search(                                     \
        const elem_t *a, uint32_t from_u, uint32_t to_u, elem_t key)           \
    {                                                                          \
        uint32_t lo = from_u;                                                  \
        uint32_t hi = to_u;                                                    \
        while (lo < hi) {                                                      \
            uint32_t mid = lo + ((hi - lo) >> 1U);                             \
            elem_t mid_val = a[mid];                                           \
            if (mid_val < key) {                                               \
                lo = mid + 1U;                                                 \
            } else if (mid_val > key) {                                        \
                hi = mid;                                                      \
            } else {                                                           \
                return (int32_t)mid;                                           \
            }                                                                  \
        }                                                                      \
        return -(int32_t)(lo + 1U);                                            \
    }

JVM_DEFINE_ARRAY_SORT_BSEARCH(i32, int32_t)
JVM_DEFINE_ARRAY_SORT_BSEARCH(i64, int64_t)
JVM_DEFINE_ARRAY_SORT_BSEARCH(u16, uint16_t)
JVM_DEFINE_ARRAY_SORT_BSEARCH(i8, int8_t)
JVM_DEFINE_ARRAY_SORT_BSEARCH(i16, int16_t)
#undef JVM_DEFINE_ARRAY_SORT_BSEARCH

static jvm_arr_copy_kind_t arrays_match_sort_desc(
    const uint8_t *md,
    size_t mdl,
    int *out_is_range)
{
    *out_is_range = 0;
    if (jvm_slice_eq_cstr(md, mdl, "([I)V")) return JVM_ARR_COPY_INT;
    if (jvm_slice_eq_cstr(md, mdl, "([J)V")) return JVM_ARR_COPY_LONG;
    if (jvm_slice_eq_cstr(md, mdl, "([C)V")) return JVM_ARR_COPY_CHAR;
    if (jvm_slice_eq_cstr(md, mdl, "([B)V")) return JVM_ARR_COPY_BYTE;
    if (jvm_slice_eq_cstr(md, mdl, "([S)V")) return JVM_ARR_COPY_SHORT;
    *out_is_range = 1;
    if (jvm_slice_eq_cstr(md, mdl, "([III)V")) return JVM_ARR_COPY_INT;
    if (jvm_slice_eq_cstr(md, mdl, "([JII)V")) return JVM_ARR_COPY_LONG;
    if (jvm_slice_eq_cstr(md, mdl, "([CII)V")) return JVM_ARR_COPY_CHAR;
    if (jvm_slice_eq_cstr(md, mdl, "([BII)V")) return JVM_ARR_COPY_BYTE;
    if (jvm_slice_eq_cstr(md, mdl, "([SII)V")) return JVM_ARR_COPY_SHORT;
    return JVM_ARR_COPY_NONE;
}

static jvm_arr_copy_kind_t arrays_match_bsearch_desc(
    const uint8_t *md,
    size_t mdl,
    int *out_is_range)
{
    *out_is_range = 0;
    if (jvm_slice_eq_cstr(md, mdl, "([II)I")) return JVM_ARR_COPY_INT;
    if (jvm_slice_eq_cstr(md, mdl, "([JJ)I")) return JVM_ARR_COPY_LONG;
    if (jvm_slice_eq_cstr(md, mdl, "([CC)I")) return JVM_ARR_COPY_CHAR;
    if (jvm_slice_eq_cstr(md, mdl, "([BB)I")) return JVM_ARR_COPY_BYTE;
    if (jvm_slice_eq_cstr(md, mdl, "([SS)I")) return JVM_ARR_COPY_SHORT;
    *out_is_range = 1;
    if (jvm_slice_eq_cstr(md, mdl, "([IIII)I")) return JVM_ARR_COPY_INT;
    if (jvm_slice_eq_cstr(md, mdl, "([JIIJ)I")) return JVM_ARR_COPY_LONG;
    if (jvm_slice_eq_cstr(md, mdl, "([CIIC)I")) return JVM_ARR_COPY_CHAR;
    if (jvm_slice_eq_cstr(md, mdl, "([BIIB)I")) return JVM_ARR_COPY_BYTE;
    if (jvm_slice_eq_cstr(md, mdl, "([SIIS)I")) return JVM_ARR_COPY_SHORT;
    return JVM_ARR_COPY_NONE;
}

static jvm_arr_copy_kind_t arrays_match_copy_desc(
    const uint8_t *md,
    size_t mdl,
    int is_range)
{
    if (!is_range) {
        if (jvm_slice_eq_cstr(md, mdl, "([II)[I")) return JVM_ARR_COPY_INT;
        if (jvm_slice_eq_cstr(md, mdl, "([BI)[B")) return JVM_ARR_COPY_BYTE;
        if (jvm_slice_eq_cstr(md, mdl, "([ZI)[Z")) return JVM_ARR_COPY_BOOL;
        if (jvm_slice_eq_cstr(md, mdl, "([CI)[C")) return JVM_ARR_COPY_CHAR;
        if (jvm_slice_eq_cstr(md, mdl, "([SI)[S")) return JVM_ARR_COPY_SHORT;
        if (jvm_slice_eq_cstr(md, mdl, "([JI)[J")) return JVM_ARR_COPY_LONG;
        if (jvm_slice_eq_cstr(md, mdl, "([Ljava/lang/Object;I)[Ljava/lang/Object;")) return JVM_ARR_COPY_REF;
    } else {
        if (jvm_slice_eq_cstr(md, mdl, "([III)[I")) return JVM_ARR_COPY_INT;
        if (jvm_slice_eq_cstr(md, mdl, "([BII)[B")) return JVM_ARR_COPY_BYTE;
        if (jvm_slice_eq_cstr(md, mdl, "([ZII)[Z")) return JVM_ARR_COPY_BOOL;
        if (jvm_slice_eq_cstr(md, mdl, "([CII)[C")) return JVM_ARR_COPY_CHAR;
        if (jvm_slice_eq_cstr(md, mdl, "([SII)[S")) return JVM_ARR_COPY_SHORT;
        if (jvm_slice_eq_cstr(md, mdl, "([JII)[J")) return JVM_ARR_COPY_LONG;
        if (jvm_slice_eq_cstr(md, mdl, "([Ljava/lang/Object;II)[Ljava/lang/Object;")) return JVM_ARR_COPY_REF;
    }
    return JVM_ARR_COPY_NONE;
}

static size_t arrays_copy_elem_size(jvm_arr_copy_kind_t kind) {
    switch (kind) {
        case JVM_ARR_COPY_BYTE:
        case JVM_ARR_COPY_BOOL:  return 1U;
        case JVM_ARR_COPY_CHAR:
        case JVM_ARR_COPY_SHORT: return 2U;
        case JVM_ARR_COPY_INT:
        case JVM_ARR_COPY_REF:   return 4U;
        case JVM_ARR_COPY_LONG:  return 8U;
        default:                 return 0U;
    }
}

static int arrays_copy_matches_obj(jvm_arr_copy_kind_t kind, const jvm_obj_t *src) {
    if (src == NULL) {
        return 0;
    }
    switch (kind) {
        case JVM_ARR_COPY_INT:   return src->kind == JVM_OBJ_INT_ARRAY;
        case JVM_ARR_COPY_BYTE:  return src->kind == JVM_OBJ_BYTE_ARRAY && src->elem_atype == JVM_T_BYTE;
        case JVM_ARR_COPY_BOOL:  return src->kind == JVM_OBJ_BYTE_ARRAY && src->elem_atype == JVM_T_BOOLEAN;
        case JVM_ARR_COPY_CHAR:  return src->kind == JVM_OBJ_CHAR_ARRAY;
        case JVM_ARR_COPY_SHORT: return src->kind == JVM_OBJ_SHORT_ARRAY;
        case JVM_ARR_COPY_LONG:  return src->kind == JVM_OBJ_LONG_ARRAY;
        case JVM_ARR_COPY_REF:   return src->kind == JVM_OBJ_REF_ARRAY;
        default:                 return 0;
    }
}

static void *array_data_ptr(const jvm_obj_t *arr) {
    switch (arr->kind) {
        case JVM_OBJ_INT_ARRAY:   return arr->data.ints;
        case JVM_OBJ_BYTE_ARRAY:  return arr->data.bytes;
        case JVM_OBJ_CHAR_ARRAY:  return arr->data.chars;
        case JVM_OBJ_SHORT_ARRAY: return arr->data.shorts;
        case JVM_OBJ_LONG_ARRAY:  return arr->data.longs;
        case JVM_OBJ_REF_ARRAY:   return arr->data.refs;
        default:                  return NULL;
    }
}

static uint32_t arrays_copy_alloc_and_slice(
    jvm_vm_t *vm,
    jvm_arr_copy_kind_t kind,
    uint32_t src_ref,
    uint32_t from_u,
    int32_t new_len_i,
    jvm_status_t *out_err)
{
    *out_err = JVM_OK;
    jvm_obj_t *src = get_obj(vm, src_ref);
    if (src == NULL) {
        *out_err = JVM_ERR_VERIFY;
        return 0U;
    }
    uint32_t dst_ref = 0U;
    switch (kind) {
        case JVM_ARR_COPY_INT:   dst_ref = alloc_int_array(vm, new_len_i); break;
        case JVM_ARR_COPY_BYTE:  dst_ref = alloc_byte_array(vm, new_len_i, JVM_T_BYTE); break;
        case JVM_ARR_COPY_BOOL:  dst_ref = alloc_byte_array(vm, new_len_i, JVM_T_BOOLEAN); break;
        case JVM_ARR_COPY_CHAR:  dst_ref = alloc_char_array(vm, new_len_i); break;
        case JVM_ARR_COPY_SHORT: dst_ref = alloc_short_array(vm, new_len_i); break;
        case JVM_ARR_COPY_LONG:  dst_ref = alloc_long_array(vm, new_len_i); break;
        case JVM_ARR_COPY_REF: {
            const uint8_t *elem = (const uint8_t *)src->builtin_class;
            size_t elem_len = jvm_strlen(src->builtin_class);
            if (elem_len == 0U) {
                elem = (const uint8_t *)"java/lang/Object";
                elem_len = 16U;
            }
            dst_ref = alloc_ref_array(vm, elem, elem_len, new_len_i);
            break;
        }
        default:
            *out_err = JVM_ERR_VERIFY;
            return 0U;
    }
    if (dst_ref == 0U) {
        *out_err = JVM_ERR_OOM;
        return 0U;
    }
    src = get_obj(vm, src_ref);
    jvm_obj_t *dst = get_obj(vm, dst_ref);
    if (src == NULL || dst == NULL) {
        *out_err = JVM_ERR_VERIFY;
        return 0U;
    }
    uint32_t avail = (from_u <= src->count) ? (src->count - from_u) : 0U;
    uint32_t copy_n = (avail < (uint32_t)new_len_i) ? avail : (uint32_t)new_len_i;
    if (copy_n > 0U) {
        if (kind == JVM_ARR_COPY_BOOL) {
            for (uint32_t i = 0U; i < copy_n; i++) {
                dst->data.bytes[i] = (uint8_t)(src->data.bytes[from_u + i] & 1U);
            }
        } else {
            size_t elem_sz = arrays_copy_elem_size(kind);
            const uint8_t *src_bytes = (const uint8_t *)array_data_ptr(src);
            uint8_t *dst_bytes = (uint8_t *)array_data_ptr(dst);
            if (src_bytes == NULL || dst_bytes == NULL || elem_sz == 0U) {
                *out_err = JVM_ERR_VERIFY;
                return 0U;
            }
            jvm_memcpy(dst_bytes, src_bytes + (size_t)from_u * elem_sz,
                       (size_t)copy_n * elem_sz);
        }
    }
    /* Extension range [copy_n, new_len_i) is already zero-filled by allocator. */
    return dst_ref;
}

static const char *arrays_copy_of_range_check_bounds(
    const jvm_obj_t *src,
    int32_t from_i,
    int32_t to_i,
    int32_t *out_new_len)
{
    if (from_i > to_i) {
        return "java/lang/IllegalArgumentException";
    }
    if (src == NULL) {
        return "java/lang/NullPointerException";
    }
    if (from_i < 0 || (uint32_t)from_i > src->count) {
        return "java/lang/ArrayIndexOutOfBoundsException";
    }
    uint64_t new_len64 = (uint64_t)((int64_t)to_i - (int64_t)from_i);
    if (new_len64 > (uint64_t)INT32_MAX) {
        return "java/lang/OutOfMemoryError";
    }
    *out_new_len = (int32_t)new_len64;
    return NULL;
}

static jvm_status_t str_value_of_chars(
    jvm_vm_t *vm,
    jvm_frame_t *fr,
    uint32_t pop_n,
    uint32_t arr_ref,
    int32_t off_i,
    int32_t count_i)
{
    if (arr_ref == 0U) {
        fr->sp -= pop_n;
        return throw_builtin(vm, "java/lang/NullPointerException");
    }
    jvm_obj_t *arr = get_obj(vm, arr_ref);
    if (arr == NULL || arr->kind != JVM_OBJ_CHAR_ARRAY) {
        return JVM_ERR_VERIFY;
    }
    if (off_i < 0 || count_i < 0 ||
        (uint32_t)off_i > arr->count ||
        (uint32_t)count_i > arr->count - (uint32_t)off_i) {
        fr->sp -= pop_n;
        return throw_builtin(vm, "java/lang/StringIndexOutOfBoundsException");
    }
    uint32_t off_u = (uint32_t)off_i;
    uint32_t cnt_u = (uint32_t)count_i;
    if (cnt_u == 0U) {
        fr->sp -= pop_n;
        uint32_t sref = alloc_string_uninit(vm, 0U);
        if (sref == 0U) {
            return throw_builtin(vm, "java/lang/OutOfMemoryError");
        }
        return frame_push(fr, val_ref(sref));
    }
    if (arr->data.chars == NULL) {
        return JVM_ERR_VERIFY;
    }
    /* Pass 1: compute exact MUTF-8 byte length (incl. \u0000 -> 0xC0 0x80). */
    uint32_t byte_len = 0U;
    if (!mutf8_encoded_len_chars(arr->data.chars, off_u, cnt_u, UINT32_MAX, &byte_len)) {
        fr->sp -= pop_n;
        return throw_builtin(vm, "java/lang/OutOfMemoryError");
    }
    /* Keep arr_ref live on fr->stack across potential GC inside alloc_string_uninit. */
    uint32_t sref = alloc_string_uninit(vm, byte_len);
    if (sref == 0U) {
        fr->sp -= pop_n;
        return throw_builtin(vm, "java/lang/OutOfMemoryError");
    }
    arr = get_obj(vm, arr_ref);
    jvm_obj_t *dst = get_obj(vm, sref);
    if (arr == NULL || arr->kind != JVM_OBJ_CHAR_ARRAY || arr->data.chars == NULL ||
        off_u > arr->count || cnt_u > arr->count - off_u ||
        dst == NULL || dst->kind != JVM_OBJ_STRING ||
        dst->data.bytes == NULL || dst->count != byte_len) {
        fr->sp -= pop_n;
        return JVM_ERR_VERIFY;
    }
    /* Pass 2: encode UTF-16 code units as MUTF-8 directly into String payload. */
    if (!mutf8_encode_chars_into(dst->data.bytes, byte_len, arr->data.chars, off_u, cnt_u)) {
        fr->sp -= pop_n;
        return JVM_ERR_VERIFY;
    }
    fr->sp -= pop_n;
    return frame_push(fr, val_ref(sref));
}

static int try_invoke_builtin_static(
    jvm_vm_t *vm,
    jvm_frame_t *fr,
    const uint8_t *cn,
    size_t cnl,
    const uint8_t *mn,
    size_t mnl,
    const uint8_t *md,
    size_t mdl,
    jvm_status_t *out_rc)
{
    if (jvm_slice_eq_cstr(cn, cnl, "java/util/Arrays")) {
        if (jvm_slice_eq_cstr(mn, mnl, "copyOf")) {
            jvm_arr_copy_kind_t kind = arrays_match_copy_desc(md, mdl, 0);
            if (kind == JVM_ARR_COPY_NONE) {
                return 0;
            }
            jvm_val_t len_v;
            jvm_status_t rc = frame_pop(fr, &len_v);
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (len_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (fr->sp < 1U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            /* Keep src rooted on fr->stack across allocation (GC-root safe). */
            jvm_val_t src_v = fr->stack[fr->sp - 1U];
            if (src_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_obj_t *src = get_obj(vm, src_v.v.ref);
            if (src == NULL) {
                fr->sp--;
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            if (!arrays_copy_matches_obj(kind, src)) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (len_v.v.i < 0) {
                fr->sp--;
                *out_rc = throw_builtin(vm, "java/lang/NegativeArraySizeException");
                return 1;
            }
            jvm_status_t err = JVM_OK;
            uint32_t dst_ref = arrays_copy_alloc_and_slice(
                vm, kind, src_v.v.ref, 0U, len_v.v.i, &err);
            fr->sp--;
            if (dst_ref == 0U) {
                *out_rc = (err == JVM_ERR_OOM)
                    ? throw_builtin(vm, "java/lang/OutOfMemoryError")
                    : err;
                return 1;
            }
            *out_rc = frame_push(fr, val_ref(dst_ref));
            return 1;
        }
        if (jvm_slice_eq_cstr(mn, mnl, "copyOfRange")) {
            jvm_arr_copy_kind_t kind = arrays_match_copy_desc(md, mdl, 1);
            if (kind == JVM_ARR_COPY_NONE) {
                return 0;
            }
            if (fr->sp < 3U) {
                *out_rc = JVM_ERR_STACK_UNDERFLOW;
                return 1;
            }
            jvm_val_t to_v = fr->stack[fr->sp - 1U];
            jvm_val_t from_v = fr->stack[fr->sp - 2U];
            jvm_val_t src_v = fr->stack[fr->sp - 3U];
            if (from_v.kind != JVM_VAL_INT || to_v.kind != JVM_VAL_INT ||
                src_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            /* Drop (from, to); keep src rooted on fr->stack across allocation (GC-root safe). */
            fr->sp -= 2U;
            jvm_obj_t *src = NULL;
            if (src_v.v.ref != 0U) {
                src = get_obj(vm, src_v.v.ref);
                if (!arrays_copy_matches_obj(kind, src)) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
            }
            int32_t new_len_i = 0;
            const char *bounds_err = arrays_copy_of_range_check_bounds(
                src, from_v.v.i, to_v.v.i, &new_len_i);
            if (bounds_err != NULL) {
                fr->sp--;
                *out_rc = throw_builtin(vm, bounds_err);
                return 1;
            }
            jvm_status_t err = JVM_OK;
            uint32_t dst_ref = arrays_copy_alloc_and_slice(
                vm, kind, src_v.v.ref, (uint32_t)from_v.v.i, new_len_i, &err);
            fr->sp--;
            if (dst_ref == 0U) {
                *out_rc = (err == JVM_ERR_OOM)
                    ? throw_builtin(vm, "java/lang/OutOfMemoryError")
                    : err;
                return 1;
            }
            *out_rc = frame_push(fr, val_ref(dst_ref));
            return 1;
        }
        if (jvm_slice_eq_cstr(mn, mnl, "equals")) {
            int is_int = jvm_slice_eq_cstr(md, mdl, "([I[I)Z");
            int is_byte = jvm_slice_eq_cstr(md, mdl, "([B[B)Z");
            int is_bool = jvm_slice_eq_cstr(md, mdl, "([Z[Z)Z");
            int is_char = jvm_slice_eq_cstr(md, mdl, "([C[C)Z");
            int is_short = jvm_slice_eq_cstr(md, mdl, "([S[S)Z");
            int is_long = jvm_slice_eq_cstr(md, mdl, "([J[J)Z");
            if (!is_int && !is_byte && !is_bool && !is_char && !is_short && !is_long) {
                return 0;
            }
            jvm_val_t b_v, a_v;
            jvm_status_t rc = frame_pop(fr, &b_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &a_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (a_v.kind != JVM_VAL_REF || b_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_obj_t *a = NULL;
            jvm_obj_t *b = NULL;
            if (a_v.v.ref != 0U) {
                a = get_obj(vm, a_v.v.ref);
                if (a == NULL ||
                    (is_int && a->kind != JVM_OBJ_INT_ARRAY) ||
                    (is_byte && (a->kind != JVM_OBJ_BYTE_ARRAY || a->elem_atype != JVM_T_BYTE)) ||
                    (is_bool && (a->kind != JVM_OBJ_BYTE_ARRAY || a->elem_atype != JVM_T_BOOLEAN)) ||
                    (is_char && a->kind != JVM_OBJ_CHAR_ARRAY) ||
                    (is_short && a->kind != JVM_OBJ_SHORT_ARRAY) ||
                    (is_long && a->kind != JVM_OBJ_LONG_ARRAY)) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
            }
            if (b_v.v.ref != 0U) {
                b = get_obj(vm, b_v.v.ref);
                if (b == NULL ||
                    (is_int && b->kind != JVM_OBJ_INT_ARRAY) ||
                    (is_byte && (b->kind != JVM_OBJ_BYTE_ARRAY || b->elem_atype != JVM_T_BYTE)) ||
                    (is_bool && (b->kind != JVM_OBJ_BYTE_ARRAY || b->elem_atype != JVM_T_BOOLEAN)) ||
                    (is_char && b->kind != JVM_OBJ_CHAR_ARRAY) ||
                    (is_short && b->kind != JVM_OBJ_SHORT_ARRAY) ||
                    (is_long && b->kind != JVM_OBJ_LONG_ARRAY)) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
            }
            int eq = 0;
            if (a_v.v.ref == b_v.v.ref) {
                eq = 1;
            } else if (a != NULL && b != NULL && a->count == b->count) {
                if (a->count == 0U) {
                    eq = 1;
                } else if (is_int) {
                    eq = (jvm_memcmp(a->data.ints, b->data.ints,
                                     (size_t)a->count * sizeof(int32_t)) == 0) ? 1 : 0;
                } else if (is_byte) {
                    eq = (jvm_memcmp(a->data.bytes, b->data.bytes,
                                     (size_t)a->count) == 0) ? 1 : 0;
                } else if (is_bool) {
                    eq = 1;
                    for (uint32_t i = 0U; i < a->count; i++) {
                        if ((a->data.bytes[i] & 1U) != (b->data.bytes[i] & 1U)) {
                            eq = 0;
                            break;
                        }
                    }
                } else if (is_char) {
                    eq = (jvm_memcmp(a->data.chars, b->data.chars,
                                     (size_t)a->count * sizeof(uint16_t)) == 0) ? 1 : 0;
                } else if (is_short) {
                    eq = (jvm_memcmp(a->data.shorts, b->data.shorts,
                                     (size_t)a->count * sizeof(int16_t)) == 0) ? 1 : 0;
                } else {
                    eq = (jvm_memcmp(a->data.longs, b->data.longs,
                                     (size_t)a->count * sizeof(int64_t)) == 0) ? 1 : 0;
                }
            }
            *out_rc = frame_push(fr, val_int(eq));
            return 1;
        }
        if (jvm_slice_eq_cstr(mn, mnl, "fill")) {
            int is_int = jvm_slice_eq_cstr(md, mdl, "([II)V");
            int is_byte = jvm_slice_eq_cstr(md, mdl, "([BI)V") ||
                          jvm_slice_eq_cstr(md, mdl, "([BB)V");
            int is_bool = jvm_slice_eq_cstr(md, mdl, "([ZZ)V");
            int is_char = jvm_slice_eq_cstr(md, mdl, "([CC)V");
            int is_short = jvm_slice_eq_cstr(md, mdl, "([SS)V");
            int is_long = jvm_slice_eq_cstr(md, mdl, "([JJ)V");
            if (!is_int && !is_byte && !is_bool && !is_char && !is_short && !is_long) {
                return 0;
            }
            jvm_val_t fill_v, arr_v;
            jvm_status_t rc = frame_pop(fr, &fill_v);
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            rc = frame_pop(fr, &arr_v);
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (arr_v.kind != JVM_VAL_REF ||
                (is_long ? (fill_v.kind != JVM_VAL_LONG) : (fill_v.kind != JVM_VAL_INT))) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
            if (arr == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            if (is_int) {
                if (arr->kind != JVM_OBJ_INT_ARRAY) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                for (uint32_t i = 0U; i < arr->count; i++) {
                    arr->data.ints[i] = fill_v.v.i;
                }
            } else if (is_byte) {
                if (arr->kind != JVM_OBJ_BYTE_ARRAY || arr->elem_atype != JVM_T_BYTE) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                if (arr->count > 0U) {
                    jvm_memset(arr->data.bytes, (int)((uint32_t)fill_v.v.i & 0xFFU), arr->count);
                }
            } else if (is_bool) {
                if (arr->kind != JVM_OBJ_BYTE_ARRAY || arr->elem_atype != JVM_T_BOOLEAN) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                if (arr->count > 0U) {
                    jvm_memset(arr->data.bytes, (int)((uint32_t)fill_v.v.i & 1U), arr->count);
                }
            } else if (is_char) {
                if (arr->kind != JVM_OBJ_CHAR_ARRAY) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                uint16_t ch = (uint16_t)((uint32_t)fill_v.v.i & 0xFFFFU);
                for (uint32_t i = 0U; i < arr->count; i++) {
                    arr->data.chars[i] = ch;
                }
            } else if (is_short) {
                if (arr->kind != JVM_OBJ_SHORT_ARRAY) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                int16_t sv = (int16_t)((uint16_t)((uint32_t)fill_v.v.i & 0xFFFFU));
                for (uint32_t i = 0U; i < arr->count; i++) {
                    arr->data.shorts[i] = sv;
                }
            } else {
                if (arr->kind != JVM_OBJ_LONG_ARRAY) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                for (uint32_t i = 0U; i < arr->count; i++) {
                    arr->data.longs[i] = fill_v.v.l;
                }
            }
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(mn, mnl, "sort")) {
            int is_range = 0;
            jvm_arr_copy_kind_t kind = arrays_match_sort_desc(md, mdl, &is_range);
            if (kind == JVM_ARR_COPY_NONE) {
                return 0;
            }
            jvm_val_t arr_v, from_v, to_v;
            jvm_status_t rc = JVM_OK;
            from_v.kind = JVM_VAL_INT;
            from_v.v.i = 0;
            to_v.kind = JVM_VAL_INT;
            to_v.v.i = 0;
            if (is_range) {
                rc = frame_pop(fr, &to_v);
                if (rc == JVM_OK) rc = frame_pop(fr, &from_v);
            }
            if (rc == JVM_OK) rc = frame_pop(fr, &arr_v);
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (arr_v.kind != JVM_VAL_REF ||
                (is_range && (from_v.kind != JVM_VAL_INT || to_v.kind != JVM_VAL_INT))) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
            if (arr == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            if (!arrays_copy_matches_obj(kind, arr)) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint32_t from_u = 0U;
            uint32_t to_u = arr->count;
            if (is_range) {
                const char *ex = arrays_range_check(arr->count, from_v.v.i, to_v.v.i);
                if (ex != NULL) {
                    *out_rc = throw_builtin(vm, ex);
                    return 1;
                }
                from_u = (uint32_t)from_v.v.i;
                to_u = (uint32_t)to_v.v.i;
            }
            uint32_t len = to_u - from_u;
            if (len > 1U) {
                switch (kind) {
                    case JVM_ARR_COPY_INT:
                        i32_heapsort(arr->data.ints + from_u, len);
                        break;
                    case JVM_ARR_COPY_LONG:
                        i64_heapsort(arr->data.longs + from_u, len);
                        break;
                    case JVM_ARR_COPY_CHAR:
                        u16_heapsort(arr->data.chars + from_u, len);
                        break;
                    case JVM_ARR_COPY_BYTE:
                        i8_heapsort((int8_t *)arr->data.bytes + from_u, len);
                        break;
                    case JVM_ARR_COPY_SHORT:
                        i16_heapsort(arr->data.shorts + from_u, len);
                        break;
                    default:
                        break;
                }
            }
            *out_rc = JVM_OK;
            return 1;
        }
        if (jvm_slice_eq_cstr(mn, mnl, "binarySearch")) {
            int is_range = 0;
            jvm_arr_copy_kind_t kind = arrays_match_bsearch_desc(md, mdl, &is_range);
            if (kind == JVM_ARR_COPY_NONE) {
                return 0;
            }
            jvm_val_t key_v, arr_v, from_v, to_v;
            jvm_status_t rc = frame_pop(fr, &key_v);
            from_v.kind = JVM_VAL_INT;
            from_v.v.i = 0;
            to_v.kind = JVM_VAL_INT;
            to_v.v.i = 0;
            if (is_range) {
                if (rc == JVM_OK) rc = frame_pop(fr, &to_v);
                if (rc == JVM_OK) rc = frame_pop(fr, &from_v);
            }
            if (rc == JVM_OK) rc = frame_pop(fr, &arr_v);
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            jvm_val_kind_t want_key_kind = (kind == JVM_ARR_COPY_LONG) ? JVM_VAL_LONG : JVM_VAL_INT;
            if (arr_v.kind != JVM_VAL_REF || key_v.kind != want_key_kind ||
                (is_range && (from_v.kind != JVM_VAL_INT || to_v.kind != JVM_VAL_INT))) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
            if (arr == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            if (!arrays_copy_matches_obj(kind, arr)) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint32_t from_u = 0U;
            uint32_t to_u = arr->count;
            if (is_range) {
                const char *ex = arrays_range_check(arr->count, from_v.v.i, to_v.v.i);
                if (ex != NULL) {
                    *out_rc = throw_builtin(vm, ex);
                    return 1;
                }
                from_u = (uint32_t)from_v.v.i;
                to_u = (uint32_t)to_v.v.i;
            }
            int32_t res = 0;
            switch (kind) {
                case JVM_ARR_COPY_INT:
                    res = i32_binary_search(arr->data.ints, from_u, to_u, key_v.v.i);
                    break;
                case JVM_ARR_COPY_LONG:
                    res = i64_binary_search(arr->data.longs, from_u, to_u, key_v.v.l);
                    break;
                case JVM_ARR_COPY_CHAR:
                    res = u16_binary_search(
                        arr->data.chars, from_u, to_u,
                        (uint16_t)((uint32_t)key_v.v.i & 0xFFFFU));
                    break;
                case JVM_ARR_COPY_BYTE:
                    res = i8_binary_search(
                        (const int8_t *)arr->data.bytes, from_u, to_u,
                        (int8_t)((uint8_t)((uint32_t)key_v.v.i & 0xFFU)));
                    break;
                case JVM_ARR_COPY_SHORT:
                    res = i16_binary_search(
                        arr->data.shorts, from_u, to_u,
                        (int16_t)((uint16_t)((uint32_t)key_v.v.i & 0xFFFFU)));
                    break;
                default:
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
            }
            *out_rc = frame_push(fr, val_int(res));
            return 1;
        }
        return 0;
    }

    if (jvm_slice_eq_cstr(cn, cnl, "java/lang/Boolean")) {
        if (jvm_slice_eq_cstr(mn, mnl, "valueOf") &&
            jvm_slice_eq_cstr(md, mdl, "(Z)Ljava/lang/Boolean;")) {
            jvm_val_t v;
            jvm_status_t rc = frame_pop(fr, &v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            uint32_t ref = alloc_boxed_val(vm, JVM_T_BOOLEAN, (int64_t)v.v.i);
            if (ref == 0U) { *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError"); return 1; }
            *out_rc = frame_push(fr, val_ref(ref));
            return 1;
        }
        if (jvm_slice_eq_cstr(mn, mnl, "parseBoolean") &&
            jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;)Z")) {
            jvm_val_t str_v;
            jvm_status_t rc = frame_pop(fr, &str_v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (str_v.kind != JVM_VAL_REF) { *out_rc = JVM_ERR_VERIFY; return 1; }
            int32_t res = 0;
            if (str_v.v.ref != 0U) {
                jvm_obj_t *s_obj = get_obj(vm, str_v.v.ref);
                if (s_obj == NULL || s_obj->kind != JVM_OBJ_STRING) {
                    *out_rc = JVM_ERR_VERIFY;
                    return 1;
                }
                if (s_obj->count == 4U && s_obj->data.bytes != NULL &&
                    ascii_fold_lower((uint16_t)s_obj->data.bytes[0]) == (uint16_t)'t' &&
                    ascii_fold_lower((uint16_t)s_obj->data.bytes[1]) == (uint16_t)'r' &&
                    ascii_fold_lower((uint16_t)s_obj->data.bytes[2]) == (uint16_t)'u' &&
                    ascii_fold_lower((uint16_t)s_obj->data.bytes[3]) == (uint16_t)'e') {
                    res = 1;
                }
            }
            *out_rc = frame_push(fr, val_int(res));
            return 1;
        }
        if (jvm_slice_eq_cstr(mn, mnl, "toString") &&
            jvm_slice_eq_cstr(md, mdl, "(Z)Ljava/lang/String;")) {
            jvm_val_t v;
            jvm_status_t rc = frame_pop(fr, &v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            uint32_t len = 0U;
            const uint8_t *ptr = bool_bytes(v.v.i, &len);
            uint32_t sref = alloc_string(vm, ptr, len);
            if (sref == 0U) { *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError"); return 1; }
            *out_rc = frame_push(fr, val_ref(sref));
            return 1;
        }
        if (jvm_slice_eq_cstr(mn, mnl, "compare") &&
            jvm_slice_eq_cstr(md, mdl, "(ZZ)I")) {
            jvm_val_t b_v, a_v;
            jvm_status_t rc = frame_pop(fr, &b_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &a_v)) != JVM_OK) { *out_rc = rc; return 1; }
            if (a_v.kind != JVM_VAL_INT || b_v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            *out_rc = frame_push(fr, val_int(boxed_compare_vals(JVM_T_BOOLEAN, (int64_t)a_v.v.i, (int64_t)b_v.v.i)));
            return 1;
        }
        return 0;
    }

    if (jvm_slice_eq_cstr(cn, cnl, "java/lang/Byte")) {
        if (jvm_slice_eq_cstr(mn, mnl, "valueOf") &&
            jvm_slice_eq_cstr(md, mdl, "(B)Ljava/lang/Byte;")) {
            jvm_val_t v;
            jvm_status_t rc = frame_pop(fr, &v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            uint32_t ref = alloc_boxed_val(vm, JVM_T_BYTE, (int64_t)v.v.i);
            if (ref == 0U) { *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError"); return 1; }
            *out_rc = frame_push(fr, val_ref(ref));
            return 1;
        }
        if (try_invoke_narrow_parse(
                vm, fr, mn, mnl, md, mdl,
                "parseByte", "(Ljava/lang/String;)B", "(Ljava/lang/String;I)B",
                -128, 127, out_rc)) {
            return 1;
        }
        if (jvm_slice_eq_cstr(mn, mnl, "toString") &&
            jvm_slice_eq_cstr(md, mdl, "(B)Ljava/lang/String;")) {
            jvm_val_t v;
            jvm_status_t rc = frame_pop(fr, &v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            uint8_t buf[16];
            int32_t b = (int32_t)(int8_t)(uint8_t)((uint32_t)v.v.i & 0xFFU);
            uint32_t len = fmt_i32_dec(b, buf);
            uint32_t sref = alloc_string(vm, buf, len);
            if (sref == 0U) { *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError"); return 1; }
            *out_rc = frame_push(fr, val_ref(sref));
            return 1;
        }
        if (jvm_slice_eq_cstr(mn, mnl, "compare") &&
            jvm_slice_eq_cstr(md, mdl, "(BB)I")) {
            jvm_val_t b_v, a_v;
            jvm_status_t rc = frame_pop(fr, &b_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &a_v)) != JVM_OK) { *out_rc = rc; return 1; }
            if (a_v.kind != JVM_VAL_INT || b_v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            *out_rc = frame_push(fr, val_int(boxed_compare_vals(JVM_T_BYTE, (int64_t)a_v.v.i, (int64_t)b_v.v.i)));
            return 1;
        }
        return 0;
    }

    if (jvm_slice_eq_cstr(cn, cnl, "java/lang/Short")) {
        if (jvm_slice_eq_cstr(mn, mnl, "valueOf") &&
            jvm_slice_eq_cstr(md, mdl, "(S)Ljava/lang/Short;")) {
            jvm_val_t v;
            jvm_status_t rc = frame_pop(fr, &v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            uint32_t ref = alloc_boxed_val(vm, JVM_T_SHORT, (int64_t)v.v.i);
            if (ref == 0U) { *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError"); return 1; }
            *out_rc = frame_push(fr, val_ref(ref));
            return 1;
        }
        if (try_invoke_narrow_parse(
                vm, fr, mn, mnl, md, mdl,
                "parseShort", "(Ljava/lang/String;)S", "(Ljava/lang/String;I)S",
                -32768, 32767, out_rc)) {
            return 1;
        }
        if (jvm_slice_eq_cstr(mn, mnl, "toString") &&
            jvm_slice_eq_cstr(md, mdl, "(S)Ljava/lang/String;")) {
            jvm_val_t v;
            jvm_status_t rc = frame_pop(fr, &v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            uint8_t buf[16];
            int32_t s = (int32_t)(int16_t)(uint16_t)((uint32_t)v.v.i & 0xFFFFU);
            uint32_t len = fmt_i32_dec(s, buf);
            uint32_t sref = alloc_string(vm, buf, len);
            if (sref == 0U) { *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError"); return 1; }
            *out_rc = frame_push(fr, val_ref(sref));
            return 1;
        }
        if (jvm_slice_eq_cstr(mn, mnl, "compare") &&
            jvm_slice_eq_cstr(md, mdl, "(SS)I")) {
            jvm_val_t b_v, a_v;
            jvm_status_t rc = frame_pop(fr, &b_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &a_v)) != JVM_OK) { *out_rc = rc; return 1; }
            if (a_v.kind != JVM_VAL_INT || b_v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            *out_rc = frame_push(fr, val_int(boxed_compare_vals(JVM_T_SHORT, (int64_t)a_v.v.i, (int64_t)b_v.v.i)));
            return 1;
        }
        return 0;
    }

    if (jvm_slice_eq_cstr(cn, cnl, "java/lang/Character")) {
        if (jvm_slice_eq_cstr(mn, mnl, "valueOf") &&
            jvm_slice_eq_cstr(md, mdl, "(C)Ljava/lang/Character;")) {
            jvm_val_t v;
            jvm_status_t rc = frame_pop(fr, &v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            uint32_t ref = alloc_boxed_val(vm, JVM_T_CHAR, (int64_t)v.v.i);
            if (ref == 0U) { *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError"); return 1; }
            *out_rc = frame_push(fr, val_ref(ref));
            return 1;
        }
        if (jvm_slice_eq_cstr(mn, mnl, "toString") &&
            jvm_slice_eq_cstr(md, mdl, "(C)Ljava/lang/String;")) {
            jvm_val_t v;
            jvm_status_t rc = frame_pop(fr, &v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            uint8_t buf[4];
            uint32_t len = encode_mutf8_char((uint16_t)((uint32_t)v.v.i & 0xFFFFU), buf);
            uint32_t sref = alloc_string(vm, buf, len);
            if (sref == 0U) { *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError"); return 1; }
            *out_rc = frame_push(fr, val_ref(sref));
            return 1;
        }
        if (jvm_slice_eq_cstr(mn, mnl, "compare") &&
            jvm_slice_eq_cstr(md, mdl, "(CC)I")) {
            jvm_val_t b_v, a_v;
            jvm_status_t rc = frame_pop(fr, &b_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &a_v)) != JVM_OK) { *out_rc = rc; return 1; }
            if (a_v.kind != JVM_VAL_INT || b_v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            *out_rc = frame_push(fr, val_int(boxed_compare_vals(JVM_T_CHAR, (int64_t)a_v.v.i, (int64_t)b_v.v.i)));
            return 1;
        }
        if (jvm_slice_eq_cstr(md, mdl, "(C)Z") || jvm_slice_eq_cstr(md, mdl, "(C)C")) {
            int is_bool = (md[mdl - 1U] == 'Z');
            int kind = 0;
            if (is_bool) {
                if (jvm_slice_eq_cstr(mn, mnl, "isDigit")) {
                    kind = 1;
                } else if (jvm_slice_eq_cstr(mn, mnl, "isLetter")) {
                    kind = 2;
                } else if (jvm_slice_eq_cstr(mn, mnl, "isLetterOrDigit")) {
                    kind = 3;
                } else if (jvm_slice_eq_cstr(mn, mnl, "isWhitespace")) {
                    kind = 4;
                } else if (jvm_slice_eq_cstr(mn, mnl, "isUpperCase")) {
                    kind = 5;
                } else if (jvm_slice_eq_cstr(mn, mnl, "isLowerCase")) {
                    kind = 6;
                }
            } else {
                if (jvm_slice_eq_cstr(mn, mnl, "toUpperCase")) {
                    kind = 7;
                } else if (jvm_slice_eq_cstr(mn, mnl, "toLowerCase")) {
                    kind = 8;
                }
            }
            if (kind == 0) {
                return 0;
            }
            jvm_val_t ch_v;
            jvm_status_t rc = frame_pop(fr, &ch_v);
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (ch_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint16_t ch = (uint16_t)((uint32_t)ch_v.v.i & 0xFFFFU);
            int32_t res = 0;
            switch (kind) {
            case 1: res = char_is_digit(ch); break;
            case 2: res = char_is_letter(ch); break;
            case 3: res = (char_is_letter(ch) || char_is_digit(ch)) ? 1 : 0; break;
            case 4: res = char_is_whitespace(ch); break;
            case 5: res = char_is_upper_case(ch); break;
            case 6: res = char_is_lower_case(ch); break;
            case 7: res = (int32_t)ascii_fold_upper(ch); break;
            default: res = (int32_t)ascii_fold_lower(ch); break;
            }
            *out_rc = frame_push(fr, val_int(res));
            return 1;
        }
        int is_digit = jvm_slice_eq_cstr(mn, mnl, "digit") &&
                       jvm_slice_eq_cstr(md, mdl, "(CI)I");
        int is_for_digit = jvm_slice_eq_cstr(mn, mnl, "forDigit") &&
                           jvm_slice_eq_cstr(md, mdl, "(II)C");
        if (is_digit || is_for_digit) {
            jvm_val_t radix_v, first_v;
            jvm_status_t rc = frame_pop(fr, &radix_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &first_v)) != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (first_v.kind != JVM_VAL_INT || radix_v.kind != JVM_VAL_INT) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            int32_t res = is_digit
                ? char_digit((uint16_t)((uint32_t)first_v.v.i & 0xFFFFU), radix_v.v.i)
                : (int32_t)char_for_digit(first_v.v.i, radix_v.v.i);
            *out_rc = frame_push(fr, val_int(res));
            return 1;
        }
        return 0;
    }

    if (jvm_slice_eq_cstr(cn, cnl, "java/lang/Math")) {
        int is_abs = jvm_slice_eq_cstr(mn, mnl, "abs");
        if (is_abs && jvm_slice_eq_cstr(md, mdl, "(I)I")) {
            jvm_val_t x_v;
            jvm_status_t rc = frame_pop(fr, &x_v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (x_v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            int32_t x = x_v.v.i;
            int32_t res = (x < 0) ? (int32_t)(0U - (uint32_t)x) : x;
            *out_rc = frame_push(fr, val_int(res));
            return 1;
        }
        if (is_abs && jvm_slice_eq_cstr(md, mdl, "(J)J")) {
            jvm_val_t x_v;
            jvm_status_t rc = frame_pop(fr, &x_v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (x_v.kind != JVM_VAL_LONG) { *out_rc = JVM_ERR_VERIFY; return 1; }
            int64_t x = x_v.v.l;
            int64_t res = (x < 0) ? (int64_t)(0ULL - (uint64_t)x) : x;
            *out_rc = frame_push(fr, val_long(res));
            return 1;
        }
        int is_min = jvm_slice_eq_cstr(mn, mnl, "min");
        int is_max = jvm_slice_eq_cstr(mn, mnl, "max");
        if ((is_min || is_max) && jvm_slice_eq_cstr(md, mdl, "(II)I")) {
            jvm_val_t b_v, a_v;
            jvm_status_t rc = frame_pop(fr, &b_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &a_v)) != JVM_OK) { *out_rc = rc; return 1; }
            if (a_v.kind != JVM_VAL_INT || b_v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            int32_t res = is_min ? ((a_v.v.i <= b_v.v.i) ? a_v.v.i : b_v.v.i)
                                 : ((a_v.v.i >= b_v.v.i) ? a_v.v.i : b_v.v.i);
            *out_rc = frame_push(fr, val_int(res));
            return 1;
        }
        if ((is_min || is_max) && jvm_slice_eq_cstr(md, mdl, "(JJ)J")) {
            jvm_val_t b_v, a_v;
            jvm_status_t rc = frame_pop(fr, &b_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &a_v)) != JVM_OK) { *out_rc = rc; return 1; }
            if (a_v.kind != JVM_VAL_LONG || b_v.kind != JVM_VAL_LONG) { *out_rc = JVM_ERR_VERIFY; return 1; }
            int64_t res = is_min ? ((a_v.v.l <= b_v.v.l) ? a_v.v.l : b_v.v.l)
                                 : ((a_v.v.l >= b_v.v.l) ? a_v.v.l : b_v.v.l);
            *out_rc = frame_push(fr, val_long(res));
            return 1;
        }
        return 0;
    }

    if (jvm_slice_eq_cstr(cn, cnl, "java/lang/Integer")) {
        int is_value_of = jvm_slice_eq_cstr(mn, mnl, "valueOf");
        if (is_value_of && jvm_slice_eq_cstr(md, mdl, "(I)Ljava/lang/Integer;")) {
            jvm_val_t v;
            jvm_status_t rc = frame_pop(fr, &v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            uint32_t ref = alloc_boxed_val(vm, JVM_T_INT, (int64_t)v.v.i);
            if (ref == 0U) { *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError"); return 1; }
            *out_rc = frame_push(fr, val_ref(ref));
            return 1;
        }
        int is_parse_int = !is_value_of && jvm_slice_eq_cstr(mn, mnl, "parseInt");
        int is_parse_uint = !is_value_of && !is_parse_int && jvm_slice_eq_cstr(mn, mnl, "parseUnsignedInt");
        if (is_parse_int || is_parse_uint || is_value_of) {
            int has_radix;
            if (is_value_of) {
                has_radix = jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;I)Ljava/lang/Integer;");
                if (!has_radix && !jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;)Ljava/lang/Integer;")) {
                    return 0;
                }
            } else {
                has_radix = jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;I)I");
                if (!has_radix && !jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;)I")) {
                    return 0;
                }
            }
            jvm_val_t radix_v = val_int(10);
            jvm_val_t str_v;
            jvm_status_t rc = JVM_OK;
            if (has_radix) {
                rc = frame_pop(fr, &radix_v);
                if (rc != JVM_OK) { *out_rc = rc; return 1; }
                if (radix_v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            }
            rc = frame_pop(fr, &str_v);
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (str_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (str_v.v.ref == 0U) {
                *out_rc = throw_builtin(vm, "java/lang/NumberFormatException");
                return 1;
            }
            jvm_obj_t *s_obj = get_obj(vm, str_v.v.ref);
            if (s_obj == NULL || s_obj->kind != JVM_OBJ_STRING) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            int32_t parsed = 0;
            int ok;
            if (is_parse_uint) {
                uint32_t uparsed = 0U;
                ok = parse_u32_radix(s_obj->data.bytes, s_obj->count, radix_v.v.i, &uparsed);
                parsed = (int32_t)uparsed;
            } else {
                ok = parse_i32_radix(s_obj->data.bytes, s_obj->count, radix_v.v.i, &parsed);
            }
            if (!ok) {
                *out_rc = throw_builtin(vm, "java/lang/NumberFormatException");
                return 1;
            }
            if (is_value_of) {
                uint32_t ref = alloc_boxed_val(vm, JVM_T_INT, (int64_t)parsed);
                if (ref == 0U) { *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError"); return 1; }
                *out_rc = frame_push(fr, val_ref(ref));
            } else {
                *out_rc = frame_push(fr, val_int(parsed));
            }
            return 1;
        }
        if (jvm_slice_eq_cstr(md, mdl, "(I)I")) {
            int kind = 0;
            if (jvm_slice_eq_cstr(mn, mnl, "numberOfLeadingZeros")) {
                kind = 1;
            } else if (jvm_slice_eq_cstr(mn, mnl, "numberOfTrailingZeros")) {
                kind = 2;
            } else if (jvm_slice_eq_cstr(mn, mnl, "bitCount")) {
                kind = 3;
            } else if (jvm_slice_eq_cstr(mn, mnl, "reverseBytes")) {
                kind = 4;
            } else if (jvm_slice_eq_cstr(mn, mnl, "signum")) {
                kind = 5;
            }
            if (kind == 0) {
                return 0;
            }
            jvm_val_t x_v;
            jvm_status_t rc = frame_pop(fr, &x_v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (x_v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            int32_t x = x_v.v.i;
            uint32_t u = (uint32_t)x;
            int32_t res = 0;
            switch (kind) {
            case 1: res = i32_nlz(u); break;
            case 2: res = (u == 0U) ? 32 : (31 - i32_nlz(u & (0U - u))); break;
            case 3: res = i32_bit_count(u); break;
            case 4: res = (int32_t)i32_reverse_bytes(u); break;
            default: res = (x > 0) ? 1 : ((x < 0) ? -1 : 0); break;
            }
            *out_rc = frame_push(fr, val_int(res));
            return 1;
        }
        if (jvm_slice_eq_cstr(md, mdl, "(II)I")) {
            int kind = 0;
            if (jvm_slice_eq_cstr(mn, mnl, "rotateLeft")) {
                kind = 1;
            } else if (jvm_slice_eq_cstr(mn, mnl, "rotateRight")) {
                kind = 2;
            } else if (jvm_slice_eq_cstr(mn, mnl, "compare")) {
                kind = 3;
            } else if (jvm_slice_eq_cstr(mn, mnl, "compareUnsigned")) {
                kind = 4;
            } else if (jvm_slice_eq_cstr(mn, mnl, "divideUnsigned")) {
                kind = 5;
            } else if (jvm_slice_eq_cstr(mn, mnl, "remainderUnsigned")) {
                kind = 6;
            }
            if (kind == 0) {
                return 0;
            }
            jvm_val_t b_v, a_v;
            jvm_status_t rc = frame_pop(fr, &b_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &a_v)) != JVM_OK) { *out_rc = rc; return 1; }
            if (a_v.kind != JVM_VAL_INT || b_v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            uint32_t ua = (uint32_t)a_v.v.i;
            uint32_t ub = (uint32_t)b_v.v.i;
            if ((kind == 5 || kind == 6) && ub == 0U) {
                *out_rc = throw_builtin(vm, "java/lang/ArithmeticException");
                return 1;
            }
            int32_t res = 0;
            switch (kind) {
            case 1: res = i32_rotl(ua, b_v.v.i); break;
            case 2: res = i32_rotr(ua, b_v.v.i); break;
            case 3: res = (a_v.v.i < b_v.v.i) ? -1 : ((a_v.v.i == b_v.v.i) ? 0 : 1); break;
            case 4: res = (ua < ub) ? -1 : ((ua == ub) ? 0 : 1); break;
            case 5: res = (int32_t)(ua / ub); break;
            default: res = (int32_t)(ua % ub); break;
            }
            *out_rc = frame_push(fr, val_int(res));
            return 1;
        }
        if ((jvm_slice_eq_cstr(mn, mnl, "toString") ||
             jvm_slice_eq_cstr(mn, mnl, "toUnsignedString")) &&
            jvm_slice_eq_cstr(md, mdl, "(II)Ljava/lang/String;")) {
            int is_unsigned = jvm_slice_eq_cstr(mn, mnl, "toUnsignedString");
            jvm_val_t radix_v, val_v;
            jvm_status_t rc = frame_pop(fr, &radix_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &val_v)) != JVM_OK) { *out_rc = rc; return 1; }
            if (val_v.kind != JVM_VAL_INT || radix_v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            uint8_t buf[34];
            uint32_t len;
            if (is_unsigned) {
                uint32_t r = (radix_v.v.i < 2 || radix_v.v.i > 36) ? 10U : (uint32_t)radix_v.v.i;
                len = fmt_u32_radix((uint32_t)val_v.v.i, r, buf);
            } else {
                len = fmt_i32_radix(val_v.v.i, radix_v.v.i, buf);
            }
            uint32_t sref = alloc_string(vm, buf, len);
            if (sref == 0U) { *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError"); return 1; }
            *out_rc = frame_push(fr, val_ref(sref));
            return 1;
        }
        if (jvm_slice_eq_cstr(md, mdl, "(I)Ljava/lang/String;")) {
            uint32_t radix = 0U;
            int is_signed_dec = 0;
            if (jvm_slice_eq_cstr(mn, mnl, "toString")) {
                is_signed_dec = 1;
            } else if (jvm_slice_eq_cstr(mn, mnl, "toUnsignedString")) {
                radix = 10U;
            } else if (jvm_slice_eq_cstr(mn, mnl, "toHexString")) {
                radix = 16U;
            } else if (jvm_slice_eq_cstr(mn, mnl, "toBinaryString")) {
                radix = 2U;
            } else if (jvm_slice_eq_cstr(mn, mnl, "toOctalString")) {
                radix = 8U;
            }
            if (!is_signed_dec && radix == 0U) {
                return 0;
            }
            jvm_val_t val_v;
            jvm_status_t rc = frame_pop(fr, &val_v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (val_v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            uint8_t buf[34];
            uint32_t len = is_signed_dec
                ? fmt_i32_radix(val_v.v.i, 10, buf)
                : fmt_u32_radix((uint32_t)val_v.v.i, radix, buf);
            uint32_t sref = alloc_string(vm, buf, len);
            if (sref == 0U) { *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError"); return 1; }
            *out_rc = frame_push(fr, val_ref(sref));
            return 1;
        }
        return 0;
    }

    if (jvm_slice_eq_cstr(cn, cnl, "java/lang/Long")) {
        int is_value_of = jvm_slice_eq_cstr(mn, mnl, "valueOf");
        if (is_value_of && jvm_slice_eq_cstr(md, mdl, "(J)Ljava/lang/Long;")) {
            jvm_val_t v;
            jvm_status_t rc = frame_pop(fr, &v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (v.kind != JVM_VAL_LONG) { *out_rc = JVM_ERR_VERIFY; return 1; }
            uint32_t ref = alloc_boxed_val(vm, JVM_T_LONG, v.v.l);
            if (ref == 0U) { *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError"); return 1; }
            *out_rc = frame_push(fr, val_ref(ref));
            return 1;
        }
        int is_parse_long = !is_value_of && jvm_slice_eq_cstr(mn, mnl, "parseLong");
        int is_parse_ulong = !is_value_of && !is_parse_long && jvm_slice_eq_cstr(mn, mnl, "parseUnsignedLong");
        if (is_parse_long || is_parse_ulong || is_value_of) {
            int has_radix;
            if (is_value_of) {
                has_radix = jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;I)Ljava/lang/Long;");
                if (!has_radix && !jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;)Ljava/lang/Long;")) {
                    return 0;
                }
            } else {
                has_radix = jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;I)J");
                if (!has_radix && !jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;)J")) {
                    return 0;
                }
            }
            jvm_val_t radix_v = val_int(10);
            jvm_val_t str_v;
            jvm_status_t rc = JVM_OK;
            if (has_radix) {
                rc = frame_pop(fr, &radix_v);
                if (rc != JVM_OK) { *out_rc = rc; return 1; }
                if (radix_v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            }
            rc = frame_pop(fr, &str_v);
            if (rc != JVM_OK) {
                *out_rc = rc;
                return 1;
            }
            if (str_v.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (str_v.v.ref == 0U) {
                *out_rc = throw_builtin(vm, "java/lang/NumberFormatException");
                return 1;
            }
            jvm_obj_t *s_obj = get_obj(vm, str_v.v.ref);
            if (s_obj == NULL || s_obj->kind != JVM_OBJ_STRING) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            int64_t parsed = 0;
            int ok;
            if (is_parse_ulong) {
                uint64_t uparsed = 0ULL;
                ok = parse_u64_radix(s_obj->data.bytes, s_obj->count, radix_v.v.i, &uparsed);
                parsed = (int64_t)uparsed;
            } else {
                ok = parse_i64_radix(s_obj->data.bytes, s_obj->count, radix_v.v.i, &parsed);
            }
            if (!ok) {
                *out_rc = throw_builtin(vm, "java/lang/NumberFormatException");
                return 1;
            }
            if (is_value_of) {
                uint32_t ref = alloc_boxed_val(vm, JVM_T_LONG, parsed);
                if (ref == 0U) { *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError"); return 1; }
                *out_rc = frame_push(fr, val_ref(ref));
            } else {
                *out_rc = frame_push(fr, val_long(parsed));
            }
            return 1;
        }
        if (jvm_slice_eq_cstr(md, mdl, "(J)I")) {
            int kind = 0;
            if (jvm_slice_eq_cstr(mn, mnl, "numberOfLeadingZeros")) {
                kind = 1;
            } else if (jvm_slice_eq_cstr(mn, mnl, "numberOfTrailingZeros")) {
                kind = 2;
            } else if (jvm_slice_eq_cstr(mn, mnl, "bitCount")) {
                kind = 3;
            } else if (jvm_slice_eq_cstr(mn, mnl, "signum")) {
                kind = 4;
            }
            if (kind == 0) {
                return 0;
            }
            jvm_val_t x_v;
            jvm_status_t rc = frame_pop(fr, &x_v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (x_v.kind != JVM_VAL_LONG) { *out_rc = JVM_ERR_VERIFY; return 1; }
            int64_t x = x_v.v.l;
            uint64_t u = (uint64_t)x;
            int32_t res = 0;
            switch (kind) {
            case 1: res = i64_nlz(u); break;
            case 2: res = (u == 0ULL) ? 64 : (63 - i64_nlz(u & (0ULL - u))); break;
            case 3: res = i32_bit_count((uint32_t)u) + i32_bit_count((uint32_t)(u >> 32)); break;
            default: res = (x > 0) ? 1 : ((x < 0) ? -1 : 0); break;
            }
            *out_rc = frame_push(fr, val_int(res));
            return 1;
        }
        if (jvm_slice_eq_cstr(mn, mnl, "reverseBytes") &&
            jvm_slice_eq_cstr(md, mdl, "(J)J")) {
            jvm_val_t x_v;
            jvm_status_t rc = frame_pop(fr, &x_v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (x_v.kind != JVM_VAL_LONG) { *out_rc = JVM_ERR_VERIFY; return 1; }
            uint64_t u = (uint64_t)x_v.v.l;
            uint64_t rev = ((uint64_t)i32_reverse_bytes((uint32_t)u) << 32) |
                           (uint64_t)i32_reverse_bytes((uint32_t)(u >> 32));
            *out_rc = frame_push(fr, val_long((int64_t)rev));
            return 1;
        }
        int is_rotl = jvm_slice_eq_cstr(mn, mnl, "rotateLeft");
        int is_rotr = jvm_slice_eq_cstr(mn, mnl, "rotateRight");
        if ((is_rotl || is_rotr) && jvm_slice_eq_cstr(md, mdl, "(JI)J")) {
            jvm_val_t dist_v, x_v;
            jvm_status_t rc = frame_pop(fr, &dist_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &x_v)) != JVM_OK) { *out_rc = rc; return 1; }
            if (x_v.kind != JVM_VAL_LONG || dist_v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            int64_t res = is_rotl ? i64_rotl((uint64_t)x_v.v.l, dist_v.v.i)
                                  : i64_rotr((uint64_t)x_v.v.l, dist_v.v.i);
            *out_rc = frame_push(fr, val_long(res));
            return 1;
        }
        int is_cmp = jvm_slice_eq_cstr(mn, mnl, "compare");
        int is_ucmp = !is_cmp && jvm_slice_eq_cstr(mn, mnl, "compareUnsigned");
        if ((is_cmp || is_ucmp) && jvm_slice_eq_cstr(md, mdl, "(JJ)I")) {
            jvm_val_t b_v, a_v;
            jvm_status_t rc = frame_pop(fr, &b_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &a_v)) != JVM_OK) { *out_rc = rc; return 1; }
            if (a_v.kind != JVM_VAL_LONG || b_v.kind != JVM_VAL_LONG) { *out_rc = JVM_ERR_VERIFY; return 1; }
            int32_t res;
            if (is_ucmp) {
                uint64_t ua = (uint64_t)a_v.v.l;
                uint64_t ub = (uint64_t)b_v.v.l;
                res = (ua < ub) ? -1 : ((ua == ub) ? 0 : 1);
            } else {
                res = (a_v.v.l < b_v.v.l) ? -1 : ((a_v.v.l == b_v.v.l) ? 0 : 1);
            }
            *out_rc = frame_push(fr, val_int(res));
            return 1;
        }
        int is_udiv = jvm_slice_eq_cstr(mn, mnl, "divideUnsigned");
        int is_urem = !is_udiv && jvm_slice_eq_cstr(mn, mnl, "remainderUnsigned");
        if ((is_udiv || is_urem) && jvm_slice_eq_cstr(md, mdl, "(JJ)J")) {
            jvm_val_t b_v, a_v;
            jvm_status_t rc = frame_pop(fr, &b_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &a_v)) != JVM_OK) { *out_rc = rc; return 1; }
            if (a_v.kind != JVM_VAL_LONG || b_v.kind != JVM_VAL_LONG) { *out_rc = JVM_ERR_VERIFY; return 1; }
            uint64_t ua = (uint64_t)a_v.v.l;
            uint64_t ub = (uint64_t)b_v.v.l;
            if (ub == 0ULL) {
                *out_rc = throw_builtin(vm, "java/lang/ArithmeticException");
                return 1;
            }
            uint64_t res = is_udiv ? (ua / ub) : (ua % ub);
            *out_rc = frame_push(fr, val_long((int64_t)res));
            return 1;
        }
        if ((jvm_slice_eq_cstr(mn, mnl, "toString") ||
             jvm_slice_eq_cstr(mn, mnl, "toUnsignedString")) &&
            jvm_slice_eq_cstr(md, mdl, "(JI)Ljava/lang/String;")) {
            int is_unsigned = jvm_slice_eq_cstr(mn, mnl, "toUnsignedString");
            jvm_val_t radix_v, val_v;
            jvm_status_t rc = frame_pop(fr, &radix_v);
            if (rc != JVM_OK || (rc = frame_pop(fr, &val_v)) != JVM_OK) { *out_rc = rc; return 1; }
            if (val_v.kind != JVM_VAL_LONG || radix_v.kind != JVM_VAL_INT) { *out_rc = JVM_ERR_VERIFY; return 1; }
            uint8_t buf[66];
            uint32_t len;
            if (is_unsigned) {
                uint32_t r = (radix_v.v.i < 2 || radix_v.v.i > 36) ? 10U : (uint32_t)radix_v.v.i;
                len = fmt_u64_radix((uint64_t)val_v.v.l, r, buf);
            } else {
                len = fmt_i64_radix(val_v.v.l, radix_v.v.i, buf);
            }
            uint32_t sref = alloc_string(vm, buf, len);
            if (sref == 0U) { *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError"); return 1; }
            *out_rc = frame_push(fr, val_ref(sref));
            return 1;
        }
        if (jvm_slice_eq_cstr(md, mdl, "(J)Ljava/lang/String;")) {
            uint32_t radix = 0U;
            int is_signed_dec = 0;
            if (jvm_slice_eq_cstr(mn, mnl, "toString")) {
                is_signed_dec = 1;
            } else if (jvm_slice_eq_cstr(mn, mnl, "toUnsignedString")) {
                radix = 10U;
            } else if (jvm_slice_eq_cstr(mn, mnl, "toHexString")) {
                radix = 16U;
            } else if (jvm_slice_eq_cstr(mn, mnl, "toBinaryString")) {
                radix = 2U;
            } else if (jvm_slice_eq_cstr(mn, mnl, "toOctalString")) {
                radix = 8U;
            }
            if (!is_signed_dec && radix == 0U) {
                return 0;
            }
            jvm_val_t val_v;
            jvm_status_t rc = frame_pop(fr, &val_v);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (val_v.kind != JVM_VAL_LONG) { *out_rc = JVM_ERR_VERIFY; return 1; }
            uint8_t buf[66];
            uint32_t len = is_signed_dec
                ? fmt_i64_radix(val_v.v.l, 10, buf)
                : fmt_u64_radix((uint64_t)val_v.v.l, radix, buf);
            uint32_t sref = alloc_string(vm, buf, len);
            if (sref == 0U) { *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError"); return 1; }
            *out_rc = frame_push(fr, val_ref(sref));
            return 1;
        }
        return 0;
    }

    if (!jvm_slice_eq_cstr(cn, cnl, "java/lang/String") ||
        !jvm_slice_eq_cstr(mn, mnl, "valueOf")) {
        return 0;
    }
    if (jvm_slice_eq_cstr(md, mdl, "(I)Ljava/lang/String;")) {
        jvm_val_t arg_v;
        jvm_status_t rc = frame_pop(fr, &arg_v);
        if (rc != JVM_OK) {
            *out_rc = rc;
            return 1;
        }
        if (arg_v.kind != JVM_VAL_INT) {
            *out_rc = JVM_ERR_VERIFY;
            return 1;
        }
        uint8_t num_buf[16];
        uint32_t num_len = fmt_i32_dec(arg_v.v.i, num_buf);
        uint32_t sref = alloc_string(vm, num_buf, num_len);
        if (sref == 0U) {
            *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
            return 1;
        }
        *out_rc = frame_push(fr, val_ref(sref));
        return 1;
    }
    if (jvm_slice_eq_cstr(md, mdl, "(J)Ljava/lang/String;")) {
        jvm_val_t arg_v;
        jvm_status_t rc = frame_pop(fr, &arg_v);
        if (rc != JVM_OK) {
            *out_rc = rc;
            return 1;
        }
        if (arg_v.kind != JVM_VAL_LONG) {
            *out_rc = JVM_ERR_VERIFY;
            return 1;
        }
        uint8_t num_buf[24];
        uint32_t num_len = fmt_i64_dec(arg_v.v.l, num_buf);
        uint32_t sref = alloc_string(vm, num_buf, num_len);
        if (sref == 0U) {
            *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
            return 1;
        }
        *out_rc = frame_push(fr, val_ref(sref));
        return 1;
    }
    if (jvm_slice_eq_cstr(md, mdl, "(Z)Ljava/lang/String;")) {
        jvm_val_t arg_v;
        jvm_status_t rc = frame_pop(fr, &arg_v);
        if (rc != JVM_OK) {
            *out_rc = rc;
            return 1;
        }
        if (arg_v.kind != JVM_VAL_INT) {
            *out_rc = JVM_ERR_VERIFY;
            return 1;
        }
        uint32_t lit_len = 0U;
        const uint8_t *lit = bool_bytes(arg_v.v.i, &lit_len);
        uint32_t sref = alloc_string(vm, lit, lit_len);
        if (sref == 0U) {
            *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
            return 1;
        }
        *out_rc = frame_push(fr, val_ref(sref));
        return 1;
    }
    if (jvm_slice_eq_cstr(md, mdl, "(C)Ljava/lang/String;")) {
        jvm_val_t arg_v;
        jvm_status_t rc = frame_pop(fr, &arg_v);
        if (rc != JVM_OK) {
            *out_rc = rc;
            return 1;
        }
        if (arg_v.kind != JVM_VAL_INT) {
            *out_rc = JVM_ERR_VERIFY;
            return 1;
        }
        uint8_t enc_buf[3];
        uint32_t enc_len = encode_mutf8_char(
            (uint16_t)((uint32_t)arg_v.v.i & 0xFFFFU), enc_buf);
        uint32_t sref = alloc_string(vm, enc_buf, enc_len);
        if (sref == 0U) {
            *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
            return 1;
        }
        *out_rc = frame_push(fr, val_ref(sref));
        return 1;
    }
    if (jvm_slice_eq_cstr(md, mdl, "([C)Ljava/lang/String;")) {
        if (fr->sp < 1U) {
            *out_rc = JVM_ERR_STACK_UNDERFLOW;
            return 1;
        }
        jvm_val_t arr_v = fr->stack[fr->sp - 1U];
        if (arr_v.kind != JVM_VAL_REF) {
            *out_rc = JVM_ERR_VERIFY;
            return 1;
        }
        if (arr_v.v.ref == 0U) {
            fr->sp -= 1U;
            *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
            return 1;
        }
        jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
        if (arr == NULL || arr->kind != JVM_OBJ_CHAR_ARRAY) {
            *out_rc = JVM_ERR_VERIFY;
            return 1;
        }
        *out_rc = str_value_of_chars(vm, fr, 1U, arr_v.v.ref, 0, (int32_t)arr->count);
        return 1;
    }
    if (jvm_slice_eq_cstr(md, mdl, "([CII)Ljava/lang/String;")) {
        if (fr->sp < 3U) {
            *out_rc = JVM_ERR_STACK_UNDERFLOW;
            return 1;
        }
        jvm_val_t count_v = fr->stack[fr->sp - 1U];
        jvm_val_t off_v = fr->stack[fr->sp - 2U];
        jvm_val_t arr_v = fr->stack[fr->sp - 3U];
        if (arr_v.kind != JVM_VAL_REF || off_v.kind != JVM_VAL_INT || count_v.kind != JVM_VAL_INT) {
            *out_rc = JVM_ERR_VERIFY;
            return 1;
        }
        *out_rc = str_value_of_chars(vm, fr, 3U, arr_v.v.ref, off_v.v.i, count_v.v.i);
        return 1;
    }
    return 0;
}

/* Validate a relative VfsScope path (mirrors os/pal_probe.fs validateVfsPathBytes).
 * Returns 0 on success, JVM_PAL_EPERM on traversal/absolute escape, or JVM_PAL_EINVAL.
 */
static int validate_vfs_rel_path(const uint8_t *buf, uint32_t len, int allow_empty) {
    if (len > JVM_VFS_MAX_PATH_LEN) {
        return JVM_PAL_EINVAL;
    }
    if (len == 0U) {
        return allow_empty ? 0 : JVM_PAL_EINVAL;
    }
    if (buf == NULL) {
        return JVM_PAL_EINVAL;
    }
    if (buf[0] == (uint8_t)'/') {
        return JVM_PAL_EPERM;
    }
    if (buf[len - 1U] == (uint8_t)'/') {
        return JVM_PAL_EINVAL;
    }
    uint32_t seg_count = 0U;
    uint32_t pos = 0U;
    while (pos < len) {
        uint32_t seg_start = pos;
        while (pos < len && buf[pos] != (uint8_t)'/') {
            uint8_t c = buf[pos];
            if (c < 32U || c >= 127U || c == (uint8_t)'\\') {
                return JVM_PAL_EINVAL;
            }
            pos++;
        }
        uint32_t seg_len = pos - seg_start;
        if (seg_len == 0U || seg_len > JVM_VFS_NAME_MAX) {
            return JVM_PAL_EINVAL;
        }
        if (seg_len == 1U && buf[seg_start] == (uint8_t)'.') {
            return JVM_PAL_EINVAL;
        }
        if (seg_len == 2U && buf[seg_start] == (uint8_t)'.' && buf[seg_start + 1U] == (uint8_t)'.') {
            return JVM_PAL_EPERM;
        }
        seg_count++;
        if (seg_count > 16U) {
            return JVM_PAL_EINVAL;
        }
        if (pos < len) {
            pos++;
            if (pos >= len || buf[pos] == (uint8_t)'/') {
                return JVM_PAL_EINVAL;
            }
        }
    }
    return 0;
}

static int get_vfs_last_err(const jvm_vm_t *vm) {
    if (vm->caps.vfs_last_err != NULL) {
        return vm->caps.vfs_last_err(vm->caps.ctx);
    }
    return JVM_PAL_EPERM;
}

static jvm_status_t throw_for_vfs_err(jvm_vm_t *vm, int pal_err) {
    switch (pal_err) {
    case JVM_PAL_EPERM:
    case JVM_PAL_EACCES:
    case JVM_PAL_EREVOKED:
    case JVM_PAL_ENOSYS:
        return throw_builtin(vm, "java/lang/SecurityException");
    case JVM_PAL_ENOMEM:
        return throw_builtin(vm, "java/lang/OutOfMemoryError");
    case JVM_PAL_EINVAL:
    case JVM_PAL_ENOENT:
    default:
        return throw_builtin(vm, "java/lang/IllegalArgumentException");
    }
}

static int check_vfs_path_or_throw(
    jvm_vm_t *vm,
    const jvm_obj_t *str_obj,
    int allow_empty,
    jvm_status_t *out_rc)
{
    int perr = validate_vfs_rel_path(str_obj->data.bytes, str_obj->count, allow_empty);
    if (perr != 0) {
        *out_rc = (perr == JVM_PAL_EPERM)
            ? throw_builtin(vm, "java/lang/SecurityException")
            : throw_builtin(vm, "java/lang/IllegalArgumentException");
        return 0;
    }
    return 1;
}

static int check_vfs_cap_enabled(jvm_vm_t *vm, jvm_status_t *out_rc) {
    if (!vm->caps.allow_vfs || vm->caps.vfs_cap == 0ULL) {
        *out_rc = throw_builtin(vm, "java/lang/SecurityException");
        return 0;
    }
    return 1;
}

static int validate_vfs_dirent_name(const char *name, uint32_t name_len) {
    if (name_len == 0U || name_len > JVM_VFS_NAME_MAX) {
        return 0;
    }
    if ((name_len == 1U && name[0] == '.') ||
        (name_len == 2U && name[0] == '.' && name[1] == '.')) {
        return 0;
    }
    for (uint32_t i = 0U; i < name_len; i++) {
        uint8_t c = (uint8_t)name[i];
        if (c < 32U || c >= 127U || c == (uint8_t)'/' || c == (uint8_t)'\\') {
            return 0;
        }
    }
    return 1;
}

static jvm_status_t rbt_log_write_bytes(
    jvm_vm_t *vm,
    jvm_frame_t *caller,
    const uint8_t *buf,
    uint32_t len)
{
    if (len > JVM_LOG_MAX_LEN) {
        return throw_builtin(vm, "java/lang/IllegalArgumentException");
    }
    const void *src = (len == 0U) ? (const void *)"" : (const void *)buf;
    int64_t nwritten = vm->caps.write_log(vm->caps.ctx, vm->caps.log_cap, src, (size_t)len);
    if (nwritten < 0L) {
        return throw_for_vfs_err(vm, get_vfs_last_err(vm));
    }
    if ((uint64_t)nwritten > (uint64_t)len) {
        return throw_builtin(vm, "java/lang/IllegalArgumentException");
    }
    return frame_push(caller, val_int((int32_t)nwritten));
}

/* Dispatch explicit capability-only rbt.cap.* natives.
 * Returns 1 if handled (with *out_rc set to JVM_OK or unwind result),
 * or 0 if target is not an rbt.cap.* native.
 */
static int try_invoke_rbt_cap(
    jvm_vm_t *vm,
    jvm_frame_t *caller,
    const uint8_t *cname,
    size_t cname_len,
    const uint8_t *mname,
    size_t mname_len,
    const uint8_t *desc,
    size_t desc_len,
    jvm_status_t *out_rc)
{
    if (!jvm_slice_starts_with(cname, cname_len, "rbt/cap/")) {
        return 0;
    }

    if (jvm_slice_eq_cstr(cname, cname_len, "rbt/cap/Clock") &&
        jvm_slice_eq_cstr(mname, mname_len, "nowNs") &&
        jvm_slice_eq_cstr(desc, desc_len, "()J")) {
        if (!vm->caps.allow_clock || vm->caps.clock_now_ns == NULL) {
            *out_rc = throw_builtin(vm, "java/lang/SecurityException");
            return 1;
        }
        uint64_t ns = 0;
        if (vm->caps.clock_now_ns(vm->caps.ctx, &ns) != 0) {
            *out_rc = throw_builtin(vm, "java/lang/SecurityException");
            return 1;
        }
        *out_rc = frame_push(caller, val_long((int64_t)ns));
        return 1;
    }

    if (jvm_slice_eq_cstr(cname, cname_len, "rbt/cap/Random") &&
        jvm_slice_eq_cstr(mname, mname_len, "nextBytes") &&
        jvm_slice_eq_cstr(desc, desc_len, "([B)I")) {
        jvm_val_t arr_val;
        jvm_status_t rc = frame_pop(caller, &arr_val);
        if (rc != JVM_OK) {
            *out_rc = rc;
            return 1;
        }
        if (!vm->caps.allow_random || vm->caps.get_random == NULL) {
            *out_rc = throw_builtin(vm, "java/lang/SecurityException");
            return 1;
        }
        if (arr_val.kind != JVM_VAL_REF) {
            *out_rc = JVM_ERR_VERIFY;
            return 1;
        }
        jvm_obj_t *obj = get_obj(vm, arr_val.v.ref);
        if (obj == NULL) {
            *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
            return 1;
        }
        if (obj->kind != JVM_OBJ_BYTE_ARRAY) {
            *out_rc = JVM_ERR_VERIFY;
            return 1;
        }
        if (obj->count > 0U &&
            vm->caps.get_random(vm->caps.ctx, obj->data.bytes, obj->count) != 0) {
            *out_rc = throw_builtin(vm, "java/lang/SecurityException");
            return 1;
        }
        *out_rc = frame_push(caller, val_int((int32_t)obj->count));
        return 1;
    }

    if (jvm_slice_eq_cstr(cname, cname_len, "rbt/cap/Pkg") &&
        jvm_slice_eq_cstr(mname, mname_len, "openAsset") &&
        jvm_slice_eq_cstr(desc, desc_len, "(JJ)J")) {
        jvm_val_t lo_val, hi_val;
        jvm_status_t rc = frame_pop(caller, &lo_val);
        if (rc != JVM_OK) {
            *out_rc = rc;
            return 1;
        }
        rc = frame_pop(caller, &hi_val);
        if (rc != JVM_OK) {
            *out_rc = rc;
            return 1;
        }
        if (!vm->caps.allow_pkg || vm->caps.pkg_open_asset == NULL || vm->caps.pkg_cap == 0U) {
            *out_rc = throw_builtin(vm, "java/lang/SecurityException");
            return 1;
        }
        uint64_t asset_size = 0;
        int64_t handle = vm->caps.pkg_open_asset(
            vm->caps.ctx,
            vm->caps.pkg_cap,
            (uint64_t)hi_val.v.l,
            (uint64_t)lo_val.v.l,
            &asset_size);
        vm->last_asset_size = (handle >= 0) ? asset_size : 0U;
        *out_rc = frame_push(caller, val_long(handle));
        return 1;
    }

    if (jvm_slice_eq_cstr(cname, cname_len, "rbt/cap/Pkg") &&
        jvm_slice_eq_cstr(mname, mname_len, "lastAssetSize") &&
        jvm_slice_eq_cstr(desc, desc_len, "()J")) {
        if (!vm->caps.allow_pkg) {
            *out_rc = throw_builtin(vm, "java/lang/SecurityException");
            return 1;
        }
        *out_rc = frame_push(caller, val_long((int64_t)vm->last_asset_size));
        return 1;
    }

    if (jvm_slice_eq_cstr(cname, cname_len, "rbt/cap/Pkg") &&
        jvm_slice_eq_cstr(mname, mname_len, "readAsset") &&
        jvm_slice_eq_cstr(desc, desc_len, "(JJ[B)I")) {
        jvm_val_t arr_val, off_val, handle_val;
        jvm_status_t rc = frame_pop(caller, &arr_val);
        if (rc != JVM_OK) { *out_rc = rc; return 1; }
        rc = frame_pop(caller, &off_val);
        if (rc != JVM_OK) { *out_rc = rc; return 1; }
        rc = frame_pop(caller, &handle_val);
        if (rc != JVM_OK) { *out_rc = rc; return 1; }
        if (!vm->caps.allow_pkg || vm->caps.pkg_read_asset == NULL || vm->caps.pkg_cap == 0U) {
            *out_rc = throw_builtin(vm, "java/lang/SecurityException");
            return 1;
        }
        if (arr_val.kind != JVM_VAL_REF || off_val.kind != JVM_VAL_LONG || handle_val.kind != JVM_VAL_LONG) {
            *out_rc = JVM_ERR_VERIFY;
            return 1;
        }
        jvm_obj_t *dst = get_obj(vm, arr_val.v.ref);
        if (dst == NULL) {
            *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
            return 1;
        }
        if (dst->kind != JVM_OBJ_BYTE_ARRAY) {
            *out_rc = JVM_ERR_VERIFY;
            return 1;
        }
        if (handle_val.v.l <= 0L || off_val.v.l < 0L || dst->count > JVM_VFS_MAX_IO_LEN) {
            *out_rc = throw_builtin(vm, "java/lang/IllegalArgumentException");
            return 1;
        }
        uint8_t empty_read_dummy = 0U;
        void *read_dst = (dst->count == 0U) ? (void *)&empty_read_dummy : (void *)dst->data.bytes;
        int64_t nread = vm->caps.pkg_read_asset(
            vm->caps.ctx,
            handle_val.v.l,
            (uint64_t)off_val.v.l,
            read_dst,
            (size_t)dst->count);
        if (nread < 0L) {
            *out_rc = throw_for_vfs_err(vm, get_vfs_last_err(vm));
            return 1;
        }
        if ((uint64_t)nread > (uint64_t)dst->count) {
            *out_rc = throw_builtin(vm, "java/lang/IllegalArgumentException");
            return 1;
        }
        *out_rc = frame_push(caller, val_int((int32_t)nread));
        return 1;
    }

    if (jvm_slice_eq_cstr(cname, cname_len, "rbt/cap/Pkg") &&
        jvm_slice_eq_cstr(mname, mname_len, "closeAsset") &&
        jvm_slice_eq_cstr(desc, desc_len, "(J)I")) {
        jvm_val_t handle_val;
        jvm_status_t rc = frame_pop(caller, &handle_val);
        if (rc != JVM_OK) { *out_rc = rc; return 1; }
        if (!vm->caps.allow_pkg || vm->caps.pkg_close_asset == NULL || vm->caps.pkg_cap == 0U) {
            *out_rc = throw_builtin(vm, "java/lang/SecurityException");
            return 1;
        }
        if (handle_val.kind != JVM_VAL_LONG) {
            *out_rc = JVM_ERR_VERIFY;
            return 1;
        }
        if (handle_val.v.l <= 0L) {
            *out_rc = throw_builtin(vm, "java/lang/IllegalArgumentException");
            return 1;
        }
        if (vm->caps.pkg_close_asset(vm->caps.ctx, handle_val.v.l) != 0) {
            *out_rc = throw_for_vfs_err(vm, get_vfs_last_err(vm));
            return 1;
        }
        *out_rc = frame_push(caller, val_int(0));
        return 1;
    }

    if (jvm_slice_eq_cstr(cname, cname_len, "rbt/cap/Log")) {
        if (jvm_slice_eq_cstr(mname, mname_len, "write") &&
            jvm_slice_eq_cstr(desc, desc_len, "([BI)I")) {
            jvm_val_t len_val, arr_val;
            jvm_status_t rc = frame_pop(caller, &len_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            rc = frame_pop(caller, &arr_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (!vm->caps.allow_log || vm->caps.log_cap == 0ULL || vm->caps.write_log == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/SecurityException");
                return 1;
            }
            if (len_val.kind != JVM_VAL_INT || arr_val.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_obj_t *src = get_obj(vm, arr_val.v.ref);
            if (src == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            if (src->kind != JVM_OBJ_BYTE_ARRAY) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (len_val.v.i < 0 || (uint32_t)len_val.v.i > src->count) {
                *out_rc = throw_builtin(vm, "java/lang/ArrayIndexOutOfBoundsException");
                return 1;
            }
            *out_rc = rbt_log_write_bytes(vm, caller, src->data.bytes, (uint32_t)len_val.v.i);
            return 1;
        }

        if (jvm_slice_eq_cstr(mname, mname_len, "write") &&
            jvm_slice_eq_cstr(desc, desc_len, "(Ljava/lang/String;)I")) {
            jvm_val_t str_val;
            jvm_status_t rc = frame_pop(caller, &str_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (!vm->caps.allow_log || vm->caps.log_cap == 0ULL || vm->caps.write_log == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/SecurityException");
                return 1;
            }
            if (str_val.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_obj_t *str_obj = get_obj(vm, str_val.v.ref);
            if (str_obj == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            if (str_obj->kind != JVM_OBJ_STRING) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            *out_rc = rbt_log_write_bytes(vm, caller, str_obj->data.bytes, str_obj->count);
            return 1;
        }
    }

    if (jvm_slice_eq_cstr(cname, cname_len, "rbt/cap/Vfs")) {
        if (jvm_slice_eq_cstr(mname, mname_len, "open") &&
            jvm_slice_eq_cstr(desc, desc_len, "(Ljava/lang/String;I)J")) {
            jvm_val_t rights_val, path_val;
            jvm_status_t rc = frame_pop(caller, &rights_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            rc = frame_pop(caller, &path_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (!check_vfs_cap_enabled(vm, out_rc)) return 1;
            if (vm->caps.vfs_open == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/SecurityException");
                return 1;
            }
            if (rights_val.kind != JVM_VAL_INT || path_val.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_obj_t *path_obj = get_obj(vm, path_val.v.ref);
            if (path_obj == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            if (path_obj->kind != JVM_OBJ_STRING) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            uint32_t rights = (uint32_t)rights_val.v.i;
            if (rights_val.v.i <= 0 || (rights & ~(JVM_VFS_RIGHT_READ | JVM_VFS_RIGHT_WRITE)) != 0U) {
                *out_rc = throw_builtin(vm, "java/lang/IllegalArgumentException");
                return 1;
            }
            if (!check_vfs_path_or_throw(vm, path_obj, 0, out_rc)) return 1;
            int64_t fd = vm->caps.vfs_open(
                vm->caps.ctx,
                vm->caps.vfs_cap,
                (const char *)path_obj->data.bytes,
                (size_t)path_obj->count,
                rights);
            if (fd <= 0L) {
                *out_rc = throw_for_vfs_err(vm, get_vfs_last_err(vm));
                return 1;
            }
            *out_rc = frame_push(caller, val_long(fd));
            return 1;
        }

        if (jvm_slice_eq_cstr(mname, mname_len, "read") &&
            jvm_slice_eq_cstr(desc, desc_len, "(JJ[B)I")) {
            jvm_val_t arr_val, off_val, fd_val;
            jvm_status_t rc = frame_pop(caller, &arr_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            rc = frame_pop(caller, &off_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            rc = frame_pop(caller, &fd_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (!check_vfs_cap_enabled(vm, out_rc)) return 1;
            if (vm->caps.vfs_read == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/SecurityException");
                return 1;
            }
            if (arr_val.kind != JVM_VAL_REF || off_val.kind != JVM_VAL_LONG || fd_val.kind != JVM_VAL_LONG) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_obj_t *dst = get_obj(vm, arr_val.v.ref);
            if (dst == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            if (dst->kind != JVM_OBJ_BYTE_ARRAY) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (fd_val.v.l <= 0L || off_val.v.l < 0L || dst->count > JVM_VFS_MAX_IO_LEN) {
                *out_rc = throw_builtin(vm, "java/lang/IllegalArgumentException");
                return 1;
            }
            uint8_t empty_read_dummy = 0U;
            void *read_dst = (dst->count == 0U) ? (void *)&empty_read_dummy : (void *)dst->data.bytes;
            int64_t nread = vm->caps.vfs_read(
                vm->caps.ctx,
                vm->caps.vfs_cap,
                fd_val.v.l,
                (uint64_t)off_val.v.l,
                read_dst,
                (size_t)dst->count);
            if (nread < 0L) {
                *out_rc = throw_for_vfs_err(vm, get_vfs_last_err(vm));
                return 1;
            }
            if ((uint64_t)nread > (uint64_t)dst->count) {
                *out_rc = throw_builtin(vm, "java/lang/IllegalArgumentException");
                return 1;
            }
            *out_rc = frame_push(caller, val_int((int32_t)nread));
            return 1;
        }

        if (jvm_slice_eq_cstr(mname, mname_len, "write") &&
            jvm_slice_eq_cstr(desc, desc_len, "(JJ[BI)I")) {
            jvm_val_t len_val, arr_val, off_val, fd_val;
            jvm_status_t rc = frame_pop(caller, &len_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            rc = frame_pop(caller, &arr_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            rc = frame_pop(caller, &off_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            rc = frame_pop(caller, &fd_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (!check_vfs_cap_enabled(vm, out_rc)) return 1;
            if (vm->caps.vfs_write == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/SecurityException");
                return 1;
            }
            if (len_val.kind != JVM_VAL_INT || arr_val.kind != JVM_VAL_REF ||
                off_val.kind != JVM_VAL_LONG || fd_val.kind != JVM_VAL_LONG) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_obj_t *src = get_obj(vm, arr_val.v.ref);
            if (src == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            if (src->kind != JVM_OBJ_BYTE_ARRAY) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (len_val.v.i < 0 || (uint32_t)len_val.v.i > src->count) {
                *out_rc = throw_builtin(vm, "java/lang/ArrayIndexOutOfBoundsException");
                return 1;
            }
            if (fd_val.v.l <= 0L || off_val.v.l < 0L || (uint32_t)len_val.v.i > JVM_VFS_MAX_IO_LEN) {
                *out_rc = throw_builtin(vm, "java/lang/IllegalArgumentException");
                return 1;
            }
            const void *write_src = (len_val.v.i == 0) ? (const void *)"" : (const void *)src->data.bytes;
            int64_t nwritten = vm->caps.vfs_write(
                vm->caps.ctx,
                vm->caps.vfs_cap,
                fd_val.v.l,
                (uint64_t)off_val.v.l,
                write_src,
                (size_t)(uint32_t)len_val.v.i);
            if (nwritten < 0L) {
                *out_rc = throw_for_vfs_err(vm, get_vfs_last_err(vm));
                return 1;
            }
            if ((uint64_t)nwritten > (uint64_t)(uint32_t)len_val.v.i) {
                *out_rc = throw_builtin(vm, "java/lang/IllegalArgumentException");
                return 1;
            }
            *out_rc = frame_push(caller, val_int((int32_t)nwritten));
            return 1;
        }

        if (jvm_slice_eq_cstr(mname, mname_len, "stat") &&
            jvm_slice_eq_cstr(desc, desc_len, "(Ljava/lang/String;[J)I")) {
            jvm_val_t out_val, path_val;
            jvm_status_t rc = frame_pop(caller, &out_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            rc = frame_pop(caller, &path_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (!check_vfs_cap_enabled(vm, out_rc)) return 1;
            if (vm->caps.vfs_stat == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/SecurityException");
                return 1;
            }
            if (out_val.kind != JVM_VAL_REF || path_val.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_obj_t *path_obj = get_obj(vm, path_val.v.ref);
            jvm_obj_t *out_arr = get_obj(vm, out_val.v.ref);
            if (path_obj == NULL || out_arr == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            if (path_obj->kind != JVM_OBJ_STRING || out_arr->kind != JVM_OBJ_LONG_ARRAY) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (out_arr->count < 2U) {
                *out_rc = throw_builtin(vm, "java/lang/IllegalArgumentException");
                return 1;
            }
            if (!check_vfs_path_or_throw(vm, path_obj, 1, out_rc)) return 1;
            jvm_vfs_stat_t st;
            jvm_memset(&st, 0, sizeof(st));
            if (vm->caps.vfs_stat(
                    vm->caps.ctx,
                    vm->caps.vfs_cap,
                    (const char *)path_obj->data.bytes,
                    (size_t)path_obj->count,
                    &st) != 0) {
                int perr = get_vfs_last_err(vm);
                if (perr == JVM_PAL_ENOENT) {
                    *out_rc = frame_push(caller, val_int(-1));
                    return 1;
                }
                *out_rc = throw_for_vfs_err(vm, perr);
                return 1;
            }
            out_arr->data.longs[0] = (int64_t)st.is_dir;
            out_arr->data.longs[1] = st.size;
            *out_rc = frame_push(caller, val_int(0));
            return 1;
        }

        if (jvm_slice_eq_cstr(mname, mname_len, "mkdir") &&
            jvm_slice_eq_cstr(desc, desc_len, "(Ljava/lang/String;)I")) {
            jvm_val_t path_val;
            jvm_status_t rc = frame_pop(caller, &path_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (!check_vfs_cap_enabled(vm, out_rc)) return 1;
            if (vm->caps.vfs_mkdir == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/SecurityException");
                return 1;
            }
            if (path_val.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_obj_t *path_obj = get_obj(vm, path_val.v.ref);
            if (path_obj == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            if (path_obj->kind != JVM_OBJ_STRING) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (!check_vfs_path_or_throw(vm, path_obj, 0, out_rc)) return 1;
            if (vm->caps.vfs_mkdir(
                    vm->caps.ctx,
                    vm->caps.vfs_cap,
                    (const char *)path_obj->data.bytes,
                    (size_t)path_obj->count) != 0) {
                *out_rc = throw_for_vfs_err(vm, get_vfs_last_err(vm));
                return 1;
            }
            *out_rc = frame_push(caller, val_int(0));
            return 1;
        }

        if (jvm_slice_eq_cstr(mname, mname_len, "list") &&
            jvm_slice_eq_cstr(desc, desc_len, "(Ljava/lang/String;)[Ljava/lang/String;")) {
            jvm_val_t path_val;
            jvm_status_t rc = frame_pop(caller, &path_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (!check_vfs_cap_enabled(vm, out_rc)) return 1;
            if (vm->caps.vfs_list == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/SecurityException");
                return 1;
            }
            if (path_val.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_obj_t *path_obj = get_obj(vm, path_val.v.ref);
            if (path_obj == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            if (path_obj->kind != JVM_OBJ_STRING) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (!check_vfs_path_or_throw(vm, path_obj, 1, out_rc)) return 1;
            jvm_memset(vm->vfs_list_buf, 0, sizeof(vm->vfs_list_buf));
            uint64_t total = 0ULL;
            int64_t count = vm->caps.vfs_list(
                vm->caps.ctx,
                vm->caps.vfs_cap,
                (const char *)path_obj->data.bytes,
                (size_t)path_obj->count,
                vm->vfs_list_buf,
                JVM_VFS_MAX_LIST_ENTRIES,
                &total);
            if (count < 0L) {
                *out_rc = throw_for_vfs_err(vm, get_vfs_last_err(vm));
                return 1;
            }
            if ((uint64_t)count > JVM_VFS_MAX_LIST_ENTRIES) {
                *out_rc = throw_builtin(vm, "java/lang/IllegalArgumentException");
                return 1;
            }
            uint32_t arr_ref = alloc_ref_array(
                vm,
                (const uint8_t *)"java/lang/String",
                16U,
                (int32_t)count);
            if (arr_ref == 0U) {
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            /* Keep arr_ref rooted on caller operand stack across alloc_string GC calls. */
            rc = frame_push(caller, val_ref(arr_ref));
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            for (int32_t i = 0; i < (int32_t)count; i++) {
                uint32_t nlen = vm->vfs_list_buf[i].name_len;
                if (!validate_vfs_dirent_name(vm->vfs_list_buf[i].name, nlen)) {
                    (void)frame_pop(caller, &path_val);
                    *out_rc = throw_builtin(vm, "java/lang/IllegalArgumentException");
                    return 1;
                }
                uint32_t sref = alloc_string(
                    vm,
                    (const uint8_t *)vm->vfs_list_buf[i].name,
                    nlen);
                if (sref == 0U) {
                    (void)frame_pop(caller, &path_val);
                    *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                    return 1;
                }
                jvm_obj_t *arr_obj = get_obj(vm, arr_ref);
                arr_obj->data.refs[i] = sref;
            }
            *out_rc = JVM_OK;
            return 1;
        }

        if (jvm_slice_eq_cstr(mname, mname_len, "rename") &&
            jvm_slice_eq_cstr(desc, desc_len, "(Ljava/lang/String;Ljava/lang/String;)I")) {
            jvm_val_t new_val, old_val;
            jvm_status_t rc = frame_pop(caller, &new_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            rc = frame_pop(caller, &old_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (!check_vfs_cap_enabled(vm, out_rc)) return 1;
            if (vm->caps.vfs_rename == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/SecurityException");
                return 1;
            }
            if (new_val.kind != JVM_VAL_REF || old_val.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_obj_t *old_obj = get_obj(vm, old_val.v.ref);
            jvm_obj_t *new_obj = get_obj(vm, new_val.v.ref);
            if (old_obj == NULL || new_obj == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            if (old_obj->kind != JVM_OBJ_STRING || new_obj->kind != JVM_OBJ_STRING) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (!check_vfs_path_or_throw(vm, old_obj, 0, out_rc)) return 1;
            if (!check_vfs_path_or_throw(vm, new_obj, 0, out_rc)) return 1;
            if (vm->caps.vfs_rename(
                    vm->caps.ctx,
                    vm->caps.vfs_cap,
                    (const char *)old_obj->data.bytes,
                    (size_t)old_obj->count,
                    (const char *)new_obj->data.bytes,
                    (size_t)new_obj->count) != 0) {
                *out_rc = throw_for_vfs_err(vm, get_vfs_last_err(vm));
                return 1;
            }
            *out_rc = frame_push(caller, val_int(0));
            return 1;
        }

        if (jvm_slice_eq_cstr(mname, mname_len, "truncate") &&
            jvm_slice_eq_cstr(desc, desc_len, "(JJ)I")) {
            jvm_val_t sz_val, fd_val;
            jvm_status_t rc = frame_pop(caller, &sz_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            rc = frame_pop(caller, &fd_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (!check_vfs_cap_enabled(vm, out_rc)) return 1;
            if (vm->caps.vfs_truncate == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/SecurityException");
                return 1;
            }
            if (sz_val.kind != JVM_VAL_LONG || fd_val.kind != JVM_VAL_LONG) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (fd_val.v.l <= 0L || sz_val.v.l < 0L) {
                *out_rc = throw_builtin(vm, "java/lang/IllegalArgumentException");
                return 1;
            }
            if ((uint64_t)sz_val.v.l > JVM_VFS_MAX_IO_LEN) {
                *out_rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                return 1;
            }
            if (vm->caps.vfs_truncate(
                    vm->caps.ctx,
                    vm->caps.vfs_cap,
                    fd_val.v.l,
                    (uint64_t)sz_val.v.l) != 0) {
                *out_rc = throw_for_vfs_err(vm, get_vfs_last_err(vm));
                return 1;
            }
            *out_rc = frame_push(caller, val_int(0));
            return 1;
        }

        if (jvm_slice_eq_cstr(mname, mname_len, "close") &&
            jvm_slice_eq_cstr(desc, desc_len, "(J)I")) {
            jvm_val_t fd_val;
            jvm_status_t rc = frame_pop(caller, &fd_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (!check_vfs_cap_enabled(vm, out_rc)) return 1;
            if (vm->caps.vfs_close == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/SecurityException");
                return 1;
            }
            if (fd_val.kind != JVM_VAL_LONG) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (fd_val.v.l <= 0L) {
                *out_rc = throw_builtin(vm, "java/lang/IllegalArgumentException");
                return 1;
            }
            if (vm->caps.vfs_close(vm->caps.ctx, vm->caps.vfs_cap, fd_val.v.l) != 0) {
                *out_rc = throw_for_vfs_err(vm, get_vfs_last_err(vm));
                return 1;
            }
            *out_rc = frame_push(caller, val_int(0));
            return 1;
        }

        if (jvm_slice_eq_cstr(mname, mname_len, "unlink") &&
            jvm_slice_eq_cstr(desc, desc_len, "(Ljava/lang/String;)I")) {
            jvm_val_t path_val;
            jvm_status_t rc = frame_pop(caller, &path_val);
            if (rc != JVM_OK) { *out_rc = rc; return 1; }
            if (!check_vfs_cap_enabled(vm, out_rc)) return 1;
            if (vm->caps.vfs_unlink == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/SecurityException");
                return 1;
            }
            if (path_val.kind != JVM_VAL_REF) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            jvm_obj_t *path_obj = get_obj(vm, path_val.v.ref);
            if (path_obj == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/NullPointerException");
                return 1;
            }
            if (path_obj->kind != JVM_OBJ_STRING) {
                *out_rc = JVM_ERR_VERIFY;
                return 1;
            }
            if (!check_vfs_path_or_throw(vm, path_obj, 0, out_rc)) return 1;
            if (vm->caps.vfs_unlink(
                    vm->caps.ctx,
                    vm->caps.vfs_cap,
                    (const char *)path_obj->data.bytes,
                    (size_t)path_obj->count) != 0) {
                *out_rc = throw_for_vfs_err(vm, get_vfs_last_err(vm));
                return 1;
            }
            *out_rc = frame_push(caller, val_int(0));
            return 1;
        }

        if (jvm_slice_eq_cstr(mname, mname_len, "revoke") &&
            jvm_slice_eq_cstr(desc, desc_len, "()I")) {
            if (!check_vfs_cap_enabled(vm, out_rc)) return 1;
            if (vm->caps.vfs_revoke == NULL) {
                *out_rc = throw_builtin(vm, "java/lang/SecurityException");
                return 1;
            }
            if (vm->caps.vfs_revoke(vm->caps.ctx, vm->caps.vfs_cap) != 0) {
                *out_rc = throw_for_vfs_err(vm, get_vfs_last_err(vm));
                return 1;
            }
            /* Defense-in-depth: drop handle inside VM immediately after revocation. */
            vm->caps.allow_vfs = 0U;
            vm->caps.vfs_cap = 0ULL;
            *out_rc = frame_push(caller, val_int(0));
            return 1;
        }
    }

    /* Unknown rbt.cap.* method denied cleanly. */
    *out_rc = throw_builtin(vm, "java/lang/SecurityException");
    return 1;
}

static jvm_status_t push_frame_from_stack(
    jvm_vm_t *vm,
    jvm_frame_t *caller,
    const jvm_class_t *target_cls,
    const jvm_method_t *target_method,
    uint32_t arg_count,
    int has_this)
{
    if (!target_method->has_code) {
        return JVM_ERR_UNSUPPORTED_OP;
    }
    if (vm->frame_count >= JVM_MAX_FRAMES) {
        return JVM_ERR_FRAME_OVERFLOW;
    }

    uint32_t total_pop = arg_count + (has_this ? 1U : 0U);
    if (caller->sp < total_pop) {
        return JVM_ERR_STACK_UNDERFLOW;
    }
    uint32_t base_sp = caller->sp - total_pop;

    jvm_frame_t *nf = &vm->frames[vm->frame_count];
    jvm_memset(nf, 0, sizeof(*nf));
    nf->cls = target_cls;
    nf->method = target_method;
    nf->max_stack = target_method->max_stack;
    nf->max_locals = target_method->max_locals;

    uint32_t lslot = 0U;
    for (uint32_t i = 0; i < total_pop; i++) {
        jvm_val_t v = caller->stack[base_sp + i];
        if (v.kind == JVM_VAL_LONG) {
            if (lslot + 1U >= nf->max_locals) {
                return JVM_ERR_VERIFY;
            }
            nf->locals[lslot++] = v;
            nf->locals[lslot++].kind = JVM_VAL_TOP;
        } else {
            if (lslot >= nf->max_locals) {
                return JVM_ERR_VERIFY;
            }
            nf->locals[lslot++] = v;
        }
    }
    caller->sp = base_sp;
    vm->frame_count++;
    return JVM_OK;
}

static jvm_status_t run_interpreter(jvm_vm_t *vm, jvm_val_t *out_ret) {
    while (vm->frame_count > 0U) {
        if (vm->steps_executed >= vm->max_steps) {
            return JVM_ERR_STEP_LIMIT;
        }
        vm->steps_executed++;

        jvm_frame_t *fr = &vm->frames[vm->frame_count - 1U];
        fr->fault_pc = fr->pc;
        uint8_t op = 0;
        jvm_status_t rc = fetch_u1(fr, &op);
        if (rc != JVM_OK) {
            return rc;
        }

        switch (op) {
        case OP_NOP:
            break;

        case OP_ACONST_NULL:
            rc = frame_push(fr, val_ref(0U));
            if (rc != JVM_OK) return rc;
            break;

        case OP_ICONST_M1:
        case OP_ICONST_0:
        case OP_ICONST_1:
        case OP_ICONST_2:
        case OP_ICONST_3:
        case OP_ICONST_4:
        case OP_ICONST_5:
            rc = frame_push(fr, val_int((int32_t)op - (int32_t)OP_ICONST_0));
            if (rc != JVM_OK) return rc;
            break;

        case OP_LCONST_0:
        case OP_LCONST_1:
            rc = frame_push(fr, val_long((int64_t)(op - OP_LCONST_0)));
            if (rc != JVM_OK) return rc;
            break;

        case OP_BIPUSH: {
            uint8_t b = 0;
            if ((rc = fetch_u1(fr, &b)) != JVM_OK) return rc;
            if ((rc = frame_push(fr, val_int((int32_t)(int8_t)b))) != JVM_OK) return rc;
            break;
        }

        case OP_SIPUSH: {
            uint16_t s = 0;
            if ((rc = fetch_u2(fr, &s)) != JVM_OK) return rc;
            if ((rc = frame_push(fr, val_int((int32_t)(int16_t)s))) != JVM_OK) return rc;
            break;
        }

        case OP_LDC:
        case OP_LDC_W: {
            uint16_t idx = 0;
            if (op == OP_LDC) {
                uint8_t b = 0;
                if ((rc = fetch_u1(fr, &b)) != JVM_OK) return rc;
                idx = b;
            } else {
                if ((rc = fetch_u2(fr, &idx)) != JVM_OK) return rc;
            }
            if (idx == 0U || idx >= fr->cls->cp_count) return JVM_ERR_BAD_CP_INDEX;
            const jvm_cp_entry_t *e = &fr->cls->cp[idx];
            if (e->tag == JVM_CP_INTEGER) {
                if ((rc = frame_push(fr, val_int(e->u.i32))) != JVM_OK) return rc;
            } else if (e->tag == JVM_CP_STRING) {
                const uint8_t *utf8 = NULL;
                uint16_t ulen = 0;
                if (!jvm_cp_utf8(fr->cls, e->u.index1, &utf8, &ulen)) return JVM_ERR_BAD_CP_INDEX;
                uint32_t sref = alloc_string(vm, utf8, ulen);
                if (sref == 0U) {
                    rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                    if (rc != JVM_OK) return rc;
                    break;
                }
                if ((rc = frame_push(fr, val_ref(sref))) != JVM_OK) return rc;
            } else if (e->tag == JVM_CP_CLASS) {
                const uint8_t *cname = NULL;
                uint16_t clen = 0;
                if (!jvm_cp_utf8(fr->cls, e->u.index1, &cname, &clen)) return JVM_ERR_BAD_CP_INDEX;
                if (!is_valid_anewarray_class_name(cname, clen)) return JVM_ERR_VERIFY;
                if (is_denied_ambient_type(cname, clen)) {
                    rc = throw_builtin(vm, "java/lang/SecurityException");
                    if (rc != JVM_OK) return rc;
                    break;
                }
                const uint8_t *check_name = cname;
                size_t check_len = clen;
                while (check_len > 0U && check_name[0] == '[') {
                    check_name++;
                    check_len--;
                }
                if (cname[0] != '[') {
                    if (jvm_vm_find_class(vm, check_name, check_len) == NULL &&
                        !is_known_builtin_class(check_name, check_len)) {
                        return JVM_ERR_NOT_FOUND;
                    }
                } else if (check_len >= 3U && check_name[0] == 'L' && check_name[check_len - 1U] == ';') {
                    const uint8_t *inner = check_name + 1U;
                    size_t inner_len = check_len - 2U;
                    if (jvm_vm_find_class(vm, inner, inner_len) == NULL &&
                        !is_known_builtin_class(inner, inner_len)) {
                        return JVM_ERR_NOT_FOUND;
                    }
                }
                uint32_t cref = alloc_class_literal(vm, cname, clen);
                if (cref == 0U) {
                    rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                    if (rc != JVM_OK) return rc;
                    break;
                }
                if ((rc = frame_push(fr, val_ref(cref))) != JVM_OK) return rc;
            } else {
                return JVM_ERR_UNSUPPORTED_OP;
            }
            break;
        }

        case OP_LDC2_W: {
            uint16_t idx = 0;
            if ((rc = fetch_u2(fr, &idx)) != JVM_OK) return rc;
            if (idx == 0U || idx >= fr->cls->cp_count) return JVM_ERR_BAD_CP_INDEX;
            const jvm_cp_entry_t *e = &fr->cls->cp[idx];
            if (e->tag != JVM_CP_LONG) return JVM_ERR_UNSUPPORTED_OP;
            if ((rc = frame_push(fr, val_long(e->u.i64))) != JVM_OK) return rc;
            break;
        }

        case OP_ILOAD:
        case OP_ILOAD_0:
        case OP_ILOAD_1:
        case OP_ILOAD_2:
        case OP_ILOAD_3: {
            uint8_t idx = 0;
            if (op == OP_ILOAD) {
                if ((rc = fetch_u1(fr, &idx)) != JVM_OK) return rc;
            } else {
                idx = (uint8_t)(op - OP_ILOAD_0);
            }
            if (idx >= fr->max_locals) return JVM_ERR_VERIFY;
            if ((rc = frame_push(fr, val_int(fr->locals[idx].v.i))) != JVM_OK) return rc;
            break;
        }

        case OP_LLOAD:
        case OP_LLOAD_0:
        case OP_LLOAD_1:
        case OP_LLOAD_2:
        case OP_LLOAD_3: {
            uint8_t idx = 0;
            if (op == OP_LLOAD) {
                if ((rc = fetch_u1(fr, &idx)) != JVM_OK) return rc;
            } else {
                idx = (uint8_t)(op - OP_LLOAD_0);
            }
            if ((uint32_t)idx + 1U >= fr->max_locals) return JVM_ERR_VERIFY;
            if ((rc = frame_push(fr, val_long(fr->locals[idx].v.l))) != JVM_OK) return rc;
            break;
        }

        case OP_ALOAD:
        case OP_ALOAD_0:
        case OP_ALOAD_1:
        case OP_ALOAD_2:
        case OP_ALOAD_3: {
            uint8_t idx = 0;
            if (op == OP_ALOAD) {
                if ((rc = fetch_u1(fr, &idx)) != JVM_OK) return rc;
            } else {
                idx = (uint8_t)(op - OP_ALOAD_0);
            }
            if (idx >= fr->max_locals) return JVM_ERR_VERIFY;
            if ((rc = frame_push(fr, val_ref(fr->locals[idx].v.ref))) != JVM_OK) return rc;
            break;
        }

        case OP_ISTORE:
        case OP_ISTORE_0:
        case OP_ISTORE_1:
        case OP_ISTORE_2:
        case OP_ISTORE_3: {
            uint8_t idx = 0;
            if (op == OP_ISTORE) {
                if ((rc = fetch_u1(fr, &idx)) != JVM_OK) return rc;
            } else {
                idx = (uint8_t)(op - OP_ISTORE_0);
            }
            if (idx >= fr->max_locals) return JVM_ERR_VERIFY;
            jvm_val_t v;
            if ((rc = frame_pop(fr, &v)) != JVM_OK) return rc;
            fr->locals[idx] = val_int(v.v.i);
            break;
        }

        case OP_LSTORE:
        case OP_LSTORE_0:
        case OP_LSTORE_1:
        case OP_LSTORE_2:
        case OP_LSTORE_3: {
            uint8_t idx = 0;
            if (op == OP_LSTORE) {
                if ((rc = fetch_u1(fr, &idx)) != JVM_OK) return rc;
            } else {
                idx = (uint8_t)(op - OP_LSTORE_0);
            }
            if ((uint32_t)idx + 1U >= fr->max_locals) return JVM_ERR_VERIFY;
            jvm_val_t v;
            if ((rc = frame_pop(fr, &v)) != JVM_OK) return rc;
            fr->locals[idx] = val_long(v.v.l);
            fr->locals[idx + 1U].kind = JVM_VAL_TOP;
            fr->locals[idx + 1U].v.l = 0;
            break;
        }

        case OP_ASTORE:
        case OP_ASTORE_0:
        case OP_ASTORE_1:
        case OP_ASTORE_2:
        case OP_ASTORE_3: {
            uint8_t idx = 0;
            if (op == OP_ASTORE) {
                if ((rc = fetch_u1(fr, &idx)) != JVM_OK) return rc;
            } else {
                idx = (uint8_t)(op - OP_ASTORE_0);
            }
            if (idx >= fr->max_locals) return JVM_ERR_VERIFY;
            jvm_val_t v;
            if ((rc = frame_pop(fr, &v)) != JVM_OK) return rc;
            fr->locals[idx] = val_ref(v.v.ref);
            break;
        }

        case OP_IALOAD: {
            jvm_val_t idx_v, arr_v;
            if ((rc = frame_pop(fr, &idx_v)) != JVM_OK ||
                (rc = frame_pop(fr, &arr_v)) != JVM_OK) return rc;
            jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
            if (arr == NULL) {
                rc = throw_builtin(vm, "java/lang/NullPointerException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if (arr->kind != JVM_OBJ_INT_ARRAY) return JVM_ERR_VERIFY;
            if (idx_v.v.i < 0 || (uint32_t)idx_v.v.i >= arr->count) {
                rc = throw_builtin(vm, "java/lang/ArrayIndexOutOfBoundsException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if ((rc = frame_push(fr, val_int(arr->data.ints[idx_v.v.i]))) != JVM_OK) return rc;
            break;
        }

        case OP_AALOAD: {
            jvm_val_t idx_v, arr_v;
            if ((rc = frame_pop(fr, &idx_v)) != JVM_OK ||
                (rc = frame_pop(fr, &arr_v)) != JVM_OK) return rc;
            if (arr_v.kind != JVM_VAL_REF || idx_v.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
            if (arr == NULL) {
                rc = throw_builtin(vm, "java/lang/NullPointerException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if (arr->kind != JVM_OBJ_REF_ARRAY) return JVM_ERR_VERIFY;
            if (idx_v.v.i < 0 || (uint32_t)idx_v.v.i >= arr->count) {
                rc = throw_builtin(vm, "java/lang/ArrayIndexOutOfBoundsException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if ((rc = frame_push(fr, val_ref(arr->data.refs[idx_v.v.i]))) != JVM_OK) return rc;
            break;
        }

        case OP_BALOAD: {
            jvm_val_t idx_v, arr_v;
            if ((rc = frame_pop(fr, &idx_v)) != JVM_OK ||
                (rc = frame_pop(fr, &arr_v)) != JVM_OK) return rc;
            jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
            if (arr == NULL) {
                rc = throw_builtin(vm, "java/lang/NullPointerException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if (arr->kind != JVM_OBJ_BYTE_ARRAY) return JVM_ERR_VERIFY;
            if (idx_v.v.i < 0 || (uint32_t)idx_v.v.i >= arr->count) {
                rc = throw_builtin(vm, "java/lang/ArrayIndexOutOfBoundsException");
                if (rc != JVM_OK) return rc;
                break;
            }
            int32_t bval = (int32_t)(int8_t)arr->data.bytes[idx_v.v.i];
            if ((rc = frame_push(fr, val_int(bval))) != JVM_OK) return rc;
            break;
        }

        case OP_IASTORE: {
            jvm_val_t val_v, idx_v, arr_v;
            if ((rc = frame_pop(fr, &val_v)) != JVM_OK ||
                (rc = frame_pop(fr, &idx_v)) != JVM_OK ||
                (rc = frame_pop(fr, &arr_v)) != JVM_OK) return rc;
            jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
            if (arr == NULL) {
                rc = throw_builtin(vm, "java/lang/NullPointerException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if (arr->kind != JVM_OBJ_INT_ARRAY) return JVM_ERR_VERIFY;
            if (idx_v.v.i < 0 || (uint32_t)idx_v.v.i >= arr->count) {
                rc = throw_builtin(vm, "java/lang/ArrayIndexOutOfBoundsException");
                if (rc != JVM_OK) return rc;
                break;
            }
            arr->data.ints[idx_v.v.i] = val_v.v.i;
            break;
        }

        case OP_AASTORE: {
            jvm_val_t val_v, idx_v, arr_v;
            if ((rc = frame_pop(fr, &val_v)) != JVM_OK ||
                (rc = frame_pop(fr, &idx_v)) != JVM_OK ||
                (rc = frame_pop(fr, &arr_v)) != JVM_OK) return rc;
            if (arr_v.kind != JVM_VAL_REF || idx_v.kind != JVM_VAL_INT ||
                val_v.kind != JVM_VAL_REF) {
                return JVM_ERR_VERIFY;
            }
            jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
            if (arr == NULL) {
                rc = throw_builtin(vm, "java/lang/NullPointerException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if (arr->kind != JVM_OBJ_REF_ARRAY) return JVM_ERR_VERIFY;
            if (idx_v.v.i < 0 || (uint32_t)idx_v.v.i >= arr->count) {
                rc = throw_builtin(vm, "java/lang/ArrayIndexOutOfBoundsException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if (val_v.v.ref != 0U) {
                jvm_obj_t *val_obj = get_obj(vm, val_v.v.ref);
                if (val_obj == NULL) {
                    rc = throw_builtin(vm, "java/lang/NullPointerException");
                    if (rc != JVM_OK) return rc;
                    break;
                }
                if (!obj_is_assignable_to(
                        vm, val_obj,
                        (const uint8_t *)arr->builtin_class,
                        jvm_strlen(arr->builtin_class))) {
                    rc = throw_builtin(vm, "java/lang/ArrayStoreException");
                    if (rc != JVM_OK) return rc;
                    break;
                }
            }
            arr->data.refs[idx_v.v.i] = val_v.v.ref;
            break;
        }

        case OP_LALOAD: {
            jvm_val_t idx_v, arr_v;
            if ((rc = frame_pop(fr, &idx_v)) != JVM_OK ||
                (rc = frame_pop(fr, &arr_v)) != JVM_OK) return rc;
            if (arr_v.kind != JVM_VAL_REF || idx_v.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
            if (arr == NULL) {
                rc = throw_builtin(vm, "java/lang/NullPointerException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if (arr->kind != JVM_OBJ_LONG_ARRAY) return JVM_ERR_VERIFY;
            if (idx_v.v.i < 0 || (uint32_t)idx_v.v.i >= arr->count) {
                rc = throw_builtin(vm, "java/lang/ArrayIndexOutOfBoundsException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if ((rc = frame_push(fr, val_long(arr->data.longs[idx_v.v.i]))) != JVM_OK) return rc;
            break;
        }

        case OP_CALOAD: {
            jvm_val_t idx_v, arr_v;
            if ((rc = frame_pop(fr, &idx_v)) != JVM_OK ||
                (rc = frame_pop(fr, &arr_v)) != JVM_OK) return rc;
            if (arr_v.kind != JVM_VAL_REF || idx_v.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
            if (arr == NULL) {
                rc = throw_builtin(vm, "java/lang/NullPointerException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if (arr->kind != JVM_OBJ_CHAR_ARRAY) return JVM_ERR_VERIFY;
            if (idx_v.v.i < 0 || (uint32_t)idx_v.v.i >= arr->count) {
                rc = throw_builtin(vm, "java/lang/ArrayIndexOutOfBoundsException");
                if (rc != JVM_OK) return rc;
                break;
            }
            int32_t cval = (int32_t)(uint32_t)arr->data.chars[idx_v.v.i];
            if ((rc = frame_push(fr, val_int(cval))) != JVM_OK) return rc;
            break;
        }

        case OP_SALOAD: {
            jvm_val_t idx_v, arr_v;
            if ((rc = frame_pop(fr, &idx_v)) != JVM_OK ||
                (rc = frame_pop(fr, &arr_v)) != JVM_OK) return rc;
            if (arr_v.kind != JVM_VAL_REF || idx_v.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
            if (arr == NULL) {
                rc = throw_builtin(vm, "java/lang/NullPointerException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if (arr->kind != JVM_OBJ_SHORT_ARRAY) return JVM_ERR_VERIFY;
            if (idx_v.v.i < 0 || (uint32_t)idx_v.v.i >= arr->count) {
                rc = throw_builtin(vm, "java/lang/ArrayIndexOutOfBoundsException");
                if (rc != JVM_OK) return rc;
                break;
            }
            int32_t sval = (int32_t)arr->data.shorts[idx_v.v.i];
            if ((rc = frame_push(fr, val_int(sval))) != JVM_OK) return rc;
            break;
        }

        case OP_BASTORE: {
            jvm_val_t val_v, idx_v, arr_v;
            if ((rc = frame_pop(fr, &val_v)) != JVM_OK ||
                (rc = frame_pop(fr, &idx_v)) != JVM_OK ||
                (rc = frame_pop(fr, &arr_v)) != JVM_OK) return rc;
            jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
            if (arr == NULL) {
                rc = throw_builtin(vm, "java/lang/NullPointerException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if (arr->kind != JVM_OBJ_BYTE_ARRAY) return JVM_ERR_VERIFY;
            if (idx_v.v.i < 0 || (uint32_t)idx_v.v.i >= arr->count) {
                rc = throw_builtin(vm, "java/lang/ArrayIndexOutOfBoundsException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if (arr->elem_atype == JVM_T_BOOLEAN) {
                arr->data.bytes[idx_v.v.i] = (uint8_t)(val_v.v.i & 1);
            } else {
                arr->data.bytes[idx_v.v.i] = (uint8_t)(val_v.v.i & 0xFF);
            }
            break;
        }

        case OP_LASTORE: {
            jvm_val_t val_v, idx_v, arr_v;
            if ((rc = frame_pop(fr, &val_v)) != JVM_OK ||
                (rc = frame_pop(fr, &idx_v)) != JVM_OK ||
                (rc = frame_pop(fr, &arr_v)) != JVM_OK) return rc;
            if (arr_v.kind != JVM_VAL_REF || idx_v.kind != JVM_VAL_INT ||
                val_v.kind != JVM_VAL_LONG) return JVM_ERR_VERIFY;
            jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
            if (arr == NULL) {
                rc = throw_builtin(vm, "java/lang/NullPointerException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if (arr->kind != JVM_OBJ_LONG_ARRAY) return JVM_ERR_VERIFY;
            if (idx_v.v.i < 0 || (uint32_t)idx_v.v.i >= arr->count) {
                rc = throw_builtin(vm, "java/lang/ArrayIndexOutOfBoundsException");
                if (rc != JVM_OK) return rc;
                break;
            }
            arr->data.longs[idx_v.v.i] = val_v.v.l;
            break;
        }

        case OP_CASTORE: {
            jvm_val_t val_v, idx_v, arr_v;
            if ((rc = frame_pop(fr, &val_v)) != JVM_OK ||
                (rc = frame_pop(fr, &idx_v)) != JVM_OK ||
                (rc = frame_pop(fr, &arr_v)) != JVM_OK) return rc;
            if (arr_v.kind != JVM_VAL_REF || idx_v.kind != JVM_VAL_INT ||
                val_v.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
            if (arr == NULL) {
                rc = throw_builtin(vm, "java/lang/NullPointerException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if (arr->kind != JVM_OBJ_CHAR_ARRAY) return JVM_ERR_VERIFY;
            if (idx_v.v.i < 0 || (uint32_t)idx_v.v.i >= arr->count) {
                rc = throw_builtin(vm, "java/lang/ArrayIndexOutOfBoundsException");
                if (rc != JVM_OK) return rc;
                break;
            }
            arr->data.chars[idx_v.v.i] = (uint16_t)((uint32_t)val_v.v.i & 0xFFFFU);
            break;
        }

        case OP_SASTORE: {
            jvm_val_t val_v, idx_v, arr_v;
            if ((rc = frame_pop(fr, &val_v)) != JVM_OK ||
                (rc = frame_pop(fr, &idx_v)) != JVM_OK ||
                (rc = frame_pop(fr, &arr_v)) != JVM_OK) return rc;
            if (arr_v.kind != JVM_VAL_REF || idx_v.kind != JVM_VAL_INT ||
                val_v.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
            if (arr == NULL) {
                rc = throw_builtin(vm, "java/lang/NullPointerException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if (arr->kind != JVM_OBJ_SHORT_ARRAY) return JVM_ERR_VERIFY;
            if (idx_v.v.i < 0 || (uint32_t)idx_v.v.i >= arr->count) {
                rc = throw_builtin(vm, "java/lang/ArrayIndexOutOfBoundsException");
                if (rc != JVM_OK) return rc;
                break;
            }
            arr->data.shorts[idx_v.v.i] = (int16_t)(uint16_t)((uint32_t)val_v.v.i & 0xFFFFU);
            break;
        }

        case OP_POP: {
            jvm_val_t tmp;
            if ((rc = frame_pop(fr, &tmp)) != JVM_OK) return rc;
            break;
        }

        case OP_POP2: {
            jvm_val_t v1;
            if ((rc = frame_pop(fr, &v1)) != JVM_OK) return rc;
            if (v1.kind == JVM_VAL_TOP || v1.kind == JVM_VAL_EMPTY) {
                return JVM_ERR_VERIFY;
            }
            if (v1.kind != JVM_VAL_LONG) {
                jvm_val_t v2;
                if ((rc = frame_pop(fr, &v2)) != JVM_OK) return rc;
                if (v2.kind == JVM_VAL_LONG || v2.kind == JVM_VAL_TOP ||
                    v2.kind == JVM_VAL_EMPTY) {
                    return JVM_ERR_VERIFY;
                }
            }
            break;
        }

        case OP_DUP: {
            if (fr->sp == 0U) return JVM_ERR_STACK_UNDERFLOW;
            jvm_val_t top = fr->stack[fr->sp - 1U];
            if ((rc = frame_push(fr, top)) != JVM_OK) return rc;
            break;
        }

        case OP_DUP_X1: {
            if (fr->sp < 2U) return JVM_ERR_STACK_UNDERFLOW;
            jvm_val_t v1 = fr->stack[fr->sp - 1U];
            jvm_val_t v2 = fr->stack[fr->sp - 2U];
            if (v1.kind == JVM_VAL_LONG || v1.kind == JVM_VAL_TOP || v1.kind == JVM_VAL_EMPTY ||
                v2.kind == JVM_VAL_LONG || v2.kind == JVM_VAL_TOP || v2.kind == JVM_VAL_EMPTY) {
                return JVM_ERR_VERIFY;
            }
            if (fr->sp >= fr->max_stack || fr->sp >= JVM_MAX_STACK_DEPTH) {
                return JVM_ERR_STACK_OVERFLOW;
            }
            fr->stack[fr->sp - 2U] = v1;
            fr->stack[fr->sp - 1U] = v2;
            fr->stack[fr->sp++] = v1;
            break;
        }

        case OP_DUP_X2: {
            if (fr->sp < 2U) return JVM_ERR_STACK_UNDERFLOW;
            jvm_val_t v1 = fr->stack[fr->sp - 1U];
            jvm_val_t v2 = fr->stack[fr->sp - 2U];
            if (v1.kind == JVM_VAL_LONG || v1.kind == JVM_VAL_TOP || v1.kind == JVM_VAL_EMPTY ||
                v2.kind == JVM_VAL_TOP || v2.kind == JVM_VAL_EMPTY) {
                return JVM_ERR_VERIFY;
            }
            if (v2.kind == JVM_VAL_LONG) {
                /* Form 2: ..., value2(cat2), value1(cat1) -> ..., value1, value2, value1 */
                if (fr->sp >= fr->max_stack || fr->sp >= JVM_MAX_STACK_DEPTH) {
                    return JVM_ERR_STACK_OVERFLOW;
                }
                fr->stack[fr->sp - 2U] = v1;
                fr->stack[fr->sp - 1U] = v2;
                fr->stack[fr->sp++] = v1;
            } else {
                /* Form 1: ..., v3(cat1), v2(cat1), v1(cat1) -> ..., v1, v3, v2, v1 */
                if (fr->sp < 3U) return JVM_ERR_STACK_UNDERFLOW;
                jvm_val_t v3 = fr->stack[fr->sp - 3U];
                if (v3.kind == JVM_VAL_LONG || v3.kind == JVM_VAL_TOP || v3.kind == JVM_VAL_EMPTY) {
                    return JVM_ERR_VERIFY;
                }
                if (fr->sp >= fr->max_stack || fr->sp >= JVM_MAX_STACK_DEPTH) {
                    return JVM_ERR_STACK_OVERFLOW;
                }
                fr->stack[fr->sp - 3U] = v1;
                fr->stack[fr->sp - 2U] = v3;
                fr->stack[fr->sp - 1U] = v2;
                fr->stack[fr->sp++] = v1;
            }
            break;
        }

        case OP_DUP2: {
            if (fr->sp == 0U) return JVM_ERR_STACK_UNDERFLOW;
            jvm_val_t v1 = fr->stack[fr->sp - 1U];
            if (v1.kind == JVM_VAL_TOP) return JVM_ERR_VERIFY;
            if (v1.kind == JVM_VAL_LONG) {
                if ((rc = frame_push(fr, v1)) != JVM_OK) return rc;
            } else {
                if (fr->sp < 2U) return JVM_ERR_STACK_UNDERFLOW;
                jvm_val_t v2 = fr->stack[fr->sp - 2U];
                if (v2.kind == JVM_VAL_LONG || v2.kind == JVM_VAL_TOP) {
                    return JVM_ERR_VERIFY;
                }
                if ((rc = frame_push(fr, v2)) != JVM_OK ||
                    (rc = frame_push(fr, v1)) != JVM_OK) {
                    return rc;
                }
            }
            break;
        }

        case OP_SWAP: {
            jvm_val_t v1, v2;
            if ((rc = frame_pop(fr, &v1)) != JVM_OK ||
                (rc = frame_pop(fr, &v2)) != JVM_OK) {
                return rc;
            }
            if (v1.kind == JVM_VAL_LONG || v1.kind == JVM_VAL_TOP ||
                v2.kind == JVM_VAL_LONG || v2.kind == JVM_VAL_TOP) {
                return JVM_ERR_VERIFY;
            }
            if ((rc = frame_push(fr, v1)) != JVM_OK ||
                (rc = frame_push(fr, v2)) != JVM_OK) {
                return rc;
            }
            break;
        }

        case OP_IADD: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            int32_t res = (int32_t)((uint32_t)a.v.i + (uint32_t)b.v.i);
            if ((rc = frame_push(fr, val_int(res))) != JVM_OK) return rc;
            break;
        }

        case OP_LADD: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            int64_t res = (int64_t)((uint64_t)a.v.l + (uint64_t)b.v.l);
            if ((rc = frame_push(fr, val_long(res))) != JVM_OK) return rc;
            break;
        }

        case OP_ISUB: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            int32_t res = (int32_t)((uint32_t)a.v.i - (uint32_t)b.v.i);
            if ((rc = frame_push(fr, val_int(res))) != JVM_OK) return rc;
            break;
        }

        case OP_LSUB: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            int64_t res = (int64_t)((uint64_t)a.v.l - (uint64_t)b.v.l);
            if ((rc = frame_push(fr, val_long(res))) != JVM_OK) return rc;
            break;
        }

        case OP_IMUL: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            int32_t res = (int32_t)((uint32_t)a.v.i * (uint32_t)b.v.i);
            if ((rc = frame_push(fr, val_int(res))) != JVM_OK) return rc;
            break;
        }

        case OP_LMUL: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_LONG || b.kind != JVM_VAL_LONG) return JVM_ERR_VERIFY;
            int64_t res = (int64_t)((uint64_t)a.v.l * (uint64_t)b.v.l);
            if ((rc = frame_push(fr, val_long(res))) != JVM_OK) return rc;
            break;
        }

        case OP_IDIV: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (b.v.i == 0) {
                rc = throw_builtin(vm, "java/lang/ArithmeticException");
                if (rc != JVM_OK) return rc;
                break;
            }
            /* JVMS §6.5: INT32_MIN / -1 wraps to INT32_MIN (avoid UB / #DE). */
            int32_t res = (a.v.i == INT32_MIN && b.v.i == -1) ? INT32_MIN : (a.v.i / b.v.i);
            if ((rc = frame_push(fr, val_int(res))) != JVM_OK) return rc;
            break;
        }

        case OP_LDIV: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_LONG || b.kind != JVM_VAL_LONG) return JVM_ERR_VERIFY;
            if (b.v.l == 0) {
                rc = throw_builtin(vm, "java/lang/ArithmeticException");
                if (rc != JVM_OK) return rc;
                break;
            }
            /* JVMS §6.5: INT64_MIN / -1 wraps to INT64_MIN (avoid UB / #DE). */
            int64_t res = (a.v.l == INT64_MIN && b.v.l == -1) ? INT64_MIN : (a.v.l / b.v.l);
            if ((rc = frame_push(fr, val_long(res))) != JVM_OK) return rc;
            break;
        }

        case OP_IREM: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (b.v.i == 0) {
                rc = throw_builtin(vm, "java/lang/ArithmeticException");
                if (rc != JVM_OK) return rc;
                break;
            }
            int32_t res = (a.v.i == INT32_MIN && b.v.i == -1) ? 0 : (a.v.i % b.v.i);
            if ((rc = frame_push(fr, val_int(res))) != JVM_OK) return rc;
            break;
        }

        case OP_LREM: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_LONG || b.kind != JVM_VAL_LONG) return JVM_ERR_VERIFY;
            if (b.v.l == 0) {
                rc = throw_builtin(vm, "java/lang/ArithmeticException");
                if (rc != JVM_OK) return rc;
                break;
            }
            int64_t res = (a.v.l == INT64_MIN && b.v.l == -1) ? 0 : (a.v.l % b.v.l);
            if ((rc = frame_push(fr, val_long(res))) != JVM_OK) return rc;
            break;
        }

        case OP_INEG: {
            jvm_val_t a;
            if ((rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            int32_t res = (int32_t)(0U - (uint32_t)a.v.i);
            if ((rc = frame_push(fr, val_int(res))) != JVM_OK) return rc;
            break;
        }

        case OP_LNEG: {
            jvm_val_t a;
            if ((rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_LONG) return JVM_ERR_VERIFY;
            int64_t res = (int64_t)(0ULL - (uint64_t)a.v.l);
            if ((rc = frame_push(fr, val_long(res))) != JVM_OK) return rc;
            break;
        }

        case OP_ISHL: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_INT || b.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            uint32_t sh = (uint32_t)b.v.i & 0x1FU;
            int32_t res = (int32_t)((uint32_t)a.v.i << sh);
            if ((rc = frame_push(fr, val_int(res))) != JVM_OK) return rc;
            break;
        }

        case OP_LSHL: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_LONG || b.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            uint32_t sh = (uint32_t)b.v.i & 0x3FU;
            int64_t res = (int64_t)((uint64_t)a.v.l << sh);
            if ((rc = frame_push(fr, val_long(res))) != JVM_OK) return rc;
            break;
        }

        case OP_ISHR: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_INT || b.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            uint32_t sh = (uint32_t)b.v.i & 0x1FU;
            uint32_t ua = (uint32_t)a.v.i;
            uint32_t r;
            if (sh == 0U) {
                r = ua;
            } else if ((ua & 0x80000000U) != 0U) {
                r = (ua >> sh) | (~0U << (32U - sh));
            } else {
                r = ua >> sh;
            }
            if ((rc = frame_push(fr, val_int((int32_t)r))) != JVM_OK) return rc;
            break;
        }

        case OP_LSHR: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_LONG || b.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            uint32_t sh = (uint32_t)b.v.i & 0x3FU;
            uint64_t ua = (uint64_t)a.v.l;
            uint64_t r;
            if (sh == 0U) {
                r = ua;
            } else if ((ua & 0x8000000000000000ULL) != 0ULL) {
                r = (ua >> sh) | (~0ULL << (64U - sh));
            } else {
                r = ua >> sh;
            }
            if ((rc = frame_push(fr, val_long((int64_t)r))) != JVM_OK) return rc;
            break;
        }

        case OP_IUSHR: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_INT || b.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            uint32_t sh = (uint32_t)b.v.i & 0x1FU;
            int32_t res = (int32_t)((uint32_t)a.v.i >> sh);
            if ((rc = frame_push(fr, val_int(res))) != JVM_OK) return rc;
            break;
        }

        case OP_LUSHR: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_LONG || b.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            uint32_t sh = (uint32_t)b.v.i & 0x3FU;
            int64_t res = (int64_t)((uint64_t)a.v.l >> sh);
            if ((rc = frame_push(fr, val_long(res))) != JVM_OK) return rc;
            break;
        }

        case OP_IAND:
        case OP_IOR:
        case OP_IXOR: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_INT || b.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            uint32_t ua = (uint32_t)a.v.i;
            uint32_t ub = (uint32_t)b.v.i;
            uint32_t r = (op == OP_IAND) ? (ua & ub) : ((op == OP_IOR) ? (ua | ub) : (ua ^ ub));
            if ((rc = frame_push(fr, val_int((int32_t)r))) != JVM_OK) return rc;
            break;
        }

        case OP_LAND:
        case OP_LOR:
        case OP_LXOR: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_LONG || b.kind != JVM_VAL_LONG) return JVM_ERR_VERIFY;
            uint64_t ua = (uint64_t)a.v.l;
            uint64_t ub = (uint64_t)b.v.l;
            uint64_t r = (op == OP_LAND) ? (ua & ub) : ((op == OP_LOR) ? (ua | ub) : (ua ^ ub));
            if ((rc = frame_push(fr, val_long((int64_t)r))) != JVM_OK) return rc;
            break;
        }

        case OP_I2L: {
            jvm_val_t a;
            if ((rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            if ((rc = frame_push(fr, val_long((int64_t)a.v.i))) != JVM_OK) return rc;
            break;
        }

        case OP_L2I: {
            jvm_val_t a;
            if ((rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_LONG) return JVM_ERR_VERIFY;
            int32_t res = (int32_t)(uint32_t)((uint64_t)a.v.l & 0xFFFFFFFFULL);
            if ((rc = frame_push(fr, val_int(res))) != JVM_OK) return rc;
            break;
        }

        case OP_I2B: {
            jvm_val_t a;
            if ((rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            int32_t res = (int32_t)(int8_t)(uint8_t)((uint32_t)a.v.i & 0xFFU);
            if ((rc = frame_push(fr, val_int(res))) != JVM_OK) return rc;
            break;
        }

        case OP_I2C: {
            jvm_val_t a;
            if ((rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            int32_t res = (int32_t)(uint16_t)((uint32_t)a.v.i & 0xFFFFU);
            if ((rc = frame_push(fr, val_int(res))) != JVM_OK) return rc;
            break;
        }

        case OP_I2S: {
            jvm_val_t a;
            if ((rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            int32_t res = (int32_t)(int16_t)(uint16_t)((uint32_t)a.v.i & 0xFFFFU);
            if ((rc = frame_push(fr, val_int(res))) != JVM_OK) return rc;
            break;
        }

        case OP_IINC: {
            uint8_t idx = 0, raw = 0;
            if ((rc = fetch_u1(fr, &idx)) != JVM_OK || (rc = fetch_u1(fr, &raw)) != JVM_OK) return rc;
            if (idx >= fr->max_locals) return JVM_ERR_VERIFY;
            fr->locals[idx].kind = JVM_VAL_INT;
            fr->locals[idx].v.i = (int32_t)((uint32_t)fr->locals[idx].v.i + (uint32_t)(int32_t)(int8_t)raw);
            break;
        }

        case OP_LCMP: {
            jvm_val_t b, a;
            if ((rc = frame_pop(fr, &b)) != JVM_OK || (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_LONG || b.kind != JVM_VAL_LONG) return JVM_ERR_VERIFY;
            int32_t res = (a.v.l < b.v.l) ? -1 : ((a.v.l > b.v.l) ? 1 : 0);
            if ((rc = frame_push(fr, val_int(res))) != JVM_OK) return rc;
            break;
        }

        case OP_IFEQ:
        case OP_IFNE:
        case OP_IFLT:
        case OP_IFGE:
        case OP_IFGT:
        case OP_IFLE: {
            uint16_t raw = 0;
            jvm_val_t v;
            if ((rc = fetch_u2(fr, &raw)) != JVM_OK || (rc = frame_pop(fr, &v)) != JVM_OK) return rc;
            int take = 0;
            switch (op) {
            case OP_IFEQ: take = (v.v.i == 0); break;
            case OP_IFNE: take = (v.v.i != 0); break;
            case OP_IFLT: take = (v.v.i < 0); break;
            case OP_IFGE: take = (v.v.i >= 0); break;
            case OP_IFGT: take = (v.v.i > 0); break;
            case OP_IFLE: take = (v.v.i <= 0); break;
            default: break;
            }
            if (take && (rc = branch_rel(fr, (int16_t)raw)) != JVM_OK) return rc;
            break;
        }

        case OP_IF_ICMPEQ:
        case OP_IF_ICMPNE:
        case OP_IF_ICMPLT:
        case OP_IF_ICMPGE:
        case OP_IF_ICMPGT:
        case OP_IF_ICMPLE: {
            uint16_t raw = 0;
            jvm_val_t b, a;
            if ((rc = fetch_u2(fr, &raw)) != JVM_OK ||
                (rc = frame_pop(fr, &b)) != JVM_OK ||
                (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            int take = 0;
            switch (op) {
            case OP_IF_ICMPEQ: take = (a.v.i == b.v.i); break;
            case OP_IF_ICMPNE: take = (a.v.i != b.v.i); break;
            case OP_IF_ICMPLT: take = (a.v.i < b.v.i); break;
            case OP_IF_ICMPGE: take = (a.v.i >= b.v.i); break;
            case OP_IF_ICMPGT: take = (a.v.i > b.v.i); break;
            case OP_IF_ICMPLE: take = (a.v.i <= b.v.i); break;
            default: break;
            }
            if (take && (rc = branch_rel(fr, (int16_t)raw)) != JVM_OK) return rc;
            break;
        }

        case OP_IF_ACMPEQ:
        case OP_IF_ACMPNE: {
            uint16_t raw = 0;
            jvm_val_t b, a;
            if ((rc = fetch_u2(fr, &raw)) != JVM_OK ||
                (rc = frame_pop(fr, &b)) != JVM_OK ||
                (rc = frame_pop(fr, &a)) != JVM_OK) return rc;
            if (a.kind != JVM_VAL_REF || b.kind != JVM_VAL_REF) return JVM_ERR_VERIFY;
            int take = (op == OP_IF_ACMPEQ) ? (a.v.ref == b.v.ref) : (a.v.ref != b.v.ref);
            if (take && (rc = branch_rel(fr, (int16_t)raw)) != JVM_OK) return rc;
            break;
        }

        case OP_IFNULL:
        case OP_IFNONNULL: {
            uint16_t raw = 0;
            jvm_val_t v;
            if ((rc = fetch_u2(fr, &raw)) != JVM_OK || (rc = frame_pop(fr, &v)) != JVM_OK) return rc;
            int take = (op == OP_IFNULL) ? (v.v.ref == 0U) : (v.v.ref != 0U);
            if (take && (rc = branch_rel(fr, (int16_t)raw)) != JVM_OK) return rc;
            break;
        }

        case OP_GOTO: {
            uint16_t raw = 0;
            if ((rc = fetch_u2(fr, &raw)) != JVM_OK) return rc;
            if ((rc = branch_rel(fr, (int16_t)raw)) != JVM_OK) return rc;
            break;
        }

        case OP_TABLESWITCH: {
            int32_t default_off = 0, low = 0, high = 0;
            if ((rc = skip_switch_padding(fr)) != JVM_OK ||
                (rc = fetch_s4(fr, &default_off)) != JVM_OK ||
                (rc = fetch_s4(fr, &low)) != JVM_OK ||
                (rc = fetch_s4(fr, &high)) != JVM_OK) {
                return rc;
            }
            if (low > high) {
                return JVM_ERR_VERIFY;
            }
            /* Overflow-safe entry count check against remaining bytecode bytes. */
            uint64_t count = (uint64_t)((int64_t)high - (int64_t)low) + 1ULL;
            uint32_t remaining = fr->method->code_len - fr->pc;
            if (count > (uint64_t)(remaining / 4U)) {
                return JVM_ERR_VERIFY;
            }
            int64_t def_target = (int64_t)fr->fault_pc + (int64_t)default_off;
            if (def_target < 0 || (uint64_t)def_target >= (uint64_t)fr->method->code_len) {
                return JVM_ERR_VERIFY;
            }
            uint32_t table_pc = fr->pc;
            for (uint64_t i = 0U; i < count; i++) {
                int32_t entry_off = 0;
                if ((rc = fetch_s4(fr, &entry_off)) != JVM_OK) return rc;
                int64_t t = (int64_t)fr->fault_pc + (int64_t)entry_off;
                if (t < 0 || (uint64_t)t >= (uint64_t)fr->method->code_len) {
                    return JVM_ERR_VERIFY;
                }
            }
            jvm_val_t key_v;
            if ((rc = frame_pop(fr, &key_v)) != JVM_OK) return rc;
            if (key_v.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            int32_t chosen_off = default_off;
            if (key_v.v.i >= low && key_v.v.i <= high) {
                uint64_t slot = (uint64_t)((int64_t)key_v.v.i - (int64_t)low);
                chosen_off = read_s4_at(fr->method->code, table_pc + (uint32_t)(slot * 4ULL));
            }
            if ((rc = branch_rel32(fr, chosen_off)) != JVM_OK) return rc;
            break;
        }

        case OP_LOOKUPSWITCH: {
            int32_t default_off = 0, npairs = 0;
            if ((rc = skip_switch_padding(fr)) != JVM_OK ||
                (rc = fetch_s4(fr, &default_off)) != JVM_OK ||
                (rc = fetch_s4(fr, &npairs)) != JVM_OK) {
                return rc;
            }
            if (npairs < 0) {
                return JVM_ERR_VERIFY;
            }
            uint32_t remaining = fr->method->code_len - fr->pc;
            if ((uint64_t)npairs > (uint64_t)(remaining / 8U)) {
                return JVM_ERR_VERIFY;
            }
            int64_t def_target = (int64_t)fr->fault_pc + (int64_t)default_off;
            if (def_target < 0 || (uint64_t)def_target >= (uint64_t)fr->method->code_len) {
                return JVM_ERR_VERIFY;
            }
            uint32_t table_pc = fr->pc;
            int32_t prev_match = 0;
            for (int32_t i = 0; i < npairs; i++) {
                int32_t match = 0, entry_off = 0;
                if ((rc = fetch_s4(fr, &match)) != JVM_OK ||
                    (rc = fetch_s4(fr, &entry_off)) != JVM_OK) {
                    return rc;
                }
                if (i > 0 && match <= prev_match) {
                    return JVM_ERR_VERIFY;
                }
                prev_match = match;
                int64_t t = (int64_t)fr->fault_pc + (int64_t)entry_off;
                if (t < 0 || (uint64_t)t >= (uint64_t)fr->method->code_len) {
                    return JVM_ERR_VERIFY;
                }
            }
            jvm_val_t key_v;
            if ((rc = frame_pop(fr, &key_v)) != JVM_OK) return rc;
            if (key_v.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            int32_t chosen_off = default_off;
            int32_t lo = 0;
            int32_t hi = npairs - 1;
            while (lo <= hi) {
                int32_t mid = lo + ((hi - lo) / 2);
                uint32_t pos = table_pc + (uint32_t)mid * 8U;
                int32_t m = read_s4_at(fr->method->code, pos);
                if (key_v.v.i == m) {
                    chosen_off = read_s4_at(fr->method->code, pos + 4U);
                    break;
                } else if (key_v.v.i < m) {
                    hi = mid - 1;
                } else {
                    lo = mid + 1;
                }
            }
            if ((rc = branch_rel32(fr, chosen_off)) != JVM_OK) return rc;
            break;
        }

        case OP_IRETURN:
        case OP_LRETURN:
        case OP_ARETURN:
        case OP_RETURN: {
            jvm_val_t ret;
            jvm_memset(&ret, 0, sizeof(ret));
            if (op != OP_RETURN) {
                if ((rc = frame_pop(fr, &ret)) != JVM_OK) return rc;
            }
            vm->frame_count--;
            if (vm->frame_count == 0U) {
                if (out_ret != NULL) {
                    *out_ret = ret;
                }
                return JVM_OK;
            }
            if (op != OP_RETURN) {
                jvm_frame_t *caller = &vm->frames[vm->frame_count - 1U];
                if ((rc = frame_push(caller, ret)) != JVM_OK) return rc;
            }
            break;
        }

        case OP_GETSTATIC:
        case OP_PUTSTATIC: {
            uint16_t idx = 0;
            if ((rc = fetch_u2(fr, &idx)) != JVM_OK) return rc;
            const uint8_t *cn = NULL, *fn = NULL, *fd = NULL;
            uint16_t cnl = 0, fnl = 0, fdl = 0;
            if (!resolve_member_ref(fr->cls, idx, JVM_CP_FIELDREF,
                                    &cn, &cnl, &fn, &fnl, &fd, &fdl)) {
                return JVM_ERR_BAD_CP_INDEX;
            }
            if (jvm_is_denied_ambient_class(cn, cnl)) {
                rc = throw_builtin(vm, "java/lang/SecurityException");
                if (rc != JVM_OK) return rc;
                break;
            }
            const jvm_class_t *tcls = jvm_vm_find_class(vm, cn, cnl);
            const jvm_class_t *owner = NULL;
            const jvm_field_t *f = resolve_static_field(vm, tcls, fn, fnl, fd, fdl, &owner);
            if (f == NULL || owner == NULL) return JVM_ERR_NOT_FOUND;
            jvm_static_store_t *st = find_static_store(vm, owner);
            if (st == NULL || f->slot >= JVM_MAX_STATIC_FIELDS) return JVM_ERR_VERIFY;
            if (op == OP_GETSTATIC) {
                jvm_val_t v = st->values[f->slot];
                if (v.kind == JVM_VAL_EMPTY) {
                    if (f->is_long) v = val_long(0);
                    else if (fd[0] == 'L' || fd[0] == '[') v = val_ref(0U);
                    else v = val_int(0);
                }
                if ((rc = frame_push(fr, v)) != JVM_OK) return rc;
            } else {
                jvm_val_t v;
                if ((rc = frame_pop(fr, &v)) != JVM_OK) return rc;
                st->values[f->slot] = v;
            }
            break;
        }

        case OP_GETFIELD:
        case OP_PUTFIELD: {
            uint16_t idx = 0;
            if ((rc = fetch_u2(fr, &idx)) != JVM_OK) return rc;
            const uint8_t *cn = NULL, *fn = NULL, *fd = NULL;
            uint16_t cnl = 0, fnl = 0, fdl = 0;
            if (!resolve_member_ref(fr->cls, idx, JVM_CP_FIELDREF,
                                    &cn, &cnl, &fn, &fnl, &fd, &fdl)) {
                return JVM_ERR_BAD_CP_INDEX;
            }
            jvm_val_t val_v, obj_v;
            jvm_memset(&val_v, 0, sizeof(val_v));
            if (op == OP_PUTFIELD) {
                if ((rc = frame_pop(fr, &val_v)) != JVM_OK) return rc;
            }
            if ((rc = frame_pop(fr, &obj_v)) != JVM_OK) return rc;
            jvm_obj_t *obj = get_obj(vm, obj_v.v.ref);
            if (obj == NULL) {
                rc = throw_builtin(vm, "java/lang/NullPointerException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if (obj->kind != JVM_OBJ_INSTANCE || obj->cls == NULL) return JVM_ERR_VERIFY;
            uint32_t flat_slot = 0U;
            const jvm_field_t *f = resolve_instance_field(vm, obj->cls, fn, fnl, fd, fdl, &flat_slot);
            if (f == NULL || flat_slot >= obj->count) return JVM_ERR_NOT_FOUND;
            if (op == OP_GETFIELD) {
                jvm_val_t v = obj->data.fields[flat_slot];
                if (v.kind == JVM_VAL_EMPTY) {
                    if (f->is_long) v = val_long(0);
                    else if (fd[0] == 'L' || fd[0] == '[') v = val_ref(0U);
                    else v = val_int(0);
                }
                if ((rc = frame_push(fr, v)) != JVM_OK) return rc;
            } else {
                obj->data.fields[flat_slot] = val_v;
            }
            break;
        }

        case OP_INVOKEVIRTUAL:
        case OP_INVOKESPECIAL:
        case OP_INVOKESTATIC: {
            uint16_t idx = 0;
            if ((rc = fetch_u2(fr, &idx)) != JVM_OK) return rc;
            const uint8_t *cn = NULL, *mn = NULL, *md = NULL;
            uint16_t cnl = 0, mnl = 0, mdl = 0;
            if (!resolve_member_ref(fr->cls, idx, JVM_CP_METHODREF,
                                    &cn, &cnl, &mn, &mnl, &md, &mdl)) {
                return JVM_ERR_BAD_CP_INDEX;
            }
            uint32_t arg_slots = 0, arg_count = 0;
            int ret_kind = 0;
            if ((rc = jvm_parse_method_desc(md, mdl, &arg_slots, &arg_count, &ret_kind)) != JVM_OK) {
                return rc;
            }

            /* Strictly deny ambient authority APIs before any dispatch. */
            if (jvm_is_denied_ambient_class(cn, cnl)) {
                uint32_t drop = arg_count + ((op == OP_INVOKESTATIC) ? 0U : 1U);
                if (fr->sp >= drop) {
                    fr->sp -= drop;
                }
                rc = throw_builtin(vm, "java/lang/SecurityException");
                if (rc != JVM_OK) return rc;
                break;
            }

            /* Explicit capability-only rbt.cap.*, String static, and java/util/Arrays natives. */
            if (op == OP_INVOKESTATIC) {
                jvm_status_t nat_rc = JVM_OK;
                if (try_invoke_rbt_cap(vm, fr, cn, cnl, mn, mnl, md, mdl, &nat_rc) ||
                    try_invoke_builtin_static(vm, fr, cn, cnl, mn, mnl, md, mdl, &nat_rc)) {
                    if (nat_rc != JVM_OK) return nat_rc;
                    break;
                }
            }

            if (op == OP_INVOKESPECIAL &&
                is_builtin_object_or_throwable_init(cn, cnl, mn, mnl)) {
                uint32_t drop = arg_count + 1U;
                if (fr->sp < drop) return JVM_ERR_STACK_UNDERFLOW;
                uint32_t obj_ref = fr->stack[fr->sp - drop].v.ref;
                fr->sp -= drop;
                if (obj_ref == 0U) {
                    rc = throw_builtin(vm, "java/lang/NullPointerException");
                    if (rc != JVM_OK) return rc;
                }
                break;
            }

            if (op == OP_INVOKESPECIAL &&
                jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder") &&
                jvm_slice_eq_cstr(mn, mnl, "<init>")) {
                if (jvm_slice_eq_cstr(md, mdl, "()V")) {
                    if (fr->sp < 1U) return JVM_ERR_STACK_UNDERFLOW;
                    jvm_val_t self_v;
                    if ((rc = frame_pop(fr, &self_v)) != JVM_OK) return rc;
                    if (self_v.kind != JVM_VAL_REF) return JVM_ERR_VERIFY;
                    jvm_obj_t *sb = get_obj(vm, self_v.v.ref);
                    if (sb == NULL) {
                        rc = throw_builtin(vm, "java/lang/NullPointerException");
                        if (rc != JVM_OK) return rc;
                        break;
                    }
                    if (sb->kind != JVM_OBJ_STRINGBUILDER) return JVM_ERR_VERIFY;
                    sb->count = 0U;
                    break;
                }
                if (jvm_slice_eq_cstr(md, mdl, "(I)V")) {
                    if (fr->sp < 2U) return JVM_ERR_STACK_UNDERFLOW;
                    jvm_val_t cap_v = fr->stack[fr->sp - 1U];
                    jvm_val_t self_v = fr->stack[fr->sp - 2U];
                    if (self_v.kind != JVM_VAL_REF || cap_v.kind != JVM_VAL_INT) {
                        return JVM_ERR_VERIFY;
                    }
                    jvm_obj_t *sb = get_obj(vm, self_v.v.ref);
                    if (sb == NULL) {
                        fr->sp -= 2U;
                        rc = throw_builtin(vm, "java/lang/NullPointerException");
                        if (rc != JVM_OK) return rc;
                        break;
                    }
                    if (sb->kind != JVM_OBJ_STRINGBUILDER) return JVM_ERR_VERIFY;
                    if (cap_v.v.i < 0) {
                        fr->sp -= 2U;
                        rc = throw_builtin(vm, "java/lang/NegativeArraySizeException");
                        if (rc != JVM_OK) return rc;
                        break;
                    }
                    if ((uint32_t)cap_v.v.i > JVM_MAX_STRINGBUILDER_CAP) {
                        fr->sp -= 2U;
                        rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                        if (rc != JVM_OK) return rc;
                        break;
                    }
                    /* Keep self_v live on fr->stack across potential GC inside sb_ensure_cap. */
                    rc = sb_ensure_cap(vm, self_v.v.ref, (uint32_t)cap_v.v.i);
                    fr->sp -= 2U;
                    if (rc == JVM_ERR_OOM) {
                        rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                        if (rc != JVM_OK) return rc;
                        break;
                    }
                    if (rc != JVM_OK) return rc;
                    sb = get_obj(vm, self_v.v.ref);
                    if (sb == NULL || sb->kind != JVM_OBJ_STRINGBUILDER) return JVM_ERR_VERIFY;
                    sb->count = 0U;
                    break;
                }
                if (jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/String;)V") ||
                    jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/CharSequence;)V")) {
                    int is_cs = jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/CharSequence;)V");
                    if (fr->sp < 2U) return JVM_ERR_STACK_UNDERFLOW;
                    jvm_val_t cs_v = fr->stack[fr->sp - 1U];
                    jvm_val_t self_v = fr->stack[fr->sp - 2U];
                    if (self_v.kind != JVM_VAL_REF || cs_v.kind != JVM_VAL_REF) {
                        return JVM_ERR_VERIFY;
                    }
                    jvm_obj_t *sb = get_obj(vm, self_v.v.ref);
                    if (sb == NULL) {
                        fr->sp -= 2U;
                        rc = throw_builtin(vm, "java/lang/NullPointerException");
                        if (rc != JVM_OK) return rc;
                        break;
                    }
                    if (sb->kind != JVM_OBJ_STRINGBUILDER) return JVM_ERR_VERIFY;
                    jvm_obj_t *cs = get_obj(vm, cs_v.v.ref);
                    if (cs == NULL) {
                        fr->sp -= 2U;
                        rc = throw_builtin(vm, "java/lang/NullPointerException");
                        if (rc != JVM_OK) return rc;
                        break;
                    }
                    if (is_cs) {
                        if (cs->kind != JVM_OBJ_STRING && cs->kind != JVM_OBJ_STRINGBUILDER) {
                            if (obj_is_assignable_to(vm, cs,
                                                     (const uint8_t *)"java/lang/CharSequence", 22U)) {
                                return JVM_ERR_UNSUPPORTED_OP;
                            }
                            return JVM_ERR_VERIFY;
                        }
                    } else if (cs->kind != JVM_OBJ_STRING) {
                        return JVM_ERR_VERIFY;
                    }
                    uint32_t slen = cs->count;
                    if (slen > JVM_MAX_STRINGBUILDER_CAP) {
                        fr->sp -= 2U;
                        rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                        if (rc != JVM_OK) return rc;
                        break;
                    }
                    /* Keep both self_v and cs_v live on fr->stack across potential GC. */
                    rc = sb_ensure_cap(vm, self_v.v.ref, slen);
                    fr->sp -= 2U;
                    if (rc == JVM_ERR_OOM) {
                        rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                        if (rc != JVM_OK) return rc;
                        break;
                    }
                    if (rc != JVM_OK) return rc;
                    sb = get_obj(vm, self_v.v.ref);
                    cs = get_obj(vm, cs_v.v.ref);
                    if (sb == NULL || sb->kind != JVM_OBJ_STRINGBUILDER ||
                        cs == NULL ||
                        (cs->kind != JVM_OBJ_STRING && cs->kind != JVM_OBJ_STRINGBUILDER)) {
                        return JVM_ERR_VERIFY;
                    }
                    if (self_v.v.ref != cs_v.v.ref &&
                        slen > 0U && cs->data.bytes != NULL && sb->data.bytes != NULL) {
                        jvm_memcpy(sb->data.bytes, cs->data.bytes, slen);
                    }
                    sb->count = slen;
                    break;
                }
            }

            if (op == OP_INVOKEVIRTUAL) {
                uint32_t need = arg_count + 1U;
                if (fr->sp < need) return JVM_ERR_STACK_UNDERFLOW;
                uint32_t obj_ref = fr->stack[fr->sp - need].v.ref;
                jvm_obj_t *obj = get_obj(vm, obj_ref);
                if (obj == NULL) {
                    fr->sp -= need;
                    rc = throw_builtin(vm, "java/lang/NullPointerException");
                    if (rc != JVM_OK) return rc;
                    break;
                }
                jvm_status_t brc = JVM_OK;
                if (try_invoke_builtin_virtual(vm, fr, obj, cn, cnl, mn, mnl, md, mdl, &brc)) {
                    if (brc != JVM_OK) return brc;
                    break;
                }
                if (obj->cls == NULL) return JVM_ERR_NOT_FOUND;
                const jvm_class_t *owner = NULL;
                const jvm_method_t *m = resolve_method_chain(vm, obj->cls, mn, mnl, md, mdl, &owner);
                if (m == NULL || owner == NULL) return JVM_ERR_NOT_FOUND;
                if ((rc = push_frame_from_stack(vm, fr, owner, m, arg_count, 1)) != JVM_OK) return rc;
            } else if (op == OP_INVOKESPECIAL) {
                uint32_t need = arg_count + 1U;
                if (fr->sp < need) return JVM_ERR_STACK_UNDERFLOW;
                uint32_t obj_ref = fr->stack[fr->sp - need].v.ref;
                if (get_obj(vm, obj_ref) == NULL) {
                    fr->sp -= need;
                    rc = throw_builtin(vm, "java/lang/NullPointerException");
                    if (rc != JVM_OK) return rc;
                    break;
                }
                const jvm_class_t *tcls = jvm_vm_find_class(vm, cn, cnl);
                const jvm_class_t *owner = NULL;
                const jvm_method_t *m = resolve_method_chain(vm, tcls, mn, mnl, md, mdl, &owner);
                if (m == NULL || owner == NULL) return JVM_ERR_NOT_FOUND;
                if ((rc = push_frame_from_stack(vm, fr, owner, m, arg_count, 1)) != JVM_OK) return rc;
            } else { /* OP_INVOKESTATIC */
                const jvm_class_t *tcls = jvm_vm_find_class(vm, cn, cnl);
                const jvm_class_t *owner = NULL;
                const jvm_method_t *m = resolve_method_chain(vm, tcls, mn, mnl, md, mdl, &owner);
                if (m == NULL || owner == NULL) return JVM_ERR_NOT_FOUND;
                if ((rc = push_frame_from_stack(vm, fr, owner, m, arg_count, 0)) != JVM_OK) return rc;
            }
            break;
        }

        case OP_INVOKEINTERFACE: {
            uint16_t idx = 0;
            uint8_t count = 0, zero = 0;
            if ((rc = fetch_u2(fr, &idx)) != JVM_OK ||
                (rc = fetch_u1(fr, &count)) != JVM_OK ||
                (rc = fetch_u1(fr, &zero)) != JVM_OK) {
                return rc;
            }
            if (zero != 0U) {
                return JVM_ERR_VERIFY;
            }
            const uint8_t *cn = NULL, *mn = NULL, *md = NULL;
            uint16_t cnl = 0, mnl = 0, mdl = 0;
            if (!resolve_member_ref(fr->cls, idx, JVM_CP_INTERFACE_METHODREF,
                                    &cn, &cnl, &mn, &mnl, &md, &mdl)) {
                return JVM_ERR_BAD_CP_INDEX;
            }
            if (jvm_slice_eq_cstr(mn, mnl, "<init>") ||
                jvm_slice_eq_cstr(mn, mnl, "<clinit>")) {
                return JVM_ERR_VERIFY;
            }
            uint32_t arg_slots = 0, arg_count = 0;
            int ret_kind = 0;
            if ((rc = jvm_parse_method_desc(md, mdl, &arg_slots, &arg_count, &ret_kind)) != JVM_OK) {
                return rc;
            }
            if (count == 0U || (uint32_t)count != arg_slots + 1U) {
                return JVM_ERR_VERIFY;
            }
            if (jvm_is_denied_ambient_class(cn, cnl)) {
                uint32_t drop = arg_count + 1U;
                if (fr->sp >= drop) {
                    fr->sp -= drop;
                }
                rc = throw_builtin(vm, "java/lang/SecurityException");
                if (rc != JVM_OK) return rc;
                break;
            }
            uint32_t need = arg_count + 1U;
            if (fr->sp < need) {
                return JVM_ERR_STACK_UNDERFLOW;
            }
            if (fr->stack[fr->sp - need].kind != JVM_VAL_REF) {
                return JVM_ERR_VERIFY;
            }
            uint32_t obj_ref = fr->stack[fr->sp - need].v.ref;
            jvm_obj_t *obj = get_obj(vm, obj_ref);
            if (obj == NULL) {
                fr->sp -= need;
                rc = throw_builtin(vm, "java/lang/NullPointerException");
                if (rc != JVM_OK) return rc;
                break;
            }
            const jvm_class_t *icls = jvm_vm_find_class(vm, cn, cnl);
            if (icls == NULL) {
                if (jvm_slice_eq_cstr(cn, cnl, "java/lang/Comparable") &&
                    jvm_slice_eq_cstr(mn, mnl, "compareTo") &&
                    jvm_slice_eq_cstr(md, mdl, "(Ljava/lang/Object;)I")) {
                    if (obj->kind == JVM_OBJ_BOXED) {
                        jvm_status_t brc = JVM_OK;
                        boxed_dispatch_compare_to(vm, fr, obj->elem_atype, obj->data.boxed_val, &brc);
                        if (brc != JVM_OK) return brc;
                        break;
                    }
                    fr->sp -= need;
                    rc = throw_builtin(vm, "java/lang/IncompatibleClassChangeError");
                    if (rc != JVM_OK) return rc;
                    break;
                }
                return JVM_ERR_NOT_FOUND;
            }
            if ((icls->access_flags & JVM_ACC_INTERFACE) == 0U) {
                fr->sp -= need;
                rc = throw_builtin(vm, "java/lang/IncompatibleClassChangeError");
                if (rc != JVM_OK) return rc;
                break;
            }
            if (obj->cls == NULL || !obj_is_assignable_to(vm, obj, cn, cnl)) {
                fr->sp -= need;
                rc = throw_builtin(vm, "java/lang/IncompatibleClassChangeError");
                if (rc != JVM_OK) return rc;
                break;
            }
            const jvm_class_t *owner = NULL;
            const jvm_method_t *m = resolve_method_chain(vm, obj->cls, mn, mnl, md, mdl, &owner);
            if (m != NULL && owner != NULL) {
                if ((m->access_flags & JVM_ACC_STATIC) != 0U) {
                    fr->sp -= need;
                    rc = throw_builtin(vm, "java/lang/IncompatibleClassChangeError");
                    if (rc != JVM_OK) return rc;
                    break;
                }
                if ((m->access_flags & JVM_ACC_ABSTRACT) != 0U || !m->has_code) {
                    fr->sp -= need;
                    rc = throw_builtin(vm, "java/lang/AbstractMethodError");
                    if (rc != JVM_OK) return rc;
                    break;
                }
                if ((rc = push_frame_from_stack(vm, fr, owner, m, arg_count, 1)) != JVM_OK) return rc;
                break;
            }
            /* Fallback: search superinterfaces for default/abstract method declaration. */
            owner = NULL;
            m = resolve_interface_method_hierarchy(vm, obj->cls, mn, mnl, md, mdl, 0U, &owner);
            if (m != NULL && owner != NULL &&
                (m->access_flags & JVM_ACC_STATIC) == 0U &&
                (m->access_flags & JVM_ACC_ABSTRACT) == 0U &&
                m->has_code) {
                if ((rc = push_frame_from_stack(vm, fr, owner, m, arg_count, 1)) != JVM_OK) return rc;
                break;
            }
            fr->sp -= need;
            rc = throw_builtin(vm, "java/lang/AbstractMethodError");
            if (rc != JVM_OK) return rc;
            break;
        }

        case OP_NEW: {
            uint16_t idx = 0;
            if ((rc = fetch_u2(fr, &idx)) != JVM_OK) return rc;
            const uint8_t *cn = NULL;
            uint16_t cnl = 0;
            if (!jvm_cp_class_name(fr->cls, idx, &cn, &cnl)) return JVM_ERR_BAD_CP_INDEX;
            if (jvm_is_denied_ambient_class(cn, cnl)) {
                rc = throw_builtin(vm, "java/lang/SecurityException");
                if (rc != JVM_OK) return rc;
                break;
            }
            const jvm_class_t *tcls = jvm_vm_find_class(vm, cn, cnl);
            uint32_t ref = 0U;
            if (tcls != NULL) {
                ref = alloc_instance(vm, tcls);
            } else if (jvm_slice_eq_cstr(cn, cnl, "java/lang/StringBuilder")) {
                ref = alloc_stringbuilder(vm);
            } else if (is_known_builtin_exc_class(cn, cnl)) {
                char tmp[JVM_MAX_NAME_LEN];
                jvm_copy_slice_cstr(tmp, sizeof(tmp), cn, cnl);
                ref = alloc_builtin_exception(vm, tmp);
            } else {
                return JVM_ERR_NOT_FOUND;
            }
            if (ref == 0U) {
                rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                if (rc != JVM_OK) return rc;
                break;
            }
            if ((rc = frame_push(fr, val_ref(ref))) != JVM_OK) return rc;
            break;
        }

        case OP_NEWARRAY: {
            uint8_t atype = 0;
            jvm_val_t count_v;
            if ((rc = fetch_u1(fr, &atype)) != JVM_OK ||
                (rc = frame_pop(fr, &count_v)) != JVM_OK) return rc;
            if (count_v.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            if (count_v.v.i < 0) {
                rc = throw_builtin(vm, "java/lang/NegativeArraySizeException");
                if (rc != JVM_OK) return rc;
                break;
            }
            uint32_t ref = 0U;
            if (atype == JVM_T_INT) {
                ref = alloc_int_array(vm, count_v.v.i);
            } else if (atype == JVM_T_BYTE || atype == JVM_T_BOOLEAN) {
                ref = alloc_byte_array(vm, count_v.v.i, atype);
            } else if (atype == JVM_T_CHAR) {
                ref = alloc_char_array(vm, count_v.v.i);
            } else if (atype == JVM_T_SHORT) {
                ref = alloc_short_array(vm, count_v.v.i);
            } else if (atype == JVM_T_LONG) {
                ref = alloc_long_array(vm, count_v.v.i);
            } else {
                return JVM_ERR_UNSUPPORTED_OP;
            }
            if (ref == 0U) {
                rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                if (rc != JVM_OK) return rc;
                break;
            }
            if ((rc = frame_push(fr, val_ref(ref))) != JVM_OK) return rc;
            break;
        }

        case OP_ANEWARRAY: {
            uint16_t idx = 0;
            if ((rc = fetch_u2(fr, &idx)) != JVM_OK) return rc;
            const uint8_t *cn = NULL;
            uint16_t cnl = 0;
            if (!jvm_cp_class_name(fr->cls, idx, &cn, &cnl)) return JVM_ERR_BAD_CP_INDEX;
            if (!is_valid_anewarray_class_name(cn, cnl)) return JVM_ERR_VERIFY;
            if (is_denied_ambient_type(cn, cnl)) {
                rc = throw_builtin(vm, "java/lang/SecurityException");
                if (rc != JVM_OK) return rc;
                break;
            }
            /* Validate component class is loaded or known built-in. */
            const uint8_t *check_name = cn;
            size_t check_len = cnl;
            while (check_len > 0U && check_name[0] == '[') {
                check_name++;
                check_len--;
            }
            if (cn[0] != '[') {
                if (jvm_vm_find_class(vm, check_name, check_len) == NULL &&
                    !is_known_builtin_class(check_name, check_len)) {
                    return JVM_ERR_NOT_FOUND;
                }
            } else if (check_len >= 3U && check_name[0] == 'L' && check_name[check_len - 1U] == ';') {
                const uint8_t *inner = check_name + 1U;
                size_t inner_len = check_len - 2U;
                if (jvm_vm_find_class(vm, inner, inner_len) == NULL &&
                    !is_known_builtin_class(inner, inner_len)) {
                    return JVM_ERR_NOT_FOUND;
                }
            }
            jvm_val_t count_v;
            if ((rc = frame_pop(fr, &count_v)) != JVM_OK) return rc;
            if (count_v.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
            if (count_v.v.i < 0) {
                rc = throw_builtin(vm, "java/lang/NegativeArraySizeException");
                if (rc != JVM_OK) return rc;
                break;
            }
            uint32_t ref = alloc_ref_array(vm, cn, cnl, count_v.v.i);
            if (ref == 0U) {
                rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                if (rc != JVM_OK) return rc;
                break;
            }
            if ((rc = frame_push(fr, val_ref(ref))) != JVM_OK) return rc;
            break;
        }

        case OP_ARRAYLENGTH: {
            jvm_val_t arr_v;
            if ((rc = frame_pop(fr, &arr_v)) != JVM_OK) return rc;
            jvm_obj_t *arr = get_obj(vm, arr_v.v.ref);
            if (arr == NULL) {
                rc = throw_builtin(vm, "java/lang/NullPointerException");
                if (rc != JVM_OK) return rc;
                break;
            }
            if (arr->kind != JVM_OBJ_INT_ARRAY &&
                arr->kind != JVM_OBJ_BYTE_ARRAY &&
                arr->kind != JVM_OBJ_CHAR_ARRAY &&
                arr->kind != JVM_OBJ_SHORT_ARRAY &&
                arr->kind != JVM_OBJ_LONG_ARRAY &&
                arr->kind != JVM_OBJ_REF_ARRAY) {
                return JVM_ERR_VERIFY;
            }
            if ((rc = frame_push(fr, val_int((int32_t)arr->count))) != JVM_OK) return rc;
            break;
        }

        case OP_CHECKCAST: {
            uint16_t idx = 0;
            if ((rc = fetch_u2(fr, &idx)) != JVM_OK) return rc;
            const uint8_t *cn = NULL;
            uint16_t cnl = 0;
            if (!jvm_cp_class_name(fr->cls, idx, &cn, &cnl)) return JVM_ERR_BAD_CP_INDEX;
            jvm_val_t obj_v;
            if ((rc = frame_pop(fr, &obj_v)) != JVM_OK) return rc;
            if (obj_v.kind != JVM_VAL_REF) return JVM_ERR_VERIFY;
            if (obj_v.v.ref != 0U) {
                jvm_obj_t *obj = get_obj(vm, obj_v.v.ref);
                if (obj == NULL) return JVM_ERR_VERIFY;
                if (!obj_is_assignable_to(vm, obj, cn, cnl)) {
                    rc = throw_builtin(vm, "java/lang/ClassCastException");
                    if (rc != JVM_OK) return rc;
                    break;
                }
            }
            if ((rc = frame_push(fr, obj_v)) != JVM_OK) return rc;
            break;
        }

        case OP_INSTANCEOF: {
            uint16_t idx = 0;
            if ((rc = fetch_u2(fr, &idx)) != JVM_OK) return rc;
            const uint8_t *cn = NULL;
            uint16_t cnl = 0;
            if (!jvm_cp_class_name(fr->cls, idx, &cn, &cnl)) return JVM_ERR_BAD_CP_INDEX;
            jvm_val_t obj_v;
            if ((rc = frame_pop(fr, &obj_v)) != JVM_OK) return rc;
            if (obj_v.kind != JVM_VAL_REF) return JVM_ERR_VERIFY;
            int is_inst = 0;
            if (obj_v.v.ref != 0U) {
                jvm_obj_t *obj = get_obj(vm, obj_v.v.ref);
                if (obj != NULL && obj_is_assignable_to(vm, obj, cn, cnl)) {
                    is_inst = 1;
                }
            }
            if ((rc = frame_push(fr, val_int(is_inst))) != JVM_OK) return rc;
            break;
        }

        case OP_WIDE: {
            uint8_t subop = 0;
            uint16_t idx = 0;
            if ((rc = fetch_u1(fr, &subop)) != JVM_OK ||
                (rc = fetch_u2(fr, &idx)) != JVM_OK) {
                return rc;
            }
            switch (subop) {
            case OP_ILOAD:
                if ((uint32_t)idx >= fr->max_locals || (uint32_t)idx >= JVM_MAX_LOCALS) {
                    return JVM_ERR_VERIFY;
                }
                if ((rc = frame_push(fr, val_int(fr->locals[idx].v.i))) != JVM_OK) return rc;
                break;
            case OP_ALOAD:
                if ((uint32_t)idx >= fr->max_locals || (uint32_t)idx >= JVM_MAX_LOCALS) {
                    return JVM_ERR_VERIFY;
                }
                if ((rc = frame_push(fr, val_ref(fr->locals[idx].v.ref))) != JVM_OK) return rc;
                break;
            case OP_ISTORE: {
                if ((uint32_t)idx >= fr->max_locals || (uint32_t)idx >= JVM_MAX_LOCALS) {
                    return JVM_ERR_VERIFY;
                }
                jvm_val_t v;
                if ((rc = frame_pop(fr, &v)) != JVM_OK) return rc;
                if (v.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
                fr->locals[idx] = val_int(v.v.i);
                break;
            }
            case OP_ASTORE: {
                if ((uint32_t)idx >= fr->max_locals || (uint32_t)idx >= JVM_MAX_LOCALS) {
                    return JVM_ERR_VERIFY;
                }
                jvm_val_t v;
                if ((rc = frame_pop(fr, &v)) != JVM_OK) return rc;
                if (v.kind != JVM_VAL_REF) return JVM_ERR_VERIFY;
                fr->locals[idx] = val_ref(v.v.ref);
                break;
            }
            case OP_IINC: {
                uint16_t raw_const = 0;
                if ((rc = fetch_u2(fr, &raw_const)) != JVM_OK) return rc;
                if ((uint32_t)idx >= fr->max_locals || (uint32_t)idx >= JVM_MAX_LOCALS) {
                    return JVM_ERR_VERIFY;
                }
                fr->locals[idx].kind = JVM_VAL_INT;
                fr->locals[idx].v.i = (int32_t)((uint32_t)fr->locals[idx].v.i +
                                                (uint32_t)(int32_t)(int16_t)raw_const);
                break;
            }
            default:
                return JVM_ERR_UNSUPPORTED_OP;
            }
            break;
        }

        case OP_MULTIANEWARRAY: {
            uint16_t idx = 0U;
            uint8_t dims = 0U;
            if ((rc = fetch_u2(fr, &idx)) != JVM_OK ||
                (rc = fetch_u1(fr, &dims)) != JVM_OK) {
                return rc;
            }
            const uint8_t *cn = NULL;
            uint16_t cnl = 0U;
            if (!jvm_cp_class_name(fr->cls, idx, &cn, &cnl)) return JVM_ERR_BAD_CP_INDEX;
            if (cnl == 0U || cnl >= JVM_MAX_NAME_LEN || cn[0] != '[') {
                return JVM_ERR_VERIFY;
            }
            if (!jvm_validate_field_desc(cn, cnl)) return JVM_ERR_VERIFY;
            uint32_t desc_dims = 0U;
            while (desc_dims < (uint32_t)cnl && cn[desc_dims] == '[') {
                desc_dims++;
            }
            if (dims == 0U || (uint32_t)dims > desc_dims ||
                (uint32_t)dims > JVM_MAX_STACK_DEPTH) {
                return JVM_ERR_VERIFY;
            }
            if (is_denied_ambient_type(cn, cnl)) {
                if (fr->sp >= (uint32_t)dims) {
                    fr->sp -= (uint32_t)dims;
                }
                rc = throw_builtin(vm, "java/lang/SecurityException");
                if (rc != JVM_OK) return rc;
                break;
            }
            const uint8_t *base = cn + desc_dims;
            size_t base_len = (size_t)cnl - desc_dims;
            if (base_len >= 3U && base[0] == 'L' && base[base_len - 1U] == ';') {
                const uint8_t *inner = base + 1U;
                size_t inner_len = base_len - 2U;
                if (jvm_vm_find_class(vm, inner, inner_len) == NULL &&
                    !is_known_builtin_class(inner, inner_len)) {
                    return JVM_ERR_NOT_FOUND;
                }
            } else if ((uint32_t)dims == desc_dims) {
                if (base_len != 1U ||
                    (base[0] != 'I' && base[0] != 'B' && base[0] != 'Z' &&
                     base[0] != 'C' && base[0] != 'S' && base[0] != 'J')) {
                    return JVM_ERR_UNSUPPORTED_OP;
                }
            }
            if (fr->sp < (uint32_t)dims) return JVM_ERR_STACK_UNDERFLOW;
            int32_t counts[JVM_MAX_STACK_DEPTH];
            uint32_t base_sp = fr->sp - (uint32_t)dims;
            int any_neg = 0;
            for (uint32_t d = 0U; d < (uint32_t)dims; d++) {
                jvm_val_t cv = fr->stack[base_sp + d];
                if (cv.kind != JVM_VAL_INT) return JVM_ERR_VERIFY;
                counts[d] = cv.v.i;
                if (cv.v.i < 0) {
                    any_neg = 1;
                }
            }
            fr->sp = base_sp;
            if (any_neg) {
                rc = throw_builtin(vm, "java/lang/NegativeArraySizeException");
                if (rc != JVM_OK) return rc;
                break;
            }
            const uint8_t *elem = cn + 1U;
            size_t elem_len = (size_t)cnl - 1U;
            uint32_t root_ref = 0U;
            if (elem[0] == '[') {
                root_ref = alloc_ref_array(vm, elem, elem_len, counts[0]);
            } else if (elem_len >= 3U && elem[0] == 'L' && elem[elem_len - 1U] == ';') {
                root_ref = alloc_ref_array(vm, elem + 1U, elem_len - 2U, counts[0]);
            } else if (elem_len == 1U && elem[0] == 'I') {
                root_ref = alloc_int_array(vm, counts[0]);
            } else if (elem_len == 1U && (elem[0] == 'B' || elem[0] == 'Z')) {
                root_ref = alloc_byte_array(
                    vm, counts[0], (elem[0] == 'Z') ? JVM_T_BOOLEAN : JVM_T_BYTE);
            } else if (elem_len == 1U && elem[0] == 'C') {
                root_ref = alloc_char_array(vm, counts[0]);
            } else if (elem_len == 1U && elem[0] == 'S') {
                root_ref = alloc_short_array(vm, counts[0]);
            } else if (elem_len == 1U && elem[0] == 'J') {
                root_ref = alloc_long_array(vm, counts[0]);
            } else {
                return JVM_ERR_UNSUPPORTED_OP;
            }
            if (root_ref == 0U) {
                rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                if (rc != JVM_OK) return rc;
                break;
            }
            /* Immediately root outer array on operand stack (dims >= 1 just popped). */
            if ((rc = frame_push(fr, val_ref(root_ref))) != JVM_OK) return rc;
            if (dims > 1U && counts[0] > 0) {
                rc = fill_multi_array_children(
                    vm, root_ref, elem, elem_len, counts, (uint32_t)dims, 1U);
                if (rc == JVM_ERR_OOM) {
                    fr->sp--;
                    rc = throw_builtin(vm, "java/lang/OutOfMemoryError");
                    if (rc != JVM_OK) return rc;
                    break;
                }
                if (rc != JVM_OK) {
                    fr->sp--;
                    return rc;
                }
            }
            break;
        }

        case OP_ATHROW: {
            jvm_val_t ex_v;
            if ((rc = frame_pop(fr, &ex_v)) != JVM_OK) return rc;
            rc = unwind_exception(vm, ex_v.v.ref);
            if (rc != JVM_OK) return rc;
            break;
        }

        default:
            return JVM_ERR_UNSUPPORTED_OP;
        }
    }
    return JVM_OK;
}

jvm_status_t jvm_vm_invoke_static(
    jvm_vm_t *vm,
    const char *class_name,
    const char *method_name,
    const char *desc,
    const jvm_val_t *args,
    uint32_t arg_count,
    jvm_val_t *out_ret)
{
    if (vm == NULL || class_name == NULL || method_name == NULL || desc == NULL) {
        return JVM_ERR_INVALID_ARG;
    }
    const jvm_class_t *cls = jvm_vm_find_class_cstr(vm, class_name);
    if (cls == NULL) {
        return JVM_ERR_NOT_FOUND;
    }
    const jvm_method_t *m = jvm_find_method(
        cls,
        (const uint8_t *)method_name,
        jvm_strlen(method_name),
        (const uint8_t *)desc,
        jvm_strlen(desc));
    if (m == NULL || !m->has_code || (m->access_flags & JVM_ACC_STATIC) == 0U) {
        return JVM_ERR_NOT_FOUND;
    }
    uint32_t exp_slots = 0, exp_count = 0;
    int ret_kind = 0;
    jvm_status_t rc = jvm_parse_method_desc(
        (const uint8_t *)desc, jvm_strlen(desc), &exp_slots, &exp_count, &ret_kind);
    if (rc != JVM_OK) {
        return rc;
    }
    if (arg_count != exp_count || (arg_count > 0U && args == NULL)) {
        return JVM_ERR_INVALID_ARG;
    }
    if (exp_slots > m->max_locals) {
        return JVM_ERR_VERIFY;
    }

    vm->frame_count = 1U;
    vm->steps_executed = 0U;
    vm->pending_ex = 0U;
    vm->last_exception[0] = '\0';

    jvm_frame_t *fr = &vm->frames[0];
    jvm_memset(fr, 0, sizeof(*fr));
    fr->cls = cls;
    fr->method = m;
    fr->max_stack = m->max_stack;
    fr->max_locals = m->max_locals;

    uint32_t lslot = 0U;
    for (uint32_t i = 0; i < arg_count; i++) {
        if (args[i].kind == JVM_VAL_LONG) {
            if (lslot + 1U >= fr->max_locals) return JVM_ERR_VERIFY;
            fr->locals[lslot++] = args[i];
            fr->locals[lslot++].kind = JVM_VAL_TOP;
        } else {
            if (lslot >= fr->max_locals) return JVM_ERR_VERIFY;
            fr->locals[lslot++] = args[i];
        }
    }

    return run_interpreter(vm, out_ret);
}
