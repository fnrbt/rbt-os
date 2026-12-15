---
name: syscall-stub-clobbers
description: The fsc OS SYSCALL stub clobbers more registers than C inline asm typically declares — must list r10 and rdx in addition to the usual rcx/r11
metadata: 
  node_type: memory
  type: project
  originSessionId: fccd300b-b63d-4aa3-92de-e6ad6a3693bc
---

# SYSCALL stub clobbers in fsc OS

The current SYSCALL handler stub in `os/usermode.fs:umBuildSyscallStub` (~line 195) clobbers:

- **`rcx`** — set by SYSCALL hardware to user RIP (architectural)
- **`r11`** — set by SYSCALL hardware to user RFLAGS (architectural)
- **`r10`** — scratch in the stub (used to load slot addresses for the demo recording)
- **`rdx[15:0]`** — `mov dx, 0x3F8` for the UART OUT. Note: only the low 16 bits are clobbered, but C inline asm has to list `rdx` as a whole.

**How to apply:** any C inline-asm SYSCALL wrapper must include all four in the clobber list:

```c
__asm__ volatile("syscall"
                 : "+r"(rax)
                 : "r"(rdi)
                 : "rcx", "r11", "r10", "rdx", "memory");
```

Symptom of missing `rdx`: after the first SYSCALL, RDX has 0x3F8 in its low 16 bits. If the C compiler keeps a pointer or offset in RDX across the syscall, the next memory access reads from a wrong address. Concretely: I saw `shared[1]` (where `shared` was held in RDX) return zero instead of the byte at offset 1, because the disp8 effective address went to `0x80_0001_03F9` instead of `0x80_0001_0001`.

**Better long-term fix:** make the SYSCALL stub save/restore the registers it clobbers (push/pop r10, rdx around the body). Then SYS V callers don't need extra clobbers. But the stub is hand-assembled raw bytes; growing it is mildly painful. Until then, the clobber-list approach is fine.

**Watch for the same pattern when adding new SYSCALLs.** Anything the stub touches needs to either be saved or declared clobbered.
