[<AutoOpen>]
module HvViommuDma

// The virtual remapping compartment is part of the VM's kernel DMA object.
// Only the holder-bound data views can enter the lookup path, with a fixed
// PCI requester ID. Only the IOMMU control view can change the translation
// table. Guest requests never contain or receive a host address.
let viommuSlot = 7
let private endpointCount = 6
let viommuCompartment (vm: KPtr) = kAdd vm 0x9000<bytes>

let viommuIovaLast = 0xFFFFFFFFFFFFL
let viommuDomainLast = 65535
let viommuPageMask = 4096L
let viommuPageOffset = viommuPageMask - 1L

let private mapPages = 32
let private mapSize = 32<bytes>
let private mapCapacity = mapPages * 4096<bytes> / mapSize
let private mapsOffset = 8<bytes>
let private countOffset = 16<bytes>
let private endpointsOffset = 20<bytes>
let private ramOffset = 24<bytes>
let private wakeOffset slot = 72<bytes> + slot * 4<bytes>
let private domainsOffset = 40<bytes>
let private faultHead = 64<bytes>
let private faultCount = 68<bytes>
let private faultsOffset = 128<bytes>
let private faultCapacity = 64
let viommuFaultSize = 24<bytes>
let viommuFaultWake = 1

let viommuOk = 0
let viommuUnsupported = 2
let viommuInvalid = 4
let viommuRangeError = 5
let viommuNoEntry = 6
let viommuNoMemory = 8

let viommuSetWake (c: KPtr) slot ring = kWr32 c (wakeOffset slot) ring
let viommuDmaLock (c: KPtr) = spinLockK c
let viommuDmaUnlock (c: KPtr) = spinUnlockK c
let viommuEnabled (vm: KPtr) = not (kIsNull (kRdPtr (viommuCompartment vm) mapsOffset))

let private getDomain (c: KPtr) (slot: int) = kRd32 c (domainsOffset + slot * 4<bytes>)
let private setDomain (c: KPtr) (slot: int) (domain: int) = kWr32 c (domainsOffset + slot * 4<bytes>) domain

let viommuReset (c: KPtr) =
    viommuDmaLock c
    kWr32 c countOffset 0
    kWr32 c faultHead 0
    kWr32 c faultCount 0
    let mutable slot = 0
    while slot < endpointCount do
        setDomain c slot -1
        slot <- slot + 1
    viommuDmaUnlock c

let viommuInit (vm: KPtr) (endpoints: int) =
    let maps = pageAllocContiguousK mapPages
    if kIsNull maps then false
    else
        let c = viommuCompartment vm
        kWrPtr c mapsOffset maps
        kWr32 c endpointsOffset endpoints
        kWr64 c ramOffset (kRd64 vm (VM_RAMSIZE * 1<bytes>))
        viommuReset c
        true

// Called only after the scheduler confirms every worker has retired.
let viommuFree (vm: KPtr) =
    let c = viommuCompartment vm
    let maps = kRdPtr c mapsOffset
    if not (kIsNull maps) then
        let mutable page = 0
        while page < mapPages do
            pageFreeK (kAdd maps (page * 4096<bytes>))
            page <- page + 1
        kWrPtr c mapsOffset kptrNull

let private coveredSlot (c: KPtr) (bdf: int) =
    if bdf >= 8 && bdf <= endpointCount * 8 && bdf &&& 7 = 0 then
        let slot = (bdf >>> 3) - 1
        if kRd32 c endpointsOffset &&& (1 <<< slot) <> 0 then slot else -1
    else -1

let viommuHasEndpoint (c: KPtr) (bdf: int) = coveredSlot c bdf >= 0

let private range (maps: KPtr) (i: int) = kAdd maps (i * mapSize)

// Dense records sorted by (domain, IOVA start). Lookups use binary search;
// there is no guest-controlled hash collision or pointer chase on DMA.
let private lowerBound (maps: KPtr) (count: int) (domain: int) (start: int64) =
    let mutable lo = 0
    let mutable hi = count
    while lo < hi do
        let mid = lo + (hi - lo) / 2
        let entry = range maps mid
        let d = kRd32 entry 24<bytes>
        if d < domain || (d = domain && kRd64 entry 0<bytes> < start) then lo <- mid + 1
        else hi <- mid
    lo

let private moveRange (maps: KPtr) (src: int) (dst: int) =
    kCopy (range maps dst) (range maps src) mapSize

let private removeRanges (c: KPtr) (maps: KPtr) (first: int) (after: int) (count: int) =
    if first < after then
        let mutable i = after
        while i < count do
            moveRange maps i (i - (after - first))
            i <- i + 1
        kWr32 c countOffset (count - (after - first))

let private hasDomain (c: KPtr) (domain: int) =
    let mutable i = 0
    while i < endpointCount && getDomain c i <> domain do i <- i + 1
    i <> endpointCount

let private changeDomain (c: KPtr) (slot: int) (domain: int) =
    let previous = getDomain c slot
    if previous <> domain then
        setDomain c slot domain
        if previous >= 0 && not (hasDomain c previous) then
            let count = kRd32 c countOffset
            let maps = kRdPtr c mapsOffset
            let first = lowerBound maps count previous 0L
            let after = lowerBound maps count (previous + 1) 0L
            removeRanges c maps first after count

let private validDomain (domain: int) = domain >= 0 && domain <= viommuDomainLast

let viommuAttach (c: KPtr) (domain: int) (bdf: int) (flags: int) =
    let slot = coveredSlot c bdf
    if slot < 0 then viommuNoEntry
    elif not (validDomain domain) || flags <> 0 then viommuInvalid
    else
        viommuDmaLock c
        changeDomain c slot domain
        viommuDmaUnlock c
        viommuOk

let viommuDetach (c: KPtr) (domain: int) (bdf: int) =
    let slot = coveredSlot c bdf
    if slot < 0 then viommuNoEntry
    elif not (validDomain domain) then viommuInvalid
    else
        viommuDmaLock c
        let attached = getDomain c slot = domain
        if attached then changeDomain c slot -1
        viommuDmaUnlock c
        if attached then viommuOk else viommuInvalid

let private validInterval (first: int64) (last: int64) =
    first >= 0L && first <= last && last <= viommuIovaLast &&
    first &&& viommuPageOffset = 0L && last &&& viommuPageOffset = viommuPageOffset

let private overlap (maps: KPtr) (i: int) (domain: int) (first: int64) (last: int64) =
    let entry = range maps i
    kRd32 entry 24<bytes> = domain && kRd64 entry 0<bytes> <= last && kRd64 entry 8<bytes> >= first

let viommuMap (c: KPtr) (domain: int) (first: int64) (last: int64) (gpa: int64) (flags: int) =
    if not (validDomain domain) || flags &&& ~~~3 <> 0 || flags = 0 then viommuInvalid
    elif not (validInterval first last) || gpa &&& viommuPageOffset <> 0L ||
         not (hvRamRange (kRd64 c ramOffset) gpa ((last - first + 1L) * 1L<bytes>)) then viommuRangeError
    else
        viommuDmaLock c
        let result =
            if not (hasDomain c domain) then viommuNoEntry
            else
                let maps = kRdPtr c mapsOffset
                let count = kRd32 c countOffset
                let i = lowerBound maps count domain first
                if (i < count && overlap maps i domain first last) ||
                   (i > 0 && overlap maps (i - 1) domain first last) then viommuInvalid
                elif count = mapCapacity then viommuNoMemory
                else
                    let mutable j = count
                    while j > i do
                        moveRange maps (j - 1) j
                        j <- j - 1
                    let entry = range maps i
                    kWr64 entry 0<bytes> first
                    kWr64 entry 8<bytes> last
                    kWr64 entry 16<bytes> gpa
                    kWr32 entry 24<bytes> domain
                    kWr32 entry 28<bytes> flags
                    kWr32 c countOffset (count + 1)
                    viommuOk
        viommuDmaUnlock c
        result

let viommuUnmap (c: KPtr) (domain: int) (first: int64) (last: int64) =
    if not (validDomain domain) then viommuInvalid
    elif not (validInterval first last) then viommuRangeError
    else
        viommuDmaLock c
        let result =
            if not (hasDomain c domain) then viommuNoEntry
            else
                let maps = kRdPtr c mapsOffset
                let count = kRd32 c countOffset
                let i = lowerBound maps count domain first
                let after = lowerBound maps count domain (last + 1L)
                // A request cannot cut either edge of an existing MAP. Validate
                // both boundaries before removing anything, even with holes.
                if (i > 0 && overlap maps (i - 1) domain first last) ||
                   (after > i && kRd64 (range maps (after - 1)) 8<bytes> > last) then viommuRangeError
                else
                    removeRanges c maps i after count
                    viommuOk
        viommuDmaUnlock c
        result

let private faultRecord (c: KPtr) (i: int) = kAdd c (faultsOffset + i * viommuFaultSize)

// Kernel-only producer; the translation lock serializes publication even when
// several DMA views belong to different backend processes. Wake is a hint,
// never a guest event or an authority. Fault storms may overrun the FIFO.
let private recordFault (c: KPtr) (reason: int) (bdf: int) (rights: int) (iova: int64) =
    let count = kRd32 c faultCount
    if count < faultCapacity then
        let i = (kRd32 c faultHead + count) &&& (faultCapacity - 1)
        let f = faultRecord c i
        kWr32 f 0<bytes> reason
        kWr32 f 4<bytes> (0x100 ||| rights)
        kWr32 f 8<bytes> bdf
        kWr32 f 12<bytes> 0
        kWr64 f 16<bytes> iova
        kWr32 c faultCount (count + 1)
        if count = 0 then
            let wake = kRd32 c (wakeOffset (coveredSlot c bdf))
            if wake <> 0 then ringTryWriteWake wake viommuFaultWake |> ignore

let viommuHasFault (c: KPtr) =
    viommuDmaLock c
    let pending = kRd32 c faultCount <> 0
    viommuDmaUnlock c
    pending

// Only the control worker consumes faults, after obtaining a guest buffer.
let viommuTakeFault (c: KPtr) (dst: KPtr) =
    viommuDmaLock c
    let count = kRd32 c faultCount
    if count <> 0 then
        let head = kRd32 c faultHead
        kCopy dst (faultRecord c head) viommuFaultSize
        kWr32 c faultHead ((head + 1) &&& (faultCapacity - 1))
        kWr32 c faultCount (count - 1)
    viommuDmaUnlock c
    count <> 0

// Hold the compartment lock through the actual RAM access (not just lookup),
// so completion of UNMAP/DETACH/RESET fences all earlier accesses. The checked
// GuestMem caller splits at each IOVA page and validates the resulting GPA.
let viommuDmaPage (c: KPtr) (bdf: int) (direction: GuestDmaDirection) (iova: GuestIOVA) : GuestPA =
    let address = int64 iova
    let rights = int direction
    let slot = coveredSlot c bdf
    let domain = if slot >= 0 then getDomain c slot else -1
    let gpa =
        if domain < 0 then
            if slot >= 0 then recordFault c 1 bdf rights address
            -1L
        else
            let maps = kRdPtr c mapsOffset
            let count = kRd32 c countOffset
            let i = if address >= 0L && address <= viommuIovaLast then lowerBound maps count domain (address + 1L) else 0
            let mapped = i > 0 && overlap maps (i - 1) domain address address
            if mapped && kRd32 (range maps (i - 1)) 28<bytes> &&& rights = rights then
                let m = range maps (i - 1)
                kRd64 m 16<bytes> + (address - kRd64 m 0<bytes>)
            else
                recordFault c 2 bdf rights address
                -1L
    guestPA gpa
