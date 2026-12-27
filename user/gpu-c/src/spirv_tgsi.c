#include "spirv_tgsi.h"
#include "rbt_virgl_proto.h"

/* Freestanding SPIR-V binary -> TGSI translator (zero external deps).
 * Supports both simple shaders (vk_3d_demo) and real upstream Khronos
 * Vulkan-Tools cube.vert.inc / cube.frag.inc pre-compiled SPIR-V modules:
 *   - BuiltIn VertexIndex -> DCL SV[0], VERTEXID + UARL ADDR[0].x
 *   - UBO struct (std140 MemberDecorate Offset) + array[N] indirect CONST[ADDR[0].x+off]
 *   - Column-major OpMatrixTimesVector (MUL + 3 MAD)
 *   - gl_PerVertex output struct (BuiltIn Position -> OUT[0], POSITION)
 *   - OpVectorShuffle, OpCompositeConstruct, OpCompositeExtract
 *   - OpDPdx -> DDX, OpDPdy -> DDY
 *   - OpDot (DP3/DP4), OpVectorTimesScalar
 *   - GLSL.std.450 Cross, Normalize, FMax, Pow (via MAX/LG2/MUL/EX2)
 *   - OpTypeImage / OpTypeSampledImage / OpImageSampleImplicitLod -> TEX 2D
 *   - Helper OpFunctionCall inlining + OpSelectionMerge/OpBranchConditional -> IF/ELSE/ENDIF
 */
#define SPV_MAGIC                  0x07230203U
#define SPV_OP_EXT_INST            12U
#define SPV_OP_ENTRY_POINT         15U
#define SPV_OP_TYPE_VOID           19U
#define SPV_OP_TYPE_BOOL           20U
#define SPV_OP_TYPE_INT            21U
#define SPV_OP_TYPE_FLOAT          22U
#define SPV_OP_TYPE_VECTOR         23U
#define SPV_OP_TYPE_MATRIX         24U
#define SPV_OP_TYPE_IMAGE          25U
#define SPV_OP_TYPE_SAMPLED_IMAGE  27U
#define SPV_OP_TYPE_ARRAY          28U
#define SPV_OP_TYPE_STRUCT         30U
#define SPV_OP_TYPE_POINTER        32U
#define SPV_OP_CONSTANT            43U
#define SPV_OP_CONSTANT_COMPOSITE  44U
#define SPV_OP_FUNCTION            54U
#define SPV_OP_FUNCTION_PARAM      55U
#define SPV_OP_FUNCTION_END        56U
#define SPV_OP_FUNCTION_CALL       57U
#define SPV_OP_VARIABLE            59U
#define SPV_OP_LOAD                61U
#define SPV_OP_STORE               62U
#define SPV_OP_ACCESS_CHAIN        65U
#define SPV_OP_DECORATE            71U
#define SPV_OP_MEMBER_DECORATE     72U
#define SPV_OP_VECTOR_SHUFFLE      79U
#define SPV_OP_COMPOSITE_CONSTRUCT 80U
#define SPV_OP_COMPOSITE_EXTRACT   81U
#define SPV_OP_IMAGE_SAMPLE_IMPL   87U
#define SPV_OP_FADD                129U
#define SPV_OP_FSUB                131U
#define SPV_OP_FMUL                133U
#define SPV_OP_FDIV                135U
#define SPV_OP_VEC_TIMES_SCALAR    142U
#define SPV_OP_MAT_TIMES_VEC       145U
#define SPV_OP_DOT                 148U
#define SPV_OP_FORD_LE             188U
#define SPV_OP_DPDX                207U
#define SPV_OP_DPDY                208U
#define SPV_OP_SELECTION_MERGE     247U
#define SPV_OP_LABEL               248U
#define SPV_OP_BRANCH              249U
#define SPV_OP_BRANCH_COND         250U
#define SPV_OP_RETURN              253U
#define SPV_OP_RETURN_VALUE        254U
#define SPV_OP_UNREACHABLE         255U

#define GLSL_STD_POW               26U
#define GLSL_STD_FMAX              40U
#define GLSL_STD_CROSS             68U
#define GLSL_STD_NORMALIZE         69U

#define SPV_SC_UNIFORM_CONST       0U
#define SPV_SC_INPUT               1U
#define SPV_SC_UNIFORM             2U
#define SPV_SC_OUTPUT              3U
#define SPV_SC_FUNCTION            7U
#define SPV_SC_PUSH_CONSTANT       9U

#define SPV_DEC_BUILTIN            11U
#define SPV_DEC_LOCATION           30U
#define SPV_DEC_BINDING            33U
#define SPV_DEC_OFFSET             35U

#define SPV_BUILTIN_POSITION       0U
#define SPV_BUILTIN_VERTEX_INDEX   42U

#define SPV_MAX_IDS                256U
#define SPV_MAX_FUNCS              16U
#define SPV_MAX_MEMBERS            8U
#define SPV_MAX_IMM                32U

typedef struct spv_w {
    char  *buf;
    size_t cap;
    size_t len;
    int    err;
} spv_w_t;

static void sw_putc(spv_w_t *w, char c) {
    if (w->len + 1 >= w->cap) { w->err = 1; return; }
    w->buf[w->len++] = c;
    w->buf[w->len] = '\0';
}

static void sw_puts(spv_w_t *w, const char *s) {
    while (*s) sw_putc(w, *s++);
}

static void sw_putu(spv_w_t *w, uint32_t v) {
    char tmp[16];
    int n = 0;
    if (v == 0) { sw_putc(w, '0'); return; }
    while (v > 0 && n < 16) { tmp[n++] = (char)('0' + (v % 10U)); v /= 10U; }
    while (n > 0) sw_putc(w, tmp[--n]);
}

static void sw_putf(spv_w_t *w, float f) {
    if (f < 0.0f) { sw_putc(w, '-'); f = -f; }
    uint32_t ip = (uint32_t)f;
    float frac = f - (float)ip;
    uint32_t fp = (uint32_t)(frac * 1000000.0f + 0.5f);
    if (fp >= 1000000U) { ip++; fp -= 1000000U; }
    sw_putu(w, ip);
    sw_putc(w, '.');
    sw_putc(w, (char)('0' + (fp / 100000U) % 10U));
    sw_putc(w, (char)('0' + (fp / 10000U) % 10U));
    sw_putc(w, (char)('0' + (fp / 1000U) % 10U));
    sw_putc(w, (char)('0' + (fp / 100U) % 10U));
    sw_putc(w, (char)('0' + (fp / 10U) % 10U));
    sw_putc(w, (char)('0' + fp % 10U));
}

typedef enum { SF_NONE = 0, SF_IN, SF_OUT, SF_CONST, SF_TEMP, SF_IMM, SF_SAMP, SF_SV } sf_kind_t;

typedef struct spv_reg {
    sf_kind_t file;
    uint32_t  slot;
    uint8_t   swiz_len;   /* 0 = none, 1..4 = explicit components */
    uint8_t   swiz[4];    /* 0=x, 1=y, 2=z, 3=w */
    uint8_t   indirect;   /* 1 => CONST[ADDR[0].x+slot] */
    uint8_t   is_mat;
    uint8_t   comps;
} spv_reg_t;

typedef struct spv_type {
    uint8_t  kind; /* 0=none, 1=float, 2=vec, 3=mat, 4=ptr, 5=array, 6=struct, 7=int, 8=bool, 9=img, 10=sampled_img */
    uint32_t comps;
    uint32_t elem_type;
    uint32_t sc;
    uint32_t array_len_id;
    uint32_t member_count;
    uint32_t member_types[SPV_MAX_MEMBERS];
    uint32_t member_offset[SPV_MAX_MEMBERS];
    uint8_t  member_has_builtin[SPV_MAX_MEMBERS];
    uint32_t member_builtin[SPV_MAX_MEMBERS];
} spv_type_t;

typedef struct spv_id {
    uint8_t    dec_has_loc;
    uint8_t    dec_has_builtin;
    uint32_t   dec_loc;
    uint32_t   dec_builtin;
    uint8_t    is_const_f;
    uint8_t    is_const_i;
    float      fval;
    uint32_t   ival;
    uint32_t   var_type;
    uint32_t   sc;
    spv_type_t ty;
    spv_reg_t  reg;
} spv_id_t;

typedef struct spv_func {
    uint32_t id;
    size_t   start_pos;
    size_t   end_pos;
    uint32_t param_ids[4];
    uint32_t param_count;
} spv_func_t;

typedef struct spv_ctx {
    const uint32_t *words;
    size_t          word_count;
    spv_id_t        ids[SPV_MAX_IDS];
    spv_func_t      funcs[SPV_MAX_FUNCS];
    uint32_t        num_funcs;
    int             stage; /* 0=VS, 1=FS */
    uint32_t        in_count;
    uint32_t        out_gen_count;
    uint32_t        const_count;
    uint32_t        temp_count;
    uint32_t        imm_count;
    float           imm[SPV_MAX_IMM][4];
    uint32_t        in_locs[16];
    uint32_t        n_in_decl;
    uint32_t        out_locs[16];
    uint32_t        n_out_decl;
    uint32_t        samp_slots[16];
    uint32_t        n_samp_decl;
    int             has_out_pos;
    int             uses_vertex_id;
    int             uses_addr;
    uint32_t        insn_no;
    char            body[16384];
    spv_w_t         bw;
    char            err[128];
} spv_ctx_t;

static void spv_err(spv_ctx_t *ctx, const char *msg) {
    if (!ctx->err[0]) rbt_gpu_strcpy_lim(ctx->err, sizeof(ctx->err), msg);
}

static uint32_t add_imm4(spv_ctx_t *ctx, float x, float y, float z, float w) {
    for (uint32_t i = 0; i < ctx->imm_count; i++) {
        if (ctx->imm[i][0] == x && ctx->imm[i][1] == y && ctx->imm[i][2] == z && ctx->imm[i][3] == w)
            return i;
    }
    if (ctx->imm_count >= SPV_MAX_IMM) { spv_err(ctx, "too many SPIR-V immediates"); return 0U; }
    uint32_t id = ctx->imm_count++;
    ctx->imm[id][0] = x; ctx->imm[id][1] = y; ctx->imm[id][2] = z; ctx->imm[id][3] = w;
    return id;
}

static spv_reg_t alloc_temp(spv_ctx_t *ctx, uint32_t comps) {
    spv_reg_t r;
    rbt_gpu_memset(&r, 0, sizeof(r));
    r.file = SF_TEMP;
    r.slot = ctx->temp_count++;
    r.comps = (uint8_t)comps;
    return r;
}

static spv_reg_t make_mask_reg(spv_reg_t base, uint8_t len, uint8_t s0, uint8_t s1, uint8_t s2, uint8_t s3) {
    base.swiz_len = len;
    base.swiz[0] = s0; base.swiz[1] = s1; base.swiz[2] = s2; base.swiz[3] = s3;
    return base;
}

static void sw_reg_base(spv_w_t *w, const spv_reg_t *r) {
    switch (r->file) {
        case SF_IN:    sw_puts(w, "IN["); break;
        case SF_OUT:   sw_puts(w, "OUT["); break;
        case SF_CONST: sw_puts(w, "CONST["); break;
        case SF_TEMP:  sw_puts(w, "TEMP["); break;
        case SF_IMM:   sw_puts(w, "IMM["); break;
        case SF_SAMP:  sw_puts(w, "SAMP["); break;
        case SF_SV:    sw_puts(w, "SV["); break;
        default:       sw_puts(w, "TEMP["); break;
    }
    if (r->file == SF_CONST && r->indirect) {
        sw_puts(w, "ADDR[0].x+");
    }
    sw_putu(w, r->slot);
    sw_putc(w, ']');
}

static void sw_reg_dst(spv_w_t *w, const spv_reg_t *r) {
    static const char ch[4] = { 'x', 'y', 'z', 'w' };
    sw_reg_base(w, r);
    if (r->swiz_len > 0) {
        sw_putc(w, '.');
        for (uint8_t i = 0; i < r->swiz_len && i < 4; i++) {
            sw_putc(w, ch[r->swiz[i] & 3U]);
        }
    }
}

static void sw_reg_src(spv_w_t *w, const spv_reg_t *r) {
    static const char ch[4] = { 'x', 'y', 'z', 'w' };
    sw_reg_base(w, r);
    if (r->swiz_len > 0) {
        sw_putc(w, '.');
        if (r->swiz_len == 1) {
            char c = ch[r->swiz[0] & 3U];
            sw_putc(w, c); sw_putc(w, c); sw_putc(w, c); sw_putc(w, c);
        } else if (r->swiz_len == 2) {
            sw_putc(w, ch[r->swiz[0] & 3U]); sw_putc(w, ch[r->swiz[1] & 3U]);
            sw_putc(w, ch[r->swiz[0] & 3U]); sw_putc(w, ch[r->swiz[1] & 3U]);
        } else if (r->swiz_len == 3) {
            sw_putc(w, ch[r->swiz[0] & 3U]); sw_putc(w, ch[r->swiz[1] & 3U]);
            sw_putc(w, ch[r->swiz[2] & 3U]); sw_putc(w, ch[r->swiz[2] & 3U]);
        } else {
            for (uint8_t i = 0; i < 4; i++) sw_putc(w, ch[r->swiz[i] & 3U]);
        }
    }
}

static void emit_op1_dst(spv_ctx_t *ctx, const char *op, const spv_reg_t *dst) {
    sw_putu(&ctx->bw, ctx->insn_no++);
    sw_puts(&ctx->bw, ": "); sw_puts(&ctx->bw, op); sw_putc(&ctx->bw, ' ');
    sw_reg_src(&ctx->bw, dst); sw_putc(&ctx->bw, '\n');
}

static void emit_op0(spv_ctx_t *ctx, const char *op) {
    sw_putu(&ctx->bw, ctx->insn_no++);
    sw_puts(&ctx->bw, ": "); sw_puts(&ctx->bw, op); sw_putc(&ctx->bw, '\n');
}

static void emit_op2(spv_ctx_t *ctx, const char *op, const spv_reg_t *dst, const spv_reg_t *a) {
    sw_putu(&ctx->bw, ctx->insn_no++);
    sw_puts(&ctx->bw, ": "); sw_puts(&ctx->bw, op); sw_putc(&ctx->bw, ' ');
    sw_reg_dst(&ctx->bw, dst); sw_puts(&ctx->bw, ", ");
    sw_reg_src(&ctx->bw, a); sw_putc(&ctx->bw, '\n');
}

static void emit_op3(spv_ctx_t *ctx, const char *op, const spv_reg_t *dst, const spv_reg_t *a, const spv_reg_t *b) {
    sw_putu(&ctx->bw, ctx->insn_no++);
    sw_puts(&ctx->bw, ": "); sw_puts(&ctx->bw, op); sw_putc(&ctx->bw, ' ');
    sw_reg_dst(&ctx->bw, dst); sw_puts(&ctx->bw, ", ");
    sw_reg_src(&ctx->bw, a); sw_puts(&ctx->bw, ", ");
    sw_reg_src(&ctx->bw, b); sw_putc(&ctx->bw, '\n');
}

static void emit_op4(spv_ctx_t *ctx, const char *op, const spv_reg_t *dst, const spv_reg_t *a, const spv_reg_t *b, const spv_reg_t *c) {
    sw_putu(&ctx->bw, ctx->insn_no++);
    sw_puts(&ctx->bw, ": "); sw_puts(&ctx->bw, op); sw_putc(&ctx->bw, ' ');
    sw_reg_dst(&ctx->bw, dst); sw_puts(&ctx->bw, ", ");
    sw_reg_src(&ctx->bw, a); sw_puts(&ctx->bw, ", ");
    sw_reg_src(&ctx->bw, b); sw_puts(&ctx->bw, ", ");
    sw_reg_src(&ctx->bw, c); sw_putc(&ctx->bw, '\n');
}

static spv_func_t *find_func(spv_ctx_t *ctx, uint32_t id) {
    for (uint32_t i = 0; i < ctx->num_funcs; i++) {
        if (ctx->funcs[i].id == id) return &ctx->funcs[i];
    }
    return NULL;
}

static uint32_t type_vec4_slots(spv_ctx_t *ctx, uint32_t tid) {
    if (tid >= SPV_MAX_IDS) return 1U;
    const spv_type_t *t = &ctx->ids[tid].ty;
    if (t->kind == 3U) return t->comps ? t->comps : 4U; /* mat4 -> 4 vec4 */
    if (t->kind == 5U) {
        uint32_t len = 1U;
        if (t->array_len_id < SPV_MAX_IDS && ctx->ids[t->array_len_id].is_const_i)
            len = ctx->ids[t->array_len_id].ival;
        return len * type_vec4_slots(ctx, t->elem_type);
    }
    if (t->kind == 6U) {
        uint32_t total = 0U;
        for (uint32_t m = 0; m < t->member_count; m++) {
            uint32_t off_v4 = t->member_offset[m] / 16U;
            uint32_t end_v4 = off_v4 + type_vec4_slots(ctx, t->member_types[m]);
            if (end_v4 > total) total = end_v4;
        }
        return total ? total : 1U;
    }
    return 1U;
}

static uint32_t type_comps(spv_ctx_t *ctx, uint32_t tid) {
    if (tid >= SPV_MAX_IDS) return 4U;
    const spv_type_t *t = &ctx->ids[tid].ty;
    if (t->kind == 1U || t->kind == 7U || t->kind == 8U) return 1U;
    if (t->kind == 2U) return t->comps ? t->comps : 4U;
    if (t->kind == 3U) return t->comps ? t->comps : 4U;
    return 4U;
}

/* Emit a range of instructions from a SPIR-V function body (recursively inlining calls). */
static void emit_func_range(
    spv_ctx_t *ctx,
    size_t start_pos,
    size_t end_pos,
    const spv_reg_t *ret_dst,
    int depth)
{
    if (depth > 8) { spv_err(ctx, "SPIR-V call depth exceeded"); return; }

    /* Track active selection merge inside this function invocation */
    int      in_sel = 0;
    uint32_t sel_merge_lbl = 0U;
    uint32_t sel_false_lbl = 0U;
    int      sel_emitted_else = 0;

    size_t pos = start_pos;
    while (pos < end_pos && !ctx->err[0] && !ctx->bw.err) {
        uint32_t hdr = ctx->words[pos];
        uint32_t op = hdr & 0xFFFFU;
        uint32_t wc = hdr >> 16;
        if (wc == 0U || pos + wc > ctx->word_count) { spv_err(ctx, "truncated SPIR-V insn"); return; }
        const uint32_t *w = &ctx->words[pos];

        if (op == SPV_OP_LABEL && wc >= 2) {
            uint32_t lbl = w[1];
            if (in_sel) {
                if (lbl == sel_false_lbl && !sel_emitted_else) {
                    emit_op0(ctx, "ELSE");
                    sel_emitted_else = 1;
                } else if (lbl == sel_merge_lbl) {
                    emit_op0(ctx, "ENDIF");
                    in_sel = 0;
                }
            }
        } else if (op == SPV_OP_SELECTION_MERGE && wc >= 3) {
            sel_merge_lbl = w[1];
            sel_emitted_else = 0;
        } else if (op == SPV_OP_BRANCH_COND && wc >= 4) {
            uint32_t cond_id = w[1];
            sel_false_lbl = w[3];
            if (cond_id < SPV_MAX_IDS) {
                spv_reg_t creg = ctx->ids[cond_id].reg;
                creg.swiz_len = 1; creg.swiz[0] = 0;
                emit_op1_dst(ctx, "IF", &creg);
                in_sel = 1;
            }
        } else if (op == SPV_OP_BRANCH || op == SPV_OP_UNREACHABLE || op == SPV_OP_FUNCTION_END) {
            /* handled structurally by IF/ELSE/ENDIF */
        } else if (op == SPV_OP_FUNCTION_PARAM || op == SPV_OP_FUNCTION) {
            /* bound by caller before invoking emit_func_range */
        } else if (op == SPV_OP_VARIABLE && wc >= 4 && w[2] < SPV_MAX_IDS) {
            uint32_t tid = w[1];
            uint32_t id = w[2];
            uint32_t sc = w[3];
            if (sc == SPV_SC_FUNCTION) {
                uint32_t pt = (tid < SPV_MAX_IDS) ? ctx->ids[tid].ty.elem_type : 0U;
                ctx->ids[id].reg = alloc_temp(ctx, type_comps(ctx, pt));
                ctx->ids[id].var_type = tid;
                ctx->ids[id].sc = sc;
            }
        } else if (op == SPV_OP_ACCESS_CHAIN && wc >= 4 && w[2] < SPV_MAX_IDS) {
            uint32_t res_tid = w[1];
            uint32_t res = w[2];
            uint32_t base_id = w[3];
            if (base_id < SPV_MAX_IDS) {
                spv_reg_t breg = ctx->ids[base_id].reg;
                uint32_t base_var_tid = ctx->ids[base_id].var_type;
                uint32_t cur_tid = (base_var_tid < SPV_MAX_IDS && ctx->ids[base_var_tid].ty.kind == 4U)
                    ? ctx->ids[base_var_tid].ty.elem_type : base_var_tid;
                ctx->ids[res].var_type = res_tid;
                ctx->ids[res].sc = ctx->ids[base_id].sc;
                for (uint32_t k = 4U; k < wc; k++) {
                    uint32_t idx_id = w[k];
                    if (idx_id >= SPV_MAX_IDS) continue;
                    spv_type_t *ct = (cur_tid < SPV_MAX_IDS) ? &ctx->ids[cur_tid].ty : NULL;
                    if (ct && ct->kind == 6U) {
                        uint32_t m = ctx->ids[idx_id].is_const_i ? ctx->ids[idx_id].ival : 0U;
                        if (m < ct->member_count) {
                            if (ct->member_has_builtin[m] && ct->member_builtin[m] == SPV_BUILTIN_POSITION) {
                                breg.file = SF_OUT;
                                breg.slot = 0U;
                                breg.indirect = 0;
                                breg.comps = 4;
                                breg.swiz_len = 0;
                            } else if (breg.file == SF_CONST) {
                                breg.slot += ct->member_offset[m] / 16U;
                            }
                            cur_tid = ct->member_types[m];
                            breg.is_mat = (cur_tid < SPV_MAX_IDS && ctx->ids[cur_tid].ty.kind == 3U) ? 1 : 0;
                            breg.comps = (uint8_t)type_comps(ctx, cur_tid);
                        }
                    } else if (ct && ct->kind == 5U) {
                        uint32_t eslots = type_vec4_slots(ctx, ct->elem_type);
                        if (ctx->ids[idx_id].is_const_i) {
                            breg.slot += ctx->ids[idx_id].ival * eslots;
                        } else {
                            /* Dynamic index (e.g., gl_VertexIndex) -> UARL ADDR[0].x, idx */
                            spv_reg_t addr = { SF_TEMP, 0U, 1, { 0,0,0,0 }, 0, 0, 1 };
                            (void)addr;
                            ctx->uses_addr = 1;
                            spv_reg_t idxr = ctx->ids[idx_id].reg;
                            idxr.swiz_len = 1; idxr.swiz[0] = 0;
                            sw_putu(&ctx->bw, ctx->insn_no++);
                            sw_puts(&ctx->bw, ": UARL ADDR[0].x, ");
                            sw_reg_src(&ctx->bw, &idxr);
                            sw_putc(&ctx->bw, '\n');
                            breg.indirect = 1;
                        }
                        cur_tid = ct->elem_type;
                        breg.comps = (uint8_t)type_comps(ctx, cur_tid);
                    } else if (ct && ct->kind == 2U) {
                        /* Vector component access (e.g. linearToSrgb param.r/.g/.b/.a) */
                        uint32_t c = ctx->ids[idx_id].is_const_i ? ctx->ids[idx_id].ival : 0U;
                        breg.swiz_len = 1;
                        breg.swiz[0] = (uint8_t)(c & 3U);
                        breg.comps = 1;
                        cur_tid = ct->elem_type;
                    }
                }
                ctx->ids[res].reg = breg;
            }
        } else if (op == SPV_OP_LOAD && wc >= 4 && w[2] < SPV_MAX_IDS) {
            uint32_t res_tid = w[1];
            uint32_t res = w[2];
            uint32_t ptr = w[3];
            if (ptr < SPV_MAX_IDS) {
                spv_reg_t pr = ctx->ids[ptr].reg;
                /* If loading an indirectly indexed CONST into a value, materialize into a TEMP
                 * so subsequent uses don't depend on ADDR[0] staying live across another UARL. */
                if (pr.file == SF_CONST && pr.indirect) {
                    spv_reg_t t = alloc_temp(ctx, type_comps(ctx, res_tid));
                    emit_op2(ctx, "MOV", &t, &pr);
                    ctx->ids[res].reg = t;
                } else {
                    ctx->ids[res].reg = pr;
                }
                ctx->ids[res].var_type = res_tid;
            }
        } else if (op == SPV_OP_STORE && wc >= 3) {
            uint32_t ptr = w[1];
            uint32_t val = w[2];
            if (ptr < SPV_MAX_IDS && val < SPV_MAX_IDS) {
                spv_reg_t dst = ctx->ids[ptr].reg;
                spv_reg_t src = ctx->ids[val].reg;
                if (dst.comps == 1U && dst.swiz_len == 0 && dst.file == SF_TEMP) {
                    dst.swiz_len = 1; dst.swiz[0] = 0;
                    if (src.swiz_len == 0 && src.comps == 1U) { src.swiz_len = 1; src.swiz[0] = 0; }
                } else if (dst.comps == 3U && dst.swiz_len == 0) {
                    dst = make_mask_reg(dst, 3, 0, 1, 2, 2);
                }
                emit_op2(ctx, "MOV", &dst, &src);
            }
        } else if (op == SPV_OP_VECTOR_SHUFFLE && wc >= 6 && w[2] < SPV_MAX_IDS) {
            uint32_t res_tid = w[1];
            uint32_t res = w[2];
            uint32_t v1 = w[3];
            uint32_t ncomp = (uint32_t)(wc - 5U);
            if (ncomp > 4U) ncomp = 4U;
            if (v1 < SPV_MAX_IDS) {
                spv_reg_t src = ctx->ids[v1].reg;
                src.swiz_len = (uint8_t)ncomp;
                for (uint32_t c = 0; c < ncomp; c++) src.swiz[c] = (uint8_t)(w[5U + c] & 3U);
                spv_reg_t t = alloc_temp(ctx, type_comps(ctx, res_tid));
                spv_reg_t dst = t;
                if (ncomp < 4U) {
                    dst.swiz_len = (uint8_t)ncomp;
                    for (uint32_t c = 0; c < ncomp; c++) dst.swiz[c] = (uint8_t)c;
                }
                emit_op2(ctx, "MOV", &dst, &src);
                ctx->ids[res].reg = t;
                ctx->ids[res].var_type = res_tid;
            }
        } else if (op == SPV_OP_COMPOSITE_CONSTRUCT && wc >= 4 && w[2] < SPV_MAX_IDS) {
            uint32_t res_tid = w[1];
            uint32_t res = w[2];
            spv_reg_t t = alloc_temp(ctx, type_comps(ctx, res_tid));
            for (uint32_t c = 0; c < 4U && 3U + c < wc; c++) {
                uint32_t cid = w[3U + c];
                if (cid < SPV_MAX_IDS) {
                    spv_reg_t dst = make_mask_reg(t, 1, (uint8_t)c, 0, 0, 0);
                    spv_reg_t src = ctx->ids[cid].reg;
                    if (src.swiz_len == 0) { src.swiz_len = 1; src.swiz[0] = 0; }
                    emit_op2(ctx, "MOV", &dst, &src);
                }
            }
            ctx->ids[res].reg = t;
            ctx->ids[res].var_type = res_tid;
        } else if (op == SPV_OP_COMPOSITE_EXTRACT && wc >= 5 && w[2] < SPV_MAX_IDS) {
            uint32_t res_tid = w[1];
            uint32_t res = w[2];
            uint32_t src = w[3];
            uint32_t idx = w[4];
            if (src < SPV_MAX_IDS) {
                spv_reg_t r = ctx->ids[src].reg;
                r.swiz_len = 1;
                r.swiz[0] = (uint8_t)(idx & 3U);
                r.comps = 1;
                ctx->ids[res].reg = r;
                ctx->ids[res].var_type = res_tid;
            }
        } else if (op == SPV_OP_MAT_TIMES_VEC && wc >= 5 && w[2] < SPV_MAX_IDS) {
            /* Column-major mat4 * vec4: MUL t, m[0], v.xxxx; MAD t, m[1], v.yyyy, t; ... */
            uint32_t res_tid = w[1];
            uint32_t res = w[2];
            uint32_t mid = w[3];
            uint32_t vid = w[4];
            if (mid < SPV_MAX_IDS && vid < SPV_MAX_IDS) {
                spv_reg_t m = ctx->ids[mid].reg;
                spv_reg_t v = ctx->ids[vid].reg;
                spv_reg_t t = alloc_temp(ctx, 4U);
                for (uint32_t col = 0; col < 4U; col++) {
                    spv_reg_t mc = m; mc.slot = m.slot + col; mc.swiz_len = 0; mc.indirect = 0;
                    spv_reg_t vc = make_mask_reg(v, 1, (uint8_t)col, 0, 0, 0);
                    if (col == 0U) emit_op3(ctx, "MUL", &t, &mc, &vc);
                    else emit_op4(ctx, "MAD", &t, &mc, &vc, &t);
                }
                ctx->ids[res].reg = t;
                ctx->ids[res].var_type = res_tid;
            }
        } else if ((op == SPV_OP_FADD || op == SPV_OP_FSUB || op == SPV_OP_FMUL || op == SPV_OP_FDIV ||
                    op == SPV_OP_VEC_TIMES_SCALAR || op == SPV_OP_DOT || op == SPV_OP_FORD_LE) &&
                   wc >= 5 && w[2] < SPV_MAX_IDS) {
            uint32_t res_tid = w[1];
            uint32_t res = w[2];
            uint32_t a = w[3];
            uint32_t b = w[4];
            if (a < SPV_MAX_IDS && b < SPV_MAX_IDS) {
                uint32_t rc = type_comps(ctx, res_tid);
                spv_reg_t ra = ctx->ids[a].reg;
                spv_reg_t rb = ctx->ids[b].reg;
                spv_reg_t t = alloc_temp(ctx, rc);
                if (op == SPV_OP_DOT) {
                    const char *mn = (ra.comps == 3U || rb.comps == 3U) ? "DP3" : "DP4";
                    spv_reg_t tx = make_mask_reg(t, 1, 0, 0, 0, 0);
                    emit_op3(ctx, mn, &tx, &ra, &rb);
                } else if (op == SPV_OP_FORD_LE) {
                    /* a <= b  <=>  b >= a */
                    spv_reg_t tx = make_mask_reg(t, 1, 0, 0, 0, 0);
                    emit_op3(ctx, "SGE", &tx, &rb, &ra);
                } else if (op == SPV_OP_FDIV) {
                    spv_reg_t rcp = alloc_temp(ctx, rc);
                    emit_op2(ctx, "RCP", &rcp, &rb);
                    emit_op3(ctx, "MUL", &t, &ra, &rcp);
                } else {
                    const char *mn = (op == SPV_OP_FADD) ? "ADD" : (op == SPV_OP_FSUB) ? "SUB" : "MUL";
                    if (op == SPV_OP_VEC_TIMES_SCALAR) { rb.swiz_len = 1; rb.swiz[0] = 0; }
                    spv_reg_t dst = t;
                    if (rc == 1U) { dst = make_mask_reg(t, 1, 0, 0, 0, 0); }
                    emit_op3(ctx, mn, &dst, &ra, &rb);
                }
                ctx->ids[res].reg = t;
                ctx->ids[res].var_type = res_tid;
            }
        } else if ((op == SPV_OP_DPDX || op == SPV_OP_DPDY) && wc >= 4 && w[2] < SPV_MAX_IDS) {
            uint32_t res_tid = w[1];
            uint32_t res = w[2];
            uint32_t a = w[3];
            if (a < SPV_MAX_IDS) {
                uint32_t rc = type_comps(ctx, res_tid);
                spv_reg_t t = alloc_temp(ctx, rc);
                spv_reg_t dst = (rc == 3U) ? make_mask_reg(t, 3, 0, 1, 2, 2) : t;
                emit_op2(ctx, (op == SPV_OP_DPDX) ? "DDX" : "DDY", &dst, &ctx->ids[a].reg);
                ctx->ids[res].reg = t;
                ctx->ids[res].var_type = res_tid;
            }
        } else if (op == SPV_OP_EXT_INST && wc >= 5 && w[2] < SPV_MAX_IDS) {
            uint32_t res_tid = w[1];
            uint32_t res = w[2];
            uint32_t ext_op = w[4];
            if (ext_op == GLSL_STD_CROSS && wc >= 7) {
                spv_reg_t a = ctx->ids[w[5]].reg;
                spv_reg_t b = ctx->ids[w[6]].reg;
                spv_reg_t a_yzx = make_mask_reg(a, 4, 1, 2, 0, 0);
                spv_reg_t b_zxy = make_mask_reg(b, 4, 2, 0, 1, 0);
                spv_reg_t a_zxy = make_mask_reg(a, 4, 2, 0, 1, 0);
                spv_reg_t b_yzx = make_mask_reg(b, 4, 1, 2, 0, 0);
                spv_reg_t t0 = alloc_temp(ctx, 3U);
                spv_reg_t t1 = alloc_temp(ctx, 3U);
                spv_reg_t t = alloc_temp(ctx, 3U);
                spv_reg_t t0m = make_mask_reg(t0, 3, 0, 1, 2, 2);
                spv_reg_t t1m = make_mask_reg(t1, 3, 0, 1, 2, 2);
                spv_reg_t tm = make_mask_reg(t, 3, 0, 1, 2, 2);
                emit_op3(ctx, "MUL", &t0m, &a_yzx, &b_zxy);
                emit_op3(ctx, "MUL", &t1m, &a_zxy, &b_yzx);
                emit_op3(ctx, "SUB", &tm, &t0, &t1);
                ctx->ids[res].reg = t;
                ctx->ids[res].var_type = res_tid;
            } else if (ext_op == GLSL_STD_NORMALIZE && wc >= 6) {
                spv_reg_t a = ctx->ids[w[5]].reg;
                uint32_t rc = type_comps(ctx, res_tid);
                spv_reg_t len2 = alloc_temp(ctx, 1U);
                spv_reg_t len2x = make_mask_reg(len2, 1, 0, 0, 0, 0);
                emit_op3(ctx, (rc == 4U) ? "DP4" : "DP3", &len2x, &a, &a);
                spv_reg_t eps = { SF_IMM, add_imm4(ctx, 0.000001f, 0.000001f, 0.000001f, 0.000001f), 1, {0,0,0,0}, 0, 0, 1 };
                emit_op3(ctx, "MAX", &len2x, &len2x, &eps);
                spv_reg_t inv = alloc_temp(ctx, 1U);
                spv_reg_t invx = make_mask_reg(inv, 1, 0, 0, 0, 0);
                emit_op2(ctx, "RSQ", &invx, &len2x);
                spv_reg_t t = alloc_temp(ctx, rc);
                spv_reg_t dst = (rc == 3U) ? make_mask_reg(t, 3, 0, 1, 2, 2) : t;
                emit_op3(ctx, "MUL", &dst, &a, &invx);
                ctx->ids[res].reg = t;
                ctx->ids[res].var_type = res_tid;
            } else if (ext_op == GLSL_STD_FMAX && wc >= 7) {
                uint32_t rc = type_comps(ctx, res_tid);
                spv_reg_t t = alloc_temp(ctx, rc);
                spv_reg_t dst = (rc == 1U) ? make_mask_reg(t, 1, 0, 0, 0, 0) : t;
                emit_op3(ctx, "MAX", &dst, &ctx->ids[w[5]].reg, &ctx->ids[w[6]].reg);
                ctx->ids[res].reg = t;
                ctx->ids[res].var_type = res_tid;
            } else if (ext_op == GLSL_STD_POW && wc >= 7) {
                /* Safe pow(a, b) = exp2(log2(max(a, 1e-6)) * b) */
                spv_reg_t a = ctx->ids[w[5]].reg;
                spv_reg_t b = ctx->ids[w[6]].reg;
                spv_reg_t eps = { SF_IMM, add_imm4(ctx, 0.000001f, 0.000001f, 0.000001f, 0.000001f), 1, {0,0,0,0}, 0, 0, 1 };
                spv_reg_t t = alloc_temp(ctx, 1U);
                spv_reg_t tx = make_mask_reg(t, 1, 0, 0, 0, 0);
                emit_op3(ctx, "MAX", &tx, &a, &eps);
                emit_op2(ctx, "LG2", &tx, &tx);
                emit_op3(ctx, "MUL", &tx, &tx, &b);
                emit_op2(ctx, "EX2", &tx, &tx);
                ctx->ids[res].reg = t;
                ctx->ids[res].var_type = res_tid;
            }
        } else if (op == SPV_OP_IMAGE_SAMPLE_IMPL && wc >= 5 && w[2] < SPV_MAX_IDS) {
            uint32_t res_tid = w[1];
            uint32_t res = w[2];
            uint32_t samp = w[3];
            uint32_t coord = w[4];
            if (samp < SPV_MAX_IDS && coord < SPV_MAX_IDS) {
                spv_reg_t t = alloc_temp(ctx, 4U);
                sw_putu(&ctx->bw, ctx->insn_no++);
                sw_puts(&ctx->bw, ": TEX ");
                sw_reg_dst(&ctx->bw, &t);
                sw_puts(&ctx->bw, ", ");
                sw_reg_src(&ctx->bw, &ctx->ids[coord].reg);
                sw_puts(&ctx->bw, ", ");
                sw_reg_base(&ctx->bw, &ctx->ids[samp].reg);
                sw_puts(&ctx->bw, ", 2D\n");
                ctx->ids[res].reg = t;
                ctx->ids[res].var_type = res_tid;
            }
        } else if (op == SPV_OP_FUNCTION_CALL && wc >= 4 && w[2] < SPV_MAX_IDS) {
            uint32_t res_tid = w[1];
            uint32_t res = w[2];
            uint32_t callee_id = w[3];
            spv_func_t *fn = find_func(ctx, callee_id);
            if (!fn) { spv_err(ctx, "missing SPIR-V callee"); return; }
            spv_reg_t ret_t = alloc_temp(ctx, type_comps(ctx, res_tid));
            /* Save & bind callee parameter IDs */
            spv_id_t saved_params[4];
            uint32_t np = fn->param_count;
            if (np > 4U) np = 4U;
            for (uint32_t k = 0; k < np && 4U + k < wc; k++) {
                uint32_t pid = fn->param_ids[k];
                uint32_t aid = w[4U + k];
                saved_params[k] = ctx->ids[pid];
                ctx->ids[pid].reg = ctx->ids[aid].reg;
                ctx->ids[pid].var_type = ctx->ids[aid].var_type;
                ctx->ids[pid].sc = ctx->ids[aid].sc;
            }
            emit_func_range(ctx, fn->start_pos, fn->end_pos, &ret_t, depth + 1);
            for (uint32_t k = 0; k < np; k++) {
                ctx->ids[fn->param_ids[k]] = saved_params[k];
            }
            ctx->ids[res].reg = ret_t;
            ctx->ids[res].var_type = res_tid;
        } else if (op == SPV_OP_RETURN_VALUE && wc >= 2 && ret_dst) {
            uint32_t val = w[1];
            if (val < SPV_MAX_IDS) {
                spv_reg_t dst = *ret_dst;
                spv_reg_t src = ctx->ids[val].reg;
                if (dst.comps == 1U) { dst = make_mask_reg(dst, 1, 0, 0, 0, 0); if (src.swiz_len == 0) { src.swiz_len = 1; src.swiz[0] = 0; } }
                else if (dst.comps == 3U) { dst = make_mask_reg(dst, 3, 0, 1, 2, 2); }
                emit_op2(ctx, "MOV", &dst, &src);
            }
        } else if (op == SPV_OP_RETURN) {
            /* handled by final END */
        }
        pos += wc;
    }
    if (in_sel) { emit_op0(ctx, "ENDIF"); }
}

int rbt_spirv_compile_to_tgsi(
    const uint32_t *words,
    size_t word_count,
    char *out_tgsi,
    size_t out_cap,
    rbt_spirv_info_t *out_info,
    char *out_err,
    size_t err_cap)
{
    if (!words || word_count < 6 || !out_tgsi || out_cap < 32) {
        if (out_err && err_cap) rbt_gpu_strcpy_lim(out_err, err_cap, "invalid SPIR-V arguments");
        return -1;
    }
    if (words[0] != SPV_MAGIC) {
        if (out_err && err_cap) rbt_gpu_strcpy_lim(out_err, err_cap, "bad SPIR-V magic");
        return -1;
    }

    static spv_ctx_t s_ctx;
    spv_ctx_t *ctx = &s_ctx;
    rbt_gpu_memset(ctx, 0, sizeof(*ctx));
    ctx->words = words;
    ctx->word_count = word_count;
    ctx->bw.buf = ctx->body;
    ctx->bw.cap = sizeof(ctx->body);
    ctx->body[0] = '\0';

    uint32_t entry_func_id = 0U;

    /* Pass 1: decorations, types, constants, module variables, function boundaries */
    size_t pos = 5;
    int cur_func = -1;
    while (pos < word_count) {
        uint32_t hdr = words[pos];
        uint32_t op = hdr & 0xFFFFU;
        uint32_t wc = hdr >> 16;
        if (wc == 0 || pos + wc > word_count) {
            if (out_err && err_cap) rbt_gpu_strcpy_lim(out_err, err_cap, "truncated SPIR-V instruction");
            return -1;
        }
        const uint32_t *w = &words[pos];

        if (op == SPV_OP_ENTRY_POINT && wc >= 3) {
            ctx->stage = (w[1] == 4U) ? 1 : 0;
            entry_func_id = w[2];
        } else if (op == SPV_OP_DECORATE && wc >= 3 && w[1] < SPV_MAX_IDS) {
            if (w[2] == SPV_DEC_LOCATION && wc >= 4) {
                ctx->ids[w[1]].dec_has_loc = 1;
                ctx->ids[w[1]].dec_loc = w[3];
            } else if (w[2] == SPV_DEC_BUILTIN && wc >= 4) {
                ctx->ids[w[1]].dec_has_builtin = 1;
                ctx->ids[w[1]].dec_builtin = w[3];
            } else if (w[2] == SPV_DEC_BINDING && wc >= 4) {
                ctx->ids[w[1]].dec_loc = w[3];
            }
        } else if (op == SPV_OP_MEMBER_DECORATE && wc >= 4 && w[1] < SPV_MAX_IDS) {
            uint32_t m = w[2];
            if (m < SPV_MAX_MEMBERS) {
                if (w[3] == SPV_DEC_OFFSET && wc >= 5) ctx->ids[w[1]].ty.member_offset[m] = w[4];
                else if (w[3] == SPV_DEC_BUILTIN && wc >= 5) {
                    ctx->ids[w[1]].ty.member_has_builtin[m] = 1;
                    ctx->ids[w[1]].ty.member_builtin[m] = w[4];
                }
            }
        } else if (op == SPV_OP_TYPE_FLOAT && wc >= 3 && w[1] < SPV_MAX_IDS) {
            ctx->ids[w[1]].ty.kind = 1U;
            ctx->ids[w[1]].ty.comps = 1U;
        } else if (op == SPV_OP_TYPE_INT && wc >= 4 && w[1] < SPV_MAX_IDS) {
            ctx->ids[w[1]].ty.kind = 7U;
            ctx->ids[w[1]].ty.comps = 1U;
        } else if (op == SPV_OP_TYPE_BOOL && wc >= 2 && w[1] < SPV_MAX_IDS) {
            ctx->ids[w[1]].ty.kind = 8U;
            ctx->ids[w[1]].ty.comps = 1U;
        } else if (op == SPV_OP_TYPE_VECTOR && wc >= 4 && w[1] < SPV_MAX_IDS) {
            ctx->ids[w[1]].ty.kind = 2U;
            ctx->ids[w[1]].ty.elem_type = w[2];
            ctx->ids[w[1]].ty.comps = w[3];
        } else if (op == SPV_OP_TYPE_MATRIX && wc >= 4 && w[1] < SPV_MAX_IDS) {
            ctx->ids[w[1]].ty.kind = 3U;
            ctx->ids[w[1]].ty.elem_type = w[2];
            ctx->ids[w[1]].ty.comps = w[3];
        } else if (op == SPV_OP_TYPE_POINTER && wc >= 4 && w[1] < SPV_MAX_IDS) {
            ctx->ids[w[1]].ty.kind = 4U;
            ctx->ids[w[1]].ty.sc = w[2];
            ctx->ids[w[1]].ty.elem_type = w[3];
        } else if (op == SPV_OP_TYPE_ARRAY && wc >= 4 && w[1] < SPV_MAX_IDS) {
            ctx->ids[w[1]].ty.kind = 5U;
            ctx->ids[w[1]].ty.elem_type = w[2];
            ctx->ids[w[1]].ty.array_len_id = w[3];
        } else if (op == SPV_OP_TYPE_STRUCT && wc >= 2 && w[1] < SPV_MAX_IDS) {
            ctx->ids[w[1]].ty.kind = 6U;
            uint32_t mc = (uint32_t)(wc - 2U);
            if (mc > SPV_MAX_MEMBERS) mc = SPV_MAX_MEMBERS;
            ctx->ids[w[1]].ty.member_count = mc;
            for (uint32_t m = 0; m < mc; m++) ctx->ids[w[1]].ty.member_types[m] = w[2U + m];
        } else if (op == SPV_OP_TYPE_IMAGE && wc >= 2 && w[1] < SPV_MAX_IDS) {
            ctx->ids[w[1]].ty.kind = 9U;
        } else if (op == SPV_OP_TYPE_SAMPLED_IMAGE && wc >= 3 && w[1] < SPV_MAX_IDS) {
            ctx->ids[w[1]].ty.kind = 10U;
            ctx->ids[w[1]].ty.elem_type = w[2];
        } else if (op == SPV_OP_CONSTANT && wc >= 4 && w[2] < SPV_MAX_IDS) {
            uint32_t tid = w[1];
            uint32_t id = w[2];
            if (tid < SPV_MAX_IDS && ctx->ids[tid].ty.kind == 7U) {
                ctx->ids[id].is_const_i = 1;
                ctx->ids[id].ival = w[3];
            } else {
                union { uint32_t u; float f; } u;
                u.u = w[3];
                ctx->ids[id].is_const_f = 1;
                ctx->ids[id].fval = u.f;
                ctx->ids[id].reg.file = SF_IMM;
                ctx->ids[id].reg.slot = add_imm4(ctx, u.f, u.f, u.f, u.f);
                ctx->ids[id].reg.comps = 1;
            }
        } else if (op == SPV_OP_CONSTANT_COMPOSITE && wc >= 4 && w[2] < SPV_MAX_IDS) {
            uint32_t id = w[2];
            float fv[4] = { 0.0f, 0.0f, 0.0f, 1.0f };
            for (uint32_t c = 0; c < 4U && 3U + c < wc; c++) {
                if (w[3U + c] < SPV_MAX_IDS) fv[c] = ctx->ids[w[3U + c]].fval;
            }
            ctx->ids[id].reg.file = SF_IMM;
            ctx->ids[id].reg.slot = add_imm4(ctx, fv[0], fv[1], fv[2], fv[3]);
            ctx->ids[id].reg.comps = (uint8_t)(wc - 3U);
        } else if (op == SPV_OP_VARIABLE && wc >= 4 && w[2] < SPV_MAX_IDS) {
            uint32_t tid = w[1];
            uint32_t id = w[2];
            uint32_t sc = w[3];
            if (sc != SPV_SC_FUNCTION) {
                uint32_t pt = (tid < SPV_MAX_IDS) ? ctx->ids[tid].ty.elem_type : 0U;
                ctx->ids[id].var_type = tid;
                ctx->ids[id].sc = sc;
                if (sc == SPV_SC_INPUT) {
                    if (ctx->ids[id].dec_has_builtin && ctx->ids[id].dec_builtin == SPV_BUILTIN_VERTEX_INDEX) {
                        ctx->ids[id].reg.file = SF_SV;
                        ctx->ids[id].reg.slot = 0U;
                        ctx->ids[id].reg.comps = 1;
                        ctx->uses_vertex_id = 1;
                    } else {
                        uint32_t loc = ctx->ids[id].dec_has_loc ? ctx->ids[id].dec_loc : ctx->in_count;
                        ctx->ids[id].reg.file = SF_IN;
                        ctx->ids[id].reg.slot = loc;
                        ctx->ids[id].reg.comps = (uint8_t)type_comps(ctx, pt);
                        if (loc + 1U > ctx->in_count) ctx->in_count = loc + 1U;
                        if (ctx->n_in_decl < 16U) ctx->in_locs[ctx->n_in_decl++] = loc;
                    }
                } else if (sc == SPV_SC_OUTPUT) {
                    if (ctx->ids[id].dec_has_builtin && ctx->ids[id].dec_builtin == SPV_BUILTIN_POSITION) {
                        ctx->ids[id].reg.file = SF_OUT;
                        ctx->ids[id].reg.slot = 0U;
                        ctx->ids[id].reg.comps = 4;
                        ctx->has_out_pos = 1;
                    } else if (pt < SPV_MAX_IDS && ctx->ids[pt].ty.kind == 6U) {
                        /* gl_PerVertex output struct */
                        ctx->ids[id].reg.file = SF_OUT;
                        ctx->ids[id].reg.slot = 0U;
                        ctx->ids[id].reg.comps = 4;
                        ctx->has_out_pos = 1;
                    } else if (ctx->stage == 1) {
                        ctx->ids[id].reg.file = SF_OUT;
                        ctx->ids[id].reg.slot = 0U;
                        ctx->ids[id].reg.comps = 4;
                        ctx->has_out_pos = 1;
                    } else {
                        uint32_t loc = ctx->ids[id].dec_has_loc ? ctx->ids[id].dec_loc : ctx->out_gen_count;
                        ctx->ids[id].reg.file = SF_OUT;
                        ctx->ids[id].reg.slot = loc + 1U;
                        ctx->ids[id].reg.comps = (uint8_t)type_comps(ctx, pt);
                        if (loc + 1U > ctx->out_gen_count) ctx->out_gen_count = loc + 1U;
                        if (ctx->n_out_decl < 16U) ctx->out_locs[ctx->n_out_decl++] = loc + 1U;
                    }
                } else if (sc == SPV_SC_UNIFORM_CONST && pt < SPV_MAX_IDS &&
                           (ctx->ids[pt].ty.kind == 10U || ctx->ids[pt].ty.kind == 9U)) {
                    uint32_t slot = ctx->n_samp_decl;
                    ctx->ids[id].reg.file = SF_SAMP;
                    ctx->ids[id].reg.slot = slot;
                    ctx->ids[id].reg.comps = 4;
                    if (ctx->n_samp_decl < 16U) ctx->samp_slots[ctx->n_samp_decl++] = slot;
                } else if (sc == SPV_SC_UNIFORM || sc == SPV_SC_UNIFORM_CONST || sc == SPV_SC_PUSH_CONSTANT) {
                    ctx->ids[id].reg.file = SF_CONST;
                    ctx->ids[id].reg.slot = ctx->const_count;
                    ctx->ids[id].reg.is_mat = (pt < SPV_MAX_IDS && ctx->ids[pt].ty.kind == 3U) ? 1 : 0;
                    ctx->const_count += type_vec4_slots(ctx, pt);
                }
            }
        } else if (op == SPV_OP_FUNCTION && wc >= 5 && ctx->num_funcs < SPV_MAX_FUNCS) {
            cur_func = (int)ctx->num_funcs++;
            ctx->funcs[cur_func].id = w[2];
            ctx->funcs[cur_func].start_pos = pos + wc;
            ctx->funcs[cur_func].end_pos = word_count;
            ctx->funcs[cur_func].param_count = 0U;
        } else if (op == SPV_OP_FUNCTION_PARAM && wc >= 3 && cur_func >= 0) {
            spv_func_t *fn = &ctx->funcs[cur_func];
            if (fn->param_count < 4U) fn->param_ids[fn->param_count++] = w[2];
        } else if (op == SPV_OP_FUNCTION_END && cur_func >= 0) {
            ctx->funcs[cur_func].end_pos = pos;
            cur_func = -1;
        }
        pos += wc;
    }

    /* Pass 2: emit entry point (or flat stream if no OpFunction wrappers exist) */
    if (ctx->num_funcs > 0U) {
        spv_func_t *entry = entry_func_id ? find_func(ctx, entry_func_id) : &ctx->funcs[0];
        if (!entry) entry = &ctx->funcs[0];
        emit_func_range(ctx, entry->start_pos, entry->end_pos, NULL, 0);
    } else {
        emit_func_range(ctx, 5, word_count, NULL, 0);
    }

    if (ctx->err[0] || ctx->bw.err) {
        if (out_err && err_cap) rbt_gpu_strcpy_lim(out_err, err_cap, ctx->err[0] ? ctx->err : "SPIR-V TGSI overflow");
        return -1;
    }

    spv_w_t tw = { out_tgsi, out_cap, 0, 0 };
    sw_puts(&tw, ctx->stage ? "FRAG\n" : "VERT\n");
    for (uint32_t i = 0; i < ctx->n_in_decl; i++) {
        sw_puts(&tw, "DCL IN["); sw_putu(&tw, ctx->in_locs[i]);
        if (ctx->stage) {
            sw_puts(&tw, "], GENERIC["); sw_putu(&tw, ctx->in_locs[i]); sw_puts(&tw, "], PERSPECTIVE\n");
        } else {
            sw_puts(&tw, "]\n");
        }
    }
    if (ctx->has_out_pos || ctx->stage) {
        sw_puts(&tw, ctx->stage ? "DCL OUT[0], COLOR\n" : "DCL OUT[0], POSITION\n");
    }
    if (!ctx->stage) {
        for (uint32_t i = 0; i < ctx->n_out_decl; i++) {
            sw_puts(&tw, "DCL OUT["); sw_putu(&tw, ctx->out_locs[i]);
            sw_puts(&tw, "], GENERIC["); sw_putu(&tw, ctx->out_locs[i] - 1U); sw_puts(&tw, "]\n");
        }
    }
    if (ctx->uses_vertex_id) {
        sw_puts(&tw, "DCL SV[0], VERTEXID\n");
    }
    if (ctx->const_count > 0U) {
        if (ctx->const_count == 1U) sw_puts(&tw, "DCL CONST[0]\n");
        else { sw_puts(&tw, "DCL CONST[0.."); sw_putu(&tw, ctx->const_count - 1U); sw_puts(&tw, "]\n"); }
    }
    for (uint32_t i = 0; i < ctx->n_samp_decl; i++) {
        sw_puts(&tw, "DCL SAMP["); sw_putu(&tw, ctx->samp_slots[i]); sw_puts(&tw, "]\n");
    }
    if (ctx->temp_count > 0U) {
        if (ctx->temp_count == 1U) sw_puts(&tw, "DCL TEMP[0]\n");
        else { sw_puts(&tw, "DCL TEMP[0.."); sw_putu(&tw, ctx->temp_count - 1U); sw_puts(&tw, "]\n"); }
    }
    if (ctx->uses_addr) {
        sw_puts(&tw, "DCL ADDR[0]\n");
    }
    for (uint32_t i = 0; i < ctx->imm_count; i++) {
        sw_puts(&tw, "IMM["); sw_putu(&tw, i); sw_puts(&tw, "] FLT32 {");
        for (int c = 0; c < 4; c++) {
            if (c > 0) sw_puts(&tw, ", ");
            sw_putf(&tw, ctx->imm[i][c]);
        }
        sw_puts(&tw, "}\n");
    }
    sw_puts(&tw, ctx->body);
    sw_putu(&tw, ctx->insn_no);
    sw_puts(&tw, ": END\n");

    if (tw.err) {
        if (out_err && err_cap) rbt_gpu_strcpy_lim(out_err, err_cap, "SPIR-V output overflow");
        return -1;
    }
    if (out_info) {
        out_info->stage = ctx->stage;
        out_info->num_inputs = ctx->in_count;
        out_info->num_outputs = ctx->out_gen_count + (ctx->has_out_pos ? 1U : 0U);
        out_info->num_consts = ctx->const_count;
    }
    return 0;
}
