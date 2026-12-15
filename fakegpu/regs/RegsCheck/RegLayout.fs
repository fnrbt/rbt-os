/// Bit layout of fsc `[<Struct>]` register records, computed with exactly the
/// algorithm fsc uses (Lower.fs, lowerEntity, "Struct record" case):
///
///   * fields are visited in declaration order;
///   * a [<Bits n>] field is packed LSB-first into the current 32-bit container;
///     if bitAccum + n > 32 the container is closed and a new 4-byte-aligned
///     container starts (bit 0);
///   * the first bitfield of a container aligns the byte offset to 4;
///   * a non-bitfield closes any open container and is placed at its natural
///     alignment with width int8=1, int16=2, int32=4, int64=8 (default 8).
///
/// Used by RegsCheck (tests) and by the emulator to decode/name register values.
module RegLayout

open System
open System.Reflection
open Microsoft.FSharp.Reflection

type FieldLayout =
    { Name: string
      ByteOffset: int     // container byte offset
      Width: int          // container width in bytes
      BitOffset: int      // bit offset within the container (0 for non-bitfields)
      BitWidth: int }     // 0 for non-bitfields
    /// Absolute LSB position from the struct base, in bits.
    member f.Lsb = f.ByteOffset * 8 + f.BitOffset
    /// Absolute MSB position from the struct base, in bits.
    member f.Msb = f.Lsb + (if f.BitWidth = 0 then f.Width * 8 else f.BitWidth) - 1
    member f.Bits = if f.BitWidth = 0 then f.Width * 8 else f.BitWidth

let private bitsOf (p: PropertyInfo) : int option =
    let fromAttrs (attrs: obj[]) =
        attrs |> Array.tryPick (fun a ->
            let t = a.GetType()
            if t.Name = "BitsAttribute" then
                match t.GetProperty("N") with
                | null -> None
                | pi -> Some (pi.GetValue(a) :?> int)
            else None)
    match fromAttrs (p.GetCustomAttributes(true)) with
    | Some n -> Some n
    | None ->
        // F# may also attach the attribute to the backing field
        let fi = p.DeclaringType.GetField(p.Name + "@", BindingFlags.Instance ||| BindingFlags.NonPublic ||| BindingFlags.Public)
        if isNull fi then None else fromAttrs (fi.GetCustomAttributes(true))

let private widthOf (t: Type) =
    if t = typeof<byte> || t = typeof<sbyte> then 1
    elif t = typeof<int16> || t = typeof<uint16> then 2
    elif t = typeof<int32> || t = typeof<uint32> then 4
    else 8

let private cache = Collections.Concurrent.ConcurrentDictionary<Type, FieldLayout list>()

/// Field layout of an fsc struct record type, in declaration order.
let layoutOf (t: Type) : FieldLayout list =
    cache.GetOrAdd(t, fun t ->
        if not (FSharpType.IsRecord(t, true)) then failwithf "%s is not an F# record" t.Name
        let fields = FSharpType.GetRecordFields(t, true)
        let (acc, _, _) =
            fields |> Array.fold (fun (acc, off, bitAccum) (p: PropertyInfo) ->
                match bitsOf p with
                | Some n ->
                    let containerOff, newBitAccum =
                        if bitAccum + n > 32 then
                            let pastCurrent = if bitAccum > 0 then off + 4 else off
                            ((pastCurrent + 3) / 4 * 4, 0)
                        else
                            ((if bitAccum = 0 then (off + 3) / 4 * 4 else off), bitAccum)
                    let info = { Name = p.Name; ByteOffset = containerOff; Width = 4; BitOffset = newBitAccum; BitWidth = n }
                    (info :: acc, containerOff, newBitAccum + n)
                | None ->
                    let baseOff = if bitAccum > 0 then off + 4 else off
                    let w = widthOf p.PropertyType
                    let aligned = (baseOff + w - 1) / w * w
                    let info = { Name = p.Name; ByteOffset = aligned; Width = w; BitOffset = 0; BitWidth = 0 }
                    (info :: acc, aligned + w, 0)
            ) ([], 0, 0)
        List.rev acc)

let layout<'T> () = layoutOf typeof<'T>

/// Size of the struct in bytes (end of last container).
let sizeOf (t: Type) =
    layoutOf t |> List.fold (fun m f -> max m (f.ByteOffset + f.Width)) 0

/// Look up one field.
let field (t: Type) (name: string) =
    layoutOf t |> List.find (fun f -> f.Name = name)

/// Mask of a field within its container, as uint64 (for 64-bit-wide raw values
/// pass the struct-relative value; this mask is positioned at f.Lsb).
let fieldMask (f: FieldLayout) : uint64 =
    let ones = if f.Bits >= 64 then UInt64.MaxValue else (1UL <<< f.Bits) - 1UL
    ones <<< f.Lsb

/// Extract a field from a raw little-endian value spanning the struct
/// (bit 0 = bit 0 of byte offset 0).  Works for structs up to 8 bytes.
let getField (f: FieldLayout) (raw: uint64) : uint64 =
    let ones = if f.Bits >= 64 then UInt64.MaxValue else (1UL <<< f.Bits) - 1UL
    (raw >>> f.Lsb) &&& ones

/// Insert a field value (truncated to its width) into a raw value.
let setField (f: FieldLayout) (raw: uint64) (v: uint64) : uint64 =
    let m = fieldMask f
    (raw &&& ~~~m) ||| ((v <<< f.Lsb) &&& m)

/// Decode a raw value into (fieldName, value) pairs, skipping rsvd* fields
/// whose value is zero.
let decode (t: Type) (raw: uint64) : (string * uint64) list =
    layoutOf t
    |> List.map (fun f -> f.Name, getField f raw)
    |> List.filter (fun (n, v) -> not (n.StartsWith "rsvd" && v = 0UL))

/// Human-readable decode, e.g. "PlaneCtl{enable=1 format=4 tiled=0}".
let format (t: Type) (raw: uint64) : string =
    let parts =
        decode t raw
        |> List.filter (fun (_, v) -> v <> 0UL)
        |> List.map (fun (n, v) -> if v < 10UL then sprintf "%s=%d" n v else sprintf "%s=0x%X" n v)
    sprintf "%s{%s}" t.Name (String.Join(" ", parts))

/// Bits not covered by any field within the struct's containers (should be
/// empty for every hardware register struct: reserved bits are explicit).
let gaps (t: Type) : int list =
    let size = sizeOf t * 8
    let covered = Array.zeroCreate<int> size
    for f in layoutOf t do
        for b in f.Lsb .. f.Msb do
            if b < size then covered.[b] <- covered.[b] + 1
    [ for b in 0 .. size - 1 do if covered.[b] <> 1 then yield b ]
