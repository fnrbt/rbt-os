/// Programmable Direct3D 9 for the compact Win64 client: shader model 2 (vs_2_0, ps_2_0) and 3
/// objects, vertex declarations, shader constants, streams and event queries, without a heap.
///
/// programs.c owns the storage. `p` is the address of its struct State, `s` that of d3d9.c's.
/// Arguments are widened as described in D3d9.fs. An entry that changes how many objects the
/// application holds leaves the device references it owes in POwed for its thunk to settle.
module Programs

open D3d9

// --- struct State (programs.c asserts every offset) ----------------------------

/// By object kind - 1
[<Literal>]
let PVtables = 0L
/// IUnknown, then by object kind
[<Literal>]
let PIids = 32L
[<Literal>]
let PObjects = 40L
[<Literal>]
let PArena = 48L
[<Literal>]
let PVertices = 56L
[<Literal>]
let PVertexCapacity = 64L
[<Literal>]
let PVertexShader = 72L
[<Literal>]
let PPixelShader = 80L
[<Literal>]
let PDeclaration = 88L
[<Literal>]
let POwed = 96L
/// Shader validation: an instruction other than a definition or declaration was seen.
[<Literal>]
let PStarted = 104L
/// Shader validation: open flow control blocks, and their kinds in two bits each.
[<Literal>]
let PDepth = 112L
[<Literal>]
let PStack = 120L
/// Shader validation: bit sets of the registers that the shader defines itself. PDefinedBools also
/// has predicate, call and loop state from bit PredicateComponents: see DeferredComponents.
[<Literal>]
let PDefinedFloats = 128L
[<Literal>]
let PDefinedInts = 160L
[<Literal>]
let PDefinedBools = 168L
/// Inputs of the draw that advance per vertex. PInstanceInputs has the others.
[<Literal>]
let PInputCount = 176L
[<Literal>]
let PElementCount = 184L
[<Literal>]
let PIndexData = 192L
/// 2, 4, or 0 for a draw without indices
[<Literal>]
let PIndexSize = 200L
/// The arguments of ProgramDraw
[<Literal>]
let PDrawType = 208L
[<Literal>]
let PDrawBase = 216L
[<Literal>]
let PDrawLow = 224L
[<Literal>]
let PDrawVertices = 232L
[<Literal>]
let PDrawStart = 240L
[<Literal>]
let PDrawCount = 248L
[<Literal>]
let PDrawIndexed = 256L
[<Literal>]
let PDrawData = 264L
[<Literal>]
let PDrawStride = 272L
[<Literal>]
let PDrawIndices = 280L
[<Literal>]
let PDrawFormat = 288L
[<Literal>]
let PDrawOut = 296L
/// 16 x { buffer, offset, stride }. Entry 0 is unused: D3d9.fs has stream 0.
[<Literal>]
let PStreams = 304L
/// 16 x { address, stride, room, type }. The inputs that advance per vertex fill it from the
/// start, and those that advance per instance from the end: see instanceSource.
[<Literal>]
let PSources = 688L
/// u32[16]: the v registers of all inputs, ascending
[<Literal>]
let PLocations = 1200L
/// D3DVERTEXELEMENT9[14], the elements of the current FVF
[<Literal>]
let PFvfElements = 1264L
/// Shader constants, up to PStateBytes
[<Literal>]
let PConstantsVF = 1376L
[<Literal>]
let PConstantsPF = 5472L
/// i32[16][4] each
[<Literal>]
let PConstantsVI = 9056L
[<Literal>]
let PConstantsPI = 9312L
/// BOOL[16] each
[<Literal>]
let PConstantsVB = 9568L
[<Literal>]
let PConstantsPB = 9632L
/// The end of the constants, which programReset clears. What follows, except for PFrequencies
/// and PGeometry, describes the draw being packed, and its tables.
[<Literal>]
let PStateBytes = 9696L
/// u32[PackSlots]: the packed vertex of each corner
[<Literal>]
let PPackedIndices = 9696L
/// i64[PackSlots]: the vertex number of each packed vertex
[<Literal>]
let PPackedNumbers = 9704L
/// u32[PackSlots]: by the low bits of a vertex number, the packed vertex that last had them
[<Literal>]
let PPackedSlots = 9712L
[<Literal>]
let PPackedVertexCount = 9720L
/// 0 if the packed vertices are a triangle list already
[<Literal>]
let PPackedIndexCount = 9728L
/// u32[MaxStreams]: the application's stream frequencies, 1 by default. d3d9.c sets them.
[<Literal>]
let PFrequencies = 9736L
/// Bit set of the v registers that advance per instance, and their number
[<Literal>]
let PInstanceMask = 9800L
[<Literal>]
let PInstanceInputs = 9808L
[<Literal>]
let PInstanceCount = 9816L
/// i64[16]: how many instances share a record, for each input that advances per instance
[<Literal>]
let PDivisors = 9824L
/// The entry of PGeometry that the last draw matched, or -1
[<Literal>]
let PGeometryHit = 9952L
/// struct Geometry[GeometrySlots]: packed geometry that Engine.fs keeps
[<Literal>]
let PGeometry = 9960L
/// struct Geometry: the key of the draw being packed
[<Literal>]
let PCandidate = 9968L
/// uint64[4096]: 2-hit cross-frame admission filter for geometry leases
[<Literal>]
let PSeenGeo = 10720L
[<Literal>]
let PSeenFrame = 10728L
[<Literal>]
let PCurFrame = 10736L
/// O(1) shader-pair validation & vertex-input resolution caches + mutation generation (programs.c asserts offsets)
[<Literal>]
let PShaderGen = 10744L
[<Literal>]
let PLastValidVs = 10752L
[<Literal>]
let PLastValidPs = 10760L
[<Literal>]
let PLastResVs = 10768L
[<Literal>]
let PLastResDecl = 10776L
[<Literal>]
let PLastResFvf = 10784L
[<Literal>]
let PLastResCount = 10792L
[<Literal>]
let PLastResElems = 10800L
[<Literal>]
let PLastResRegs = 10928L

[<Literal>]
let GeometrySlots = 8192L
[<Literal>]
let GeometryProbe = 64L

// --- struct Geometry. Engine.fs writes the first two fields: a handle, 0 for a free entry, and an age.

[<Literal>]
let GeometryBytes = 752L
[<Literal>]
let GeometryVertexCount = 16L
[<Literal>]
let GeometryIndexCount = 24L
/// The key starts with a copy of PDrawType .. PDrawCount, and ends with the last input used.
[<Literal>]
let GeometryKey = 32L
[<Literal>]
let GeometryDrawBytes = 48L
[<Literal>]
let GeometryInputCount = 80L
/// Buffers are named by their offset in the table of D3d9.fs.
[<Literal>]
let GeometryIndexBuffer = 88L
[<Literal>]
let GeometryIndexVersion = 96L
[<Literal>]
let GeometryIndexFormat = 104L
/// 16 x { buffer, version, offset, stride, type }
[<Literal>]
let GeometryInputs = 112L
[<Literal>]
let GeometryInputBytes = 40L
[<Literal>]
let InputVersion = 8L
[<Literal>]
let InputOffset = 16L
[<Literal>]
let InputStride = 24L
[<Literal>]
let InputType = 32L

/// Bits 30 and 31 of a stream frequency: D3DSTREAMSOURCE_INDEXEDDATA and _INSTANCEDATA
[<Literal>]
let FrequencyIndexed = 1L
[<Literal>]
let FrequencyInstance = 2L
/// The other bits: the number of instances, or the divisor
[<Literal>]
let FrequencyValue = 0x3FFFFFFFL
/// Most corners of a draw, over all instances
[<Literal>]
let MaxDrawWork = 2147483648L

/// A power of two, and at least the corners of the largest draw: PVertexCapacity / 16
[<Literal>]
let PackSlots = 65536L

[<Literal>]
let SlotBytes = 24L
[<Literal>]
let SlotOffset = 8L
[<Literal>]
let SlotStride = 16L
[<Literal>]
let SourceBytes = 32L
[<Literal>]
let SourceStride = 8L
/// The largest offset from the source's address at which an element can still start
[<Literal>]
let SourceRoom = 16L
[<Literal>]
let SourceType = 24L

// --- struct Object -------------------------------------------------------------

[<Literal>]
let ObjectStride = 176L
[<Literal>]
let ORefs = 8L
/// Device bindings. They keep the object alive but hold no device reference.
[<Literal>]
let OBound = 16L
/// 0 is a free entry.
[<Literal>]
let OKind = 24L
/// Arena block of the shader code, or of the declaration with its end marker. In a shader's,
/// ODefinitions bytes for `specialize` to fill come between the version and the other tokens.
[<Literal>]
let OOffset = 32L
[<Literal>]
let OLength = 40L
/// Shader: declared v registers. ps_2_0: declared t registers, and v registers from bit
/// ColorVaryings. Declaration: has pretransformed positions.
/// Shader model 3 also has here, for the varyings that either stage declares (see varyingSlot):
///   16..55  the o or v register of each slot, in four bits. It counts only if OOutputs has a mask.
///   56..59  PositionRegister: one more than the o register of POSITION0, or 0 without one
///   60      PackedVaryings: several semantics share a register
[<Literal>]
let OInputs = 48L
/// Vertex shader: declared o registers. Pixel shader: declared vPos and vFace.
/// vs_2_0: written oT registers, oD registers from bit ColorVaryings, oFog in bit FogVarying, and the
/// components of oPos from bit PositionComponents. The first two match OInputs of a ps_2_0 shader,
/// which cannot read oFog.
/// Shader model 3, both stages: bits 16..55 have the component mask of each varying slot, in four
/// bits, or 0 if the slot is not declared.
[<Literal>]
let OOutputs = 56L
/// Shader: declared s registers of its own stage in bits 0..15. A pixel shader has those that are
/// cubes again from bit CubeSamplers. While it is validated, the cubes that a lookup so far has
/// sampled are from bit CubeUses, which is 0 afterwards.
[<Literal>]
let OSamplers = 64L
/// One more than the highest c register that the shader reads but does not define, or 0 if there
/// is none. With relative addressing it may read them all: 256.
[<Literal>]
let OConstants = 72L
/// Shader: number of v registers. Declaration: number of elements. Query: issued.
[<Literal>]
let OCount = 80L
/// Pixel shader: written oC registers
[<Literal>]
let OColors = 88L
/// u32[16]: usage | usage index << 8 of each v register of a vertex shader. ps_2_0: the component mask
/// of each declared register, by its bit in OInputs.
[<Literal>]
let OSemantics = 96L
/// Shader: bit set of the i and b registers that it reads but does not define. Bit n is i#n,
/// ExternalBools + n is b#n, and ExternalLoops + n is also set if a LOOP reads i#n.
[<Literal>]
let OExternals = 160L
[<Literal>]
let ODefinitions = 168L

[<Literal>]
let CubeUses = 16L
[<Literal>]
let CubeSamplers = 32L
[<Literal>]
let ColorVaryings = 8L
/// Only for vs_2_0: in shader model 3 this bit of OOutputs is o10.
[<Literal>]
let FogVarying = 10L
[<Literal>]
let PositionComponents = 16L
/// In PDefinedBools, above the 16 b registers
[<Literal>]
let PredicateComponents = 16L
[<Literal>]
let ExternalBools = 16L
[<Literal>]
let ExternalLoops = 32L
/// Bytes of a DEFI and of a DEFB instruction
[<Literal>]
let IntegerDefinitionBytes = 24L
[<Literal>]
let BooleanDefinitionBytes = 12L

[<Literal>]
let KindVertexShader = 1L
[<Literal>]
let KindPixelShader = 2L
[<Literal>]
let KindDeclaration = 3L
[<Literal>]
let KindQuery = 4L

[<Literal>]
let MaxObjects = 4096L
[<Literal>]
let ProgramArenaBytes = 4194304L
[<Literal>]
let MaxShaderBytes = 65536L
[<Literal>]
let MaxStreams = 16L
[<Literal>]
let MaxElements = 64L
[<Literal>]
let ElementBytes = 8L

let accept (condition: bool) : int = if condition then Ok else InvalidCall

// --- objects and lifetime --------------------------------------------------------

let objectAt (p: int64) (index: int64) : int64 = get p PObjects + index * ObjectStride

let isObject (p: int64) (o: int64) (kind: int64) : bool =
    let offset = o - get p PObjects
    offset >= 0L && offset < MaxObjects * ObjectStride && offset % ObjectStride = 0L && get o OKind = kind

/// A cleared table entry, still free, or 0.
let findObject (p: int64) : int64 =
    let mutable i = 0L
    while i < MaxObjects && get (objectAt p i) OKind <> 0L do
        i <- i + 1L
    if i = MaxObjects then 0L
    else
        let o = objectAt p i
        let mutable field = 0L
        while field < ObjectStride do
            put o field 0L
            field <- field + 8L
        o

/// Arena space (first fit), or -1.
let placeObject (p: int64) (size: int64) : int64 =
    let needed = (size + 15L) &&& -16L
    let mutable offset = 0L
    let mutable i = 0L
    while i < MaxObjects do
        let o = objectAt p i
        let start = get o OOffset
        let finish = start + ((get o OLength + 15L) &&& -16L)
        if get o OKind <> 0L && start < offset + needed && offset < finish then
            offset <- finish
            i <- 0L
        else i <- i + 1L
    if offset + needed > ProgramArenaBytes then -1L else offset

/// References the application holds on an object, taken together, hold one on the device.
let addObjectRef (p: int64) (o: int64) : int64 =
    let refs = get o ORefs + 1L
    if refs = 1L then put p POwed (get p POwed + 1L)
    put o ORefs refs
    refs

let invalidateProgramCaches (p: int64) (bumpGen: bool) : unit =
    put p PLastValidVs 0L
    put p PLastValidPs 0L
    put p PLastResVs 0L
    put p PLastResCount 0L
    if bumpGen then put p PShaderGen (get p PShaderGen + 1L)

let freeIfUnused (p: int64) (o: int64) : unit =
    if get o ORefs = 0L && get o OBound = 0L then
        let kind = get o OKind
        put o OKind 0L
        invalidateProgramCaches p (kind = KindVertexShader || kind = KindPixelShader)

/// Give a completed entry to the application.
let publish (p: int64) (o: int64) (kind: int64) (out: int64) : unit =
    ptrWrite64 o (get p (PVtables + (kind - 1L) * 8L))
    put o OKind kind
    addObjectRef p o |> ignore
    ptrWrite64 out o

let bindObject (p: int64) (field: int64) (o: int64) : unit =
    let old = get p field
    if o <> 0L then put o OBound (get o OBound + 1L)
    put p field o
    if old <> 0L then
        put old OBound (get old OBound - 1L)
        freeIfUnused p old

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramAddRef")>]
let programAddRef (p: int64) (o: int64) : int64 = addObjectRef p o

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramRelease")>]
let programRelease (p: int64) (o: int64) : int64 =
    let refs = get o ORefs
    if refs = 0L then 0L // Over-released, but still bound.
    else
        put o ORefs (refs - 1L)
        if refs = 1L then
            freeIfUnused p o
            put p POwed (get p POwed - 1L)
        refs - 1L

let sameGuid (a: int64) (b: int64) : bool =
    ptrRead64 a = ptrRead64 b && ptrRead64 (a + 8L) = ptrRead64 (b + 8L)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramQuery")>]
let programQuery (p: int64) (o: int64) (iid: int64) (out: int64) : int =
    if out = 0L then BadPointer
    else
        ptrWrite64 out 0L
        let iids = get p PIids
        if iid = 0L then BadPointer
        elif sameGuid iid (ptrRead64 iids) || sameGuid iid (ptrRead64 (iids + get o OKind * 8L)) then
            addObjectRef p o |> ignore
            ptrWrite64 out o
            Ok
        else NoInterface

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramGetDevice")>]
let programGetDevice (p: int64) (device: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        ptrWrite64 out device
        put p POwed (get p POwed + 1L)
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramSetShader")>]
let programSetShader (p: int64) (kind: int64) (o: int64) : int =
    if o <> 0L && not (isObject p o kind) then InvalidCall
    else
        bindObject p (if kind = KindVertexShader then PVertexShader else PPixelShader) o
        Ok

/// The binding of an object kind: a shader or the declaration.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramGetBinding")>]
let programGetBinding (p: int64) (kind: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        let field =
            if kind = KindVertexShader then PVertexShader
            elif kind = KindPixelShader then PPixelShader
            else PDeclaration
        let o = get p field
        if o <> 0L then addObjectRef p o |> ignore
        ptrWrite64 out o
        Ok

/// The stages that have a shader: 1 for vertex, 2 for pixel (ProgramVertex and ProgramPixel)
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramActive")>]
let programActive (p: int64) : int =
    (if get p PVertexShader <> 0L then 1 else 0) ||| (if get p PPixelShader <> 0L then 2 else 0)

// --- shader validation -----------------------------------------------------------
// The tokens are checked for structure, register use and nesting, so that whoever
// translates them can walk them safely. Which arithmetic is supported is up to them.
// `version` is the shader's version token, which gives its stage and shader model.

let isPixel (version: int64) : bool = (version >>> 16) = 0xFFFFL
let isModel2 (version: int64) : bool = (version &&& 0xFFFFL) = 0x200L

let registerType (token: int64) : int64 = ((token >>> 28) &&& 7L) ||| ((token >>> 8) &&& 0x18L)
let registerNumber (token: int64) : int64 = token &&& 0x7FFL
let isParameter (token: int64) : bool = (token &&& 0x80000000L) <> 0L
let isRelative (token: int64) : bool = (token &&& 0x2000L) <> 0L

let hasBit (set: int64) (n: int64) : bool = ((get (set + (n >>> 6) * 8L) 0L >>> int (n &&& 63L)) &&& 1L) <> 0L
let setBit (set: int64) (n: int64) : unit =
    let word = set + (n >>> 6) * 8L
    ptrWrite64 word (ptrRead64 word ||| (1L <<< int (n &&& 63L)))

let tempLimit (version: int64) : int64 = 32L
let floatLimit (version: int64) : int64 =
    if not (isPixel version) then 256L elif isModel2 version then 32L else 224L
/// Registers of an input type: v, or t in ps_2_0
let inputLimit (version: int64) (kind: int64) : int64 =
    if not (isPixel version) then 16L
    elif not (isModel2 version) then 10L
    elif kind = 3L then 8L
    else 2L

/// s registers; vs_2_0 has none.
let samplerLimit (version: int64) : int64 =
    if isPixel version then 16L elif isModel2 version then 0L else 4L

/// The bit of an input register in OInputs
let inputBit (version: int64) (kind: int64) (n: int64) : int64 =
    if isPixel version && isModel2 version && kind = 1L then ColorVaryings + n else n

/// Are these consecutive registers of a type inputs that the shader declares?
let declaresInputs (o: int64) (version: int64) (kind: int64) (n: int64) (rows: int64) : bool =
    let wanted = (1L <<< int rows) - 1L
    (kind = 1L || (kind = 3L && isPixel version && isModel2 version)) &&
    n + rows <= inputLimit version kind &&
    ((get o OInputs >>> int (inputBit version kind n)) &&& wanted) = wanted

/// Instructions of shader model 3 that vs_2_0 or ps_2_0 lacks
let needsModel3 (pixel: bool) (op: int64) : bool =
    op = 41L || op = 44L || op = 45L || (op >= 93L && op <= 96L) || // IFC, BREAK, BREAKC, TEXLDD, SETP, TEXLDL, BREAKP
    // All flow control and subroutines, DSX, DSY
    (pixel && ((op >= 25L && op <= 30L) || (op >= 38L && op <= 43L) || op = 91L || op = 92L))

/// Destinations * 8 + sources of an instruction, -1 if this stage of the shader model does not
/// have it, or -2 for subroutines.
let operandShape (version: int64) (op: int64) (length: int64) : int64 =
    let pixel = isPixel version
    if isModel2 version && needsModel3 pixel op then -1L
    // SINCOS with its two coefficients, and SGN with its two temporaries
    elif isModel2 version && (op = 37L || (op = 34L && not pixel)) then 11L
    elif op = 0L || op = 29L || op = 39L || (op >= 42L && op <= 44L) then 0L // NOP, ENDLOOP, ENDREP, ELSE, ENDIF, BREAK
    elif op = 25L || op = 26L || op = 28L || op = 30L then -2L      // CALL, CALLNZ, RET, LABEL
    elif op = 38L || op = 40L || op = 96L then 1L                   // REP, IF, BREAKP
    elif op = 27L || op = 41L || op = 45L then 2L                   // LOOP, IFC, BREAKC
    elif op = 1L || op = 6L || op = 7L || op = 14L || op = 15L || op = 19L ||
         (op >= 35L && op <= 37L) then 9L // MOV, RCP, RSQ, EXP, LOG, FRC, ABS, NRM, SINCOS
    elif op = 2L || op = 3L || op = 5L || (op >= 8L && op <= 11L) || (op >= 20L && op <= 24L) ||
         op = 32L || op = 33L || op = 94L then 10L // ADD, SUB, MUL, DP3, DP4, MIN, MAX, M4x4 .. M3x2, POW, CRS, SETP
    elif op = 4L || op = 18L then 11L // MAD, LRP
    elif pixel then
        if op = 65L then 8L                         // TEXKILL
        elif op = 91L || op = 92L then 9L           // DSX, DSY
        elif op = 66L || op = 95L then 10L          // TEXLD, TEXLDL
        elif op = 88L || op = 90L then 11L          // CMP, DP2ADD
        elif op = 93L then 12L                      // TEXLDD
        else -1L
    elif op = 16L || op = 46L || op = 78L || op = 79L then 9L // LIT, MOVA, EXPP, LOGP
    elif op = 12L || op = 13L || op = 17L || op = 95L then 10L // SLT, SGE, DST, TEXLDL
    // SGN: assemblers differ in whether they keep its two unused shader model 2 temporaries.
    elif op = 34L then (if length >= 4L then 11L else 9L)
    else -1L

/// Are the instruction's control bits valid? Only comparisons and TEXLD have any.
let validControls (op: int64) (controls: int64) : bool =
    if op = 41L || op = 45L || op = 94L then controls >= 1L && controls <= 6L
    elif op = 66L then controls <= 2L
    else controls = 0L

/// Consecutive registers read by a source: matrix macros read one per row.
let sourceRows (op: int64) (index: int64) : int64 =
    if index <> 1L || op < 20L || op > 24L then 1L
    elif op = 20L || op = 22L then 4L
    elif op = 24L then 2L
    else 3L

/// All definitions precede the reads, so what is not defined yet is the application's to set.
let checkFloatConstant (p: int64) (o: int64) (version: int64) (n: int64) (rows: int64) (relative: bool) : int =
    let hardLimit = floatLimit version
    let defLimit = if isPixel version then 224L else hardLimit
    if n + rows > defLimit || (relative && (isPixel version || n + rows > hardLimit)) then InvalidCall
    elif relative then
        put o OConstants hardLimit
        Ok
    else
        let mutable i = n
        let mutable ok = true
        while i < n + rows do
            if not (hasBit (p + PDefinedFloats) i) then
                if i >= hardLimit then ok <- false
                else put o OConstants (most (get o OConstants) (i + 1L))
            i <- i + 1L
        if ok then Ok else InvalidCall

/// D3DSPSM of a source: 0 is none, 13 is NOT.
let sourceModifier (token: int64) : int64 = (token >>> 24) &&& 15L
let hasReserved (token: int64) : bool = (token &&& 0xC000L) <> 0L

/// The count, start and step of a REP or LOOP. Neither takes a swizzle or a modifier. All
/// definitions precede it, so what is not defined yet is the application's to set.
let checkInteger (p: int64) (o: int64) (op: int64) (token: int64) : int =
    let n = registerNumber token
    if registerType token <> 7L || isRelative token || hasReserved token || n >= 16L ||
       (token &&& 0xFFF0000L) <> 0xE40000L then InvalidCall
    else
        if not (hasBit (p + PDefinedInts) n) then
            setBit (o + OExternals) n
            if op = 27L then setBit (o + OExternals) (ExternalLoops + n)
        Ok

/// The condition of an IF or CALLNZ, which only NOT can modify
let checkBoolean (p: int64) (o: int64) (token: int64) : int =
    let n = registerNumber token
    let modifier = sourceModifier token
    if registerType token <> 14L || isRelative token || hasReserved token || n >= 16L ||
       (modifier <> 0L && modifier <> 13L) then InvalidCall
    else
        if not (hasBit (p + PDefinedBools) n) then setBit (o + OExternals) (ExternalBools + n)
        Ok

/// Sources of which shader model 2 reads one component, which a replicate swizzle must select
let isScalarSource (op: int64) (index: int64) : bool =
    op = 32L || // both of POW
    (index = 0L && (op = 6L || op = 7L || op = 14L || op = 15L || op = 37L || op = 78L || op = 79L)) || // RCP, RSQ, EXP, LOG, SINCOS, EXPP, LOGP
    (index = 2L && op = 90L) // DP2ADD

let isReplicate (token: int64) : bool =
    ((token >>> 16) &&& 255L) = ((token >>> 16) &&& 3L) * 0x55L

// PDefinedBools while a shader is validated:
//   0..15   b registers with a DEFB
//   16..19  PredicateComponents: components of p0 that a SETP so far has written
//   20..23  DeferredComponents: those read after a CALL that no SETP had written yet
//   24      SeenCall: an unconditional CALL came earlier in the token stream
//   25..28  InheritedLoops: the loop context (see loopContext) of the function being walked
[<Literal>]
let DeferredComponents = 20L
[<Literal>]
let SeenCall = 24L
[<Literal>]
let InheritedLoops = 25L
/// The bits below InheritedLoops
[<Literal>]
let BelowInheritedLoops = 0x1FFFFFFL

/// Is this p0, plain or with NOT, reading only components that an earlier SETP in the token stream
/// wrote? That is not flow analysis: the SETP may be in a branch. After a CALL, the SETP may also
/// come later, as functions follow their calls: this then records the components for checkShader
/// to require at the END. `mask` has the components that the instruction writes, which are those
/// that an identity swizzle reads. If it is 0, the predicate must be a scalar.
let validPredicate (p: int64) (token: int64) (mask: int64) : bool =
    let modifier = sourceModifier token
    let swizzle = (token >>> 16) &&& 255L
    let needed =
        if isReplicate token then 1L <<< int (swizzle &&& 3L) elif swizzle = 0xE4L then mask else 0L
    if registerType token <> 19L || registerNumber token <> 0L || isRelative token || hasReserved token ||
       (modifier <> 0L && modifier <> 13L) || needed = 0L then false
    else
        let state = get p PDefinedBools
        let unwritten = needed - ((state >>> int PredicateComponents) &&& needed)
        if unwritten = 0L then true
        elif hasBit (p + PDefinedBools) SeenCall then
            put p PDefinedBools (state ||| (unwritten <<< int DeferredComponents))
            true
        else false

/// Did the whole shader write the components of p0 that validPredicate deferred?
let writesDeferred (p: int64) : bool =
    let state = get p PDefinedBools
    let deferred = (state >>> int DeferredComponents) &&& 15L
    ((state >>> int PredicateComponents) &&& deferred) = deferred

/// Does shader model 2 allow the instruction to write these components?
let validWriteMask2 (op: int64) (mask: int64) : bool =
    if op = 37L then mask <= 3L                                                       // SINCOS: x, y
    elif op = 33L then mask <= 7L                                                     // CRS: x, y, z
    elif op >= 20L && op <= 24L then mask < (1L <<< int (sourceRows op 1L)) // one per matrix row
    else true

let checkSource (p: int64) (o: int64) (version: int64) (op: int64) (index: int64) (token: int64) : int =
    let pixel = isPixel version
    let model2 = isModel2 version
    let kind = registerType token
    let n = registerNumber token
    let relative = isRelative token
    let rows = sourceRows op index
    // Shader model 2 addresses only c registers, and has no modifier but negation. checkBoolean
    // has its own rule for the condition of an IF.
    if model2 && (hasReserved token || (relative && kind <> 2L) || (op <> 40L && sourceModifier token > 1L) ||
                  (isScalarSource op index && not (isReplicate token))) then
        InvalidCall
    elif index = 1L && (op = 66L || op = 93L || op = 95L) then
        // Only shader model 3 can swizzle the result, and none can modify the sampler.
        accept (kind = 10L && not relative && n < samplerLimit version && hasBit (o + OSamplers) n &&
                not (hasReserved token) && sourceModifier token = 0L &&
                (not model2 || (token &&& 0xFF0000L) = 0xE40000L))
    // The coefficients of SINCOS have prescribed values, which the renderer does not read. So they
    // do not count as constants that the application must supply.
    elif model2 && op = 37L && index > 0L then
        accept (kind = 2L && not relative && n < (if pixel then 224L else floatLimit version) && sourceModifier token = 0L)
    elif model2 && op = 34L && index > 0L then accept (kind = 0L && n < tempLimit version)
    elif op = 38L || (op = 27L && index = 1L) then checkInteger p o op token
    elif op = 27L then
        accept (kind = 15L && n = 0L && not relative && not (hasReserved token) && sourceModifier token = 0L)
    elif op = 96L || (op = 40L && kind = 19L) then accept (not model2 && validPredicate p token 0L)
    elif op = 40L then checkBoolean p o token
    elif kind = 0L then accept (not relative && n + rows <= tempLimit version)
    elif kind = 1L || kind = 3L then accept (declaresInputs o version kind n rows)
    elif kind = 2L then checkFloatConstant p o version n rows relative
    elif kind = 15L then accept (not model2 && n = 0L && not relative)
    elif kind = 17L then accept (not model2 && pixel && n < 2L && not relative && hasBit (o + OOutputs) n)
    else InvalidCall

/// The outputs of vs_2_0, which it writes without declaring them
let checkVertexOutput2 (o: int64) (kind: int64) (n: int64) (mask: int64) : int =
    if kind = 4L && n = 0L then
        put o OOutputs (get o OOutputs ||| (mask <<< int PositionComponents))
        Ok
    // The factor is the x component, alone or as part of a full write.
    elif kind = 4L && n = 1L && (mask = 1L || mask = 15L) then
        setBit (o + OOutputs) FogVarying
        Ok
    elif kind = 4L && n < 3L then NotAvailable // oPts, and oFog with any other mask
    elif kind = 5L && n < 2L then
        setBit (o + OOutputs) (ColorVaryings + n)
        Ok
    elif kind = 6L && n < 8L then
        setBit (o + OOutputs) n
        Ok
    else InvalidCall

let checkDestination (p: int64) (o: int64) (version: int64) (op: int64) (token: int64) : int =
    let pixel = isPixel version
    let model2 = isModel2 version
    let kind = registerType token
    let n = registerNumber token
    let relative = isRelative token
    let mask = (token >>> 16) &&& 15L
    if mask = 0L then InvalidCall
    // Shader model 2 has no shift here and no centroid. ps_2_0 has saturation and partial precision.
    elif model2 && (relative || hasReserved token ||
                    (token &&& (if pixel then 0xFC00000L else 0xFF00000L)) <> 0L) then InvalidCall
    // TEXKILL has no result to saturate, and oDepth is its x component.
    elif model2 && (not (validWriteMask2 op mask) || (op = 65L && (token &&& 0x100000L) <> 0L) ||
                    (pixel && kind = 9L && (mask &&& 1L) = 0L)) then InvalidCall
    // A vertex texture fetch can saturate, but has no shift, partial precision or centroid.
    elif op = 95L && not pixel && (hasReserved token || (token &&& 0xF600000L) <> 0L) then InvalidCall
    elif op = 94L then
        // SETP writes p0, without a shift, modifiers or reserved bits.
        if kind <> 19L || n <> 0L || relative || hasReserved token || (token &&& 0xFF00000L) <> 0L then InvalidCall
        else
            put p PDefinedBools (get p PDefinedBools ||| (mask <<< int PredicateComponents))
            Ok
    elif op = 46L then accept (kind = 3L && n = 0L && not relative)  // MOVA writes a0.
    elif kind = 0L then accept (n < tempLimit version && not relative)
    elif op = 65L then accept (not relative && declaresInputs o version kind n 1L)
    elif model2 && not pixel then checkVertexOutput2 o kind n mask
    elif pixel then
        // ps_2_0 cannot write part of a color.
        if relative || (model2 && kind = 8L && mask <> 15L) then InvalidCall
        elif kind = 8L && n < 2L then
            setBit (o + OColors) n
            Ok
        elif kind = 8L && n < 4L then NotAvailable // There are two render targets.
        else accept (kind = 9L && n = 0L)
    else accept (kind = 6L && n < 12L && hasBit (o + OOutputs) n)

/// How many LOOPs, and REPs if those count too, are open in the function being walked?
let openLoops (p: int64) (orRep: bool) : int64 =
    let depth = get p PDepth
    let stack = get p PStack
    let mutable count = 0L
    let mutable i = 0L
    while i < depth do
        let block = (stack >>> int (i * 2L)) &&& 3L
        if block = 3L || (block = 0L && orRep) then count <- count + 1L
        i <- i + 1L
    count

/// LOOPs and REPs that can be open at once, over all active functions
let loopLimit (version: int64) : int64 = if isModel2 version then 1L else 4L

/// In a loop context: every path has a LOOP, so that aL exists.
[<Literal>]
let LoopCounter = 8L

/// The loops around an instruction, including those around the calls of its function: LoopCounter,
/// and in the low three bits the most LOOPs and REPs on any path to it
let loopContext (p: int64) : int64 =
    let inherited = get p PDefinedBools >>> int InheritedLoops
    ((inherited &&& 7L) + openLoops p true) |||
    (if openLoops p false > 0L then LoopCounter else inherited &&& LoopCounter)

/// The context of a function with calls in both of these
let joinLoopContexts (a: int64) (b: int64) : int64 =
    most (a &&& 7L) (b &&& 7L) ||| (a &&& b &&& LoopCounter)

/// The token after a relative parameter: aL inside a LOOP, or a0 in a vertex shader.
let validAddress (p: int64) (version: int64) (token: int64) : bool =
    let kind = registerType token
    let swizzle = (token >>> 16) &&& 255L
    isParameter token && not (isRelative token) && registerNumber token = 0L &&
    (if kind = 15L then (loopContext p &&& LoopCounter) <> 0L else kind = 3L && not (isPixel version)) &&
    // Shader model 2: aL, or one component of a0
    (not (isModel2 version) ||
     (not (hasReserved token) && sourceModifier token = 0L &&
      (kind = 15L || swizzle = (swizzle &&& 3L) * 0x55L)))

/// Track flow control blocks: 0 REP, 1 IF, 2 ELSE, 3 LOOP.
let checkNesting (p: int64) (version: int64) (op: int64) : int =
    let depth = get p PDepth
    let stack = get p PStack
    let top = if depth = 0L then -1L else stack &&& 3L
    if op = 27L || op = 38L || op = 40L || op = 41L then
        // All calls of a function precede it, so the loops around them are known here.
        if depth = 24L || (op <= 38L && (loopContext p &&& 7L) >= loopLimit version) then InvalidCall
        else
            put p PStack ((stack <<< 2) ||| (if op = 27L then 3L elif op = 38L then 0L else 1L))
            put p PDepth (depth + 1L)
            Ok
    elif op = 42L then
        put p PStack (stack + 1L)
        accept (top = 1L)
    elif op = 29L || op = 39L || op = 43L then
        put p PStack (stack >>> 2)
        put p PDepth (depth - 1L)
        accept (if op = 29L then top = 3L elif op = 39L then top = 0L else top = 1L || top = 2L)
    // A function cannot break its caller's loop.
    elif op = 44L || op = 45L || op = 96L then accept (openLoops p true > 0L)
    else Ok

let checkOperands (p: int64) (o: int64) (version: int64) (at: int64) (op: int64) (length: int64)
                  (predicated: bool) (shape: int64) : int =
    let destinations = shape >>> 3
    let finish = at + 4L + length * 4L
    // The predicate follows the destination.
    let first = destinations + (if predicated then 1L else 0L)
    let operands = first + (shape &&& 7L)
    let mutable cursor = at + 4L
    let mutable result = Ok
    let mutable i = 0L
    while result = Ok && i < operands do
        if cursor >= finish then result <- InvalidCall
        else
            let token = read32 cursor
            let relative = isRelative token
            if not (isParameter token) || (relative && cursor + 8L > finish) then result <- InvalidCall
            elif relative && not (validAddress p version (read32 (cursor + 4L))) then result <- InvalidCall
            elif i < destinations then result <- checkDestination p o version op token
            elif i < first then
                result <- accept (validPredicate p token ((read32 (at + 4L) >>> 16) &&& 15L))
            else result <- checkSource p o version op (i - first) token
            cursor <- cursor + (if relative then 8L else 4L)
            i <- i + 1L
    if result = Ok && cursor <> finish then InvalidCall else result

/// DEF, DEFI and DEFB. ps_2_0 has only DEF.
let checkDefinition (p: int64) (version: int64) (at: int64) (op: int64) (length: int64) : int =
    if length <> (if op = 47L then 2L else 5L) || (op <> 81L && isPixel version && isModel2 version) then InvalidCall
    else
        let token = read32 (at + 4L)
        let n = registerNumber token
        let kind = if op = 81L then 2L elif op = 48L then 7L else 14L
        let limit = if op = 81L then (if isPixel version then 224L else floatLimit version) else 16L
        if not (isParameter token) || isRelative token || registerType token <> kind || n >= limit then InvalidCall
        // A full write mask, no modifiers and no reserved bits
        elif isModel2 version && (token &&& 0xFFFC000L) <> 0xF0000L then InvalidCall
        else
            setBit (p + (if op = 81L then PDefinedFloats elif op = 48L then PDefinedInts else PDefinedBools)) n
            Ok

/// Does a vertex shader already declare an input with this semantic?
let hasSemantic (o: int64) (semantic: int64) : bool =
    let mutable found = false
    let mutable n = 0L
    while n < 16L do
        if hasBit (o + OInputs) n && read32 (o + OSemantics + n * 4L) = semantic then found <- true
        n <- n + 1L
    found

// Varyings of shader model 3, in the bits of OInputs and OOutputs described there
[<Literal>]
let VaryingSlots = 10L
/// Bits 16..55
[<Literal>]
let VaryingFields = 0xFFFFFFFFFF0000L
[<Literal>]
let PositionRegister = 56L
[<Literal>]
let PackedVaryings = 0x1000000000000000L

/// TEXCOORD0..7 have slots 0..7, and COLOR0..1 have 8 and 9. The renderer has no others: -1.
let varyingSlot (usage: int64) (index: int64) : int64 =
    if usage = 5L && index < 8L then index
    elif usage = 10L && index < 2L then 8L + index
    else -1L

/// The four bits of a varying slot in OInputs or OOutputs
let varyingField (fields: int64) (slot: int64) : int64 = (fields >>> int (16L + slot * 4L)) &&& 15L

/// The components of a varying register that earlier declarations of the shader took
let usedComponents (o: int64) (n: int64) : int64 =
    let registers = get o OInputs
    let masks = get o OOutputs
    // POSITION0 always has all four.
    let mutable used = if ((registers >>> int PositionRegister) &&& 15L) = n + 1L then 15L else 0L
    let mutable slot = 0L
    while slot < VaryingSlots do
        if varyingField registers slot = n then used <- used ||| varyingField masks slot
        slot <- slot + 1L
    used

/// A vs_3_0 output or ps_3_0 input. Different semantics may share a register, but no component.
let checkVarying (o: int64) (version: int64) (info: int64) (token: int64) : int =
    let pixel = isPixel version
    let n = registerNumber token
    let mask = (token >>> 16) &&& 15L
    let usage = info &&& 31L
    let index = (info >>> 16) &&& 15L
    let slot = varyingSlot usage index
    let registers = get o OInputs
    let used = usedComponents o n
    // The only modifiers are those of a pixel shader, for partial precision and centroid sampling.
    if n >= (if pixel then inputLimit version 1L else 12L) || usage > 13L || (info &&& 0x7FF0FFE0L) <> 0L ||
       hasReserved token || (token &&& (if pixel then 0xF900000L else 0xFF00000L)) <> 0L ||
       mask = 0L || (used &&& mask) <> 0L then InvalidCall
    elif not pixel && usage = 0L && index = 0L then
        if mask <> 15L || ((registers >>> int PositionRegister) &&& 15L) <> 0L then InvalidCall
        else
            put o OInputs (registers ||| ((n + 1L) <<< int PositionRegister))
            setBit (o + OOutputs) n
            Ok
    elif slot >= 0L && varyingField (get o OOutputs) slot <> 0L then InvalidCall
    elif slot < 0L then NotAvailable
    else
        let shift = int (16L + slot * 4L)
        put o OInputs (registers ||| (n <<< shift) ||| (if used <> 0L then PackedVaryings else 0L))
        put o OOutputs (get o OOutputs ||| (mask <<< shift))
        setBit (o + (if pixel then OInputs else OOutputs)) n
        Ok

let checkDeclaration (o: int64) (version: int64) (at: int64) (length: int64) : int =
    let pixel = isPixel version
    let model2 = isModel2 version
    if length <> 2L then InvalidCall
    else
        let info = read32 (at + 4L)
        let token = read32 (at + 8L)
        let kind = registerType token
        let n = registerNumber token
        let usage = info &&& 31L
        let semantic = usage ||| (((info >>> 16) &&& 15L) <<< 8)
        if not (isParameter info) || not (isParameter token) || isRelative token then InvalidCall
        // ps_2_0 has the modifiers for partial precision, and for centroid sampling.
        elif model2 && (hasReserved token || (token &&& 0xF0000L) = 0L ||
                        (token &&& (if pixel then 0xF900000L else 0xFF00000L)) <> 0L) then InvalidCall
        elif model2 && pixel && (kind = 1L || kind = 3L) then
            // The register is the semantic, and the info token has none.
            if info <> 0x80000000L || n >= inputLimit version kind ||
               hasBit (o + OInputs) (inputBit version kind n) then InvalidCall
            else
                setBit (o + OInputs) (inputBit version kind n)
                write32 (o + OSemantics + inputBit version kind n * 4L) ((token >>> 16) &&& 15L)
                Ok
        elif not model2 && kind = (if pixel then 1L else 6L) then checkVarying o version info token
        elif kind = 1L then
            if n >= inputLimit version kind || usage > 13L ||
               (model2 && ((info &&& 0x7FF0FFE0L) <> 0L || hasSemantic o semantic)) then InvalidCall
            elif hasBit (o + OInputs) n then InvalidCall
            else
                setBit (o + OInputs) n
                put o OCount (get o OCount + 1L)
                write32 (o + OSemantics + n * 4L) semantic
                Ok
        elif kind = 10L then
            let texture = (info >>> 27) &&& 15L // 2D, CUBE or VOLUME
            let cube = texture = 3L
            // The other bits of the info token are reserved, and a sampler has no partial write mask.
            if n >= samplerLimit version || texture < 2L || texture > 4L || (info &&& 0x7FFFFFFL) <> 0L ||
               (token &&& 0xF0000L) <> 0xF0000L ||
               ((model2 || not pixel) && hasBit (o + OSamplers) n) ||
               (not pixel && (hasReserved token || (token &&& 0xFF00000L) <> 0L)) then InvalidCall
            // A cube has no modifiers either, and shares its register with no other declaration.
            elif pixel && (hasBit (o + OSamplers) (CubeSamplers + n) ||
                           (cube && (token <> (0xA00F0800L ||| n) || hasBit (o + OSamplers) n))) then InvalidCall
            // Cubes are sampled only in the pixel stage; volume samplers fall back to 2D sampling.
            elif (texture = 4L && not pixel) || (cube && not pixel) then NotAvailable
            else
                setBit (o + OSamplers) n
                if cube then setBit (o + OSamplers) (CubeSamplers + n)
                Ok
        elif kind = 17L && pixel && not model2 && n < 2L then
            setBit (o + OOutputs) n
            Ok
        else InvalidCall

/// The instructions of a shader with every call expanded in place, without its labels. A
/// renderer may expand them like that.
[<Literal>]
let MaxExpandedInstructions = 32768L

/// l registers
let labelLimit (version: int64) : int64 = if isModel2 version then 16L else 2048L
/// Calls that can be active at once
let callLimit (version: int64) : int64 = if isModel2 version then 1L else 4L

/// The definitions that `specialize` will add to the shader
let externalCount (o: int64) : int64 =
    let mutable rest = get o OExternals &&& 0xFFFFFFFFL
    let mutable count = 0L
    while rest <> 0L do
        rest <- rest &&& (rest - 1L)
        count <- count + 1L
    count

/// The form of a CALL, CALLNZ, RET or LABEL. checkShader matches calls with labels.
let checkSubroutine (p: int64) (o: int64) (version: int64) (at: int64) (op: int64) (length: int64) : int =
    if length <> (if op = 28L then 0L elif op = 26L then 2L else 1L) then InvalidCall
    elif op = 28L then accept (get p PDepth = 0L)
    else
        let label = read32 (at + 4L)
        let n = registerNumber label
        // An l register without modifiers, reserved bits or a swizzle
        if label <> (0xA0E41000L ||| n) || n >= labelLimit version then InvalidCall
        elif op <> 26L then Ok
        else
            let condition = read32 (at + 8L)
            if not (isParameter condition) then InvalidCall
            elif registerType condition = 19L then
                accept (not (isModel2 version) && validPredicate p condition 0L)
            else checkBoolean p o condition

/// The declared components of an input register of a pixel shader
let inputComponents (o: int64) (version: int64) (kind: int64) (n: int64) : int64 =
    if isModel2 version then read32 (o + OSemantics + inputBit version kind n * 4L) else usedComponents o n

/// A TEXLD, TEXLDD or TEXLDL whose operands are valid: if it samples a cube, does it do so with a
/// whole direction, and is it a plain TEXLD? Records the use of the cube. `token` is the instruction's.
let checkCubeLookup (o: int64) (version: int64) (at: int64) (token: int64) : int =
    // The direction follows the destination and the predicate, and the sampler follows the direction.
    let destination = at + 4L
    let predicate = destination + (if isRelative (read32 destination) then 8L else 4L)
    let source = predicate + (if (token &&& 0x10000000L) <> 0L then 4L else 0L)
    let direction = read32 source
    let sampler = registerNumber (read32 (source + (if isRelative direction then 8L else 4L)))
    if not (hasBit (o + OSamplers) (CubeSamplers + sampler)) then Ok
    else
        let kind = registerType direction
        let swizzle = (direction >>> 16) &&& 255L
        // What the swizzle selects for x, y and z
        let needed =
            (1L <<< int (swizzle &&& 3L)) ||| (1L <<< int ((swizzle >>> 2) &&& 3L)) |||
            (1L <<< int ((swizzle >>> 4) &&& 3L))
        if (kind = 1L || kind = 3L) && not (isRelative direction) &&
           (inputComponents o version kind (registerNumber direction) &&& needed) <> needed then InvalidCall
        // Projection, gradients or an explicit LOD (allow plain texld and texldb on cubes)
        elif (token &&& 0xFFFFL) <> 66L || ((token >>> 16) &&& 255L) = 1L then NotAvailable
        else
            setBit (o + OSamplers) (CubeUses + sampler)
            Ok

/// One instruction whose tokens are within bounds.
let checkInstruction (p: int64) (o: int64) (version: int64) (at: int64) : int =
    let token = read32 at
    let op = token &&& 0xFFFFL
    let length = (token >>> 24) &&& 15L
    let predicated = (token &&& 0x10000000L) <> 0L
    // Bits 29 to 31 are reserved, or belong to older shader models.
    if (token &&& 0xE0000000L) <> 0L || not (validControls op ((token >>> 16) &&& 255L)) ||
       (predicated && isModel2 version) then InvalidCall
    elif op = 31L || op = 47L || op = 48L || op = 81L then
        if predicated || get p PStarted <> 0L then InvalidCall
        elif op = 31L then checkDeclaration o version at length
        else checkDefinition p version at op length
    else
        put p PStarted 1L
        let shape = operandShape version op (if predicated then length - 1L else length)
        // Only an instruction with a destination can be predicated, but not TEXKILL or SETP.
        if shape = -1L || (predicated && (shape < 8L || op = 65L || op = 94L)) then InvalidCall
        elif shape = -2L then checkSubroutine p o version at op length
        else
            let nesting = checkNesting p version op
            let operands =
                if nesting <> Ok then nesting else checkOperands p o version at op length predicated shape
            let lookup =
                if operands = Ok && (op = 66L || op = 93L || op = 95L) then checkCubeLookup o version at token
                else operands
            lookup

/// Has a complete shader written what its shader model requires? Shader model 3 is not checked.
let writesOutputs (o: int64) (version: int64) : bool =
    if not (isModel2 version) then true
    elif isPixel version then get o OColors <> 0L
    else (get o OOutputs >>> int PositionComponents) = 15L

/// Validate a shader and describe it in the free entry `o`. The application gives no length:
/// nothing past the END token, or past MaxShaderBytes, is read.
let checkShader (p: int64) (o: int64) (kind: int64) (code: int64) : int =
    let pixel = kind = KindPixelShader
    let version = read32 code
    if (version >>> 16) <> (if pixel then 0xFFFFL else 0xFFFEL) then InvalidCall
    elif (version &&& 0xFFFFL) <> 0x300L && not (isModel2 version) then NotAvailable
    else
        let mutable field = PStarted
        while field <= PDefinedBools do
            put p field 0L
            field <- field + 8L
        // Calls only go forward, so one walk sees all calls of a function before its label. Until
        // then the label's slot has the invocations of the function in bits 0..31, the greatest
        // depth of the calls in bits 32..39, and their joined loopContext in bits 40..43. It is 0 if
        // there are none, and -1 after the label. The slots borrow the packing buffer, which is only
        // live during a draw. They are cleared by the first call, and not read before.
        let labels = get p PVertices
        let mutable called = false
        let mutable missing = 0L // Labels that were called but not yet seen
        // The function being walked, and whether its RET was the last instruction
        let mutable invocations = 1L
        let mutable callDepth = 0L
        let mutable returned = false
        let mutable expanded = 0L
        let mutable at = 4L
        let mutable finished = false
        let mutable result = Ok
        while result = Ok && not finished do
            if at + 4L > MaxShaderBytes then result <- OutOfVideoMemory
            else
                let token = read32 (code + at)
                let op = token &&& 0xFFFFL
                if op = 0xFFFFL then
                    finished <- true
                    at <- at + 4L
                    // Only the main function can do without a RET. It then has no labels, and so no
                    // calls, and is too short for its END to matter to MaxExpandedInstructions.
                    if token <> 0xFFFFL || get p PDepth <> 0L || missing <> 0L ||
                       (callDepth > 0L && not returned) || not (writesDeferred p) then result <- InvalidCall
                    elif called && expanded + externalCount o > MaxExpandedInstructions then
                        result <- NotAvailable
                elif op = 0xFFFEL then
                    // A comment, with a longer length field than instructions have
                    if (token &&& 0x80000000L) <> 0L then result <- InvalidCall
                    at <- at + 4L + ((token >>> 16) &&& 0x7FFFL) * 4L
                else
                    let size = 4L + ((token >>> 24) &&& 15L) * 4L
                    if at + size > MaxShaderBytes then result <- OutOfVideoMemory
                    else
                        result <- checkInstruction p o version (code + at)
                        if result = Ok then
                            // A LABEL follows a RET, and nothing else does.
                            if returned <> (op = 30L) then result <- InvalidCall
                            elif op = 30L then
                                let slot = labels + registerNumber (read32 (code + at + 4L)) * 8L
                                let calls = if missing = 0L then 0L else get slot 0L
                                if calls <= 0L then result <- InvalidCall // Never called, or a duplicate
                                else
                                    put slot 0L (-1L)
                                    missing <- missing - 1L
                                    invocations <- calls &&& 0xFFFFFFFFL
                                    callDepth <- (calls >>> 32) &&& 255L
                                    put p PDefinedBools
                                        ((get p PDefinedBools &&& BelowInheritedLoops) |||
                                         ((calls >>> 40) <<< int InheritedLoops))
                                    returned <- false
                            else
                                // This also bounds the invocations in a slot, as each counts its call.
                                expanded <- expanded + invocations
                                if expanded > MaxExpandedInstructions then result <- NotAvailable
                                elif op = 28L then returned <- true
                                elif op = 25L || op = 26L then
                                    if not called then
                                        let mutable n = 0L
                                        while n < labelLimit version do
                                            put labels (n * 8L) 0L
                                            n <- n + 1L
                                        called <- true
                                    let slot = labels + registerNumber (read32 (code + at + 4L)) * 8L
                                    let calls = get slot 0L
                                    // A call to a label already seen would go backward.
                                    if calls < 0L || callDepth >= callLimit version then result <- InvalidCall
                                    else
                                        if calls = 0L then missing <- missing + 1L
                                        if op = 25L then setBit (p + PDefinedBools) SeenCall
                                        let depth = most ((calls >>> 32) &&& 255L) (callDepth + 1L)
                                        let here = loopContext p
                                        let loops = if calls = 0L then here else joinLoopContexts (calls >>> 40) here
                                        put slot 0L ((loops <<< 40) ||| (depth <<< 32) |||
                                                     ((calls &&& 0xFFFFFFFFL) + invocations))
                        at <- at + size
        put o OLength at
        if result <> Ok then put p PDrawStart at
        let samplers = get o OSamplers
        let cubes = samplers >>> 32
        put o OSamplers (samplers &&& 0xFFFF0000FFFFL) // Without the uses
        if result = Ok && not (writesOutputs o version) then InvalidCall
        // The renderer infers a sampler's dimension from its lookups, so a cube needs one.
        elif result = Ok && ((samplers >>> int CubeUses) &&& cubes) <> cubes then NotAvailable
        // Without inputs there would be no vertices to submit.
        elif result = Ok && not pixel && get o OCount = 0L then NotAvailable
        // Both targets are attached for oC1, and target 0 must not become undefined.
        elif result = Ok && get o OColors = 2L then NotAvailable
        else result

/// Room for a definition of each register in OExternals
let definitionBytes (o: int64) : int64 =
    let registers = if get o OExternals = 0L then 0L else 16L
    let mutable bytes = 0L
    let mutable n = 0L
    while n < registers do
        if hasBit (o + OExternals) n then bytes <- bytes + IntegerDefinitionBytes
        if hasBit (o + OExternals) (ExternalBools + n) then bytes <- bytes + BooleanDefinitionBytes
        n <- n + 1L
    bytes

/// Define the registers in OExternals with their current values, which makes the shader's arena
/// block a complete shader for the next draw. The renderer runs loops only within the limits
/// checked here. A REP reads nothing but the count, so the rest of its register may be anything.
let specialize (p: int64) (o: int64) (integers: int64) (booleans: int64) : int =
    let mutable at = get p PArena + get o OOffset + 4L
    // The room is exact, so it is full after the last register in OExternals.
    let finish = at + get o ODefinitions
    let mutable result = Ok
    let mutable changed = false
    let mutable n = 0L
    while result = Ok && at < finish do
        if hasBit (o + OExternals) n then
            let source = integers + n * 16L
            let loops = hasBit (o + OExternals) (ExternalLoops + n)
            // Unsigned, so that a negative count or start is too large
            let count = read32 source
            let first = if loops then read32 (source + 4L) else 0L
            let step = if loops then signed32 (read32 (source + 8L)) else 0L
            if count > 255L || first > 255L || step < -128L || step > 127L then result <- InvalidCall
            else
                if read32 at <> 0x05000030L || read32 (at + 8L) <> count ||
                   read32 (at + 12L) <> first || read32 (at + 16L) <> (step &&& 0xFFFFFFFFL) then
                    changed <- true
                write32 at 0x05000030L // DEFI
                write32 (at + 4L) (0xF00F0000L ||| n)
                write32 (at + 8L) count
                write32 (at + 12L) first
                write32 (at + 16L) step
                write32 (at + 20L) 0L
                at <- at + IntegerDefinitionBytes
        if hasBit (o + OExternals) (ExternalBools + n) then
            let bval = flag (read32 (booleans + n * 4L) <> 0L)
            if read32 at <> 0x0200002FL || read32 (at + 8L) <> bval then changed <- true
            write32 at 0x0200002FL // DEFB
            write32 (at + 4L) (0xE00F0800L ||| n)
            write32 (at + 8L) bval
            at <- at + BooleanDefinitionBytes
        n <- n + 1L
    if changed then put p PShaderGen (get p PShaderGen + 1L)
    result

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramCreateShader")>]
let programCreateShader (p: int64) (kind: int64) (code: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        ptrWrite64 out 0L
        if code = 0L then InvalidCall
        else
            let o = findObject p
            if o = 0L then OutOfVideoMemory
            else
                let result = checkShader p o kind code
                if result <> Ok then result
                else
                    let size = get o OLength
                    let definitions = definitionBytes o
                    let offset = placeObject p (size + definitions)
                    if offset < 0L then OutOfVideoMemory
                    else
                        let block = get p PArena + offset
                        put o OOffset offset
                        put o OLength (size + definitions)
                        put o ODefinitions definitions
                        write32 block (read32 code)
                        move (block + 4L + definitions) (code + 4L) (size - 4L)
                        put p PShaderGen (get p PShaderGen + 1L)
                        publish p o kind out
                        Ok

/// The shader as the application supplied it, without the room for definitions.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramGetFunction")>]
let programGetFunction (p: int64) (o: int64) (data: int64) (size: int64) : int =
    if size = 0L then InvalidCall
    else
        let definitions = get o ODefinitions
        let length = get o OLength - definitions
        if data <> 0L && read32 size < length then InvalidCall
        else
            if data <> 0L then
                let block = get p PArena + get o OOffset
                write32 data (read32 block)
                move (data + 4L) (block + 4L + definitions) (length - 4L)
            write32 size length
            Ok

// --- constants ---------------------------------------------------------------------

/// `registers` is the constant array, of `limit` registers of `bytes` bytes.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramSetConstants")>]
let programSetConstants (registers: int64) (limit: int64) (bytes: int64) (start: int64) (data: int64) (count: int64) : int =
    if data = 0L || start >= limit || start + count > limit then InvalidCall
    else
        move (registers + start * bytes) data (count * bytes)
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramGetConstants")>]
let programGetConstants (registers: int64) (limit: int64) (bytes: int64) (start: int64) (out: int64) (count: int64) : int =
    if out = 0L || start >= limit || start + count > limit then InvalidCall
    else
        move out (registers + start * bytes) (count * bytes)
        Ok

// --- vertex declarations -------------------------------------------------------------

/// Bytes of a D3DDECLTYPE up to FLOAT16_4.
let typeBytes (kind: int64) : int64 =
    if kind <= 3L then (kind + 1L) * 4L                                       // FLOAT1 to FLOAT4
    elif kind = 7L || kind = 10L || kind = 12L || kind = 16L then 8L          // four 16-bit channels
    else 4L

// D3DVERTEXELEMENT9: u16 stream, offset; u8 type, method, usage, usage index
let elementStream (element: int64) : int64 = int64 (ptrRead16 element)
let elementOffset (element: int64) : int64 = int64 (ptrRead16 (element + 2L))
let elementType (element: int64) : int64 = int64 (ptrRead8 (element + 4L))
/// usage | usage index << 8, as in OSemantics
let elementSemantic (element: int64) : int64 = int64 (ptrRead16 (element + 6L))

/// The first element with a semantic, or 0.
let findElement (elements: int64) (count: int64) (semantic: int64) : int64 =
    let mutable i = 0L
    while i < count && elementSemantic (elements + i * ElementBytes) <> semantic do
        i <- i + 1L
    if i = count then 0L else elements + i * ElementBytes

let checkElement (elements: int64) (index: int64) : int =
    let element = elements + index * ElementBytes
    let offset = elementOffset element
    let kind = elementType element
    let tessellation = ptrRead8 (element + 5L)
    let semantic = elementSemantic element
    if elementStream element >= MaxStreams || kind > 16L || (offset &&& 3L) <> 0L ||
       offset + typeBytes kind > MaxStride || tessellation > 6 ||
       (semantic &&& 255L) > 13L || (semantic >>> 8) > 15L ||
       findElement elements index semantic <> 0L then InvalidCall
    elif tessellation <> 0 then NotAvailable
    else Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramCreateDeclaration")>]
let programCreateDeclaration (p: int64) (elements: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        ptrWrite64 out 0L
        if elements = 0L then InvalidCall
        else
            let mutable count = 0L
            let mutable result = Ok
            // D3DDECL_END has stream 0xFF.
            while result = Ok && elementStream (elements + count * ElementBytes) <> 0xFFL do
                if count = MaxElements then result <- InvalidCall
                else
                    result <- checkElement elements count
                    count <- count + 1L
            if result = Ok && (count = 0L || elementType (elements + count * ElementBytes) <> 17L) then
                result <- InvalidCall
            if result <> Ok then result
            else
                let size = (count + 1L) * ElementBytes
                let o = findObject p
                let offset = placeObject p size
                if o = 0L || offset < 0L then OutOfVideoMemory
                else
                    put o OOffset offset
                    put o OLength size
                    put o OCount count
                    put o OInputs (flag (findElement elements count 9L <> 0L)) // POSITIONT
                    move (get p PArena + offset) elements size
                    publish p o KindDeclaration out
                    Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramGetDeclaration")>]
let programGetDeclaration (p: int64) (o: int64) (out: int64) (count: int64) : int =
    if count = 0L then InvalidCall
    else
        // The count includes the end marker.
        write32 count (get o OCount + 1L)
        if out <> 0L then move out (get p PArena + get o OOffset) (get o OLength)
        Ok

/// A declaration replaces the FVF.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramSetDeclaration")>]
let programSetDeclaration (p: int64) (s: int64) (o: int64) : int =
    if o <> 0L && not (isObject p o KindDeclaration) then InvalidCall
    else
        bindObject p PDeclaration o
        put s Fvf 0L
        Ok

/// An FVF replaces the declaration.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramClearDecl")>]
let programClearDecl (p: int64) : unit = bindObject p PDeclaration 0L

/// Append an element to PFvfElements and return the offset after it.
let addFvfElement (p: int64) (offset: int64) (kind: int64) (usage: int64) (index: int64) : int64 =
    let count = get p PElementCount
    let element = p + PFvfElements + count * ElementBytes
    write32 element (offset <<< 16)
    write32 (element + 4L) (kind ||| (usage <<< 16) ||| (index <<< 24))
    put p PElementCount (count + 1L)
    offset + typeBytes kind

/// The declaration that an FVF with untransformed positions stands for.
let expandFvf (p: int64) (fvf: int64) : unit =
    put p PElementCount 0L
    let mutable offset = addFvfElement p 0L 2L 0L 0L
    if (fvf &&& 0x10L) <> 0L then offset <- addFvfElement p offset 2L 3L 0L  // NORMAL
    if (fvf &&& 0x20L) <> 0L then offset <- addFvfElement p offset 0L 4L 0L  // PSIZE
    if (fvf &&& 0x40L) <> 0L then offset <- addFvfElement p offset 4L 10L 0L // diffuse
    if (fvf &&& 0x80L) <> 0L then offset <- addFvfElement p offset 4L 10L 1L // specular
    let sets = (fvf >>> 8) &&& 15L
    let mutable i = 0L
    while i < sets do
        // D3DFVF_TEXTUREFORMAT2, 3, 4, 1 to FLOAT2, FLOAT3, FLOAT4, FLOAT1
        let format = (fvf >>> int (16L + 2L * i)) &&& 3L
        offset <- addFvfElement p offset ((format + 1L) &&& 3L) 5L i
        i <- i + 1L

// --- streams ---------------------------------------------------------------------------

let streamSlot (p: int64) (stream: int64) : int64 = p + PStreams + stream * SlotBytes

let assignSlot (slot: int64) (buffer: int64) (offset: int64) (stride: int64) : unit =
    // D3d9.bind keeps the binding count of any field that holds a buffer.
    bind slot 0L buffer
    put slot SlotOffset offset
    put slot SlotStride stride

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramSetStream")>]
let programSetStream (p: int64) (s: int64) (stream: int64) (buffer: int64) (offset: int64) (stride: int64) : int =
    if stream = 0L then setStream s stream buffer offset stride
    elif stream >= MaxStreams then InvalidCall
    elif buffer = 0L then
        assignSlot (streamSlot p stream) 0L 0L 0L
        Ok
    elif not (isBuffer s buffer KindVertex) || (offset &&& 3L) <> 0L ||
         offset >= get buffer BufferLength || stride > MaxStride then InvalidCall
    else
        assignSlot (streamSlot p stream) buffer offset stride
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramGetStream")>]
let programGetStream (p: int64) (s: int64) (stream: int64) (out: int64) (offset: int64) (stride: int64) : int =
    if stream = 0L then getStream s stream out offset stride
    elif stream >= MaxStreams || out = 0L || offset = 0L || stride = 0L then InvalidCall
    else
        let slot = streamSlot p stream
        let buffer = get slot 0L
        if buffer <> 0L then addBufferRef s buffer |> ignore
        ptrWrite64 out buffer
        write32 offset (get slot SlotOffset)
        write32 stride (get slot SlotStride)
        Ok

/// Unbind everything but stream 0 and the indices, which D3d9.fs unbinds, clear the constants, and
/// set the frequencies of all streams, including stream 0, to 1.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramReset")>]
let programReset (p: int64) : unit =
    bindObject p PVertexShader 0L
    bindObject p PPixelShader 0L
    bindObject p PDeclaration 0L
    write32 (p + PFrequencies) 1L
    let mutable stream = 1L
    while stream < MaxStreams do
        assignSlot (streamSlot p stream) 0L 0L 0L
        write32 (p + PFrequencies + stream * 4L) 1L
        stream <- stream + 1L
    let mutable field = PConstantsVF
    while field < PStateBytes do
        put p field 0L
        field <- field + 8L
    invalidateProgramCaches p true

// --- queries -----------------------------------------------------------------------------

/// D3DQUERYTYPE_EVENT (8) and D3DQUERYTYPE_OCCLUSION (9). A null `out` asks whether the type is supported.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramCreateQuery")>]
let programCreateQuery (p: int64) (kind: int64) (out: int64) : int =
    if out <> 0L then ptrWrite64 out 0L
    if kind <> 8L && kind <> 9L then NotAvailable
    elif out = 0L then Ok
    else
        let o = findObject p
        if o = 0L then OutOfVideoMemory
        else
            put o OOffset kind
            publish p o KindQuery out
            Ok

/// Event queries accept D3DISSUE_END (1); occlusion queries accept D3DISSUE_BEGIN (2) and D3DISSUE_END (1).
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramIssue")>]
let programIssue (o: int64) (flags: int64) (drained: int64) : int =
    let kind = get o OOffset
    if kind = 9L then
        if flags <> 1L && flags <> 2L then InvalidCall
        else
            if flags = 1L then put o OCount 1L
            Ok
    elif flags <> 1L then InvalidCall
    else
        put o OCount (flag (drained >= 0L))
        if drained < 0L then int drained else Ok

/// Event queries return BOOL TRUE (1); occlusion queries return a conservative non-zero pixel count
/// so objects are never falsely occluded/popped.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramGetData")>]
let programGetData (o: int64) (data: int64) (size: int64) (flags: int64) : int =
    // D3DGETDATA_FLUSH
    if flags > 1L || (data = 0L && size <> 0L) || get o OCount = 0L then InvalidCall
    else
        let v = if get o OOffset = 9L then 1000L else 1L
        let mutable i = 0L
        while i < least size 4L do
            ptrWrite8 (data + i) (int ((v >>> int (i * 8L)) &&& 255L))
            i <- i + 1L
        Ok

// --- vertex fetch ----------------------------------------------------------------------------

let halfToSingle (half: int64) : int64 =
    let sign = (half &&& 0x8000L) <<< 16
    let exponent = (half >>> 10) &&& 31L
    let fraction = half &&& 0x3FFL
    if exponent = 0L then sign ||| toSingle (float fraction * 5.9604644775390625e-8) // 2^-24
    elif exponent = 31L then sign ||| 0x7F800000L ||| (fraction <<< 13)
    else sign ||| ((exponent + 112L) <<< 23) ||| (fraction <<< 13)

/// Channels that a D3DDECLTYPE stores.
let typeChannels (kind: int64) : int64 =
    if kind <= 3L then kind + 1L
    elif kind = 6L || kind = 9L || kind = 11L || kind = 15L then 2L
    elif kind = 13L || kind = 14L then 3L
    else 4L

/// One stored channel as binary32.
let fetchChannel (kind: int64) (src: int64) (i: int64) : int64 =
    if kind <= 3L then read32 (src + i * 4L)
    elif kind = 4L then
        // D3DCOLOR is ARGB; the shader sees RGBA.
        vertexChannel (read32 src) (if i = 3L then 24 else int (16L - i * 8L))
    elif kind = 5L then toSingle (float (int64 (ptrRead8 (src + i))))
    elif kind = 8L then toSingle (float (int64 (ptrRead8 (src + i))) / 255.0)
    elif kind = 13L || kind = 14L then
        let bits = (read32 src >>> int (i * 10L)) &&& 1023L
        if kind = 13L then toSingle (float bits)
        else
            let s = (bits <<< 54) >>> 54
            toSingle (if s <= -511L then -1.0 else float s / 511.0)
    else
        let bits = int64 (ptrRead16 (src + i * 2L))
        let signed = (bits <<< 48) >>> 48
        if kind = 6L || kind = 7L then toSingle (float signed)
        elif kind = 9L || kind = 10L then toSingle (if signed <= -32767L then -1.0 else float signed / 32767.0)
        elif kind = 11L || kind = 12L then toSingle (float bits / 65535.0)
        else halfToSingle bits

/// Expand an element to float4. Channels it does not store are 0, 0, 0, 1.
let fetchElement (kind: int64) (src: int64) (dst: int64) : unit =
    let channels = typeChannels kind
    let mutable i = 0L
    while i < 4L do
        write32 (dst + i * 4L)
            (if i < channels then fetchChannel kind src i elif i = 3L then One32 else 0L)
        i <- i + 1L

/// The key of the i-th input of the draw being packed
let candidateInput (p: int64) (i: int64) : int64 = p + PCandidate + GeometryInputs + i * GeometryInputBytes

/// Locate the element's data. `extent` is the readable size of application memory. For data in a
/// buffer, `key` receives what identifies it.
let resolveElement (p: int64) (s: int64) (element: int64) (source: int64) (key: int64) (extent: int64) : int =
    let stream = elementStream element
    let offset = elementOffset element
    let kind = elementType element
    let size = typeBytes kind
    let data = get p PDrawData
    let slot = streamSlot p stream
    let buffer =
        if data <> 0L then 0L elif stream = 0L then get s Stream else get slot 0L
    if data <> 0L && stream <> 0L then InvalidCall
    elif data = 0L && (buffer = 0L || get buffer BufferLocks <> 0L) then InvalidCall
    else
        let start =
            if data <> 0L then 0L elif stream = 0L then get s StreamOffset else get slot SlotOffset
        let stride =
            if data <> 0L then get p PDrawStride elif stream = 0L then get s StreamStride else get slot SlotStride
        let address = if data <> 0L then data else bufferData s buffer
        let room = (if data <> 0L then extent else get buffer BufferLength) - start - offset - size
        // With a stride of zero, all vertices share the element.
        if room < 0L || (stride <> 0L && offset + size > stride) then InvalidCall
        else
            put source 0L (address + start + offset)
            put source SourceStride stride
            put source SourceRoom room
            put source SourceType kind
            if buffer <> 0L then
                // The version also covers the buffer's length, and so SourceRoom.
                put key 0L (buffer - get s Buffers)
                put key InputVersion (get buffer BufferVersion)
                put key InputOffset (start + offset)
                put key InputStride stride
                put key InputType kind
            Ok

/// The number of instances that the frequency of stream 0 asks for, or 0 if it is not valid for the
/// draw: only an indexed draw from bound streams can have instances.
let drawInstances (p: int64) : int64 =
    let frequency = read32 (p + PFrequencies)
    if frequency = 1L then 1L
    elif (frequency >>> 30) = FrequencyIndexed && get p PDrawIndexed <> 0L && get p PDrawData = 0L then
        frequency &&& FrequencyValue
    else 0L

/// The source of the i-th input that advances per instance
let instanceSource (p: int64) (i: int64) : int64 = p + PSources + (15L - i) * SourceBytes

/// Find the source of every input of the vertex shader, in register order, and tell those that
/// advance per vertex from those that advance per instance.
/// Uses O(1) cached element resolution when (shader, declaration, fvf) matches the previous draw.
let resolveInputs (p: int64) (s: int64) (shader: int64) (extent: int64) : int =
    let declaration = get p PDeclaration
    let fvf = get s Fvf
    let cachedCount = get p PLastResCount
    let cacheHit =
        cachedCount > 0L && get p PLastResVs = shader && get p PLastResDecl = declaration &&
        (declaration <> 0L || get p PLastResFvf = fvf)
    let mutable result = Ok
    let mutable inputs = 0L
    let mutable instanceInputs = 0L
    let mutable instanceMask = 0L
    if cacheHit then
        let mutable i = 0L
        while result = Ok && i < cachedCount do
            let element = get p (PLastResElems + i * 8L)
            let n = read32 (p + PLastResRegs + i * 4L)
            let stream = elementStream element
            let frequency = read32 (p + PFrequencies + stream * 4L)
            write32 (p + PLocations + (inputs + instanceInputs) * 4L) n
            if stream = 0L || frequency = 1L then
                result <-
                    resolveElement p s element (p + PSources + inputs * SourceBytes) (candidateInput p inputs) extent
                inputs <- inputs + 1L
            elif (frequency >>> 30) <> FrequencyInstance || (frequency &&& FrequencyValue) = 0L ||
                 read32 (p + PFrequencies) = 1L then result <- InvalidCall
            else
                result <- resolveElement p s element (instanceSource p instanceInputs) (candidateInput p inputs) extent
                put p (PDivisors + instanceInputs * 8L) (frequency &&& FrequencyValue)
                instanceInputs <- instanceInputs + 1L
                instanceMask <- instanceMask ||| (1L <<< int n)
            i <- i + 1L
    else
        let elements = if declaration <> 0L then get p PArena + get declaration OOffset else p + PFvfElements
        let count = if declaration <> 0L then get declaration OCount else get p PElementCount
        let mutable resolved = 0L
        let mutable n = 0L
        while result = Ok && n < 16L do
            if hasBit (shader + OInputs) n then
                let sem = read32 (shader + OSemantics + n * 4L)
                let rawElement = findElement elements count sem
                let element = if rawElement <> 0L then rawElement elif sem = 0L then findElement elements count 9L else 0L
                if element = 0L then result <- InvalidCall
                else
                    put p (PLastResElems + resolved * 8L) element
                    write32 (p + PLastResRegs + resolved * 4L) n
                    resolved <- resolved + 1L
                    let stream = elementStream element
                    let frequency = read32 (p + PFrequencies + stream * 4L)
                    write32 (p + PLocations + (inputs + instanceInputs) * 4L) n
                    // drawInstances has checked the frequency of stream 0, which is always per vertex.
                    if stream = 0L || frequency = 1L then
                        result <-
                            resolveElement p s element (p + PSources + inputs * SourceBytes) (candidateInput p inputs) extent
                        inputs <- inputs + 1L
                    // Data per instance needs a stream 0 that says how many instances there are.
                    elif (frequency >>> 30) <> FrequencyInstance || (frequency &&& FrequencyValue) = 0L ||
                         read32 (p + PFrequencies) = 1L then result <- InvalidCall
                    else
                        // Instanced draws are never kept, so the next input can overwrite this key.
                        result <- resolveElement p s element (instanceSource p instanceInputs) (candidateInput p inputs) extent
                        put p (PDivisors + instanceInputs * 8L) (frequency &&& FrequencyValue)
                        instanceInputs <- instanceInputs + 1L
                        instanceMask <- instanceMask ||| (1L <<< int n)
            n <- n + 1L
        if result = Ok && inputs > 0L then
            put p PLastResVs shader
            put p PLastResDecl declaration
            put p PLastResFvf fvf
            put p PLastResCount resolved
        else
            put p PLastResCount 0L
    put p PInputCount inputs
    put p PInstanceInputs instanceInputs
    put p PInstanceMask instanceMask
    // Instances need vertices to repeat.
    if result = Ok && inputs = 0L then InvalidCall else result

/// Locate the indices of the draw, if it has any.
let resolveIndices (p: int64) (s: int64) (elements: int64) : int =
    put p PIndexData 0L
    put p PIndexSize 0L
    if get p PDrawIndexed = 0L then Ok
    else
        let buffer = get s Indices
        let application = get p PDrawData <> 0L
        if not application && (buffer = 0L || get buffer BufferLocks <> 0L) then InvalidCall
        else
            let format = if application then get p PDrawFormat else get buffer BufferFormat
            let size = if format = 101L then 2L else 4L
            let start = get p PDrawStart * size
            let finish = start + elements * size
            let data = if application then get p PDrawIndices else bufferData s buffer
            let valid =
                if application then
                    (format = 101L || format = 102L) && addressable data finish && (data &&& (size - 1L)) = 0L
                else finish <= get buffer BufferLength
            if not valid then InvalidCall
            else
                put p PIndexData (data + start)
                put p PIndexSize size
                Ok

/// The vertex number of an element, or -1 if its index is outside the promised range.
let elementVertex (p: int64) (element: int64) : int64 =
    let size = get p PIndexSize
    if size = 0L then get p PDrawStart + element
    else
        let at = get p PIndexData + element * size
        let index = if size = 2L then int64 (ptrRead16 at) else read32 at
        let low = get p PDrawLow
        if index < low || index >= low + get p PDrawVertices then -1L
        else most -1L (get p PDrawBase + index)

/// Write one vertex, a float4 for each input that advances per vertex. False if any source lacks it.
let fetchVertex (p: int64) (vertex: int64) (dst: int64) : bool =
    let inputs = get p PInputCount
    let mutable valid = vertex >= 0L
    let mutable i = 0L
    while valid && i < inputs do
        let source = p + PSources + i * SourceBytes
        let offset = vertex * get source SourceStride
        if offset > get source SourceRoom then valid <- false
        else fetchElement (get source SourceType) (get source 0L + offset) (dst + i * 16L)
        i <- i + 1L
    valid

/// The packed vertex for a vertex number, which is packed on its first use, or -1 if any source
/// lacks it. Slots are never cleared: one counts only if the packed vertex it names belongs to
/// this draw and has this number. When numbers a multiple of PackSlots apart evict each other,
/// a vertex may be packed again, but never more often than corners use it.
let packVertex (p: int64) (vertex: int64) : int64 =
    let slot = get p PPackedSlots + (vertex &&& (PackSlots - 1L)) * 4L
    let numbers = get p PPackedNumbers
    let count = get p PPackedVertexCount
    let known = read32 slot
    if known < count && ptrRead64 (numbers + known * 8L) = vertex then known
    elif not (fetchVertex p vertex (get p PVertices + count * get p PInputCount * 16L)) then -1L
    else
        ptrWrite64 (numbers + count * 8L) vertex
        write32 slot count
        put p PPackedVertexCount (count + 1L)
        count

[<CompilerIntrinsic("win64:ProgProfDynReason")>]
let progProfDynReason (r: int64) : int64 = 0L
[<CompilerIntrinsic("win64:ProgramPackIndexedFast")>]
let packIndexedFast (unused: int64) : int64 = 0L
[<CompilerIntrinsic("win64:ProgramPackTrianglesFast")>]
let packTrianglesFast (unused: int64) : int64 = 0L
[<CompilerIntrinsic("win64:ProgramIndexHash64")>]
let programIndexHash64 (elements: int64) : int64 = 0L
[<CompilerIntrinsic("win64:ProgramAdmitGeo")>]
let programAdmitGeo (hash: int64) : int64 = 0L
[<CompilerIntrinsic("win64:ProgramRangeVersion")>]
let programRangeVersion (slot: int64) (len: int64) (start: int64) (finish: int64) : int64 = 0L

/// Write the vertices that the draw uses to PVertices, and a triangle list of indices to them.
let packIndexed (_p: int64) : int = int (packIndexedFast 0L)

// --- kept geometry -------------------------------------------------------------------------------
// Engine.fs can keep the packed vertices and indices of a draw in a buffer of its own. A later draw
// with an equal key packs to the same bytes, and has passed the same checks of indices and sources.

/// An entry of PGeometry: its handle is at 0 and its age at 8.
let geometryAt (p: int64) (index: int64) : int64 = get p PGeometry + index * GeometryBytes

/// The end of the candidate's key, as an offset in struct Geometry
let candidateEnd (p: int64) : int64 =
    GeometryInputs + get (p + PCandidate) GeometryInputCount * GeometryInputBytes

/// Does an entry have the candidate's key? The input counts are compared before any input.
let sameGeometry (p: int64) (entry: int64) : bool =
    let candidate = p + PCandidate
    let finish = candidateEnd p
    let mutable field = GeometryKey
    while field < finish && get entry field = get candidate field do
        field <- field + 8L
    field >= finish

/// 64-bit hash of the entire struct Geometry key.
let geometryHash64 (p: int64) (entry: int64) : int64 =
    let finish = candidateEnd p
    let mutable h = 0x517CC1B727220A95L
    let mutable field = GeometryKey
    while field < finish do
        h <- (h ^^^ get entry field) * 0x9E3779B97F4A7C15L
        h <- h ^^^ (h >>> 29)
        field <- field + 8L
    if h = 0L then 1L else h

/// 32-way bucket start in [0, GeometrySlots) for a struct Geometry key.
let geometryBucket (entry: int64) : int64 =
    let mutable h =
        get entry 32L ^^^ (get entry 40L * 2654435761L) ^^^ (get entry 64L * 2246822519L) ^^^
        (get entry 72L * 3266489917L) ^^^ (get entry 88L * 668265263L) ^^^
        (get entry 96L * 374761393L) ^^^ (get entry 112L * 2654435761L) ^^^
        (get entry 128L * 2246822519L)
    h <- h ^^^ (h >>> 17)
    h <- (h * 0x5851f42d4c957f2dL) ^^^ (h >>> 31)
    h &&& (GeometrySlots - 1L)

let findKeptSlot (p: int64) : int64 =
    let bucket = geometryBucket (p + PCandidate)
    let mutable k = 0L
    let mutable found = -1L
    while k < GeometryProbe && found < 0L do
        let slot = (bucket + k) &&& (GeometrySlots - 1L)
        let entry = geometryAt p slot
        if get entry 0L <> 0L && sameGeometry p entry then found <- slot
        k <- k + 1L
    found

/// Complete the key of a draw whose inputs and indices are resolved, and so not locked.
/// Static VBs + static IB go directly into GPU leases; if an IB pool was recently locked (e.g. partial
/// pool update), hash the draw's exact index slice and admit only if already cached or seen in an earlier frame.
let captureGeometry (p: int64) (s: int64) : bool =
    if get p PDrawIndexed = 0L then (progProfDynReason 0L |> ignore; false)
    elif get p PDrawData <> 0L then (progProfDynReason 1L |> ignore; false)
    elif read32 (p + PFrequencies) <> 1L || get p PInstanceInputs <> 0L then (progProfDynReason 2L |> ignore; false)
    else
        let candidate = p + PCandidate
        let buffers = get s Buffers
        let indices = get s Indices
        let inputs = get p PInputCount
        let wf = get p PSeenFrame
        let cur = read32 (get p PCurFrame)
        let idxOff = indices - buffers
        let idxSlot = idxOff / 96L
        let ibDynamic = (get indices BufferUsage &&& 0x200L) <> 0L
        let ibRecent = idxSlot >= 0L && idxSlot < 4096L && cur - read32 (wf + idxSlot * 4L) < 2L
        let drawBase = get p PDrawBase
        let drawLow = get p PDrawLow
        let drawVerts = get p PDrawVertices
        let mutable vbOk = true
        let mutable i = 0L
        while vbOk && i < inputs do
            let cin = candidateInput p i
            let boff = get cin 0L
            let bslot = boff / 96L
            let buf = buffers + boff
            if (get buf BufferUsage &&& 0x200L) <> 0L then
                progProfDynReason 5L |> ignore
                vbOk <- false
            elif bslot >= 0L && bslot < 4096L then
                let stride = get cin InputStride
                let off0 = get cin InputOffset
                let vFirst = most 0L (drawBase + drawLow)
                let vStart = off0 + vFirst * stride
                let vEnd = vStart + (most 1L drawVerts) * (most 16L stride)
                let rver = programRangeVersion bslot (get buf BufferLength) vStart vEnd
                if rver < 0L then
                    progProfDynReason 6L |> ignore
                    vbOk <- false
                else
                    put cin InputVersion rver
            i <- i + 1L
        if not vbOk then false
        else
            let elements = elementCount (get p PDrawType) (get p PDrawCount)
            let isz = get p PIndexSize
            let iStart = get p PDrawStart * isz
            let iEnd = iStart + elements * isz
            let rver = if not ibDynamic then programRangeVersion idxSlot (get indices BufferLength) iStart iEnd else -1L
            if rver >= 0L then
                move (candidate + GeometryKey) (p + PDrawType) GeometryDrawBytes
                put candidate GeometryInputCount inputs
                put candidate GeometryIndexBuffer idxOff
                put candidate GeometryIndexVersion rver
                put candidate GeometryIndexFormat (get indices BufferFormat)
                true
            else
                let idxHash = programIndexHash64 elements
                move (candidate + GeometryKey) (p + PDrawType) GeometryDrawBytes
                put candidate GeometryInputCount inputs
                put candidate GeometryIndexBuffer idxOff
                put candidate GeometryIndexVersion idxHash
                put candidate GeometryIndexFormat (get indices BufferFormat)
                if findKeptSlot p >= 0L then true
                elif programAdmitGeo (geometryHash64 p candidate) <> 0L then true
                else
                    progProfDynReason (if ibDynamic then 3L else 4L) |> ignore
                    false

/// Look for the candidate among the kept geometry (O(1) 32-slot bucket), and pack only on miss.
let packKept (p: int64) : int =
    let found = findKeptSlot p
    if found < 0L then packIndexed p
    else
        put p PGeometryHit found
        put p PPackedVertexCount (get (geometryAt p found) GeometryVertexCount)
        put p PPackedIndexCount (get (geometryAt p found) GeometryIndexCount)
        Ok

/// For Engine.fs, during a draw with a leaseState: the entry that has its geometry, or -1. After -1
/// the packed vertices and indices are there. If the entry was retired since the draw matched it,
/// that takes packing them now.
let geometryHit (p: int64) : int64 =
    let hit = get p PGeometryHit
    if hit >= 0L && get (geometryAt p hit) 0L = 0L then
        put p PGeometryHit (-1L)
        packIndexed p |> ignore // It succeeded when the entry was made.
    get p PGeometryHit

/// For Engine.fs, during a draw with a leaseState: `handle` now has its geometry. The caller has
/// retired what the entry held, and sets its age.
let commitGeometry (p: int64) (index: int64) (handle: int64) : unit =
    let entry = geometryAt p index
    move (entry + GeometryKey) (p + PCandidate + GeometryKey) (candidateEnd p - GeometryKey)
    put entry GeometryVertexCount (get p PPackedVertexCount)
    put entry GeometryIndexCount (get p PPackedIndexCount)
    put entry 0L handle
    put p PGeometryHit index

/// Write a triangle list without indices to PVertices as it is.
let packTriangles (_p: int64) : int = int (packTrianglesFast 0L)

/// Does the draw fit, even if no vertex is reused? Its corners are bounded already, by PackSlots.
let checkSize (p: int64) : int =
    let corners = get p PDrawCount * 3L
    let instances = get p PInstanceCount
    let vertexBytes = corners * get p PInputCount * 16L
    let instanceBytes = instances * get p PInstanceInputs * 16L
    if vertexBytes + instanceBytes > get p PVertexCapacity || corners * instances > MaxDrawWork then OutOfVideoMemory
    else Ok

/// Write a record for each instance after the packed vertices: a float4 for each input that
/// advances per instance. Fails if any source lacks one. The base vertex does not apply to them.
let packInstances (p: int64) : int =
    let instances = get p PInstanceCount
    let inputs = get p PInstanceInputs
    let records = get p PVertices + get p PPackedVertexCount * get p PInputCount * 16L
    let mutable valid = true
    let mutable i = 0L
    while valid && i < inputs do
        let source = instanceSource p i
        let kind = get source SourceType
        let address = get source 0L
        let stride = get source SourceStride
        let room = get source SourceRoom
        let divisor = get p (PDivisors + i * 8L)
        let mutable dst = records + i * 16L
        let mutable offset = 0L
        let mutable uses = 0L // of the element at offset
        let mutable instance = 0L
        while valid && instance < instances do
            if offset > room then valid <- false
            else
                fetchElement kind (address + offset) dst
                uses <- uses + 1L
                if uses = divisor then
                    uses <- 0L
                    offset <- offset + stride
                dst <- dst + inputs * 16L
                instance <- instance + 1L
        i <- i + 1L
    accept valid

/// The samplers of the shaders, either of which may be 0, as in ProgramPacket.samplerMask: the pixel
/// shader's in bits 0..15, the vertex shader's in bits 16..19, and those of the pixel shader that are
/// cubes again in bits 32..47. Those of a fixed-function stage are not included.
let packSamplers (vertexShader: int64) (pixelShader: int64) : int64 =
    (if pixelShader = 0L then 0L else get pixelShader OSamplers) |||
    (if vertexShader = 0L then 0L else get vertexShader OSamplers <<< 16)

/// The color outputs of a pixel shader. Without one, the fixed-function stage writes oC0.
let packColors (pixelShader: int64) : int64 = if pixelShader = 0L then 1L else get pixelShader OColors

/// The pixel shader's fields of struct ProgramPacket, except for samplerMask. Without a shader they
/// are 0, but for the color mask.
let writePixelStage (p: int64) (out: int64) (pixelShader: int64) : unit =
    let bound = pixelShader <> 0L
    put out 16L (if bound then get p PArena + get pixelShader OOffset else 0L)
    put out 24L (if bound then get pixelShader OLength else 0L)
    put out 40L (if bound then p + PConstantsPF else 0L)
    put out 104L (if bound then get pixelShader OConstants else 0L)
    put out 112L (packColors pixelShader)

/// struct ProgramPacket. `kept` tells whether captureGeometry accepted the draw. `pixelShader` may be 0.
let writePacket (p: int64) (out: int64) (vertexShader: int64) (pixelShader: int64) (kept: bool) : unit =
    let arena = get p PArena
    let vertices = get p PPackedVertexCount
    let indices = get p PPackedIndexCount
    let inputs = get p PInputCount
    put out 0L (arena + get vertexShader OOffset)
    put out 8L (get vertexShader OLength)
    writePixelStage p out pixelShader
    put out 32L (p + PConstantsVF)
    put out 48L (get p PVertices)
    put out 56L (vertices * inputs * 16L)
    put out 64L vertices
    put out 72L (inputs + get p PInstanceInputs)
    put out 80L (p + PLocations)
    put out 88L (packSamplers vertexShader pixelShader)
    put out 96L (get vertexShader OConstants)
    put out 120L (if indices = 0L then 0L else get p PPackedIndices)
    put out 128L indices
    put out 136L (get p PInstanceMask)
    put out 144L (get p PInstanceCount)
    put out 152L (if kept then p else 0L)

/// Does the vs_3_0 shader declare every varying component that the ps_3_0 shader does, and do the
/// two pack them alike? The numbers of the registers may differ, but semantics that share one in
/// either shader must share one in the other. Semantics that only the vertex shader has are ignored.
let varyingsMatch (vertexShader: int64) (pixelShader: int64) : bool =
    let required = get pixelShader OOutputs &&& VaryingFields
    let outputs = get vertexShader OInputs
    let inputs = get pixelShader OInputs
    if (required &&& get vertexShader OOutputs) <> required then false
    elif ((outputs ||| inputs) &&& PackedVaryings) = 0L then true
    else
        // By register, in four bits: one more than its counterpart in the other shader, or 0
        let mutable toInput = 0L
        let mutable toOutput = 0L
        let mutable matched = true
        let mutable slot = 0L
        while matched && slot < VaryingSlots do
            if varyingField required slot <> 0L then
                let output = varyingField outputs slot
                let input = varyingField inputs slot
                let knownInput = (toInput >>> int (output * 4L)) &&& 15L
                let knownOutput = (toOutput >>> int (input * 4L)) &&& 15L
                if knownInput = 0L && knownOutput = 0L then
                    toInput <- toInput ||| ((input + 1L) <<< int (output * 4L))
                    toOutput <- toOutput ||| ((output + 1L) <<< int (input * 4L))
                elif knownInput <> input + 1L || knownOutput <> output + 1L then matched <- false
            slot <- slot + 1L
        matched

/// Can the shaders form a pipeline? Their shader models must agree. In model 2, the vertex shader
/// must write every t and v register that the pixel shader declares. Model 3 links by semantic.
let shadersMatch (p: int64) (vertexShader: int64) (pixelShader: int64) : bool =
    let arena = get p PArena
    let vertexVersion = read32 (arena + get vertexShader OOffset)
    let pixelVersion = read32 (arena + get pixelShader OOffset)
    let inputs = get pixelShader OInputs
    (vertexVersion &&& 0xFFFFL) = (pixelVersion &&& 0xFFFFL) &&
    (if isModel2 vertexVersion then (inputs &&& get vertexShader OOutputs) = inputs
     else varyingsMatch vertexShader pixelShader)

/// Can the bound shaders, either of which may be 0, draw together? A single one needs shader model 2
/// to work with the fixed-function stage; whether the two link is up to the caller.
let validateShaders (p: int64) (vertexShader: int64) (pixelShader: int64) : int =
    if vertexShader <> 0L && pixelShader <> 0L then
        if vertexShader = get p PLastValidVs && pixelShader = get p PLastValidPs then Ok
        elif shadersMatch p vertexShader pixelShader then
            put p PLastValidVs vertexShader
            put p PLastValidPs pixelShader
            Ok
        else InvalidCall
    else
        let shader = vertexShader ||| pixelShader
        if shader <> 0L && isModel2 (read32 (get p PArena + get shader OOffset)) then Ok else NotAvailable

// --- cube textures -----------------------------------------------------------------

// In textures.c. Each returns an HRESULT, so the upper 32 bits of the result are undefined.
/// Writes the TexSurface* of a face and level of the texture at a compact stage, or 0 if none is bound.
[<CompilerIntrinsic("win64:texFindSubresource")>]
let findSubresource (stage: int64) (face: int64) (level: int64) (out: int64) : int64 = 0L
/// Writes a u32. `stage` is Direct3D's number, which for a pixel sampler is also the compact one.
[<CompilerIntrinsic("win64:TexReadSampler")>]
let readSampler (stage: int64) (key: int64) (out: int64) : int64 = 0L
/// Checks the targets, and then the 2D textures at the compact stages in the mask.
[<CompilerIntrinsic("win64:TexValidate")>]
let validateTextures (samplerMask: int64) : int64 = 0L
[<CompilerIntrinsic("win64:ProgProfMark")>]
let progProfMark (kind: int64) (vtx: int64) (idx: int64) : int64 = 0L

// struct TexSurface and struct TexResource (textures.c asserts every offset)
[<Literal>]
let SurfaceParent = 8L
/// The fields of a TexResource are u32, but for the surfaces: SurfaceStride bytes for each level of
/// each face, by face first.
[<Literal>]
let ResourceType = 32L
[<Literal>]
let ResourceFormat = 36L
[<Literal>]
let ResourceUsage = 40L
[<Literal>]
let ResourceLevels = 48L
[<Literal>]
let ResourceSurfaces = 80L
[<Literal>]
let SurfaceStride = 128L

// What ValidateDevice reports for a texture
[<Literal>]
let WrongTextureFormat = 0x88760818
[<Literal>]
let ConflictingRenderState = 0x88760821

/// Can this TexResource be sampled as a cube: a D3DRTYPE_CUBETEXTURE with a single level that is not
/// a render target or depth buffer?
let isSampledCube (r: int64) : bool =
    read32 (r + ResourceType) = 5L && read32 (r + ResourceLevels) >= 1L && (read32 (r + ResourceUsage) &&& 3L) = 0L

/// Allow standard cube sampler states (clamp/wrap/mirror, point/linear, mipmaps, sRGB).
let cubeSamplerState (_key: int64) : int64 = -1L

/// The TexSurface* of the first face of the cube texture that a draw would sample at a pixel stage,
/// or else a negative HRESULT: InvalidCall if a face is locked for writing, NotAvailable if there
/// is no such texture or the sampler states are not supported. Writes nothing but the 8 bytes at
/// `scratch`. The caller has to check that the texture fits the draw's budget.
let cubeSurface (stage: int64) (scratch: int64) : int64 =
    if stage < 0L || stage > 15L then int64 InvalidCall
    else
        let mutable result = int64 (int (findSubresource stage 0L 0L scratch))
        let first = if result < 0L then 0L else get scratch 0L
        if result >= 0L && (first = 0L || not (isSampledCube (get first SurfaceParent))) then
            result <- int64 NotAvailable
        let mutable face = 1L
        while result >= 0L && face < 6L do
            result <- int64 (int (findSubresource stage face 0L scratch))
            face <- face + 1L
        let mutable key = 1L
        while result >= 0L && key <= 11L do
            let wanted = cubeSamplerState key
            if wanted >= 0L then
                result <- int64 (int (readSampler stage key scratch))
                if result >= 0L && read32 scratch <> wanted then result <- int64 NotAvailable
            key <- key + 1L
        if result < 0L then result else first

/// The cube part of ValidateDevice, for samplers as in ProgramPacket.samplerMask. The first failure
/// counts, in the order of TexValidate: the targets, then all stages in ascending order. So the 2D
/// textures before a cube are checked here, and those after the last one are left to the caller.
let validateCubes (p: int64) (samplers: int64) : int =
    let cubes = samplers >>> 32
    let planar = (samplers &&& 0xFFFFFL) - cubes
    // As in checkShader, the packing buffer is only live during a draw.
    let scratch = get p PVertices
    let mutable result = Ok
    let mutable stage = 0L
    while result = Ok && (cubes >>> int stage) <> 0L do
        if ((cubes >>> int stage) &&& 1L) <> 0L then
            result <- int (validateTextures (planar &&& ((1L <<< int stage) - 1L)))
            if result = Ok then
                let surface = cubeSurface stage scratch
                if surface < 0L then
                    result <- (if int surface = InvalidCall then ConflictingRenderState else WrongTextureFormat)
        stage <- stage + 1L
    result

/// The shader part of ValidateDevice, and the textures of cube samplers. The masks are u32, as in
/// struct ProgramPacket, and only written on success. They leave out the samplers of a fixed-function
/// pixel stage, which writes oC0, and the cube samplers, which TexValidate would refuse.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramValidate")>]
let programValidate (p: int64) (samplerMask: int64) (colorMask: int64) : int =
    let vertexShader = get p PVertexShader
    let pixelShader = get p PPixelShader
    let samplers = packSamplers vertexShader pixelShader
    let linked = validateShaders p vertexShader pixelShader
    let result = if linked <> Ok then linked else validateCubes p samplers
    if result = Ok then
        write32 samplerMask ((samplers &&& 0xFFFFFL) - (samplers >>> 32))
        write32 colorMask (packColors pixelShader)
    result

/// The oT registers, oD registers from bit ColorVaryings, and oFog in bit FogVarying, that the bound
/// vs_2_0 shader writes, or 0 without a vertex shader. In shader model 3 the bits mean something else,
/// and leave out FogVarying.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramVertexOutputs")>]
let programVertexOutputs (p: int64) : int =
    let vertexShader = get p PVertexShader
    if vertexShader = 0L then 0
    else
        let model2 = isModel2 (read32 (get p PArena + get vertexShader OOffset))
        int (get vertexShader OOutputs &&& (if model2 then 0x7FFL else 0x3FFL))

/// The t registers, and v registers from bit ColorVaryings, that the bound ps_2_0 shader declares,
/// or 0 without one. The bits match those of programVertexOutputs, but there is none for fog.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramPixelInputs")>]
let programPixelInputs (p: int64) : int =
    let pixelShader = get p PPixelShader
    if pixelShader = 0L || not (isModel2 (read32 (get p PArena + get pixelShader OOffset))) then 0
    else int (get pixelShader OInputs &&& 0x3FFL)

/// Prepare the bound ps_2_0 shader for a draw with fixed-function vertices. On success, `out` has
/// the pixel shader's fields of struct ProgramPacket and is otherwise 0, and the u32 `inputs` has
/// what programPixelInputs returns. A failure writes neither.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramFixedVertex")>]
let programFixedVertex (p: int64) (out: int64) (inputs: int64) : int =
    let vertexShader = get p PVertexShader
    let pixelShader = get p PPixelShader
    let valid = validateShaders p vertexShader pixelShader
    let ready =
        if valid <> Ok then valid
        elif vertexShader <> 0L || pixelShader = 0L then NotAvailable // This is a draw for programDraw.
        elif out = 0L || inputs = 0L then InvalidCall
        else specialize p pixelShader (p + PConstantsPI) (p + PConstantsPB)
    if ready = Ok then
        let mutable field = 0L
        while field < 160L do // sizeof(struct ProgramPacket)
            put out field 0L
            field <- field + 8L
        writePixelStage p out pixelShader
        put out 88L (packSamplers 0L pixelShader)
        // validateShaders accepts a lone shader only if it is of shader model 2.
        write32 inputs (get pixelShader OInputs &&& 0x3FFL)
    ready

/// Validate the draw in PDrawType .. PDrawOut and pack it. A rejected draw leaves the packet
/// and all bindings as they were. The pixel stage may be fixed-function, but not the vertex stage:
/// see programFixedVertex.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ProgramDraw")>]
let programDraw (p: int64) (s: int64) : int =
    let kind = get p PDrawType
    let primitives = get p PDrawCount
    let data = get p PDrawData
    let stride = get p PDrawStride
    let out = get p PDrawOut
    let indexed = get p PDrawIndexed <> 0L
    let vertexShader = get p PVertexShader
    let pixelShader = get p PPixelShader
    let declaration = get p PDeclaration
    let fvf = get s Fvf
    let instances = drawInstances p
    let ready =
        if out = 0L || get s InScene = 0L || kind < 1L || kind > 6L || primitives < 1L || instances = 0L ||
           (declaration = 0L && fvf = 0L) || (indexed && get p PDrawVertices = 0L) ||
           (data <> 0L && (stride = 0L || stride > MaxStride)) then InvalidCall
        // Points and lines have no pipeline; with a vertex shader bound, POSITIONT is a regular input.
        elif kind < 4L || (declaration = 0L && (fvf &&& 0x400EL) = 4L) then NotAvailable
        else
            let valid = validateShaders p vertexShader pixelShader
            if valid = Ok && vertexShader = 0L then NotAvailable else valid
    if ready <> Ok then ready
    // Even if no vertex is reused, the draw must fit. This also bounds its corners by PackSlots.
    // With instancing, some inputs may not be per vertex: checkSize decides once they are known.
    elif primitives * 48L * (if read32 (p + PFrequencies) = 1L then get vertexShader OCount else 1L) >
         get p PVertexCapacity then OutOfVideoMemory
    else
        put p PInstanceCount instances
        if declaration = 0L && (get p PLastResCount = 0L || get p PLastResDecl <> 0L || get p PLastResFvf <> fvf) then
            expandFvf p fvf
        let elements = elementCount kind primitives
        // Application memory has no size: trust the vertex range that the call names.
        let readable =
            (if indexed then get p PDrawLow + get p PDrawVertices else get p PDrawStart + elements) * stride
        progProfMark 0L 0L 0L |> ignore
        let indices = resolveIndices p s elements
        if indices <> Ok then indices
        elif data <> 0L && not (addressable data readable) then InvalidCall
        else
            let inputs = resolveInputs p s vertexShader readable
            let sized = if inputs <> Ok then inputs else checkSize p
            progProfMark 1L 0L 0L |> ignore
            let vertexReady =
                if sized <> Ok then sized else specialize p vertexShader (p + PConstantsVI) (p + PConstantsVB)
            let pixelReady =
                if vertexReady <> Ok || pixelShader = 0L then vertexReady
                else specialize p pixelShader (p + PConstantsPI) (p + PConstantsPB)
            progProfMark 2L 0L 0L |> ignore
            put p PGeometryHit (-1L)
            let kept = pixelReady = Ok && captureGeometry p s
            let vertices =
                if pixelReady <> Ok then pixelReady
                elif kept then packKept p
                // Strips and fans share vertices even without indices.
                elif indexed || kind <> 4L then packIndexed p
                else packTriangles p
            let packed = if vertices <> Ok then vertices else packInstances p
            let pk = if not kept then 5L elif get p PGeometryHit >= 0L then 3L else 4L
            progProfMark pk (get p PPackedVertexCount) (get p PPackedIndexCount) |> ignore
            if packed <> Ok then packed
            else
                writePacket p out vertexShader pixelShader kept
                // Direct3D leaves stream 0, and the indices if used, unset after a UP draw.
                if data <> 0L then
                    setStream s 0L 0L 0L 0L |> ignore
                    if indexed then setIndices s 0L |> ignore
                Ok
