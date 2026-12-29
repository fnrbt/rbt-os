# Sourced by the 3D guest tests, from the repository root. hv_gpu_fixture prints the F#
# script prefix which they share: host RAM, one IOMMU domain, the real queue DMA code,
# the device's own DMA record and the guest's packets.
hv_gpu_fixture() {
printf '#load "%s"\n' "$PWD/services/virtualization/hv_gpu_virgl.fs"
cat <<'FS'
[<Measure>] type bytes
type KPtr = int
let check condition msg = if not condition then failwith msg
// Page 0 holds null and the IOMMU's address, page 1 the queue view, the rest guest RAM.
let pageSize = 4096
let guestBase = 2 * pageSize
let guestPages = 8
let ram = Array.create (guestBase + guestPages * pageSize) 0xC3uy
let kptrNull = 0
let kIsNull (p: KPtr) = p = 0
let kAdd (p: KPtr) (off: int<bytes>) : KPtr = p + int off
let kRd64 (p: KPtr) (off: int<bytes>) = System.BitConverter.ToInt64(ram, kAdd p off)
let kWr64 (p: KPtr) (off: int<bytes>) (value: int64) = System.BitConverter.GetBytes(value).CopyTo(ram, kAdd p off)
// Guest bytes may move only inside a DMA scope with that right, under the IOMMU lock.
let mutable active = 0
let mutable locked = false
let kRd8 (p: KPtr) (off: int<bytes>) =
    check (locked && active &&& 1 <> 0 && kAdd p off >= guestBase) "guest read outside its DMA scope"
    int ram.[kAdd p off]
let kCopyArrayBytes (dst: KPtr) (src: byte[]) (first: int) (count: int) =
    check (locked && active &&& 2 <> 0 && dst >= guestBase) "guest write outside its DMA scope"
    System.Array.Copy(src, first, ram, dst, count)
FS
# The real address, direction and ticket types.
sed -n -e '/^\[<Measure>\] type guestpa$/,/^let hvGuestDmaWriteView /{ /^let hvGuestDmaWriteView /!p; }' \
    -e '/^let hvGuestDmaWriteView /,/^$/p' services/virtualization/hv_dev.fs
cat <<'FS'
// One worker grant, and one IOMMU domain of 4 KiB pages: IOVA page -> (RAM page, rights).
let mutable grant : GuestDmaView = 0x500000007L<guestdmaview>
let mutable grantRights = 3
let mutable scopes = 0
let iommu : KPtr = 64
let endpoint = 8
let table = System.Collections.Generic.Dictionary<int64, struct (int * int)>()
let hvGuestDmaBegin (view: GuestDmaView) (direction: GuestDmaDirection) =
    let rights = int direction
    if view = noGuestDmaView || view <> grant || grantRights &&& rights <> rights || active <> 0 then false
    else
        active <- rights
        scopes <- scopes + 1
        true
let hvGuestDmaEnd (view: GuestDmaView) =
    check (view = grant && active <> 0 && not locked) "DMA scope ended out of order"
    active <- 0
let covers (view: GuestDmaView) (direction: GuestDmaDirection) =
    view = grant && active <> 0 && active &&& int direction = int direction
let hvGuestDmaIommu view direction = if covers view direction then iommu else kptrNull
let hvGuestDmaBdf (view: GuestDmaView) = if view = grant then endpoint else 0
let viommuDmaLock (c: KPtr) =
    check (c = iommu && active <> 0 && not locked) "IOMMU lock taken twice or outside a scope"
    locked <- true
let viommuDmaUnlock (c: KPtr) =
    check (c = iommu && locked) "IOMMU lock released by a stranger"
    locked <- false
let viommuDmaPage (c: KPtr) (bdf: int) (direction: GuestDmaDirection) (iova: GuestIOVA) : GuestPA =
    check (c = iommu && bdf = endpoint && locked) "translation without the IOMMU lock"
    let at = int64 iova
    match table.TryGetValue (at >>> 12) with
    | true, struct (page, rights) when at >= 0L && rights &&& int direction = int direction ->
        guestPA (int64 page * 4096L + (at &&& 4095L))
    | _ -> guestPA -1L
let hvGuestDmaRange view direction (gpa: GuestPA) (len: int64<bytes>) =
    let size = int64 (guestPages * pageSize)
    covers view direction && int64 gpa >= 0L && int64 len >= 0L && int64 gpa < size && int64 len <= size - int64 gpa
let hvGuestDmaHost view direction (gpa: GuestPA) (len: int64<bytes>) : KPtr =
    check locked "host address used without the IOMMU lock"
    if len <= 0L<bytes> || not (hvGuestDmaRange view direction gpa len) then kptrNull
    else
        check (int64 len <= 4096L - (int64 gpa &&& 4095L)) "one translation used for two pages"
        guestBase + int gpa
FS
# The real scope, translation, range and array transfer code.
sed -n -e '/^let private dmaRead /,/^let bqRange /{ /^let bqRange /!p; }' \
    -e '/^let bqRange /,/^$/p; /^let private bqArraySpan /,/^$/p; /^let bqTransferArray /,/^$/p' \
    services/virtualization/hv_virtio.fs
cat <<'FS'
// The device's own choice of rights and directions, over the fields which it reads.
type VgState = { Ctrl: KPtr; mutable HostBytes: int<bytes>; mutable Count2D: int }
let vgCount2D (s: VgState) = s.Count2D
let lend (s: VgState) =
            let bq = s.Ctrl
FS
sed -n '/^            let dma : HvGpuVirgl\.VirglDma =$/,/SharedBytes = /p' services/virtualization/hv_gpu.fs
cat <<'FS'
            dma

// Guest commands, laid out as in Linux include/uapi/linux/virtio_gpu.h.
let OK, UNSPEC, OOM = 0x1100u, 0x1200u, 0x1201u
let BAD_RESOURCE, BAD_CONTEXT, BAD_PARAMETER = 0x1203u, 0x1204u, 0x1205u
let TO_HOST, FROM_HOST = 0x205u, 0x206u
let fence = 0x1122334455667788UL
let u32 (b: byte[]) at = System.BitConverter.ToUInt32(b, at)
let put32 (b: byte[]) (at: int) (value: uint32) = System.BitConverter.GetBytes(value).CopyTo(b, at)
let put64 (b: byte[]) (at: int) (value: uint64) = System.BitConverter.GetBytes(value).CopyTo(b, at)
let command (op: uint32) size (ctx: uint32) (fields: (int * uint32) list) =
    let b = Array.zeroCreate<byte> size
    put32 b 0 op
    put32 b 4 1u
    put64 b 8 fence
    put32 b 16 ctx
    for at, value in fields do put32 b at value
    b
let createContext ctx = command 0x200u 96 ctx [24, 4u; 32, 0x74736574u]
let attachContext ctx id = command 0x202u 32 ctx [24, id]
let detachContext ctx id = command 0x203u 32 ctx [24, id]
let create id target w h d lastLevel =
    command 0x204u 72 0u
        [24, id; 28, target; 32, 67u; 36, 2u; 40, w; 44, h; 48, d; 52, 1u; 56, lastLevel]
let unref id = command 0x102u 32 0u [24, id]
let detach id = command 0x107u 32 0u [24, id]
let attach id (entries: (int64 * uint32) list) =
    let b = command 0x106u (32 + entries.Length * 16) 0u [24, id; 28, uint32 entries.Length]
    entries |> List.iteri (fun i (address, length) ->
        put64 b (32 + i * 16) (uint64 address)
        put32 b (40 + i * 16) length)
    b
let transfer op ctx id (level: int) (x: int, y: int, z: int, w: int, h: int, d: int) (offset: uint64) (stride: uint32) (layer: uint32) =
    let b =
        command op 72 ctx
            [ 24, uint32 x; 28, uint32 y; 32, uint32 z; 36, uint32 w; 40, uint32 h; 44, uint32 d
              56, id; 60, uint32 level; 64, stride; 68, layer ]
    put64 b 48 offset
    b

let queue : KPtr = pageSize
hvGuestDmaWriteView queue 40<bytes> grant
let device = { Ctrl = queue; HostBytes = 0<bytes>; Count2D = 0 }
FS
}
