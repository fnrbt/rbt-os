#pragma once
#include <stddef.h>
#include <stdint.h>
#define abs(value) __builtin_abs(value)
#define _In_
#define _In_opt_
#define _Inout_
#define _In_range_(lo, hi)
#define _Out_
#define assert(ok) ((ok) ? (void)0 : __builtin_trap())
#define exit(code) __builtin_trap()
void *memcpy(void *, const void *, size_t);
void *memmove(void *, const void *, size_t);
void *memset(void *, int, size_t);
int printf(const char *, ...);
#include <typedefs.h>
// Keep release diagnostics inside the process; this build has no standard IO.
#undef DPRINT1
#define DPRINT1 DPRINT
// The upstream host diagnostic exits after printing; fail hard without CRT I/O.
#undef UNIMPLEMENTED
#undef UNIMPLEMENTED_ONCE
#define UNIMPLEMENTED __builtin_trap()
#define UNIMPLEMENTED_ONCE __builtin_trap()
