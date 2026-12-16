// IMPLEMENTED (RC.16, os/hw.fs) with final names: reg* (MMIO, int<regoff>), io* (IoPort), pci* on opaque Bdf
// (bdfOf/bdfBus/bdfDev/bdfFn), regWait32 -> opaque int<waitres> (waitMatched/waitTimedOut/waitDeviceGone),
// regFindExtCap, dmaWmb/dmaRmb/cpuRelax, pciCapFind/pciCapFindFrom, pciEnable, pciIntxDisable, hwSetEcam.
// The mmio*/mmioStruct* names below are superseded by reg*/regStruct*. BAR and MSI-X move to os/dev.fs (after
// page.fs): opaque Bar = int<bar> with pciBarOf/barPhys/barBytes/barIsMem/barIsIo/barPort/barPrefetch/barMap/
// barMapMem; msixOn/msixCount/msixSetVector/msixMaskEntry. cpuFeature waits for a cpuid intrinsic with subleaf
// and all four registers (neither prelude has one).
/// hw.fs: register blocks and buses. Drivers name registers; they never add integers to a base.
[<AutoOpen>]
module Hw
// ---- MMIO: either a RawOverlay record over the block (preferred) or named offsets (int<regoff>) ----
val mmioStruct<'T> : MmioBase -> 'T
val mmioStructAt<'T> : MmioBase -> stride: int<regoff> -> index: int -> 'T   // per-port blocks (AHCI 0x80) (V)
val mmioRd8 : MmioBase -> int<regoff> -> int
val mmioRd16 : MmioBase -> int<regoff> -> int
val mmioRd32 : MmioBase -> int<regoff> -> int
val mmioRd64 : MmioBase -> int<regoff> -> int64
val mmioWr8 : MmioBase -> int<regoff> -> int -> unit
val mmioWr16 : MmioBase -> int<regoff> -> int -> unit
val mmioWr32 : MmioBase -> int<regoff> -> int -> unit
val mmioWr64 : MmioBase -> int<regoff> -> int64 -> unit
/// 64-bit register written as two 32-bit halves, low first (NVMe ASQ/ACQ, AHCI PxCLB/PxFB on 32-bit-only buses) (V)
val mmioWr64Halves : MmioBase -> int<regoff> -> int64 -> unit
val mmioWrDma : MmioBase -> int<regoff> -> DmaAddr -> unit        // 64-bit DMA address register
val mmioWrDmaHalves : MmioBase -> int<regoff> -> DmaAddr -> unit
/// DMA address with low flag bits OR'ed in (xHCI ERDP EHB/DESI, CRCR RCS), lo then hi (L)
val mmioWrDmaFlagsHalves : MmioBase -> int<regoff> -> DmaAddr -> lowFlags: int -> unit
val mmioSub : MmioBase -> int<regoff> -> MmioBase                  // sub-block (capability window, doorbell array)
/// xHCI/EHCI-style extended-capability walk inside MMIO (id byte, next-pointer byte in dwords) (L)
val mmioFindExtCap : MmioBase -> first: int<regoff> -> capId: int -> int<regoff>   // 0 = none
type WaitResult = Matched | TimedOut | DeviceGone       // DeviceGone: register read = ones32 (surprise removal) (V)
/// Poll (cpuRelax) until (reg & mask) = value, the deadline passes, or the device is gone
val mmioWait32 : MmioBase -> int<regoff> -> mask: int -> value: int -> Deadline -> WaitResult
val mmioRd64Halves : MmioBase -> int<regoff> -> int64   // lo then hi (V)
// ---- port I/O ----
type IoPort = int<ioport>
val ioRd8 : IoPort -> int<regoff> -> int
val ioRd16 : IoPort -> int<regoff> -> int
val ioRd32 : IoPort -> int<regoff> -> int
val ioWr8 : IoPort -> int<regoff> -> int -> unit
val ioWr16 : IoPort -> int<regoff> -> int -> unit
val ioWr32 : IoPort -> int<regoff> -> int -> unit
// ---- PCI ----
[<Struct>] type Bdf = { Bus: int; Dev: int; Fn: int }
val pciRd8 : Bdf -> int<regoff> -> int
val pciRd16 : Bdf -> int<regoff> -> int
val pciRd32 : Bdf -> int<regoff> -> int
val pciWr16 : Bdf -> int<regoff> -> int -> unit
val pciWr32 : Bdf -> int<regoff> -> int -> unit
val pciFindCap : Bdf -> capId: int -> int<regoff>                 // 0 if absent
val pciFindCapFrom : Bdf -> capId: int -> after: int<regoff> -> int<regoff>   // repeated ids (virtio vendor caps) (V)
val pciEnable : Bdf -> mem: bool -> io: bool -> busMaster: bool -> unit
val pciIntxDisable : Bdf -> unit
// Device discovery: pci_enum.fs (V; ported into the layer by RB8) implements and is part of the layer API.
// Drivers never carry bus/dev/fn ints. -1 = not found.
val pciFindClass : cls: int -> sub: int -> progIf: int -> nth: int -> int   // V6 form (main); progIf -1 = any
val pciFindId : vendor: int -> device: int -> nth: int -> int
val pciEntBdf : entry: int -> Bdf
val pciRescan : unit -> unit
val BarNone : int                                        // named kinds (int keeps Bar NoAlloc-friendly)
val BarMem : int
val BarIo : int
[<Struct>] type Bar = { Kind: int; Base: PAddr; Size: int64<bytes>; Port: IoPort; Prefetch: bool }
/// Reads the size cached by pci_enum at enumeration (sizing writes all-ones with decode off, once); 64-bit pairs handled.
val pciBar : Bdf -> index: int -> Bar
val barMap : Bar -> MmioBase                             // UC mapping for registers
val barMapMem : Bar -> KPtr                              // WB mapping for shared RAM (ivshmem) (E; RC.29)
// Map rule (RC.29, main): a map call never returns other attributes than requested. Present PTEs are
// rewritten, large pages with other caching are split, this CPU is flushed; with APs up a changed present
// mapping needs the all-CPU TLB shootdown (Z: vector + ack counter + stubs ISR; data, no closure) or it panics.
// ---- ordering and spin hints (V) ----
val dmaWmb : unit -> unit                               // stores visible to the device before a doorbell/idx publish
val dmaRmb : unit -> unit                               // before reading device-written completions
val cpuRelax : unit -> unit                             // pause in poll loops
// ---- CPU features (replaces driver CPUID stub pages) ----
val cpuFeature : leaf: int -> sub: int -> reg: int -> bit: int -> bool
// ---- caching attributes (page.fs implements) (J2) ----
val mapWc : PAddr -> int64<bytes> -> KPtr               // write-combining mapping (PAT on every CPU): after v1, not yet scheduled
// ---- interrupts ----
val msixEnable : Bdf -> bool                            // all entries masked, function mask cleared; false if no cap
val msixCount : Bdf -> int
val msixProgram : Bdf -> entry: int -> vector: int<vector> -> apicId: int -> unit   // implemented as dev.fs msixSetVector
val msixMask : Bdf -> entry: int -> bool -> unit
val msiProgram : Bdf -> vector: int<vector> -> apicId: int -> bool    // false if no MSI cap
// apicId, not a cpu index: dev.fs precedes rt.fs, which owns the cpu-index -> APIC-id map (RB8.vec).
// Callers holding a cpu index map it with rt's cpuApicId first.
val vectorAlloc : unit -> int<vector>
val lapicEoi : unit -> unit
val lapicBase : MmioBase                                  // (T)
val ioapicRoute : int<irq> -> int<vector> -> cpu: int -> unit

// Console UART, named once (RB3.9). base.fs putc and the panic path both use these; no other file
// knows the port or the LSR layout. panicPut* are [<NoAlloc>], lock-free and polled: safe in a fault,
// including one taken inside putc while it holds the line lock.
val uartConsole : IoPort
val uartTxReady : unit -> bool
val panicPutByte : int -> unit
val panicPutHex : int64 -> unit
