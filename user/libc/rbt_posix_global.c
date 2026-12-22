/* Explicit per-process capability context bindings for the POSIX facade.
 *
 * All bindings start as NULL (zero ambient authority, fail-closed).
 */
#include "rbt_posix_global.h"

#include <stdatomic.h>

static _Atomic(rbt_posix_ctx_t *)         g_rbt_process_ctx;
static _Atomic(rbt_posix_net_ctx_t *)     g_rbt_net_ctx;
static _Atomic(rbt_posix_sig_ctx_t *)     g_rbt_sig_ctx;
static _Atomic(rbt_dl_ctx_t *)            g_rbt_dl_ctx;
static _Atomic(const rbt_pal_backend_t *) g_rbt_pal_backend;
static _Atomic(rbt_posix_tls_table_t *)   g_rbt_tls_table;
static _Atomic(const char *)              g_rbt_dl_unbound_err;

void rbt_posix_set_process_ctx(rbt_posix_ctx_t *ctx) {
    atomic_store_explicit(&g_rbt_process_ctx, ctx, memory_order_release);
}

rbt_posix_ctx_t *rbt_posix_get_process_ctx(void) {
    return atomic_load_explicit(&g_rbt_process_ctx, memory_order_acquire);
}

void rbt_posix_set_net_ctx(rbt_posix_net_ctx_t *ctx) {
    atomic_store_explicit(&g_rbt_net_ctx, ctx, memory_order_release);
}

rbt_posix_net_ctx_t *rbt_posix_get_net_ctx(void) {
    return atomic_load_explicit(&g_rbt_net_ctx, memory_order_acquire);
}

void rbt_posix_set_sig_ctx(rbt_posix_sig_ctx_t *ctx) {
    atomic_store_explicit(&g_rbt_sig_ctx, ctx, memory_order_release);
}

rbt_posix_sig_ctx_t *rbt_posix_get_sig_ctx(void) {
    return atomic_load_explicit(&g_rbt_sig_ctx, memory_order_acquire);
}

void rbt_posix_set_dl_ctx(rbt_dl_ctx_t *ctx) {
    atomic_store_explicit(&g_rbt_dl_ctx, ctx, memory_order_release);
}

rbt_dl_ctx_t *rbt_posix_get_dl_ctx(void) {
    return atomic_load_explicit(&g_rbt_dl_ctx, memory_order_acquire);
}

void rbt_posix_set_pal_backend(const rbt_pal_backend_t *pal) {
    atomic_store_explicit(&g_rbt_pal_backend, pal, memory_order_release);
}

const rbt_pal_backend_t *rbt_posix_get_pal_backend(void) {
    return atomic_load_explicit(&g_rbt_pal_backend, memory_order_acquire);
}

void rbt_posix_set_tls_table(rbt_posix_tls_table_t *table) {
    atomic_store_explicit(&g_rbt_tls_table, table, memory_order_release);
}

rbt_posix_tls_table_t *rbt_posix_get_tls_table(void) {
    return atomic_load_explicit(&g_rbt_tls_table, memory_order_acquire);
}

void rbt_posix_dl_set_unbound_error(const char *msg) {
    atomic_store_explicit(&g_rbt_dl_unbound_err, msg, memory_order_release);
}

const char *rbt_posix_dl_take_unbound_error(void) {
    return atomic_exchange_explicit(&g_rbt_dl_unbound_err, NULL, memory_order_acq_rel);
}

void rbt_posix_sig_err_sentinel(int signo) {
    (void)signo;
}

void rbt_posix_global_reset(void) {
    atomic_store_explicit(&g_rbt_process_ctx, NULL, memory_order_release);
    atomic_store_explicit(&g_rbt_net_ctx, NULL, memory_order_release);
    atomic_store_explicit(&g_rbt_sig_ctx, NULL, memory_order_release);
    atomic_store_explicit(&g_rbt_dl_ctx, NULL, memory_order_release);
    atomic_store_explicit(&g_rbt_pal_backend, NULL, memory_order_release);
    atomic_store_explicit(&g_rbt_tls_table, NULL, memory_order_release);
    atomic_store_explicit(&g_rbt_dl_unbound_err, NULL, memory_order_release);
}
