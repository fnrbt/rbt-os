// One invocation owns its arena, including the returned packed QR matrix.
// Dropping the instance frees the arena. No allocator or WASI host imports.
#include "qrcodegen/qrcodegen.h"

__attribute__((import_module("rbt"), import_name("read")))
extern unsigned read_byte(unsigned offset);
extern unsigned char __heap_base;

static uint8_t *reserve(unsigned *next, unsigned count) {
    unsigned start = *next;
    if (count > UINT32_MAX - start) return NULL;
    unsigned end = start + count;
    unsigned pages = __builtin_wasm_memory_size(0);
    unsigned needed = (end >> 16) + !!(end & 65535);
    if (needed > pages && __builtin_wasm_memory_grow(0, needed - pages) == (size_t)-1)
        return NULL;
    *next = end;
    return (uint8_t *)start;
}

unsigned qr(unsigned length) {
    // Version 10 at medium error correction holds 213 binary bytes.
    if (length > 213) return 0;
    unsigned next = (unsigned)&__heap_base;
    unsigned capacity = qrcodegen_BUFFER_LEN_FOR_VERSION(10);
    uint8_t *data = reserve(&next, capacity);
    uint8_t *matrix = reserve(&next, capacity);
    if (!data || !matrix) return 0;
    for (unsigned i = 0; i < length; i++) data[i] = read_byte(i);
    if (!qrcodegen_encodeBinary(data, length, matrix, qrcodegen_Ecc_MEDIUM,
                                1, 10, qrcodegen_Mask_AUTO, true)) return 0;
    return (unsigned)matrix;
}
