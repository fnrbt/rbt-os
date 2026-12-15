/// Object layout: header encoding/decoding, type descriptor table
module Fsc.ObjectLayout

open Fsc.Types

// ============================================================================
// Object kinds
// ============================================================================

module ObjKind =
    let Product = 0    // Records, tuples
    let Union = 1      // Discriminated unions (tag in header bits 8-15)
    let Closure = 2    // Closures (slot 0 = funcPtr, rest = env)
    let Array = 3      // Arrays (slot 0 = length, rest = elements)
    let String = 4     // Strings (slot 0 = length, then UTF-8 bytes)
    let Box = 5        // Mutable indirection cell

// ============================================================================
// Header layout (8 bytes)
// ============================================================================
//
// bits [0:7]   = kind (0=product, 1=union, 2=closure, 3=array, 4=string, 5=box)
// bits [8:15]  = union tag (discriminant for kind=1, else 0)
// bits [16:31] = slot count (number of 8-byte fields)
// bits [32:39] = GC bits (0=white, 1=forwarded)
// bits [40:55] = type ID (index into type descriptor table)
// bits [56:63] = reserved

/// Slot-count value meaning "too big for 16 bits": the real size then comes
/// from the object's word at +8 (array length / string byte length).
[<Literal>]
let SlotCountEscape = 0xFFFF

/// Bytes placed right after the UD2 that traps an allocation larger than the
/// semispace: ASCII "GCTOOBIG" (u64 little-endian 0x4749424F4F544347 at RIP+2).
let GcTooBigMarker : byte[] = "GCTOOBIG"B

let encodeHeader (kind: int) (tag: int) (slotCount: int) (typeId: int) : int64 =
    (int64 kind &&& 0xFFL) |||
    ((int64 tag &&& 0xFFL) <<< 8) |||
    ((int64 (if slotCount >= SlotCountEscape || slotCount < 0 then SlotCountEscape else slotCount)) <<< 16) |||
    ((int64 typeId &&& 0xFFFFL) <<< 40)

let headerKind (h: int64) : int = int (h &&& 0xFFL)
let headerTag (h: int64) : int = int ((h >>> 8) &&& 0xFFL)
let headerSlotCount (h: int64) : int = int ((h >>> 16) &&& 0xFFFFL)
let headerGcBits (h: int64) : int = int ((h >>> 32) &&& 0xFFL)
let headerTypeId (h: int64) : int = int ((h >>> 40) &&& 0xFFFFL)

/// Object size in bytes (always 8-byte aligned)
/// Minimum 16 bytes so the GC can store a forwarding pointer at offset 8
let objectSize (header: int64) : int =
    let kind = headerKind header
    let slotCount = headerSlotCount header
    if kind = ObjKind.String then
        // header(8) + length(8) + align8(byte count)
        // For strings, slotCount = byte length
        max 16 (8 + 8 + ((slotCount + 8) &&& ~~~7))   // +8: always leave a NUL terminator
    else
        // header(8) + slotCount * 8, minimum 16 for forwarding pointer
        max 16 (8 + slotCount * 8)

// ============================================================================
// Pointer type classification
// ============================================================================

let isPointerTy (ty: Ty) : bool =
    match ty with
    | TArray _ | TObject | TNamed _ | TString | TTuple _ | TFun _ -> true
    | TInt _ | TFloat | TBool | TChar | TUnit | TByRef _ -> false
    | TGeneric _ | TUnknown -> true  // conservative for unknowns

// ============================================================================
// Type descriptor table
// ============================================================================

/// Maps typeId → pointer bitmask (bit N = 1 means slot N is a GC pointer)
type TypeDescTable() =
    let entries = System.Collections.Generic.List<uint64>()
    let named = System.Collections.Generic.Dictionary<string, int>()

    /// Register a new type descriptor, returns typeId
    member _.Register(pointerSlots: bool[]) : int =
        let mutable bitmask = 0UL
        for i in 0 .. min (pointerSlots.Length - 1) 63 do
            if pointerSlots.[i] then
                bitmask <- bitmask ||| (1UL <<< i)
        let id = entries.Count
        entries.Add(bitmask)
        id

    /// One descriptor per key (e.g. "Type/tag/fieldCount"), so every object
    /// of a record type / union case carries the same typeId (typeIdOf<'T>).
    member this.RegisterNamed(key: string, pointerSlots: bool[]) : int =
        match named.TryGetValue key with
        | true, id -> id
        | _ ->
            let id = this.Register(pointerSlots)
            named.[key] <- id
            id

    member _.GetBitmask(typeId: int) : uint64 =
        if typeId >= 0 && typeId < entries.Count then entries.[typeId]
        else 0UL

    member _.Count = entries.Count

    /// Write table to native memory, returns pointer
    member _.WriteToNative() : nativeint =
        let size = entries.Count * 8
        let ptr = System.Runtime.InteropServices.Marshal.AllocHGlobal(size)
        for i in 0 .. entries.Count - 1 do
            System.Runtime.InteropServices.Marshal.WriteInt64(ptr + nativeint (i * 8), int64 entries.[i])
        ptr
