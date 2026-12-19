/// What the model needs from its host (QEMU's fsc-pci-model, or a test bench).
namespace FakeAmd

type IAmdHost =
    /// Bus-master DMA (guest-physical).  false = failed (e.g. bus mastering off).
    abstract DmaRead : addr: uint64 * buf: byte[] * off: int * len: int -> bool
    abstract DmaWrite : addr: uint64 * buf: byte[] * off: int * len: int -> bool
    /// MSI/MSI-X message `vector` (INTx pulse when neither is enabled).
    abstract RaiseVector : vector: int -> unit
    /// FSC_IRQ_*: 0 INTx, 1 MSI, 2 MSI-X.
    abstract IrqMode : unit -> int
    abstract SetIntx : level: bool -> unit
    /// level: 0 info, 1 warn, 2 error.
    abstract Log : level: int * msg: string -> unit
