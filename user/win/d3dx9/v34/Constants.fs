/// Decoding of the constant table (CTAB) in a shader for d3dx9_34.dll, without a heap or state.
///
/// constants.c owns the storage: `s` is the address of its struct Build. All offsets in a CTAB are relative
/// to its header, which follows the FourCC. Every one is checked before it is used, both when the constants
/// are counted and when they are built.
///
/// A constant becomes a tree of nodes: an array has its elements as children, and a struct its members. The
/// type of a node may be shared, even by itself in a malformed table, so that MaxNodes and MaxNesting bound
/// the work and the storage.
module Constants

open System.Runtime.InteropServices
open D3dx934
open Disassembly
open Surfaces

[<Literal>]
let MaxNodes = 8192L
[<Literal>]
let MaxNesting = 16L

// --- struct Build, all int64 (constants.c asserts the layout) ---------------------------------

[<Literal>]
let BuildRaw = 0L
[<Literal>]
let BuildSize = 1L
/// struct Constant[BuildCapacity]
[<Literal>]
let BuildNodes = 2L
[<Literal>]
let BuildCapacity = 3L
/// Nodes counted or in use
[<Literal>]
let BuildCount = 4L
/// The offset of the last NUL. A string that starts at or before it is terminated.
[<Literal>]
let BuildLastNul = 5L
/// Structs being counted: for each, the offset of its next member, the members left, and how many times
/// the struct occurs
[<Literal>]
let BuildNesting = 6L
[<Literal>]
let BuildStack = 7L
[<Literal>]
let FrameFields = 3L

// --- struct Constant, in bytes (constants.c asserts the layout) ---------------------------------

[<Literal>]
let NodeBytes = 72L
[<Literal>]
let NodeName = 0L
[<Literal>]
let NodeSet = 8L
[<Literal>]
let NodeIndex = 12L
[<Literal>]
let NodeCount = 16L
[<Literal>]
let NodeClass = 20L
[<Literal>]
let NodeType = 24L
[<Literal>]
let NodeRows = 28L
[<Literal>]
let NodeColumns = 32L
[<Literal>]
let NodeElements = 36L
[<Literal>]
let NodeMembers = 40L
[<Literal>]
let NodeDataBytes = 44L
[<Literal>]
let NodeDefault = 48L
[<Literal>]
let NodeChildren = 56L
/// The offset of the type
[<Literal>]
let NodeTypeAt = 64L
/// Registers of the whole constant, whether or not the shader uses them
[<Literal>]
let NodeFootprint = 68L

// --- values (constants.c asserts them) ------------------------------------------------------------

// D3DXREGISTER_SET
[<Literal>]
let SetBool = 0L
[<Literal>]
let SetInt4 = 1L
[<Literal>]
let SetSampler = 3L

// D3DXPARAMETER_CLASS
[<Literal>]
let ClassScalar = 0L
[<Literal>]
let ClassVector = 1L
[<Literal>]
let ClassMatrixRows = 2L
[<Literal>]
let ClassMatrixColumns = 3L
[<Literal>]
let ClassObject = 4L
[<Literal>]
let ClassStruct = 5L

// D3DXPARAMETER_TYPE: VOID is 0, BOOL, INT and FLOAT are 1 to 3
[<Literal>]
let TypeFloat = 3L
[<Literal>]
let TypeSampler = 10L
[<Literal>]
let TypeSamplerCube = 14L

// --- the CTAB format -------------------------------------------------------------------------------
// D3DXSHADER_CONSTANTTABLE:    DWORD Size, Creator, Version, Constants, ConstantInfo, Flags, Target
// D3DXSHADER_CONSTANTINFO:     DWORD Name; WORD RegisterSet, RegisterIndex, RegisterCount, Reserved;
//                              DWORD TypeInfo, DefaultValue
// D3DXSHADER_TYPEINFO:         WORD Class, Type, Rows, Columns, Elements, StructMembers;
//                              DWORD StructMemberInfo
// D3DXSHADER_STRUCTMEMBERINFO: DWORD Name, TypeInfo

[<Literal>]
let CtabFourCC = 0x42415443L
[<Literal>]
let CtabHeaderBytes = 28L
[<Literal>]
let CtabConstantBytes = 20L
[<Literal>]
let CtabTypeBytes = 16L
[<Literal>]
let CtabMemberBytes = 8L

let read16 (address: int64) : int64 = int64 (ptrRead16 address) &&& 0xFFFFL

/// Whether `bytes` bytes at an offset are aligned, after the header and within the table
let isInside (s: int64) (offset: int64) (bytes: int64) : bool =
    offset >= CtabHeaderBytes && (offset &&& 3L) = 0L && offset + bytes <= field s BuildSize

let isString (s: int64) (offset: int64) : bool = offset >= CtabHeaderBytes && offset <= field s BuildLastNul

/// The offset of the last NUL, or -1
let findLastNul (raw: int64) (size: int64) : int64 =
    let mutable i = size - 1L
    while i >= 0L && ptrRead8 (raw + i) <> 0 do
        i <- i - 1L
    i

/// Check the header and the bounds of the constants, and find the last NUL.
let checkHeader (s: int64) : bool =
    let raw = field s BuildRaw
    let size = field s BuildSize
    if size < CtabHeaderBytes || read32 raw <> CtabHeaderBytes then false
    else
        setField s BuildLastNul (findLastNul raw size)
        let creator = read32 (raw + 4L)
        let target = read32 (raw + 24L)
        let total = read32 (raw + 12L)
        (creator = 0L || isString s creator) && (target = 0L || isString s target) &&
        (total = 0L || isInside s (read32 (raw + 16L)) (total * CtabConstantBytes))

/// Whether there is a type at an offset that a constant in this register set can have
let isType (s: int64) (offset: int64) (set: int64) : bool =
    if set > SetSampler || not (isInside s offset CtabTypeBytes) then false
    else
        let at = field s BuildRaw + offset
        let shape = read16 at
        let kind = read16 (at + 2L)
        let rows = read16 (at + 4L)
        let columns = read16 (at + 6L)
        let elements = read16 (at + 8L)
        let members = read16 (at + 10L)
        if elements = 0L || rows = 0L || columns = 0L then false
        elif shape = ClassStruct then
            // The size must fit in a UINT. Nothing here exceeds 2^50.
            kind = 0L && members <> 0L && isInside s (read32 (at + 12L)) (members * CtabMemberBytes) &&
            rows * columns * elements * 4L <= 0x7FFFFFFFL
        elif members <> 0L then false
        elif shape = ClassObject then
            set = SetSampler && kind >= TypeSampler && kind <= TypeSamplerCube && rows = 1L && columns = 1L
        elif set = SetSampler || kind = 0L || kind > TypeFloat || rows > 4L || columns > 4L then false
        elif shape = ClassScalar then rows = 1L && columns = 1L
        elif shape = ClassVector then rows = 1L
        else shape = ClassMatrixRows || shape = ClassMatrixColumns

// --- finding -----------------------------------------------------------------------------------------

/// Set BuildRaw and BuildSize to the first constant table of a shader. Returns 0 if there is none, or if
/// the shader is malformed or unsupported. Nothing after the END token or MaxShaderBytes is read.
[<UnmanagedCallersOnly(EntryPoint = "DxFindConstants")>]
let findConstants (s: int64) (code: int64) : int64 =
    let version = read32 code
    let mutable valid = supported version
    let mutable finished = false
    let mutable found = false
    let mutable at = 4L
    while valid && not finished do
        if at + 4L > MaxShaderBytes then valid <- false
        else
            let token = read32 (code + at)
            let op = token &&& 0xFFFFL
            if op = 0xFFFFL then
                finished <- true
                valid <- token = 0xFFFFL
            elif op = 0xFFFEL then
                let bytes = ((token >>> 16) &&& 0x7FFFL) * 4L
                // The END token has to fit after it.
                if (token &&& 0x80000000L) <> 0L || at + bytes + 8L > MaxShaderBytes then valid <- false
                else
                    if not found && bytes >= 4L && read32 (code + at + 4L) = CtabFourCC then
                        setField s BuildRaw (code + at + 8L)
                        setField s BuildSize (bytes - 4L)
                        found <- true
                    at <- at + 4L + bytes
            else
                let size = 4L + ((token >>> 24) &&& 15L) * 4L
                if at + size > MaxShaderBytes then valid <- false
                else
                    valid <- instruction version (code + at) <> Malformed
                    at <- at + size
    if valid && found then 1L else 0L

// --- counting ------------------------------------------------------------------------------------------

/// Count the nodes of a type that occurs `times` times, 1 to MaxNodes, except for the members of a struct,
/// which are put on the stack. Returns false if the type is invalid or a limit is exceeded.
let countType (s: int64) (offset: int64) (times: int64) (set: int64) : bool =
    if not (isType s offset set) then false
    else
        let at = field s BuildRaw + offset
        let elements = read16 (at + 8L)
        let inner = times * elements
        let count = field s BuildCount + times + (if elements > 1L then inner else 0L)
        let nesting = field s BuildNesting
        setField s BuildCount count
        if count > MaxNodes then false
        elif read16 at <> ClassStruct then true
        elif nesting >= MaxNesting then false
        else
            let frame = BuildStack + nesting * FrameFields
            setField s frame (read32 (at + 12L))
            setField s (frame + 1L) (read16 (at + 10L))
            setField s (frame + 2L) inner
            setField s BuildNesting (nesting + 1L)
            true

/// Count the nodes of a constant. Each step either counts at least one or finishes a struct.
let countConstant (s: int64) (offset: int64) (set: int64) : bool =
    let mutable valid = countType s offset 1L set
    while valid && field s BuildNesting > 0L do
        let nesting = field s BuildNesting - 1L
        let frame = BuildStack + nesting * FrameFields
        let left = field s (frame + 1L)
        if left = 0L then setField s BuildNesting nesting
        else
            let entry = field s frame
            setField s frame (entry + CtabMemberBytes)
            setField s (frame + 1L) (left - 1L)
            valid <- countType s (read32 (field s BuildRaw + entry + 4L)) (field s (frame + 2L)) set
    valid

/// The number of nodes that DxBuildConstants needs for the table at BuildRaw, or -1 if it is malformed,
/// unsupported or too large
[<UnmanagedCallersOnly(EntryPoint = "DxCountConstants")>]
let countConstants (s: int64) : int64 =
    if not (checkHeader s) then -1L
    else
        let raw = field s BuildRaw
        let total = read32 (raw + 12L)
        let infos = raw + read32 (raw + 16L)
        let mutable valid = true
        let mutable i = 0L
        setField s BuildCount 0L
        setField s BuildNesting 0L
        while valid && i < total do
            let info = infos + i * CtabConstantBytes
            valid <- countConstant s (read32 (info + 12L)) (read16 (info + 4L))
            i <- i + 1L
        if valid then field s BuildCount else -1L

// --- building ---------------------------------------------------------------------------------------------

let nodeAt (s: int64) (index: int64) : int64 = field s BuildNodes + index * NodeBytes
let getNode (node: int64) (offset: int64) : int64 = read32 (node + offset)
let setNode (node: int64) (offset: int64) (value: int64) : unit = ptrWrite32 (node + offset) (int value)

/// The number of children: elements, or else members
let childCount (node: int64) : int64 =
    let elements = getNode node NodeElements
    if elements > 1L then elements else getNode node NodeMembers

/// Bytes of a register's default value
let defaultUnit (set: int64) : int64 = if set = SetBool then 4L else 16L

/// Write a node, except for its registers and default value. Returns false if its name or type is invalid.
let writeNode (s: int64) (node: int64) (name: int64) (offset: int64) (set: int64) (isElement: bool) : bool =
    if not (isString s name) || not (isType s offset set) then false
    else
        let raw = field s BuildRaw
        let at = raw + offset
        let rows = read16 (at + 4L)
        let columns = read16 (at + 6L)
        let elements = if isElement then 1L else read16 (at + 8L)
        ptrWrite64 (node + NodeName) (raw + name)
        setNode node NodeSet set
        setNode node NodeIndex 0L
        setNode node NodeCount 0L
        setNode node NodeClass (read16 at)
        setNode node NodeType (read16 (at + 2L))
        setNode node NodeRows rows
        setNode node NodeColumns columns
        setNode node NodeElements elements
        setNode node NodeMembers (read16 (at + 10L))
        setNode node NodeDataBytes (4L * rows * columns * elements)
        ptrWrite64 (node + NodeDefault) 0L
        ptrWrite64 (node + NodeChildren) 0L
        setNode node NodeTypeAt offset
        setNode node NodeFootprint 0L
        true

/// Append the children of a node. Returns false if one is invalid or if there is no room. The size that a
/// struct claims is not compared with its members; constants-set.inc adds those up itself.
let writeChildren (s: int64) (node: int64) : bool =
    let count = childCount node
    let isArray = getNode node NodeElements > 1L
    let first = field s BuildCount
    if count = 0L then true
    elif count > field s BuildCapacity - first then false
    else
        let raw = field s BuildRaw
        let set = getNode node NodeSet
        let offset = getNode node NodeTypeAt
        let name = ptrRead64 (node + NodeName) - raw
        let entries = raw + read32 (raw + offset + 12L) // only of a struct
        let mutable valid = true
        let mutable i = 0L
        setField s BuildCount (first + count)
        ptrWrite64 (node + NodeChildren) (nodeAt s first)
        while valid && i < count do
            let child = nodeAt s (first + i)
            if isArray then valid <- writeNode s child name offset set true
            else
                let entry = entries + i * CtabMemberBytes
                valid <- writeNode s child (read32 entry) (read32 (entry + 4L)) set false
            i <- i + 1L
        valid

/// Compute the footprint of a node from those of its children.
let writeFootprint (node: int64) : unit =
    let children = ptrRead64 (node + NodeChildren)
    let rows = getNode node NodeRows
    let columns = getNode node NodeColumns
    let shape = getNode node NodeClass
    if children = 0L then
        setNode node NodeFootprint
            (if getNode node NodeSet = SetBool then rows * columns
             elif shape = ClassMatrixRows then rows
             elif shape = ClassMatrixColumns then columns
             else 1L)
    else
        let count = childCount node
        let mutable sum = 0L
        let mutable i = 0L
        while i < count do
            sum <- sum + getNode (children + i * NodeBytes) NodeFootprint
            i <- i + 1L
        setNode node NodeFootprint sum

/// Give a constant its registers and default value. Returns false if the latter is not within the table.
let placeConstant (s: int64) (node: int64) (info: int64) : bool =
    let set = getNode node NodeSet
    let given = read16 (info + 8L)
    let footprint = getNode node NodeFootprint
    let count = if set = SetInt4 then given else smaller given footprint
    let value = read32 (info + 16L)
    setNode node NodeIndex (read16 (info + 6L))
    setNode node NodeCount count
    if value = 0L then true
    elif set = SetSampler || not (isInside s value (larger count footprint * defaultUnit set)) then false
    else
        ptrWrite64 (node + NodeDefault) (field s BuildRaw + value)
        true

/// Divide the registers and the default value of a node among its children. The registers end where those of
/// the node do, but default values are complete.
let placeChildren (node: int64) : unit =
    let children = ptrRead64 (node + NodeChildren)
    if children <> 0L then
        let count = childCount node
        let unitBytes = defaultUnit (getNode node NodeSet)
        let mutable index = getNode node NodeIndex
        let finish = index + getNode node NodeCount
        let mutable value = ptrRead64 (node + NodeDefault)
        let mutable i = 0L
        while i < count do
            let child = children + i * NodeBytes
            let footprint = getNode child NodeFootprint
            let used = smaller footprint (finish - index)
            setNode child NodeIndex index
            setNode child NodeCount used
            index <- index + used
            if value <> 0L then
                ptrWrite64 (child + NodeDefault) value
                value <- value + footprint * unitBytes
            i <- i + 1L

/// Build the nodes of the table at BuildRaw, which they point into. The constants come first, and children
/// after their parents. Returns 0 if the table is malformed, or if BuildCapacity nodes do not suffice.
[<UnmanagedCallersOnly(EntryPoint = "DxBuildConstants")>]
let buildConstants (s: int64) : int64 =
    if not (checkHeader s) then 0L
    else
        let raw = field s BuildRaw
        let total = read32 (raw + 12L)
        let infos = raw + read32 (raw + 16L)
        let mutable valid = total <= field s BuildCapacity
        let mutable i = 0L
        while valid && i < total do
            let info = infos + i * CtabConstantBytes
            valid <- writeNode s (nodeAt s i) (read32 info) (read32 (info + 12L)) (read16 (info + 4L)) false
            i <- i + 1L
        setField s BuildCount total
        i <- 0L
        while valid && i < field s BuildCount do
            valid <- writeChildren s (nodeAt s i)
            i <- i + 1L
        if valid then
            i <- field s BuildCount - 1L
            while i >= 0L do
                writeFootprint (nodeAt s i)
                i <- i - 1L
            i <- 0L
            while valid && i < total do
                valid <- placeConstant s (nodeAt s i) (infos + i * CtabConstantBytes)
                i <- i + 1L
            i <- 0L
            while valid && i < field s BuildCount do
                placeChildren (nodeAt s i)
                i <- i + 1L
        if valid then 1L else 0L
