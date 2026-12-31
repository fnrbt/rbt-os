module UsbEpPipe

open Wire

// Scoped USB endpoint capability minted by xhci-hw for one (slot, dci).
// A worker holding this pipe can ONLY submit transfers to that single endpoint
// and cannot name or access any other USB slot, DCI, or DMA address.
[<Protocol>]
type Submit =
    | [<WireId(1)>] BulkIn  of seq: int * offset: int * length: int * data: SharedBuffer
    | [<WireId(2)>] BulkOut of seq: int * offset: int * length: int * zlp: bool * data: SharedBuffer
    | [<WireId(3)>] IntrIn  of seq: int * offset: int * length: int * data: SharedBuffer
    | [<WireId(4)>] IsoIn   of seq: int * packets: int * stride: int * data: SharedBuffer
    | [<WireId(5)>] IsoOut  of seq: int * packets: int * stride: int * data: SharedBuffer
    | [<WireId(6)>] StopEp

[<Protocol>]
type Complete =
    | [<WireId(1)>] Done      of seq: int * status: int * actualBytes: int
    | [<WireId(2)>] IsoDone   of seq: int * status: int * metaBuf: SharedBuffer
    | [<WireId(3)>] EpStopped of status: int
    | [<WireId(4)>] EpGone
