#ifndef RBT_COMPAT_STDIO_H
#define RBT_COMPAT_STDIO_H
static inline int rbt_noop_printf(const char *fmt, ...) { (void)fmt; return 0; }
#define printf rbt_noop_printf
#endif
