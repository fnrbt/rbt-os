/// PICA (MTL Type-C/AUX front end, 0x16FE50..0x16FE5C): track G1 owns this
/// module.  Stub from B's MTL descriptor set so the AUX path can call into
/// it before G1's implementation lands.
module FakeGpu.Pica

/// An AUX transaction on Type-C port `tc` (0-based) completed.
let auxDone (g: Gpu) (tc: int) = ignore g; ignore tc
