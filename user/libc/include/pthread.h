/* Standard POSIX <pthread.h> facade routing to bound rbt_pal_backend_t,
 * rbt_posix_tls_table_t, and rbt_posix_sig_ctx_t.
 *
 * Follows POSIX pthread error convention: returns 0 on success or positive
 * errno value on failure (EACCES when the required capability context is
 * unbound).
 */
#ifndef RBT_LIBC_POSIX_PTHREAD_H
#define RBT_LIBC_POSIX_PTHREAD_H

#include "../rbt_posix_global.h"

#include <stddef.h>
#include <stdint.h>

typedef rbt_posix_thread_t pthread_t;
typedef rbt_posix_mutex_t  pthread_mutex_t;
typedef rbt_posix_cond_t   pthread_cond_t;
typedef rbt_posix_once_t   pthread_once_t;
typedef rbt_posix_key_t    pthread_key_t;

typedef struct pthread_attr {
    void  *stack_addr;
    size_t stack_size;
} pthread_attr_t;

typedef struct pthread_mutexattr {
    int type;
} pthread_mutexattr_t;

typedef struct pthread_condattr {
    int unused;
} pthread_condattr_t;

#define PTHREAD_MUTEX_INITIALIZER RBT_POSIX_MUTEX_INITIALIZER
#define PTHREAD_COND_INITIALIZER  RBT_POSIX_COND_INITIALIZER
#define PTHREAD_ONCE_INIT         RBT_POSIX_ONCE_INITIALIZER

/* POSIX start_routine (void *(*)(void *)) cannot be invoked through
 * rbt_pal_thread_entry_t (void (*)(uint64_t)) without a trampoline slot;
 * fail closed with EACCES if unbound or ENOSYS otherwise. Callers creating
 * shared-CR3 threads should use rbt_posix_pthread_create() directly.
 */
static inline int pthread_create(pthread_t *thread, const pthread_attr_t *attr,
                                 void *(*start_routine)(void *), void *arg) {
    (void)thread;
    (void)attr;
    (void)start_routine;
    (void)arg;
    const rbt_pal_backend_t *pal = rbt_posix_get_pal_backend();
    if (pal == NULL) {
        return EACCES;
    }
    return ENOSYS;
}

static inline _Noreturn void pthread_exit(void *retval) {
    const rbt_pal_backend_t *pal = rbt_posix_get_pal_backend();
    if (pal != NULL) {
        rbt_posix_pthread_exit(pal, (int64_t)(intptr_t)retval);
    }
    __builtin_trap();
}

static inline int pthread_mutex_init(pthread_mutex_t *mutex,
                                     const pthread_mutexattr_t *attr) {
    (void)attr;
    return rbt_posix_mutex_init(mutex);
}

static inline int pthread_mutex_destroy(pthread_mutex_t *mutex) {
    return rbt_posix_mutex_destroy(mutex);
}

static inline int pthread_mutex_lock(pthread_mutex_t *mutex) {
    const rbt_pal_backend_t *pal = rbt_posix_get_pal_backend();
    if (pal == NULL) {
        return EACCES;
    }
    return rbt_posix_mutex_lock(pal, mutex);
}

static inline int pthread_mutex_trylock(pthread_mutex_t *mutex) {
    return rbt_posix_mutex_trylock(mutex);
}

static inline int pthread_mutex_unlock(pthread_mutex_t *mutex) {
    const rbt_pal_backend_t *pal = rbt_posix_get_pal_backend();
    if (pal == NULL) {
        return EACCES;
    }
    return rbt_posix_mutex_unlock(pal, mutex);
}

static inline int pthread_cond_init(pthread_cond_t *cond,
                                    const pthread_condattr_t *attr) {
    (void)attr;
    return rbt_posix_cond_init(cond);
}

static inline int pthread_cond_destroy(pthread_cond_t *cond) {
    return rbt_posix_cond_destroy(cond);
}

static inline int pthread_cond_wait(pthread_cond_t *cond,
                                    pthread_mutex_t *mutex) {
    const rbt_pal_backend_t *pal = rbt_posix_get_pal_backend();
    if (pal == NULL) {
        return EACCES;
    }
    return rbt_posix_cond_wait(pal, cond, mutex);
}

static inline int pthread_cond_signal(pthread_cond_t *cond) {
    const rbt_pal_backend_t *pal = rbt_posix_get_pal_backend();
    if (pal == NULL) {
        return EACCES;
    }
    return rbt_posix_cond_signal(pal, cond);
}

static inline int pthread_cond_broadcast(pthread_cond_t *cond) {
    const rbt_pal_backend_t *pal = rbt_posix_get_pal_backend();
    if (pal == NULL) {
        return EACCES;
    }
    return rbt_posix_cond_broadcast(pal, cond);
}

static inline int pthread_once(pthread_once_t *once_control,
                               void (*init_routine)(void)) {
    const rbt_pal_backend_t *pal = rbt_posix_get_pal_backend();
    if (pal == NULL) {
        return EACCES;
    }
    return rbt_posix_once(pal, once_control, init_routine);
}

static inline int pthread_key_create(pthread_key_t *key,
                                     void (*destructor)(void *)) {
    rbt_posix_tls_table_t *table = rbt_posix_get_tls_table();
    if (table == NULL) {
        return EACCES;
    }
    return rbt_posix_key_create(table, key, destructor);
}

static inline int pthread_key_delete(pthread_key_t key) {
    rbt_posix_tls_table_t *table = rbt_posix_get_tls_table();
    if (table == NULL) {
        return EACCES;
    }
    return rbt_posix_key_delete(table, key);
}

static inline void *pthread_getspecific(pthread_key_t key) {
    const rbt_pal_backend_t *pal = rbt_posix_get_pal_backend();
    rbt_posix_tls_table_t *table = rbt_posix_get_tls_table();
    if (pal == NULL || table == NULL) {
        return NULL;
    }
    return rbt_posix_getspecific(pal, table, key);
}

static inline int pthread_setspecific(pthread_key_t key, const void *value) {
    const rbt_pal_backend_t *pal = rbt_posix_get_pal_backend();
    rbt_posix_tls_table_t *table = rbt_posix_get_tls_table();
    if (pal == NULL || table == NULL) {
        return EACCES;
    }
    return rbt_posix_setspecific(pal, table, key, value);
}

static inline int pthread_kill(pthread_t thread, int sig) {
    rbt_posix_sig_ctx_t *ctx = rbt_posix_get_sig_ctx();
    if (ctx == NULL) {
        return EACCES;
    }
    int rc = rbt_posix_sig_thread_kill(ctx, thread.tid, sig);
    return rc < 0 ? -rc : 0;
}

#endif /* RBT_LIBC_POSIX_PTHREAD_H */
