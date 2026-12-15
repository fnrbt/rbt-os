module Gpu.IntelEmu

// Intel Gen12 software emulator.
//
// Models per-thread state: up to 128 GRFs of 32 bytes each, ARF (a0, acc,
// flag), exec mask, control flow stack. The emulator decodes raw Gen12
// instructions so it can be driven from Mesa-compiled SPIR-V or our own
// emitter output.

let placeholder () : unit = ()
