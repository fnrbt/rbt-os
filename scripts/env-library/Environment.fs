/// Isolated experiment: one F# program, compiled once per target, that backs
/// three native library names (see exports.tsv).
///
/// ABI: every parameter and result is int64; no managed pointer crosses it.
/// The compiler runtime serializes all managed sections, so callers need no
/// locking of their own around the surface registry.
/// Pointer checks reject only null, non-positive and overflowing ranges. The
/// caller must guarantee that the whole range is mapped, accessible and stays
/// valid for the duration of the call. No pointer is retained.
module Environment

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let ptrRead8 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write32")>]
let ptrWrite32 (addr: int64) (value: int) : unit = failwith "intrinsic"

/// True if [addr, addr + extent) is non-null and does not overflow int64.
/// Requires extent >= 0. The limit is a literal because any module state access
/// can trigger heap initialization, which the memory family must avoid.
let validRange (addr: int64) (extent: int64) : bool =
    addr > 0L && addr <= 9223372036854775807L - extent

// ---- Library components: ordinary F# modules sharing managed types ----

/// Owns the Surface type and the set of live surfaces.
module SurfaceRegistry =
    type Surface =
        { Width: int64
          Height: int64
          mutable Tint: int64 }

    let maxInt64 = 9223372036854775807L
    let maxDimension = 4096L
    let maxTint = 4294967295L
    let slotCount = 16

    /// Live id per slot; 0 marks a free slot. surfaces.[i] is initialized, and
    /// may be read, only while ids.[i] is nonzero.
    let ids : int64[] = Array.zeroCreate slotCount
    let surfaces : Surface[] = Array.zeroCreate slotCount

    /// Ids are never reused, so a stale id cannot match a recycled slot.
    let mutable nextId = 1L

    let validDimension (n: int64) : bool = n >= 1L && n <= maxDimension
    let validTint (tint: int64) : bool = tint >= 0L && tint <= maxTint

    /// First slot holding id (0 finds a free slot), or slotCount if none does.
    let findSlot (id: int64) : int =
        let mutable i = 0
        while i < slotCount && ids.[i] <> id do
            i <- i + 1
        i

    /// Slot of a live surface, or slotCount if the id is invalid or stale.
    let liveSlot (id: int64) : int =
        if id <= 0L then slotCount else findSlot id

    /// New positive id, or 0 if an argument is invalid or no slot or id is left.
    let createSurface (width: int64) (height: int64) (tint: int64) : int64 =
        if not (validDimension width) || not (validDimension height) || not (validTint tint) then 0L
        else
            let slot = findSlot 0L
            if slot = slotCount || nextId = maxInt64 then 0L
            else
                let id = nextId
                surfaces.[slot] <- { Width = width; Height = height; Tint = tint }
                ids.[slot] <- id
                nextId <- id + 1L
                id

    /// 1 if the surface was live and its slot is now free, otherwise 0.
    let destroySurface (id: int64) : int64 =
        let slot = liveSlot id
        if slot = slotCount then 0L
        else
            ids.[slot] <- 0L
            1L

    /// Sets the tint of this surface and returns the previous one. The caller
    /// must have checked newTint with validTint.
    let swapTint (surface: Surface) (newTint: int64) : int64 =
        let previous = surface.Tint
        surface.Tint <- newTint
        previous

/// Draws into caller-owned pixel memory on behalf of a surface.
module Graphics =
    /// Fills width * height little-endian uint32 pixels with newTint, records it
    /// and returns the previous tint. Returns -1, changing nothing, on any error.
    let fill (surface: SurfaceRegistry.Surface) (newTint: int64) (pixels: int64) (capacityBytes: int64) : int64 =
        if not (SurfaceRegistry.validTint newTint) then -1L
        else
            // At most 64 MiB, given the dimension limits.
            let extent = surface.Width * surface.Height * 4L
            if capacityBytes < extent || not (validRange pixels extent) then -1L
            else
                let value = int newTint
                let mutable offset = 0L
                while offset < extent do
                    ptrWrite32 (pixels + offset) value
                    offset <- offset + 4L
                // Direct typed cross-component call: same managed record, no handle.
                SurfaceRegistry.swapTint surface newTint

// ---- Memory family: stateless, no heap use ----

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="env_kind_1")>]
let kind1 (dummy: int64) : int64 = 1L

/// Difference of the first unequal bytes, taken as unsigned; 0 if all match;
/// -256 for an invalid count or range. A zero count accepts any pointers.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="env_memcmp")>]
let memcmp (a: int64) (b: int64) (count: int64) : int64 =
    if count < 0L then -256L
    elif count = 0L then 0L
    elif not (validRange a count) || not (validRange b count) then -256L
    else
        let mutable i = 0L
        let mutable difference = 0L
        while difference = 0L && i < count do
            difference <- int64 (ptrRead8 (a + i)) - int64 (ptrRead8 (b + i))
            i <- i + 1L
        difference

// ---- Surface family ----

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="env_kind_2")>]
let kind2 (dummy: int64) : int64 = 2L

/// See SurfaceRegistry.createSurface.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="env_create")>]
let create (width: int64) (height: int64) (tint: int64) : int64 =
    SurfaceRegistry.createSurface width height tint

/// Current tint, or -1 if the id is not live.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="env_tint")>]
let tint (id: int64) : int64 =
    let slot = SurfaceRegistry.liveSlot id
    if slot = SurfaceRegistry.slotCount then -1L else SurfaceRegistry.surfaces.[slot].Tint

/// See SurfaceRegistry.destroySurface.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="env_destroy")>]
let destroy (id: int64) : int64 = SurfaceRegistry.destroySurface id

// ---- Graphics family ----

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="env_kind_3")>]
let kind3 (dummy: int64) : int64 = 3L

/// Graphics.fill on a live surface; -1 if the id is not live.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="env_paint")>]
let paint (id: int64) (newTint: int64) (pixels: int64) (capacityBytes: int64) : int64 =
    let slot = SurfaceRegistry.liveSlot id
    if slot = SurfaceRegistry.slotCount then -1L
    else Graphics.fill SurfaceRegistry.surfaces.[slot] newTint pixels capacityBytes
