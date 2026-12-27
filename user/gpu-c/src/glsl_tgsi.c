#include "glsl_tgsi.h"
#include "rbt_virgl_proto.h"

typedef struct tgsi_writer {
    char  *buf;
    size_t cap;
    size_t len;
    int    err;
} tgsi_writer_t;

static void tw_putc(tgsi_writer_t *w, char c) {
    if (w->len + 1 >= w->cap) { w->err = 1; return; }
    w->buf[w->len++] = c;
    w->buf[w->len] = '\0';
}

static void tw_puts(tgsi_writer_t *w, const char *s) {
    while (*s) tw_putc(w, *s++);
}

static void tw_putu(tgsi_writer_t *w, uint32_t v) {
    char tmp[16];
    int n = 0;
    if (v == 0) { tw_putc(w, '0'); return; }
    while (v > 0 && n < 16) { tmp[n++] = (char)('0' + (v % 10U)); v /= 10U; }
    while (n > 0) tw_putc(w, tmp[--n]);
}

static void tw_putf(tgsi_writer_t *w, float f) {
    if (f < 0.0f) { tw_putc(w, '-'); f = -f; }
    uint32_t ip = (uint32_t)f;
    float frac = f - (float)ip;
    uint32_t fp = (uint32_t)(frac * 10000.0f + 0.5f);
    if (fp >= 10000U) { ip++; fp -= 10000U; }
    tw_putu(w, ip);
    tw_putc(w, '.');
    tw_putc(w, (char)('0' + (fp / 1000U) % 10U));
    tw_putc(w, (char)('0' + (fp / 100U) % 10U));
    tw_putc(w, (char)('0' + (fp / 10U) % 10U));
    tw_putc(w, (char)('0' + fp % 10U));
}

static int is_space(char c) {
    return c == ' ' || c == '\t' || c == '\r' || c == '\n';
}

static int is_ident_start(char c) {
    return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_';
}

static int is_ident_char(char c) {
    return is_ident_start(c) || (c >= '0' && c <= '9');
}

static int is_digit(char c) {
    return c >= '0' && c <= '9';
}

typedef enum {
    TOK_EOF = 0, TOK_IDENT, TOK_NUM,
    TOK_LPAREN, TOK_RPAREN, TOK_LBRACE, TOK_RBRACE,
    TOK_SEMI, TOK_COMMA, TOK_DOT, TOK_EQ,
    TOK_PLUS, TOK_MINUS, TOK_STAR, TOK_SLASH,
    TOK_OTHER
} tok_kind_t;

typedef struct glsl_lex {
    const char *p;
    tok_kind_t  kind;
    char        text[64];
    float       fval;
} glsl_lex_t;

static void lex_skip_ws(glsl_lex_t *lx) {
    for (;;) {
        while (is_space(*lx->p)) lx->p++;
        if (lx->p[0] == '/' && lx->p[1] == '/') {
            while (*lx->p && *lx->p != '\n') lx->p++;
        } else if (lx->p[0] == '/' && lx->p[1] == '*') {
            lx->p += 2;
            while (*lx->p && !(lx->p[0] == '*' && lx->p[1] == '/')) lx->p++;
            if (*lx->p) lx->p += 2;
        } else if (lx->p[0] == '#') {
            while (*lx->p && *lx->p != '\n') lx->p++;
        } else {
            break;
        }
    }
}

static void lex_next(glsl_lex_t *lx) {
    lex_skip_ws(lx);
    char c = *lx->p;
    if (c == '\0') { lx->kind = TOK_EOF; lx->text[0] = '\0'; return; }
    if (is_ident_start(c)) {
        size_t n = 0;
        while (is_ident_char(*lx->p) && n + 1 < sizeof(lx->text)) lx->text[n++] = *lx->p++;
        while (is_ident_char(*lx->p)) lx->p++;
        lx->text[n] = '\0';
        lx->kind = TOK_IDENT;
        return;
    }
    if (is_digit(c) || (c == '.' && is_digit(lx->p[1]))) {
        float val = 0.0f;
        while (is_digit(*lx->p)) { val = val * 10.0f + (float)(*lx->p - '0'); lx->p++; }
        if (*lx->p == '.') {
            lx->p++;
            float scale = 0.1f;
            while (is_digit(*lx->p)) { val += (float)(*lx->p - '0') * scale; scale *= 0.1f; lx->p++; }
        }
        if (*lx->p == 'f' || *lx->p == 'F') lx->p++;
        lx->fval = val;
        lx->kind = TOK_NUM;
        return;
    }
    lx->p++;
    lx->text[0] = c; lx->text[1] = '\0';
    switch (c) {
        case '(': lx->kind = TOK_LPAREN; break;
        case ')': lx->kind = TOK_RPAREN; break;
        case '{': lx->kind = TOK_LBRACE; break;
        case '}': lx->kind = TOK_RBRACE; break;
        case ';': lx->kind = TOK_SEMI; break;
        case ',': lx->kind = TOK_COMMA; break;
        case '.': lx->kind = TOK_DOT; break;
        case '=': lx->kind = TOK_EQ; break;
        case '+': lx->kind = TOK_PLUS; break;
        case '-': lx->kind = TOK_MINUS; break;
        case '*': lx->kind = TOK_STAR; break;
        case '/': lx->kind = TOK_SLASH; break;
        default:  lx->kind = TOK_OTHER; break;
    }
}

static uint32_t type_comps(const char *t) {
    if (rbt_gpu_streq(t, "float")) return 1U;
    if (rbt_gpu_streq(t, "vec2")) return 2U;
    if (rbt_gpu_streq(t, "vec3")) return 3U;
    if (rbt_gpu_streq(t, "vec4")) return 4U;
    if (rbt_gpu_streq(t, "mat4")) return 16U;
    if (rbt_gpu_streq(t, "sampler2D")) return 100U;
    return 0U;
}

typedef enum { REG_NONE = 0, REG_IN, REG_OUT, REG_CONST, REG_TEMP, REG_IMM, REG_SAMP } reg_file_t;

typedef struct reg_ref {
    reg_file_t file;
    uint32_t   idx;
    uint32_t   comps; /* 16 means mat4 occupying [idx..idx+3] */
    char       swiz[8];
} reg_ref_t;

typedef struct glsl_ctx {
    rbt_glsl_program_info_t info;
    uint32_t next_in;
    uint32_t next_out;
    uint32_t next_const;
    uint32_t next_samp;
    uint32_t next_temp;
    uint32_t num_imm;
    float    imm[24][4];
    rbt_glsl_sym_t locals[RBT_GLSL_MAX_SYMS];
    uint32_t num_locals;
    uint32_t insn_no;
    char     body[8192];
    tgsi_writer_t bw;
    char     err[128];
} glsl_ctx_t;

static void ctx_err(glsl_ctx_t *ctx, const char *msg) {
    if (!ctx->err[0]) rbt_gpu_strcpy_lim(ctx->err, sizeof(ctx->err), msg);
}

static uint32_t add_imm(glsl_ctx_t *ctx, float x, float y, float z, float w) {
    for (uint32_t i = 0; i < ctx->num_imm; i++) {
        if (ctx->imm[i][0] == x && ctx->imm[i][1] == y && ctx->imm[i][2] == z && ctx->imm[i][3] == w)
            return i;
    }
    if (ctx->num_imm >= 24U) { ctx_err(ctx, "too many immediate constants"); return 0U; }
    uint32_t id = ctx->num_imm++;
    ctx->imm[id][0] = x; ctx->imm[id][1] = y; ctx->imm[id][2] = z; ctx->imm[id][3] = w;
    return id;
}

static void tw_reg_base(tgsi_writer_t *w, const reg_ref_t *r) {
    switch (r->file) {
        case REG_IN:    tw_puts(w, "IN["); break;
        case REG_OUT:   tw_puts(w, "OUT["); break;
        case REG_CONST: tw_puts(w, "CONST["); break;
        case REG_TEMP:  tw_puts(w, "TEMP["); break;
        case REG_IMM:   tw_puts(w, "IMM["); break;
        case REG_SAMP:  tw_puts(w, "SAMP["); break;
        default:        tw_puts(w, "TEMP["); break;
    }
    tw_putu(w, r->idx);
    tw_putc(w, ']');
}

/* Destination writemask: .x, .y, .z, .w, .xy, .xyz, .xyzw */
static void tw_reg_dst(tgsi_writer_t *w, const reg_ref_t *r) {
    tw_reg_base(w, r);
    if (r->swiz[0]) {
        tw_putc(w, '.');
        for (int i = 0; r->swiz[i] && i < 4; i++) {
            char c = r->swiz[i];
            if (c == 'r') c = 'x';
            else if (c == 'g') c = 'y';
            else if (c == 'b') c = 'z';
            else if (c == 'a') c = 'w';
            tw_putc(w, c);
        }
    }
}

/* Source swizzle: expand 1/2/3-char swizzles to valid 4-char TGSI swizzles. */
static void tw_reg_src(tgsi_writer_t *w, const reg_ref_t *r) {
    tw_reg_base(w, r);
    if (r->swiz[0]) {
        char s[4] = { 'x', 'x', 'x', 'x' };
        int n = 0;
        while (r->swiz[n] && n < 4) {
            char c = r->swiz[n];
            if (c == 'r') c = 'x';
            else if (c == 'g') c = 'y';
            else if (c == 'b') c = 'z';
            else if (c == 'a') c = 'w';
            s[n++] = c;
        }
        tw_putc(w, '.');
        if (n == 1) {
            tw_putc(w, s[0]); tw_putc(w, s[0]); tw_putc(w, s[0]); tw_putc(w, s[0]);
        } else if (n == 2) {
            tw_putc(w, s[0]); tw_putc(w, s[1]); tw_putc(w, s[0]); tw_putc(w, s[1]);
        } else if (n == 3) {
            tw_putc(w, s[0]); tw_putc(w, s[1]); tw_putc(w, s[2]); tw_putc(w, s[2]);
        } else {
            tw_putc(w, s[0]); tw_putc(w, s[1]); tw_putc(w, s[2]); tw_putc(w, s[3]);
        }
    }
}

static void emit_op2(glsl_ctx_t *ctx, const char *op, const reg_ref_t *dst, const reg_ref_t *a) {
    tw_putu(&ctx->bw, ctx->insn_no++);
    tw_puts(&ctx->bw, ": ");
    tw_puts(&ctx->bw, op);
    tw_putc(&ctx->bw, ' ');
    tw_reg_dst(&ctx->bw, dst);
    tw_puts(&ctx->bw, ", ");
    tw_reg_src(&ctx->bw, a);
    tw_putc(&ctx->bw, '\n');
}

static void emit_op3(glsl_ctx_t *ctx, const char *op, const reg_ref_t *dst, const reg_ref_t *a, const reg_ref_t *b) {
    tw_putu(&ctx->bw, ctx->insn_no++);
    tw_puts(&ctx->bw, ": ");
    tw_puts(&ctx->bw, op);
    tw_putc(&ctx->bw, ' ');
    tw_reg_dst(&ctx->bw, dst);
    tw_puts(&ctx->bw, ", ");
    tw_reg_src(&ctx->bw, a);
    tw_puts(&ctx->bw, ", ");
    tw_reg_src(&ctx->bw, b);
    tw_putc(&ctx->bw, '\n');
}

static int find_sym(const rbt_glsl_sym_t *arr, uint32_t count, const char *name, rbt_glsl_sym_t *out) {
    for (uint32_t i = 0; i < count; i++) {
        if (rbt_gpu_streq(arr[i].name, name)) { *out = arr[i]; return 1; }
    }
    return 0;
}

static reg_ref_t resolve_name(glsl_ctx_t *ctx, const char *name) {
    reg_ref_t r;
    rbt_gpu_memset(&r, 0, sizeof(r));
    rbt_glsl_sym_t sym;
    if (!ctx->info.is_fragment && rbt_gpu_streq(name, "gl_Position")) {
        r.file = REG_OUT; r.idx = 0U; r.comps = 4U; return r;
    }
    if (ctx->info.is_fragment && rbt_gpu_streq(name, "gl_FragColor")) {
        r.file = REG_OUT; r.idx = 0U; r.comps = 4U; return r;
    }
    if (find_sym(ctx->info.inputs, ctx->info.num_inputs, name, &sym)) {
        r.file = REG_IN; r.idx = sym.slot; r.comps = sym.comps; return r;
    }
    if (find_sym(ctx->info.outputs, ctx->info.num_outputs, name, &sym)) {
        r.file = REG_OUT; r.idx = sym.slot; r.comps = sym.comps; return r;
    }
    if (find_sym(ctx->info.uniforms, ctx->info.num_consts, name, &sym)) {
        r.file = REG_CONST; r.idx = sym.slot; r.comps = sym.comps; return r;
    }
    if (find_sym(ctx->info.samplers, ctx->info.num_samplers, name, &sym)) {
        r.file = REG_SAMP; r.idx = sym.slot; r.comps = 4U; return r;
    }
    if (find_sym(ctx->locals, ctx->num_locals, name, &sym)) {
        r.file = REG_TEMP; r.idx = sym.slot; r.comps = sym.comps; return r;
    }
    ctx_err(ctx, "undeclared identifier in GLSL");
    return r;
}

static reg_ref_t alloc_temp(glsl_ctx_t *ctx, uint32_t comps) {
    reg_ref_t r;
    rbt_gpu_memset(&r, 0, sizeof(r));
    if (ctx->next_temp >= 32U) { ctx_err(ctx, "too many temps"); return r; }
    r.file = REG_TEMP; r.idx = ctx->next_temp++; r.comps = comps;
    return r;
}

static reg_ref_t parse_expr(glsl_ctx_t *ctx, glsl_lex_t *lx);

static reg_ref_t parse_primary(glsl_ctx_t *ctx, glsl_lex_t *lx) {
    reg_ref_t r;
    rbt_gpu_memset(&r, 0, sizeof(r));
    if (lx->kind == TOK_MINUS) {
        lex_next(lx);
        if (lx->kind == TOK_NUM) {
            float v = -lx->fval;
            lex_next(lx);
            r.file = REG_IMM; r.idx = add_imm(ctx, v, v, v, v); r.comps = 4U;
            return r;
        }
        reg_ref_t inner = parse_primary(ctx, lx);
        reg_ref_t zero = { REG_IMM, add_imm(ctx, 0.0f, 0.0f, 0.0f, 0.0f), 4U, "" };
        reg_ref_t t = alloc_temp(ctx, 4U);
        emit_op3(ctx, "SUB", &t, &zero, &inner);
        return t;
    }
    if (lx->kind == TOK_NUM) {
        float v = lx->fval;
        lex_next(lx);
        r.file = REG_IMM; r.idx = add_imm(ctx, v, v, v, v); r.comps = 4U;
        return r;
    }
    if (lx->kind == TOK_LPAREN) {
        lex_next(lx);
        r = parse_expr(ctx, lx);
        if (lx->kind != TOK_RPAREN) { ctx_err(ctx, "expected ')'"); return r; }
        lex_next(lx);
        return r;
    }
    if (lx->kind == TOK_IDENT) {
        char name[64];
        rbt_gpu_strcpy_lim(name, sizeof(name), lx->text);
        lex_next(lx);
        if (lx->kind == TOK_LPAREN) {
            lex_next(lx);
            if (rbt_gpu_streq(name, "vec4") || rbt_gpu_streq(name, "vec3") || rbt_gpu_streq(name, "vec2")) {
                uint32_t target_comps = (name[3] == '4') ? 4U : (name[3] == '3') ? 3U : 2U;
                reg_ref_t args[4];
                int n = 0;
                float fvals[4] = { 0.0f, 0.0f, 0.0f, 1.0f };
                int all_imm = 1;
                while (lx->kind != TOK_RPAREN && lx->kind != TOK_EOF && n < 4) {
                    if (lx->kind == TOK_NUM) {
                        fvals[n] = lx->fval;
                        args[n].file = REG_IMM;
                        args[n].idx = add_imm(ctx, lx->fval, lx->fval, lx->fval, lx->fval);
                        args[n].comps = 1U;
                        args[n].swiz[0] = 'x'; args[n].swiz[1] = '\0';
                        lex_next(lx);
                    } else if (lx->kind == TOK_MINUS) {
                        lex_next(lx);
                        if (lx->kind == TOK_NUM) {
                            fvals[n] = -lx->fval;
                            args[n].file = REG_IMM;
                            args[n].idx = add_imm(ctx, fvals[n], fvals[n], fvals[n], fvals[n]);
                            args[n].comps = 1U;
                            args[n].swiz[0] = 'x'; args[n].swiz[1] = '\0';
                            lex_next(lx);
                        } else {
                            all_imm = 0;
                            args[n] = parse_primary(ctx, lx);
                        }
                    } else {
                        all_imm = 0;
                        args[n] = parse_expr(ctx, lx);
                    }
                    n++;
                    if (lx->kind == TOK_COMMA) lex_next(lx);
                }
                if (lx->kind == TOK_RPAREN) lex_next(lx);
                if (all_imm && n == 4) {
                    r.file = REG_IMM; r.idx = add_imm(ctx, fvals[0], fvals[1], fvals[2], fvals[3]); r.comps = 4U;
                    return r;
                }
                if (all_imm && n == 3 && target_comps == 3U) {
                    r.file = REG_IMM; r.idx = add_imm(ctx, fvals[0], fvals[1], fvals[2], 0.0f); r.comps = 3U;
                    return r;
                }
                /* Single-argument broadcast or narrowing cast: vec3(vec4) or vec3(float) */
                if (n == 1) {
                    reg_ref_t t = alloc_temp(ctx, target_comps);
                    if (args[0].comps >= target_comps) {
                        reg_ref_t dst = t;
                        if (target_comps == 3U) { dst.swiz[0] = 'x'; dst.swiz[1] = 'y'; dst.swiz[2] = 'z'; dst.swiz[3] = '\0'; }
                        else if (target_comps == 2U) { dst.swiz[0] = 'x'; dst.swiz[1] = 'y'; dst.swiz[2] = '\0'; }
                        emit_op2(ctx, "MOV", &dst, &args[0]);
                    } else {
                        reg_ref_t src = args[0];
                        if (!src.swiz[0]) { src.swiz[0] = 'x'; src.swiz[1] = '\0'; }
                        emit_op2(ctx, "MOV", &t, &src);
                    }
                    r = t;
                    if (lx->kind == TOK_DOT) {
                        lex_next(lx);
                        if (lx->kind == TOK_IDENT) {
                            rbt_gpu_strcpy_lim(r.swiz, sizeof(r.swiz), lx->text);
                            r.comps = (uint32_t)rbt_gpu_strlen(r.swiz);
                            lex_next(lx);
                        }
                    }
                    return r;
                }
                reg_ref_t t = alloc_temp(ctx, target_comps);
                static const char chans[4] = { 'x', 'y', 'z', 'w' };
                uint32_t cpos = 0U;
                for (int i = 0; i < n && cpos < target_comps; i++) {
                    if (args[i].comps == 3U && cpos == 0U && target_comps >= 3U) {
                        reg_ref_t dst = t;
                        dst.swiz[0] = 'x'; dst.swiz[1] = 'y'; dst.swiz[2] = 'z'; dst.swiz[3] = '\0';
                        emit_op2(ctx, "MOV", &dst, &args[i]);
                        cpos = 3U;
                    } else if (args[i].comps == 2U && cpos == 0U && target_comps >= 2U) {
                        reg_ref_t dst = t;
                        dst.swiz[0] = 'x'; dst.swiz[1] = 'y'; dst.swiz[2] = '\0';
                        emit_op2(ctx, "MOV", &dst, &args[i]);
                        cpos = 2U;
                    } else {
                        reg_ref_t dst = t;
                        dst.swiz[0] = chans[cpos]; dst.swiz[1] = '\0';
                        reg_ref_t src = args[i];
                        if (!src.swiz[0]) { src.swiz[0] = chans[0]; src.swiz[1] = '\0'; }
                        emit_op2(ctx, "MOV", &dst, &src);
                        cpos++;
                    }
                }
                r = t;
                if (lx->kind == TOK_DOT) {
                    lex_next(lx);
                    if (lx->kind == TOK_IDENT) {
                        rbt_gpu_strcpy_lim(r.swiz, sizeof(r.swiz), lx->text);
                        r.comps = (uint32_t)rbt_gpu_strlen(r.swiz);
                        lex_next(lx);
                    }
                }
                return r;
            }
            if (rbt_gpu_streq(name, "normalize")) {
                reg_ref_t a = parse_expr(ctx, lx);
                if (lx->kind == TOK_RPAREN) lex_next(lx);
                reg_ref_t len2 = alloc_temp(ctx, 1U);
                reg_ref_t len2x = len2; len2x.swiz[0] = 'x'; len2x.swiz[1] = '\0';
                emit_op3(ctx, (a.comps == 4U) ? "DP4" : "DP3", &len2x, &a, &a);
                reg_ref_t eps = { REG_IMM, add_imm(ctx, 0.0001f, 0.0001f, 0.0001f, 0.0001f), 1U, "x" };
                emit_op3(ctx, "MAX", &len2x, &len2x, &eps);
                reg_ref_t inv = alloc_temp(ctx, 1U);
                reg_ref_t invx = inv; invx.swiz[0] = 'x'; invx.swiz[1] = '\0';
                emit_op2(ctx, "RSQ", &invx, &len2x);
                reg_ref_t t = alloc_temp(ctx, a.comps ? a.comps : 3U);
                reg_ref_t dst = t;
                if (t.comps == 3U) { dst.swiz[0] = 'x'; dst.swiz[1] = 'y'; dst.swiz[2] = 'z'; dst.swiz[3] = '\0'; }
                emit_op3(ctx, "MUL", &dst, &a, &invx);
                return t;
            }
            if (rbt_gpu_streq(name, "dot")) {
                reg_ref_t a = parse_expr(ctx, lx);
                if (lx->kind == TOK_COMMA) lex_next(lx);
                reg_ref_t b = parse_expr(ctx, lx);
                if (lx->kind == TOK_RPAREN) lex_next(lx);
                reg_ref_t t = alloc_temp(ctx, 1U);
                emit_op3(ctx, (a.comps == 3U || b.comps == 3U) ? "DP3" : "DP4", &t, &a, &b);
                return t;
            }
            if (rbt_gpu_streq(name, "max")) {
                reg_ref_t a = parse_expr(ctx, lx);
                if (lx->kind == TOK_COMMA) lex_next(lx);
                reg_ref_t b = parse_expr(ctx, lx);
                if (lx->kind == TOK_RPAREN) lex_next(lx);
                uint32_t oc = (a.comps >= b.comps) ? a.comps : b.comps;
                if (a.comps == 1U && oc > 1U && !a.swiz[0]) { a.swiz[0] = 'x'; a.swiz[1] = '\0'; }
                if (b.comps == 1U && oc > 1U && !b.swiz[0]) { b.swiz[0] = 'x'; b.swiz[1] = '\0'; }
                reg_ref_t t = alloc_temp(ctx, oc ? oc : 4U);
                emit_op3(ctx, "MAX", &t, &a, &b);
                return t;
            }
            if (rbt_gpu_streq(name, "texture2D")) {
                reg_ref_t s = parse_expr(ctx, lx);
                if (lx->kind == TOK_COMMA) lex_next(lx);
                reg_ref_t uv = parse_expr(ctx, lx);
                if (lx->kind == TOK_RPAREN) lex_next(lx);
                reg_ref_t t = alloc_temp(ctx, 4U);
                tw_putu(&ctx->bw, ctx->insn_no++);
                tw_puts(&ctx->bw, ": TEX ");
                tw_reg_dst(&ctx->bw, &t);
                tw_puts(&ctx->bw, ", ");
                tw_reg_src(&ctx->bw, &uv);
                tw_puts(&ctx->bw, ", ");
                tw_reg_base(&ctx->bw, &s);
                tw_puts(&ctx->bw, ", 2D\n");
                return t;
            }
            ctx_err(ctx, "unsupported GLSL function");
            return r;
        }
        r = resolve_name(ctx, name);
        if (lx->kind == TOK_DOT) {
            lex_next(lx);
            if (lx->kind == TOK_IDENT) {
                rbt_gpu_strcpy_lim(r.swiz, sizeof(r.swiz), lx->text);
                r.comps = (uint32_t)rbt_gpu_strlen(r.swiz);
                lex_next(lx);
            }
        }
        return r;
    }
    ctx_err(ctx, "unexpected token in GLSL expression");
    return r;
}

static reg_ref_t parse_mul(glsl_ctx_t *ctx, glsl_lex_t *lx) {
    reg_ref_t left = parse_primary(ctx, lx);
    while (lx->kind == TOK_STAR || lx->kind == TOK_SLASH) {
        tok_kind_t op = lx->kind;
        lex_next(lx);
        reg_ref_t right = parse_primary(ctx, lx);
        if (op == TOK_STAR && left.comps == 16U) {
            reg_ref_t t = alloc_temp(ctx, 4U);
            /* mat4 * vec4 -> 4 DP4 rows */
            static const char chans[4] = { 'x', 'y', 'z', 'w' };
            for (uint32_t row = 0; row < 4U; row++) {
                reg_ref_t dst = t;
                dst.swiz[0] = chans[row]; dst.swiz[1] = '\0';
                reg_ref_t mrow = left;
                mrow.idx = left.idx + row; mrow.comps = 4U; mrow.swiz[0] = '\0';
                emit_op3(ctx, "DP4", &dst, &mrow, &right);
            }
            left = t;
        } else {
            uint32_t oc = (left.comps >= right.comps) ? left.comps : right.comps;
            if (oc == 0U || oc > 4U) oc = 4U;
            if (left.comps == 1U && oc > 1U && !left.swiz[0]) { left.swiz[0] = 'x'; left.swiz[1] = '\0'; }
            if (right.comps == 1U && oc > 1U && !right.swiz[0]) { right.swiz[0] = 'x'; right.swiz[1] = '\0'; }
            reg_ref_t t = alloc_temp(ctx, oc);
            if (op == TOK_STAR) {
                emit_op3(ctx, "MUL", &t, &left, &right);
            } else {
                reg_ref_t rcp = alloc_temp(ctx, oc);
                emit_op2(ctx, "RCP", &rcp, &right);
                emit_op3(ctx, "MUL", &t, &left, &rcp);
            }
            left = t;
        }
    }
    return left;
}

static reg_ref_t parse_expr(glsl_ctx_t *ctx, glsl_lex_t *lx) {
    reg_ref_t left = parse_mul(ctx, lx);
    while (lx->kind == TOK_PLUS || lx->kind == TOK_MINUS) {
        tok_kind_t op = lx->kind;
        lex_next(lx);
        reg_ref_t right = parse_mul(ctx, lx);
        uint32_t oc = (left.comps >= right.comps) ? left.comps : right.comps;
        if (oc == 0U || oc > 4U) oc = 4U;
        if (left.comps == 1U && oc > 1U && !left.swiz[0]) { left.swiz[0] = 'x'; left.swiz[1] = '\0'; }
        if (right.comps == 1U && oc > 1U && !right.swiz[0]) { right.swiz[0] = 'x'; right.swiz[1] = '\0'; }
        reg_ref_t t = alloc_temp(ctx, oc);
        emit_op3(ctx, (op == TOK_PLUS) ? "ADD" : "SUB", &t, &left, &right);
        left = t;
    }
    return left;
}

static void add_decl(glsl_ctx_t *ctx, const char *qual, const char *type_name, const char *name) {
    uint32_t comps = type_comps(type_name);
    if (comps == 0U) { ctx_err(ctx, "unsupported GLSL type"); return; }
    if (rbt_gpu_streq(qual, "attribute") || rbt_gpu_streq(qual, "in")) {
        if (ctx->info.num_inputs >= RBT_GLSL_MAX_SYMS) { ctx_err(ctx, "too many inputs"); return; }
        rbt_glsl_sym_t *s = &ctx->info.inputs[ctx->info.num_inputs++];
        rbt_gpu_strcpy_lim(s->name, sizeof(s->name), name);
        s->slot = ctx->next_in++; s->comps = comps;
    } else if (rbt_gpu_streq(qual, "varying") || rbt_gpu_streq(qual, "out")) {
        if (!ctx->info.is_fragment) {
            if (ctx->info.num_outputs >= RBT_GLSL_MAX_SYMS) { ctx_err(ctx, "too many outputs"); return; }
            rbt_glsl_sym_t *s = &ctx->info.outputs[ctx->info.num_outputs++];
            rbt_gpu_strcpy_lim(s->name, sizeof(s->name), name);
            s->slot = ctx->next_out++; s->comps = comps;
        } else {
            if (ctx->info.num_inputs >= RBT_GLSL_MAX_SYMS) { ctx_err(ctx, "too many varyings"); return; }
            rbt_glsl_sym_t *s = &ctx->info.inputs[ctx->info.num_inputs++];
            rbt_gpu_strcpy_lim(s->name, sizeof(s->name), name);
            s->slot = ctx->next_in++; s->comps = comps;
        }
    } else if (rbt_gpu_streq(qual, "uniform")) {
        if (comps == 100U) {
            if (ctx->info.num_samplers >= RBT_GLSL_MAX_SYMS) { ctx_err(ctx, "too many samplers"); return; }
            rbt_glsl_sym_t *s = &ctx->info.samplers[ctx->info.num_samplers++];
            rbt_gpu_strcpy_lim(s->name, sizeof(s->name), name);
            s->slot = ctx->next_samp++; s->comps = 4U;
        } else {
            uint32_t slots = (comps == 16U) ? 4U : 1U;
            if (ctx->info.num_consts >= RBT_GLSL_MAX_SYMS) { ctx_err(ctx, "too many uniforms"); return; }
            rbt_glsl_sym_t *s = &ctx->info.uniforms[ctx->info.num_consts++];
            rbt_gpu_strcpy_lim(s->name, sizeof(s->name), name);
            s->slot = ctx->next_const; s->comps = comps;
            ctx->next_const += slots;
        }
    }
}

int rbt_glsl_compile_to_tgsi(
    const char *src,
    int is_fragment,
    char *out_tgsi,
    size_t out_cap,
    rbt_glsl_program_info_t *out_info,
    char *out_err,
    size_t err_cap)
{
    if (!src || !out_tgsi || out_cap < 32) {
        if (out_err && err_cap) rbt_gpu_strcpy_lim(out_err, err_cap, "invalid arguments");
        return -1;
    }
    glsl_ctx_t ctx;
    rbt_gpu_memset(&ctx, 0, sizeof(ctx));
    ctx.info.is_fragment = is_fragment ? 1 : 0;
    ctx.next_out = 1U; /* OUT[0] reserved for POSITION (VS) or COLOR (FS) */
    ctx.bw.buf = ctx.body;
    ctx.bw.cap = sizeof(ctx.body);
    ctx.body[0] = '\0';

    glsl_lex_t lx;
    rbt_gpu_memset(&lx, 0, sizeof(lx));
    lx.p = src;
    lex_next(&lx);

    while (lx.kind != TOK_EOF && !ctx.err[0]) {
        if (lx.kind == TOK_IDENT && rbt_gpu_streq(lx.text, "precision")) {
            while (lx.kind != TOK_SEMI && lx.kind != TOK_EOF) lex_next(&lx);
            if (lx.kind == TOK_SEMI) lex_next(&lx);
        } else if (lx.kind == TOK_IDENT &&
                   (rbt_gpu_streq(lx.text, "attribute") || rbt_gpu_streq(lx.text, "varying") ||
                    rbt_gpu_streq(lx.text, "uniform") || rbt_gpu_streq(lx.text, "in") ||
                    rbt_gpu_streq(lx.text, "out"))) {
            char qual[32], type_name[32], name[RBT_GLSL_NAME_MAX];
            rbt_gpu_strcpy_lim(qual, sizeof(qual), lx.text);
            lex_next(&lx);
            if (lx.kind == TOK_IDENT && (rbt_gpu_streq(lx.text, "lowp") || rbt_gpu_streq(lx.text, "mediump") || rbt_gpu_streq(lx.text, "highp")))
                lex_next(&lx);
            if (lx.kind != TOK_IDENT) { ctx_err(&ctx, "expected type after qualifier"); break; }
            rbt_gpu_strcpy_lim(type_name, sizeof(type_name), lx.text);
            lex_next(&lx);
            if (lx.kind != TOK_IDENT) { ctx_err(&ctx, "expected identifier in decl"); break; }
            rbt_gpu_strcpy_lim(name, sizeof(name), lx.text);
            lex_next(&lx);
            add_decl(&ctx, qual, type_name, name);
            if (lx.kind == TOK_SEMI) lex_next(&lx);
        } else if (lx.kind == TOK_IDENT && rbt_gpu_streq(lx.text, "void")) {
            lex_next(&lx);
            if (lx.kind != TOK_IDENT || !rbt_gpu_streq(lx.text, "main")) { ctx_err(&ctx, "expected main()"); break; }
            lex_next(&lx);
            if (lx.kind == TOK_LPAREN) lex_next(&lx);
            if (lx.kind == TOK_IDENT && rbt_gpu_streq(lx.text, "void")) lex_next(&lx);
            if (lx.kind == TOK_RPAREN) lex_next(&lx);
            if (lx.kind != TOK_LBRACE) { ctx_err(&ctx, "expected '{'"); break; }
            lex_next(&lx);
            while (lx.kind != TOK_RBRACE && lx.kind != TOK_EOF && !ctx.err[0]) {
                if (lx.kind == TOK_IDENT && type_comps(lx.text) > 0U && type_comps(lx.text) <= 16U) {
                    uint32_t comps = type_comps(lx.text);
                    lex_next(&lx);
                    char vname[RBT_GLSL_NAME_MAX];
                    rbt_gpu_strcpy_lim(vname, sizeof(vname), lx.text);
                    lex_next(&lx);
                    reg_ref_t dst = alloc_temp(&ctx, comps);
                    if (ctx.num_locals < RBT_GLSL_MAX_SYMS) {
                        rbt_glsl_sym_t *ls = &ctx.locals[ctx.num_locals++];
                        rbt_gpu_strcpy_lim(ls->name, sizeof(ls->name), vname);
                        ls->slot = dst.idx; ls->comps = comps;
                    }
                    if (lx.kind == TOK_EQ) {
                        lex_next(&lx);
                        reg_ref_t rhs = parse_expr(&ctx, &lx);
                        emit_op2(&ctx, "MOV", &dst, &rhs);
                    }
                    if (lx.kind == TOK_SEMI) lex_next(&lx);
                } else if (lx.kind == TOK_IDENT) {
                    char lhs_name[64];
                    rbt_gpu_strcpy_lim(lhs_name, sizeof(lhs_name), lx.text);
                    lex_next(&lx);
                    reg_ref_t dst = resolve_name(&ctx, lhs_name);
                    if (lx.kind == TOK_DOT) {
                        lex_next(&lx);
                        if (lx.kind == TOK_IDENT) { rbt_gpu_strcpy_lim(dst.swiz, sizeof(dst.swiz), lx.text); lex_next(&lx); }
                    }
                    if (lx.kind != TOK_EQ) { ctx_err(&ctx, "expected '=' in assignment"); break; }
                    lex_next(&lx);
                    reg_ref_t rhs = parse_expr(&ctx, &lx);
                    emit_op2(&ctx, "MOV", &dst, &rhs);
                    if (lx.kind == TOK_SEMI) lex_next(&lx);
                } else {
                    lex_next(&lx);
                }
            }
            if (lx.kind == TOK_RBRACE) lex_next(&lx);
        } else {
            lex_next(&lx);
        }
    }

    if (ctx.err[0] || ctx.bw.err) {
        if (out_err && err_cap) rbt_gpu_strcpy_lim(out_err, err_cap, ctx.err[0] ? ctx.err : "TGSI buffer overflow");
        return -1;
    }

    tgsi_writer_t tw = { out_tgsi, out_cap, 0, 0 };
    tw_puts(&tw, is_fragment ? "FRAG\n" : "VERT\n");
    for (uint32_t i = 0; i < ctx.info.num_inputs; i++) {
        tw_puts(&tw, "DCL IN["); tw_putu(&tw, ctx.info.inputs[i].slot);
        if (is_fragment) {
            tw_puts(&tw, "], GENERIC["); tw_putu(&tw, ctx.info.inputs[i].slot); tw_puts(&tw, "], PERSPECTIVE\n");
        } else {
            tw_puts(&tw, "]\n");
        }
    }
    tw_puts(&tw, is_fragment ? "DCL OUT[0], COLOR\n" : "DCL OUT[0], POSITION\n");
    if (!is_fragment) {
        for (uint32_t i = 0; i < ctx.info.num_outputs; i++) {
            tw_puts(&tw, "DCL OUT["); tw_putu(&tw, ctx.info.outputs[i].slot);
            tw_puts(&tw, "], GENERIC["); tw_putu(&tw, ctx.info.outputs[i].slot - 1U); tw_puts(&tw, "]\n");
        }
    }
    if (ctx.next_const > 0U) {
        if (ctx.next_const == 1U) {
            tw_puts(&tw, "DCL CONST[0]\n");
        } else {
            tw_puts(&tw, "DCL CONST[0.."); tw_putu(&tw, ctx.next_const - 1U); tw_puts(&tw, "]\n");
        }
    }
    for (uint32_t i = 0; i < ctx.info.num_samplers; i++) {
        tw_puts(&tw, "DCL SAMP["); tw_putu(&tw, ctx.info.samplers[i].slot); tw_puts(&tw, "]\n");
    }
    if (ctx.next_temp > 0U) {
        if (ctx.next_temp == 1U) {
            tw_puts(&tw, "DCL TEMP[0]\n");
        } else {
            tw_puts(&tw, "DCL TEMP[0.."); tw_putu(&tw, ctx.next_temp - 1U); tw_puts(&tw, "]\n");
        }
    }
    for (uint32_t i = 0; i < ctx.num_imm; i++) {
        tw_puts(&tw, "IMM["); tw_putu(&tw, i); tw_puts(&tw, "] FLT32 {");
        for (int c = 0; c < 4; c++) {
            if (c > 0) tw_puts(&tw, ", ");
            tw_putf(&tw, ctx.imm[i][c]);
        }
        tw_puts(&tw, "}\n");
    }
    tw_puts(&tw, ctx.body);
    tw_putu(&tw, ctx.insn_no);
    tw_puts(&tw, ": END\n");

    if (tw.err) {
        if (out_err && err_cap) rbt_gpu_strcpy_lim(out_err, err_cap, "output buffer too small");
        return -1;
    }
    if (out_info) *out_info = ctx.info;
    return 0;
}
