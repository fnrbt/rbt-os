module DriverDevice

// Actions address slots of the bound device, never a BDF, vector, MMIO
// address, DMA address or descriptor index. Slots are local to one endpoint.
// The issuer checks both the operation and its grant at each transition.
let action kind operand = (kind <<< 28) ||| (operand &&& 0x0fffffff)
let kind word = (word >>> 28) &&& 15
let operand word = word &&& 0x0fffffff
let finish result = action 0 result
let negotiate mask = action 1 mask
let interrupt slot = action 2 slot
let queue slot = action 3 slot
let enable slot = action 4 slot
let private register op slot offset =
    if slot < 0 || slot > 4095 || offset < 0 || offset > 65532 || offset &&& 3 <> 0 then 0
    else action op ((slot <<< 16) ||| offset)
let read32 slot offset = register 5 slot offset
let acknowledge slot offset = register 6 slot offset
let registerOffset word = word &&& 65535
let registerAllowed word slot bytes =
    let offset = registerOffset word
    (kind word = 5 || kind word = 6) && (operand word >>> 16) = slot &&
    offset &&& 3 = 0 && bytes >= 4 && offset <= bytes - 4

// A single queue grant gives the driver a read-only request slice and a
// disjoint writable reply slice. Their bases and access bits are host-owned.
// Lengths are encoded as dwords (request: 4..262144, 4-byte aligned) and bytes (response: 1..4096), no implicit wrap.
let submit request response =
    if request <= 0 || request > 262144 || (request &&& 3) <> 0 || response <= 0 || response > 4096 then 0
    else action 7 (((response - 1) <<< 16) ||| ((request >>> 2) - 1))
let requestBytes word = ((word &&& 65535) + 1) <<< 2
let responseBytes word = (operand word >>> 16) + 1
let canSubmit word requestLimit responseLimit busy =
    not busy && kind word = 7 && requestBytes word <= requestLimit && responseBytes word <= responseLimit
let completed head used length minimum limit =
    head >= 0 && used = head && length >= minimum && length <= limit
