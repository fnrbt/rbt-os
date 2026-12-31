module VirtioInputHost

// ============================================================================
// Pure-F# ARM64 VirtIO-Input PCI Host (virtio-keyboard-pci + virtio-tablet-pci)
//
// Discovers modern VirtIO-Input PCI devices (1AF4:1052) using the shared PCI &
// VirtIO modern transport stack (`os/pci.fs` + `drivers/virtio/virtio.fs`),
// primes a 16-descriptor eventq per device, and publishes live evdev events
// (`INPUT_KEY`, `INPUT_BTN`, `INPUT_ABS`, `INPUT_REL`, `INPUT_SYN`) straight
// onto the RBT-OS desktop Input channel consumed by `gpu_comp.fs`.
// ============================================================================

open Units
open Raw
open Addr
open Base
open Page
open Time
open Mem
open Pci
open Virtio
open Rt
open Input

[<Literal>]
let private QSize = 16
[<Literal>]
let private AvailOff = 256    // 16 * 16 bytes
[<Literal>]
let private UsedOff = 512     // aligned >= 256 + 6 + 32

type private InputDev = {
    DevId: int
    QPage: KPtr
    BufPage: KPtr
    Notify: MmioBase
    mutable AvailIdx: int
    mutable LastUsed: int
}

let private buildEvdevToHid () : int[] =
    let tbl = Array.zeroCreate<int> 256
    for usage = 0 to 127 do
        let ev = inputEvdevKey usage
        if ev > 0 && ev < 256 && tbl.[ev] = 0 then tbl.[ev] <- usage
    for usage = 0xE0 to 0xE7 do
        let ev = inputEvdevKey usage
        if ev > 0 && ev < 256 then tbl.[ev] <- usage
    tbl

let private setupVirtioInputPci (bus: int) (dev: int) (func: int) (devId: int) : InputDev option =
    pciEnableMemoryBusMaster bus dev func
    let common = virtioPciFindCfgM bus dev func 1
    let notify = virtioPciFindCfgM bus dev func 2
    let notifyMul = virtioNotifyMul bus dev func
    if common = mmioOf 0L || notify = mmioOf 0L then None
    else
        let mutable cfg = regStruct<VirtioCommonCfg> common
        cfg.deviceStatus <- 0uy
        let struct (ok, _) = virtioModernNegotiateM common 0 1
        if not ok then None
        else
            cfg.queueSelect <- 0s
            let maxSz = int cfg.queueSize &&& 0xFFFF
            if maxSz < QSize then
                cfg.deviceStatus <- 0x83uy
                None
            else
                let qPage = pageAllocK ()
                let bufPage = pageAllocK ()
                if qPage = kptrNull || bufPage = kptrNull then None
                else
                    kZero qPage pageBytes
                    kZero bufPage pageBytes
                    cfg.queueSize <- int16 QSize
                    let descDma = dmaOfKva qPage
                    let availDma = dmaOfKva (kAdd qPage (AvailOff * 1<bytes>))
                    let usedDma = dmaOfKva (kAdd qPage (UsedOff * 1<bytes>))
                    cfg.queueDescLo <- dmaLo32 descDma
                    cfg.queueDescHi <- dmaHi32 descDma
                    cfg.queueDriverLo <- dmaLo32 availDma
                    cfg.queueDriverHi <- dmaHi32 availDma
                    cfg.queueDeviceLo <- dmaLo32 usedDma
                    cfg.queueDeviceHi <- dmaHi32 usedDma
                    cfg.queueEnable <- 1s
                    let qNotify = vqSelectedNotifyM common notify notifyMul
                    cfg.deviceStatus <- 15uy // DRIVER_OK
                    // Prime all 16 writable 8-byte virtio_input_event descriptors
                    kWr16 qPage (AvailOff * 1<bytes>) 1 // NO_INTERRUPT
                    let bufDma = dmaRaw (dmaOfKva bufPage)
                    for i = 0 to QSize - 1 do
                        let d = kAdd qPage ((i * 16) * 1<bytes>)
                        kWr64 d 0<bytes> (bufDma + int64 (i * 8))
                        kWr32 d 8<bytes> 8
                        kWr16 d 12<bytes> 2 // VIRTQ_DESC_F_WRITE
                        kWr16 d 14<bytes> 0
                        kWr16 qPage ((AvailOff + 4 + i * 2) * 1<bytes>) i
                    dmaWmb ()
                    kWr16 qPage ((AvailOff + 2) * 1<bytes>) QSize
                    dmaWmb ()
                    regWr16 qNotify 0<regoff> 0
                    Some {
                        DevId = devId
                        QPage = qPage
                        BufPage = bufPage
                        Notify = qNotify
                        AvailIdx = QSize
                        LastUsed = 0
                    }

let mutable private vinputLoggedMask = 0

let private drainOne (tx: SendEndpoint) (d: InputDev) (evToHid: int[]) : int =
    let mutable count = 0
    let mutable more = true
    while more && count < 64 do
        dmaRmb ()
        let usedIdx = kRd16 d.QPage ((UsedOff + 2) * 1<bytes>) &&& 0xFFFF
        if usedIdx = (d.LastUsed &&& 0xFFFF) then more <- false
        else
            count <- count + 1
            let slot = d.LastUsed &&& (QSize - 1)
            let descId = kRd32 d.QPage ((UsedOff + 4 + slot * 8) * 1<bytes>) &&& (QSize - 1)
            let evOff = (descId * 8) * 1<bytes>
            let evType = kRd16 d.BufPage evOff &&& 0xFFFF
            let evCode = kRd16 d.BufPage (evOff + 2<bytes>) &&& 0xFFFF
            let evVal = kRd32 d.BufPage (evOff + 4<bytes>)
            let bit = 1 <<< (d.DevId &&& 7)
            if (vinputLoggedMask &&& bit) = 0 then
                vinputLoggedMask <- vinputLoggedMask ||| bit
                putS "[VINPUT] first event dev="; putd d.DevId
                putS " type="; putd evType; putS " code="; putd evCode; putS " val="; putd evVal; nl ()
            d.LastUsed <- (d.LastUsed + 1) &&& 0xFFFF
            // Recycle descriptor immediately back into avail ring
            let aSlot = d.AvailIdx &&& (QSize - 1)
            kWr16 d.QPage ((AvailOff + 4 + aSlot * 2) * 1<bytes>) descId
            dmaWmb ()
            d.AvailIdx <- (d.AvailIdx + 1) &&& 0xFFFF
            kWr16 d.QPage ((AvailOff + 2) * 1<bytes>) d.AvailIdx
            dmaWmb ()
            regWr16 d.Notify 0<regoff> 0
            // Publish onto RBT-OS desktop Input channel
            match evType with
            | 0 -> inputSend tx INPUT_SYN d.DevId 0 0
            | 1 ->
                if evCode >= 0x110 && evCode <= 0x114 then
                    inputSend tx INPUT_BTN d.DevId (evCode - 0x110) (if evVal <> 0 then 1 else 0)
                elif evCode > 0 && evCode < evToHid.Length then
                    let hid = evToHid.[evCode]
                    if hid <> 0 then
                        inputSend tx INPUT_KEY d.DevId hid evVal
            | 2 ->
                if evCode = 0 || evCode = 1 || evCode = 6 || evCode = 8 then
                    inputSend tx INPUT_REL d.DevId evCode evVal
            | 3 ->
                if evCode = 0 then inputSend tx INPUT_ABS d.DevId ABS_X evVal
                elif evCode = 1 then inputSend tx INPUT_ABS d.DevId ABS_Y evVal
            | _ -> ()
    count

let private worker (tx: SendEndpoint) =
    let devs = ResizeArray<InputDev>()
    let mutable nextId = 1
    for dev = 0 to 31 do
        let id = pciRead32 0 dev 0 0x00
        let vendor = id &&& 0xFFFF
        let devId = (id >>> 16) &&& 0xFFFF
        if vendor = 0x1AF4 && devId = 0x1052 then
            match setupVirtioInputPci 0 dev 0 nextId with
            | Some d ->
                devs.Add d
                nextId <- nextId + 1
            | None -> ()
    putS "[VINPUT] arm64 virtio-input ready devs="
    putd devs.Count
    nl ()
    if devs.Count > 0 then
        let evToHid = buildEvdevToHid ()
        let arr = devs.ToArray()
        while true do
            let mutable n = 0
            for i = 0 to arr.Length - 1 do
                n <- n + drainOne tx arr.[i] evToHid
            if n = 0 then syncUntil Never (deadlineInMs 4L<ms>) |> ignore

let start (tx: SendEndpoint) : Pid =
    if tx = inputNoSend then 0<pid>
    else
        let hs = heapSize 524288L<bytes>
        let wire owner = Some (inputMoveSend tx owner)
        let ident = spawnWithEndpointWiring "virtio-input" 0 hs 0L<bytes> wire worker
        if ident = 0L<procidentity> then 0<pid>
        else procIdentityPid ident
