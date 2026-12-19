/// Overlay records as driver files declare them; the host build compiles the generated version
/// (tools/hostbuild/gen) and OverlayTests checks it against rbt's RawOverlay layout rules.
module OverlaySample

// virtio 1.x common configuration (offsets from the spec)
[<Struct; RawOverlay>]
type VirtioCommonCfg = {
    mutable deviceFeatureSelect: int    // 0
    mutable deviceFeature: int          // 4
    mutable driverFeatureSelect: int    // 8
    mutable driverFeature: int          // 12
    mutable msixConfig: int16           // 16
    mutable numQueues: int16            // 18
    mutable deviceStatus: byte          // 20
    mutable configGeneration: byte      // 21
    mutable queueSelect: int16          // 22
    mutable queueSize: int16            // 24
    mutable queueMsixVector: int16      // 26
    mutable queueEnable: int16          // 28
    mutable queueNotifyOff: int16       // 30
    mutable queueDescLo: int            // 32
    mutable queueDescHi: int            // 36
    mutable queueDriverLo: int          // 40
    mutable queueDriverHi: int          // 44
    mutable queueDeviceLo: int          // 48
    mutable queueDeviceHi: int          // 52
}

/// Measured fields, bitfields (shared and split containers), a byte after a container, a read-only field.
[<Struct; RawOverlay>]
type Desc =
    { mutable Addr: DmaAddr          // 0, 8
      mutable Len: int<bytes>        // 8, 4
      [<Bits 4>] mutable Kind: int   // 12 bits 0-3
      [<Bits 1>] mutable Valid: bool // 12 bit 4
      [<Bits 28>] mutable Rest: int  // 16 bits 0-27 (does not fit the open container)
      mutable Tail: byte             // 20
      Owner: KPtr }                  // 24, 8 (get only); size 32

module Inner =
    [<Struct; RawOverlay>]
    type Small = { mutable A: int16; mutable B: byte }   // A 0, B 2; size 3
