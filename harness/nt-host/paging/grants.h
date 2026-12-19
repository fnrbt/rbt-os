#ifndef PAGING_GRANTS_H
#define PAGING_GRANTS_H

struct Root;

void *__attribute__((sysv_abi)) grant_base(struct Root *root);
int __attribute__((sysv_abi)) grant_map(struct Root *root, unsigned slot,
                                      unsigned long long pfn, unsigned rights);
int __attribute__((sysv_abi)) grant_drop(struct Root *root, unsigned slot, unsigned count);
void __attribute__((sysv_abi)) grant_flush(struct Root *root);
void __attribute__((sysv_abi)) expect_access(void *ptr, int write, int accessible);
void __attribute__((sysv_abi, noreturn)) grant_fail(const char *reason);

#endif
