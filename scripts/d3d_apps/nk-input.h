/* Included after the Nuklear implementation, before nuklear_d3d9.h.
 *
 * NK_ZERO_VERTICES=1: nk_convert leaves alignment gaps and unwritten vertex
 * bytes uninitialised, so vertex uploads vary with heap contents. Zero the
 * empty vertex buffer, and any growth of it, before Nuklear writes to it.
 * Geometry, draws and all other allocations are untouched. */
#ifndef NK_INPUT_H
#define NK_INPUT_H

#if defined(NK_ZERO_VERTICES) && NK_ZERO_VERTICES == 1

/* nk_buffer_realloc copies the old contents over this, then frees the old block. */
static void *nk_input_zero_alloc(nk_handle unused, void *old, nk_size size)
{
    void *ptr = nk_malloc(unused, old, size);
    if (ptr) memset(ptr, 0, size);
    return ptr;
}

/* `vertices` must be fresh from nk_buffer_init_default. */
static nk_flags nk_input_convert(struct nk_context *ctx, struct nk_buffer *cmds,
    struct nk_buffer *vertices, struct nk_buffer *elements,
    const struct nk_convert_config *config)
{
    if (vertices && vertices->type == NK_BUFFER_DYNAMIC && !vertices->allocated) {
        if (vertices->memory.ptr)
            memset(vertices->memory.ptr, 0, vertices->memory.size);
        vertices->pool.alloc = nk_input_zero_alloc;
    }
    return nk_convert(ctx, cmds, vertices, elements, config);
}
#define nk_convert nk_input_convert

#endif /* NK_ZERO_VERTICES */

#ifdef NK_AUDIT_INPUTS
#include "nk-audit.h"
#endif

#endif /* NK_INPUT_H */
