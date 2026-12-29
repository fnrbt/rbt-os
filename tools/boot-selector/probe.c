/* Freestanding EFI payload for test_ovmf.py. It reports which slot booted
 * through QEMU's isa-debug-exit device: value 1 exits QEMU with status 3,
 * value 2 with status 5. */

#if !defined(PROBE_EXIT) || (PROBE_EXIT != 1 && PROBE_EXIT != 2)
#error "PROBE_EXIT must be 1 (slot A) or 2 (slot B)"
#endif

#define DEBUG_EXIT_PORT 0xf4

static const unsigned int exit_value = PROBE_EXIT;

/* An absolute pointer forces a base relocation. Loading the value through it
 * means the right status is only reported if the loader applied relocations. */
static const unsigned int *const volatile exit_pointer = &exit_value;

unsigned long long efi_main(void *image, void *system_table)
{
    (void)image;
    (void)system_table;

    __asm__ volatile("outl %0, %1"
                     :
                     : "a"(*exit_pointer), "Nd"((unsigned short)DEBUG_EXIT_PORT));
    for (;;)
        __asm__ volatile("cli; hlt");
}
