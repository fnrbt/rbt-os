namespace FakeGpu
type IDmaMemory =
    /// Read guest IOVA range into buf[off..off+len). false if not fully mapped.
    abstract Read  : iova:uint64 * buf:byte[] * off:int * len:int -> bool
    abstract Write : iova:uint64 * buf:byte[] * off:int * len:int -> bool
type IIrqSink =
    /// Thread-safe. Fire MSI vector `vector` (frontend may fall back to INTx).
    abstract Raise : vector:int -> unit
type BarInfo = { Index: int; Size: uint64; Is64: bool; Prefetchable: bool }
type IPciDeviceModel =
    abstract VendorId : uint16
    abstract DeviceId : uint16
    abstract ClassCode : uint32            // 24-bit class/subclass/progif
    abstract Bars : BarInfo list
    /// Vendor-area config reads (frontend owns std header, BARs, MSI cap). None => frontend default (0).
    abstract ConfigRead  : off:int * len:int -> uint32 option
    /// Notified for every config write (after frontend applies its own handling).
    abstract ConfigWrite : off:int * len:int * value:uint32 -> unit
    abstract BarRead  : bar:int * off:uint64 * buf:byte[] * bufOff:int * len:int -> unit
    abstract BarWrite : bar:int * off:uint64 * buf:byte[] * bufOff:int * len:int -> unit
    /// Called once before Start, and the model keeps these.
    abstract Attach : dma:IDmaMemory * irq:IIrqSink -> unit
    /// DMA mappings added/removed (iova, size, added).
    abstract DmaMapChanged : iova:uint64 * size:uint64 * added:bool -> unit
    abstract Start : unit -> unit
    abstract Stop  : unit -> unit
    abstract Passed : bool
