#ifndef RBT_SPIRV_TGSI_H
#define RBT_SPIRV_TGSI_H

#include <stddef.h>
#include <stdint.h>

typedef struct rbt_spirv_info {
    int      stage;       /* 0 = vertex, 1 = fragment */
    uint32_t num_inputs;
    uint32_t num_outputs;
    uint32_t num_consts;
} rbt_spirv_info_t;

/* Translate a binary SPIR-V module (magic 0x07230203) into NUL-terminated
 * TGSI text in out_tgsi[0..out_cap).
 * Returns 0 on success, -1 on error (message written to out_err if non-NULL).
 */
int rbt_spirv_compile_to_tgsi(
    const uint32_t *words,
    size_t word_count,
    char *out_tgsi,
    size_t out_cap,
    rbt_spirv_info_t *out_info,
    char *out_err,
    size_t err_cap);

#endif /* RBT_SPIRV_TGSI_H */
