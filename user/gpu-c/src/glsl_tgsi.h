#ifndef RBT_GLSL_TGSI_H
#define RBT_GLSL_TGSI_H

#include <stddef.h>
#include <stdint.h>

#define RBT_GLSL_MAX_SYMS 16
#define RBT_GLSL_NAME_MAX 48

typedef struct rbt_glsl_sym {
    char     name[RBT_GLSL_NAME_MAX];
    uint32_t slot;      /* IN/OUT/CONST/SAMP base index */
    uint32_t comps;     /* 1=float, 2=vec2, 3=vec3, 4=vec4, 16=mat4 */
} rbt_glsl_sym_t;

typedef struct rbt_glsl_program_info {
    int            is_fragment;
    uint32_t       num_inputs;
    uint32_t       num_outputs;
    uint32_t       num_consts; /* in vec4 slots */
    uint32_t       num_samplers;
    rbt_glsl_sym_t inputs[RBT_GLSL_MAX_SYMS];
    rbt_glsl_sym_t outputs[RBT_GLSL_MAX_SYMS];
    rbt_glsl_sym_t uniforms[RBT_GLSL_MAX_SYMS];
    rbt_glsl_sym_t samplers[RBT_GLSL_MAX_SYMS];
} rbt_glsl_program_info_t;

/* Compile GLSL ES vertex (is_fragment=0) or fragment (is_fragment=1) source
 * into NUL-terminated TGSI text in out_tgsi[0..out_cap).
 * Returns 0 on success, -1 on error (message written to out_err if non-NULL).
 */
int rbt_glsl_compile_to_tgsi(
    const char *src,
    int is_fragment,
    char *out_tgsi,
    size_t out_cap,
    rbt_glsl_program_info_t *out_info,
    char *out_err,
    size_t err_cap);

#endif /* RBT_GLSL_TGSI_H */
