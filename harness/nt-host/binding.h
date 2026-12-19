#pragma once
#include <ffi.h>
#include <stdint.h>

/* The upstream lists are the source of both ordinal and stack extent. */
#define SVC_(name, n) Nt##name##_id,
enum service_id {
#include <sysfuncs.h>
    nt_end,
    gui_base_minus_one = 0xfff,
#include <w32ksvc64.h>
    gui_end
};
#undef SVC_

#define SVC_(name, n) uint64_t name[(n) ? (n) : 1];
union arguments {
#include <sysfuncs.h>
#include <w32ksvc64.h>
};
#undef SVC_

enum { capacity = sizeof(union arguments) / sizeof(uint64_t) };
typedef void (*entry)(void);
struct service {
    unsigned count;
    entry target;
};
struct endpoint {
    int fd; /* negative for in-domain dispatch */
    const struct service *nt, *gui;
};
struct binding {
    ffi_cif abi;
    ffi_type *types[capacity];
    ffi_closure *closure;
    void *code;
    const struct endpoint *endpoint;
    unsigned id;
};

void install_fault_boundary(void *guard);
struct recovery *switch_recovery(struct recovery *next);
struct endpoint local_endpoint(void);
void serve(int fd, const struct endpoint *executive);
void bind_service(struct binding *, const struct endpoint *, unsigned id);
void unbind_service(struct binding *);
